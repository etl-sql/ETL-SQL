using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Analysis.Services;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Functions;
using ETL_SQL.Core.Metadata;
using ETL_SQL.Data;
using ETL_SQL.Engine.Functions;
using ETL_SQL.Engine.Handlers;
using ETL_SQL.TUI.UI;
using ETL_SQL.WorkstationEditor;
using Xunit;

namespace ETL_SQL.Tests.Docs;

public sealed class DiscoverabilityByDesignTests
{
    private sealed class CapturingLogger : ILogger
    {
        public List<string> Lines { get; } = [];
        public List<string> StaticLines { get; } = [];
        public List<string> SanitizedLines { get; } = [];

        public string? SessionId { get; set; }
        public bool IsDebugEnabled => false;
        public bool IsVerboseEnabled => false;
        public bool IsVerbose { get; set; }
        public bool SuppressConsole { get; set; } = true;
        public bool IsJsonMode { get; set; }
        public event Action<string, string?, ConsoleColor>? OnMessage;

        public void Log(LogLevel level, string message, Exception? ex = null)
        {
            var safe = SecretRedactor.Redact(message) ?? string.Empty;
            Lines.Add(safe);
            SanitizedLines.Add(safe);
            OnMessage?.Invoke(safe, SessionId, ConsoleColor.White);
        }

        public void WriteStaticDocumentation(TrustedDocumentation content, ConsoleColor color = ConsoleColor.White)
        {
            var safe = SecretRedactor.RedactRuntimeSecrets(content.Text) ?? string.Empty;
            Lines.Add(safe);
            StaticLines.Add(safe);
            OnMessage?.Invoke(safe, SessionId, color);
        }
    }

    private sealed class StubConnector(
        string name,
        string help,
        Dictionary<string, string[]>? options = null) : IConnector
    {
        public string Name => name;
        public IReadOnlyList<string> Aliases => [];
        public bool IsFileBased => false;
        public string GetHelp() => help;
        public Dictionary<string, string[]> GetSupportedOptions() => options ?? new();
        public HashSet<string> GetSupportedFunctions() => [];
        public HashSet<string> GetSupportedKeywords() => [];
        public Dictionary<string, string[]> GetOptionValues() => new();
        public IDataSource CreateDataSource(IExecutionContext context, string connectionString, Dictionary<string, string>? options = null)
            => throw new NotSupportedException();
        public Task<string> GetVersionAsync(IExecutionContext context, string connectionString) => Task.FromResult("1.0");
        public Task<IEnumerable<string>> GetTablesAsync(IExecutionContext context, string connectionString) => Task.FromResult<IEnumerable<string>>([]);
        public Task<IEnumerable<string>> GetViewsAsync(IExecutionContext context, string connectionString) => Task.FromResult<IEnumerable<string>>([]);
        public Task<IEnumerable<string>> GetColumnsAsync(IExecutionContext context, string connectionString, string tableName) => Task.FromResult<IEnumerable<string>>([]);
        public Task<IEnumerable<string>> GetProceduresAsync(IExecutionContext context, string connectionString) => Task.FromResult<IEnumerable<string>>([]);
    }

    private sealed class StubConnectorRegistry : IConnectorRegistry
    {
        private readonly Dictionary<string, IConnector> _connectors = new(StringComparer.OrdinalIgnoreCase);

        public void Register(IConnector connector) => _connectors[connector.Name] = connector;
        public IConnector? GetConnector(string name) => _connectors.TryGetValue(name, out var c) ? c : null;
        public IEnumerable<string> GetRegisteredNames() => _connectors.Keys;
        public HashSet<string> GetAllConnectorKeywords() => [];
        public HashSet<string> GetAllConnectorFunctions() => [];
        public Dictionary<string, string[]> GetAllConnectorOptionValues() => new();
        public IEnumerable<ConnectorSchemaDescriptor> GetAllConnectorSchemas() => [];
        public ConnectorSchemaDescriptor? GetConnectorSchema(string connectorType) => null;
    }

    private sealed class HelpTestContext(
        ETL_SQL.Core.Interfaces.ILanguageHelpRegistry languageHelp,
        IFunctionRegistry functionRegistry) : SystemExecutionContext, IExecutionContext
    {
        public new ETL_SQL.Core.Interfaces.ILanguageHelpRegistry LanguageHelp => languageHelp;
        public new IFunctionRegistry FunctionRegistry => functionRegistry;
    }

