using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core.Adaptive;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Execution;
using ETL_SQL.Core.Planning;
using ETL_SQL.Core.Reporting;
using ETL_SQL.Core.Spill;
using ETL_SQL.Data;

namespace ETL_SQL.Core;

public enum OperationType
{
    /// <summary>Standard file system operations (Delete, Copy, Move, Rename, Zip, Encrypt).</summary>
    FileSystem,
    /// <summary>Internal engine operations (Procedure/Function calls, Template generation).</summary>
    EngineInternal,
    /// <summary>Mock data generation operations.</summary>
    MockData
}

public interface IVariableContext
{
    IDictionary<string, object?> Variables { get; }
    IDictionary<string, object?> CurrentVariables { get; }
    IDictionary<string, VariableMetadata> VariableMetadata { get; }
    IDictionary<string, VariableMetadata> CurrentMetadata { get; }
    /// <summary>
    /// Finds a variable's metadata in the scope that <see cref="GetVariable"/> would read it from:
    /// local scopes innermost first, then the session scope. <see cref="VariableMetadata"/> is
    /// the session scope only, so a <c>SECRET</c> declared inside a procedure is not in it.
    /// </summary>
    bool TryGetVariableMetadata(string name,
        [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out VariableMetadata metadata)
        => CurrentMetadata.TryGetValue(name, out metadata) || VariableMetadata.TryGetValue(name, out metadata);
    void SetVariable(string name, object? value);
    object? GetVariable(string name);
    void PushScope(Dictionary<string, object?> vars, Dictionary<string, VariableMetadata>? metadata = null);
    void PopScope();
    bool ContainsVariable(string name);
    /// <summary>Checks if a variable was declared in the current local scope only.</summary>
    bool ContainsVariableInCurrentScope(string name);
    void DeclareVariable(string name, object? value, VariableMetadata? metadata = null);
    /// <summary>
    /// Makes an existing variable protected (masked, checkpoint-protected, cleared at session end)
    /// in the scope that holds it, keeping its other metadata. Protection is never removed.
    /// </summary>
    void MarkProtected(string name)
    {
        if (TryGetVariableMetadata(name, out var metadata)) metadata.IsSensitive = true;
    }
    bool RemoveProcedure(string name);
    void SetProcedure(string name, CreateProcedureStatement stmt);
    bool TryGetProcedure(string name, out CreateProcedureStatement? stmt);
    void SetFunction(string name, CreateFunctionStatement stmt);
    bool RemoveFunction(string name);
    bool TryGetFunction(string name, out CreateFunctionStatement? stmt);
    void SetView(string name, CreateViewStatement stmt);
    bool RemoveView(string name);
    bool TryGetView(string name, out CreateViewStatement? stmt);
    IReadOnlyDictionary<string, CreateViewStatement> GetViews();
    IDictionary<string, (object? Value, VariableMetadata Metadata)> GetVariablesWithMetadata(Func<VariableMetadata, bool>? predicate = null);
    /// <summary>Purges all variables, procedures, and functions from the context.</summary>
    void Reset();
}

public interface IQueryContext
{
    IAsyncEnumerable<DataTable> ExecuteQuery(Statement query);
    Task<IDataSource> ResolveDataSourceAsync(TableReference table);

    /// <summary>
    /// Resolves a table a statement reads. Unlike <see cref="ResolveDataSourceAsync"/>, which a
    /// write target uses and which creates a temp table or dataset that does not exist yet, this
    /// fails on an unknown <c>#name</c> or <c>&amp;name</c>.
    /// </summary>
    Task<IDataSource> ResolveReadSourceAsync(TableReference table) => ResolveDataSourceAsync(table);

    /// <summary>
    /// The column names a table function or table operator returned, after its operators, when this
    /// table reference was last read, or null when it has not been read here. An outer join asks
    /// this for a side that returned no rows, because running a function again to learn its columns
    /// could repeat a side effect, and a dynamic pivot's names depend on the rows it read.
    /// </summary>
    IReadOnlyList<string>? ReturnedColumns(TableReference table) => null;

    /// <summary>The columns and declared types that this table reference returned when it was last read (#634). Null if it was not.</summary>
    TableSchema? ReturnedSchema(TableReference table) => null;
    void ForgetReturnedSchema(TableReference table) { }
    IAsyncEnumerable<DataTable> ResolveAndApplyOperators(TableReference table);
    IAsyncEnumerable<DataTable> EvaluateForClause(IAsyncEnumerable<DataTable> batches, ForClause forClause);
    IAsyncEnumerable<DataTable> InterceptProgress(IAsyncEnumerable<DataTable> chunks);
    IAsyncEnumerable<DataTable> AlignColumns(IAsyncEnumerable<DataTable> batches, List<string> targetCols);
    IAsyncEnumerable<DataTable> Buffer(IAsyncEnumerable<DataTable> batches);
    ForClause? GetForClause(Statement stmt);
    TableReference? GetIntoTable(Statement stmt);
}

public interface ILineageContext
{
    ILineageTracker LineageTracker { get; }

