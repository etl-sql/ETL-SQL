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
using ETL_SQL.Core.Execution;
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
    public class ProcessJobExecutor : IScriptExecutor
    {
        private readonly ProcessJobExecutorOptions _options;
        private readonly ChildProcessTracker _tracker;
        private readonly ILogger<ProcessJobExecutor> _logger;
        private readonly IConfiguration? _configuration;
        private readonly IBufferManager? _bufferManager;
        private static readonly object CleanupLock = new();
        private static DateTime _lastTempScriptCleanupUtc = DateTime.MinValue;

        private static readonly ConcurrentDictionary<string, WarmRunnerPool> WarmRunnerPools = new(StringComparer.OrdinalIgnoreCase);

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
            // R1: an identity-bound run gets a fresh single-run key. The child verifies its envelope
            // with that key alone and never receives a long-lived signing secret, so no
            // configuration is needed and a leaked key forges nothing outside this run.
            string? identityKey = executionIdentity is null
                ? null
                : ProcessCallerIdentityEnvelope.CreateRunKey();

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
                    return new ScriptExecutionResult(false, 0, "Job execution was cancelled or timed out.", SessionId: sessionId);
                }
                catch (TimeoutException ex)
                {
                    return new ScriptExecutionResult(false, 0, SecretRedactor.Redact(ex.Message), SessionId: sessionId);
                }
            }

            CleanupOldTempScripts(force: false);

            // Isolate each job's temp script and caller identity envelope in a dedicated per-run directory
            // so child snapshot cleanup stays scoped to this run and does not walk shared %TEMP%.
            var runDir = Path.Combine(Path.GetTempPath(), $"etlsql-job-run-{Guid.NewGuid():N}");
            Directory.CreateDirectory(runDir);
            var tempFile = Path.Combine(runDir, "job.etlsql");
            string? envelopeFile = null;
            try
            {
                // Protect the directory before writing either the script or its signed identity.
                var protector = new OsLocalStoreProtector();
                protector.ProtectDirectory(
                    runDir, LocalVaultProtectionScope.CurrentUser, serviceIdentity: null);
                var scriptBytes = Encoding.UTF8.GetBytes(scriptText);
                await File.WriteAllBytesAsync(tempFile, scriptBytes, cancellationToken);

                async Task<string?> WriteCallerEnvelopeAsync()
                {
                    if (executionIdentity is null)
                        return null;

                    var scriptHash = ProcessCallerIdentityEnvelope.ComputeScriptHash(scriptBytes);
                    var signedEnvelope = ProcessCallerIdentityEnvelope.Create(
                        executionIdentity, jobName, scriptHash, identityKey!);
                    var path = Path.Combine(runDir, "caller.tok");
                    await File.WriteAllTextAsync(path, signedEnvelope, Encoding.UTF8, cancellationToken);
                    protector.ProtectFile(
                        path, LocalVaultProtectionScope.CurrentUser, serviceIdentity: null);
                    return path;
                }

                envelopeFile = await WriteCallerEnvelopeAsync();
                bool backedByBufferManager = workerReservation is not null;

                if (_options.UseWarmRunner)
                {
                    try
                    {
                        return await RunWarmProcessAsync(
                            tempFile, sessionId, cancellationToken, jobName, queueWaitMs,
                            variableOverrides, resume, envelopeFile, identityKey,
                            workerGrantBytes, backedByBufferManager);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogWarning(ex, "Warm job runner failed; falling back to one-shot process execution.");
                        if (executionIdentity is not null)
                            envelopeFile = await WriteCallerEnvelopeAsync();
                    }
                }

                return await RunProcessAsync(
                    tempFile, sessionId, cancellationToken, jobName, queueWaitMs,
                    variableOverrides, resume, envelopeFile, identityKey,
                    workerGrantBytes, backedByBufferManager);
            }
            finally
            {
                try { Directory.Delete(runDir, recursive: true); } catch { /* best effort */ }
                workerReservation?.Dispose();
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

        // Internal for tests: proves no identity-signing secret is ever handed to a child.
        internal Dictionary<string, string> BuildChildHostEnvironment()
        {
            var childEnv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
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

            return childEnv;
        }

        private void ApplyChildHostEnvironment(ProcessStartInfo psi)
        {
            RemoveParentSigningSecrets(psi);
            foreach (var (key, value) in BuildChildHostEnvironment())
                psi.EnvironmentVariables[key] = value;
        }

        /// <summary>
        /// Strip signing secrets and parent-only directory credentials from the inherited environment
        /// before spawning a child that can execute user scripts.
        /// </summary>
        internal static void RemoveParentSigningSecrets(ProcessStartInfo psi)
        {
            var lookupPrefix = ScheduledToolPrincipalRequest.ConfigurationSection + ":";
            foreach (var key in psi.Environment.Keys.ToArray())
            {
                // Both configuration separators are accepted by the environment provider.
                var normalized = key.Replace("__", ":", StringComparison.Ordinal);
                var signingSecret = ProcessCallerIdentityEnvelope.ParentSigningSecretEnvironmentNames
                    .Any(name => normalized.Equals(name.Replace("__", ":", StringComparison.Ordinal), StringComparison.OrdinalIgnoreCase));
                if (signingSecret || normalized.StartsWith(lookupPrefix, StringComparison.OrdinalIgnoreCase))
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

            try
            {
                var cutoff = now - TimeSpan.FromHours(24);
                foreach (var pattern in new[] { "etlsql-job-*.etlsql", "etlsql-identity-*.tok" })
                {
                    foreach (var dir in Directory.EnumerateDirectories(Path.GetTempPath(), "etlsql-job-run-*", SearchOption.TopDirectoryOnly))
                    {
                        try
                        {
                            if (Directory.GetLastWriteTimeUtc(dir) < cutoff)
                                Directory.Delete(dir, recursive: true);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogDebug(ex, "Unable to delete stale Orchestrator job temp directory {Path}", dir);
                        }
                    }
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
            bool backedByBufferManager = false)
        {
            var exePath = ResolveExecutablePath();
            var argList = BuildArguments(
                scriptFile, sessionId, _options.ArgumentsTemplate, variableOverrides, resume);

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
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(exePath) ?? Directory.GetCurrentDirectory()
            };
            if (queueWaitMs > 0)
            {
                psi.EnvironmentVariables["ETLSQL_QUEUE_WAIT_MS"] = queueWaitMs.ToString();
            }
            if (!string.IsNullOrWhiteSpace(envelopeFile))
            {
                psi.EnvironmentVariables[ProcessCallerIdentityEnvelope.EnvRequired] = "1";
                psi.EnvironmentVariables[ProcessCallerIdentityEnvelope.EnvFile] = envelopeFile;
                if (!string.IsNullOrWhiteSpace(jobName))
                    psi.EnvironmentVariables[ProcessCallerIdentityEnvelope.EnvJobId] = jobName;
                // This one-shot child verifies its envelope with this run's key and nothing else.
                if (!string.IsNullOrWhiteSpace(identityKey))
                    psi.EnvironmentVariables[ProcessCallerIdentityEnvelope.EnvKey] = identityKey;
            }
            ApplyChildHostEnvironment(psi);
            foreach (var arg in argList)
                psi.ArgumentList.Add(arg);

            using var process = new Process { StartInfo = psi, EnableRaisingEvents = true };

            var stdout = new StringBuilder();
            var stderr = new StringBuilder();

            process.OutputDataReceived += (_, e) => { if (e.Data != null) stdout.AppendLine(e.Data); };
            process.ErrorDataReceived += (_, e) => { if (e.Data != null) stderr.AppendLine(e.Data); };

            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            _tracker.Register(process.Id, scriptFile, reservedMemoryBytes, backedByBufferManager);
            _logger.LogDebug("Job process PID={Pid} started for {Script}", process.Id, scriptFile);

            try
            {
                await process.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                _logger.LogWarning("Job process PID={Pid} timed out or was cancelled — killing.", process.Id);
                try { process.CancelOutputRead(); } catch { }
                try { process.CancelErrorRead(); } catch { }
                try { process.Kill(entireProcessTree: true); } catch { /* already exited */ }
                try { process.WaitForExit(2000); } catch { }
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
            catch { /* Process object might be in a state where these are unavailable */ }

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

            return ParseResult(exitCode, stdout.ToString(), stderr.ToString(), peakMemory, cpuSeconds);
        }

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
            bool backedByBufferManager = false)
        {
            var exePath = ResolveExecutablePath();
            var childEnv = BuildChildHostEnvironment();

            var envFingerprint = childEnv.Count == 0
                ? string.Empty
                : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                    Encoding.UTF8.GetBytes(string.Join(";", childEnv.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key}={kv.Value}")))))[..16];
            var key = $"{Path.GetFullPath(exePath)}|{Math.Max(1, _options.WarmRunnerPoolSize)}|{Math.Max(1, _options.WarmRunnerStartupTimeoutSeconds)}|{envFingerprint}";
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
                        identityKey),
                    cts.Token,
                    reservedMemoryBytes,
                    backedByBufferManager);
            }
            catch (OperationCanceledException)
            {
                return new ScriptExecutionResult(false, 0, "Job execution was cancelled or timed out.");
            }
        }

        internal static ScriptExecutionResult ParseResult(int exitCode, string stdout, string stderr, long peakMemory, double cpuSeconds)
        {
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
                    string? dqFailures = root.TryGetProperty("dataQualityFailures", out var dq) && dq.ValueKind == JsonValueKind.String
                        ? dq.GetString() : null;
                    var columnMetrics = ParseColumnMetrics(root);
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

                    return new ScriptExecutionResult(
                        success, rows, error, peakMemory, cpuSeconds, session, quarantined, warned, dqFailures,
                        columnMetrics, ruleFailures, statementMetrics, retryAllowed,
                        totalSpillReadBytes, totalSpilledBytes, CountersAvailable: true);
                }
                catch (JsonException)
                {
                    // Line looked like JSON but wasn't valid — keep searching upward
                }
            }

            // No parseable JSON envelope — fall back to exit code
            bool hostSampled = peakMemory > 0 || cpuSeconds > 0;
            if (exitCode == 0)
                return new ScriptExecutionResult(true, 0, null, peakMemory, cpuSeconds, CountersAvailable: hostSampled);

            var stdoutText = LogSanitizer.Clean(SecretRedactor.Redact(stdout.Trim()));
            var stderrText = LogSanitizer.Clean(SecretRedactor.Redact(stderr.Trim()));
            var message = new StringBuilder($"Process exited with code {exitCode}.");
            if (!string.IsNullOrWhiteSpace(stdoutText))
                message.Append(" Stdout: ").Append(stdoutText);
            if (!string.IsNullOrWhiteSpace(stderrText))
                message.Append(" Stderr: ").Append(stderrText);

            return new ScriptExecutionResult(false, 0, message.ToString(), peakMemory, cpuSeconds, CountersAvailable: hostSampled);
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
            IReadOnlyDictionary<string, string>? variableOverrides = null,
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

            foreach (var (name, value) in variableOverrides ?? new Dictionary<string, string>())
            {
                if (string.IsNullOrWhiteSpace(name))
                    throw new ArgumentException("Variable override name cannot be null or whitespace.");
                var cleanName = name.StartsWith('@') ? name[1..] : name;
                if (cleanName.Length == 0 || !cleanName.All(c => char.IsLetterOrDigit(c) || c == '_'))
                    throw new ArgumentException($"Invalid variable override name: '{name}'");
                result.Add("--var");
                result.Add($"@{cleanName}={value}");
            }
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

    internal sealed class WarmRunnerPool : IDisposable
    {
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
            _slots = new SemaphoreSlim(Math.Max(1, poolSize));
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
                if (client is { IsUsable: true })
                    _idle.Add(client);
                _slots.Release();
            }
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
        private readonly ILogger _logger;
        private readonly StringBuilder _stderr = new();
        private bool _killed;

        private WarmRunnerClient(Process process, ILogger logger, StringBuilder? stderr = null)
        {
            _process = process;
            _logger = logger;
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
            ProcessJobExecutor.RemoveParentSigningSecrets(psi);
            if (environmentOverrides != null)
            {
                foreach (var (k, v) in environmentOverrides)
                    psi.EnvironmentVariables[k] = v;
            }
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
                        return new WarmRunnerClient(process, logger, stderr);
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
                    response.RetryAllowed);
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
        string? IdentityKey = null);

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
        bool RetryAllowed = true);
}
