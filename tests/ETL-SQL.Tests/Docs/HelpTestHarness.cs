using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Functions;
using ETL_SQL.Core.Metadata;
using ETL_SQL.Core.Parser;
using ETL_SQL.Data;
using ETL_SQL.Engine.Functions;
using ETL_SQL.Engine.Handlers;

namespace ETL_SQL.Tests.Docs;

/// <summary>Shared fixtures for HELP resolution and trust-boundary tests. Synthetic data only.</summary>
internal static class HelpTestHarness
{
    /// <summary>Records what the handler emitted and through which path.</summary>
    internal sealed class RecordingLogger : ILogger
    {
        /// <summary>Everything emitted, in order, after the path's own redaction.</summary>
        public List<string> Lines { get; } = [];
        /// <summary>Texts emitted through the provenance-verified static path.</summary>
        public List<string> StaticTexts { get; } = [];
        public string Output => string.Join("\n", Lines);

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
            OnMessage?.Invoke(safe, SessionId, ConsoleColor.White);
        }

        public void WriteStaticDocumentation(TrustedDocumentation content, ConsoleColor color = ConsoleColor.White)
        {
            var safe = SecretRedactor.RedactRuntimeSecrets(content.Text) ?? string.Empty;
            Lines.Add(safe);
            StaticTexts.Add(content.Text);
            OnMessage?.Invoke(safe, SessionId, color);
        }
    }

    internal sealed class StubConnector(string name, string help, Dictionary<string, string[]>? options = null) : IConnector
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

    internal sealed class StubConnectorRegistry : IConnectorRegistry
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

    internal sealed class HelpContext(
        ETL_SQL.Core.Interfaces.ILanguageHelpRegistry languageHelp,
        IFunctionRegistry functionRegistry) : SystemExecutionContext, IExecutionContext
    {
        public new ETL_SQL.Core.Interfaces.ILanguageHelpRegistry LanguageHelp => languageHelp;
        public new IFunctionRegistry FunctionRegistry => functionRegistry;
    }

    internal sealed record Harness(
        HelpStatementHandler Handler,
        ILogger Logger,
        IExecutionContext Context,
        LanguageHelpRegistry Docs,
        FunctionRegistry Functions,
        StubConnectorRegistry Connectors);

    internal static Harness Create(ILogger logger, SnippetLibrary? snippets = null)
    {
        var docs = new LanguageHelpRegistry();
        var functions = new FunctionRegistry();
        var connectors = new StubConnectorRegistry();
        var context = new HelpContext(docs, functions);
        return new Harness(new HelpStatementHandler(connectors, logger, snippets), logger, context, docs, functions, connectors);
    }

    /// <summary>Parses and executes one HELP statement the way a script would.</summary>
    internal static async Task RunAsync(Harness h, string helpCommand)
    {
        var text = helpCommand.TrimEnd(';') + ";";
        var script = new Parser(new Lexer(text).Tokenize(), text).Parse();
        if (script.Diagnostics.Count > 0 || script.Statements.Count != 1 || script.Statements[0] is not HelpStatement stmt)
            throw new InvalidOperationException($"'{helpCommand}' did not parse as a single HELP statement.");
        await h.Handler.Execute(stmt, h.Context);
    }

    internal static string Marker(string kind) => "review_fixture_" + kind + "_" + Guid.NewGuid().ToString("N");
}