    [Theory]
    [InlineData("SET PERSIST", "PERSIST ON or OFF")]
    [InlineData("SET SCRIPT_HASH_POLICY", "SCRIPT_HASH_POLICY")]
    [InlineData("SET TEMPLATE_PATH", "TEMPLATE_PATH")]
    [InlineData("VERIFY INTEGRITY", "VERIFY FILE INTEGRITY")]
    [InlineData("SET MAX_RECURSIVE_DEPTH", "MAX_RECURSIVE_DEPTH")]
    [InlineData("SET MAX_IN_MEMORY_BATCHES", "MAX_IN_MEMORY_BATCHES")]
    [InlineData("SET MAX_MESSAGES", "MAX_MESSAGES")]
    [InlineData("SET MAX_FILE_OPERATIONS", "MAX_FILE_OPERATIONS")]
    [InlineData("SET MAX_SESSION_SIZE", "MAX_SESSION_SIZE")]
    [InlineData("SET MAX_INTERNAL_OPERATIONS", "MAX_INTERNAL_OPERATIONS")]
    [InlineData("SET TELEMETRY", "TELEMETRY")]
    [InlineData("SET CASE_SENSITIVE", "CASE_SENSITIVE")]
    [InlineData("SET DATA_QUALITY_DRY_RUN", "DATA_QUALITY_DRY_RUN")]
    [InlineData("SET LINEAGE", "LINEAGE")]
    [InlineData("SET LINEAGE_NAMESPACE", "LINEAGE_NAMESPACE")]
    [InlineData("SET LINEAGE_IMPORT_CATALOG", "LINEAGE_IMPORT_CATALOG")]
    [InlineData("SET TRUNCATE_STRING", "TRUNCATE_STRING")]
    [InlineData("SET SKIP_ERROR", "SKIP_ERROR")]
    [InlineData("SET OPERATOR_MEMORY_GRANT", "OPERATOR_MEMORY_GRANT")]
    [InlineData("SET CONNECTION_PREVIEW_LIMIT", "CONNECTION_PREVIEW_LIMIT")]
    [InlineData("SET MAX_SMTP_EMAILS_PER_SCRIPT", "SET MAX_SMTP_EMAILS_PER_SCRIPT")]
    [InlineData("MAX_SMTP_EMAILS_PER_SCRIPT", "SET MAX_SMTP_EMAILS_PER_SCRIPT")]
    [InlineData("SET MAX_SMTP_EMAILS", "SET MAX_SMTP_EMAILS_PER_SCRIPT")]
    [InlineData("SET INTERACTIVE_MODE", "INTERACTIVE_MODE")]
    [InlineData("COPY", "COPY")]
    [InlineData("COPY FILE", "COPY")]
    [InlineData("COMPRESS FILE", "COMPRESS / DECOMPRESS FILE")]
    [InlineData("DECOMPRESS FILE", "COMPRESS / DECOMPRESS FILE")]
    [InlineData("ENCRYPT FILE", "ENCRYPT / DECRYPT FILE")]
    [InlineData("DECRYPT FILE", "ENCRYPT / DECRYPT FILE")]
    [InlineData("SIGN FILE", "SIGN FILE / VERIFY FILE SIGNATURE")]
    [InlineData("VERIFY FILE", "SIGN FILE / VERIFY FILE SIGNATURE")]
    [InlineData("MOVE FILE", "MOVE FILE")]
    [InlineData("SPLIT FILE", "SPLIT FILE")]
    [InlineData("MERGE FILES", "MERGE FILES")]
    [InlineData("SEND FILE", "SEND FILE")]
    [InlineData("RECEIVE FILE", "RECEIVE FILE")]
    [InlineData("DELETE DIRECTORY", "DIRECTORY Operations")]
    [InlineData("DELETE FILE", "FILE Operations")]
    public async Task ExactHelpAndHoverShareTheReference(string lookup, string title)
    {
        var (handler, logger, context) = CreateHelpHarness();
        var script = TestHelpers.Parse($"HELP {lookup};");
        Assert.Empty(script.Diagnostics);
        await handler.Execute(Assert.IsType<HelpStatement>(Assert.Single(script.Statements)), context);
        var hover = AuthoritativeHelpResolver.ResolveToken(lookup.Replace(' ', '.'), context.LanguageHelp, null);
        Assert.NotNull(hover);
        Assert.Contains(title, hover.Content);
        Assert.Contains(title, string.Join("\n", logger.Lines));
    }

