using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Analysis.Lineage;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Adaptive;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Execution;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Core.Formatting;
using ETL_SQL.Core.Governance;
using ETL_SQL.Core.Parser;
using ETL_SQL.Core.Spill;
using ETL_SQL.Data;
using ETL_SQL.Engine.Handlers;
using ETL_SQL.Engine.Services;
using ETL_SQL.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace ETL_SQL.Engine;
// Using ExecutionException from ETL_SQL.Core.Common.Exceptions

public class BreakException : Exception, ETL_SQL.Core.Data.IControlFlowSignal { }
public class ContinueException : Exception, ETL_SQL.Core.Data.IControlFlowSignal { }
public class GotoException(string labelName) : Exception, ETL_SQL.Core.Data.IControlFlowSignal
{
    public string LabelName { get; } = labelName;
}

public class ReturnException : Exception, ETL_SQL.Core.Data.IControlFlowSignal
{
    public object? Value { get; }
    public ReturnException(object? value) { Value = value; }
}

/// <summary>
/// The primary execution engine for ETL-SQL scripts.
/// Coordinates connections, variables, statement handlers, and expression evaluation.
/// </summary>
public partial class Evaluator : IExecutionContext, IAsyncDisposable, IDataValidator, ISpillable
{
    public ExecutionPolicySnapshot? ExecutionPolicy { get; set; }
    public ExecutionIdentity? ExecutionIdentity { get; set; }
    private ETL_SQL.Core.Multitenancy.TenantStorageCapability? _storageCapability;
    public ETL_SQL.Core.Multitenancy.TenantStorageCapability? StorageCapability
    {
        get => _storageCapability;
        set
        {
            _storageCapability = value;
            if (value is not null)
            {
                _securityService.ProtectionMode = ETL_SQL.Services.PathProtectionMode.Defined;
                _securityService.ApprovedSafeZones.Clear();
                foreach (var grant in value.Grants)
                {
                    _securityService.ApprovedSafeZones.Add(grant.CanonicalRoot);
                }
            }
        }
    }
    /// <summary>
    /// Process-wide by default; settable so tests (and future per-tenant hosting) can bound an
    /// evaluator with an isolated budget instead of mutating <see cref="MemoryGrantArbiter.Shared"/>.
    /// </summary>
    public IMemoryGrantArbiter MemoryArbiter { get; set; } = MemoryGrantArbiter.Shared;
    private readonly IServiceProvider _serviceProvider = null!;
    private readonly Core.Functions.IFunctionRegistry _functionRegistry;
    private readonly ILineageTracker? _lineageTracker;
    private readonly IDockerManager _dockerManager;
    private readonly IConnectorRegistry _connectorRegistry;
    private readonly ISessionStateManager _sessionStateManager;
    public SecurityService SecurityService => _securityService;
    private readonly SecurityService _securityService;
    private readonly ETL_SQL.Common.ILogger _logger;
    private readonly Core.Interfaces.ILanguageHelpRegistry _languageHelp;
    private readonly ConcurrentDictionary<string, IDataSource> _connections;
    private readonly IBufferManager? _bufferManager;
    private readonly Dictionary<string, IDataSource> _localSources = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, IDataSource> _replaySourceOverrides = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, string> _pendingJobStateUpdates = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, string> _sessionJobState = new(StringComparer.OrdinalIgnoreCase);

    public IDictionary<string, IDataSource> Connections => _connections;

    /// <summary>Aliases created from a SHARED: catalog entry, mapped to connector type.</summary>
    public IDictionary<string, string> CatalogBackedConnections { get; private init; } =
        new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    public ISet<string> SharedConnectionDependencies { get; private set; } =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    public IDictionary<string, IDataSource> LocalSources => _localSources;
    public IDictionary<string, IDataSource> ReplaySourceOverrides => _replaySourceOverrides;
    public Dictionary<string, string> PendingJobStateUpdates => _pendingJobStateUpdates;
    public HashSet<string> WatermarkKeys { get; private set; } = new(StringComparer.OrdinalIgnoreCase);
    internal ConcurrentDictionary<string, Core.Execution.WatermarkSource> WatermarkSources = new(StringComparer.OrdinalIgnoreCase);

