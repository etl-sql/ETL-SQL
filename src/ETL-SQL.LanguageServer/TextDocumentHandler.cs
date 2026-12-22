using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Analysis.Diagnostics;
using ETL_SQL.Analysis.Lineage;
using ETL_SQL.Analysis.Linting;
using ETL_SQL.Analysis.Linting.Rules;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Parser;
using ETL_SQL.Core.Services;
using ETL_SQL.Data;
using MediatR;
using Microsoft.Extensions.Logging;
using OmniSharp.Extensions.JsonRpc;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Client.Capabilities;
using OmniSharp.Extensions.LanguageServer.Protocol.Document;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using OmniSharp.Extensions.LanguageServer.Protocol.Server;
using OmniSharp.Extensions.LanguageServer.Server;
using LSPRange = OmniSharp.Extensions.LanguageServer.Protocol.Models.Range;
using SaveOptions = OmniSharp.Extensions.LanguageServer.Protocol.Server.Capabilities.SaveOptions;
using TextDocumentSelector = OmniSharp.Extensions.LanguageServer.Protocol.Models.TextDocumentSelector;
using TextDocumentSyncKind = OmniSharp.Extensions.LanguageServer.Protocol.Server.Capabilities.TextDocumentSyncKind;

namespace ETL_SQL.LSP
{
    /// <summary>
    /// Handles text document synchronization (open/change/save/close) and drives the
    /// analysis pipeline: lex → parse → metadata discovery → lineage → lint → diagnostics.
    /// Feature handlers (Hover, Definition, Completion, Formatting, SignatureHelp) are in
    /// separate provider classes that share state via <see cref="DocumentStateStore"/>.
    /// </summary>
    public class TextDocumentHandler : TextDocumentSyncHandlerBase, IOnLanguageServerStarted
    {
        private readonly ILogger<TextDocumentHandler> _logger;
        private readonly Common.ILogger _engineLogger;
        private readonly Linter _linter;
        private readonly IMetadataManager _metadata;
        private readonly DocumentStateStore _store;
        private ILanguageServerFacade? _server;

        // Fast path: lex/parse/metadata/lineage fires after a short pause while typing.
        private readonly System.Collections.Concurrent.ConcurrentDictionary<DocumentUri, CancellationTokenSource> _debouncers = new();

        // Slow path: deep lint rules fire only after a longer pause to avoid blocking
        // the LSP thread on expensive rule chains (CredentialLeak, SchemaValidation, etc.)
        // during rapid editing of large scripts.
        private readonly System.Collections.Concurrent.ConcurrentDictionary<DocumentUri, CancellationTokenSource> _lintDebouncers = new();

        // The latest fast pass per document, keyed by the text it analyzes, so the lint pass for
        // that text waits for its AST instead of linting the previous one when parsing is slow.
        private readonly System.Collections.Concurrent.ConcurrentDictionary<DocumentUri, (string Text, TaskCompletionSource Done)> _fastPasses = new();

        // The latest lint result per document and the text it was computed for. The fast pass
        // republishes it with fresh parser diagnostics for the same text instead of erasing it.
        private readonly System.Collections.Concurrent.ConcurrentDictionary<DocumentUri, (string Text, List<Diagnostic> Diagnostics)> _lintResults = new();

        // Serializes "read the other pass's result, then publish" so the two passes cannot
        // overwrite each other's published diagnostics.
        private readonly object _publishGate = new();

        /// <summary>Debounce for fast path: lex → parse → metadata → lineage → parser diagnostics.</summary>
        private const int FastDebounceMs = 300;

        /// <summary>Debounce for slow path: deep lint rules. Fires only after the user pauses typing.</summary>
        private const int LintDebounceMs = 1500;

        public TextDocumentHandler(
            ILoggerFactory loggerFactory,
            IMetadataManager metadata,
            DocumentStateStore store,
            IServiceProvider? serviceProvider = null,
            Common.ILogger? engineLogger = null)
        {
            _logger = loggerFactory.CreateLogger<TextDocumentHandler>();
            _engineLogger = engineLogger ?? Common.NullLogger.Instance;
            _metadata = metadata;
            _store = store;
            _linter = LinterFactory.CreateWithAllRules(serviceProvider);
            _logger.LogInformation("TextDocumentHandler initialized.");
        }

