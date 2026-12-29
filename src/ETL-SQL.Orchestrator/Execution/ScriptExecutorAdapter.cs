using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Core.Governance;
using ETL_SQL.Core.Observability;
using ETL_SQL.Core.Profiling;
using ETL_SQL.Engine;
using ETL_SQL.Orchestrator.Governance.CredentialAdmission;
using Microsoft.Extensions.Configuration;

namespace ETL_SQL.Orchestrator.Execution
{
    /// <summary>
    /// <see cref="IScriptExecutor"/> implementation — thin adapter used by
    /// <see cref="ETL_SQL.Orchestrator.Scheduling.SchedulerService"/> for job execution.
    /// Wraps <see cref="ExecutionSession"/> and maps its rich result to the lightweight
    /// <see cref="ScriptExecutionResult"/> record expected by the scheduler.
    ///
    /// <para>Owns the session of its latest run. The run's evaluator stays readable through
    /// <see cref="LastEvaluator"/> (a report builds its manifest from it) until the next run or
    /// until the adapter's scope ends; disposing it drops the run's temp tables and deletes their
    /// spill extents. Without that, a long-lived Orchestrator kept every job's spill on disk.</para>
    /// </summary>
    public class ScriptExecutorAdapter : IScriptExecutor, IAsyncDisposable, IDisposable
    {
        private readonly IServiceProvider _serviceProvider;
        private readonly CliContext _ctx;
        private readonly ILogger _logger;
        private readonly ILineageCatalogStore _catalog;
        private ExecutionSession? _session;
        public Evaluator? LastEvaluator { get; private set; }

        public ScriptExecutorAdapter(IServiceProvider serviceProvider, CliContext ctx, ILogger logger, ILineageCatalogStore catalog)
        {
            _serviceProvider = serviceProvider;
            _ctx = ctx;
            _logger = logger;
            _catalog = catalog;
        }

        /// <summary>
        /// The run's admission for catalog entries without an access list, decided for its tenant
        /// partition exactly as for a worker. An invalid tenant or no configuration admits none.
        /// </summary>
        internal LegacyCatalogAdmission DecideLegacyAdmission(ETL_SQL.Core.Governance.ExecutionIdentity? identity, DateTimeOffset now) =>
            ProcessJobExecutor.TryResolveTenantPartition(identity, out var partition)
                ? LegacyCatalogAdmissionPolicy.Decide(
                    _serviceProvider.GetService(typeof(IConfiguration)) as IConfiguration, partition, now).Admission
                : LegacyCatalogAdmission.Deny;

        /// <summary>
        /// Refuses the run unless in-process execution is eligible for its tenant partition now.
        /// </summary>
        internal void EnsureInProcessEligible(ETL_SQL.Core.Governance.ExecutionIdentity? identity, DateTimeOffset now)
        {
            var decision = InProcessExecutionEligibility.Evaluate(
                _serviceProvider.GetService(typeof(IConfiguration)) as IConfiguration, identity, now);
            if (decision.IsEligible)
                return;

            var reason = decision.Reason ?? TrustDomain.Reasons.Shared;
            var actor = string.IsNullOrWhiteSpace(identity?.RealUser) ? "unscoped" : identity.RealUser;
            SecurityEventRuntime.Emit(SecurityEventContract.Create(
                SecurityEventSeverity.Error,
                SecurityEventType.OperationDenied,
                actor,
                string.IsNullOrWhiteSpace(identity?.EffectiveUser) ? actor : identity.EffectiveUser,
                "IN_PROCESS_EXECUTION",
                SecurityEventDecision.Denied,
                $"IN_PROCESS_EXECUTION_REFUSED: Reason={reason}") with
            {
                HostName = Environment.MachineName
            });
            throw new InvalidOperationException(InProcessExecutionEligibility.RefusalMessage(reason));
        }

        public async Task<ScriptExecutionResult> ExecuteTextAsync(string scriptText, string? sessionId = null, CancellationToken cancellationToken = default, string? jobName = null, long queueWaitMs = 0, ETL_SQL.Core.Governance.ExecutionIdentity? executionIdentity = null)
            => await ExecuteTextCoreAsync(scriptText, sessionId, cancellationToken, jobName, queueWaitMs, executionIdentity, null, resume: false);

        public async Task<ScriptExecutionResult> ExecuteTextAsync(
            string scriptText,
            string? sessionId,
            CancellationToken cancellationToken,
            string? jobName,
            long queueWaitMs,
            ETL_SQL.Core.Governance.ExecutionIdentity? executionIdentity,
            IReadOnlyDictionary<string, string> variableOverrides)
            => await ExecuteTextCoreAsync(scriptText, sessionId, cancellationToken, jobName, queueWaitMs, executionIdentity, variableOverrides, resume: false);

        public async Task<ScriptExecutionResult> ResumeTextAsync(
            string scriptText,
            string sessionId,
            CancellationToken cancellationToken = default,
            string? jobName = null,
            long queueWaitMs = 0,
            ETL_SQL.Core.Governance.ExecutionIdentity? executionIdentity = null)
            => await ExecuteTextCoreAsync(
                scriptText, sessionId, cancellationToken, jobName, queueWaitMs,
                executionIdentity, null, resume: true);