    internal void RegisterWatermark(string key, string table, string column)
    {
        var source = WatermarkSources.GetOrAdd(key, new Core.Execution.WatermarkSource(table, column));
        if (!string.Equals(source.Table, table, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(source.Column, column, StringComparison.OrdinalIgnoreCase))
            throw new ExecutionException("A WATERMARK key cannot track different sources. Give each table and column its own KEY.");
    }

    private Dictionary<string, string> _watermarksBeforeTransaction = [];
    /// <summary>In a fork: the unsaved job state it started with. What differs from it at the end is the branch's own.</summary>
    private Dictionary<string, string> _jobStateAtFork = [];
    public Dictionary<string, string> SessionJobState => _sessionJobState;

    private readonly VariableScopeManager _variableScopeManager;
    private readonly EvaluatorComponentRegistry _registry;
    private readonly QueryCompiler _queryCompiler;
    private readonly ExecutionMetricsReporter _metricsReporter;
    private readonly DataSourceManager _dataSourceManager;
    private readonly ExpressionEvaluator _expressionEvaluator;
    private readonly ProcedureExecutor _procedureExecutor;
    private readonly DataConstraintValidator _constraintValidator;
    private readonly EvaluatorSpillCoordinator _spillCoordinator;
    private readonly BatchPipelineHelper _batchPipelineHelper = new();
    private readonly Dictionary<Type, IStatementHandler> _statementHandlers = new();

    private readonly Stack<Row> _outerRowStack = new();
    private readonly ETL_SQL.Core.Common.LruCache<SubqueryCacheKey, ETL_SQL.Core.Data.SubqueryResult> _subqueryCache;
    private readonly Dictionary<NodeReuseKey, ExecutionNode> _nodeReuseMap = new();
    private readonly TransactionManager _transactionManager = new();
    private readonly ISpillStore _spillStore;
    private AdaptiveExecutionController? _adaptiveController;
    private AdaptiveAdvisor? _adaptiveAdvisor;
    private bool _ownsAdaptiveAdvisor;
    private readonly AdaptiveRuntimeMetrics _adaptiveMetrics = new();
    private ResourceSignalSampler? _adaptiveSampler;
    private CancellationTokenSource? _adaptiveSamplerCts;
    private Task? _adaptiveSamplerTask;
    private Action<string, string?, ConsoleColor>? _onMessageHandler;

    public ISpillStore SpillStore => _spillStore;
    public ETL_SQL.Core.Execution.IOperationLedger? Ledger { get; set; }

    public QueryCompiler QueryCompiler => _registry.QueryCompiler;
    public ExpressionEvaluator ExpressionEvaluator => _registry.ExpressionEvaluator;
    public ProcedureExecutor ProcedureExecutor => _registry.ProcedureExecutor;
    public DataSourceManager DataSourceManager => _registry.DataSourceManager;
    public SchemaManager SchemaManager => _registry.SchemaManager;
    public ExecutionMetricsReporter MetricsReporter => _registry.MetricsReporter;

    /// <summary>Current transaction nesting level.</summary>
    public int TranCount => _transactionManager.TranCount;
    internal object? ActiveInMemoryTransactionToken => _transactionManager.ActiveInMemoryTransactionToken;
    internal object? EffectiveInMemoryTransactionToken =>
        _transactionManager.ActiveInMemoryTransactionToken
        ?? _forkParent?.EffectiveInMemoryTransactionToken;
    public Task EnlistInTransaction(IDataSource source) => _transactionManager.EnlistDataSource(source, CancellationToken);

    private readonly EvaluatorOptions _options;
    public EvaluatorOptions Options => _options;

    public bool AutoRollbackOnFinish { get => _options.AutoRollbackOnFinish; set => _options.AutoRollbackOnFinish = value; }

    public IReportContext ReportContext => _registry.ReportContext;

    public long TempTableSpillThresholdRows { get => _options.TempTableSpillThresholdRows; set => _options.TempTableSpillThresholdRows = value; }
    public int MaxRecursiveDepth
    {
        get => _options.MaxRecursiveDepth;
        // The CTE iteration limit only. It used to overwrite the shared five-level nesting
        // guardrail (SecurityService.MaxRecursiveDepth), which made that guardrail 10000.
        set => _options.MaxRecursiveDepth = value;
    }
    public int CurrentRecursiveDepth { get; set; } = 0;

    // #257: how many Evaluate calls are running; only the outermost ends a run and its transactions.
    private int _evaluateNesting;

    private static bool MarkFaulted(ref bool faulted)
    {
        faulted = true;
        return false;
    }
    public string? LastIndexUsedName { get; set; }

    public bool AllowUnknownFileTypes { get => _options.AllowUnknownFileTypes; set => _options.AllowUnknownFileTypes = value; }
    public bool AllowLargeFileOperationCount { get => _options.AllowLargeFileOperationCount; set => _options.AllowLargeFileOperationCount = value; }
    public int? DirectoryDepthLimit { get; set; }
    public bool AllowDeepRecursion { get => _options.AllowDeepRecursion; set => _options.AllowDeepRecursion = value; }
    public bool AllowLargeStringResults { get => _options.AllowLargeStringResults; set => _options.AllowLargeStringResults = value; }
    public HashSet<string> AllowedFileTypeOverrides => _options.AllowedFileTypeOverrides;

    public int MaxParallelDegree
    {
        get => _options.MaxParallelDegree;
        set { _options.MaxParallelDegree = value; _securityService.MaxParallelDegree = value; }
    }
    public long MaxStringResultSize
    {
        get => _options.MaxStringResultSize;
        set { _options.MaxStringResultSize = value; _securityService.MaxStringResultSize = value; }
    }
    public int RegexMatchTimeoutMs
    {
        get => _options.RegexMatchTimeoutMs;
        set { _options.RegexMatchTimeoutMs = value; _securityService.RegexMatchTimeout = TimeSpan.FromMilliseconds(value); }
    }
    public string? CurrentScriptPath { get; set; }
    private string? _startedScriptPath;
    public string? JobStateScriptPath => _startedScriptPath ?? CurrentScriptPath;
    /// <summary>When true (default), file-backed scripts are sealed via <see cref="SecurityService.SecureScriptForRun"/> on first run.</summary>
    public bool SealScriptOnFirstRun { get; set; } = true;
    private string? _saveWarningGivenFor;
    /// <summary>
    /// When false (server, report, and unattended hosts), first-run sealing never falls back to an
    /// interactive console prompt even if stdin is not redirected.
    /// </summary>
    public bool AllowInteractivePasswordPrompt { get; set; } = true;
    public string? CurrentSectionLabel { get; set; }
    public string WorkingDirectory { get; set; } = Directory.GetCurrentDirectory();
    public int MaxFileOperations
    {
        get => _options.MaxFileOperations;
        set { _options.MaxFileOperations = value; _securityService.MaxFileOperations = value; }
    }
    public int MaxGroupingSets { get => _options.MaxGroupingSets; set => _options.MaxGroupingSets = value; }
    public long MaxSessionSize { get => _options.MaxSessionSize; set => _options.MaxSessionSize = value; }
    public int MaxLastResultRows { get => _options.MaxLastResultRows; set => _options.MaxLastResultRows = value; }
    public int MaxGenerateRows { get => _options.MaxGenerateRows; set => _options.MaxGenerateRows = value; }
    public int MaxSmtpEmailsPerScript { get => _options.MaxSmtpEmailsPerScript; set => _options.MaxSmtpEmailsPerScript = value; }
    private int _smtpEmailsSentThisScript;
    public int SmtpEmailsSentThisScript => _smtpEmailsSentThisScript;
    public void RecordSmtpEmailSend()
    {
        var count = System.Threading.Interlocked.Increment(ref _smtpEmailsSentThisScript);
        if (MaxSmtpEmailsPerScript >= 0 && count > MaxSmtpEmailsPerScript)
        {
            throw new SecurityException($"SMTP send limit exceeded: this script attempted to send {count} emails, but MAX_SMTP_EMAILS_PER_SCRIPT is {MaxSmtpEmailsPerScript}.");
        }
        // Enterprise ceiling binds regardless of the local (SET-overridable) limit above.
        if (IsEnterpriseGoverned)
            ETL_SQL.Core.Governance.OperationPolicyBoundary.EnforceCeiling(this,
                "Security:MaxSmtpEmailsPerScript", count, "<smtp-send>");
    }
    public int MaxInternalOperations
    {
        get => _options.MaxInternalOperations;
        set { _options.MaxInternalOperations = value; _securityService.MaxInternalOperations = value; }
    }
    public int MaxConnectionsPerScript { get => _options.MaxConnectionsPerScript; set => _options.MaxConnectionsPerScript = value; }
    /// <summary>Rows this execution may process before it is aborted; 0 disables the ceiling.</summary>
    public long MaxRowsProcessed
    {
        get => _options.MaxRowsProcessed;
        set
        {
            _options.MaxRowsProcessed = value;
            _registry.TelemetryManager.MaxRowsProcessed = value;
        }
    }
    public int MaxTempTablesPerScript { get => _options.MaxTempTablesPerScript; set => _options.MaxTempTablesPerScript = value; }
    public int MaxVariablesPerScript { get => _options.MaxVariablesPerScript; set => _options.MaxVariablesPerScript = value; }
    public int MaxVisualsPerScript { get => _options.MaxVisualsPerScript; set => _options.MaxVisualsPerScript = value; }

    public bool IsPersistentSession { get; set; }
    public bool IsResuming { get; set; }
    public string? ResumeLabel { get; set; }
    public int QuarantineReplayDepth { get; set; }
    public Script? CurrentScript { get; private set; }
    public Script? LastReplayCandidateScript { get; private set; }
    public List<object?>? Parameters { get; set; }
    /// <summary>Start-of-week day for RELDATE W/WS/WE anchors. Settable at runtime via SET WEEK_START_DAY.</summary>
    public DayOfWeek WeekStartDay { get => _options.WeekStartDay; set => _options.WeekStartDay = value; }
    /// <summary>How slash dates in text are read (MDY or DMY). Settable at runtime via SET DATEFORMAT.</summary>
    public ETL_SQL.Core.Data.DateOrder DateOrder { get => _options.DateOrder; set => _options.DateOrder = value; }

    /// <summary>The clock a statement reads its date from (FND-024 D-6). Tests inject a fixed one.</summary>
    internal TimeProvider StatementClock { get; set; } = TimeProvider.System;

    /// <inheritdoc/>
    public DateTime? StatementDate { get; private set; }

    // Statements running inside a statement (a function or procedure body called from an
    // expression) keep the outer statement's date; only an outermost statement fixes a new one.
    private int _statementDateDepth;

    // The statement that LogOncePerStatement reports for, and what each statement has reported. The
    // key is the statement in the script, so a loop that runs it again doesn't repeat its notices.
    private Statement? _noticeStatement;
    private System.Runtime.CompilerServices.ConditionalWeakTable<Statement, HashSet<string>> _statementNotices = new();

    /// <summary>
    /// Statements that only run other statements. Each statement they run fixes its own date, as
    /// each would on its own; a container never holds one date over its body.
    /// </summary>
    private static bool IsStatementContainer(Statement statement) => statement
        is BlockStatement or IfStatement or WhileStatement or ForStatement or ForeachStatement
        or TryCatchStatement or ParallelStatement or ParallelForStatement or ExecStatement
        or ExecuteStatement or GoStatement or NoOpStatement;
    /// <summary>Hash-mismatch policy for script integrity checks. Settable at runtime via SET SCRIPT_HASH_POLICY.</summary>
    public string ScriptHashPolicy { get => _options.ScriptHashPolicy; set => _options.ScriptHashPolicy = value; }
    /// <summary>When true, string comparisons are case-sensitive. Defaults to false. Settable at runtime via SET CASE_SENSITIVE.</summary>
    public bool CaseSensitiveComparison
    {
        get => _options.CaseSensitiveComparison;
        set
        {
            if (!JobId.IsAssigned && value != CaseSensitiveComparison)
            {
                if (WatermarkSources.Count != 0 || PendingJobStateUpdates.Count != 0)
                    throw new ExecutionException("Set CASE_SENSITIVE before using job state or watermarks.");
                var comparer = value ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
                try
                {
                    _sessionJobState = new(_sessionJobState, comparer);
                }
                catch (ArgumentException ex)
                {
                    throw new ExecutionException("Session job state keys differ only in case.", ex);
                }
                _pendingJobStateUpdates = new(comparer);
                WatermarkKeys = new(comparer);
                WatermarkSources = new(comparer);
            }
            _options.CaseSensitiveComparison = value;
        }
    }

    /// <summary>
    /// When true, <c>EXPECT</c> rules report what they would do without enforcing it. Session
    /// state rather than an option, so it resets with the session and never persists into a job.
    /// </summary>
    public bool DataQualityDryRun { get; set; }
    /// <summary>
    /// Per-run data-quality outcomes accumulated by <c>EXPECT</c> rule enforcement. Stays empty
    /// (and costs nothing) when no statement carries rules.
    /// </summary>
    public ETL_SQL.Core.Quality.DataQualityReport DataQuality { get; } = new();

    /// <summary>
    /// Per-attempt target write outcomes for <c>ASSERT JOB ROWS_WRITTEN</c> and <c>ROWS_QUARANTINED</c>.
    /// Shared by reference across nested evaluators and parallel forks (E-4).
    /// </summary>
    public ETL_SQL.Core.Execution.Effects.TargetWriteOutcomes TargetWriteOutcomes { get; private set; } = new();

    private ETL_SQL.Core.Data.IJobMetricsProvider? _jobMetrics;
    private bool _jobMetricsAssigned;

    /// <summary>
    /// Previous runs' recorded metrics for <c>ASSERT JOB … OF HISTORICAL</c>. Resolved from DI
    /// unless assigned explicitly — assigning wins, including assigning null to represent a host
    /// with no orchestrator history (pure engine / embedded). There, HISTORICAL predicates fail
    /// with a clear message while collector-backed predicates still evaluate.
    /// </summary>
    public ETL_SQL.Core.Data.IJobMetricsProvider? JobMetrics
    {
        get
        {
            if (_jobMetricsAssigned) return _jobMetrics;
            _jobMetrics = _serviceProvider?.GetService(typeof(ETL_SQL.Core.Data.IJobMetricsProvider))
                as ETL_SQL.Core.Data.IJobMetricsProvider;
            _jobMetricsAssigned = true;
            return _jobMetrics;
        }
        set
        {
            _jobMetrics = value;
            _jobMetricsAssigned = true;
        }
    }
    public bool UseColumnarTempTables { get => _options.UseColumnarTempTables; set => _options.UseColumnarTempTables = value; }
    public bool LineageEnabled { get => _options.LineageEnabled; set => _options.LineageEnabled = value; }
    public string? LineageNamespace { get => _options.LineageNamespace; set => _options.LineageNamespace = value; }
    public string? JobName { get => _options.JobName; set => _options.JobName = value; }
    public Core.Data.JobId JobId { get => _options.JobId; set => _options.JobId = value; }
    public bool JobStateRefused { get => _options.JobStateRefused; set => _options.JobStateRefused = value; }
    public string? AssignedJobName { get => _options.AssignedJobName ?? JobName; set => _options.AssignedJobName = value; }
    public bool LineageImportCatalog { get => _options.LineageImportCatalog; set => _options.LineageImportCatalog = value; }
    public bool TruncateString { get => _options.TruncateString; set => _options.TruncateString = value; }
    public bool SkipError { get => _options.SkipError; set => _options.SkipError = value; }

    /// <summary>Last script lexing duration in milliseconds.</summary>
    public long LastLexTimeMs { get; set; }
    /// <summary>Last script parsing duration in milliseconds.</summary>
    public long LastParseTimeMs { get; set; }
    /// <summary>Last script total execution duration in milliseconds.</summary>
    public long LastExecTimeMs { get; set; }


    /// <summary>Size of row batches used during streaming operations.</summary>
    public int BatchSize { get => _options.BatchSize; set => _options.BatchSize = value; }

    /// <summary>Target byte footprint per batch before flushing or splitting.</summary>
    public long BatchTargetBytes { get => _options.BatchTargetBytes; set => _options.BatchTargetBytes = value; }

    /// <summary>Number of batches held in memory before spilling to disk for #temp tables.</summary>
    public int MaxInMemoryBatches { get => _options.MaxInMemoryBatches; set => _options.MaxInMemoryBatches = value; }

    /// <summary>Maximum rows to fetch per page for remote FOREACH pushdown.</summary>
    public int ForeachPageSize { get => _options.ForeachPageSize; set => _options.ForeachPageSize = value; }

    /// <summary>
    /// Whether to output detailed execution logs for this evaluator instance.
    /// Reads the global Logger.IsVerbose as a fallback so that a process-wide verbose
    /// flag still takes effect, but setting this property does NOT mutate the global
    /// flag — avoiding race conditions when multiple Evaluators run concurrently.
    /// </summary>
    public bool IsVerbose
    {
        get => _options.IsVerbose || _logger.IsVerbose;
        set => _options.IsVerbose = value;
    }

    /// <summary>If true, Log messages are captured in the Messages list instead of direct console output.</summary>
    public bool RedirectOutput { get => _options.RedirectOutput; set => _options.RedirectOutput = value; }

    /// <summary>Limit the number of rows returned for previews.</summary>
    public int? PreviewLimit { get => _options.PreviewLimit; set => _options.PreviewLimit = value; }

    /// <summary>Unsafe local-dev escape hatch allowing plaintext secrets to remain in saved source.</summary>
    public bool AllowPlaintextSecrets { get => _options.AllowPlaintextSecrets; set => _options.AllowPlaintextSecrets = value; }

    public bool NoSaveSensitive { get => _options.NoSaveSensitive; set => _options.NoSaveSensitive = value; }
    public bool NoSaveConnection
    {
        get => _options.NoSaveConnection;
        set
        {
            _options.NoSaveConnection = value;
            if (_lineageTracker != null)
            {
                _lineageTracker.NoSaveConnection = value;
            }
        }
    }
    public bool ConnectionEncryption { get => _options.ConnectionEncryption; set => _options.ConnectionEncryption = value; }

    /// <summary>Master password for decrypting connection strings.</summary>
    public string? MasterPassword { get; set; }

    /// <summary>
    /// Set by the host for a run inside an Orchestrator worker. Workers do not inherit the service's
    /// master password, so a value sealed with a script password cannot be opened there; this only
    /// changes the diagnostic, so it names the ways that do work.
    /// </summary>
    public bool IsOrchestratorWorker { get; set; }

    /// <summary>Why a password-sealed value cannot be opened in an Orchestrator worker. Names no value.</summary>
    public const string OrchestratorWorkerPasswordGuidance =
        "This Orchestrator job holds a value sealed with a script password, and from v0.24.0 Orchestrator " +
        "workers no longer receive ETL_SQL_MASTER_PASSWORD from the service environment. Publish the script " +
        "as a bundle (its secrets are re-sealed for this host), read the value from a secret store or " +
        "shared secret reference instead, or run the script from the CLI with its password.";


    /// <summary>Script-level password for encryption/decryption of sensitive data within the script.</summary>
    public string? ScriptPassword { get; set; }

    /// <summary>Event raised when a batch of rows is processed.</summary>
    public Action<long>? OnBatchProcessed { get; set; }

    /// <summary>Event raised when a new result set is produced.</summary>
    public Action<DataTable>? OnResultSet { get; set; }

    /// <summary>Event raised when a new visual is created (Interactive Mode).</summary>
    public Action<CreateVisualStatement>? OnVisualCreated { get; set; }

    /// <summary>Event raised when a diagnostic message is emitted (Interactive Mode).</summary>
    public Action<Diagnostic>? OnMessage { get; set; }

    private readonly object _lastResultSetsLock = new();
    private readonly object _messagesLock = new();

    /// <summary>The result set of the last executed query.</summary>
    public DataTable? LastResult { get; set; }

    /// <summary>Collection of all result sets produced during the last execution.</summary>
    public List<DataTable> LastResultSets { get; } = new();

    /// <summary>Named environment sets created by CREATE SETS.</summary>
    public IDictionary<string, NamedSet> NamedSets { get; } = new Dictionary<string, NamedSet>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Optional prompt callback for interactive USE SETS WITH_PROMPT. Null = non-interactive (auto-proceed).</summary>
    public Func<string, Task<bool>>? OnPrompt { get; set; }

    /// <summary>Whether to capture execution metrics for profiling.</summary>
    public bool IsJsonMode { get; set; }

    /// <summary>Whether to run in dry-run mode (no side effects).</summary>
    public bool IsWhatIf { get; set; }

    // Only guarded preview checks may resolve these. Live reads, writes and session saves use Connections.
    internal Dictionary<string, IDataSource> PreviewConnections { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The notices of a connector that this run has shown, by statement (#633).</summary>
    internal Dictionary<object, HashSet<string>> ShownWriteNotices { get; } = new(ReferenceEqualityComparer.Instance);

    /// <summary>Tables that a dry run made so that an INSERT could be checked. The real run must not find them (#397).</summary>
    internal HashSet<string> PreviewTempTables { get; } = new(StringComparer.OrdinalIgnoreCase);

    internal async Task ClearPreviewConnectionsAsync()
    {
        foreach (var name in PreviewTempTables)
            if (_connections.Remove(name, out var table)) await table.DisposeAsync();
        PreviewTempTables.Clear();
        foreach (var source in PreviewConnections.Values)
        {
            try { await source.DisposeAsync(); }
            catch (Exception) { _logger.Debug("Could not dispose a preview connection."); }
        }
        PreviewConnections.Clear();
    }

    /// <summary>Whether to display a graphical execution tree during the script run.</summary>
    public bool DisplayExecuteTree { get; set; } = true;

    /// <summary>Whether to reuse execution nodes for identical statements in loops to keep the pipeline view clean.</summary>
    public bool ReuseLoopNodes { get; set; } = true;

    /// <summary>Whether the engine is in interactive mode (e.g. Notebooks/REPL).</summary>
    public bool InteractiveMode { get; set; } = false;

    /// <summary>Whether the engine is in dry-run mock mode for testing and preview.</summary>
    public bool IsMockMode { get; set; } = false;

    public IServiceProvider ServiceProvider => _serviceProvider;

    public int JoinSpillThreshold { get => _options.JoinSpillThreshold; set => _options.JoinSpillThreshold = value; }
    public int ExternalHashPartitions { get => _options.ExternalHashPartitions; set => _options.ExternalHashPartitions = value; }
    public int ExternalSortChunkSize { get => _options.ExternalSortChunkSize; set => _options.ExternalSortChunkSize = value; }
    public int WindowSpillThreshold { get => _options.WindowSpillThreshold; set => _options.WindowSpillThreshold = value; }
    public int OperatorMemoryGrantMB { get => _options.OperatorMemoryGrantMB; set => _options.OperatorMemoryGrantMB = value; }
    public MemoryGovernorPolicy MemoryGovernorPolicy { get => _options.MemoryGovernorPolicy; set => _options.MemoryGovernorPolicy = value; }
    public bool AdaptiveExecutionEnabled
    {
        get => _options.AdaptiveExecutionEnabled;
        set
        {
            _options.AdaptiveExecutionEnabled = value;
            if (value) EnsureAdaptiveAdvisor();
            else
            {
                if (_ownsAdaptiveAdvisor)
                    _adaptiveAdvisor?.Dispose();
                _adaptiveAdvisor = null;
                _ownsAdaptiveAdvisor = false;
            }
        }
    }
    public AdaptiveAdvisor? AdaptiveAdvisor => _adaptiveAdvisor;
    public AdaptiveRuntimeMetrics AdaptiveMetrics => _adaptiveMetrics;
    public long SubquerySpillThresholdRows { get => _options.SubquerySpillThresholdRows; set => _options.SubquerySpillThresholdRows = value; }
    public bool SpillEncryptionEnabled
    {
        get => _options.SpillEncryptionEnabled || (ExecutionPolicy is { IsEnrolled: true } snapshot
            && snapshot.GovernedValues.TryGetValue("Security:RequireSpillEncryption", out var governed)
            && bool.TryParse(governed, out var required) && required);
        set => _options.SpillEncryptionEnabled = value;
    }
    public bool SpillCompressionEnabled { get => _options.SpillCompressionEnabled; set => _options.SpillCompressionEnabled = value; }
    public string SpillCompressionLevel { get => _options.SpillCompressionLevel; set => _options.SpillCompressionLevel = value; }
    public string SpillFormat { get => _options.SpillFormat; set => _options.SpillFormat = value; }
    public long SpillMinimumFreeBytes { get; set; } = DefaultThresholds.SpillMinimumFreeDiskMB(null) * 1024L * 1024L;

    private bool IsProtectedVariable(string name) =>
        _variableScopeManager.TryGetVariableMetadata(name, out var meta) && meta.IsProtected;

    public string? DecryptValue(string? val)
    {
        if (string.IsNullOrEmpty(val)) return val;
        if (!ETL_SQL.Common.CryptoUtils.IsEncrypted(val)) return val;

        // Priority: ScriptPassword > MasterPassword > MachineKey
        string? pwd = ScriptPassword ?? MasterPassword ?? ETL_SQL.Services.SecurityService.GetMachineKey();
        if (string.IsNullOrEmpty(pwd)) return val;

        if (IsOrchestratorWorker && string.IsNullOrEmpty(ScriptPassword) && string.IsNullOrEmpty(MasterPassword))
        {
            try
            {
                return ETL_SQL.Common.CryptoUtils.Decrypt(val, pwd);
            }
            catch (ExecutionException)
            {
                // Only the machine key was available, and it did not open the value.
                throw new ScriptPasswordUnavailableException(OrchestratorWorkerPasswordGuidance);
            }
        }

        try
        {
            return ETL_SQL.Common.CryptoUtils.Decrypt(val, pwd);
        }
        catch (ExecutionException) when (OpenWithMachineKey(val) is { } opened)
        {
            return opened;
        }
    }

    /// <summary>
    /// Published scripts are encrypted with the key of this host, whatever password the run has for its own files.
    /// Null when that key does not open the value either, so that the first error stands.
    /// </summary>
    private static string? OpenWithMachineKey(string value)
    {
        try
        {
            return ETL_SQL.Common.CryptoUtils.Decrypt(value, ETL_SQL.Services.SecurityService.GetMachineKey());
        }
        catch (ExecutionException)
        {
            return null;
        }
    }


    /// <summary>The ID of the currently executing node in this task/context.</summary>
    public Guid? CurrentNodeId
    {
        get => ExecutionNode.Current.Value?.Id;
        set => ExecutionNode.Current.Value = value.HasValue ? Telemetry.ExecutionTree.GetNode(value.Value) : null;
    }

    /// <summary>Interface for managing Docker database containers.</summary>
    public IDockerManager DockerManager => _dockerManager;

    /// <summary>Interface for tracking data lineage.</summary>
    public ILineageTracker LineageTracker => _lineageTracker!;

    /// <summary>Manager for session persistence and cleanup.</summary>
    public ISessionStateManager SessionStateManager => _sessionStateManager;

    public ILogger Logger => _logger;
    public IDatasetRegistry? DatasetRegistry { get; set; }

    /// <summary>
    /// Registry caller-permission string (e.g. "UserId=7" or "IsAdmin=true") used to ACL-gate
    /// dataset access. Set by the portal host beside <see cref="DatasetRegistry"/>; null/empty
    /// means fail-closed (PRIVATE datasets denied, PUBLIC still allowed).
    /// </summary>
    public string? DatasetCallerContext { get; set; }

    /// <summary>
    /// Id of the report whose script is executing, used to link any datasets it CREATEs to their
    /// owning report (and, via the report, their folder for PUBLIC access checks). Set by the
    /// portal host beside <see cref="DatasetRegistry"/>; null in non-portal/standalone runs.
    /// </summary>
    public int? DatasetOwningReportId { get; set; }

    /// <summary>
    /// Portal-managed at-rest key (base64) used to encrypt/decrypt cached dataset parquet, so the
    /// cache is bound to the portal (not the host) and is portable. Set by the portal host beside
    /// <see cref="DatasetRegistry"/>; null/empty falls back to host-bound ENCRYPT=MACHINE.
    /// </summary>
    public string? DatasetAtRestKey { get; set; }

    /// <summary>
    /// Host-owned key provider used to resolve dataset encryption material just in time. The
    /// provider and server-derived scope replace long-lived raw key state in managed hosts.
    /// </summary>
    public ETL_SQL.Core.Security.IKeyMaterialProvider? DatasetKeyMaterialProvider { get; set; }
    public string DatasetKeyScope { get; set; } = "standalone-host";
    public string? CheckpointKeyScope { get; set; }

    public async ValueTask<ETL_SQL.Core.Security.ResolvedKeyMaterial?> ResolveDatasetKeyAsync(
        string? version = null,
        CancellationToken cancellationToken = default)
    {
        if (DatasetKeyMaterialProvider is null) return null;
        return await DatasetKeyMaterialProvider.ResolveAsync(
            new ETL_SQL.Core.Security.KeyMaterialRequest(
                DatasetKeyScope,
                ETL_SQL.Core.Security.KeyPurpose.Dataset,
                version),
            cancellationToken);
    }

    /// <summary>
    /// Unique identifier for the current session.
    /// Setting this also stamps all subsequent log output from this Evaluator
    /// with the session ID for correlation across concurrent sessions.
    /// </summary>
    public string? SessionId
    {
        get => _sessionId;
        set
        {
            var val = value;
            if (_sessionId != null) _sessionStateManager.UnregisterActiveSession(_sessionId);
            _sessionId = val;
            if (_sessionId != null) _sessionStateManager.RegisterActiveSession(_sessionId);
            _logger.SessionId = val;
        }
    }
    private string? _sessionId = Guid.NewGuid().ToString("N");

    /// <summary>
    /// The root directory for the current session (metadata, logs, and spills).
    /// Defaults to the configured session-manager root if not explicitly provided.
    /// </summary>
    public string SessionRoot
    {
        get => _sessionRoot ?? _sessionStateManager.SessionRoot;
        set => _sessionRoot = value;
    }
    private string? _sessionRoot;


    /// <summary>Cache for scalar subquery results to avoid redundant execution.</summary>
    public ETL_SQL.Core.Common.LruCache<SubqueryCacheKey, ETL_SQL.Core.Data.SubqueryResult> SubqueryCache => _subqueryCache;

    /// <summary>Token used to cancel long-running operations in this context.</summary>
    public System.Threading.CancellationToken CancellationToken { get; private set; } = System.Threading.CancellationToken.None;

    /// <summary>Stack of row contexts for correlated subquery resolution.</summary>
    public Stack<Row> OuterRowStack => _outerRowStack;
    public long CteScopeId { get; set; }

    /// <summary>Registry of all scalar and aggregate functions available in the session.</summary>
    public Core.Functions.IFunctionRegistry FunctionRegistry => _functionRegistry;

    /// <summary>Registry for shared language help documentation.</summary>
    public Core.Interfaces.ILanguageHelpRegistry LanguageHelp => _languageHelp;



    // Consolidated Unified Constructor for DI and Sessions
    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    public Evaluator(
        IEnumerable<IStatementHandler> handlers,
        IServiceProvider serviceProvider,
        Core.Functions.IFunctionRegistry functionRegistry,
        ILineageTracker lineageTracker,
        IDockerManager dockerManager,
        IConnectorRegistry connectorRegistry,
        ISessionStateManager sessionStateManager,
        SecurityService securityService,
        ILogger logger,
        Core.Interfaces.ILanguageHelpRegistry languageHelp,
        EvaluatorComponentRegistry? registry = null,
        ConcurrentDictionary<string, IDataSource>? connections = null,
        VariableScopeManager? variableScopeManager = null,
        ExecutionTree? executionTree = null,
        IReportContext? reportContext = null,
        EvaluatorOptions? options = null)
    {
        _serviceProvider = serviceProvider;
        _functionRegistry = functionRegistry;
        _lineageTracker = lineageTracker;
        _dockerManager = dockerManager;
        _connectorRegistry = connectorRegistry;
        _sessionStateManager = sessionStateManager;
        _securityService = securityService;
        _logger = logger;
        _languageHelp = languageHelp;
        _bufferManager = _serviceProvider?.GetService<IBufferManager>();

        _options = options ?? new EvaluatorOptions { MaxSmtpEmailsPerScript = _securityService.MaxSmtpEmailsPerScript };
        _registry = registry ?? new EvaluatorComponentRegistry();
        _subqueryCache = new ETL_SQL.Core.Common.LruCache<SubqueryCacheKey, ETL_SQL.Core.Data.SubqueryResult>(_options.SubqueryCacheSize);
        _subqueryCache.OnEvictedAsync = async (val) =>
        {
            try { await val.DisposeAsync(); }
            catch (Exception ex) { _logger.Debug("Error disposing evicted subquery result: {ErrorType}", ex.GetType().Name); }
        };

        _variableScopeManager = variableScopeManager ?? new VariableScopeManager();
        _registry.Initialize(this, _logger, _variableScopeManager, reportContext, _serviceProvider);

        Telemetry.ExecutionTree.Clear();
        if (executionTree != null)
        {
            foreach (var node in executionTree.GetAllNodes()) Telemetry.ExecutionTree.AddNode(node);
        }
        _connections = connections ?? new ConcurrentDictionary<string, IDataSource>(StringComparer.OrdinalIgnoreCase);

        _queryCompiler = _registry.QueryCompiler;
        _metricsReporter = _registry.MetricsReporter;
        _expressionEvaluator = _registry.ExpressionEvaluator;
        _spillStore = _registry.SpillStore;
        _dataSourceManager = _registry.DataSourceManager;
        _procedureExecutor = _registry.ProcedureExecutor;
        _constraintValidator = new DataConstraintValidator(_expressionEvaluator, _connections);
        _spillCoordinator = new EvaluatorSpillCoordinator(this, _logger);
        _transactionManager.AttachWriteOutcomes(TargetWriteOutcomes);

        var ledgerFactory = _serviceProvider?.GetService(typeof(ETL_SQL.Core.Execution.IOperationLedgerFactory)) as ETL_SQL.Core.Execution.IOperationLedgerFactory;
        if (ledgerFactory != null)
        {
            Ledger = ledgerFactory.Create(SessionRoot, SessionId ?? "temp");
        }

        // Link Telemetry to registry components if needed, or initialized via registry.Initialize
        Telemetry.IsProfiling = _options.IsProfiling;

        Functions.BuiltInFunctions.Register(functionRegistry);
        LanguageHelpService.Initialize(languageHelp);

        foreach (var h in handlers)
        {
            _statementHandlers[h.SupportedStatementType] = h;
        }

        if (_statementHandlers.TryGetValue(typeof(SelectStatement), out var selectHandler))
        {
            _statementHandlers[typeof(SetOperationStatement)] = selectHandler;
        }

        SessionId = Guid.NewGuid().ToString("N")[..8];

        var config = _serviceProvider?.GetService<Microsoft.Extensions.Configuration.IConfiguration>();
        if (options == null)
        {
            InitializeThresholds(config);
        }
        else if (_bufferManager is IMemoryGrantArbiter coordinatorArbiter)
        {
            MemoryArbiter = new SessionScopedMemoryArbiter(_bufferManager, coordinatorArbiter, () => SessionId);
        }

        if (_lineageTracker != null)
        {
            if (_lineageTracker is LineageTracker runtimeTracker)
            {
                runtimeTracker.NamespaceResolver = alias =>
                    _connections.TryGetValue(alias, out var source) && source != null
                        ? Engine.Lineage.OpenLineageExporter.ResolveConnectionNamespace(alias, source, NoSaveConnection)
                        : null;
            }
            _lineageTracker.ConnectionResolver = alias =>
            {
                if (!_connections.TryGetValue(alias, out var ds) || ds == null)
                    return LineageSourceDescriptor.Unknown;

                var (server, database) = ds.GetLineageLocation();

                // Connectors that cannot parse their own connection string still expose a Path — the
                // database name for SQL sources, the file for file sources. Use it rather than
                // reporting nothing, unless it is the address of a service: that names a host, and its
                // path or query can be the credential (a webhook URL, for example).
                string? path = ds.Path;
                bool pathIsPlaceholder = string.IsNullOrEmpty(path)
                    || path.Equals(ds.ConnectorType, StringComparison.OrdinalIgnoreCase)
                    || Core.LineageTracker.IsAddress(path)
                    || ds.ConnectorType?.ToUpperInvariant() is "API" or "WEBHOOK" or "SMTP" or "SHAREPOINT";
                string? usablePath = pathIsPlaceholder ? null : path;

                bool isFile = Core.LineageTracker.IsFileConnector(ds.ConnectorType);
                if (!isFile) database ??= usablePath;

                var lineageName = ConnectionDeclarations.LineageNameOf(ds);
                // A table with three parts starts with the project on BigQuery, and with the database elsewhere.
                if (lineageName != null && !isFile && database == null)
                    database = ds.Options?.GetValueOrDefault(ds.ConnectorType?.ToUpperInvariant() == "BIGQUERY" ? "PROJECT_ID" : "DATABASE");

                return new LineageSourceDescriptor(
                    ds.ConnectorType,
                    server,
                    database,
                    FilePath: isFile ? usablePath : null,
                    lineageName,
                    Place: isFile ? null : Engine.Lineage.OpenLineageExporter.PlaceOf(ds));
            };
            _lineageTracker.NoSaveConnection = NoSaveConnection;
        }

        _logger.Info("Evaluator initialized.");

        // Standard OnMessage hook for capturing output into the Messages list
        // Filter by SessionId to avoid cross-pollination from background tasks
        _onMessageHandler = (msg, sid, col) =>
        {
            if (RedirectOutput && sid == SessionId)
            {
                var scrubbed = Scrub(msg);
                lock (_messagesLock)
                {
                    Messages.Add(new LogEntry(scrubbed, col, DateTime.UtcNow));
                    if (Messages.Count > MaxMessages)
                        Messages.RemoveAt(0);
                }
            }
        };
        _logger.OnMessage += _onMessageHandler;

        // Register for spill orchestration
        _bufferManager?.RegisterSpillable(this);
    }

    private void InitializeThresholds(Microsoft.Extensions.Configuration.IConfiguration? config)
    {
        if (config != null)
        {
            ReportContext.TemplatePath = config.GetValue<string>("Reporting:TemplatePath") ?? "./Templates";
        }

        MaxInMemoryBatches = DefaultThresholds.MaxInMemoryBatches(config);
        ForeachPageSize = DefaultThresholds.ForeachPageSize(config);
        JoinSpillThreshold = DefaultThresholds.JoinSpillThreshold(config);
        ExternalHashPartitions = DefaultThresholds.ExternalHashPartitions(config);
        BatchSize = DefaultThresholds.BatchSize(config);
        BatchTargetBytes = DefaultThresholds.BatchTargetBytes(config);
        MaxRecursiveDepth = DefaultThresholds.MaxRecursiveDepth(config);
        _securityService.MaxCteRecursionDepth = MaxRecursiveDepth;
        ExternalSortChunkSize = DefaultThresholds.ExternalSortChunkSize(config);
        WindowSpillThreshold = DefaultThresholds.WindowSpillThreshold(config);
        OperatorMemoryGrantMB = DefaultThresholds.OperatorMemoryGrantMB(config);
        // Bind to the host's unified resource coordinator when available (via IBufferManager);
        // otherwise configure the fallback shared arbiter from Engine:TotalMemoryGrantMB.
        if (_bufferManager is IMemoryGrantArbiter coordinatorArbiter)
        {
            MemoryArbiter = new SessionScopedMemoryArbiter(_bufferManager, coordinatorArbiter, () => SessionId);
        }
        else
        {
            MemoryGrantArbiter.Shared.TotalBudgetBytes = (long)DefaultThresholds.TotalMemoryGrantMB(config) * 1024 * 1024;
        }
        MemoryGovernorPolicy = DefaultThresholds.MemoryGovernorPolicy(config);
        _options.AdaptiveExecutionOptions = LoadAdaptiveOptions(config);
        TempTableSpillThresholdRows = DefaultThresholds.TempTableSpillThresholdRows(config);

        _options.BatchSize = BatchSize;
        _options.BatchTargetBytes = BatchTargetBytes;
        _options.SubqueryCacheSize = DefaultThresholds.SubqueryCacheSize(config);
        _options.TempTableSpillThresholdRows = TempTableSpillThresholdRows;
        SpillEncryptionEnabled = DefaultThresholds.SpillEncryptionEnabled(config);
        SpillCompressionEnabled = DefaultThresholds.SpillCompressionEnabled(config);
        SpillCompressionLevel = DefaultThresholds.SpillCompressionLevel(config);
        SpillFormat = DefaultThresholds.SpillFormat(config);
        SpillMinimumFreeBytes = DefaultThresholds.SpillMinimumFreeDiskMB(config) * 1024L * 1024L;
        MaxLastResultRows = DefaultThresholds.MaxLastResultRows(config);
        MaxMessages = config?.GetValue<int>("Engine:MaxMessages", 1000) ?? 1000;
        MaxInternalOperations = config?.GetValue<int>("Security:MaxInternalOperations", 100000) ?? 100000;
        MaxConnectionsPerScript = Math.Max(0, config?.GetValue<int>("Engine:MaxConnectionsPerScript", 100) ?? 100);
        MaxRowsProcessed = Math.Max(0, config?.GetValue<long>("Engine:MaxRowsProcessed", 0) ?? 0);
        MaxTempTablesPerScript = Math.Max(0, config?.GetValue<int>("Engine:MaxTempTablesPerScript", 100) ?? 100);
        MaxVariablesPerScript = Math.Max(0, config?.GetValue<int>("Engine:MaxVariablesPerScript", 100) ?? 100);
        MaxVisualsPerScript = Math.Max(0, config?.GetValue<int>("Engine:MaxVisualsPerScript", 100) ?? 100);
        WeekStartDay = DefaultThresholds.StartOfWeek(config);
        DateOrder = DefaultThresholds.DateOrder(config);
        ScriptHashPolicy = DefaultThresholds.ScriptHashPolicy(config);
        IsPersistentSession = DefaultThresholds.PersistenceDefault(config);
        CaseSensitiveComparison = DefaultThresholds.CaseSensitiveComparison(config);
        UseColumnarTempTables = config?.GetValue("Engine:UseColumnarTempTables", true) ?? true;
        LineageEnabled = DefaultThresholds.LineageEnabled(config);
        LineageNamespace = config?.GetValue<string>("Lineage:Namespace") ?? "etl-sql";
        LineageImportCatalog = config?.GetValue<bool>("Lineage:ImportCatalogMetadata") ?? false;
        Telemetry.TelemetryEnabled = DefaultThresholds.TelemetryEnabled(config);
        AllowPlaintextSecrets = DefaultThresholds.AllowPlaintextSecrets(config);
        NoSaveSensitive = DefaultThresholds.NoSaveSensitive(config);
        NoSaveConnection = DefaultThresholds.NoSaveConnection(config);
        ConnectionEncryption = DefaultThresholds.ConnectionEncryption(config);
        AdaptiveExecutionEnabled = _options.AdaptiveExecutionOptions.Enabled;
    }

    private static AdaptiveExecutionOptions LoadAdaptiveOptions(Microsoft.Extensions.Configuration.IConfiguration? config)
    {
        var options = new AdaptiveExecutionOptions();
        if (config == null) return options;

        var section = config.GetSection("Engine:Adaptive");
        if (!section.Exists()) return options;

        return options with
        {
            Enabled = section.GetValue("Enabled", options.Enabled),
            SampleMs = section.GetValue("SampleMs", options.SampleMs),
            CpuHigh = section.GetValue("CpuHigh", options.CpuHigh),
            CpuLow = section.GetValue("CpuLow", options.CpuLow),
            MemoryHigh = section.GetValue("MemoryHigh", options.MemoryHigh),
            MemoryLow = section.GetValue("MemoryLow", options.MemoryLow),
            GrantHigh = section.GetValue("GrantHigh", options.GrantHigh),
            GrantLow = section.GetValue("GrantLow", options.GrantLow),
            MinBatchRows = section.GetValue("MinBatchRows", options.MinBatchRows),
            MaxPipelineDepth = section.GetValue("MaxPipelineDepth", options.MaxPipelineDepth),
            MinOperatorGrantRequestMB = section.GetValue("MinOperatorGrantRequestMB", options.MinOperatorGrantRequestMB)
        };
    }

    private void EnsureAdaptiveAdvisor()
    {
        if (_adaptiveAdvisor != null) return;

        _adaptiveController ??= new AdaptiveExecutionController(
            _options.AdaptiveExecutionOptions,
            MemoryArbiter.TotalBudgetBytes,
            Environment.ProcessorCount);

        _adaptiveAdvisor = _adaptiveController.CreateAdvisor(new AdaptiveExecutionCeilings(
            BatchRows: BatchSize,
            WorkerDegree: MaxParallelDegree,
            PipelineDepth: _options.AdaptiveExecutionOptions.MaxPipelineDepth,
            SpillWriteConcurrency: 1,
            OperatorGrantRequestMB: OperatorMemoryGrantMB));
        _ownsAdaptiveAdvisor = true;
    }

    private void StartAdaptiveSampler(CancellationToken cancellationToken)
    {
        if (!AdaptiveExecutionEnabled || _adaptiveAdvisor == null || _adaptiveSamplerTask != null)
            return;

        _adaptiveSampler ??= new ResourceSignalSampler(MemoryArbiter, runtimeMetrics: AdaptiveMetrics);
        _adaptiveSamplerCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _adaptiveSamplerTask = RunAdaptiveSamplerAsync(_adaptiveSamplerCts.Token);
    }

    private async Task RunAdaptiveSamplerAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(Math.Max(50, _options.AdaptiveExecutionOptions.SampleMs)));
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                var decision = _adaptiveController?.Observe(_adaptiveSampler?.Sample() ?? new ResourceSignals(0, 0, 0, 0, 0, 0));
                if (decision is { Kind: AdaptiveDecisionKind.ScaleDown, Reason: "spill-latency-high" })
                    AdaptiveMetrics.ReportStoragePressure();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.Warning("Adaptive resource sampler stopped: " + ex.Message);
        }
    }