    /// <summary>
    /// When DB catalog import is enabled (off by default), import the given
    /// source tables' column metadata — including comments recorded as the
    /// lineage description — so it inherits onto derived columns. No-op unless
    /// the evaluator overrides it.
    /// </summary>
    System.Threading.Tasks.Task EnsureCatalogMetadataImportedAsync(
        System.Collections.Generic.IEnumerable<string> sourceTables,
        System.Threading.CancellationToken ct = default)
        => System.Threading.Tasks.Task.CompletedTask;
}

public interface ISqlCompilerContext
{
    /// <summary>Translates a value or, with <paramref name="isCondition"/>, a condition for a database. Refuses what it can't translate.</summary>
    CompiledSql CompileExpression(Expression e, Dialects.SqlDialect dialect, bool isCondition = false);
    /// <summary>Translates a query for a database. With a <paramref name="connection"/>, every table has to be in that one.
    /// Some databases need the <paramref name="columns"/> for a calculation that could have a date in it.</summary>
    CompiledSql CompileQuery(Statement s, Dialects.SqlDialect dialect, string? connection = null, Dialects.ColumnKinds? columns = null);
    string GetSqlTableName(TableReference t, Dialects.SqlDialect dialect);
}

public interface ITransactionContext
{
    Task BeginTransaction();
    Task CommitTransaction();
    Task RollbackTransaction(string? name = null);
    int TranCount { get; }
    /// <summary>Whether to automatically rollback open transactions when a script finishes (Zero-Trust safety).</summary>
    bool AutoRollbackOnFinish { get; set; }
    Task RollbackAllTransactions();

    /// <summary>
    /// Joins a connection to the open transaction, as a write through it does, so the script's
    /// COMMIT and ROLLBACK cover native SQL sent to it. Nothing happens outside a transaction or
    /// for a source without transactions.
    /// </summary>
    Task EnlistInTransaction(IDataSource source) => Task.CompletedTask;
}

public interface IDockerContext
{
    IDockerManager DockerManager { get; }
}

public record LogEntry(string Message, ConsoleColor Color, DateTime Timestamp);

public interface ILoggingContext
{
    ETL_SQL.Common.ILogger Logger { get; }
    bool IsVerbose { get; set; }
    bool AllowPlaintextSecrets { get; set; }
    bool NoSaveSensitive { get; set; }
    bool NoSaveConnection { get; set; }
    bool ConnectionEncryption { get; set; }
    bool RedirectOutput { get; set; }
    List<LogEntry> Messages { get; }
    int MaxMessages { get; set; }
    void Log(string message, ConsoleColor color = ConsoleColor.White, bool forwardToLogger = true);
    /// <summary>
    /// Logs a notice about something the running statement reads or writes. A second notice with the same
    /// <paramref name="key"/> from that statement is dropped, also when a loop runs the statement again.
    /// </summary>
    void LogOncePerStatement(string key, string message) => Log(message, ConsoleColor.Yellow);
    /// <summary>
    /// Optional interactive prompt callback. Returns true to proceed, false to abort.
    /// Null means non-interactive (auto-proceed).
    /// </summary>
    Func<string, Task<bool>>? OnPrompt { get; set; }
}

public interface IEvaluationContext
{
    /// <summary>
    /// The value of an expression. One built from a protected value is a
    /// <see cref="ETL_SQL.Core.Data.ProtectedValue"/>. <paramref name="decryptSensitive"/> is only for a
    /// credential consumer (connector authentication, an encryption key or password): it opens
    /// <c>ENC:</c> literals and returns the real value.
    /// </summary>
    ValueTask<object?> EvaluateValue(Expression? expr, Row context, bool decryptSensitive = false);

    /// <summary>
    /// The value to store in a variable: protection is kept, and <paramref name="openSealed"/> decrypts
    /// an <c>ENC:</c> literal, whose plaintext is then protected.
    /// </summary>
    ValueTask<object?> EvaluateForAssignment(Expression? expr, Row context, bool openSealed)
        => EvaluateValue(expr, context);

    IAsyncEnumerable<Row> EvaluateStream(Expression? expr, Row context);
    ValueTask<bool> EvaluateCondition(Expression? expr, Row context);
    ValueTask<object?> EvaluateUserDefinedFunction(FunctionCallExpression f, List<object?> args, Row context);
    object? ResolveIdentifier(string name, Row? row);
    int CompareConstants(object? a, object? b);
    bool IsSoftEqual(object? a, object? b);
    object? CastToType(object? value, string dataType);
}

public interface ITelemetryContext
{
    long RowsProcessed { get; set; }
    /// <summary>Rows that were read and count in <see cref="RowsProcessed"/>, and so for the row limit, but not in @@ROWCOUNT.</summary>
    long RowsSkipped { get; set; }
    long LastStatementRowsProcessed { get; set; }
    long TotalSpilledBytes { get; set; }
    long SpillReadBytes { get; set; }
    int SpillExtentCount { get; set; }
    bool TelemetryEnabled { get; set; }
    int PartitionsCount { get; set; }
    int PartitionPassCount { get; set; }
    long AggregateGroupsCount { get; set; }
    double AggregateExpansionRatio { get; set; }
    long LastExecutionTimeMs { get; set; }
    long SubqueryCacheHits { get; set; }
    long SubqueryCacheMisses { get; set; }
    int SubquerySpillCount { get; set; }
    long SubquerySpilledBytes { get; set; }
    int SortSpillCount { get; set; }
    int FetchStatus { get; set; }
    bool IsProfiling { get; set; }
    long QueueWaitMs { get; set; }
    long LockWaitMs { get; set; }