        /// <summary>
        /// Runs a hosted attempt that records its effects in <paramref name="register"/>. The register is attached for the run and again while the run's session, its connections
        /// and transactions are disposed, then sealed; the result carries the sealed summary. The adapter's
        /// own bookkeeping (the lineage catalog) runs detached, so it is never counted as a script effect.
        /// Unlike an ordinary run, the session is not kept for a later run. Dormant: only the DD admission
        /// path may call this, and nothing does yet.
        /// </summary>
        internal Task<ScriptExecutionResult> ExecuteRecordedAsync(
            string scriptText,
            string? sessionId,
            EffectRegister register,
            CancellationToken cancellationToken,
            string? jobName,
            long queueWaitMs,
            ETL_SQL.Core.Governance.ExecutionIdentity? executionIdentity,
            IReadOnlyDictionary<string, string>? variableOverrides)
        {
            ArgumentNullException.ThrowIfNull(register);
            return ExecuteTextCoreAsync(scriptText, sessionId, cancellationToken, jobName, queueWaitMs,
                executionIdentity, variableOverrides, resume: false, register);
        }

        /// <summary>Disposes the run's session with the register attached, then seals it.</summary>
        private async Task<EffectRegisterSummary> ReleaseAndSealAsync(EffectRegister register)
        {
            try
            {
                using (MutationGuard.Attach(register))
                    await ReleaseSessionAsync();
            }
            finally
            {
                register.Seal();
            }
            return register.Summary();
        }