    private async Task StopAdaptiveSamplerAsync()
    {
        var cts = _adaptiveSamplerCts;
        var task = _adaptiveSamplerTask;
        _adaptiveSamplerCts = null;
        _adaptiveSamplerTask = null;
        if (cts == null || task == null) return;

        try
        {
            cts.Cancel();
            await task;
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            cts.Dispose();
        }
    }

    private async Task AutoExportOpenLineageAsync(System.Threading.CancellationToken ct)
    {
        var config = _serviceProvider?.GetService<Microsoft.Extensions.Configuration.IConfiguration>();
        if (config == null) return;

        // Phase 6: import database catalog metadata into lineage tags before export
        if (LineageImportCatalog)
            await ImportCatalogMetadataAsync(ct);

        var scriptName = Engine.Lineage.LineageJobName.Resolve(JobName, LineageTracker.GlobalMetadata, CurrentScriptPath);
        var sid = SessionId ?? "session";
        var jobNamespace = LineageNamespace ?? "etl-sql";

        var connectionNamespaces = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in Connections)
        {
            if (kv.Value != null)
            {
                connectionNamespaces[kv.Key] = Engine.Lineage.OpenLineageExporter.ResolveConnectionNamespace(kv.Key, kv.Value, NoSaveConnection);
            }
        }

