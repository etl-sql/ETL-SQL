using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Analysis.Linting;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Parser;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using ETL_SQL.Engine.Services;
using Microsoft.Extensions.DependencyInjection;

namespace ETL_SQL.Orchestrator.Execution
{
    /// <summary>
    /// Orchestrates the decoupled execution of ETL-SQL scripts.
    /// Used by both the CLI Runner (App) and the Terminal IDE (TUI).
    /// Maintains persistent connection and variable state across multiple executions
    /// so that connections created in one F5 run survive into the next.
    /// </summary>
    public class ExecutionSession : IAsyncDisposable
    {
        private readonly ILogger _logger;
        private readonly IServiceProvider _serviceProvider;
        private readonly CliContext _ctx;

        // Persistent state containers for the IDE — survive across multiple ExecuteAsync calls
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, IDataSource> _persistentConnections
            = new(StringComparer.OrdinalIgnoreCase);
        private readonly VariableScopeManager _persistentVariables = new();
        public Evaluator? LastEvaluator { get; private set; }
        private bool _disposed;

        /// <summary>
        /// Optional callback fired each time the evaluator appends a node to the
        /// execution tree. Use this for live tree updates in the Terminal IDE.
        /// </summary>
        public Action<string>? OnTreeNodeAdded { get; set; }

        private readonly ETL_SQL.Core.Multitenancy.TenantStorageCapability? _workerStorage;

        public ExecutionSession(IServiceProvider serviceProvider, CliContext ctx, ILogger logger,
            ETL_SQL.Core.Multitenancy.TenantStorageCapability? workerStorage = null)
        {
            _workerStorage = workerStorage;
            _serviceProvider = serviceProvider;
            _ctx = ctx;
            _logger = logger;
        }