    /// <summary>
    /// Stopwatch ticks spent in data-quality rule evaluation and capture. Accumulated only while
    /// <see cref="IsProfiling"/> is set — which defaults to true, so this is normally being
    /// collected; turning profiling off removes the per-row timing work.
    /// </summary>
    long DataQualityValidationTicks { get; set; }

    List<ExecutionMetrics> ProfileMetrics { get; }
    Common.ExecutionTree ExecutionTree { get; }
    IReadOnlyList<PlanDecision> PlanDecisions { get; }
    int MaxPlanDecisions { get; set; }
    void RecordPlanDecision(PlanDecision decision);
    void Clear();
}

public interface IDataContext
{
    string? SessionId { get; }
    string SessionRoot { get; }
    IDictionary<string, IDataSource> Connections { get; }

    /// <summary>
    /// Aliases created from a governed <c>SHARED:</c> catalog entry, mapped to their connector type.
    ///
    /// Recorded so a durable artifact written during the run — a quarantine replay manifest — can
    /// state that its target sits behind a catalog-backed connection, which is the only kind another
    /// process can later reopen through the governed path. Inferring that afterwards from the target
    /// string would mean opening a production connection on a guess; a script-local connection with
    /// the same alias is not the same connection.
    /// </summary>
    IDictionary<string, string> CatalogBackedConnections { get; }

    /// <summary>
    /// Governed <c>SHARED:</c> catalog aliases resolved during this execution, including
    /// parameterized targets, nested <c>RUN SCRIPT</c> calls, and parallel forks.
    /// Forks share this set; writers must lock it before adding dependencies.
    /// </summary>
    ISet<string> SharedConnectionDependencies { get; }

    /// <summary>Statement-local data source overrides (used for CTEs).</summary>
    IDictionary<string, IDataSource> LocalSources { get; }
    string? MasterPassword { get; }
    string? ScriptPassword { get; set; }
    DataTable? LastResult { get; set; }
    List<DataTable> LastResultSets { get; }
    string? LastIndexUsedName { get; set; }
    Action<DataTable>? OnResultSet { get; set; }
    bool IsSqlPushdown(string connName);
    /// <summary>Named environment sets created by CREATE SETS.</summary>
    IDictionary<string, NamedSet> NamedSets { get; }

    // Security override flags (granted via session SET options)
    bool AllowUnknownFileTypes { get; set; }
    bool AllowLargeFileOperationCount { get; set; }
    int? DirectoryDepthLimit { get; set; }
    bool AllowDeepRecursion { get; set; }
    bool AllowLargeStringResults { get; set; }
    HashSet<string> AllowedFileTypeOverrides { get; }
    int MaxGenerateRows { get; set; }
    int MaxSmtpEmailsPerScript { get; set; }
    int SmtpEmailsSentThisScript { get; }
    void RecordSmtpEmailSend();
    int MaxInternalOperations { get; set; }


    /// <summary>Metadata about the last caught exception in this session.</summary>
    ErrorInfo? LastError { get; set; }
    /// <summary>The error that caused the current CATCH block to run (persists for the duration of the block).</summary>
    ErrorInfo? ActiveException { get; set; }
    /// <summary>The error number of the most recently COMPLETED statement (for @@ERROR).</summary>
    int PreviousErrorNumber { get; set; }