        public Task OnStarted(ILanguageServer server, CancellationToken cancellationToken)
        {
            _server = server;
            _logger.LogInformation("TextDocumentHandler bound to LanguageServer.");
            return Task.CompletedTask;
        }

        public Linter GetLinter() => _linter;

        public override TextDocumentAttributes GetTextDocumentAttributes(DocumentUri uri)
            => new TextDocumentAttributes(uri, "etlsql");

        public override async Task<MediatR.Unit> Handle(DidChangeTextDocumentParams request, CancellationToken cancellationToken)
        {
            var uri = request.TextDocument.Uri;
            var text = request.ContentChanges.First().Text;
            _logger.LogInformation("didChange for {Uri}. Length: {Length}", uri, text.Length);

            // Sync text immediately so that completion/hover see the fresh text.
            _store.UpdateText(uri, text);

            // ── Fast debounce (300 ms) ────────────────────────────────────────────
            // Runs: lex → parse → metadata discovery → lineage → parser diagnostics.
            // Cancelled and restarted on every keystroke.
            _ = ScheduleDebouncedAsync(_debouncers, uri, FastDebounceMs, () => RunFastPassAsync(uri, text));

            // ── Slow debounce (1 500 ms) ──────────────────────────────────────────
            // Runs: deep lint rules (CredentialLeak, SchemaValidation, AbsolutePath…).
            // Fires only after the user pauses typing for 1.5 s, preventing the
            // expensive lint chain from blocking the LSP thread during rapid edits
            // of large scripts.
            _ = ScheduleDebouncedAsync(_lintDebouncers, uri, LintDebounceMs, () => RunLintPassAsync(uri, text));

            return MediatR.Unit.Value;
        }

        private async Task RunFastPassAsync(DocumentUri uri, string text)
        {
            // Registered before parsing starts, so a lint pass that fires mid-parse finds it.
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _fastPasses[uri] = (text, done);
            try
            {
                var parserDiags = await FastAnalyzeAsync(uri, text);
                lock (_publishGate)
                {
                    var lint = _lintResults.TryGetValue(uri, out var last) && string.Equals(last.Text, text, StringComparison.Ordinal)
                        ? last.Diagnostics
                        : [];
                    PublishDiagnostics(uri, parserDiags.Concat(lint).ToList());
                }
            }
            finally
            {
                done.TrySetResult();
            }
        }

        private async Task RunLintPassAsync(DocumentUri uri, string text)
        {
            if (_fastPasses.TryGetValue(uri, out var fast) && string.Equals(fast.Text, text, StringComparison.Ordinal))
                await fast.Done.Task;

            var state = _store.GetState(uri);
            if (state?.Script == null) return;
            var lintDiags = await RunLintAsync(uri, state.Script);
            lock (_publishGate)
            {
                // A newer edit's fast pass superseded this text; its own lint pass will follow.
                if (_fastPasses.TryGetValue(uri, out var current) && !string.Equals(current.Text, text, StringComparison.Ordinal))
                    return;
                _lintResults[uri] = (text, lintDiags);
                PublishDiagnostics(uri, _store.GetParserDiagnostics(uri).Concat(lintDiags).ToList());
            }
        }

        public override async Task<MediatR.Unit> Handle(DidOpenTextDocumentParams request, CancellationToken cancellationToken)
        {
            var uri = request.TextDocument.Uri;
            if (_metadata.DebugMode) _logger.LogInformation("[DIAGNOSTIC] LSP: didOpen {Uri}", uri);

            // Notify the client that a script has been opened/focused to help sync UI state
            _server?.SendNotification("etlsql/scriptOpened", new { uri = uri.ToString() });

            // Sync text immediately so that completion/hover see the fresh text
            _store.UpdateText(uri, request.TextDocument.Text);

            await AnalyzeAsync(uri, request.TextDocument.Text);
            return MediatR.Unit.Value;
        }

        public override async Task<MediatR.Unit> Handle(DidSaveTextDocumentParams request, CancellationToken cancellationToken)
        {
            // On save, run both the fast and slow paths immediately (no debounce).
            // This gives instant lint feedback at the natural "I'm done editing" boundary.
            var uri = request.TextDocument.Uri;
            var text = _store.GetText(uri) ?? string.Empty;
            var parserDiags = await FastAnalyzeAsync(uri, text);
            var state = _store.GetState(uri);
            var lintDiags = state?.Script != null ? await RunLintAsync(uri, state.Script) : new List<Diagnostic>();
            PublishDiagnostics(uri, parserDiags.Concat(lintDiags).ToList());
            return MediatR.Unit.Value;
        }