        var olFile = config.GetValue<string>("Lineage:OpenLineageFile");
        if (!string.IsNullOrWhiteSpace(olFile))
        {
            var resolved = ResolvePath(olFile);
            await Engine.Lineage.OpenLineageExporter.ExportToFileAsync(
                LineageTracker, sid, scriptName, resolved, jobNamespace, connectionNamespaces, _logger, ct);
        }

        var olEndpoint = config.GetValue<string>("Lineage:OpenLineageEndpoint");
        if (!string.IsNullOrWhiteSpace(olEndpoint))
        {
            await Engine.Lineage.OpenLineageExporter.ExportToHttpAsync(
                LineageTracker, sid, scriptName, olEndpoint, jobNamespace, connectionNamespaces, _logger, ct);
        }
    }

    // Tables whose DB catalog metadata has already been imported this session.
    private HashSet<string>? _catalogImported;
    private readonly object _catalogImportGate = new();
    private readonly object _catalogRecordGate = new();

    /// <summary>
    /// When DB catalog import is enabled (off by default — see
    /// <c>Lineage:ImportCatalogMetadata</c> / <c>SET LINEAGE_IMPORT_CATALOG = ON</c>),
    /// import the given source tables' column metadata — including comments,
    /// recorded as the lineage description — before dependent lineage is
    /// recorded, so a database column comment inherits onto derived columns.
    /// Best-effort and idempotent per table per session.
    /// </summary>
    public async Task EnsureCatalogMetadataImportedAsync(IEnumerable<string> sourceTables, System.Threading.CancellationToken ct = default)
    {
        if (!LineageImportCatalog || sourceTables == null) return;
        var imports = sourceTables
            .Select(src => StartCatalogImportForTableAsync(src, ct))
            .Where(task => task != null)
            .Cast<Task>()
            .ToArray();
        if (imports.Length > 0)
            await Task.WhenAll(imports);
    }

    private async Task ImportCatalogMetadataAsync(System.Threading.CancellationToken ct)
    {
        var imports = LineageTracker.GetFullLineage()
            .ToList()
            .SelectMany(entry => entry.SourceTables)
            .Select(src => StartCatalogImportForTableAsync(src, ct))
            .Where(task => task != null)
            .Cast<Task>()
            .ToArray();
        if (imports.Length > 0)
            await Task.WhenAll(imports);
    }

    private Task? StartCatalogImportForTableAsync(string src, System.Threading.CancellationToken ct)
    {
        // Skip temp tables, report/dataset nodes, variables, already-processed
        if (string.IsNullOrEmpty(src) || src.StartsWith('#') || src.StartsWith('@') ||
            src.StartsWith("report:", StringComparison.OrdinalIgnoreCase) ||
            src.StartsWith("dataset:", StringComparison.OrdinalIgnoreCase))
            return null;

        lock (_catalogImportGate)
        {
            _catalogImported ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!_catalogImported.Add(src))
                return null;
        }

        return ImportCatalogForTableAsync(src, ct);
    }

    private async Task ImportCatalogForTableAsync(string src, System.Threading.CancellationToken ct)
    {

        // Parse: connectionAlias.schema.table  or  connectionAlias.table
        var parts = src.Split('.', 3);
        if (parts.Length < 2) return;

        var connAlias = parts[0];
        string schema, table;
        if (parts.Length == 3) { schema = parts[1]; table = parts[2]; }
        else { schema = "dbo"; table = parts[1]; }

        if (!_connections.TryGetValue(connAlias, out var ds)) return;
        var provider = ds.GetCatalogProvider();
        if (provider == null) return;

        try
        {
            var columns = await provider.GetColumnMetadataAsync(schema, table, ct);
            var rels = await provider.GetRelationshipsAsync(schema, table, ct);

            lock (_catalogRecordGate)
            {
                foreach (var col in columns)
                {
                    var meta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["db_type"] = col.DataType,
                        ["db_nullable"] = col.IsNullable ? "true" : "false",
                        ["db_is_pk"] = col.IsPrimaryKey ? "true" : "false",
                    };
                    // Record the DB column comment as the lineage description ("d")
                    // so it inherits onto derived columns and surfaces as the
                    // description, not merely a tag.
                    if (!string.IsNullOrEmpty(col.Description))
                        meta["d"] = col.Description!;
                    foreach (var kv in col.ExtraProperties)
                        meta[$"db_{kv.Key}"] = kv.Value;

                    LineageTracker.Record(src, Array.Empty<string>(), "DB_CATALOG",
                        targetColumn: col.ColumnName, metadata: meta);
                }

                // FK relationships → @db_referenced_by tag on the referenced table's column
                foreach (var rel in rels)
                {
                    var refMeta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["db_referenced_by"] = $"{src}.{rel.ForeignKeyColumn}"
                    };
                    LineageTracker.Record(rel.ReferencedTable, Array.Empty<string>(), "DB_CATALOG",
                        targetColumn: rel.ReferencedColumn, metadata: refMeta);
                }
            }

            // Attempt view/procedure definition expansion (best-effort, inside outer try)
            if (provider is IViewDefinitionProvider vdp)
            {
                try
                {
                    var def = await vdp.GetViewDefinitionAsync(schema, table, ct);
                    if (!string.IsNullOrWhiteSpace(def))
                        await ExpandViewLineageAsync(src, def, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Lineage stops at the view; leave a trace of why it was not expanded.
                    _logger.Debug("View lineage for {View} not expanded: {ErrorType}", src, ex.GetType().Name);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.Warning("Catalog import failed for {Table}: {Message}", src, ex.Message);
        }
    }

    private async Task ExpandViewLineageAsync(string viewQualifiedName, string viewDdl, System.Threading.CancellationToken ct)
    {
        // Guard: only expand each view once to prevent infinite recursion through nested views
        _expandedViews ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!_expandedViews.Add(viewQualifiedName)) return;

        try
        {
            var tokens = new Lexer(viewDdl).Tokenize();
            var viewScript = new ETL_SQL.Core.Parser.Parser(tokens, viewDdl).Parse();
            var viewTracker = new LineageTracker(_logger);
            new LineageAnalyzer(viewTracker).Analyze(viewScript);

            foreach (var entry in viewTracker.GetFullLineage())
            {
                // Re-record: target is the view name (so downstream consumers see the true upstream)
                lock (_catalogRecordGate)
                {
                    LineageTracker.Record(
                        viewQualifiedName,
                        entry.SourceTables,
                        "VIEW_EXPAND",
                        targetColumn: entry.TargetColumn,
                        sourceColumns: entry.SourceColumns,
                        line: entry.Line);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Lineage stops at the view; leave a trace of why it was not expanded.
            _logger.Debug("View lineage for {View} not expanded: {ErrorType}", viewQualifiedName, ex.GetType().Name);
        }
    }

    private HashSet<string>? _expandedViews;

    /// <summary>
    /// At execution start, clamp the governed resource thresholds that have no runtime ceiling down
    /// to the enterprise maximum. Their initial values may have arrived via configuration,
    /// environment variables, command-line options, a restored saved session, or report parameters —
    /// override sources that never pass through the <c>SET</c> ceiling. Clamping here (rather than at
    /// each override site) makes a locked value impossible to weaken by any path, and is
    /// deterministic in-process and across spawned processes because every host captures the snapshot
    /// at this same boundary.
    ///
    /// Only <c>MaxParallelDegree</c> (consumed directly by the parallel handler) and
    /// <c>MaxStringResultSize</c> lack a runtime enterprise ceiling and so must be clamped here.
    /// <c>MaxFileOperationsPerScript</c>, <c>MaxRecursiveNestingDepth</c>, and
    /// <c>MaxSmtpEmailsPerScript</c> are re-checked against the governed ceiling at each operation
    /// (see <c>OperationPolicyBoundary.EnforceCeiling</c> call sites), so a high initial value is
    /// already denied at runtime with the deterministic policy message — lowering their local limit
    /// here would only mask that enterprise denial behind the local guardrail's message.
    /// </summary>
    private void BindGovernedThresholdCeilings()
    {
        if (ExecutionPolicy is not { IsEnrolled: true } snapshot) return;
        MaxParallelDegree = (int)Core.Governance.OperationPolicyBoundary.ClampToGovernedCeiling(
            snapshot, "Security:MaxParallelDegree", MaxParallelDegree);
        MaxStringResultSize = Core.Governance.OperationPolicyBoundary.ClampToGovernedCeiling(
            snapshot, "Security:MaxStringResultSize", MaxStringResultSize);
    }

    public async Task Evaluate(Script script, System.Threading.CancellationToken cancellationToken = default)
    {
        // Text dates follow this session's SET DATEFORMAT for everything this script runs.
        ETL_SQL.Core.Data.DateTextOrder.Bind(this);
        Script? previousScript = null;

        // #257: a nested run (EXEC, RUN SCRIPT, a replay) is handed no token of its own; it keeps the
        // caller's, so cancelling the run reaches the statements it is running. Restored on the way out.
        var callerToken = CancellationToken;
        if (_evaluateNesting > 0 && !cancellationToken.CanBeCanceled)
            cancellationToken = callerToken;

        if (CurrentRecursiveDepth == 0)
        {
            var actor = script.Metadata.TryGetValue("author", out var author)
                && !string.IsNullOrWhiteSpace(author) ? author : Core.Common.ProcessActor.Current;
            var mode = InteractiveMode
                ? ScriptExecutionMode.Interactive
                : string.IsNullOrWhiteSpace(JobName)
                    ? ScriptExecutionMode.Batch
                    : ScriptExecutionMode.Scheduled;
            var canonicalScript = string.Join("\n", script.Statements.Select(statement => statement.ToSql()));
            var scriptHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(canonicalScript))).ToLowerInvariant();
            ExecutionPolicy = ExecutionPolicySnapshot.Capture(
                EnterprisePolicyRuntime.Current, actor, mode, scriptHash, JobName);
            // Enterprise execution-mode gates — applied before any statement executes.
            Core.Governance.OperationPolicyBoundary.EnforceAllowedExecutionMode(ExecutionPolicy);
            Core.Governance.OperationPolicyBoundary.EnforceRemoteExecutionMode(ExecutionPolicy);
            Core.Governance.SecurityEventHealthGate.EnsureExecutionAllowed(ExecutionPolicy);
            BindGovernedThresholdCeilings();
            if (!ReferenceEquals(_preflight?.Root, script)) await PreflightAsync(script);
            else VerifyResume();

            foreach (var rs in LastResultSets) rs.Clear();
            LastResultSets.Clear();
            ClearResults();
            _nodeReuseMap.Clear();
            System.Threading.Interlocked.Exchange(ref _operationCounter.Value, 0);
            _smtpEmailsSentThisScript = 0;
            // Lineage and Telemetry are session-persistent; clearing handled by ResetSessionAsync
            _expressionEvaluator.ClearCaches();
            await _subqueryCache.ClearAsync();
            foreach (var src in _localSources.Values)
            {
                try { await src.DisposeAsync(); }
                catch (Exception ex) { _logger.Debug("Error disposing local source: {ErrorType}", ex.GetType().Name); }
            }
            _localSources.Clear();

            if (!InteractiveMode)
            {
                lock (_messagesLock) { Messages.Clear(); }
            }
        }
        if (_evaluateNesting == 0 && _forkParent is null && QuarantineReplayDepth == 0)
            TargetWriteOutcomes.Clear();
        if (_evaluateNesting == 0 && _forkParent is null)
        {
            // A new run. State that an earlier run of this session set and did not save, because it failed, is gone.
            _startedScriptPath = CurrentScriptPath;
            PendingJobStateUpdates.Clear();
            WatermarkKeys.Clear();
            WatermarkSources.Clear();
            // COMPAT_BREAK: 0.25
            if (IsResuming && _restored?.PreflightPins?.JobState is { } pending)
            {
                if (pending.ScriptPath != JobStateScriptPath)
                    throw new ExecutionException("Resume from the original script path to restore pending job state.");
                CaseSensitiveComparison = pending.CaseSensitive;
                foreach (var (key, source) in pending.Sources)
                    RegisterWatermark(key, source.Table, source.Column);
                foreach (var (key, value) in pending.Updates)
                    PendingJobStateUpdates[key] = value;
                WatermarkKeys.UnionWith(pending.WatermarkKeys);
            }
        }
        _evaluateNesting++;
        bool runFaulted = false;
        try
        {
            previousScript = CurrentScript;
            CurrentScript = script;
            if (QuarantineReplayDepth == 0
                && script.Statements.OfType<SectionLabelStatement>().Any()
                && !script.Statements.OfType<ReplayQuarantineStatement>().Any())
                LastReplayCandidateScript = script;

            if (LineageEnabled)
            {
                var analyzer = new LineageAnalyzer(LineageTracker);
                analyzer.AnalyzeForExecution(script);
            }

            RegisterDataQualityMetricColumns(script);

            if (script.Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error))
            {
                var firstError = script.Diagnostics.First(d => d.Severity == DiagnosticSeverity.Error);
                throw new ExecutionException($"Syntax error: {firstError.Message} at {firstError.Line}:{firstError.Column}");
            }

            await SealCurrentScriptIfNeededAsync(cancellationToken);

            ExecutionNode? scriptNode = null;
            if (Telemetry.TelemetryEnabled)
            {
                scriptNode = new ExecutionNode
                {
                    Name = "Script Execution",
                    Status = ExecutionStatus.Running,
                    StartTicks = Stopwatch.GetTimestamp()
                };
                Telemetry.ExecutionTree.AddNode(scriptNode);
                CurrentNodeId = scriptNode.Id;
            }

            // Inject script metadata into LineageTracker
            LineageTracker.GlobalMetadata.Clear();
            foreach (var kv in script.Metadata)
            {
                LineageTracker.GlobalMetadata[kv.Key] = kv.Value;
            }
            // Author metadata is only what the script declares (@author): it is never filled in from the account
            // the process runs as.
            if (!LineageTracker.GlobalMetadata.ContainsKey("engine_version"))
            {
                LineageTracker.GlobalMetadata["engine_version"] = LanguageMetadata.EngineVersion;
            }

            CancellationToken = cancellationToken;
            if (CurrentRecursiveDepth == 0)
                StartAdaptiveSampler(cancellationToken);

            // A hosted run that records its effects never resumes from a saved checkpoint:
            // the effects before the checkpoint are not in this attempt's register, so the attempt could not
            // account for them. Resuming stays a manual recovery action outside durable dispatch. A quarantine
            // replay is not a resume: the script asks for it, and its statements are recorded as they run.
            if (IsResuming && QuarantineReplayDepth == 0 && MutationGuard.Current is not null)
                throw new ExecutionException(
                    "Hosted runs do not resume from a saved checkpoint. Resume the session manually outside the hosted run.");

            if (IsResuming && VarContext.ContainsVariable("@_LAST_CHECKPOINT_LABEL"))
            {
                var labelVal = VarContext.GetVariable("@_LAST_CHECKPOINT_LABEL")?.ToString();
                if (!string.IsNullOrEmpty(labelVal))
                {
                    ResumeLabel = labelVal;
                    // Verify that the label actually exists in the script as a top-level label
                    bool labelExists = script.Statements.Any(s => s is SectionLabelStatement l && l.LabelName.Equals(ResumeLabel, StringComparison.OrdinalIgnoreCase));
                    if (!labelExists)
                    {
                        throw new ExecutionException($"Cannot resume execution: checkpoint label '{ResumeLabel}' is not defined in the script.");
                    }
                    Log($"Resuming execution from checkpoint '{ResumeLabel}'...", ConsoleColor.Cyan);
                }
                else
                {
                    throw new ExecutionException("--resume was specified but the saved session contains no checkpoint label. The job may not have reached a checkpoint yet. Run without --resume to start fresh.");
                }
            }
            else if (IsResuming)
            {
                throw new ExecutionException("--resume was specified but the saved session contains no checkpoint label. The job may not have reached a checkpoint yet. Run without --resume to start fresh.");
            }

            // Split into batches at GO boundaries.
            // Each batch runs independently — a failed batch is logged and skipped; later batches still execute.
            var batches = SplitIntoBatches(script.Statements);
            bool hasBatches = batches.Count > 1;
            int batchNum = 0;

            foreach (var batch in batches)
            {
                batchNum++;
                if (batch.Count == 0) continue;

                // Build a label -> index map once upfront so that GOTO resolution is O(1)
                // instead of O(n) per throw. Only built when the batch actually contains labels.
                Dictionary<string, int>? labelIndex = null;
                for (int k = 0; k < batch.Count; k++)
                {
                    if (batch[k] is SectionLabelStatement lbl)
                    {
                        labelIndex ??= new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                        labelIndex[lbl.LabelName] = k;
                    }
                }

                try
                {
                    for (int i = 0; i < batch.Count; i++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var statement = batch[i];

                        if (IsResuming)
                        {
                            if (statement is SectionLabelStatement label && label.LabelName.Equals(ResumeLabel, StringComparison.OrdinalIgnoreCase))
                            {
                                VerifyRemade();
                                IsResuming = false;
                                Log($"Resuming execution from checkpoint label '{label.LabelName}'...", ConsoleColor.Cyan);
                                // Execute the label to re-trigger/verify checkpoint saving
                            }
                            else
                            {
                                if (_remake.Contains(statement)) await RemakeConnectionAsync(statement, cancellationToken);
                                continue;
                            }
                        }

                        try
                        {
                            await EvaluateStatement(statement, cancellationToken);
                        }
                        catch (GotoException gotoEx)
                        {
                            if (labelIndex != null && labelIndex.TryGetValue(gotoEx.LabelName, out int targetIdx))
                            {
                                i = targetIdx - 1; // -1 because loop increment will do i++
                                _logger.Debug("GOTO redirecting execution to label '{LabelName}'", gotoEx.LabelName);
                                continue;
                            }
                            else
                            {
                                throw;
                            }
                        }
                    }
                    if (hasBatches) Log($"Batch {batchNum} completed.", ConsoleColor.DarkGray);
                }
                catch (OperationCanceledException) { throw; }
                catch (ReturnException) { throw; }
                catch (GotoException) { throw; }
                catch (Exception ex) when (hasBatches)
                {
                    // A failed batch stops the script (like sqlcmd -b). Logging and moving on let a
                    // scheduled script report success after a batch had failed.
                    Log($"Batch {batchNum} failed: {ex.Message}", ConsoleColor.Red);
                    throw;
                }
            }

            // A fault raised by the last statement must not end the run as a success.
            Core.Governance.SecurityEventRuntime.ThrowIfWorkerAuditFault();

            if (scriptNode != null)
            {
                scriptNode.Status = ExecutionStatus.Completed;
                scriptNode.EndTicks = Stopwatch.GetTimestamp();
            }

            // Auto-export OpenLineage at top-level script completion
            if (CurrentRecursiveDepth == 0)
            {
                await AutoExportOpenLineageAsync(cancellationToken);
            }
            await SaveJobStateAtEndAsync();
        }
        catch (ReturnException ex)
        {
            Core.Governance.SecurityEventRuntime.ThrowIfWorkerAuditFault();
            if (ex.Value != null) _logger.Info("[RETURN] {Value}", ex.Value);
            else _logger.Info("[RETURN]");
            // RETURN ends the script without an error, so its state is saved too (#605).
            await SaveJobStateAtEndAsync();
        }
        catch (Exception) when (MarkFaulted(ref runFaulted))
        {
            // Never entered: the filter only records that the run is ending with an exception, which
            // decides below whether a failed emergency rollback is reported or thrown.
            throw;
        }
        finally
        {
            _evaluateNesting--;
            CurrentScript = previousScript;
            if (CurrentRecursiveDepth == 0)
            {
                await StopAdaptiveSamplerAsync();
                _subqueryCache.Clear();
            }
            // COMPAT_BREAK: 0.24 — SECRET values were purged here, at the end of every Evaluate call:
            // after each REPL cell, and (since RUN SCRIPT re-enters Evaluate) in the caller's scopes
            // when a child script returned. Protected values now live for the session; DisposeAsync purges.
            if (_evaluateNesting > 0)
            {
                // #257: a nested run ends inside its caller's transaction, which stays open for the caller.
                CancellationToken = callerToken;
            }
            else if (TranCount > 0 && AutoRollbackOnFinish)
            {
                _logger.Warning("Script execution ended with {Count} open transactions. Performing emergency rollback.", TranCount);
                try
                {
                    // #257: RollbackAllTransactions does not take the run's token: a cancelled run
                    // is the case this rollback exists for.
                    await RollbackAllTransactions();
                }
                catch (Exception ex) when (runFaulted)
                {
                    // The run's own exception (often the cancellation) is what the caller sees; the
                    // rollback failure is reported beside it rather than replacing it.
                    Log($"Emergency rollback was incomplete: {ex.Message}", ConsoleColor.Red);
                }
            }

            if (_evaluateNesting == 0 && _forkParent is null)
            {
                TargetWriteOutcomes.Seal();
            }
        }
    }

    public void ClearResults()
    {
        LastResult?.Clear();
        LastResult = null;
    }

    /// <summary>
    /// Rewrites a file-backed script on disk via <see cref="SecurityService.SecureScriptForRun"/>
    /// when <c>ALLOW_PLAINTEXT_SECRETS</c> is OFF, so secrets and literal <c>USE PASSWORD</c>
    /// statements are sealed on first run instead of lingering in plaintext on disk.
    /// </summary>
    public async Task<bool> SealCurrentScriptIfNeededAsync(CancellationToken cancellationToken = default)
    {
        if (!SealScriptOnFirstRun || IsWhatIf || string.IsNullOrWhiteSpace(CurrentScriptPath))
            return false;

        if (BundleUri.TryParse(CurrentScriptPath, out _))
            return false;

        var scriptPath = CurrentScriptPath;
        if (!File.Exists(scriptPath))
            return false;

        var isReadOnly = (File.GetAttributes(scriptPath) & FileAttributes.ReadOnly) != 0;

        // Keep the file's UTF-8 byte order mark: sealing changes secrets, not the encoding.
        var bytes = await File.ReadAllBytesAsync(scriptPath, cancellationToken);
        var hasUtf8Bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        var source = System.Text.Encoding.UTF8.GetString(bytes, hasUtf8Bom ? 3 : 0, bytes.Length - (hasUtf8Bom ? 3 : 0));
        if (string.IsNullOrEmpty(source))
            return false;

        bool previousDefaultAllow = _securityService.DefaultAllowPlaintextSecrets;
        bool previousDefaultNoSaveSensitive = _securityService.DefaultNoSaveSensitive;
        bool previousDefaultNoSaveConnection = _securityService.DefaultNoSaveConnection;
        bool previousDefaultConnectionEncryption = _securityService.DefaultConnectionEncryption;
        if (AllowPlaintextSecrets && !previousDefaultAllow)
            _securityService.DefaultAllowPlaintextSecrets = true;
        if (NoSaveSensitive && !previousDefaultNoSaveSensitive)
            _securityService.DefaultNoSaveSensitive = true;
        if (NoSaveConnection && !previousDefaultNoSaveConnection)
            _securityService.DefaultNoSaveConnection = true;
        if (ConnectionEncryption && !previousDefaultConnectionEncryption)
            _securityService.DefaultConnectionEncryption = true;

        try
        {
            string? literalPassword = _securityService.ExtractLiteralUsePassword(source);
            string? sealPassword = !string.IsNullOrEmpty(ScriptPassword)
                ? ScriptPassword
                : !string.IsNullOrEmpty(MasterPassword)
                    ? MasterPassword
                    : literalPassword;

            if (string.IsNullOrEmpty(sealPassword) && _securityService.RequiresSavePassword(source))
            {
                if (!isReadOnly && AllowInteractivePasswordPrompt)
                {
                    var promptProvider = _serviceProvider?.GetService<IPasswordPromptProvider>()
                        ?? (!Console.IsInputRedirected ? ConsolePasswordPromptProvider.Instance : null);
                    if (promptProvider is { IsInteractive: true })
                    {
                        sealPassword = promptProvider.ReadPassword("Master password (to seal secrets in script): ");
                        if (!string.IsNullOrEmpty(sealPassword))
                        {
                            MasterPassword = sealPassword;
                        }
                    }
                }
            }

            // COMPAT_BREAK: 0.24 — with no password to seal with (unattended run, no ETL_SQL_MASTER_PASSWORD or
            // USE PASSWORD), plaintext connection credentials and protected DECLARE literals used to run and stay
            // plaintext on disk. Both now fail closed before execution, including on read-only and temporary copies.
            if (string.IsNullOrEmpty(sealPassword) && _securityService.UnattendedCredentialsNeedSealing(source))
                throw new ExecutionException(
                    $"'{Path.GetFileName(scriptPath)}' contains plaintext credentials (connection credentials or a " +
                    "protected DECLARE) and no script password is available to seal them, so the script did not run. " +
                    (IsOrchestratorWorker
                        ? "Use secret store or shared secret references or runtime values, or publish the script as a bundle; Orchestrator " +
                          "workers cannot prompt and, from v0.24.0, do not receive ETL_SQL_MASTER_PASSWORD. To opt out deliberately, enable "
                        : "Use SECRET:/SHARED:/ENC: references or runtime values, set ETL_SQL_MASTER_PASSWORD, put USE PASSWORD " +
                          "in the script, or run the script once interactively to seal it. To opt out deliberately, enable ") +
                    "Engine:AllowPlaintextSecrets, SET NO_SAVE_SENSITIVE ON, SET NO_SAVE_CONNECTION ON, or ENCRYPT=OFF on the connection.");

            if (!string.IsNullOrEmpty(sealPassword))
                SecretRedactor.RegisterRuntimeSecret(sealPassword);
            if (!string.IsNullOrEmpty(literalPassword))
                SecretRedactor.RegisterRuntimeSecret(literalPassword);

            string sealedSource = isReadOnly ? source : _securityService.SecureScriptForRun(source, sealPassword ?? "");
            // The script that a job starts with is a temporary copy in a protected folder, not a file that somebody shares.
            var isCopyOfAJob = IsOrchestratorWorker && CurrentRecursiveDepth == 0;
            if (!isCopyOfAJob && _saveWarningGivenFor != scriptPath
                && _securityService.DescribeWhatASaveWouldReplace(sealedSource) is { } found)
            {
                _saveWarningGivenFor = scriptPath;
                Log($"Warning: '{Path.GetFileName(scriptPath)}' still contains {found}. NO_SAVE_SENSITIVE and NO_SAVE_CONNECTION replace " +
                    "them only when an editor saves the script. SHARED: connections and SECRET: references keep them out of the file.",
                    ConsoleColor.Yellow);
            }

            if (string.Equals(sealedSource, source, StringComparison.Ordinal))
                return false;

            await File.WriteAllTextAsync(
                scriptPath,
                sealedSource,
                new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: hasUtf8Bom),
                cancellationToken);
            _preflight?.Resealed(scriptPath, source, sealedSource);
            Log($"Sealed plaintext secrets in '{Path.GetFileName(scriptPath)}'.");
            return true;
        }
        finally
        {
            _securityService.DefaultAllowPlaintextSecrets = previousDefaultAllow;
            _securityService.DefaultNoSaveSensitive = previousDefaultNoSaveSensitive;
            _securityService.DefaultNoSaveConnection = previousDefaultNoSaveConnection;
            _securityService.DefaultConnectionEncryption = previousDefaultConnectionEncryption;
        }
    }

    /// <summary>
    /// Saves the job state when the script that was started ends without an error. A nested run (RUN SCRIPT, the script
    /// of an exported report, a branch of PARALLEL) saves nothing: its caller can still fail (#605).
    /// </summary>
    private async Task SaveJobStateAtEndAsync()
    {
        if (_evaluateNesting != 1 || CurrentRecursiveDepth != 0 || _forkParent is not null) return;
        // The end of the script rolls back an open transaction, so its watermarks must not be saved (#443).
        if (TranCount > 0 && AutoRollbackOnFinish) WatermarkManager.Restore(this, _watermarksBeforeTransaction);
        await CommitPendingJobStateAsync();
    }

    private async Task CommitPendingJobStateAsync()
    {
        if (PendingJobStateUpdates.Count == 0) return;

        foreach (var kv in PendingJobStateUpdates)
        {
            _sessionJobState[kv.Key] = kv.Value;
        }

        if (JobId.IsAssigned && ServiceProvider.GetService(typeof(Core.Data.IAssignedJobState)) is Core.Data.IAssignedJobState assigned)
        {
            // A hosted run: the changes become the result's delta; the parent commits them (durable dispatch).
            foreach (var kv in PendingJobStateUpdates)
                assigned.Record(kv.Key, kv.Value);
        }
        else if (JobId.IsAssigned)
        {
            var store = ServiceProvider.GetService(typeof(Core.Data.IJobHistoryStore)) as Core.Data.IJobHistoryStore;
            if (store != null)
            {
                foreach (var kv in PendingJobStateUpdates)
                {
                    await store.SetJobStateAsync(JobId, kv.Key, kv.Value);
                }
            }
        }
        else
        {
            Services.LocalJobState.Save(this, PendingJobStateUpdates);
        }
        PendingJobStateUpdates.Clear();
    }

    public (Dictionary<string, object?>, Dictionary<string, VariableMetadata>) GetGlobalState() => _variableScopeManager.GetGlobalState();

    /// <summary>
    /// Pre-execution walk registering every column named by an <c>ASSERT JOB NULL_PERCENT(col)</c>
    /// predicate, so the sink-side collector knows which columns to tally. Scripts without such a
    /// predicate register nothing and pay no per-cell cost.
    /// </summary>
    private void RegisterDataQualityMetricColumns(Script script)
    {
        foreach (var statement in EnumerateStatements(script.Statements))
        {
            if (statement is not AssertJobStatement assertJob) continue;
            foreach (var predicate in assertJob.Predicates)
            {
                if (predicate.Metric == JobMetricKind.NullPercent && predicate.ColumnName != null)
                    DataQuality.RegisterColumnMetric(
                        predicate.TargetName,
                        predicate.ColumnName,
                        trackNullPercent: true,
                        trackFreshness: false);
                else if (predicate.Metric == JobMetricKind.Freshness && predicate.ColumnName != null)
                    DataQuality.RegisterColumnMetric(
                        predicate.TargetName,
                        predicate.ColumnName,
                        trackNullPercent: false,
                        trackFreshness: true);
            }
        }
    }

    /// <summary>Depth-first walk over a statement list, descending into control-flow containers.</summary>
    private static IEnumerable<Statement> EnumerateStatements(IEnumerable<Statement?>? statements)
    {
        foreach (var statement in statements ?? [])
        {
            if (statement is null) continue;
            yield return statement;

            switch (statement)
            {
                case BlockStatement block:
                    foreach (var s in EnumerateStatements(block.Statements)) yield return s;
                    break;
                case IfStatement ifStmt:
                    foreach (var s in EnumerateStatements(new[] { ifStmt.IfBody, ifStmt.ElseBody })) yield return s;
                    foreach (var clause in ifStmt.ElseIfClauses ?? [])
                        foreach (var s in EnumerateStatements(new[] { clause.Body })) yield return s;
                    break;
                case WhileStatement w:
                    foreach (var s in EnumerateStatements(new[] { w.Body })) yield return s;
                    break;
                case ForStatement f:
                    foreach (var s in EnumerateStatements(new[] { f.Body })) yield return s;
                    break;
                case ForeachStatement fe:
                    foreach (var s in EnumerateStatements(new[] { fe.Body })) yield return s;
                    break;
                case TryCatchStatement tc:
                    foreach (var s in EnumerateStatements(new[] { tc.TryBody, tc.CatchBody })) yield return s;
                    break;
            }
        }
    }

    private static List<List<Statement>> SplitIntoBatches(List<Statement> statements)
    {
        var batches = new List<List<Statement>>();
        var current = new List<Statement>();
        foreach (var stmt in statements)
        {
            if (stmt is GoStatement go)
            {
                for (int i = 0; i < go.Count; i++)
                    batches.Add(new List<Statement>(current));
                current = new List<Statement>();
            }
            else
            {
                current.Add(stmt);
            }
        }
        batches.Add(current);
        return batches;
    }

    public async Task LoadSessionState(SessionState state)
    {
        // LoadSession returns null when it finds no session file, so a root mismatch between save
        // and load arrives here as a NullReferenceException naming neither the session nor the path
        // it looked in. Say what actually happened instead.
        if (state == null)
        {
            throw new ExecutionException(
                $"No saved session state was found to load (session '{SessionId ?? "<unset>"}', root "
                + $"'{SessionRoot}'). SessionStateManager.LoadSession returns null when the session "
                + "file is absent; check that the root used to save matches the root being read.");
        }

        // A value the checkpoint did not save stays as this run was given it.
        var supplied = state.WithheldVariables
            .Select(name => (Name: name, Value: _variableScopeManager.Variables.TryGetValue(name, out var value) ? value : null))
            .Where(v => v.Value is not null).ToList();
        _variableScopeManager.LoadGlobalState(state.GlobalVariables, state.GlobalMetadata);
        foreach (var (name, value) in supplied)
            _variableScopeManager.Variables[name] = state.GlobalMetadata.TryGetValue(name, out var meta) && meta.DataType is { } type
                ? CastToType(value, type)
                : value;
        _restored = state;
        DockerManager.LoadState(DockerScope.For(this), state.DockerConnectionStrings, state.LastDockerConnectionString);

        var connectionAuthorizer = new ETL_SQL.Core.Governance.ConnectorPolicyAuthorizer(_securityService);
        foreach (var conn in state.Connections)
        {
            if (conn.Withheld) continue;
            var connector = _connectorRegistry.GetConnector(conn.Type);
            if (connector == null) continue;

            // A saved connection must satisfy CURRENT organization policy before it is restored —
            // otherwise a connection saved under a looser policy could be reused to reach a now-denied
            // connector type or destination. A denial drops the connection rather than aborting the
            // whole session restore.
            var options = new Dictionary<string, string>(conn.Options ?? [], StringComparer.OrdinalIgnoreCase);
            try
            {
                connectionAuthorizer.Authorize(this, conn.Type,
                    connector.GetHost(conn.ConnectionString, conn.Options), conn.ConnectionString);
                PgpCryptoPolicy.ApplyToConnection(connector, options, this,
                    _serviceProvider?.GetService<Microsoft.Extensions.Configuration.IConfiguration>(), _logger, "RESTORE CONNECTION");
            }
            catch (ETL_SQL.Core.Governance.ConnectorPolicyDeniedException ex)
            {
                _logger.Warning("Saved connection '{Name}' was not restored: {Reason}", conn.Name, ex.Decision.Reason);
                continue;
            }
            catch (ETL_SQL.Core.Governance.OperationPolicyDeniedException ex)
            {
                _logger.Warning("Saved connection '{Name}' was not restored: {Reason}", conn.Name, ex.Decision.Reason);
                continue;
            }

            var restored = connector.CreateDataSource(this, conn.ConnectionString, options);
            ConnectionDeclarations.KeepLineageName(restored, conn.LineageName);
            if (conn.IsShared) ConnectionDeclarations.MarkShared(restored);
            _connections[conn.Name] = restored;
        }



        LineageTracker.Clear();
        LineageTracker.LoadState(state.LineageEntries);

        foreach (var temp in state.TempTables)
        {
            var table = await _dataSourceManager.RestoreTempTableAsync(temp);
            _connections[temp.Name] = table;
            await SchemaManager.RestoreIndexesAsync(temp.Name, table, temp.Indexes);
        }
    }

    /// <summary>The exception whose throwing statement has already been measured.</summary>
    private Exception? _measuredFailure;

    // The exception LastError was last recorded for. A failure is recorded by the innermost
    // statement that threw; the blocks and TRY bodies it passes through on its way out leave that
    // record alone, so ERROR_LINE() reports the failing statement's line rather than an enclosing
    // block's, which is often 0 (GitHub #180). Every statement clears LastError when it starts, so
    // the same exception rethrown by a later statement is recorded afresh.
    private Exception? _recordedError;

    public async Task EvaluateStatement(Statement statement, CancellationToken cancellationToken = default)
    {
        ETL_SQL.Core.Common.StackGuard.Check();
        // FND-024 D-6: one date for the whole statement, read when it starts, for every
        // date-relative comparison, hash key, parallel worker and spill pass it runs.
        if (_statementDateDepth > 0)
        {
            await EvaluateStatementCore(statement, cancellationToken);
            return;
        }

        var outerStatement = _noticeStatement;
        _noticeStatement = statement;
        try
        {
            if (IsStatementContainer(statement))
            {
                await EvaluateStatementCore(statement, cancellationToken);
                return;
            }

            StatementDate = StatementClock.GetLocalNow().Date;
            _statementDateDepth++;
            try
            {
                await EvaluateStatementCore(statement, cancellationToken);
            }
            finally
            {
                _statementDateDepth--;
                StatementDate = null;
            }
        }
        finally
        {
            _noticeStatement = outerStatement;
        }
    }

    private async Task EvaluateStatementCore(Statement statement, CancellationToken cancellationToken)
    {
        // Evaluate sets the run's token before any statement. Block, IF, loop and procedure handlers
        // dispatch their bodies without one; overwriting with None there disarmed every
        // cancellation check inside them, so only a token that can cancel replaces the run's.
        if (cancellationToken.CanBeCanceled)
            CancellationToken = cancellationToken;
        // A job worker that lost an audit event stops before the next statement, nested ones included.
        Core.Governance.SecurityEventRuntime.ThrowIfWorkerAuditFault();
        // NOTE: ThrowIfCancellationRequested() is intentionally NOT called here for the hot-loop path.
        // The outer batch loop (Evaluate) already checks before dispatching each statement.
        // Callers that need an extra check (e.g., deeply nested recursive calls) may call it
        // themselves. Removing the duplicate saves one volatile read per statement.

        // Update PreviousErrorNumber and reset LastError for the new statement
        // We skip this for internal/structural nodes that don't count as "atomic" statements for @@ERROR purposes
        if (statement is not NoOpStatement && statement is not BlockStatement)
        {
            PreviousErrorNumber = LastError?.Number ?? 0;
            LastError = null;
            // sends this statement begins carry its position; nothing without a register.
            MutationGuard.AtStatement(statement);
        }

        var parentId = CurrentNodeId;

        ExecutionNode? node = null;

        if (Telemetry.TelemetryEnabled)
        {
            // Build the node name only when telemetry is active — avoids a string alloc
            // and 4 type-pattern checks on every statement dispatch in the common case.
            var nodeName = statement.GetType().Name.Replace("Statement", "");
            if (statement is UsePasswordStatement) nodeName = "USE PASSWORD";
            else if (statement is UseSetsStatement us) nodeName = $"USE SETS {us.Name}";
            else if (statement is CreateTableStatement cts) nodeName = $"CREATE TABLE {cts.TargetTable.TableName}";
            else if (statement is InsertStatement inst) nodeName = $"INSERT INTO {inst.TargetTable.TableName}";

            var cacheKey = new NodeReuseKey(parentId, statement);

            if (ReuseLoopNodes && _nodeReuseMap.TryGetValue(cacheKey, out var existingNode))
            {
                node = existingNode;
                node.Status = ExecutionStatus.Running;
                node.IterationCount++;
                node.StartTicks = Stopwatch.GetTimestamp();
                node.ErrorMessage = null;
            }
            else
            {
                node = new ExecutionNode
                {
                    Name = nodeName,
                    Status = ExecutionStatus.Running,
                    StartTicks = Stopwatch.GetTimestamp()
                };
                Telemetry.ExecutionTree.AddNode(node, parentId);
                if (ReuseLoopNodes) _nodeReuseMap[cacheKey] = node;
            }
            parentId = node.Id;
            CurrentNodeId = node.Id;
        }

        Stopwatch? sw = null;
        long startRows = 0;
        if (IsVerbose || Telemetry.IsProfiling)
        {
            startRows = Telemetry.RowsProcessed - Telemetry.RowsSkipped;
            sw = Stopwatch.StartNew();
            if (IsVerbose)
            {
                // COMPAT_BREAK: 0.24 — the verbose log no longer shows a literal USE PASSWORD unmasked.
                string sql = StatementDiagnosticFormatter.Format(statement, IsProtectedVariable);
                _logger.Debug("Executing {Sql}", Scrub(sql));
            }
            _metricsReporter.ReportPreExecutionMetrics(statement);
        }

        if (statement is NoOpStatement)
        {
            if (node != null) node.Status = ExecutionStatus.Completed;
            return;
        }

        // Enterprise mutation guardrails (require-what-if / require-transaction) — no-op unless
        // enrolled and the statement mutates a persistent (non-#temp) target.
        Governance.MutationGuardrailPolicy.Enforce(this, statement);

        if (_statementHandlers.TryGetValue(statement.GetType(), out var handler))
        {
            try
            {
                // A query registers its own CTEs (SelectStatementHandler.EvaluateQuery). A WITH on
                // INSERT, UPDATE, DELETE or MERGE was parsed and then never registered, so the
                // statement failed with "Unknown source" on its own CTE. The scope ends with the
                // statement, so a later statement cannot read the CTE by name.
                Services.CteScope? cteScope = null;
                if (statement.Ctes is { Count: > 0 } && statement is not SelectStatement and not SetOperationStatement)
                    cteScope = await new Services.CteManager(_logger).RegisterCtes(statement.Ctes, this);

                try
                {
                    if (LineageEnabled && _lineageTracker is LineageTracker tracker)
                        tracker.BindForExecution(statement);
                    Services.FunctionNames.RequireKnown(statement, this);
                    await handler.Execute(statement, this);
                }
                finally
                {
                    if (cteScope != null) await cteScope.DisposeAsync();
                }
                if (node != null) node.Status = ExecutionStatus.Completed;
            }
            catch (Exception ex)
            {
                SecurityEventRuntime.EmitUnhandledSecurityDenial(this,
                    statement.GetType().Name, ex);
                if (node != null)
                {
                    node.Status = ExecutionStatus.Faulted;
                    node.ErrorMessage = ex.Message;
                }
                if (LastError == null || !ReferenceEquals(_recordedError, ex))
                {
                    _recordedError = ex;
                    LastError = new ErrorInfo(50000, ex.Message, 16, 1, statement.Line, null);
                }
                // A run's log marks its last measured statement as the failure, so the statement
                // that threw is measured too. A block the exception passes through on its way out
                // is not: it would take the failure's place.
                if (sw != null && !ReferenceEquals(_measuredFailure, ex))
                {
                    _measuredFailure = ex;
                    _metricsReporter.ReportPostExecutionMetrics(statement, sw.ElapsedMilliseconds);
                }
                throw;
            }
            finally
            {
                if (node != null) node.EndTicks = Stopwatch.GetTimestamp();
                CurrentNodeId = parentId;
                // A cached subquery answers for the data it read. Anything but a plain query may
                // have changed that data, even when it failed part-way, so the answers go with it.
                if (statement is not SelectStatement { IntoTable: null } && _subqueryCache.Count > 0)
                    await _subqueryCache.ClearAsync();
                // statement boundaries (essential for CREATE VISUAL).
            }
        }
        else
        {
            throw new ExecutionException($"No handler registered for {statement.GetType().Name} at Line {statement.Line}");
        }

        if (sw != null)
        {
            sw.Stop();
            var elapsed = sw.ElapsedMilliseconds;
            Telemetry.LastStatementRowsProcessed = Telemetry.RowsProcessed - Telemetry.RowsSkipped - startRows;
            Telemetry.LastExecutionTimeMs = elapsed;
            _metricsReporter.ReportPostExecutionMetrics(statement, elapsed);
            if (IsVerbose) _metricsReporter.ProvideTips(statement);
            LastIndexUsedName = null;
        }
    }

    public Task<IDataSource> ResolveDataSourceAsync(TableReference table) => _dataSourceManager.ResolveDataSourceAsync(table, _connections, _transactionManager);
    public Task<IDataSource> ResolveReadSourceAsync(TableReference table) => _dataSourceManager.ResolveDataSourceAsync(table, _connections, _transactionManager, forRead: true);
    public IReadOnlyList<string>? ReturnedColumns(TableReference table) => _dataSourceManager.ReturnedColumns(table);
    public TableSchema? ReturnedSchema(TableReference table) => _dataSourceManager.ReturnedSchema(table);
    public void ForgetReturnedSchema(TableReference table) => _dataSourceManager.ForgetReturnedSchema(table);
    public IAsyncEnumerable<DataTable> ResolveAndApplyOperators(TableReference table) => _dataSourceManager.ResolveAndApplyOperators(table, _connections, _transactionManager, BatchSize);



    public async IAsyncEnumerable<DataTable> ExecuteQuery(Statement stmt)
    {
        if (stmt is ExplainStatement explain) yield return await EvaluateExplain(explain);
        else
        {
            var handler = (SelectStatementHandler)_statementHandlers[typeof(SelectStatement)];
            await foreach (var b in handler.EvaluateQuery(stmt, this)) yield return b;
        }
    }

    public IAsyncEnumerable<DataTable> EvaluateSelect(SelectStatement stmt)
    {
        var handler = (SelectStatementHandler)_statementHandlers[typeof(SelectStatement)];
        return handler.EvaluateSelect(stmt, this);
    }

    internal async Task<DataTable> EvaluateExplain(ExplainStatement stmt)
    {
        var handler = (Handlers.ExplainStatementHandler)_statementHandlers[typeof(ExplainStatement)];
        await handler.Execute(stmt, this);
        return LastResult!;
    }



    public IAsyncEnumerable<DataTable> InterceptProgress(IAsyncEnumerable<DataTable> chunks)
    {
        return _batchPipelineHelper.InterceptProgress(chunks, count =>
        {
            Telemetry.RowsProcessed += count;
            OnBatchProcessed?.Invoke(count);
        });
    }

    public IAsyncEnumerable<DataTable> AlignColumns(IAsyncEnumerable<DataTable> batches, List<string> targetCols)
        => _batchPipelineHelper.AlignColumns(batches, targetCols);

    public IAsyncEnumerable<DataTable> Buffer(IAsyncEnumerable<DataTable> batches)
    {
        var targetBatchBytes = ((IExecutionContext)this).EffectiveBatchTargetBytes;
        long maxQueuedBytes = targetBatchBytes > 0
            ? Math.Max(targetBatchBytes, targetBatchBytes <= long.MaxValue / 2 ? targetBatchBytes * 2 : long.MaxValue)
            : 0;
        return _batchPipelineHelper.Buffer(batches, CancellationToken, maxQueuedBytes: maxQueuedBytes, targetBatchBytes: targetBatchBytes);
    }

    public ForClause? GetForClause(Statement stmt)
    {
        if (stmt is SelectStatement sel) return sel.ForClause;
        if (stmt is SetOperationStatement setOp) return GetForClause(setOp.Right);
        return null;
    }

    public IAsyncEnumerable<DataTable> EvaluateForClause(IAsyncEnumerable<DataTable> batches, ForClause forClause)
        => _batchPipelineHelper.EvaluateForClause(batches, forClause);



    public async Task EvaluateDelete(DeleteStatement stmt)
    {
        var handler = _statementHandlers[typeof(DeleteStatement)];
        await handler.Execute(stmt, this);
    }

    public async Task EvaluateUpdate(UpdateStatement stmt)
    {
        var handler = _statementHandlers[typeof(UpdateStatement)];
        await handler.Execute(stmt, this);
    }



    public TableReference? GetIntoTable(Statement stmt)
    {
        if (stmt is SelectStatement s) return s.IntoTable;
        if (stmt is SetOperationStatement setOp) return GetIntoTable(setOp.Right) ?? GetIntoTable(setOp.Left);
        return null;
    }

    public async Task BeginTransaction()
    {
        if (TranCount == 0)
        {
            _watermarksBeforeTransaction = WatermarkManager.Save(this);
            SchemaManager.ForgetIndexChanges();
        }
        await _transactionManager.BeginTransaction(_variableScopeManager.Variables, _connections, CancellationToken);
    }
    public async Task CommitTransaction() => await _transactionManager.CommitTransaction(CancellationToken);
    public async Task RollbackTransaction(string? name = null)
    {
        if (TranCount > 0)
        {
            WatermarkManager.Restore(this, _watermarksBeforeTransaction);
            SchemaManager.UndoIndexChanges();
        }
        await _transactionManager.RollbackTransaction(_variableScopeManager.Variables, _connections, CancellationToken);
    }
    /// <summary>
    /// Rolls back every open transaction and restores the state saved at BEGIN TRANSACTION. Hosts call
    /// it to recover after a run (often a cancelled one), so it does not take the last run's token (#257).
    /// </summary>
    public async Task RollbackAllTransactions()
    {
        if (TranCount > 0) SchemaManager.UndoIndexChanges();
        await _transactionManager.RollbackAll(_variableScopeManager.Variables, _connections, System.Threading.CancellationToken.None);
    }
    internal void RegisterNewCapture(string name, IDataSource table)
        => _transactionManager.RegisterNewCapture(name, table);

    internal void ReplaceDataSourceForTransaction(string connectionName, IDataSource original, IDataSource replacement)
        => _transactionManager.ReplaceDataSource(connectionName, original, replacement, _connections);



    public object? ResolveIdentifier(string name, Row? row)
    {
        // 1. Try current row
        if (row != null && row.TryGetValue(name, out var val)) return val;

        // 2. Try outer row stack (for correlated subqueries)
        foreach (var outer in _outerRowStack)
        {
            if (outer != null && outer.TryGetValue(name, out var oval)) return oval;
        }

        // 3. Try variables
        return _variableScopeManager.ResolveIdentifier(name, null);
    }

    public async ValueTask DisposeAsync()
    {
        if (_onMessageHandler != null)
        {
            _logger.OnMessage -= _onMessageHandler;
            _onMessageHandler = null;
        }

        _bufferManager?.UnregisterSpillable(this);

        if (_sessionId != null) _sessionStateManager.UnregisterActiveSession(_sessionId);
        await StopAdaptiveSamplerAsync();
        _variableScopeManager.PurgeSecretVariables();

        // Reclaim any 'Zombie' resource reservations (Reference Counting protection)
        if (!string.IsNullOrEmpty(SessionId))
        {
            _bufferManager?.ReleaseAllForSession(SessionId);
        }

        _spillStore?.Dispose();
        while (_adoptedForkSpillStores.TryTake(out var adoptedStore)) DisposeSpillStore(adoptedStore);
        await ClearPreviewConnectionsAsync();
        foreach (var conn in _connections.Values) await conn.DisposeAsync();
        await DockerManager.DisposeAsync();
        _connections.Clear();
        foreach (var src in _localSources.Values)
        {
            try { await src.DisposeAsync(); }
            catch (Exception ex) { _logger.Debug("Error disposing local source: {ErrorType}", ex.GetType().Name); }
        }
        _localSources.Clear();
        if (_ownsAdaptiveAdvisor)
            _adaptiveAdvisor?.Dispose();
        _adaptiveAdvisor = null;
        _ownsAdaptiveAdvisor = false;
    }



    public IExecutionContext Fork()
    {
        var freshHandlers = _serviceProvider.GetServices<IStatementHandler>();
        var clonedReportContext = (ReportContext as ReportRegistry)?.Clone() ?? ReportContext;
        var fork = new Evaluator(freshHandlers, _serviceProvider, _functionRegistry, LineageTracker, _dockerManager, _connectorRegistry, _sessionStateManager, _securityService, _logger, LanguageHelp, new EvaluatorComponentRegistry(), _connections, _variableScopeManager.Fork(), Telemetry.ExecutionTree, clonedReportContext, _options.Clone())
        {
            IsWhatIf = IsWhatIf,
            MasterPassword = MasterPassword,
            ScriptPassword = ScriptPassword,
            IsOrchestratorWorker = IsOrchestratorWorker,
            SessionId = SessionId,
            ExecutionPolicy = ExecutionPolicy,
            ExecutionIdentity = ExecutionIdentity,
            // Dependencies protect the entire run, including branches whose results are
            // never merged because another branch failed. Writers lock the shared set.
            // COMPAT_BREAK: 0.23 - snapshot access includes parallel connection dependencies.
            SharedConnectionDependencies = SharedConnectionDependencies,
            // Branches share the connections, so they must also know which ones a script can't change.
            CatalogBackedConnections = CatalogBackedConnections,
            StorageCapability = StorageCapability,
            MemoryArbiter = MemoryArbiter,
            _adaptiveController = _adaptiveController,
            _adaptiveAdvisor = _adaptiveAdvisor,
            _ownsAdaptiveAdvisor = false,
            // Runaway protection spans the whole script: a branch shares the parent's file
            // operation budget and starts at its recursion depth, or N branches get N budgets.
            _operationCounter = _operationCounter,
            CurrentRecursiveDepth = CurrentRecursiveDepth,
            CurrentScriptPath = CurrentScriptPath,
            SealScriptOnFirstRun = SealScriptOnFirstRun,
            AllowInteractivePasswordPrompt = AllowInteractivePasswordPrompt,
            WorkingDirectory = WorkingDirectory,
            _sessionRoot = _sessionRoot,
            IsPersistentSession = IsPersistentSession,
            SpillMinimumFreeBytes = SpillMinimumFreeBytes,
            DataQualityDryRun = DataQualityDryRun,
            TargetWriteOutcomes = TargetWriteOutcomes,
            DatasetRegistry = DatasetRegistry,
            DatasetCallerContext = DatasetCallerContext,
            DatasetOwningReportId = DatasetOwningReportId,
            DatasetAtRestKey = DatasetAtRestKey,
            DatasetKeyMaterialProvider = DatasetKeyMaterialProvider,
            DatasetKeyScope = DatasetKeyScope,
            // A branch reads the same clock; inside a running statement it keeps that statement's date.
            StatementClock = StatementClock,
            StatementDate = StatementDate,
            _statementDateDepth = _statementDateDepth,
            _noticeStatement = _noticeStatement,
            _statementNotices = _statementNotices,
            _startedScriptPath = JobStateScriptPath,
            _jobStateAtFork = new Dictionary<string, string>(PendingJobStateUpdates, PendingJobStateUpdates.Comparer)
        };
        fork.WatermarkSources = WatermarkSources;
        fork._pendingJobStateUpdates = new(PendingJobStateUpdates.Comparer);
        fork._sessionJobState = new(_sessionJobState.Comparer);
        fork.WatermarkKeys = new(WatermarkKeys.Comparer);
        // A branch continues from the state that this run has set so far.
        foreach (var (key, value) in PendingJobStateUpdates) fork.PendingJobStateUpdates[key] = value;
        fork.WatermarkKeys.UnionWith(WatermarkKeys);
        foreach (var (key, value) in _sessionJobState) fork._sessionJobState[key] = value;

        fork.Telemetry.TelemetryEnabled = Telemetry.TelemetryEnabled;
        fork.Telemetry.IsProfiling = Telemetry.IsProfiling;

        // Note: CurrentNodeId is AsyncLocal and will automatically flow to the new thread if Task.Run is used,
        // but for a manual Fork we set it explicitly.
        fork.CurrentNodeId = CurrentNodeId;
        fork._forkParent = this;
        fork._transactionManager.AttachWriteOutcomes(TargetWriteOutcomes);
        fork.UsePreflight(_preflight);
        return fork;
    }

    public void Merge(IExecutionContext spawned)
    {
        if (spawned is Evaluator eval)
        {
            _variableScopeManager.Merge(eval._variableScopeManager);
            MergeJobState(eval);
        }
        lock (_lastResultSetsLock)
        {
            LastResultSets.AddRange(spawned.LastResultSets);
            if (spawned.LastResult != null) LastResult = spawned.LastResult;
        }
        // Copy first: a fork shares this session's id, so its message handler is still subscribed
        // and each Log below also appends to spawned.Messages. Enumerating that list directly
        // threw "Collection was modified" whenever the fork had logged (e.g. a spill notice).
        LogEntry[] spawnedMessages;
        if (spawned is Evaluator spawnedEval)
            lock (spawnedEval._messagesLock) spawnedMessages = spawnedEval.Messages.ToArray();
        else
            spawnedMessages = spawned.Messages.ToArray();
        lock (_messagesLock) foreach (var entry in spawnedMessages) Log(entry.Message, entry.Color);

        Telemetry.RowsProcessed += spawned.Telemetry.RowsProcessed;
        Telemetry.TotalSpilledBytes += spawned.Telemetry.TotalSpilledBytes;
    }

    /// <summary>
    /// Takes over the job state that a branch changed (#605). Branches are merged in the order of the script, so the
    /// last SET_JOB_STATE of a key wins. If two branches moved the same watermark, the lower one stays: the next run may
    /// read some rows again, but it does not skip rows that one of the branches never read.
    /// </summary>
    private void MergeJobState(Evaluator branch)
    {
        foreach (var (key, value) in branch.PendingJobStateUpdates)
        {
            if (branch._jobStateAtFork.TryGetValue(key, out var before) && before == value) continue;
            var isWatermark = branch.WatermarkKeys.Contains(key);
            if (isWatermark && PendingJobStateUpdates.TryGetValue(key, out var other)
                && !(branch._jobStateAtFork.TryGetValue(key, out before) && before == other)
                && WatermarkManager.CompareWatermarkValues(other, value) is var order && order != 0)
            {
                Log($"[WATERMARK] Two parallel branches moved the watermark '{key}'. The lower value is kept, so the next run can read some rows again. Give each branch its own KEY.", ConsoleColor.Yellow);
                if (order < 0) continue;
            }
            PendingJobStateUpdates[key] = value;
            if (isWatermark) WatermarkKeys.Add(key);
        }
    }

    /// <summary>
    /// Releases resources private to a forked <see cref="Evaluator"/> (log subscription, buffer-manager
    /// spillable registration, private spill store, and fork-local sources) without touching parent-shared
    /// connections, DockerManager, or the parent's SessionId.
    /// </summary>
    public async ValueTask DisposeForkAsync()
    {
        if (_onMessageHandler != null)
        {
            _logger.OnMessage -= _onMessageHandler;
            _onMessageHandler = null;
        }

        _bufferManager?.UnregisterSpillable(this);

        foreach (var src in _localSources.Values)
        {
            try { await src.DisposeAsync(); }
            catch (Exception ex) { _logger.Debug("Error disposing fork local source: {Msg}", ex.Message); }
        }
        _localSources.Clear();

        try { _subqueryCache.Clear(); }
        catch (Exception ex) { _logger.Debug("Error clearing fork subquery cache: {ErrorType}", ex.GetType().Name); }

        // The fork's spill store cannot be disposed here. Forks share the parent's connection map,
        // so a #temp table a branch creates belongs to the parent while its spilled batches live in
        // this store; disposing it destroyed the key and files the parent later reads (a PARALLEL
        // branch that spilled then failed reading back with a null session key). Hand it to the
        // parent, which disposes it with its own store; a nested fork passes it further up.
        var stores = new List<ISpillStore>();
        if (_spillStore != null) stores.Add(_spillStore);
        while (_adoptedForkSpillStores.TryTake(out var adopted)) stores.Add(adopted);
        if (_forkParent != null)
        {
            foreach (var store in stores) _forkParent._adoptedForkSpillStores.Add(store);
        }
        else
        {
            foreach (var store in stores) DisposeSpillStore(store);
        }
    }

    /// <summary>Spill stores of finished PARALLEL forks whose batches may back this session's tables.</summary>
    private readonly System.Collections.Concurrent.ConcurrentBag<ISpillStore> _adoptedForkSpillStores = new();

    /// <summary>The evaluator this one was forked from; null for a session root.</summary>
    private Evaluator? _forkParent;

    private void DisposeSpillStore(ISpillStore store)
    {
        try { store.Dispose(); }
        catch (Exception ex) { _logger.Debug("Error disposing fork spill store: {Msg}", ex.Message); }
    }

    /// <summary>File-operation count for the running script; shared by reference with PARALLEL forks.</summary>
    private System.Runtime.CompilerServices.StrongBox<int> _operationCounter = new(0);
    public void IncrementOperationCount(OperationType type = OperationType.FileSystem, string? path = null, int count = 1)
    {
        var total = System.Threading.Interlocked.Add(ref _operationCounter.Value, count);
        _securityService.CheckRunawayProtection(type, total, CurrentRecursiveDepth, AllowLargeFileOperationCount, AllowDeepRecursion, path);
        // Enterprise ceiling binds regardless of the local Allow*/safe-zone overrides above.
        if (type == OperationType.FileSystem && IsEnterpriseGoverned)
            OperationPolicyBoundary.EnforceCeiling(this, "Security:MaxFileOperationsPerScript",
                total, "<file-operation-count>");
    }

    private bool IsEnterpriseGoverned =>
        ExecutionPolicy?.IsEnrolled ?? EnterprisePolicyRuntime.Current.IsEnrolled;

    public IDisposable EnterRecursiveScope()
    {
        CurrentRecursiveDepth++;
        _securityService.CheckRunawayProtection(OperationType.FileSystem, System.Threading.Volatile.Read(ref _operationCounter.Value), CurrentRecursiveDepth, AllowLargeFileOperationCount, AllowDeepRecursion, null);
        // Enterprise ceiling binds regardless of the local Allow*/safe-zone overrides above.
        if (IsEnterpriseGoverned)
            OperationPolicyBoundary.EnforceCeiling(this, "Security:MaxRecursiveNestingDepth",
                CurrentRecursiveDepth, "<recursive-nesting-depth>");
        return new RecursiveScope(this);
    }

    private class RecursiveScope : IDisposable
    {
        private readonly Evaluator _evaluator;
        public RecursiveScope(Evaluator evaluator) => _evaluator = evaluator;
        public void Dispose() => _evaluator.CurrentRecursiveDepth--;
    }

    ETL_SQL.Services.SecurityService IExecutionContext.SecurityService => _securityService;
    private ProtectionPreflight? _preflight;

    /// <summary>
    /// Reads the script and its children and protects every input that any of them declares protected. Hosts
    /// call it before they show or store anything; <see cref="Evaluate"/> calls it when they did not.
    /// </summary>
    public async Task PreflightAsync(Script script)
    {
        ApplyScriptInputMetadata(script);
        UsePreflight(await ProtectionPreflight.RunAsync(script, this));
        foreach (var (name, metadata) in VarContext.CurrentMetadata.ToArray())
            if (!metadata.IsProtected && IsProtectedByRun(name, metadata))
                VarContext.MarkProtected(name);
        VerifyResume();
    }

    private SessionState? _restored;

    internal PreflightPins? GetPreflightPins(string sessionId) => _preflight?.GetPins(sessionId);

    /// <summary>
    /// A resumed run continues only with the scripts the interrupted run checked, and only when it has every
    /// value it needs. Runs before the first output, so neither check can come after a value was shown.
    /// </summary>
    private void VerifyResume()
    {
        if (_restored is not { } restored) return;
        if (IsResuming && restored.PreflightPins?.Matches(GetPreflightPins(restored.SessionId)) != true)
            throw new PreflightPinMismatchException(
                "a script changed since the interrupted run checked it, or the saved session can't prove that none did, " +
                "so the run was not resumed. Start a new run.");

        var missing = restored.WithheldVariables.Where(name => VarContext.GetVariable(name) is null).ToList();
        if (missing.Count > 0) throw new ProtectedValueNotSavedException(missing);
        foreach (var name in restored.WithheldVariables) VarContext.MarkProtected(name);

        if (!IsResuming || _preflight is not { } preflight) return;
        // A connection the host supplied to this run needs no statement.
        _remade = restored.Connections.Where(c => c.Withheld && !_connections.ContainsKey(c.Name)).ToList();
        var lost = _remade.Where(c => c.BuiltBy is null).Select(c => c.Name).ToList();
        if (lost.Count > 0)
            throw new ConnectionNotSavedException(string.Join(", ", lost),
                "the statements that made the connection were not all at the top level of the script, or ran more than once");
        _remake = _remade.SelectMany(c => c.BuiltBy!).Select(i => preflight.Root.Statements.ElementAtOrDefault(i))
            .OfType<Statement>().ToHashSet(ReferenceEqualityComparer.Instance);
    }

    private List<ETL_SQL.Core.Data.ConnectionInfo> _remade = [];
    private HashSet<object?> _remake = [];

    internal Script? RootScript => _preflight?.Root;

    /// <summary>
    /// Runs a skipped statement that makes a connection again, so its credentials come from where the script
    /// gets them and the current policy applies. Nothing is opened before <see cref="VerifyRemade"/>.
    /// </summary>
    private async Task RemakeConnectionAsync(Statement statement, CancellationToken cancellationToken)
    {
        var preview = PreviewLimit;
        PreviewLimit = 0;
        try { await EvaluateStatement(statement, cancellationToken); }
        finally { PreviewLimit = preview; }
    }

    /// <summary>
    /// Variables come back as they were at the checkpoint, so a statement run again could make a connection that
    /// points somewhere else. Such a run ends before it uses the connection.
    /// </summary>
    private void VerifyRemade()
    {
        _remake = [];
        var changed = _remade.Where(c => !(_connections.TryGetValue(c.Name, out var made)
            && Services.SessionStateManager.DigestPublicSettings(made) == c.PublicSettings)).Select(c => c.Name).ToList();
        if (changed.Count > 0)
            throw new ConnectionNotSavedException(string.Join(", ", changed),
                "the statements that made the connection now give it other settings, for example because a variable in them changed later");
    }

    private void UsePreflight(ProtectionPreflight? preflight)
    {
        _preflight = preflight;
        _variableScopeManager.ProtectedByRun = preflight is null ? null : IsProtectedByRun;
    }

    private bool IsProtectedByRun(string name, VariableMetadata metadata) => _preflight is { } preflight
        && (preflight.IsProtected(CurrentScriptPath, name) || (metadata.IsInput && !preflight.IsComplete));

    public async Task<Script> EnterChildScriptAsync(Statement call, string childPath, string source, Func<Script> parse,
        IReadOnlyDictionary<string, (Expression Expression, object? Value)> bindings)
    {
        var preflight = _preflight ?? await ProtectionPreflight.RunAsync(CurrentScript ?? new Script(), this);
        if (_preflight is null) UsePreflight(preflight);
        return await preflight.EnterAsync(call, childPath, source, parse, bindings, this);
    }

    /// <summary>
    /// Classifies pre-injected runtime input parameters against <paramref name="script"/>'s
    /// <c>DECLARE</c> statements before execution or telemetry snapshots observe them. Protected
    /// declarations mark matching inputs (in both current and outer scopes) as protected; explicit
    /// non-protected declarations allow display; undeclared runtime inputs remain unclassified and
    /// fail closed in display projections.
    /// </summary>
    public void ApplyScriptInputMetadata(Script? script)
    {
        if (script == null) return;
        var protectedDeclares = new Dictionary<string, DeclareStatement>(StringComparer.OrdinalIgnoreCase);
        var nonProtectedDeclares = new Dictionary<string, DeclareStatement>(StringComparer.OrdinalIgnoreCase);
        CollectScriptDeclarations(script.Statements, protectedDeclares, nonProtectedDeclares);

        foreach (var (name, declare) in protectedDeclares)
        {
            if (VarContext.CurrentVariables.TryGetValue(name, out var existingValue))
            {
                var meta = VarContext.CurrentMetadata.TryGetValue(name, out var existingMeta)
                    ? existingMeta
                    : new VariableMetadata { IsInput = true, IsDeclared = false };
                if (!meta.IsDeclared && !meta.IsProtected)
                {
                    meta.IsSensitive = true;
                    meta.IsSecret = declare.IsSecret;
                    meta.IsClassifiedNonSensitive = false;
                    meta.DataType ??= declare.DataType;
                    VarContext.DeclareVariable(name, existingValue, meta);
                }
            }
            else if (VarContext.ContainsVariable(name)
                && !(VarContext.TryGetVariableMetadata(name, out var outerMeta) && outerMeta.IsProtected))
            {
                VarContext.MarkProtected(name);
            }
        }

        foreach (var (name, declare) in nonProtectedDeclares)
        {
            if (protectedDeclares.ContainsKey(name)) continue;
            if (VarContext.CurrentVariables.ContainsKey(name)
                && VarContext.CurrentMetadata.TryGetValue(name, out var meta)
                && meta.IsInput && !meta.IsDeclared && !meta.IsProtected)
            {
                meta.IsClassifiedNonSensitive = true;
                meta.DataType ??= declare.DataType;
            }
        }
    }

    private static void CollectScriptDeclarations(
        IEnumerable<Statement> statements,
        Dictionary<string, DeclareStatement> protectedDeclares,
        Dictionary<string, DeclareStatement> nonProtectedDeclares)
    {
        foreach (var statement in statements)
        {
            switch (statement)
            {
                case DeclareStatement declare:
                    if (declare.IsProtected)
                        protectedDeclares[declare.VariableName] = declare;
                    else
                        nonProtectedDeclares.TryAdd(declare.VariableName, declare);
                    break;
                case BlockStatement block:
                    CollectScriptDeclarations(block.Statements, protectedDeclares, nonProtectedDeclares);
                    break;
                case IfStatement ifStmt:
                    CollectScriptDeclarations([ifStmt.IfBody], protectedDeclares, nonProtectedDeclares);
                    if (ifStmt.ElseIfClauses != null)
                    {
                        foreach (var clause in ifStmt.ElseIfClauses)
                            CollectScriptDeclarations([clause.Body], protectedDeclares, nonProtectedDeclares);
                    }
                    if (ifStmt.ElseBody != null)
                        CollectScriptDeclarations([ifStmt.ElseBody], protectedDeclares, nonProtectedDeclares);
                    break;
                case WhileStatement whileStmt:
                    CollectScriptDeclarations([whileStmt.Body], protectedDeclares, nonProtectedDeclares);
                    break;
                case ForStatement forStmt:
                    CollectScriptDeclarations([forStmt.Body], protectedDeclares, nonProtectedDeclares);
                    break;
                case ForeachStatement foreachStmt:
                    CollectScriptDeclarations([foreachStmt.Body], protectedDeclares, nonProtectedDeclares);
                    break;
                case TryCatchStatement tryCatch:
                    CollectScriptDeclarations([tryCatch.TryBody, tryCatch.CatchBody], protectedDeclares, nonProtectedDeclares);
                    break;
                case ParallelStatement parallel:
                    CollectScriptDeclarations([parallel.Body], protectedDeclares, nonProtectedDeclares);
                    break;
                case ParallelForStatement parallelFor:
                    CollectScriptDeclarations([parallelFor.Body], protectedDeclares, nonProtectedDeclares);
                    break;
            }
        }
    }

    /// <summary>Resets the entire session (variables, temp tables, results, transactions, lineage, report definitions) to a clean state.</summary>
    public async Task ResetSessionAsync()
    {
        _logger.Debug("[Evaluator] Resetting session state...");

        // 1. Rollback any active transactions
        if (_transactionManager.TranCount > 0)
        {
            _logger.Warning("[Evaluator] Rolling back {TranCount} dangling transactions during session reset.", _transactionManager.TranCount);
            // #257: not the last run's token, which is already cancelled after a cancelled run.
            await _transactionManager.RollbackAll(_variableScopeManager.Variables, _connections, System.Threading.CancellationToken.None);
        }

        // 2. Reset Variables, Procedures, and Functions
        _variableScopeManager.Reset();
        await ClearPreviewConnectionsAsync();

        // 3. Dispose and Clear Temp Tables (LocalSources) and Global Connections
        foreach (var conn in _connections.Values)
        {
            try { await conn.DisposeAsync(); }
            catch (Exception ex) { _logger.Debug("Error disposing connection: {Msg}", ex.Message); }
        }
        _connections.Clear();

        foreach (var src in _localSources.Values)
        {
            try { await src.DisposeAsync(); }
            catch (Exception ex) { _logger.Debug("Error disposing local source: {Msg}", ex.Message); }
        }
        _localSources.Clear();

        // 4. Clear Report/UI Definitions
        ReportContext.Clear();

        // 5. Clear Results and Telemetry
        ClearResults();
        LastResultSets.Clear();
        Telemetry.Clear();
        TargetWriteOutcomes.Clear();
        _subqueryCache.Clear();

        // 6. Clear Lineage
        LineageTracker.Clear();

        // 7. Reset state indicators
        // SessionId = Guid.NewGuid().ToString("N"); // Preserve session ID identity during reset
        LastError = null;
        ActiveException = null;
        PreviousErrorNumber = 0;
        Telemetry.FetchStatus = 0;
        lock (_messagesLock) Messages.Clear();
        Parameters?.Clear();

        _logger.Debug("[Evaluator] Session reset complete.");
    }
    /// <summary>
    /// Struct key for _nodeReuseMap. Avoids boxing the nullable Guid that occurs with a
    /// value-tuple containing Guid? as a dictionary key on every hot-loop statement dispatch.
    /// </summary>
    private readonly struct NodeReuseKey : IEquatable<NodeReuseKey>
    {
        private readonly Guid _parentId;
        private readonly bool _hasParent;
        private readonly int _stmtHash;

        public NodeReuseKey(Guid? parentId, Statement stmt)
        {
            _hasParent = parentId.HasValue;
            _parentId = parentId.GetValueOrDefault();
            _stmtHash = System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(stmt);
        }

        public bool Equals(NodeReuseKey other)
            => _hasParent == other._hasParent && _parentId == other._parentId && _stmtHash == other._stmtHash;

        public override bool Equals(object? obj) => obj is NodeReuseKey k && Equals(k);

        public override int GetHashCode() => HashCode.Combine(_hasParent, _parentId, _stmtHash);
    }

    private sealed class SessionScopedMemoryArbiter(
        IBufferManager bufferManager,
        IMemoryGrantArbiter innerArbiter,
        Func<string?> sessionIdAccessor) : IMemoryGrantArbiter
    {
        public long TotalBudgetBytes => innerArbiter.TotalBudgetBytes;
        public long ReservedBytes => innerArbiter.ReservedBytes;
        public SystemMemoryFloorPressure? CurrentSystemMemoryFloorPressure => innerArbiter.CurrentSystemMemoryFloorPressure;

        public IMemoryGrantLease AcquireLease()
            => bufferManager.AcquireMemoryLease(sessionIdAccessor());
    }
}