    /// <summary>Number of rows before in-memory joins spill to disk (CFG-6).</summary>
    int JoinSpillThreshold { get; set; }
    /// <summary>Number of partitions used for external disk-spilling operations (CFG-5).</summary>
    int ExternalHashPartitions { get; set; }
    /// <summary>Number of rows per sort chunk before spilling to disk (CFG-4).</summary>
    int ExternalSortChunkSize { get; set; }
    /// <summary>Number of rows before window functions spill to disk (CFG-7).</summary>
    int WindowSpillThreshold { get; set; }
    /// <summary>Per-operator memory budget in MB. When the estimated working set exceeds this limit the engine switches to an external (disk-spilling) operator.</summary>
    int OperatorMemoryGrantMB { get; set; }
    /// <summary>
    /// Process-wide arbiter that bounds the summed in-memory buffer footprint across concurrent
    /// operators and jobs (vs <see cref="OperatorMemoryGrantMB"/>, which bounds one operator).
    /// Defaults to the shared instance; unbounded until <c>Engine:TotalMemoryGrantMB</c> is set.
    /// </summary>
    IMemoryGrantArbiter MemoryArbiter => MemoryGrantArbiter.Shared;
    /// <summary>
    /// RAM governor policy: what an in-memory operator does when it would breach the memory ceiling
    /// (<c>Engine:TotalMemoryGrantMB</c>, via <see cref="MemoryArbiter"/>) and cannot spill further.
    /// Defaults to <see cref="MemoryGovernorPolicy.SpillOrFail"/>.
    /// </summary>
    MemoryGovernorPolicy MemoryGovernorPolicy => MemoryGovernorPolicy.SpillOrFail;
    /// <summary>Maximum number of batches held in RAM for #temp tables before spilling.</summary>
    int MaxInMemoryBatches { get; set; }
    /// <summary>Number of rows before subquery results spill to disk.</summary>
    long SubquerySpillThresholdRows { get; set; }
    /// <summary>The maximum number of concurrent tasks allowed in a PARALLEL block.</summary>
    int MaxParallelDegree { get; set; }
    /// <summary>The maximum size in bytes allowed for a single string function result.</summary>
    long MaxStringResultSize { get; set; }
    /// <summary>Milliseconds to wait before timing out a regular expression match.</summary>
    int RegexMatchTimeoutMs { get; set; }
    /// <summary>The absolute path to the script file currently being executed (if any).</summary>
    string? CurrentScriptPath { get; set; }
    /// <summary>
    /// The script file that was started, whose local job state this run reads and saves. Unlike
    /// <see cref="CurrentScriptPath"/> it does not change while a called script runs.
    /// </summary>
    string? JobStateScriptPath => CurrentScriptPath;
    /// <summary>The most recent section label reached during the current execution, if any.</summary>
    string? CurrentSectionLabel { get; set; }
    /// <summary>Maximum number of file operations allowed in a single script.</summary>
    int MaxFileOperations { get; set; }
    /// <summary>Maximum number of grouping sets allowed in a CUBE/ROLLUP operation.</summary>
    int MaxGroupingSets { get; set; }
    /// <summary>Maximum size in bytes for a persisted session payload (CFG-G4).</summary>
    long MaxSessionSize { get; set; }
    /// <summary>Whether this session is marked for persistence across process runs.</summary>
    bool IsPersistentSession { get; set; }
    /// <summary>Whether this execution is resuming from the last completed checkpoint.</summary>
    bool IsResuming { get; set; }
    /// <summary>The start-of-week day used by RELDATE W/WS/WE anchors. Defaults to Monday (ISO 8601).</summary>
    DayOfWeek WeekStartDay { get; set; }
    /// <summary>How slash dates in text are read (MDY or DMY). Defaults to Engine:DateFormat (MDY). Settable at runtime via SET DATEFORMAT.</summary>
    ETL_SQL.Core.Data.DateOrder DateOrder { get; set; }
    /// <summary>
    /// The date the running statement fixed when it started, for date-relative temporal comparison
    /// (<see cref="ETL_SQL.Core.Data.StatementDate"/>). Null outside a statement, where today is read.
    /// </summary>
    DateTime? StatementDate => null;
    /// <summary>Hash-mismatch policy for script integrity checks. "Warn" logs and continues; "Block" throws. Defaults to "Warn".</summary>
    string ScriptHashPolicy { get; set; }
    /// <summary>When true, string comparisons are case-sensitive. Defaults to false (SQL Server-style case-insensitive). Settable at runtime via SET CASE_SENSITIVE.</summary>
    bool CaseSensitiveComparison { get; set; }

    /// <summary>
    /// When true, <c>EXPECT</c> rules are evaluated and counted but never enforced: no row is
    /// diverted, no capture table is written, and THROW does not abort. Lets a steward measure a
    /// new rule's impact against real data before it can affect a production load.
    /// Settable via <c>SET DATA_QUALITY_DRY_RUN</c>.
    /// </summary>
    bool DataQualityDryRun { get; set; }

    /// <summary>Positional parameters provided for the current execution (for ? and ?n placeholders).</summary>
    List<object?>? Parameters { get; set; }

    /// <summary>
    /// Per-run data-quality outcomes accumulated by <c>EXPECT</c> rule enforcement: aggregated
    /// per-(column, rule) failure counts with capped samples, plus quarantine/warn row tallies.
    /// Always non-null; stays empty (and costs nothing) when no statement carries rules.
    /// </summary>
    Quality.DataQualityReport DataQuality { get; }

    /// <summary>
    /// Per-attempt target write outcomes for <c>ASSERT JOB ROWS_WRITTEN</c> and
    /// <c>ROWS_QUARANTINED</c>. Shared across nested evaluators and parallel forks.
    /// </summary>
    Execution.Effects.TargetWriteOutcomes TargetWriteOutcomes { get; }