        public override async Task<MediatR.Unit> Handle(DidCloseTextDocumentParams request, CancellationToken cancellationToken)
        {
            var uri = request.TextDocument.Uri;
            _logger.LogInformation("LSP: didClose {Uri}. Cleaning up metadata and signaling session recycle.", uri);

            foreach (var pending in new[] { _debouncers, _lintDebouncers })
            {
                if (pending.TryRemove(uri, out var cts))
                {
                    // The scheduled task owns disposal, including when a document closes.
                    try { await cts.CancelAsync(); } catch (ObjectDisposedException) { }
                }
            }

            // 1. Clear session metadata and temp tables for this document
            _metadata.ClearDocumentConnections(uri.ToString());
            _metadata.ClearTempTables(uri.ToString());

            // 2. Clear LSP state store
            _store.RemoveState(uri);
            _fastPasses.TryRemove(uri, out _);
            _lintResults.TryRemove(uri, out _);

            // 3. Notify the client that the script is closed and its session can be recycled/deleted
            _server?.SendNotification("etlsql/scriptClosed", new { uri = uri.ToString() });

            return MediatR.Unit.Value;
        }

        // ── Analysis pipeline (split into fast + slow) ───────────────────────────

        /// <summary>
        /// Fast analysis path (runs on the 300 ms debounce on every change):
        /// lex → parse → connection/temp-table discovery → lineage → store state → return parser diagnostics.
        /// Does NOT run lint rules.
        /// </summary>
        public async Task<List<Diagnostic>> FastAnalyzeAsync(DocumentUri uri, string text)
        {
            _logger.LogInformation("FastAnalyze {Uri}.", uri);
            var diagnostics = new List<Diagnostic>();
            var fileLines = text.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None);

            try
            {
                if (_metadata.DebugMode)
                    _logger.LogInformation("[DIAGNOSTIC] LSP: FastAnalyzeAsync started for {Uri}. Length: {Length}", uri, text.Length);

                var tokens = new Lexer(text).Tokenize();
                var script = new ETL_SQL.Core.Parser.Parser(tokens).Parse();

                if (_metadata.DebugMode)
                    _logger.LogInformation("[DIAGNOSTIC] LSP: Parsed {Count} statements.", script.Statements.Count);

                // Connection and temp-table discovery
                var activeConnections = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var activeTempTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var stmt in script.Statements)
                    await DiscoverMetadataRecursiveAsync(stmt, uri.ToString(), activeConnections, activeTempTables);

                _metadata.CleanUpDocumentConnectionsAndTempTables(uri.ToString(), activeConnections, activeTempTables);

                // Push connections to client sidebar
                var connections = _metadata.GetConnections(uri.ToString());
                _logger.LogInformation("Pushing {Count} connections to client for {Uri}", connections.Count, uri);
                _server?.SendNotification("etlsql/scriptConnections", new
                {
                    uri = uri.ToString(),
                    connections = connections.Select(c => new
                    {
                        name = c.Name,
                        type = c.Type,
                        connectionString = "",
                        hasConnectionString = !string.IsNullOrEmpty(c.ConnectionString),
                        isDocument = c.IsDocument
                    }).ToList()
                });

                // Push variables to client sidebar
                var scriptVariables = new List<ScriptVariableNotification>();
                var sensitiveVariables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var stmt in script.Statements)
                    DiscoverVariablesRecursive(stmt, scriptVariables, sensitiveVariables);

                _server?.SendNotification("etlsql/scriptVariables", new
                {
                    uri = uri.ToString(),
                    variables = scriptVariables.GroupBy(v => v.name).Select(g => g.First()).ToList()
                });

                // Lineage analysis — store result in DocumentStateStore
                var tracker = new LineageTracker(_engineLogger);
                var analyzer = new LineageAnalyzer(tracker);
                analyzer.Analyze(script);
                _store.SetState(uri, text, script, analyzer.Tracker);
                _logger.LogInformation("FastAnalyze complete for {Uri}. Lineage entries: {Count}", uri, analyzer.Tracker.GetFullLineage().Count());