        private async Task<ScriptExecutionResult> ExecuteTextCoreAsync(
            string scriptText,
            string? sessionId,
            CancellationToken cancellationToken,
            string? jobName,
            long queueWaitMs,
            ETL_SQL.Core.Governance.ExecutionIdentity? executionIdentity,
            IReadOnlyDictionary<string, string>? variableOverrides,
            bool resume,
            EffectRegister? register = null)
        {
            var process = System.Diagnostics.Process.GetCurrentProcess();
            var startCpu = process.TotalProcessorTime.TotalSeconds;
            var runAt = DateTime.UtcNow;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var workloadKind = string.IsNullOrWhiteSpace(jobName) ? "script" : "job";
            var scriptHash = EngineExecutionObservability.IsTracingEnabled
                ? "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scriptText))).ToLowerInvariant()
                : null;
            using var activity = EngineExecutionObservability.StartExecutionActivity(scriptHash, jobName, CurrentCorrelationId());

            // The CliContext is a DI singleton shared by every concurrent job. Each run gets its own
            // copy carrying its session id (CQ-S2); writing the id into the shared instance let a
            // second job overwrite the first one's before it was read, so both ran under the same
            // session — one spill directory and ledger — and the first job reported the wrong id.
            var runContext = _ctx.Clone();
            if (!string.IsNullOrEmpty(sessionId))
                runContext.SessionId = sessionId;

            try
            {
                // COMPAT_BREAK: 0.24 — a job runs inside the service only on a host declared as one
                // trusted domain, verified for its partition now; otherwise it never starts here.
                EnsureInProcessEligible(executionIdentity, DateTimeOffset.UtcNow);
                await ReleaseSessionAsync();
                var session = new ExecutionSession(_serviceProvider, runContext, _logger);
                _session = session;
                // COMPAT_BREAK: 0.24 — a run inside the service resolves catalog entries without an
                // access list only as the parent would admit them for a worker in its partition.
                ExecutionResult result;
                using (LegacyCatalogAdmission.EnterRunScope(DecideLegacyAdmission(executionIdentity, DateTimeOffset.UtcNow)))
                using (register is null ? null : MutationGuard.Attach(register))
                {
                    result = await session.ExecuteAsync(
                        scriptText, cancellationToken, jobName, queueWaitMs, executionIdentity,
                        variableOverrides, resume, ETL_SQL.Core.Execution.Effects.HostedExecution.CurrentJob,
                        ETL_SQL.Core.Execution.Effects.HostedExecution.IsJobStateRefused);
                }
                LastEvaluator = session.LastEvaluator;

                // Persist lineage to the cross-run catalog (fire-and-forget errors so they never fail the job)
                if (LastEvaluator != null)
                {
                    try
                    {
                        var lineage = LastEvaluator.LineageTracker.GetLineageToStore();
                        if (lineage.Count > 0 && jobName != null)
                        {
                            if (!string.IsNullOrWhiteSpace(executionIdentity?.TenantId))
                            {
                                if (_catalog is not ITenantLineageCatalogStore tenantCatalog)
                                    throw new InvalidOperationException(
                                        "Tenant-bound execution requires a tenant-partitioned lineage catalog.");
                                await tenantCatalog.SaveLineageAsync(
                                    ETL_SQL.Core.Multitenancy.TenantContext.FromVerifiedCredential(
                                        executionIdentity.TenantId),
                                    lineage, jobName, null, runAt);
                            }
                            else
                            {
                                await _catalog.SaveLineageAsync(lineage, jobName, null, runAt);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.WriteLine($"[lineage catalog] Failed to persist lineage: {SecretRedactor.Redact(ex.Message)}", ConsoleColor.DarkYellow);
                    }
                }

                process.Refresh();
                var endCpu = process.TotalProcessorTime.TotalSeconds;
                var output = new ScriptExecutionResult(result.Success, result.RowsProcessed,
                    result.Success ? null : string.Join("; ", result.Diagnostics.Select(d => d.Message)),
                    process.PeakWorkingSet64, endCpu - startCpu, runContext.SessionId,
                    result.RowsQuarantined, result.RowsWarned, result.DataQualityFailures,
                    result.DataQualityColumnMetrics, result.DataQualityRuleFailures,
                    CollectStatementMetrics(runFailed: !result.Success), result.RetryAllowed,
                    TargetWriteMetrics: result.TargetWriteMetrics,
                    RowsValidated: result.RowsValidated);
                sw.Stop();
                EngineExecutionObservability.CompleteExecutionActivity(
                    activity,
                    result.Success ? "success" : "failure",
                    workloadKind,
                    sw.ElapsedMilliseconds,
                    output.RowsProcessed,
                    output.PeakMemoryBytes,
                    output.CpuTimeSeconds,
                    LastEvaluator?.Telemetry.TotalSpilledBytes ?? 0,
                    LastEvaluator?.Telemetry.SpillReadBytes ?? 0);

                if (register is not null)
                    output = output with { EffectSummary = await ReleaseAndSealAsync(register) };
                return output;
            }
            catch (Exception ex)
            {
                process.Refresh();
                var endCpu = process.TotalProcessorTime.TotalSeconds;
                var output = new ScriptExecutionResult(false, 0, SecretRedactor.Redact(ex.Message),
                    process.PeakWorkingSet64, endCpu - startCpu, runContext.SessionId,
                    StatementMetrics: CollectStatementMetrics(runFailed: true));
                sw.Stop();
                EngineExecutionObservability.CompleteExecutionActivity(
                    activity,
                    "failure",
                    workloadKind,
                    sw.ElapsedMilliseconds,
                    output.RowsProcessed,
                    output.PeakMemoryBytes,
                    output.CpuTimeSeconds,
                    LastEvaluator?.Telemetry.TotalSpilledBytes ?? 0,
                    LastEvaluator?.Telemetry.SpillReadBytes ?? 0);
                // A failed recorded run is sealed too: what it began and never concluded becomes uncertain.
                if (register is not null)
                    output = output with { EffectSummary = await ReleaseAndSealAsync(register) };
                return output;
            }
        }

        private async ValueTask ReleaseSessionAsync()
        {
            var session = _session;
            _session = null;
            LastEvaluator = null;
            if (session != null) await session.DisposeAsync();
        }

        public ValueTask DisposeAsync()
        {
            GC.SuppressFinalize(this);
            return ReleaseSessionAsync();
        }

        // A scope disposed synchronously calls this; the session's disposal does not need a context.
        public void Dispose()
        {
            GC.SuppressFinalize(this);
            ReleaseSessionAsync().AsTask().GetAwaiter().GetResult();
        }

        private static string? CurrentCorrelationId()
        {
            var value = Activity.Current?.GetTagItem(ObservabilityConventions.Tags.CorrelationId)?.ToString();
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }

        /// <summary>
        /// Projects the run's per-statement measurements for the flight recorder.
        ///
        /// <para>The in-process path is the default (<c>UseProcessSpawning</c> is false) and needs
        /// no result envelope: the measurements are already in this process, so they are handed
        /// over directly rather than serialized through a child's stdout.</para>
        ///
        /// <para>The last statement of a failed run is marked failed. Nothing in the engine records
        /// a per-statement outcome, and the statement executing when the run stopped is the closest
        /// honest approximation — it is what an operator opens the run to find. Capping then keeps
        /// every failed statement and fills the rest of the budget with the slowest.</para>
        /// </summary>
        private IReadOnlyList<StatementMetricsPayload>? CollectStatementMetrics(bool runFailed)
        {
            var metrics = LastEvaluator?.Telemetry?.ProfileMetrics;
            if (metrics is null || metrics.Count == 0) return null;

            // How much of a run to keep is a deployment decision, not ours: a 200-job estate and a
            // single nightly load want very different budgets, and both limits drive storage.
            var configuration = _serviceProvider.GetService(typeof(IConfiguration)) as IConfiguration;
            var maxStatements = configuration?.GetValue<int>(
                "Orchestrator:MaxStatementsPerRun", StatementMetricsPayload.DefaultMaxStatements)
                ?? StatementMetricsPayload.DefaultMaxStatements;
            var maxTextLength = configuration?.GetValue<int>(
                "Orchestrator:MaxStatementTextLength", StatementTextNormalizer.DefaultMaxLength)
                ?? StatementTextNormalizer.DefaultMaxLength;

            return StatementMetricsPayload.FromRun(metrics, runFailed, maxStatements, maxTextLength);
        }
    }
}