    /// <summary>
    /// Access to previous runs' recorded metrics, for <c>ASSERT JOB … WITHIN … OF HISTORICAL</c>.
    /// Null outside an orchestrator-hosted run (pure engine, CLI): <c>HISTORICAL</c> predicates
    /// then fail with a clear message while collector-backed predicates still evaluate.
    /// </summary>
    Data.IJobMetricsProvider? JobMetrics => null;
}



/// <summary>Stores metadata about an execution error for use with ERROR_* functions.</summary>
public record ErrorInfo(int Number, string Message, int Severity, int State, int Line, string? Procedure);

/// <summary>A stored collection of variable assignments created by CREATE SETS.</summary>
public class NamedSet
{
    public List<SetsAssignment> Assignments { get; }
    public bool WithPrompt { get; }
    public NamedSet(List<SetsAssignment> assignments, bool withPrompt) { Assignments = assignments; WithPrompt = withPrompt; }
}

public interface IEngineContext
{
    Functions.IFunctionRegistry FunctionRegistry { get; }
    Interfaces.ILanguageHelpRegistry LanguageHelp { get; }
    Task EvaluateStatement(Statement statement, System.Threading.CancellationToken cancellationToken = default);
    Task Evaluate(Script script, System.Threading.CancellationToken cancellationToken = default);
    IAsyncEnumerable<DataTable> EvaluateSelect(SelectStatement stmt);
    Task EvaluateProcedure(string name, List<(string? Name, object? Value, string? OutputVariable)> args);
    string ResolvePath(string path);
    int MaxRecursiveDepth { get; set; }
    int CurrentRecursiveDepth { get; set; }
    int BatchSize { get; set; }
    long BatchTargetBytes { get => SpillFanOut.DefaultTargetBatchBytes; set { } }
    long TempTableSpillThresholdRows { get; set; }
    int MaxLastResultRows { get; set; }
    int ForeachPageSize { get; set; }
    int? PreviewLimit { get; set; }
    /// <summary>Maximum live non-temporary connections in one script. Zero disables the ceiling.</summary>
    int MaxConnectionsPerScript { get; set; }
    /// <summary>Maximum live #temp tables in one script. Zero disables the ceiling.</summary>
    int MaxTempTablesPerScript { get; set; }
    /// <summary>Maximum variables in the active script scope. Zero disables the ceiling.</summary>
    int MaxVariablesPerScript { get; set; }
    /// <summary>Maximum live visual definitions in one report script. Zero disables the ceiling.</summary>
    int MaxVisualsPerScript { get; set; }
    bool FunctionExists(string name);
    bool ProcedureExists(string name);
}

/// <summary>Stores Report-SQL visual, page, and dataset definitions registered during script execution.</summary>
public interface IReportContext
{
    /// <summary>Named visual definitions registered by CREATE VISUAL.</summary>
    IDictionary<string, CreateVisualStatement> VisualDefinitions { get; }
    /// <summary>Named page definitions registered by CREATE PAGE.</summary>
    IDictionary<string, CreatePageStatement> PageDefinitions { get; }
    /// <summary>Named dataset definitions registered by CREATE DATASET (includes refresh metadata).</summary>
    IDictionary<string, CreateDatasetStatement> DatasetDefinitions { get; }
    /// <summary>Named container definitions registered by CREATE CONTAINER.</summary>
    IDictionary<string, CreateContainerStatement> ContainerDefinitions { get; }
    /// <summary>Named navigation definitions registered by CREATE NAVIGATION.</summary>
    IDictionary<string, CreateNavigationStatement> NavigationDefinitions { get; }
    /// <summary>Named style definitions registered by CREATE STYLE.</summary>
    IDictionary<string, CreateStyleStatement> StyleDefinitions { get; }
    /// <summary>Named button definitions registered by CREATE BUTTON.</summary>
    IDictionary<string, CreateButtonStatement> ButtonDefinitions { get; }
    /// <summary>Named bookmark definitions registered by CREATE BOOKMARK.</summary>
    IDictionary<string, CreateBookmarkStatement> BookmarkDefinitions { get; }
    /// <summary>Named template definitions registered by CREATE TEMPLATE.</summary>
    IDictionary<string, CreateTemplateStatement> TemplateDefinitions { get; }

    /// <summary>Named theme definitions registered by CREATE THEME.</summary>
    IDictionary<string, CreateThemeStatement> ThemeDefinitions { get; }
    /// <summary>The directory where .json style templates are discovered.</summary>
    string TemplatePath { get; set; }
    /// <summary>Report-level title set by SET REPORT TITLE = '...'</summary>
    string? ReportTitle { get; set; }
    /// <summary>Baseline parameter values used for ghosting in cross-highlighting.</summary>
    IDictionary<string, string> BaselineParameters { get; }
    /// <summary>Whether the report title is markdown.</summary>
    bool ReportTitleIsMarkdown { get; set; }
    string? ReportDescription { get; set; }
    string? ReportCss { get; set; }
    string? ReportJs { get; set; }
    string? ReportHtmlHead { get; set; }
    string? ReportHtmlBody { get; set; }
    string? ReportHtmlFooter { get; set; }
    string? ReportFavicon { get; set; }
    string? ReportLogo { get; set; }
    string? ReportBackground { get; set; }
    string? ReportTheme { get; set; }
    string? ReportNavigation { get; set; }