    [Theory]
    [InlineData("SET MAX_SMTP_EMAILS_PER", "MAX_SMTP_EMAILS_PER_SCRIPT")]
    [InlineData("SIGN FI", "VERIFY FILE SIGNATURE")]
    public async Task CompoundHelpPrefixesReachThePage(string lookup, string expected)
    {
        var (handler, logger, context) = CreateHelpHarness();
        await handler.Execute(Assert.IsType<HelpStatement>(Assert.Single(TestHelpers.Parse($"HELP {lookup};").Statements)), context);
        Assert.Contains(expected, string.Join("\n", logger.Lines));
    }

    private static (HelpStatementHandler Handler, CapturingLogger Logger, IExecutionContext Context) CreateHelpHarness()
    {
        var logger = new CapturingLogger();
        var connectors = new StubConnectorRegistry();
        connectors.Register(new StubConnector(
            "SNOWFLAKE",
            "SNOWFLAKE Connector: Native connector.\n  PASSWORD: Password (for username/password auth).\n  PRIVATE_KEY_PASSPHRASE: Passphrase for an encrypted PRIVATE_KEY_FILE.",
            new Dictionary<string, string[]>
            {
                ["HOST"] = [],
                ["PASSWORD"] = [],
                ["PRIVATE_KEY_PASSPHRASE"] = [],
                ["TIMEOUT_SECONDS"] = []
            }));
        connectors.Register(new StubConnector(
            "POSTGRES",
            "PostgreSQL connector.",
            new Dictionary<string, string[]> { ["HOST"] = [], ["DATABASE"] = [] }));
        connectors.Register(new StubConnector(
            "CUSTOM_ONLY_CONN",
            "CUSTOM_ONLY_CONN: Runtime-only connector.\n  PASSWORD: Password for custom connector.",
            new Dictionary<string, string[]> { ["ENDPOINT"] = [], ["PASSWORD"] = [] }));

        var functions = new FunctionRegistry();
        functions.Register("DATEADD", (_, _) => (object?)null);
        functions.RegisterHelp("DATEADD", "DATEADD(datepart, number, date): Adds a value to a date.");
        functions.Register("CUSTOM_ONLY_FN", (_, _) => (object?)null);
        functions.RegisterHelp("CUSTOM_ONLY_FN", "CUSTOM_ONLY_FN(x): Runtime-only fallback description.");

        var context = new HelpTestContext(new LanguageHelpRegistry(), functions);
        var handler = new HelpStatementHandler(connectors, logger);
        return (handler, logger, context);
    }

    // ── 1. HELP exact, scoped, unscoped prefix, single, ambiguous, cap, no-match ──

