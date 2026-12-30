using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Execution;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Core.Governance;
using ETL_SQL.Core.Profiling;
using ETL_SQL.Core.Quality;
using ETL_SQL.Engine.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ETL_SQL.Orchestrator.Execution
{
    /// <summary>
    /// IScriptExecutor implementation that executes ETL-SQL scripts by spawning
    /// <c>ETL-SQL.exe run &lt;script-file&gt; --json</c> as a child process.
    ///
    /// Benefits over in-process execution:
    ///   - Memory isolation — a runaway job cannot corrupt the Orchestrator's heap
    ///   - Kill granularity — individual jobs can be cancelled via Process.Kill()
    ///   - Config isolation — each job inherits a fresh environment
    ///   - Supports running jobs compiled against a different engine version
    ///
    /// The process exit code signals success (0) or failure (non-zero).
    /// With <c>--json</c> the last line of stdout is a JSON result envelope.
    /// </summary>
    public class ProcessJobExecutor : IScriptExecutor, IReportWorker
    {
        private readonly ProcessJobExecutorOptions _options;
        private readonly ChildProcessTracker _tracker;
        private readonly ILogger<ProcessJobExecutor> _logger;
        private readonly IConfiguration? _configuration;
        private readonly IBufferManager? _bufferManager;
        private static readonly object CleanupLock = new();
        private static DateTime _lastTempScriptCleanupUtc = DateTime.MinValue;

        private static readonly ConcurrentDictionary<string, WarmRunnerPool> WarmRunnerPools = new(StringComparer.Ordinal);

        public ProcessJobExecutor(
            IOptions<ProcessJobExecutorOptions> options,
            ChildProcessTracker tracker,
            ILogger<ProcessJobExecutor> logger,
            IConfiguration? configuration = null)
            : this(options, tracker, logger, configuration, bufferManager: null)
        {
        }

        [ActivatorUtilitiesConstructor]
        public ProcessJobExecutor(
            IOptions<ProcessJobExecutorOptions> options,
            ChildProcessTracker tracker,
            ILogger<ProcessJobExecutor> logger,
            IConfiguration? configuration,
            IBufferManager? bufferManager)
        {
            _options = options.Value;
            _tracker = tracker;
            _logger = logger;
            _configuration = configuration;
            _bufferManager = bufferManager;

            var templateWarning = DescribeArgumentsTemplateRisk(_options.ArgumentsTemplate);
            if (templateWarning is not null) _logger.LogWarning("{Warning}", templateWarning);

            CleanupOldTempScripts(force: true);
        }

        /// <summary>
        /// Returns a warning when a custom <c>ArgumentsTemplate</c> would suppress the run envelope,
        /// or null when the template is fine.
        ///
        /// <para>The envelope is how a child reports what it did. Without <c>--json</c> the
        /// scheduler finds no envelope and falls back to the exit code alone, which returns
        /// <b>success with zero rows</b> and no data-quality metrics — so runs keep reporting green
        /// while row counts, rule failures, and quarantine counts quietly vanish. That silence is
        /// the problem: it lands only on deployments that customised the template, which are the
        /// ones least likely to notice a metric that was never there.</para>
        /// </summary>
        internal static string? DescribeArgumentsTemplateRisk(string? template)
        {
            if (string.IsNullOrWhiteSpace(template)) return null;

            var tokens = template.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Any(token => string.Equals(token, "--json", StringComparison.OrdinalIgnoreCase)))
                return null;

            return "Jobs:ArgumentsTemplate does not include '--json'. Job runs will report success " +
                   "with zero rows and no data-quality metrics, because the scheduler cannot read a " +
                   "result envelope from the child process. Add '--json' to the template.";
        }

        internal static void ClearWarmRunnerPoolsForTests()
        {
            foreach (var pool in WarmRunnerPools.Values)
                pool.Dispose();

            WarmRunnerPools.Clear();
        }

        public Task<ScriptExecutionResult> ExecuteTextAsync(string scriptText, string? sessionId = null, CancellationToken cancellationToken = default, string? jobName = null, long queueWaitMs = 0, ETL_SQL.Core.Governance.ExecutionIdentity? executionIdentity = null) =>
            ExecuteTextCoreAsync(scriptText, sessionId, cancellationToken, jobName, queueWaitMs, executionIdentity, null, resume: false);

        public Task<ScriptExecutionResult> ExecuteTextAsync(
            string scriptText,
            string? sessionId,
            CancellationToken cancellationToken,
            string? jobName,
            long queueWaitMs,
            ETL_SQL.Core.Governance.ExecutionIdentity? executionIdentity,
            IReadOnlyDictionary<string, string> variableOverrides) =>
            ExecuteTextCoreAsync(scriptText, sessionId, cancellationToken, jobName, queueWaitMs, executionIdentity, variableOverrides, resume: false);

        public Task<ScriptExecutionResult> ResumeTextAsync(
            string scriptText,
            string sessionId,
            CancellationToken cancellationToken = default,
            string? jobName = null,
            long queueWaitMs = 0,
            ETL_SQL.Core.Governance.ExecutionIdentity? executionIdentity = null) =>
            ExecuteTextCoreAsync(
                scriptText, sessionId, cancellationToken, jobName, queueWaitMs,
                executionIdentity, null, resume: true);

        public async Task<(ScriptExecutionResult, WorkerReport?)> ExecuteReportAsync(
            string script, string? sessionId, CancellationToken ct, string? jobName, ExecutionIdentity? identity)
        {
            var (prepared, refusal) = await PrepareAsync(identity, sessionId, jobName, false, ct);
            if (prepared is null) return (refusal!, null);
            using (prepared)
            {
                using var staged = await StageAsync(prepared, script, identity, jobName, ct);
                WorkerReport? report = null;
                var result = await RunProcessAsync(staged.ScriptFile, sessionId, ct, jobName,
                    envelopeFile: staged.EnvelopeFile, identityKey: prepared.IdentityKey,
                    reservedMemoryBytes: prepared.WorkerGrantBytes, backedByBufferManager: prepared.BackedByBufferManager,
                    tenantPartition: prepared.TenantPartition, jobId: HostedExecution.CurrentJob,
                    jobStateRefused: HostedExecution.IsJobStateRefused, receiveReport: value => report = value);
                return (result, report);
            }
        }

        private async Task<ScriptExecutionResult> ExecuteTextCoreAsync(
            string scriptText,
            string? sessionId,
            CancellationToken cancellationToken,
            string? jobName,
            long queueWaitMs,
            ExecutionIdentity? executionIdentity,
            IReadOnlyDictionary<string, string>? variableOverrides,
            bool resume)
        {
            var (prepared, refusal) = await PrepareAsync(executionIdentity, sessionId, jobName, resume, cancellationToken);
            if (prepared is null) return refusal!;
            using (prepared)
            {
                using var staged = await StageAsync(prepared, scriptText, executionIdentity, jobName, cancellationToken);

                if (_options.UseWarmRunner)
                {
                    try
                    {
                        return await RunWarmProcessAsync(
                            staged.ScriptFile, sessionId, cancellationToken, jobName, queueWaitMs,
                            variableOverrides, resume, staged.EnvelopeFile, prepared.IdentityKey,
                            prepared.WorkerGrantBytes, prepared.BackedByBufferManager, prepared.TenantPartition,
                            HostedExecution.CurrentJob, HostedExecution.IsJobStateRefused);
                    }
                    catch (WarmRunnerHandoffException ex)
                    {
                        // The runner had the script, so it may have run in part. Running it again in a
                        // one-shot process, or retrying the job, could repeat effects that already happened.
                        _logger.LogWarning(ex, "Warm job runner failed after it received the script; the run is not repeated.");
                        return new ScriptExecutionResult(
                            false, 0, WarmRunnerHandoffFailedMessage, SessionId: sessionId,
                            RetryAllowed: false, IsAmbiguous: true, CountersAvailable: false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // The runner never received the script, so nothing ran: one-shot is safe.
                        _logger.LogWarning(ex, "Warm job runner failed; falling back to one-shot process execution.");
                        await staged.RewriteEnvelopeAsync(cancellationToken);
                    }
                }

                return await RunProcessAsync(
                    staged.ScriptFile, sessionId, cancellationToken, jobName, queueWaitMs,
                    variableOverrides, resume, staged.EnvelopeFile, prepared.IdentityKey,
                    prepared.WorkerGrantBytes, prepared.BackedByBufferManager, prepared.TenantPartition,
                    jobId: HostedExecution.CurrentJob, jobStateRefused: HostedExecution.IsJobStateRefused);
            }
        }

        /// <summary>
        /// durable dispatch executor restructuring, before AUTH: checks the caller's tenant and takes the worker's
        /// memory reservation, the wait that must precede T3-R1. It stages nothing and starts nothing. Null with a
        /// refusal when the run cannot start; nothing was delivered.
        /// </summary>
        internal Task<(PreparedProcessRun? Prepared, ScriptExecutionResult? Refusal)> PrepareOneShotAsync(
            ExecutionIdentity? executionIdentity, string sessionId, string? jobName, CancellationToken cancellationToken) =>
            PrepareAsync(executionIdentity, sessionId, jobName, resume: false, cancellationToken);

        /// <summary>
        /// durable dispatch executor restructuring, inside the authorized delegate only: stages the admitted text and
        /// runs it in one one-shot child process. There is no warm runner, no fallback and no resume. The
        /// <paramref name="observation"/> reports whether the child started and whether its exit was confirmed.
        /// The child receives <paramref name="includes"/>, the manifest admission bound, on stdin and verifies every
        /// included script against it before that script runs.
        /// </summary>
        internal async Task<ScriptExecutionResult> RunPreparedOneShotAsync(
            PreparedProcessRun prepared,
            string scriptText,
            ArtifactBinding includes,
            string sessionId,
            string? jobName,
            ExecutionIdentity? executionIdentity,
            IReadOnlyDictionary<string, string>? variableOverrides,
            ProcessRunObservation observation,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(prepared);
            ArgumentNullException.ThrowIfNull(includes);
            ArgumentNullException.ThrowIfNull(observation);
            using var staged = await StageAsync(prepared, scriptText, executionIdentity, jobName, cancellationToken);
            return await RunProcessAsync(
                staged.ScriptFile, sessionId, cancellationToken, jobName, queueWaitMs: 0,
                variableOverrides, resume: false, staged.EnvelopeFile, prepared.IdentityKey,
                prepared.WorkerGrantBytes, prepared.BackedByBufferManager, prepared.TenantPartition, observation,
                includes.Artifacts);
        }

        private async Task<(PreparedProcessRun? Prepared, ScriptExecutionResult? Refusal)> PrepareAsync(
            ExecutionIdentity? executionIdentity, string? sessionId, string? jobName, bool resume, CancellationToken cancellationToken)
        {
            // The authoritative tenant (from the caller identity the parent signs) partitions warm
            // runner pools and session storage. A malformed tenant never reaches a worker.
            if (!TryResolveTenantPartition(executionIdentity, out var tenantPartition))
                return (null, new ScriptExecutionResult(false, 0, "Caller identity tenant is not valid.", SessionId: sessionId));

            if (resume && FindLegacySessionForTenantResume(tenantPartition, sessionId) is not null)
            {
                // Never adopt shared pre-0.24 session state into a tenant: the run fails with a
                // diagnostic and the legacy directory is left exactly as it was.
                return (null, new ScriptExecutionResult(false, 0, LegacySessionResumeRefusedMessage, SessionId: sessionId));
            }

            var workerGrantBytes = ResolveWorkerMemoryGrantBytes();
            IDisposable? workerReservation = null;
            if (_bufferManager is not null && workerGrantBytes > 0)
            {
                var reservationSession = $"worker-{jobName ?? sessionId ?? Guid.NewGuid().ToString("N")}";
                try
                {
                    workerReservation = await _bufferManager.ReserveMemoryAsync(
                        reservationSession, workerGrantBytes, cancellationToken, owner: this);
                }
                catch (OperationCanceledException)
                {
                    return (null, new ScriptExecutionResult(false, 0, "Job execution was cancelled or timed out.", SessionId: sessionId));
                }
                catch (TimeoutException ex)
                {
                    return (null, new ScriptExecutionResult(false, 0, SecretRedactor.Redact(ex.Message), SessionId: sessionId));
                }
            }

            // R1: an identity-bound run gets a fresh single-run key. The child verifies its envelope
            // with that key alone and never receives a long-lived signing secret, so no
            // configuration is needed and a leaked key forges nothing outside this run.
            var identityKey = executionIdentity is null ? null : ProcessCallerIdentityEnvelope.CreateRunKey();
            return (new PreparedProcessRun(tenantPartition, workerGrantBytes, workerReservation, identityKey), null);
        }

        private async Task<StagedProcessRun> StageAsync(
            PreparedProcessRun prepared, string scriptText, ExecutionIdentity? executionIdentity, string? jobName,
            CancellationToken cancellationToken)
        {
            CleanupOldTempScripts(force: false);

            // Isolate each job's temp script and caller identity envelope in a dedicated per-run directory
            // so child snapshot cleanup stays scoped to this run and does not walk shared %TEMP%.
            var runDir = JobRunFolders.NewPath();
            Directory.CreateDirectory(runDir);
            var staged = new StagedProcessRun(runDir, Path.Combine(runDir, "job.etlsql"));
            try
            {
                // Protect the directory before writing either the script or its signed identity.
                var protector = new OsLocalStoreProtector();
                protector.ProtectDirectory(
                    runDir, LocalVaultProtectionScope.CurrentUser, serviceIdentity: null);
                staged.Owner = JobRunFolders.Claim(runDir);
                var scriptBytes = Encoding.UTF8.GetBytes(scriptText);
                await File.WriteAllBytesAsync(staged.ScriptFile, scriptBytes, cancellationToken);

                if (executionIdentity is not null)
                {
                    staged.WriteEnvelope = async ct =>
                    {
                        var scriptHash = ProcessCallerIdentityEnvelope.ComputeScriptHash(scriptBytes);
                        var signedEnvelope = ProcessCallerIdentityEnvelope.Create(
                            executionIdentity, jobName, scriptHash, prepared.IdentityKey!, privateRunDirectory: runDir);
                        var path = Path.Combine(runDir, "caller.tok");
                        await File.WriteAllTextAsync(path, signedEnvelope, Encoding.UTF8, ct);
                        protector.ProtectFile(
                            path, LocalVaultProtectionScope.CurrentUser, serviceIdentity: null);
                        return path;
                    };
                    await staged.RewriteEnvelopeAsync(cancellationToken);
                }

                return staged;
            }
            catch
            {
                staged.Dispose();
                throw;
            }
        }

        internal int ResolveHostMemoryCeilingMB()
        {
            if (_bufferManager is IMemoryGrantArbiter arbiter)
            {
                return arbiter.TotalBudgetBytes > 0
                    ? (int)Math.Clamp(arbiter.TotalBudgetBytes / (1024L * 1024L), 1, int.MaxValue)
                    : 0;
            }

            if (_configuration is not null)
                return DefaultThresholds.ResolveGlobalMemoryGrantMB(_configuration);

            return 0;
        }

        internal int ResolveWorkerMemoryGrantMB()
        {
            int hostGlobalMB = ResolveHostMemoryCeilingMB();
            int operatorGrantMB = _configuration is not null
                ? DefaultThresholds.OperatorMemoryGrantMB(_configuration)
                : 256;

            if (_options.WorkerMemoryGrantMB > 0)
            {
                return hostGlobalMB > 0
                    ? Math.Min(_options.WorkerMemoryGrantMB, hostGlobalMB)
                    : _options.WorkerMemoryGrantMB;
            }

            int maxWorkers = _configuration?.GetValue<int?>("Orchestration:JobThrottle:MaxConcurrentJobs")
                ?? _configuration?.GetValue<int?>("Jobs:MaxConcurrentJobs")
                ?? 0;
            if (maxWorkers <= 0)
                maxWorkers = Math.Max(1, Environment.ProcessorCount / 2);

            if (hostGlobalMB > 0)
            {
                int fairShareMB = Math.Max(1, hostGlobalMB / Math.Max(2, maxWorkers));
                return operatorGrantMB > 0 ? Math.Min(operatorGrantMB, fairShareMB) : fairShareMB;
            }

            return Math.Max(0, operatorGrantMB);
        }

        internal long ResolveWorkerMemoryGrantBytes() => (long)ResolveWorkerMemoryGrantMB() * 1024L * 1024L;

        /// <summary>Marks a process as an Orchestrator worker; diagnostics only.</summary>
        internal const string OrchestratorWorkerEnvironmentName = ETL_SQL.Common.WorkerConfigurationBoundary.WorkerMarkerEnvironmentName;

        /// <summary>Pool and storage partition for runs that carry no tenant.</summary>
        internal const string UnscopedTenantPartition = WorkerSessionRoots.UnscopedTenantPartition;

        /// <summary>Default leaf name of the tenant session root, a sibling of the legacy root.</summary>
        internal const string TenantSessionRootSuffix = WorkerSessionRoots.TenantSessionRootSuffix;

        internal const string LegacySessionResumeRefusedMessage =
            "This session was saved before v0.24.0 in storage shared by all tenants, and is not resumed " +
            "into a tenant. Run the job again from the start; the old session is kept unchanged.";

        /// <summary>
        /// Resolves the partition for a run. Runs without a tenant share the unscoped partition (and
        /// the legacy session root); a tenant must be a valid <see cref="ETL_SQL.Core.Multitenancy.TenantId"/>,
        /// which is lowercase and path-safe, so two tenants can never map to one partition.
        /// </summary>
        internal static bool TryResolveTenantPartition(ExecutionIdentity? identity, out string partition)
        {
            partition = UnscopedTenantPartition;
            if (identity is null || string.IsNullOrWhiteSpace(identity.TenantId))
                return true;
            if (!ETL_SQL.Core.Multitenancy.TenantId.TryParse(identity.TenantId, out var tenant))
                return false;
            partition = tenant.Value;
            return true;
        }

        /// <summary>The session root every unscoped run (and every pre-0.24 run) used.</summary>
        internal string ResolveLegacySessionRoot() => WorkerSessionRoots.ResolveLegacySessionRoot(_configuration);

        /// <summary>Root of the per-tenant session partitions (see <see cref="WorkerSessionRoots"/>).</summary>
        internal string ResolveTenantSessionsRoot() => WorkerSessionRoots.ResolveTenantSessionsRoot(_configuration);

        /// <summary>The session root a worker for <paramref name="tenantPartition"/> uses.</summary>
        internal string? ResolveTenantSessionRoot(string tenantPartition) =>
            WorkerSessionRoots.ResolveTenantSessionRoot(_configuration, tenantPartition);

        /// <summary>
        /// For a tenant resume: the legacy session directory with this id, when the tenant's own
        /// partition has none. Read-only; nothing is moved, copied or deleted.
        /// </summary>
        internal string? FindLegacySessionForTenantResume(string tenantPartition, string? sessionId)
        {
            if (tenantPartition == UnscopedTenantPartition || string.IsNullOrWhiteSpace(sessionId))
                return null;
            if (sessionId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || sessionId is "." or "..")
                return null;
            var tenantRoot = ResolveTenantSessionRoot(tenantPartition)!;
            if (File.Exists(Path.Combine(tenantRoot, sessionId, "metadata.db")))
                return null;
            var legacyDir = Path.Combine(ResolveLegacySessionRoot(), sessionId);
            return File.Exists(Path.Combine(legacyDir, "metadata.db")) ? legacyDir : null;
        }

        // Internal for tests: proves no identity-signing secret is ever handed to a child.
        internal Dictionary<string, string> BuildChildHostEnvironment(
            string tenantPartition = UnscopedTenantPartition, DateTimeOffset? now = null)
        {
            var childEnv = WorkerEnvironment.Project();
            if (_options.RequireToolUseGrants || _configuration?.GetValue<bool>("Governance:Tools:RequireUseGrants") == true)
                childEnv["Governance__Tools__RequireUseGrants"] = "true";

            // The child's own Orchestrator store binds the run's tenant (EngineRunner looks the job
            // up by tenant and name), so it needs the parent's store location. It never needs a
            // signing secret: identity arrives as a per-run envelope and key (R1).
            if (_configuration is not null)
            {
                foreach (var (cfgKey, envKey) in new[]
                         {
                             ("Orchestrator:DatabasePath", "Orchestrator__DatabasePath"),
                             ("Orchestrator:Database:Provider", "Orchestrator__Database__Provider"),
                             ("Orchestrator:Database:ConnectionString", "Orchestrator__Database__ConnectionString"),
                             ("Engine:SpillRoot", "Engine__SpillRoot"),
                             ("Engine:SpillMinimumFreeDiskMB", "Engine__SpillMinimumFreeDiskMB"),
                             // Prefer the current catalog root key when both keys are configured.
                             ("Governance:Tools:OsStoreRoot", "Governance__Tools__LocalRoot"),
                             ("Governance:Tools:LocalRoot", "Governance__Tools__LocalRoot"),
                             ("Governance:Tools:Provider", "Governance__Tools__Provider"),
                             ("Governance:Tools:OwnershipMode", "Governance__Tools__OwnershipMode"),
                             ("Governance:Tools:ServiceIdentity", "Governance__Tools__ServiceIdentity"),
                             ("Governance:Tools:ValidateOwnership", "Governance__Tools__ValidateOwnership"),
                             ("Governance:Tools:ArtifactRoot", "Governance__Tools__ArtifactRoot"),
                             ("Governance:Tools:RequireArtifactApproval", "Governance__Tools__RequireArtifactApproval"),
                             ("Tools:AllowNativeToolsForTenants", "Tools__AllowNativeToolsForTenants"),
                             ("Tools:Limits:RequiredIsolationProfile", "Tools__Limits__RequiredIsolationProfile"),
                             ("Session:Root", "Session__Root"),
                             ("Session:PersistenceDefault", "Session__PersistenceDefault"),
                             ("Orchestration:ResourceManagement:SystemMemoryFloorMB", "Orchestration__ResourceManagement__SystemMemoryFloorMB")
                         })
                {
                    var val = _configuration[cfgKey];
                    if (!string.IsNullOrWhiteSpace(val))
                        childEnv[envKey] = val;
                }
            }

            // COMPAT_BREAK: 0.24 — a tenant's sessions live in that tenant's own partition. The
            // worker is pointed at it explicitly, so it never falls back to the shared root.
            var tenantSessionRoot = ResolveTenantSessionRoot(tenantPartition);
            if (tenantSessionRoot is not null)
            {
                Directory.CreateDirectory(tenantSessionRoot);
                childEnv["Session__Root"] = tenantSessionRoot;
            }

            int workerGrantMB = ResolveWorkerMemoryGrantMB();
            if (workerGrantMB > 0)
            {
                childEnv["Engine__TotalMemoryGrantMB"] = workerGrantMB.ToString(CultureInfo.InvariantCulture);
                childEnv["Orchestration__ResourceManagement__MaxGlobalMemoryMB"] = workerGrantMB.ToString(CultureInfo.InvariantCulture);

                int operatorGrantMB = _configuration is not null
                    ? DefaultThresholds.OperatorMemoryGrantMB(_configuration)
                    : 256;
                int boundedOperatorGrantMB = operatorGrantMB > 0
                    ? Math.Min(operatorGrantMB, workerGrantMB)
                    : workerGrantMB;
                childEnv["Engine__OperatorMemoryGrantMB"] = boundedOperatorGrantMB.ToString(CultureInfo.InvariantCulture);
            }

            // Which catalog entries without an access list a run in this partition may use. The
            // worker admits none of them when this value is missing.
            childEnv["Governance__Connections__LegacyAdmission"] = Governance.CredentialAdmission.LegacyCatalogAdmissionPolicy
                .Decide(_configuration, tenantPartition, now ?? DateTimeOffset.UtcNow).Admission.Serialize();

            childEnv[OrchestratorWorkerEnvironmentName] = "1";
            return childEnv;
        }

        internal void ApplyChildHostEnvironment(ProcessStartInfo psi, string tenantPartition) =>
            ApplyWorkerEnvironment(psi, BuildChildHostEnvironment(tenantPartition));

        internal static void ApplyWorkerEnvironment(ProcessStartInfo psi, IReadOnlyDictionary<string, string>? outputs)
        {
            RemoveInheritedParentSecrets(psi);
            if (outputs is null) return;
            foreach (var (key, value) in outputs)
                psi.Environment[key] = value;
            psi.Environment[OrchestratorWorkerEnvironmentName] = "1";
        }

        /// <summary>
        /// Service secrets a worker never needs, by environment name or configuration path. A worker
        /// runs user script text, so anything it inherits can be read by that script. Parent outputs are applied after stripping.
        /// </summary>
        // COMPAT_BREAK: 0.24 — Orchestrator workers no longer inherit ETL_SQL_MASTER_PASSWORD.
        internal static readonly IReadOnlyList<string> WithheldParentSecretNames =
        [
            "ETL_SQL_MASTER_PASSWORD",
            "ETLSQL_QUEUE_WAIT_MS",
            ProcessCallerIdentityEnvelope.EnvRequired,
            ProcessCallerIdentityEnvelope.EnvFile,
            ProcessCallerIdentityEnvelope.EnvJobId,
            ProcessCallerIdentityEnvelope.EnvKey,
            "ETLSQL_VIEWER_CONTEXT_HMAC_KEY",
            "ETLSQL_TENANT_RECIPIENT_PASSPHRASE",
            "Portal:Jwt:Secret",
            "Portal:Jwt:PreviousSecrets",
            "Portal:FirstRun:AdminPassword",
            "Orchestrator:ApiKey",
            "Orchestrator:PreviousApiKeys",
            "Portal:Orchestrator:ApiKey",
            .. ProcessCallerIdentityEnvelope.ParentSigningSecretEnvironmentNames,
        ];

        /// <summary>
        /// Strip service secrets, signing secrets and parent-only directory credentials from the
        /// inherited environment before spawning a child that can execute user scripts.
        /// </summary>
        internal static void RemoveInheritedParentSecrets(ProcessStartInfo psi)
        {
            var lookupPrefix = ScheduledToolPrincipalRequest.ConfigurationSection + ":";
            foreach (var key in psi.Environment.Keys.ToArray())
            {
                // Both configuration separators are accepted by the environment provider, and
                // a configuration path may itself contain array/child segments (Previous*:0).
                var normalized = key.Replace("__", ":", StringComparison.Ordinal);
                var withheld = WithheldParentSecretNames.Any(name =>
                {
                    var candidate = name.Replace("__", ":", StringComparison.Ordinal);
                    return normalized.Equals(candidate, StringComparison.OrdinalIgnoreCase)
                        || normalized.StartsWith(candidate + ":", StringComparison.OrdinalIgnoreCase);
                });
                // Same rule the worker applies to its own configuration sources (R1).
                if (withheld || WorkerEnvironment.IsConfiguration(normalized)
                    || normalized.StartsWith(lookupPrefix, StringComparison.OrdinalIgnoreCase)
                    || ETL_SQL.Common.WorkerConfigurationBoundary.IsPrivileged(normalized))
                    psi.Environment.Remove(key);
            }
        }

        private void CleanupOldTempScripts(bool force)
        {
            var now = DateTime.UtcNow;
            lock (CleanupLock)
            {
                if (!force && now - _lastTempScriptCleanupUtc < TimeSpan.FromHours(1))
                    return;

                _lastTempScriptCleanupUtc = now;
            }

            JobRunFolders.RemoveAbandoned(log: message => _logger.LogInformation("{Message}", message));
            try
            {
                var cutoff = now - TimeSpan.FromHours(24);
                foreach (var pattern in new[] { "etlsql-job-*.etlsql", "etlsql-identity-*.tok" })
                {
                    foreach (var path in Directory.EnumerateFiles(Path.GetTempPath(), pattern, SearchOption.TopDirectoryOnly))
                    {
                        try
                        {
                            var lastWrite = File.GetLastWriteTimeUtc(path);
                            if (lastWrite < cutoff)
                                File.Delete(path);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogDebug(ex, "Unable to delete stale Orchestrator job temp file {Path}", path);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Unable to enumerate stale Orchestrator job temp scripts.");
            }
        }

        private static async Task<WorkerReport?> ReadReportAsync(Stream pipe, CancellationToken ct)
        {
            try { return await WorkerReport.ReadAsync(pipe, ct); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or ObjectDisposedException)
            {
                return null;
            }
        }

        private async Task<ScriptExecutionResult> RunProcessAsync(
            string scriptFile,
            string? sessionId,
            CancellationToken ct,
            string? jobName = null,
            long queueWaitMs = 0,
            IReadOnlyDictionary<string, string>? variableOverrides = null,
            bool resume = false,
            string? envelopeFile = null,
            string? identityKey = null,
            long reservedMemoryBytes = 0,
            bool backedByBufferManager = false,
            string tenantPartition = UnscopedTenantPartition,
            ProcessRunObservation? observation = null,
            IReadOnlyList<BoundArtifact>? includes = null,
            JobId jobId = default,
            bool jobStateRefused = false,
            Action<WorkerReport>? receiveReport = null)
        {
            var exePath = ResolveExecutablePath();
            // Variable values and the run's identity key go to the child on stdin, never in argv
            // (listable by other local users) or the environment. The payload is never logged.
            // The flag is added only when there is something to send, so a run without inputs keeps
            // exactly the arguments an operator's ArgumentsTemplate produces.
            var runInputs = BuildRunInputs(variableOverrides, identityKey, queueWaitMs, includes, jobId, jobStateRefused,
                jobId.IsAssigned ? jobName : null);
            using var reportPipe = receiveReport is null ? null : new System.IO.Pipes.AnonymousPipeServerStream(
                System.IO.Pipes.PipeDirection.In, HandleInheritability.Inheritable);
            if (reportPipe is not null)
                runInputs = runInputs with { ReportPipe = reportPipe.GetClientHandleAsString() };
            var hasRunInputs = HasRunInputs(runInputs);
            var inputsPayload = hasRunInputs ? runInputs.Serialize() : string.Empty;
            var argList = BuildArguments(
                scriptFile, sessionId, _options.ArgumentsTemplate, inputsOnStdin: hasRunInputs, resume: resume);

            _logger.LogInformation(
                "Spawning job process: {Exe} ({ArgumentCount} arguments; {OverrideCount} variable overrides).",
                exePath, argList.Count, variableOverrides?.Count ?? 0);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (_options.TimeoutSeconds > 0)
                cts.CancelAfter(TimeSpan.FromSeconds(_options.TimeoutSeconds));

            // Pass arguments through ArgumentList (not a single concatenated string) so the
            // runtime quotes/escapes each token. This prevents argument injection from a
            // hostile sessionId (e.g. one containing a quote) smuggling extra CLI flags into
            // the child ETL-SQL process.
            var psi = new ProcessStartInfo(exePath)
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(exePath) ?? Directory.GetCurrentDirectory()
            };
            ApplyChildHostEnvironment(psi, tenantPartition);
            if (!string.IsNullOrWhiteSpace(envelopeFile))
            {
                psi.EnvironmentVariables[ProcessCallerIdentityEnvelope.EnvRequired] = "1";
                psi.EnvironmentVariables[ProcessCallerIdentityEnvelope.EnvFile] = envelopeFile;
                if (!string.IsNullOrWhiteSpace(jobName))
                    psi.EnvironmentVariables[ProcessCallerIdentityEnvelope.EnvJobId] = jobName;
                // The run's key travels in the stdin payload, not here.
            }
            foreach (var arg in argList)
                psi.ArgumentList.Add(arg);

            using var process = new Process { StartInfo = psi, EnableRaisingEvents = true };

            var stdout = new StringBuilder();
            var stderr = new StringBuilder();

            process.OutputDataReceived += (_, e) => { if (e.Data != null) stdout.AppendLine(e.Data); };
            process.ErrorDataReceived += (_, e) => { if (e.Data != null) stderr.AppendLine(e.Data); };

            process.Start();
            reportPipe?.DisposeLocalCopyOfClientHandle();
            if (observation is not null) observation.ChildStarted = true;
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            // Hand over the run inputs, then close stdin: jobs are unattended, so the child reads
            // end-of-file after the payload and never blocks on a prompt.
            await WriteRunInputsAsync(process, inputsPayload, cts.Token);

            _tracker.Register(process.Id, scriptFile, reservedMemoryBytes, backedByBufferManager);
            _logger.LogDebug("Job process PID={Pid} started for {Script}", process.Id, scriptFile);

            try
            {
                var reportTask = reportPipe is null ? null : ReadReportAsync(reportPipe, cts.Token);
                await process.WaitForExitAsync(cts.Token);
                if (observation is not null) observation.ChildExited = true;
                if (reportTask is not null && process.ExitCode == 0 && await reportTask is { } report)
                    receiveReport!(report);
            }
            catch (OperationCanceledException)
            {
                _logger.LogWarning("Job process PID={Pid} timed out or was cancelled — killing.", process.Id);
                StopCancelledProcess(process);
                if (observation is not null) observation.ChildExited = HasExited(process);
                return new ScriptExecutionResult(false, 0, "Job execution was cancelled or timed out.");
            }
            finally
            {
                _tracker.Unregister(process.Id);
            }

            long peakMemory = 0;
            double cpuSeconds = 0;
            try
            {
                // Capture metrics before disposing
                peakMemory = process.PeakWorkingSet64;
                cpuSeconds = process.TotalProcessorTime.TotalSeconds;
            }
            catch (Exception ex) when (IsProcessStateException(ex))
            {
                _logger.LogDebug(ex, "Job process PID={Pid} metrics were unavailable after exit.", process.Id);
            }

            var exitCode = process.ExitCode;
            _logger.LogInformation("Job process PID={Pid} exited with code {ExitCode}. CPU: {Cpu}s, Peak RAM: {Mem} bytes",
                process.Id, exitCode, cpuSeconds, peakMemory);

            // Many CLIs write progress info to stderr even on success; only escalate to Error
            // when the process also exited non-zero, otherwise log at Info to avoid alert noise.
            if (stderr.Length > 0)
            {
                if (exitCode != 0)
                    _logger.LogError("Job process PID={Pid} stderr (exit {ExitCode}): {Stderr}", process.Id, exitCode, stderr.ToString().Trim());
                else
                    _logger.LogInformation("Job process PID={Pid} stderr (exit 0): {Stderr}", process.Id, stderr.ToString().Trim());
            }

            var result = ParseResult(exitCode, stdout.ToString(), stderr.ToString(), peakMemory, cpuSeconds, out var envelopeRead, process.Id);
            if (!envelopeRead && exitCode != 0)
                _logger.LogWarning("{Message}", result.ErrorMessage);
            if (observation is not null) observation.EnvelopeRead = envelopeRead;
            return result;
        }

        /// <summary>
        /// Pools never cross tenants: the authoritative tenant partition is part of the key (and the
        /// tenant's session root is part of the environment fingerprint), and each runner process
        /// serves one job only (<see cref="WarmRunnerPool"/>).
        /// </summary>
        internal static string BuildWarmRunnerPoolKey(
            string tenantPartition,
            string exePath,
            int poolSize,
            int startupTimeoutSeconds,
            IReadOnlyDictionary<string, string> childEnv)
        {
            var envFingerprint = childEnv.Count == 0
                ? string.Empty
                : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                    Encoding.UTF8.GetBytes(string.Join(";", childEnv.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}={kv.Value}")))))[..16];
            return $"{tenantPartition}|{Path.GetFullPath(exePath)}|{Math.Max(1, poolSize)}|{Math.Max(1, startupTimeoutSeconds)}|{envFingerprint}";
        }

        /// <summary>Whether the process is confirmed to have exited; false when that cannot be read.</summary>
        private bool HasExited(Process process)
        {
            try
            {
                return process.HasExited;
            }
            catch (Exception ex) when (IsProcessStateException(ex))
            {
                _logger.LogDebug(ex, "Job process exit could not be confirmed.");
                return false;
            }
        }

        private static bool IsProcessStateException(Exception ex) =>
            ex is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception;

        /// <summary>Stops a timed-out or cancelled job process; each step tolerates an exited process.</summary>
        private void StopCancelledProcess(Process process)
        {
            void Step(Action action, string what)
            {
                try
                {
                    action();
                }
                catch (Exception ex) when (IsProcessStateException(ex))
                {
                    _logger.LogDebug(ex, "Job process cleanup step '{Step}' skipped: the process has already exited.", what);
                }
            }

            Step(process.CancelOutputRead, "cancel stdout");
            Step(process.CancelErrorRead, "cancel stderr");
            Step(() => process.Kill(entireProcessTree: true), "kill");
            Step(() => process.WaitForExit(2000), "wait");
        }

        internal static bool HasRunInputs(WorkerRunInputs inputs) =>
            inputs.ReportPipe is not null || inputs.Variables.Count > 0 || inputs.IdentityKey is not null || inputs.QueueWaitMs > 0 || inputs.Includes is not null
            || inputs.JobId.IsAssigned;

        internal static WorkerRunInputs BuildRunInputs(
            IReadOnlyDictionary<string, string>? variableOverrides, string? identityKey, long queueWaitMs = 0,
            IReadOnlyList<BoundArtifact>? includes = null, JobId jobId = default, bool jobStateRefused = false,
            string? jobName = null)
        {
            var variables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, value) in variableOverrides ?? new Dictionary<string, string>())
            {
                if (string.IsNullOrWhiteSpace(name))
                    throw new ArgumentException("Variable override name cannot be null or whitespace.");
                if (!WorkerRunInputs.IsValidVariableName(name))
                    throw new ArgumentException($"Invalid variable override name: '{LogSanitizer.Clean(name)}'");
                if (!variables.TryAdd(WorkerRunInputs.NormalizeVariableName(name), value ?? string.Empty))
                    throw new ArgumentException($"Duplicate variable override name: '{LogSanitizer.Clean(name)}'");
            }
            return new WorkerRunInputs(variables, string.IsNullOrWhiteSpace(identityKey) ? null : identityKey,
                checked((int)queueWaitMs), includes, jobId, jobStateRefused, jobName);
        }

        private async Task WriteRunInputsAsync(Process process, string payload, CancellationToken ct)
        {
            try
            {
                if (payload.Length == 0)
                    return;
                await process.StandardInput.WriteAsync(payload.AsMemory(), ct);
                await process.StandardInput.FlushAsync(ct);
            }
            catch (IOException)
            {
                // The child exited before reading its inputs (start-up failure). Its exit code and
                // stderr say why; the payload itself is never logged.
                _logger.LogWarning("Job process PID={Pid} closed its input before the run inputs were written.", process.Id);
            }
            catch (OperationCanceledException)
            {
                // The wait that follows sees the same cancellation and kills the process tree.
                _logger.LogDebug("Run inputs for job process PID={Pid} not written: the run was cancelled.", process.Id);
            }
            finally
            {
                try
                {
                    process.StandardInput.Close();
                }
                catch (IOException ex)
                {
                    _logger.LogDebug(ex, "Job process PID={Pid} had already closed its input.", process.Id);
                }
            }
        }

        internal const string WarmRunnerHandoffFailedMessage =
            "The warm runner stopped after it received the script, so the run may have applied some of its effects. " +
            "It was not run again. Check the target systems before you run the job again.";

        private async Task<ScriptExecutionResult> RunWarmProcessAsync(
            string scriptFile,
            string? sessionId,
            CancellationToken ct,
            string? jobName,
            long queueWaitMs,
            IReadOnlyDictionary<string, string>? variableOverrides,
            bool resume,
            string? envelopeFile = null,
            string? identityKey = null,
            long reservedMemoryBytes = 0,
            bool backedByBufferManager = false,
            string tenantPartition = UnscopedTenantPartition,
            JobId jobId = default,
            bool jobStateRefused = false)
        {
            var exePath = ResolveExecutablePath();
            var childEnv = BuildChildHostEnvironment(tenantPartition);

            var key = BuildWarmRunnerPoolKey(
                tenantPartition, exePath, _options.WarmRunnerPoolSize, _options.WarmRunnerStartupTimeoutSeconds, childEnv);
            var pool = WarmRunnerPools.GetOrAdd(key, _ => new WarmRunnerPool(
                exePath,
                Math.Max(1, _options.WarmRunnerPoolSize),
                TimeSpan.FromSeconds(Math.Max(1, _options.WarmRunnerStartupTimeoutSeconds)),
                _tracker,
                _logger,
                childEnv));

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (_options.TimeoutSeconds > 0)
                cts.CancelAfter(TimeSpan.FromSeconds(_options.TimeoutSeconds));

            try
            {
                return await pool.ExecuteAsync(
                    new WarmRunnerRequest(
                        Guid.NewGuid().ToString("N"),
                        scriptFile,
                        sessionId,
                        jobName,
                        queueWaitMs,
                        _options.WarmRunnerBatchSize,
                        variableOverrides,
                        resume,
                        envelopeFile,
                        identityKey,
                        jobId,
                        jobStateRefused),
                    cts.Token,
                    reservedMemoryBytes,
                    backedByBufferManager);
            }
            catch (OperationCanceledException)
            {
                return new ScriptExecutionResult(false, 0, "Job execution was cancelled or timed out.");
            }
        }

        internal static ScriptExecutionResult ParseResult(int exitCode, string stdout, string stderr, long peakMemory, double cpuSeconds) =>
            ParseResult(exitCode, stdout, stderr, peakMemory, cpuSeconds, out _);

        /// <param name="envelopeRead">Whether the result came from the child's own JSON envelope rather than from its
        /// exit code alone.</param>
        internal static ScriptExecutionResult ParseResult(
            int exitCode, string stdout, string stderr, long peakMemory, double cpuSeconds, out bool envelopeRead, int? processId = null)
        {
            envelopeRead = false;
            // ETL-SQL.exe with --json writes a JSON envelope as the LAST non-empty line
            var lines = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            for (int i = lines.Length - 1; i >= 0; i--)
            {
                var line = lines[i].Trim();
                if (!line.StartsWith("{")) continue;

                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;

                    bool success;
                    if (root.TryGetProperty("success", out var s))
                    {
                        success = s.GetBoolean();
                    }
                    else if (root.TryGetProperty("type", out var type) &&
                             string.Equals(type.GetString(), "done", StringComparison.OrdinalIgnoreCase) &&
                             root.TryGetProperty("exitCode", out var doneExitCode))
                    {
                        success = doneExitCode.GetInt32() == 0;
                    }
                    else
                    {
                        success = exitCode == 0;
                    }

                    // The envelope is the process's own account, and script output shares its stdout. A
                    // process killed after the script printed an envelope-shaped line (an OOM kill, for
                    // one) leaves that line last. The engine writes success only with exit 0 and states
                    // the exit code it returns, so an envelope that disagrees with the real exit code
                    // did not come from a completed engine run: ignore it, counters and claims alike.
                    var declaresExit = root.TryGetProperty("exitCode", out var declaredExit)
                        && declaredExit.ValueKind == JsonValueKind.Number;
                    if ((success && exitCode != 0) || (declaresExit && declaredExit.GetInt32() != exitCode))
                        break;

                    long rows = root.TryGetProperty("rowsProcessed", out var r) ? r.GetInt64() : 0;
                    if (root.TryGetProperty("peakMemoryBytes", out var envelopeMemory) &&
                        envelopeMemory.ValueKind == JsonValueKind.Number)
                        peakMemory = Math.Max(peakMemory, envelopeMemory.GetInt64());
                    if (root.TryGetProperty("cpuTimeSeconds", out var envelopeCpu) &&
                        envelopeCpu.ValueKind == JsonValueKind.Number)
                        cpuSeconds = Math.Max(cpuSeconds, envelopeCpu.GetDouble());
                    string? error = root.TryGetProperty("error", out var e)
                        ? LogSanitizer.Clean(SecretRedactor.Redact(e.GetString()))
                        : null;
                    // The CLI writes its error to stderr and then emits a metrics-only done packet.
                    // Reading that packet must not discard the reason the process failed.
                    if (!success && string.IsNullOrWhiteSpace(error))
                    {
                        var diagnostic = LogSanitizer.Clean(SecretRedactor.Redact(stderr.Trim()));
                        error = string.IsNullOrWhiteSpace(diagnostic)
                            ? $"Process exited with code {exitCode}."
                            : diagnostic;
                    }
                    string? session = root.TryGetProperty("sessionId", out var sid) ? sid.GetString() : null;

                    // Data-quality outcomes (absent on older runners → defaults of 0/null).
                    long quarantined = root.TryGetProperty("rowsQuarantined", out var q) && q.ValueKind == JsonValueKind.Number
                        ? q.GetInt64() : 0;
                    long warned = root.TryGetProperty("rowsWarned", out var w) && w.ValueKind == JsonValueKind.Number
                        ? w.GetInt64() : 0;
                    long? validated = root.TryGetProperty("rowsValidated", out var v) && v.ValueKind == JsonValueKind.Number
                        ? v.GetInt64() : null;
                    string? dqFailures = root.TryGetProperty("dataQualityFailures", out var dq) && dq.ValueKind == JsonValueKind.String
                        ? dq.GetString() : null;
                    var columnMetrics = ParseColumnMetrics(root);
                    var targetWriteMetrics = ParseTargetWriteMetrics(root);
                    var ruleFailures = ParseRuleFailures(root);
                    var statementMetrics = ParseStatementMetrics(root);
                    long totalSpillReadBytes = root.TryGetProperty("totalSpillReadBytes", out var spillReadEl)
                        && spillReadEl.ValueKind == JsonValueKind.Number
                        ? Math.Max(0, spillReadEl.GetInt64())
                        : -1;
                    long totalSpilledBytes = root.TryGetProperty("totalSpilledBytes", out var spilledEl)
                        && spilledEl.ValueKind == JsonValueKind.Number
                        ? Math.Max(0, spilledEl.GetInt64())
                        : -1;
                    var retryAllowed = !root.TryGetProperty("retryAllowed", out var retry)
                        || retry.ValueKind != JsonValueKind.False;

                    envelopeRead = true;
                    return new ScriptExecutionResult(
                        success, rows, error, peakMemory, cpuSeconds, session, quarantined, warned, dqFailures,
                        columnMetrics, ruleFailures, statementMetrics, retryAllowed,
                        totalSpillReadBytes, totalSpilledBytes, CountersAvailable: true,
                        TargetWriteMetrics: targetWriteMetrics, RowsValidated: validated);
                }
                catch (JsonException)
                {
                    // Script output that only looks like JSON is not the envelope: try the line above it.
                    continue;
                }
            }

            // No parseable JSON envelope — fall back to exit code
            bool hostSampled = peakMemory > 0 || cpuSeconds > 0;
            if (exitCode == 0)
                return new ScriptExecutionResult(true, 0, null, peakMemory, cpuSeconds, CountersAvailable: hostSampled);

            var stdoutText = LogSanitizer.Clean(SecretRedactor.Redact(stdout.Trim()));
            var stderrText = LogSanitizer.Clean(SecretRedactor.Redact(stderr.Trim()));
            var message = FormatUnexpectedExitMessage(exitCode, processId, stdoutText, stderrText);

            return new ScriptExecutionResult(false, 0, message, peakMemory, cpuSeconds, CountersAvailable: hostSampled);
        }

        private static string FormatUnexpectedExitMessage(int exitCode, int? processId, string? stdoutText, string? stderrText)
        {
            var prefix = processId.HasValue
                ? $"Job process (PID {processId.Value}) exited with code {exitCode}"
                : $"Process exited with code {exitCode}";

            var reason = exitCode switch
            {
                -1 => $"{prefix} without returning a result; the process was likely terminated externally (for example by another process or the OS).",
                unchecked((int)0xC000013A) => $"{prefix} (STATUS_CONTROL_C_EXIT) without returning a result; the process was terminated externally.",
                137 => $"{prefix} (SIGKILL) without returning a result; the process was terminated externally or by the OS out-of-memory killer.",
                143 => $"{prefix} (SIGTERM) without returning a result; the process was terminated externally.",
                134 => $"{prefix} (SIGABRT) without returning a result; the process aborted.",
                139 => $"{prefix} (SIGSEGV) without returning a result; the process crashed with a segmentation fault.",
                > 128 and <= 192 => $"{prefix} (signal {exitCode - 128}) without returning a result; the process was terminated externally or crashed.",
                _ when string.IsNullOrWhiteSpace(stdoutText) && string.IsNullOrWhiteSpace(stderrText) =>
                    $"{prefix} without returning a result or output; it may have been terminated externally or crashed before reporting status.",
                _ => $"{prefix} without returning a result."
            };

            var message = new StringBuilder(reason);
            if (!string.IsNullOrWhiteSpace(stdoutText))
                message.Append(" Stdout: ").Append(stdoutText);
            if (!string.IsNullOrWhiteSpace(stderrText))
                message.Append(" Stderr: ").Append(stderrText);
            return message.ToString();
        }

        private static IReadOnlyList<DataQualityColumnMetric> ParseColumnMetrics(JsonElement root)
        {
            if (!root.TryGetProperty("dataQualityColumnMetrics", out var metrics) ||
                metrics.ValueKind != JsonValueKind.Array)
            {
                return Array.Empty<DataQualityColumnMetric>();
            }

            var result = new List<DataQualityColumnMetric>();
            foreach (var item in metrics.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;

                var columnName = ReadString(item, "columnName", "ColumnName");
                if (string.IsNullOrWhiteSpace(columnName))
                    continue;

                result.Add(new DataQualityColumnMetric(
                    ReadString(item, "targetTable", "TargetTable"),
                    columnName,
                    ReadInt64(item, "totalRows", "TotalRows"),
                    ReadInt64(item, "nullRows", "NullRows"),
                    ReadDateTimeOffset(item, "maxTimestampUtc", "MaxTimestampUtc")));
            }

            return result;
        }

        private static IReadOnlyList<ETL_SQL.Core.Execution.Effects.TargetWriteRunMetric> ParseTargetWriteMetrics(JsonElement root)
        {
            if (!root.TryGetProperty("targetWriteMetrics", out var metrics) ||
                metrics.ValueKind != JsonValueKind.Array)
            {
                return Array.Empty<ETL_SQL.Core.Execution.Effects.TargetWriteRunMetric>();
            }

            var result = new List<ETL_SQL.Core.Execution.Effects.TargetWriteRunMetric>();
            foreach (var item in metrics.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var targetKey = ReadString(item, "targetKey", "TargetKey");
                if (string.IsNullOrWhiteSpace(targetKey)) continue;
                long? rowsWritten = null;
                if (item.TryGetProperty("rowsWritten", out var rw) && rw.ValueKind == JsonValueKind.Number)
                    rowsWritten = rw.GetInt64();
                else if (item.TryGetProperty("RowsWritten", out var rwP) && rwP.ValueKind == JsonValueKind.Number)
                    rowsWritten = rwP.GetInt64();
                long? rowsQuarantined = null;
                if (item.TryGetProperty("rowsQuarantined", out var rq) && rq.ValueKind == JsonValueKind.Number)
                    rowsQuarantined = rq.GetInt64();
                else if (item.TryGetProperty("RowsQuarantined", out var rqP) && rqP.ValueKind == JsonValueKind.Number)
                    rowsQuarantined = rqP.GetInt64();
                bool isReplayRun = (item.TryGetProperty("isReplayRun", out var rep) && rep.ValueKind == JsonValueKind.True)
                    || (item.TryGetProperty("IsReplayRun", out var repP) && repP.ValueKind == JsonValueKind.True);

                result.Add(new ETL_SQL.Core.Execution.Effects.TargetWriteRunMetric(
                    targetKey,
                    ReadString(item, "displayName", "DisplayName") ?? targetKey,
                    ReadString(item, "targetKind", "TargetKind") ?? "unknown",
                    rowsWritten,
                    rowsQuarantined,
                    isReplayRun));
            }
            return result;
        }

        private static IReadOnlyList<DataQualityRuleFailureMetric> ParseRuleFailures(JsonElement root)
        {
            if (!root.TryGetProperty("dataQualityRuleFailures", out var failures) ||
                failures.ValueKind != JsonValueKind.Array)
                return [];

            var result = new List<DataQualityRuleFailureMetric>();
            foreach (var item in failures.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var column = ReadString(item, "columnName", "ColumnName");
                var rule = ReadString(item, "rule", "Rule");
                var action = ReadString(item, "action", "Action");
                if (string.IsNullOrWhiteSpace(column) || string.IsNullOrWhiteSpace(rule) ||
                    string.IsNullOrWhiteSpace(action)) continue;
                result.Add(new DataQualityRuleFailureMetric(
                    ReadString(item, "targetTable", "TargetTable"), column, rule, action,
                    ReadInt64(item, "failureCount", "FailureCount"), ReadString(item, "owner", "Owner")));
            }
            return result;
        }

        internal static IReadOnlyList<StatementMetricsPayload> ParseStatementMetrics(JsonElement root)
        {
            if (!root.TryGetProperty("statementMetrics", out var metrics) ||
                metrics.ValueKind != JsonValueKind.Array)
                return [];

            try
            {
                return JsonSerializer.Deserialize<List<StatementMetricsPayload>>(
                    metrics.GetRawText(),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? [];
            }
            catch (JsonException)
            {
                // Version tolerance: malformed optional metrics must not change the run outcome.
                return [];
            }
        }

        private static string? ReadString(JsonElement item, string camelName, string pascalName)
        {
            if (item.TryGetProperty(camelName, out var camel) && camel.ValueKind == JsonValueKind.String)
                return camel.GetString();
            if (item.TryGetProperty(pascalName, out var pascal) && pascal.ValueKind == JsonValueKind.String)
                return pascal.GetString();
            return null;
        }

        private static long ReadInt64(JsonElement item, string camelName, string pascalName)
        {
            if (item.TryGetProperty(camelName, out var camel) && camel.ValueKind == JsonValueKind.Number)
                return camel.GetInt64();
            if (item.TryGetProperty(pascalName, out var pascal) && pascal.ValueKind == JsonValueKind.Number)
                return pascal.GetInt64();
            return 0;
        }

        private static DateTimeOffset? ReadDateTimeOffset(JsonElement item, string camelName, string pascalName)
        {
            var raw = ReadString(item, camelName, pascalName);
            return DateTimeOffset.TryParse(raw, out var parsed) ? parsed : null;
        }

        private string ResolveExecutablePath()
        {
            if (!string.IsNullOrWhiteSpace(_options.ExecutablePath) && File.Exists(_options.ExecutablePath))
                return _options.ExecutablePath;

            // Auto-discover: look for ETL-SQL.exe / ETL-SQL next to the current assembly
            var dir = AppDomain.CurrentDomain.BaseDirectory;
            foreach (var name in new[] { "ETL-SQL.exe", "ETL-SQL", "etl-sql.exe", "etl-sql" })
            {
                var candidate = Path.Combine(dir, name);
                if (File.Exists(candidate)) return candidate;
            }

            throw new InvalidOperationException(
                $"Could not locate ETL-SQL executable. Set 'Jobs:ExecutablePath' in appsettings.json. " +
                $"Searched in: {dir}");
        }

        internal static List<string> BuildArguments(
            string scriptFile,
            string? sessionId,
            string? argumentsTemplate,
            bool inputsOnStdin = false,
            bool resume = false)
        {
            List<string> result;
            if (!string.IsNullOrWhiteSpace(argumentsTemplate))
            {
                // Each whitespace-separated template token becomes one argument; placeholders
                // are substituted as whole values so a tokenised {SessionId} can never expand
                // into multiple arguments. Operators should not add their own quoting —
                // ArgumentList handles escaping.
                result = new List<string>();
                foreach (var token in argumentsTemplate.Split(
                             (char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                {
                    result.Add(token
                        .Replace("{ScriptFile}", scriptFile, StringComparison.Ordinal)
                        .Replace("{SessionId}", sessionId ?? string.Empty, StringComparison.Ordinal));
                }
            }
            else
            {
                result = new List<string> { "run", scriptFile, "--json" };
                if (!string.IsNullOrEmpty(sessionId))
                {
                    result.Add("--session");
                    result.Add(sessionId);
                }
            }

            // COMPAT_BREAK: 0.24 — variable values are no longer passed as --var arguments; the
            // child reads them (and the run's identity key) from stdin. Nothing value-bearing is
            // ever added to the argument list.
            if (inputsOnStdin)
                result.Add(WorkerRunInputs.CommandLineFlag);
            if (resume)
            {
                if (string.IsNullOrWhiteSpace(sessionId))
                    throw new InvalidOperationException("Named-checkpoint resume requires a session id.");
                if (!result.Any(argument =>
                        argument.Equals("--session", StringComparison.OrdinalIgnoreCase)
                        || argument.StartsWith("--session=", StringComparison.OrdinalIgnoreCase)))
                {
                    result.Add("--session");
                    result.Add(sessionId);
                }
                result.Add("--resume");
            }
            return result;
        }
    }

    public class ProcessJobExecutorOptions
    {
        /// <summary>Full path to ETL-SQL.exe. If empty, auto-discovery is attempted.</summary>
        public string? ExecutablePath { get; set; }
        /// <summary>Optional process argument template. Supports {ScriptFile} and {SessionId}; defaults to run "{ScriptFile}" --json.</summary>
        public string? ArgumentsTemplate { get; set; }
        /// <summary>Maximum seconds a job process may run before it is killed. 0 = unlimited.</summary>
        public int TimeoutSeconds { get; set; } = 3600;
        /// <summary>When true, SchedulerService uses ProcessJobExecutor instead of ScriptExecutorAdapter.</summary>
        public bool UseProcessSpawning { get; set; } = false;
        /// <summary>Require tool use grants in spawned runners, including runs without a caller envelope.</summary>
        public bool RequireToolUseGrants { get; set; }
        /// <summary>When true, ProcessJobExecutor reuses warm ETL-SQL runner processes instead of launching a fresh process per job.</summary>
        public bool UseWarmRunner { get; set; } = false;
        /// <summary>Maximum warm runner processes kept for concurrent job execution.</summary>
        public int WarmRunnerPoolSize { get; set; } = 2;
        /// <summary>Seconds to wait for a newly spawned warm runner to publish its ready handshake.</summary>
        public int WarmRunnerStartupTimeoutSeconds { get; set; } = 10;
        /// <summary>Batch size passed to warm runner execution sessions. Values less than 1 use the engine default.</summary>
        public int WarmRunnerBatchSize { get; set; } = 10000;
        /// <summary>
        /// Maximum memory grant (MB) allocated to each spawned child worker process (and reserved in
        /// the host BufferManager while active). 0 = auto fair-share bounded by host ceiling and worker concurrency.
        /// </summary>
        public int WorkerMemoryGrantMB { get; set; } = 0;
    }

    /// <summary>
    /// Pre-started runner processes for one tenant partition. Each process runs exactly one job and
    /// is then retired: a worker keeps process-wide state (static caches, the redaction registry,
    /// shared services) that is not proven clean between jobs, so a process is never reused. The
    /// pool's benefit is that the next process has already started; a replacement is spawned in
    /// the background after each job.
    /// </summary>
    // COMPAT_BREAK: 0.24 — warm runner processes are single-use (they used to serve many jobs).
    internal sealed class WarmRunnerPool : IDisposable
    {
        private int _disposed;
        private int _replacementsInFlight;
        private readonly int _poolSize;
        private readonly string _exePath;
        private readonly TimeSpan _startupTimeout;
        private readonly ChildProcessTracker _tracker;
        private readonly ILogger _logger;
        private readonly IReadOnlyDictionary<string, string>? _environmentOverrides;
        private readonly SemaphoreSlim _slots;
        private readonly ConcurrentBag<WarmRunnerClient> _idle = new();
        private readonly ConcurrentDictionary<WarmRunnerClient, byte> _all = new();

        public WarmRunnerPool(
            string exePath,
            int poolSize,
            TimeSpan startupTimeout,
            ChildProcessTracker tracker,
            ILogger logger,
            IReadOnlyDictionary<string, string>? environmentOverrides = null)
        {
            _exePath = exePath;
            _startupTimeout = startupTimeout;
            _tracker = tracker;
            _logger = logger;
            _environmentOverrides = environmentOverrides;
            _poolSize = Math.Max(1, poolSize);
            _slots = new SemaphoreSlim(_poolSize);
        }

        public async Task<ScriptExecutionResult> ExecuteAsync(
            WarmRunnerRequest request,
            CancellationToken ct,
            long reservedMemoryBytes = 0,
            bool backedByBufferManager = false)
        {
            await _slots.WaitAsync(ct);
            WarmRunnerClient? client = null;
            try
            {
                client = await RentAsync(ct);
                LastServedProcessId = client.ProcessId;
                _tracker.Register(client.ProcessId, request.ScriptFile, reservedMemoryBytes, backedByBufferManager);
                try
                {
                    return await client.ExecuteAsync(request, ct);
                }
                finally
                {
                    _tracker.Unregister(client.ProcessId);
                }
            }
            catch (OperationCanceledException)
            {
                if (client != null)
                {
                    client.Kill();
                    if (_all.TryRemove(client, out _))
                    {
                        client.Dispose();
                    }
                }
                throw;
            }
            catch
            {
                if (client != null)
                {
                    client.Kill();
                    if (_all.TryRemove(client, out _))
                    {
                        client.Dispose();
                    }
                }
                throw;
            }
            finally
            {
                // Retire the process whatever happened: it never serves a second job.
                if (client is not null)
                {
                    client.Kill();
                    if (_all.TryRemove(client, out _))
                        client.Dispose();
                    StartReplacement();
                }
                _slots.Release();
            }
        }

        /// <summary>Process that ran the most recent job; diagnostics and tests.</summary>
        internal int LastServedProcessId { get; private set; }

        private void StartReplacement()
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            if (_idle.Count + Volatile.Read(ref _replacementsInFlight) >= _poolSize) return;
            Interlocked.Increment(ref _replacementsInFlight);
            _ = Task.Run(async () =>
            {
                WarmRunnerClient? started = null;
                try
                {
                    started = await WarmRunnerClient.StartAsync(
                        _exePath, _startupTimeout, _logger, _environmentOverrides, CancellationToken.None);
                    _all[started] = 0;
                    if (Volatile.Read(ref _disposed) != 0)
                    {
                        started.Kill();
                        if (_all.TryRemove(started, out _)) started.Dispose();
                        return;
                    }
                    _idle.Add(started);
                }
                catch (Exception ex)
                {
                    // The next job starts its own process; nothing is lost but the head start.
                    _logger.LogDebug(ex, "Unable to pre-start a replacement warm runner process.");
                    if (started is not null && _all.TryRemove(started, out _))
                    {
                        started.Kill();
                        started.Dispose();
                    }
                }
                finally
                {
                    Interlocked.Decrement(ref _replacementsInFlight);
                }
            });
        }

        private async Task<WarmRunnerClient> RentAsync(CancellationToken ct)
        {
            while (_idle.TryTake(out var client))
            {
                if (client.IsUsable)
                    return client;

                if (_all.TryRemove(client, out _))
                {
                    client.Dispose();
                }
            }

            var started = await WarmRunnerClient.StartAsync(_exePath, _startupTimeout, _logger, _environmentOverrides, ct);
            _all[started] = 0;
            return started;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            foreach (var client in _all.Keys)
            {
                client.Kill();
                client.Dispose();
            }
            _all.Clear();

            _slots.Dispose();
        }
    }

    internal sealed class WarmRunnerClient : IDisposable
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        private readonly Process _process;
        private readonly StringBuilder _stderr = new();
        private bool _killed;

        private WarmRunnerClient(Process process, StringBuilder? stderr = null)
        {
            _process = process;
            if (stderr != null)
                _stderr.Append(stderr.ToString());
        }

        public int ProcessId => _process.Id;
        public bool IsUsable => !_killed && !_process.HasExited;

        public static Task<WarmRunnerClient> StartAsync(
            string exePath,
            TimeSpan startupTimeout,
            ILogger logger,
            CancellationToken ct) =>
            StartAsync(exePath, startupTimeout, logger, environmentOverrides: null, ct);

        public static async Task<WarmRunnerClient> StartAsync(
            string exePath,
            TimeSpan startupTimeout,
            ILogger logger,
            IReadOnlyDictionary<string, string>? environmentOverrides,
            CancellationToken ct)
        {
            var psi = new ProcessStartInfo(exePath)
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(exePath) ?? Directory.GetCurrentDirectory()
            };
            ProcessJobExecutor.ApplyWorkerEnvironment(psi, environmentOverrides);
            psi.ArgumentList.Add("runner");

            var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            var stderr = new StringBuilder();
            process.ErrorDataReceived += (_, e) =>
            {
                if (string.IsNullOrWhiteSpace(e.Data))
                    return;

                var clean = LogSanitizer.Clean(e.Data);
                stderr.AppendLine(clean);
                logger.LogDebug("Warm runner PID={Pid} stderr: {Line}", SafeProcessId(process), clean);
            };

            process.Start();
            try
            {
                process.BeginErrorReadLine();

                using var startupCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                startupCts.CancelAfter(startupTimeout);
                while (true)
                {
                    var line = await process.StandardOutput.ReadLineAsync(startupCts.Token);
                    if (line == null)
                    {
                        var detail = stderr.Length == 0
                            ? string.Empty
                            : $" Stderr: {stderr.ToString().Trim()}";
                        throw new InvalidOperationException($"Warm runner exited before ready handshake.{detail}");
                    }

                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    if (root.TryGetProperty("type", out var type) &&
                        string.Equals(type.GetString(), "ready", StringComparison.OrdinalIgnoreCase))
                    {
                        logger.LogInformation("Warm job runner PID={Pid} is ready.", process.Id);
                        return new WarmRunnerClient(process, stderr);
                    }
                }
            }
            catch
            {
                // No client owns the process until the handshake completes, so a timeout, a
                // cancellation, or a line that is not JSON would otherwise leave it running untracked.
                try { process.Kill(entireProcessTree: true); } catch { /* already exited */ }
                process.Dispose();
                throw;
            }
        }

        public async Task<ScriptExecutionResult> ExecuteAsync(WarmRunnerRequest request, CancellationToken ct)
        {
            if (!IsUsable)
                throw new InvalidOperationException("Warm runner is not running.");

            var payload = JsonSerializer.Serialize(request, JsonOptions);
            try
            {
                return await SendAsync(request, payload, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // From the first byte written, the runner may have the script and may have started it.
                throw new WarmRunnerHandoffException(ex);
            }
        }

        private async Task<ScriptExecutionResult> SendAsync(WarmRunnerRequest request, string payload, CancellationToken ct)
        {
            await _process.StandardInput.WriteLineAsync(payload.AsMemory(), ct);
            await _process.StandardInput.FlushAsync(ct);

            while (true)
            {
                var line = await _process.StandardOutput.ReadLineAsync(ct);
                if (line == null)
                {
                    var detail = _stderr.Length == 0
                        ? string.Empty
                        : $" Stderr: {_stderr.ToString().Trim()}";
                    throw new InvalidOperationException($"Warm runner exited before returning a result.{detail}");
                }

                WarmRunnerResponse? response;
                try
                {
                    response = JsonSerializer.Deserialize<WarmRunnerResponse>(line, JsonOptions);
                }
                catch (JsonException ex)
                {
                    throw new InvalidOperationException("Warm runner returned invalid JSON.", ex);
                }

                if (response == null ||
                    !string.Equals(response.Type, "result", StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(response.Id, request.Id, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                return new ScriptExecutionResult(
                    response.Success,
                    response.RowsProcessed,
                    response.ErrorMessage,
                    response.PeakMemoryBytes,
                    response.CpuTimeSeconds,
                    response.SessionId,
                    response.RowsQuarantined,
                    response.RowsWarned,
                    response.DataQualityFailures,
                    response.DataQualityColumnMetrics,
                    response.DataQualityRuleFailures,
                    response.StatementMetrics,
                    response.RetryAllowed,
                    TargetWriteMetrics: response.TargetWriteMetrics,
                    RowsValidated: response.RowsValidated);
            }
        }

        public void Kill()
        {
            _killed = true;
            try
            {
                if (!_process.HasExited)
                    _process.Kill(entireProcessTree: true);
            }
            catch { }
        }

        public void Dispose()
        {
            try { _process.Dispose(); } catch { }
        }

        private static int SafeProcessId(Process process)
        {
            try { return process.Id; } catch { return -1; }
        }
    }

    /// <summary>
    /// A warm runner failed after its request was written, so the script may have started. Unlike a failure
    /// before the handoff, this must never fall back to another executor.
    /// </summary>
    internal sealed class WarmRunnerHandoffException(Exception inner)
        : Exception("The warm runner failed after the script was handed to it.", inner);

    internal sealed record WarmRunnerRequest(
        string Id,
        string ScriptFile,
        string? SessionId,
        string? JobName,
        long QueueWaitMs,
        int BatchSize,
        IReadOnlyDictionary<string, string>? VariableOverrides = null,
        bool Resume = false,
        string? IdentityEnvelopeFile = null,
        // Per-run envelope key, sent over the private stdin pipe so it never sits in the warm
        // runner's long-lived environment.
        string? IdentityKey = null,
        // The job whose state the run reads and saves; null for a run that is not a job.
        JobId JobId = default,
        bool JobStateRefused = false);

    internal sealed record WarmRunnerResponse(
        string Type,
        string Id,
        bool Success,
        long RowsProcessed,
        string? ErrorMessage,
        long PeakMemoryBytes,
        double CpuTimeSeconds,
        string? SessionId,
        long RowsQuarantined = 0,
        long RowsWarned = 0,
        string? DataQualityFailures = null,
        IReadOnlyList<DataQualityColumnMetric>? DataQualityColumnMetrics = null,
        IReadOnlyList<DataQualityRuleFailureMetric>? DataQualityRuleFailures = null,
        IReadOnlyList<StatementMetricsPayload>? StatementMetrics = null,
        bool RetryAllowed = true,
        long? RowsValidated = null,
        IReadOnlyList<ETL_SQL.Core.Execution.Effects.TargetWriteRunMetric>? TargetWriteMetrics = null);
}