    /// <summary>
    /// Formatting defaults resolved from configuration. This is the tier below any <c>SET REPORT</c>
    /// override, and above the hard-coded invariant/UTC/"-" fallback.
    /// </summary>
    ReportFormattingSettings FormattingDefaults { get; set; }

    /// <summary>The <c>SET REPORT TIME_ZONE</c> override, or null when the script did not set one.</summary>
    string? ReportTimeZone { get; set; }

    /// <summary>The <c>SET REPORT LOCALE</c> override, or null when the script did not set one.</summary>
    string? ReportLocale { get; set; }

    /// <summary>The <c>SET REPORT NULL_LABEL</c> override, or null when the script did not set one.</summary>
    string? ReportNullLabel { get; set; }

    /// <summary>
    /// The formatting every renderer must use: script override, then configuration default, then the
    /// built-in fallback. A visual's own <c>OPTIONS (NULL_LABEL = ...)</c> is more specific still and is
    /// applied on top of this by the chart lowerers.
    /// </summary>
    ReportFormattingSettings EffectiveFormatting { get; }

    /// <summary>Clears all visual and report definitions.</summary>
    void Clear();
}

/// <summary>
/// The primary interface for script execution state, providing access to variables, connections,
/// expression evaluation, and system services (Docker, Lineage, Transactions).
/// </summary>
public interface IExecutionContext : IQueryContext, ISqlCompilerContext,
                                    ITransactionContext, ILineageContext, IDockerContext,
                                    ILoggingContext, IEvaluationContext, IDataContext, IEngineContext, IVariableContext
{
    /// <summary>Immutable enterprise-policy state captured for the current top-level execution.</summary>
    Governance.ExecutionPolicySnapshot? ExecutionPolicy { get; set; }

    /// <summary>
    /// Authenticated identity the script runs under, injected by the trusted host. Sole source for
    /// the identity system variables and HAS_GROUP/HAS_ROLE. Null when no identity was injected
    /// (e.g. non-interactive/standalone execution); row-level predicates then fail closed.
    /// </summary>
    Governance.ExecutionIdentity? ExecutionIdentity { get; set; }

    /// <summary>
    /// Optional server-issued tenant/run storage authority. When present, every path resolved by
    /// the engine and every filesystem policy authorization must remain within one of its grants.
    /// </summary>
    Multitenancy.TenantStorageCapability? StorageCapability { get; set; }

    // Property-based access to sub-contexts for better interface segregation (TODO-91)
    IVariableContext VarContext { get; }

    /// <summary>
    /// Checks a child script against what was settled before the run and what its caller passes, and
    /// returns the statements to run. Ends the run on a protection conflict or a changed file.
    /// </summary>
    System.Threading.Tasks.Task<Script> EnterChildScriptAsync(Statement call, string childPath, string source, Func<Script> parse,
        IReadOnlyDictionary<string, (Expression Expression, object? Value)> bindings) => System.Threading.Tasks.Task.FromResult(parse());
    IReportContext ReportContext { get; }
    ITelemetryContext Telemetry { get; }
    IDatasetRegistry? DatasetRegistry { get; }

    /// <summary>Event raised when a diagnostic message is emitted (Interactive Mode).</summary>
    Action<Diagnostic>? OnMessage { get; set; }

    /// <summary>
    /// Whether the engine is in interactive mode (e.g. Notebooks/REPL).
    /// Enables global idempotency for object creation and immediate visual emission.
    /// </summary>
    bool InteractiveMode { get; set; }

    /// <summary>
    /// Whether the engine is in dry-run mock mode for testing and preview.
    /// Redirects remote connections to mock database providers.
    /// </summary>
    bool IsMockMode { get; set; }

    IEvaluationContext EvaluationContext => this;
    IDataContext DataContext => this;
    IQueryContext QueryContext => this;
    IEngineContext EngineContext => this;
    ILoggingContext LoggingContext => this;
    ITransactionContext TransactionContext => this;
    ILineageContext LineageContext => this;

    bool SpillEncryptionEnabled { get; set; }
    bool SpillCompressionEnabled { get; set; }
    /// <summary>Spill compression mode: Adaptive (Fastest under high CPU pressure), Fastest, Optimal, or SmallestSize.</summary>
    string SpillCompressionLevel { get => "Adaptive"; set { } }
    string SpillFormat { get; set; }

    /// <summary>
    /// Free bytes the spill volume must keep. A new spill extent is refused, with a low-space
    /// error and before any byte is written, while the volume holds less. Zero disables the check.
    /// </summary>
    long SpillMinimumFreeBytes => 0;
    ISpillStore SpillStore { get; }

    /// <summary>Decrypts an 'ENC:...' value using the current session context passwords.</summary>
    string? DecryptValue(string? value);

    Stack<Row> OuterRowStack { get; }
    /// <summary>
    /// Changes each time a CTE gets a result. The same subquery text can then read another CTE, so an answer that was
    /// cached under one value is not used under another (#362).
    /// </summary>
    long CteScopeId { get => 0; set { } }
    Common.LruCache<Data.SubqueryCacheKey, Data.SubqueryResult> SubqueryCache { get; }
    System.Threading.CancellationToken CancellationToken { get; }
    IServiceProvider ServiceProvider { get; }

    bool IsWhatIf { get; set; }
    bool LineageEnabled { get; set; }
    string? LineageNamespace { get; set; }
    string? JobName { get; set; }
    /// <summary>
    /// Identity of the job this run belongs to, when it was launched by the orchestrator.
    ///
    /// <para><see cref="JobName"/> is what the run is <em>called</em> and is what appears in logs and
    /// history; this is what it <em>is</em>. Durable per-job state — watermarks above all — is keyed on
    /// this, because a name identifies a job only within one tenant, and a dropped-and-recreated name
    /// must not inherit the previous job's watermarks.</para>
    ///
    /// <para><see cref="Data.JobId.None"/> for an ad-hoc script run that is not a job, in which case
    /// job state falls back to the script-local store.</para>
    /// </summary>
    Data.JobId JobId { get; set; }
    /// <summary>This run may not read or change saved job state. A statement or function that does fails (#605).</summary>
    bool JobStateRefused => false;
    /// <summary>
    /// What messages call the job of <see cref="JobId"/>. A one-shot worker has it while <see cref="JobName"/> is empty,
    /// because that name also selects the execution mode that policies apply to.
    /// </summary>
    string? AssignedJobName => JobName;
    bool LineageImportCatalog { get; set; }
    bool TruncateString { get; set; }
    bool SkipError { get; set; }
    bool TelemetryEnabled { get; set; }
    bool DisplayExecuteTree { get; set; }
    /// <summary>The ID of the currently executing node in this task/context.</summary>
    Guid? CurrentNodeId { get; set; }
    Dictionary<string, string> PendingJobStateUpdates { get; }
    Dictionary<string, string> SessionJobState => PendingJobStateUpdates;
    /// <summary>The keys of <see cref="PendingJobStateUpdates"/> that a WATERMARK wrote. They go back if its rows do not stay.</summary>
    HashSet<string> WatermarkKeys { get; }

    /// <summary>Whether adaptive execution advice may affect this session's effective setpoints.</summary>
    bool AdaptiveExecutionEnabled { get => false; set { } }
    /// <summary>Per-job adaptive advisor. Null means static configured setpoints are in use.</summary>
    AdaptiveAdvisor? AdaptiveAdvisor => null;
    /// <summary>Live execution metrics sampled by the adaptive controller.</summary>
    AdaptiveRuntimeMetrics AdaptiveMetrics => AdaptiveRuntimeMetricsShared.Empty;
    /// <summary>Effective batch size, including adaptive advice when enabled.</summary>
    int EffectiveBatchSize => AdaptiveExecutionEnabled && AdaptiveAdvisor != null
        ? AdaptiveAdvisor.Snapshot().BatchRows
        : BatchSize;
    /// <summary>Effective target byte budget per batch.</summary>
    long EffectiveBatchTargetBytes => BatchTargetBytes;
    /// <summary>Effective PARALLEL worker ceiling, including adaptive advice when enabled.</summary>
    int EffectiveMaxParallelDegree => AdaptiveExecutionEnabled && AdaptiveAdvisor != null
        ? AdaptiveAdvisor.Snapshot().WorkerDegree
        : MaxParallelDegree;
    /// <summary>Effective spill pipeline depth, including adaptive advice when enabled.</summary>
    int EffectivePipelineDepth => AdaptiveExecutionEnabled && AdaptiveAdvisor != null
        ? AdaptiveAdvisor.Snapshot().PipelineDepth
        : 1;
    /// <summary>Effective spill write concurrency, including adaptive advice when enabled.</summary>
    int EffectiveSpillWriteConcurrency => AdaptiveExecutionEnabled && AdaptiveAdvisor != null
        ? AdaptiveAdvisor.Snapshot().SpillWriteConcurrency
        : 1;
    /// <summary>Effective operator memory grant request, including adaptive advice when enabled.</summary>
    int EffectiveOperatorMemoryGrantMB => AdaptiveExecutionEnabled && AdaptiveAdvisor != null
        ? AdaptiveAdvisor.Snapshot().OperatorGrantRequestMB
        : OperatorMemoryGrantMB;

    /// <summary>Standardizer for file/path security and runaway protection.</summary>
    ETL_SQL.Services.SecurityService SecurityService { get; }

    /// <summary>Manager for session persistence and key derivation.</summary>
    ETL_SQL.Core.Execution.ISessionStateManager SessionStateManager { get; }
    ETL_SQL.Core.Execution.IOperationLedger? Ledger { get; }

    void IncrementOperationCount(OperationType type = OperationType.FileSystem, string? path = null, int count = 1);
    IDisposable EnterRecursiveScope();

    List<string> GetIndexedColumns(Expression? cond, string alias);




    /// <summary>Creates a thread-safe shallow clone of the context for parallel execution branches.</summary>
    IExecutionContext Fork();
    /// <summary>Merges results and metrics from a spawned context back into the parent.</summary>
    void Merge(IExecutionContext spawned);
    /// <summary>Disposes fork-private resources without affecting parent-shared connections or session state.</summary>
    ValueTask DisposeForkAsync() => ValueTask.CompletedTask;
    /// <summary>Resets the entire session (variables, temp tables, results, transactions, lineage, report definitions) to a clean state.</summary>
    Task ResetSessionAsync();
}

public interface ILineageTracker
{
    /// <summary>
    /// Resolves a connection alias to its credential-free descriptor so lineage can record where
    /// data physically came from. Set by the Evaluator at runtime and by
    /// <c>LineageAnalyzer</c> from the script's own <c>CREATE CONNECTION</c> statements during
    /// static analysis (the IDE hover path, where no live connections exist).
    /// </summary>
    Func<string, LineageSourceDescriptor>? ConnectionResolver { get; set; }