                // Parser-level diagnostics only (syntax errors, undeclared references detected by the parser)
                var parserDiags = AnalysisDiagnosticBuilder
                    .FromParserDiagnostics(script.Diagnostics, fileLines)
                    .Select(ToLspDiagnostic)
                    .ToList();

                // Cache so the lint pass can append to them without re-running parse
                _store.SetParserDiagnostics(uri, parserDiags);
                diagnostics.AddRange(parserDiags);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in FastAnalyzeAsync for {Uri}", uri);
                diagnostics.Add(ToLspDiagnostic(AnalysisDiagnosticBuilder.FromException(ex, fileLines)));
            }

            return diagnostics;
        }

        /// <summary>
        /// Slow lint path (runs on the 1 500 ms debounce after the user pauses typing):
        /// applies all deep lint rules against the already-parsed script stored in the state store.
        /// </summary>
        private async Task<List<Diagnostic>> RunLintAsync(DocumentUri uri, Script script)
        {
            _logger.LogInformation("RunLint {Uri}.", uri);
            var text = _store.GetText(uri) ?? string.Empty;
            var fileLines = text.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None);
            try
            {
                var lintContext = new DefaultLintContext
                {
                    Metadata = new LanguageServerMetadataProvider(_metadata, uri.ToString()),
                    DocumentUri = uri.ToString()
                };
                var lintResults = await _linter.AnalyzeAsync(script, lintContext);
                return AnalysisDiagnosticBuilder
                    .FromLintResults(lintResults, fileLines)
                    .Select(ToLspDiagnostic)
                    .ToList();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in RunLintAsync for {Uri}", uri);
                return new List<Diagnostic> { ToLspDiagnostic(AnalysisDiagnosticBuilder.FromException(ex, fileLines)) };
            }
        }

        /// <summary>
        /// Full combined analysis (fast + lint): used by didOpen and didSave where
        /// immediate complete feedback is appropriate.
        /// </summary>
        public async Task AnalyzeAsync(DocumentUri uri, string text)
        {
            var parserDiags = await FastAnalyzeAsync(uri, text);
            var state = _store.GetState(uri);
            var lintDiags = state?.Script != null ? await RunLintAsync(uri, state.Script) : new List<Diagnostic>();
            PublishDiagnostics(uri, parserDiags.Concat(lintDiags).ToList());
        }

        private void PublishDiagnostics(DocumentUri uri, IEnumerable<Diagnostic> diagnostics)
        {
            var list = diagnostics.ToList();
            _server?.TextDocument.PublishDiagnostics(new PublishDiagnosticsParams
            {
                Uri = uri,
                Diagnostics = list
            });
            _logger.LogDebug("Published {Count} diagnostics for {Uri}", list.Count, uri);
        }

        /// <summary>
        /// Schedules a debounced async action using the given dictionary as the token store.
        /// Any in-flight task for the same URI is cancelled before the new delay starts.
        /// </summary>
        private Task ScheduleDebouncedAsync(
            System.Collections.Concurrent.ConcurrentDictionary<DocumentUri, CancellationTokenSource> debouncers,
            DocumentUri uri,
            int delayMs,
            Func<Task> action)
        {
            var newCts = new CancellationTokenSource();
            // Read once, before anything can dispose the source.
            var token = newCts.Token;
            debouncers.AddOrUpdate(uri, newCts, (_, existing) =>
            {
                // The replacer only cancels. Each source is disposed by the task that owns it, in
                // its finally below; a second disposer here raced that task's use of the token.
                try { existing.Cancel(); } catch (ObjectDisposedException) { }
                return newCts;
            });

            return Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(delayMs, token);
                    if (!token.IsCancellationRequested)
                        await action();
                }
                catch (TaskCanceledException) { /* debounced */ }
                catch (OperationCanceledException) { /* debounced */ }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Debounced document analysis failed for {Uri}", uri);
                }
                finally
                {
                    debouncers.TryRemove(KeyValuePair.Create(uri, newCts));
                    newCts.Dispose();
                }
            }, CancellationToken.None);
        }

        private static Diagnostic ToLspDiagnostic(AnalysisDiagnostic diagnostic)
        {
            var severity = diagnostic.Severity switch
            {
                ETL_SQL.Core.Common.DiagnosticSeverity.Error => DiagnosticSeverity.Error,
                ETL_SQL.Core.Common.DiagnosticSeverity.Warning => DiagnosticSeverity.Warning,
                ETL_SQL.Core.Common.DiagnosticSeverity.Hint => DiagnosticSeverity.Hint,
                _ => DiagnosticSeverity.Information
            };

            if (diagnostic.Code is not null)
            {
                return new Diagnostic
                {
                    Range = new LSPRange(diagnostic.StartLine, diagnostic.StartColumn, diagnostic.EndLine, diagnostic.EndColumn),
                    Severity = severity,
                    Message = diagnostic.Message,
                    Code = diagnostic.Code,
                    Source = diagnostic.Source
                };
            }

            return new Diagnostic
            {
                Range = new LSPRange(diagnostic.StartLine, diagnostic.StartColumn, diagnostic.EndLine, diagnostic.EndColumn),
                Severity = severity,
                Message = diagnostic.Message,
                Source = diagnostic.Source
            };
        }

        /// <summary>
        /// Renders a <c>CREATE CONNECTION</c> option bag into the connection string the connector
        /// expects, mirroring what <c>CreateConnectionStatementHandler</c> does at runtime. Static
        /// analysis cannot evaluate expressions, so only literal option values are used — an option
        /// built from a variable is skipped rather than guessed at, and the connection simply stays
        /// as well-described as the script text allows.
        /// </summary>
        private string BuildConnectionStringFromOptions(string? connectionType, Dictionary<string, Expression> options)
        {
            if (string.IsNullOrEmpty(connectionType)) return "";

            var literals = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, expression) in options)
            {
                var value = expression switch
                {
                    LiteralExpression lit => lit.Value?.ToString(),
                    IdentifierExpression id => id.Name,
                    _ => null
                };
                if (value != null) literals[key] = value;
            }

            if (literals.Count == 0) return "";

            try
            {
                return ETL_SQL.Connectors.ConnectionStringBuilder.Build(connectionType, literals);
            }
            catch (Exception ex)
            {
                // An unknown provider or a malformed option bag is a script-authoring problem that
                // the linter reports; metadata just degrades to "no schema for this connection".
                _logger.LogDebug(ex, "Could not build a connection string for {Type} from its options.", connectionType);
                return "";
            }
        }

        private async Task DiscoverMetadataRecursiveAsync(Statement stmt, string uri, HashSet<string> activeConnections, HashSet<string> activeTempTables)
        {
            if (_metadata.DebugMode)
                _logger.LogInformation("[DIAGNOSTIC] LSP: Discovering {Type}", stmt.GetType().Name);

            if (stmt is CreateConnectionStatement ccs)
            {
                var connStr = ccs.TargetExpression?.ToSql() ?? "";
                connStr = connStr.Trim('\'', '\"', '(', ')', ' ');

                // The option-bag form — FLATFILE(PATH='...', DELIMITER=',', HEADER=TRUE) — carries no
                // target expression, so reading only TargetExpression left the connection string
                // empty and the file was never opened: the Metadata Explorer showed the table with
                // no columns under it. Build the string from the options the way the engine does.
                if (string.IsNullOrEmpty(connStr) && ccs.Options is { Count: > 0 })
                    connStr = BuildConnectionStringFromOptions(ccs.ConnectionType, ccs.Options);

                _metadata.RegisterDocumentConnection(uri, ccs.ConnectionName, ccs.ConnectionType ?? "UNKNOWN", connStr);
                activeConnections.Add(ccs.ConnectionName);
            }
            else if (stmt is CreateTableStatement cts)
            {
                var tableName = cts.TargetTable.TableName;
                if (tableName.StartsWith("#"))
                {
                    _metadata.RegisterTempTable(uri, tableName, cts.Columns.Select(c => c.ColumnName).ToList());
                    activeTempTables.Add(tableName);
                }
            }
            else if (stmt is SelectStatement ss && ss.IntoTable != null)
            {
                var tableName = ss.IntoTable.TableName;
                if (tableName.StartsWith("#"))
                {
                    var columns = new List<string>();
                    var hasStar = ss.Columns.Any(c => c.Expression is IdentifierExpression id && id.Name == "*");
                    if (hasStar && ss.FromTable != null)
                    {
                        var conn = ss.FromTable.ConnectionName ?? _metadata.GetConnections(uri).FirstOrDefault(c => c.IsDocument)?.Name ?? "DEFAULT";
                        var sourceCols = await _metadata.GetColumnsAsync(conn, ss.FromTable.TableName, uri);
                        columns.AddRange(sourceCols);
                    }
                    else
                    {
                        columns.AddRange(ss.Columns.Select(c => c.Alias ?? c.Expression.ToSql().Split('.').Last().Trim('[', ']', '"', '\'')));
                    }
                    _metadata.RegisterTempTable(uri, tableName, columns.Distinct().ToList());
                    activeTempTables.Add(tableName);
                }
            }
            else if (stmt is TransformStatement tr && tr.TargetTable.TableName.StartsWith("#"))
            {
                var tableName = tr.TargetTable.TableName;
                var sourceTable = tr.SourceTable ?? tr.TargetTable;
                var conn = sourceTable.ConnectionName
                    ?? (sourceTable.TableName.StartsWith("#") ? "TEMP" : _metadata.GetConnections(uri).FirstOrDefault(c => c.IsDocument)?.Name)
                    ?? "DEFAULT";
                var sourceCols = (await _metadata.GetColumnDetailsAsync(conn, sourceTable.TableName, uri)).ToList();
                var projected = TransformSchemaProjection.ProjectColumns(tr, sourceCols).ToList();
                _metadata.RegisterTempTable(uri, tableName, projected);
                activeTempTables.Add(tableName);

                if (TransformSchemaProjection.TryGetRejectIntoTable(tr, out var rejectTable) &&
                    rejectTable.StartsWith("#"))
                {
                    _metadata.RegisterTempTable(uri, rejectTable, sourceCols);
                    activeTempTables.Add(rejectTable);
                }
            }
            else if (stmt is DockerStatement ds)
            {
                // Register Docker alias as a connection so the linter recognizes it
                if (!string.IsNullOrEmpty(ds.Alias))
                {
                    _metadata.RegisterDocumentConnection(uri, ds.Alias, "DOCKER", ds.ImageName.ToSql());
                    activeConnections.Add(ds.Alias);
                }
            }
            else if (stmt is ExecuteRemoteBlockStatement erbs)
                await DiscoverMetadataRecursiveAsync(erbs.Body, uri, activeConnections, activeTempTables);
            else if (stmt is ExecutePushdownStatement or ExecStatement or ExecuteStatement)
            {
                // For pushdown, if 'INTO' is used, we should register it at least as a 'known' table
                foreach (var target in stmt.NativeDestinations().Where(t => t.TableName.StartsWith('#')))
                {
                    // We don't know the columns easily without parsing the SQLText (which is native),
                    // but we can register it with no columns to avoid "Table not found" errors.
                    _metadata.RegisterTempTable(uri, target.TableName, new List<string>());
                    activeTempTables.Add(target.TableName);
                }
            }
            else if (stmt is BlockStatement block)
                foreach (var s in block.Statements) await DiscoverMetadataRecursiveAsync(s, uri, activeConnections, activeTempTables);
            else if (stmt is IfStatement ifStmt)
            {
                await DiscoverMetadataRecursiveAsync(ifStmt.IfBody, uri, activeConnections, activeTempTables);
                if (ifStmt.ElseIfClauses != null)
                    foreach (var ei in ifStmt.ElseIfClauses) await DiscoverMetadataRecursiveAsync(ei.Body, uri, activeConnections, activeTempTables);
                if (ifStmt.ElseBody != null) await DiscoverMetadataRecursiveAsync(ifStmt.ElseBody, uri, activeConnections, activeTempTables);
            }
            else if (stmt is WhileStatement w) await DiscoverMetadataRecursiveAsync(w.Body, uri, activeConnections, activeTempTables);
            else if (stmt is ForStatement f) await DiscoverMetadataRecursiveAsync(f.Body, uri, activeConnections, activeTempTables);
            else if (stmt is ForeachStatement fe) await DiscoverMetadataRecursiveAsync(fe.Body, uri, activeConnections, activeTempTables);
            else if (stmt is TryCatchStatement tc)
            {
                await DiscoverMetadataRecursiveAsync(tc.TryBody, uri, activeConnections, activeTempTables);
                await DiscoverMetadataRecursiveAsync(tc.CatchBody, uri, activeConnections, activeTempTables);
            }
        }

        protected override TextDocumentSyncRegistrationOptions CreateRegistrationOptions(TextSynchronizationCapability capability, ClientCapabilities clientCapabilities)
            => new TextDocumentSyncRegistrationOptions
            {
                DocumentSelector = TextDocumentSelector.ForLanguage("etlsql", "rptsql"),
                Change = TextDocumentSyncKind.Full,
                Save = new SaveOptions { IncludeText = true }
            };

        private static bool IsSensitiveVariableName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;
            return name.Contains("password", StringComparison.OrdinalIgnoreCase)
                || name.Contains("passwd", StringComparison.OrdinalIgnoreCase)
                || name.Contains("pwd", StringComparison.OrdinalIgnoreCase)
                || name.Contains("secret", StringComparison.OrdinalIgnoreCase)
                || name.Contains("token", StringComparison.OrdinalIgnoreCase)
                || name.Contains("apiKey", StringComparison.OrdinalIgnoreCase)
                || name.Contains("apikey", StringComparison.OrdinalIgnoreCase)
                || name.Contains("credential", StringComparison.OrdinalIgnoreCase)
                || name.Contains("privateKey", StringComparison.OrdinalIgnoreCase)
                || name.Contains("private_key", StringComparison.OrdinalIgnoreCase);
        }

        private static string RootVariableName(string name)
        {
            var dot = name.IndexOf('.');
            return dot >= 0 ? name[..dot] : name;
        }

        private sealed record ScriptVariableNotification(string name, string typeName, string? value);

        private void DiscoverVariablesRecursive(Statement? stmt, List<ScriptVariableNotification> vars, HashSet<string> sensitiveVariables)
        {
            if (stmt == null) return;

            if (stmt is DeclareStatement dec)
            {
                var isSensitive = dec.IsSensitive
                    || dec.IsSecret
                    || string.Equals(dec.DataType, "SECRET", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(dec.DataType, "SENSITIVE", StringComparison.OrdinalIgnoreCase)
                    || IsSensitiveVariableName(dec.VariableName);
                if (isSensitive)
                    sensitiveVariables.Add(dec.VariableName);
                vars.Add(new ScriptVariableNotification(
                    dec.VariableName,
                    dec.DataType ?? "scalar",
                    isSensitive && dec.InitialValue is not null ? "(secret)" : dec.InitialValue?.ToSql()));
            }
            else if (stmt is SetVariableStatement set)
            {
                var variableName = set.VariableName;
                var rootName = RootVariableName(variableName);
                var isSensitive = sensitiveVariables.Contains(rootName)
                    || sensitiveVariables.Contains(variableName)
                    || IsSensitiveVariableName(rootName)
                    || IsSensitiveVariableName(variableName);
                vars.Add(new ScriptVariableNotification(
                    variableName,
                    "unknown",
                    isSensitive ? "(secret)" : set.Value?.ToSql()));
            }
            else if (stmt is ForStatement f)
            {
                vars.Add(new ScriptVariableNotification(f.VariableName, "INT", "loop"));
                DiscoverVariablesRecursive(f.Body, vars, sensitiveVariables);
            }
            else if (stmt is ForeachStatement fe)
            {
                vars.Add(new ScriptVariableNotification(fe.VariableName, "item", "loop"));
                DiscoverVariablesRecursive(fe.Body, vars, sensitiveVariables);
            }
            else if (stmt is BlockStatement block)
                foreach (var s in block.Statements) DiscoverVariablesRecursive(s, vars, sensitiveVariables);
            else if (stmt is IfStatement ifStmt)
            {
                DiscoverVariablesRecursive(ifStmt.IfBody, vars, sensitiveVariables);
                if (ifStmt.ElseIfClauses != null)
                    foreach (var ei in ifStmt.ElseIfClauses) DiscoverVariablesRecursive(ei.Body, vars, sensitiveVariables);
                if (ifStmt.ElseBody != null) DiscoverVariablesRecursive(ifStmt.ElseBody, vars, sensitiveVariables);
            }
            else if (stmt is WhileStatement w) DiscoverVariablesRecursive(w.Body, vars, sensitiveVariables);
            else if (stmt is TryCatchStatement tc)
            {
                DiscoverVariablesRecursive(tc.TryBody, vars, sensitiveVariables);
                DiscoverVariablesRecursive(tc.CatchBody, vars, sensitiveVariables);
            }
        }
    }
}