        public async Task<ExecutionResult> ExecuteAsync(
            string source,
            CancellationToken cancellationToken = default,
            string? jobName = null,
            long queueWaitMs = 0,
            ETL_SQL.Core.Governance.ExecutionIdentity? executionIdentity = null,
            IReadOnlyDictionary<string, string>? variableOverrides = null,
            bool resume = false,
            ETL_SQL.Core.Data.JobId jobId = default,
            bool jobStateRefused = false)
        {
            var result = new ExecutionResult();
            var timer = Stopwatch.StartNew();
            Evaluator? evaluator = null;

            _logger.SessionId = _ctx.SessionId;
            _logger.Info("Starting execution session {SessionId}", ETL_SQL.Core.Common.LogSanitizer.Clean(_ctx.SessionId));

            try
            {
                // 1. Lex
                var lexer = new Lexer(source);
                var tokens = lexer.Tokenize();

                // 2. Parse
                var parser = new Parser(tokens, source);
                var script = parser.Parse();
                result.Diagnostics.AddRange(script.Diagnostics);

                if (script.Diagnostics.Exists(d => d.Severity == DiagnosticSeverity.Error))
                {
                    _logger.Warning("Parse failed with {ErrorCount} errors and {WarningCount} warnings",
                        script.Diagnostics.Count(d => d.Severity == DiagnosticSeverity.Error),
                        script.Diagnostics.Count(d => d.Severity == DiagnosticSeverity.Warning));
                    result.Success = false;
                    return result;
                }

                // 3. Lint
                // Dependency preflight would read server files outside the job's execution policy.
                var lintResults = await LinterFactory.CreateWithAllRules(_serviceProvider, readDependencyFiles: false)
                    .AnalyzeAsync(script, new DefaultLintContext());
                result.LintResults.AddRange(lintResults);

                if (lintResults.Exists(r => r.Severity == LintSeverity.Error))
                {
                    _logger.Warning("Linting failed with {ErrorCount} errors and {InfoCount} infos",
                        lintResults.Count(r => r.Severity == LintSeverity.Error || r.Severity == LintSeverity.Warning),
                        lintResults.Count(r => r.Severity == LintSeverity.Info));
                    result.Success = false;
                    return result;
                }

                _logger.Debug("Linting passed with {FindingCount} minor findings", lintResults.Count);

                // 4. Execute
                // ActivatorUtilities injects persistent connection + variable state so that
                // connections survive across F5 runs in the IDE.
                evaluator = ActivatorUtilities.CreateInstance<Evaluator>(
                    _serviceProvider,
                    _serviceProvider.GetRequiredService<ETL_SQL.Services.SecurityService>().WithSessionZones(),
                    _persistentConnections,
                    _persistentVariables,
                    new ExecutionTree()
                );
                evaluator.IsOrchestratorWorker = _ctx.IsOrchestratorWorker;

                // Variables the caller supplied — the CLI's --var, a host's answered INPUT prompts —
                // are injected undeclared, so a DECLARE for the same name prefers this value to its
                // own initial one. The CLI did this for itself; every other host that set
                // CliContext.Variables was silently ignored, so a prompt could be answered and the
                // report still ran on its defaults.
                foreach (var supplied in _ctx.Variables)
                {
                    evaluator.DeclareVariable(
                        supplied.Key,
                        supplied.Value,
                        new ETL_SQL.Data.VariableMetadata { IsInput = true, IsDeclared = false });
                }

                // Zero means the host did not choose one; the evaluator already has the configured default.
                if (_ctx.BatchSize > 0) evaluator.BatchSize = _ctx.BatchSize;
                evaluator.IsVerbose = _ctx.IsVerbose;
                evaluator.SessionId = _ctx.SessionId;
                evaluator.CheckpointKeyScope = string.IsNullOrWhiteSpace(_ctx.SaasTenantId)
                    ? null
                    : ETL_SQL.Core.Multitenancy.TenantId.FromTrustedSource(_ctx.SaasTenantId).Value;
                var storageAuthority = _workerStorage is not null ? null : _serviceProvider
                    .GetService<ETL_SQL.Core.Multitenancy.ITenantStorageHostAuthorityProvider>()
                    ?.GetAuthority();
                if (evaluator.SecurityService.ProtectionMode == ETL_SQL.Services.PathProtectionMode.Unrestricted &&
                    (_ctx.IsOrchestratorWorker || storageAuthority is not null || executionIdentity is not null ||
                     ETL_SQL.Core.Governance.EnterprisePolicyRuntime.Current.IsEnrolled ||
                     !ETL_SQL.Orchestrator.Governance.CredentialAdmission.InProcessExecutionEligibility.Evaluate(
                         _serviceProvider.GetService<Microsoft.Extensions.Configuration.IConfiguration>(),
                         executionIdentity, DateTimeOffset.UtcNow).IsEligible))
                    throw new UnauthorizedAccessException("Security:PathProtectionMode is not eligible for this session.");

                var tenant = _workerStorage?.Tenant.Tenant.Value ?? storageAuthority?.Tenant.Tenant.Value;
                void RequireAuthority(string? requested)
                {
                    if (!string.IsNullOrWhiteSpace(requested) &&
                        !string.Equals(tenant, ETL_SQL.Core.Multitenancy.TenantId.FromTrustedSource(requested).Value,
                            StringComparison.OrdinalIgnoreCase))
                        throw new UnauthorizedAccessException("Matching tenant storage authority is required.");
                }
                RequireAuthority(_ctx.SaasTenantId);
                RequireAuthority(executionIdentity?.TenantId);
                if (_workerStorage is not null)
                {
                    if (!_ctx.IsOrchestratorWorker || resume || string.IsNullOrWhiteSpace(executionIdentity?.TenantId))
                        throw new UnauthorizedAccessException("Invalid worker storage context.");
                    evaluator.StorageCapability = _workerStorage;
                    evaluator.SessionRoot = _workerStorage.GetGrantRoot("checkpoint", ETL_SQL.Core.Multitenancy.TenantStorageAccess.All);
                    evaluator.CheckpointKeyScope = tenant;
                }
                else if (storageAuthority is not null)
                {
                    var storageRunId = string.IsNullOrWhiteSpace(_ctx.SessionId)
                        ? $"run-{Guid.NewGuid():N}"
                        : _ctx.SessionId;
                    evaluator.StorageCapability = storageAuthority.CreateRunCapability(storageRunId);
                    evaluator.SessionRoot = storageAuthority.CheckpointRoot;
                    evaluator.CheckpointKeyScope = storageAuthority.Tenant.Tenant.Value;
                }
                evaluator.JobName = jobName;
                evaluator.JobId = jobId;
                evaluator.JobStateRefused = jobStateRefused;
                evaluator.ExecutionIdentity = executionIdentity;
                evaluator.Telemetry.IsProfiling = true;
                evaluator.Telemetry.QueueWaitMs = queueWaitMs;
                evaluator.RedirectOutput = true;

                if (resume)
                {
                    if (string.IsNullOrWhiteSpace(_ctx.SessionId))
                        throw new InvalidOperationException("Named-checkpoint resume requires a session id.");

                    var sessionState = await evaluator.SessionStateManager.LoadSession(
                        _ctx.SessionId, evaluator.CheckpointKeyScope, evaluator.SessionRoot);
                    if (sessionState is null)
                        throw new InvalidOperationException(
                            $"No saved persistent session exists for '{_ctx.SessionId}'.");

                    evaluator.IsPersistentSession = true;
                    await evaluator.LoadSessionState(sessionState);
                    evaluator.IsResuming = true;
                }

                foreach (var (name, rawValue) in variableOverrides ?? new Dictionary<string, string>())
                {
                    var normalizedName = name.StartsWith('@') ? name : "@" + name;
                    evaluator.DeclareVariable(
                        normalizedName,
                        VariableOverrideValueParser.Parse(rawValue),
                        new VariableMetadata { IsInput = true, IsDeclared = false });
                }

                if (OnTreeNodeAdded != null)
                    evaluator.Telemetry.ExecutionTree.OnNodeAdded = node => OnTreeNodeAdded.Invoke(node.Name);

                // Raw DataTables — rendering is the TUI's responsibility (CQ-S2)
                evaluator.OnResultSet = table => result.ResultsTables.Add(table);

                await evaluator.Evaluate(script, cancellationToken);

                result.ExecutionTree = evaluator.Telemetry.ExecutionTree;
                result.RowsProcessed = evaluator.Telemetry.RowsProcessed;
                result.Messages = evaluator.Messages.ToList();

                CopyDataQualityOutcomes(evaluator, result);
                result.Success = true;
                LastEvaluator = evaluator;
            }
            catch (Exception ex)
            {
                var safeMessage = SecretRedactor.Redact(ex.Message) ?? string.Empty;
                _logger.Error("Execution failed: {ErrorMessage}", ex, safeMessage);
                result.Diagnostics.Add(new Diagnostic(safeMessage, 0, 0, DiagnosticSeverity.Error));
                if (evaluator != null) CopyDataQualityOutcomes(evaluator, result);
                result.Success = false;
                result.RetryAllowed = ex is not ETL_SQL.Core.Common.Exceptions.AmbiguousGatewayWriteException;
            }
            finally
            {
                // Capture active connections even on failure so the TUI's autocomplete cache stays live
                if (evaluator != null)
                {
                    result.ActiveConnections = evaluator.Connections.ToDictionary(k => k.Key, v => v.Value);
                    // Failed runs still have a useful partial profile. Keep the evaluator available
                    // to callers so the failed statement can reach the flight recorder.
                    LastEvaluator = evaluator;
                }

                timer.Stop();
                result.ExecutionTimeMs = timer.ElapsedMilliseconds;
                _logger.Info("Execution completed in {DurationMs}ms. Success: {Success}", result.ExecutionTimeMs, result.Success);
            }

            return result;
        }