    /// <summary>The lineage names of the live connections that <paramref name="tables"/> are on, by alias; null if none has one.</summary>
    IReadOnlyDictionary<string, string>? LineageNamesOf(IEnumerable<string> tables);

    /// <summary>
    /// The lineage as other people may see it, for the history: a connection with a lineage name shows that instead of
    /// its alias. The entries are copies.
    /// </summary>
    IReadOnlyList<LineageEntry> GetLineageToStore();

    /// <summary>What the script calls a table, without a BigQuery project while servers are hidden.</summary>
    string NameInScript(LineageEntry entry, string table);

    /// <summary>When set, physical descriptors show the alias instead of the server and database.</summary>
    bool NoSaveConnection { get; set; }
    System.Collections.Concurrent.ConcurrentDictionary<string, string> GlobalMetadata { get; }
    void Record(string target, IEnumerable<string> sources, string operation, string? targetColumn = null, IEnumerable<string>? sourceColumns = null, Dictionary<string, string>? metadata = null, string? derivedFromDescriptions = null, int line = 0, int column = 0, int endLine = 0, int endColumn = 0, string? sourceFile = null, TransformationKind transformationKind = TransformationKind.Unknown, string? transformationExpression = null, IReadOnlyList<string>? functionsApplied = null);
    IEnumerable<LineageEntry> GetLineage(string tableName);
    IEnumerable<LineageEntry> GetColumnLineage(string tableName, string columnName);
    Dictionary<string, string> GetTableMetadata(string tableName);
    Dictionary<string, string> GetColumnMetadata(string tableName, string columnName);
    void ApplyTags(string table, string? column, IReadOnlyDictionary<string, string> tags);
    void RemoveTags(string table, string? column, IReadOnlyCollection<string> tagNames);
    IEnumerable<LineageEntry> GetAncestors(string tableName, string? columnName = null);
    Dictionary<string, string> InheritMetadata(IEnumerable<string> sourceTables, IEnumerable<string> sourceColumns, out string? derivedFromDescriptions);
    IEnumerable<LineageEntry> GetFullLineage();
    void LoadState(IEnumerable<LineageEntry> entries);
    int RemoveImportedLineage(string tableName);
    void Clear();
}

/// <summary>
/// Containers started by <c>USE DOCKER</c>. Every member takes a <c>scope</c> (see
/// <see cref="DockerScope.For"/>): one manager serves a whole host process, and an alias, the last
/// container or the container itself must never be shared between tenants.
/// </summary>
public interface IDockerManager : IAsyncDisposable
{
    bool HasActiveContainers { get; }
    string? GetLastConnectionString(string scope);
    string? GetLastAlias(string scope);
    Task<string> StartContainer(string scope, string imageName, string? alias = null, System.Threading.CancellationToken cancellationToken = default);
    Task StopContainer(string scope, string? alias, System.Threading.CancellationToken cancellationToken = default);
    Task PauseContainer(string scope, string? alias, System.Threading.CancellationToken cancellationToken = default);
    Task ResumeContainer(string scope, string? alias, System.Threading.CancellationToken cancellationToken = default);
    Task CloseContainers(string scope, string? nameOrAlias = null, System.Threading.CancellationToken cancellationToken = default);
    string? GetConnectionString(string scope, string alias);
    string? GetImageName(string scope, string? alias) => null;
    Dictionary<string, string> GetState(string scope);
    void LoadState(string scope, Dictionary<string, string> connectionStrings, string? lastConnectionString);
}

/// <summary>The Docker scope of an execution: its tenant, or empty for a single-tenant host.</summary>
public static class DockerScope
{
    public static string For(IExecutionContext context) =>
        context.StorageCapability?.Tenant.Tenant.Value
        ?? context.ExecutionIdentity?.TenantId
        ?? string.Empty;
}