    [Fact]
    public async Task Help_RootAndNoMatch_ShareCanonicalCategories()
    {
        var (handler, logger, context) = CreateHelpHarness();

        await handler.Execute(new HelpStatement(null, null), context);
        var rootOutput = string.Join("\n", logger.Lines);
        logger.Lines.Clear();

        await handler.Execute(new HelpStatement("ZZZ_NO_SUCH_TOPIC", null), context);
        var missOutput = string.Join("\n", logger.Lines);

        var expectedCategoryLine = string.Join(", ", HelpStatementHandler.CanonicalCategories);
        Assert.Contains(expectedCategoryLine, rootOutput, StringComparison.Ordinal);
        Assert.Contains(expectedCategoryLine, missOutput, StringComparison.Ordinal);
        Assert.Contains("No help topic matched 'ZZZ_NO_SUCH_TOPIC'.", missOutput, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Help_DoesNotPerformFuzzyOrSpellingCorrection()
    {
        var (handler, logger, context) = CreateHelpHarness();

        await handler.Execute(new HelpStatement("SELCT", null), context);
        var output = string.Join("\n", logger.Lines);

        Assert.Contains("No help topic matched 'SELCT'.", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Help_ExactLookups_ResolveBulkInsertAndBatchsize()
    {
        var (handler, logger, context) = CreateHelpHarness();

        await handler.Execute(new HelpStatement("BULK", "INSERT"), context);
        var bulkInsert = string.Join("\n", logger.Lines);
        Assert.Contains("BULK INSERT", bulkInsert, StringComparison.OrdinalIgnoreCase);

        logger.Lines.Clear();
        await handler.Execute(new HelpStatement("BULK", null), context);
        var bulk = string.Join("\n", logger.Lines);
        Assert.Contains("BULK INSERT", bulk, StringComparison.OrdinalIgnoreCase);

        logger.Lines.Clear();
        await handler.Execute(new HelpStatement("SET", "BATCHSIZE"), context);
        var setBatch = string.Join("\n", logger.Lines);
        Assert.Contains("SET BATCH_SIZE", setBatch, StringComparison.OrdinalIgnoreCase);

        logger.Lines.Clear();
        await handler.Execute(new HelpStatement("BATCHSIZE", null), context);
        var directBatch = string.Join("\n", logger.Lines);
        Assert.Contains("SET BATCH_SIZE", directBatch, StringComparison.OrdinalIgnoreCase);

        foreach (var (sql, heading) in new[]
        {
            ("HELP SET BATCH_SIZE;", "SET BATCH_SIZE"),
            ("HELP CREATE SSH KEY PAIR;", "SSH KEY PAIR"),
            ("HELP CREATE PGP KEY PAIR;", "PGP KEY PAIR"),
            ("HELP SET SET_CUBE_LIMIT;", "MAX_GROUPING_SETS"),
            ("HELP SET MAX_GROUPING_SETS;", "MAX_GROUPING_SETS")
        })
        {
            logger.Lines.Clear();
            var parsed = TestHelpers.Parse(sql);
            Assert.Empty(parsed.Diagnostics);
            await handler.Execute(Assert.IsType<HelpStatement>(Assert.Single(parsed.Statements)), context);
            Assert.Contains(heading, string.Join("\n", logger.Lines), StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task Help_UnscopedPrefix_DateReturnsGroupedSortedDeduplicatedCandidates()
    {
        var (handler, logger, context) = CreateHelpHarness();

        await handler.Execute(new HelpStatement("DATE", null), context);
        var output = string.Join("\n", logger.Lines);

        Assert.Contains("Multiple HELP topics match 'DATE'", output, StringComparison.Ordinal);
        Assert.Contains("FUNCTION:", output, StringComparison.Ordinal);
        Assert.Contains("HELP FUNCTION DATEADD", output, StringComparison.Ordinal);
        Assert.Contains("HELP FUNCTION DATEDIFF", output, StringComparison.Ordinal);
        Assert.Contains("SET:", output, StringComparison.Ordinal);
        Assert.Contains("HELP SET DATEFORMAT", output, StringComparison.Ordinal);

        // No duplicate DATEADD entry despite existing in both LanguageHelpRegistry and FunctionRegistry.
        var dateAddCount = logger.Lines.Count(l => l.Contains("HELP FUNCTION DATEADD", StringComparison.Ordinal));
        Assert.Equal(1, dateAddCount);
    }

    [Fact]
    public async Task Help_ScopedPrefix_SingleMatchResolvesDirectly()
    {
        var (handler, logger, context) = CreateHelpHarness();

        await handler.Execute(new HelpStatement("SET", "BATCHS"), context);
        var output = string.Join("\n", logger.Lines);

        Assert.Contains("HELP: SET BATCHSIZE", output, StringComparison.Ordinal);
        Assert.Contains("SET BATCH_SIZE =", output, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Help_LargePrefixMatch_CapsListAndReportsTotalCount()
    {
        var (handler, logger, context) = CreateHelpHarness();

        await handler.Execute(new HelpStatement("S", null), context);
        var output = string.Join("\n", logger.Lines);

        Assert.Contains("Multiple HELP topics match 'S'", output, StringComparison.Ordinal);
        Assert.Contains("more match(es) not shown", output, StringComparison.Ordinal);

        var commandLines = logger.Lines.Count(l => l.Contains(" -> HELP ", StringComparison.Ordinal));
        Assert.Equal(HelpStatementHandler.MaxCandidateListItems, commandLines);
    }

    // ── 2. Markdown-first resolution, runtime enrichment, and registry fallback ──

    [Fact]
    public async Task Help_FunctionAndConnector_PreferMarkdownAndFallbackToRegistry()
    {
        var (handler, logger, context) = CreateHelpHarness();

        // Markdown-first for DATEADD (rich Markdown, not only 1-line summary)
        await handler.Execute(new HelpStatement("FUNCTION", "DATEADD"), context);
        var fnMd = string.Join("\n", logger.Lines);
        Assert.Contains("# DATEADD", fnMd, StringComparison.Ordinal);
        Assert.Contains("## Syntax", fnMd, StringComparison.Ordinal);

        // Fallback to runtime registry for function without Markdown
        logger.Lines.Clear();
        await handler.Execute(new HelpStatement("FUNCTION", "CUSTOM_ONLY_FN"), context);
        var fnFallback = string.Join("\n", logger.Lines);
        Assert.Contains("Runtime-only fallback description.", fnFallback, StringComparison.Ordinal);

        // Markdown-first + runtime options for SNOWFLAKE connector
        logger.Lines.Clear();
        await handler.Execute(new HelpStatement("CONNECTION", "SNOWFLAKE"), context);
        var connMd = string.Join("\n", logger.Lines);
        Assert.Contains("# SNOWFLAKE", connMd, StringComparison.Ordinal);
        Assert.Contains("Supported Runtime Options:", connMd, StringComparison.Ordinal);
        Assert.Contains("TIMEOUT_SECONDS", connMd, StringComparison.Ordinal);

        // Fallback to connector.GetHelp() + options for runtime-only connector
        logger.Lines.Clear();
        await handler.Execute(new HelpStatement("CONNECTION", "CUSTOM_ONLY_CONN"), context);
        var connFallback = string.Join("\n", logger.Lines);
        Assert.Contains("Runtime-only connector.", connFallback, StringComparison.Ordinal);
        // Runtime-registry prose is not embedded documentation, so it gets full redaction:
        // the label stays but the first token after it is masked.
        Assert.Contains("PASSWORD:", connFallback, StringComparison.Ordinal);
        Assert.DoesNotContain("PASSWORD: Password", connFallback, StringComparison.Ordinal);
        Assert.Contains("Supported Runtime Options:", connFallback, StringComparison.Ordinal);
    }

    // ── 3. Secure HELP rendering vs credential redaction ──

    [Fact]
    public void SecureHelpRendering_PreservesStaticOptionDocsWhileRedactingRuntimeSecrets()
    {
        const string runtimeSecret = "S3cr3t-Live-Passphrase-9912";
        SecretRedactor.RegisterRuntimeSecret(runtimeSecret);

        // 1. Provenance-verified embedded documentation keeps credential-shaped example text readable.
        var embedded = FindEmbeddedTextThatOrdinaryRedactionAlters();
        var trusted = TrustedDocumentation.TryCreate(embedded);
        Assert.NotNull(trusted);

        var engineCaptured = new List<string>();
        var engineLogger = new EngineLogger("HelpTest") { SuppressConsole = true };
        engineLogger.OnMessage += (msg, _, _) => engineCaptured.Add(msg);
        engineLogger.WriteStaticDocumentation(trusted!);
        Assert.Contains(embedded.Split('\n')[0].TrimEnd('\r'), engineCaptured[0], StringComparison.Ordinal);

        // 2. Same EngineLogger still redacts actual credentials on WriteLine / Error
        engineCaptured.Clear();
        engineLogger.WriteLine("Connecting with PASSWORD='my-real-password'; PRIVATE_KEY_PASSPHRASE='my-real-passphrase'");
        Assert.DoesNotContain("my-real-password", engineCaptured[0], StringComparison.Ordinal);
        Assert.DoesNotContain("my-real-passphrase", engineCaptured[0], StringComparison.Ordinal);
        Assert.Contains("PASSWORD='********'", engineCaptured[0], StringComparison.Ordinal);

        // 3. LoggerService behaves the same for trusted docs
        var serviceCaptured = new List<string>();
        var loggerService = new LoggerService { SuppressConsole = true };
        loggerService.OnMessage += (msg, _, _) => serviceCaptured.Add(msg);
        loggerService.WriteStaticDocumentation(trusted!);
        Assert.Contains(embedded.Split('\n')[0].TrimEnd('\r'), serviceCaptured[0], StringComparison.Ordinal);

        // 4. Ordinary WriteLine on LoggerService still redacts JSON/key-value credentials
        serviceCaptured.Clear();
        ((ILogger)loggerService).WriteLine("{\"PASSWORD\": \"top-secret-123\", \"PRIVATE_KEY_PASSPHRASE\": \"key-pass-456\"}");
        Assert.DoesNotContain("top-secret-123", serviceCaptured[0], StringComparison.Ordinal);
        Assert.DoesNotContain("key-pass-456", serviceCaptured[0], StringComparison.Ordinal);
    }

    internal static string FindEmbeddedTextThatOrdinaryRedactionAlters()
    {
        var registry = new LanguageHelpRegistry();
        foreach (var top in registry.GetTopics())
        {
            var candidates = new List<string?> { registry.GetTopLevelHelp(top) };
            candidates.AddRange(registry.GetSubTopics(top).Select(sub => registry.GetHelp(top, sub)));
            foreach (var text in candidates)
                if (!string.IsNullOrEmpty(text) && SecretRedactor.Redact(text) != text)
                    return text;
        }
        throw new InvalidOperationException("No embedded help page is altered by ordinary redaction.");
    }
    // ── 4. Shared declaration index & cross-surface Markdown-first hover ──

    [Fact]
    public void SharedDeclarationIndex_ResolvesVariablesAndIsolatesDocuments()
    {
        var registry = new LanguageHelpRegistry();
        var functions = new FunctionRegistry();
        functions.Register("DATEADD", (_, _) => (object?)null);
        functions.RegisterHelp("DATEADD", "DATEADD(datepart, number, date): short summary.");

        var hoverService = new LanguageHoverService(registry, functions);

        const string scriptA = """
            DECLARE @Minimum DECIMAL = 100.00;
            SELECT @Minimum AS floor_val;
            """;
        const string scriptB = """
            DECLARE @Other INT = 42;
            SELECT @Minimum AS missing_val;
            """;

        // Markdown-first for DATEADD
        var (dateAddMd, dateAddKind) = hoverService.Lookup("DATEADD", scriptA);
        Assert.Equal("function", dateAddKind);
        Assert.NotNull(dateAddMd);
        Assert.Contains("#### DATEADD", dateAddMd!, StringComparison.Ordinal);
        Assert.Contains("##### Syntax", dateAddMd!, StringComparison.Ordinal);

        // Variable declaration resolved in scriptA
        var (varMd, varKind) = hoverService.Lookup("@Minimum", scriptA);
        Assert.Equal("declaration", varKind);
        Assert.NotNull(varMd);
        Assert.Contains("`@Minimum`", varMd!, StringComparison.Ordinal);
        Assert.Contains("**Line**: 1", varMd!, StringComparison.Ordinal);

        // Isolation: scriptB does NOT see @Minimum from scriptA
        var (isolatedMd, isolatedKind) = hoverService.Lookup("@Minimum", scriptB);
        Assert.Null(isolatedMd);
        Assert.Null(isolatedKind);

        // WorkstationHelpService uses the same shared path
        var wsHelp = new WorkstationHelpService(registry, functions);
        var wsResp = wsHelp.GetHover(new HoverRequest("@Minimum", scriptA, 1, 7, "docA.etlsql"));
        Assert.Equal("declaration", wsResp.Kind);
        Assert.Contains("`@Minimum`", wsResp.Markdown!, StringComparison.Ordinal);

        // TUI InfoAtCursor uses the same Markdown-first resolver
        var tuiHelp = InfoAtCursor.BuildHelp("SELECT DATEADD(DAY, 1, NOW());", 10, functions, registry, out var tuiTitle);
        Assert.Equal("DATEADD", tuiTitle);
        Assert.NotNull(tuiHelp);
        Assert.Contains("## Syntax", tuiHelp!, StringComparison.Ordinal);
    }
}