        private static void CopyDataQualityOutcomes(Evaluator evaluator, ExecutionResult result)
        {
            // Data-quality outcomes accumulated by EXPECT rule enforcement; empty (and free)
            // when no statement carried rules. Copy this even for failed runs because THROW rules
            // record their failure immediately before aborting the statement.
            var dataQuality = evaluator.DataQuality;
            result.RowsQuarantined = dataQuality.RowsQuarantined;
            result.RowsWarned = dataQuality.RowsWarned;
            result.RowsValidated = dataQuality.RowsValidated;
            result.DataQualityColumnMetrics = dataQuality.ColumnMetrics.ToList();
            result.DataQualityRuleFailures = dataQuality.FailureMetrics.ToList();
            // PO D-5: dry-run evaluations are never persisted to history.
            if (!evaluator.IsWhatIf)
                result.TargetWriteMetrics = evaluator.TargetWriteOutcomes.GetSettledHistoryMetrics().ToList();
            if (dataQuality.TotalFailures <= 0) return;

            result.DataQualityFailures = dataQuality.ToHistoryPayload();
            foreach (var failure in dataQuality.Failures)
            {
                result.Diagnostics.Add(new Diagnostic(
                    failure.ToMessage(), 0, 0,
                    failure.Action == ETL_SQL.Core.Quality.FailAction.Throw
                        ? DiagnosticSeverity.Error
                        : DiagnosticSeverity.Warning,
                    "DATAQUALITY"));
            }
        }

        /// <summary>
        /// Disposes the last evaluator and releases any open ADO.NET connections.
        /// Call this when the IDE session ends (e.g., user exits the TUI).
        /// Note: do NOT call between F5 runs — connections are intentionally persistent.
        /// </summary>
        public async ValueTask DisposeAsync()
        {
            if (_disposed) return;
            _disposed = true;

            if (LastEvaluator is IAsyncDisposable asyncDisposable)
                await asyncDisposable.DisposeAsync();
            else if (LastEvaluator is IDisposable disposable)
                disposable.Dispose();

            foreach (var ds in _persistentConnections.Values)
            {
                if (ds is IAsyncDisposable ads) await ads.DisposeAsync();
                else if (ds is IDisposable d) d.Dispose();
            }
            _persistentConnections.Clear();
        }
    }
}
