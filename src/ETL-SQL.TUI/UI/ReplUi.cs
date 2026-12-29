using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using ETL_SQL.Core;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Parser;
using ETL_SQL.Data;
using Microsoft.Extensions.DependencyInjection;

namespace ETL_SQL.TUI.UI
{
    /// <summary>
    /// A JSON-based REPL for background execution, used by IDE extensions to maintain state.
    /// Reads JSON commands from stdin; writes JSON events to stdout.
    /// Stderr is reserved for raw diagnostic lines (non-JSON) visible in the IDE output channel.
    ///
    /// Protocol:
    ///   stdin  ← { "action": "run",  "script": "..." }
    ///   stdin  ← { "action": "exit" }
    ///   stdout → { "type": "status",  "status": "ready" }
    ///   stdout → { "type": "message", "level": "info|warning|error", "text": "..." }
    ///   stdout → { "type": "results", "columns": [...], "rows": [{col: val, ...}, ...] }
    ///   stdout → { "type": "done",    "exitCode": 0|1 }
    /// </summary>
    public class ReplUi
    {
        private readonly CliContext _ctx;
        private Evaluator? _evaluator;
        private ETL_SQL.Data.DataTable? _lastResult;
        private CancellationTokenSource? _currentCts;
        private readonly object _execLock = new();

        private readonly IServiceProvider _serviceProvider;
        private readonly JsonSerializerOptions _deserializeOptions =
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true };

        public ReplUi(CliContext ctx, IServiceProvider serviceProvider)
        {
            _ctx = ctx;
            _serviceProvider = serviceProvider;
        }

        public async Task RunAsync()
        {
            try
            {
                // Set up the persistent evaluator
                _evaluator = _serviceProvider.GetRequiredService<Evaluator>();
                _evaluator.BatchSize = _ctx.BatchSize;
                _evaluator.IsVerbose = _ctx.IsVerbose;
                _evaluator.RedirectOutput = true;
                _evaluator.SessionId = _ctx.SessionId;
                _evaluator.MasterPassword = _ctx.Password;
                _evaluator.DisplayExecuteTree = true;
                _evaluator.Telemetry.IsProfiling = true;

                // Inject CLI variables as input parameters
                foreach (var v in _ctx.Variables)
                {
                    _evaluator.DeclareVariable(v.Key, v.Value, new VariableMetadata { IsInput = true, IsDeclared = false });
                }

                // Route engine log messages to the IDE as JSON on stdout.
                // We subscribe to the DI-injected ILogger which handles all modernized handlers.
                var logger = _serviceProvider.GetRequiredService<ETL_SQL.Common.ILogger>();
                logger.SuppressConsole = true; // Stop raw stdout writes to prevent blocking and double-output in IDE
                logger.OnMessage += (msg, sid, color) =>
                {
                    if (sid != null && sid != _ctx.SessionId) return;

                    var level = color == ConsoleColor.Red ? "error"
                              : color == ConsoleColor.Yellow ? "warning"
                              : "info";
                    WriteJson(new { type = "message", level, text = msg });
                };

                _evaluator.OnVisualCreated = (stmt) =>
                {
                    WriteJson(new { type = "visual", data = stmt });
                };

                // Signal ready — the IDE will now send run commands on stdin.
                WriteJson(new
                {
                    type = "status",
                    status = "ready",
                    buildId = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "dev",
                    pid = System.Diagnostics.Process.GetCurrentProcess().Id
                });

                // stdin is read on its own task so "ping" and "cancel" are answered while a script
                // runs. Every other command (run, rollback, export, exit) is queued and handled in
                // arrival order, so a piped "run … exit" still finishes the run before exiting.
                var queue = System.Threading.Channels.Channel.CreateUnbounded<ReplCommand>(
                    new System.Threading.Channels.UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
                var reader = Task.Run(() => ReadCommands(queue.Writer));

                await foreach (var cmd in queue.Reader.ReadAllAsync())
                {
                    try
                    {
                        if (cmd.Action == "exit") break;
                        await HandleQueuedCommand(cmd);
                    }
                    catch (Exception ex)
                    {
                        WriteJson(new { type = "message", level = "error", text = ex.Message });
                    }
                }
                // The reader stops after "exit" or EOF; it may still be blocked on a real console.
                if (reader.IsCompleted) await reader;
            }
            catch (Exception ex)
            {
                WriteJson(new { type = "message", level = "error", text = $"REPL Startup Error: {ex.Message}" });
                Console.Error.WriteLine($"FATAL: REPL failed to start. {ex}");
                Console.Error.Flush();
            }
        }

        /// <summary>Reads stdin, answering out-of-band commands at once and queueing the rest.</summary>
        private void ReadCommands(System.Threading.Channels.ChannelWriter<ReplCommand> queue)
        {
            try
            {
                while (true)
                {
                    var line = Console.In.ReadLine();
                    if (line == null) break;
                    if (string.IsNullOrWhiteSpace(line)) continue;

                    ReplCommand? cmd;
                    try
                    {
                        cmd = JsonSerializer.Deserialize<ReplCommand>(line, _deserializeOptions);
                    }
                    catch (JsonException ex)
                    {
                        WriteJson(new { type = "message", level = "error", text = ex.Message });
                        continue;
                    }
                    if (cmd == null) continue;

                    if (cmd.Action == "ping")
                    {
                        WriteJson(new { type = "pong" });
                        continue;
                    }
                    if (cmd.Action == "cancel")
                    {
                        RequestCancel();
                        continue;
                    }

                    queue.TryWrite(cmd);
                    if (cmd.Action == "exit") break;
                }
            }
            finally
            {
                queue.TryComplete();
            }
        }

        private void RequestCancel()
        {
            lock (_execLock)
            {
                if (_currentCts != null)
                {
                    _currentCts.Cancel();
                    WriteJson(new { type = "message", level = "warning", text = "Execution cancellation requested." });
                }
                else
                {
                    WriteJson(new { type = "message", level = "info", text = "No active execution to cancel." });
                }
            }
        }

        private async Task HandleQueuedCommand(ReplCommand cmd)
        {
            if (cmd.Action == "rollback")
            {
                if (_evaluator != null)
                {
                    await _evaluator.RollbackAllTransactions();
                    WriteJson(new { type = "message", level = "warning", text = "All active transactions rolled back." });
                }
            }
            else if (cmd.Action == "run")
            {
                if (cmd.WorkspaceRoot != null)
                    _evaluator!.WorkingDirectory = cmd.WorkspaceRoot;
                if (cmd.ScriptPath != null)
                    _evaluator!.CurrentScriptPath = cmd.ScriptPath;
                if (!string.IsNullOrEmpty(cmd.MasterPassword))
                    _evaluator!.MasterPassword = cmd.MasterPassword;

                _evaluator!.InteractiveMode = cmd.InteractiveMode;

                // Published before lexing so a "cancel" that arrives at any point of the run lands.
                var cts = new CancellationTokenSource();
                lock (_execLock) _currentCts = cts;
                try
                {
                    await ExecuteScript(cmd.Script ?? "", cts.Token);
                }
                finally
                {
                    lock (_execLock) _currentCts = null;
                    cts.Dispose();
                }
            }
            else if (cmd.Action == "export")
            {
                await HandleExport(cmd);
            }
        }

        private async Task ExecuteScript(string source, CancellationToken cancellationToken)
        {
            try
            {
                _evaluator!.Telemetry.RowsProcessed = 0;
                _evaluator.Telemetry.TotalSpilledBytes = 0;
                _evaluator.Messages.Clear();

                var originalOnResultSet = _evaluator.OnResultSet;
                _evaluator.OnResultSet = (table) =>
                {
                    _lastResult = table;
                    WriteJson(new
                    {
                        type = "results",
                        isFirst = true,
                        columns = table.ColumnNames,
                        rows = table.Rows.Select(r => r.Columns)
                    });
                };

                _evaluator.OnMessage = (diag) =>
                {
                    WriteJson(new
                    {
                        type = "message",
                        level = diag.Severity.ToString().ToLower(),
                        text = diag.Message,
                        line = diag.Line,
                        column = diag.Column
                    });
                };

                var lexTime = Stopwatch.StartNew();
                var lexer = new Lexer(source);
                var tokens = lexer.Tokenize();
                lexTime.Stop();

                var parseTime = Stopwatch.StartNew();
                var parser = new Parser(tokens, source);
                var script = parser.Parse();
                parseTime.Stop();

                if (script.Diagnostics.Count > 0)
                {
                    foreach (var diag in script.Diagnostics)
                    {
                        WriteJson(new
                        {
                            type = "message",
                            level = diag.Severity.ToString().ToLower(),
                            text = $"({diag.Line},{diag.Column}): {diag.Message}"
                        });
                    }
                    if (script.Diagnostics.Exists(d => d.Severity == ETL_SQL.Core.Common.DiagnosticSeverity.Error))
                    {
                        WriteJson(new { type = "done", exitCode = 1 });
                        return;
                    }
                }

                // Initialize telemetry timing
                var execTime = Stopwatch.StartNew();

                using var treeCts = new CancellationTokenSource();

                // Start heartbeat for real-time graphical progress (10Hz)
                var tree = _evaluator.Telemetry.ExecutionTree;
                var heartbeatTask = Task.Run(async () =>
                {
                    while (!treeCts.Token.IsCancellationRequested)
                    {
                        try
                        {
                            WriteJson(new { type = "progress", data = tree.ToSnapshot() });
                            await Task.Delay(100, treeCts.Token);
                        }
                        catch (TaskCanceledException) { break; }
                        catch (Exception ex)
                        {
                            Console.Error.WriteLine($"[HEARTBEAT_ERROR] {ex.Message}");
                        }
                    }
                });

                try
                {
                    await _evaluator.Evaluate(script, cancellationToken);
                }
                finally
                {
                    treeCts.Cancel();
                    await heartbeatTask;
                    var elapsed = execTime.ElapsedMilliseconds;
                    _evaluator.Telemetry.LastExecutionTimeMs = elapsed;
                    _evaluator.LastLexTimeMs = lexTime.ElapsedMilliseconds;
                    _evaluator.LastParseTimeMs = parseTime.ElapsedMilliseconds;
                    _evaluator.OnResultSet = originalOnResultSet;
                    _evaluator.OnMessage = null;
                }

                // Final status ensures we see the completed nodes
                WriteJson(new { type = "progress", data = tree.ToSnapshot() });

                // Emit final performance metrics for the IDE dashboard
                double memUsageMb = Math.Round((double)GC.GetTotalMemory(false) / (1024 * 1024), 2);
                double rowsPerSec = execTime.Elapsed.TotalSeconds > 0
                    ? Math.Round(_evaluator.Telemetry.RowsProcessed / execTime.Elapsed.TotalSeconds, 0)
                    : _evaluator.Telemetry.RowsProcessed;

                WriteJson(new
                {
                    type = "performance",
                    metrics = new
                    {
                        lexerMs = lexTime.ElapsedMilliseconds,
                        parserMs = parseTime.ElapsedMilliseconds,
                        executionMs = execTime.ElapsedMilliseconds,
                        memoryMb = memUsageMb,
                        rowsProcessed = _evaluator.Telemetry.RowsProcessed,
                        rowsPerSecond = rowsPerSec,
                        statements = _evaluator.Telemetry.ProfileMetrics.Select(m =>
                        {
                            string sqlClean = m.Sql?.Trim() ?? "";
                            string type = sqlClean.Length > 0 ? sqlClean.Split(' ', 2)[0].ToUpper() : "UNKNOWN";
                            return new
                            {
                                type = type,
                                count = 1,
                                totalMs = m.DurationMs
                            };
                        }).ToList()
                    }
                });

                WriteJson(new { type = "message", level = "info", text = "Finalizing execution..." });

                // Emit current variable state for the IDE Variable Explorer (User Params only)
                var userVars = BuildUserVariables(
                    _evaluator.Variables,
                    name => _evaluator.VarContext.TryGetVariableMetadata(name, out var meta) ? meta : null);
                WriteJson(new { type = "variables", data = userVars });

                // Emit cell-level lineage
                EmitCellLineage();

                WriteJson(new { type = "done", exitCode = 0 });
            }
            catch (Exception ex)
            {
                WriteJson(new { type = "message", level = "error", text = ex.Message });
                WriteJson(new { type = "done", exitCode = 1 });
            }
        }

        /// <summary>
        /// User variables for the IDE Variable Explorer. SECRET and SENSITIVE values are masked
        /// and the rest redacted before they leave the process on stdout.
        /// </summary>
        internal static List<ReplVariable> BuildUserVariables(
            IDictionary<string, object?> variables,
            Func<string, VariableMetadata?> metadataFor) =>
            variables
                .Where(kvp => kvp.Key.StartsWith('@') && !kvp.Key.StartsWith("@@", StringComparison.Ordinal))
                .Select(kvp => new ReplVariable(
                    kvp.Key,
                    ETL_SQL.Core.Common.SecretRedactor.VariableDisplayValue(kvp.Value, metadataFor(kvp.Key), "NULL"),
                    ETL_SQL.Core.Data.ProtectedValue.TypeOf(kvp.Value)?.Name ?? "Object"))
                .ToList();

        internal sealed record ReplVariable(
            [property: System.Text.Json.Serialization.JsonPropertyName("name")] string Name,
            [property: System.Text.Json.Serialization.JsonPropertyName("value")] string Value,
            [property: System.Text.Json.Serialization.JsonPropertyName("type")] string Type);

        /// <summary>
        /// Resolves an export target the way a script path resolves (workspace/script relative) and
        /// runs it through the shared filesystem policy for a write, so an export can never
        /// overwrite a script file or land in a protected location.
        /// </summary>
        internal static string AuthorizeExportPath(Evaluator evaluator, string path)
        {
            var resolved = evaluator.ResolvePath(path);
            return new ETL_SQL.Core.Governance.FileSystemPolicyAuthorizer(evaluator.SecurityService)
                .Authorize(evaluator, resolved, ETL_SQL.Core.Governance.FileSystemAccessKind.Write)
                .CanonicalPath;
        }

        private void EmitCellLineage()
        {
            if (_evaluator == null) return;
            var entries = _evaluator.LineageTracker.GetFullLineage().ToList();
            if (entries.Count == 0) return;

            // Simple mermaid graph generation
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("graph LR");
            var nodes = new HashSet<string>();

            foreach (var entry in entries)
            {
                foreach (var src in entry.SourceTables)
                {
                    string srcId = SanitizeMermaidId(src);
                    string targetId = SanitizeMermaidId(entry.TargetTable);
                    sb.AppendLine($"  {srcId} --> {targetId}");
                    nodes.Add(srcId);
                    nodes.Add(targetId);
                }
            }

            if (nodes.Count > 0)
            {
                WriteJson(new { type = "lineage", mermaid = sb.ToString() });
            }
        }

        private string SanitizeMermaidId(string id)
        {
            return id.Replace(".", "_").Replace("#", "Temp_").Replace("@", "Var_").Replace(" ", "_");
        }

        private async Task HandleExport(ReplCommand cmd)
        {
            if (_lastResult == null)
            {
                WriteJson(new { type = "message", level = "error", text = "No results available to export. Run a script first." });
                return;
            }

            if (string.IsNullOrEmpty(cmd.Path))
            {
                WriteJson(new { type = "message", level = "error", text = "Export path is required." });
                return;
            }

            try
            {
                var format = cmd.Format?.ToLowerInvariant();
                if (format is not ("csv" or "markdown" or "md" or "json"))
                {
                    WriteJson(new { type = "message", level = "error", text = $"Unsupported export format: {cmd.Format ?? "null"}" });
                    return;
                }
                var path = AuthorizeExportPath(_evaluator!, cmd.Path);
                switch (format)
                {
                    case "csv":
                        await ExportToCsv(_lastResult, path);
                        break;
                    case "markdown":
                    case "md":
                        await ExportToMarkdown(_lastResult, path);
                        break;
                    case "json":
                        await ExportToJson(_lastResult, path);
                        break;
                    default:
                        WriteJson(new { type = "message", level = "error", text = $"Unsupported export format: {cmd.Format ?? "null"}" });
                        return;
                }
                WriteJson(new { type = "message", level = "info", text = $"Successfully exported results to {path}" });
            }
            catch (Exception ex)
            {
                WriteJson(new { type = "message", level = "error", text = $"Export failed: {ex.Message}" });
            }
        }

        private async Task ExportToCsv(ETL_SQL.Data.DataTable table, string path)
        {
            using var writer = new System.IO.StreamWriter(path, false, System.Text.Encoding.UTF8);

            // Header
            await writer.WriteLineAsync(string.Join(",", table.ColumnNames.Select(EscapeCsv)));

            // Rows
            foreach (var row in table.Rows)
            {
                var values = table.ColumnNames.Select(col => EscapeCsv(row[col]?.ToString() ?? ""));
                await writer.WriteLineAsync(string.Join(",", values));
            }
        }

        private string EscapeCsv(string value)
        {
            if (string.IsNullOrEmpty(value)) return "";
            if (value.Contains(",") || value.Contains("\"") || value.Contains("\n") || value.Contains("\r"))
            {
                return $"\"{value.Replace("\"", "\"\"")}\"";
            }
            return value;
        }

        private async Task ExportToMarkdown(ETL_SQL.Data.DataTable table, string path)
            => await System.IO.File.WriteAllTextAsync(path, FormatMarkdown(table), System.Text.Encoding.UTF8);

        private async Task ExportToJson(ETL_SQL.Data.DataTable table, string path)
            => await System.IO.File.WriteAllTextAsync(path, FormatJson(table), System.Text.Encoding.UTF8);

        /// <summary>Renders a result table as a GitHub-flavoured Markdown table.</summary>
        internal static string FormatMarkdown(ETL_SQL.Data.DataTable table)
        {
            var sb = new System.Text.StringBuilder();
            sb.Append("| ").Append(string.Join(" | ", table.ColumnNames.Select(EscapeMarkdown))).AppendLine(" |");
            sb.Append("| ").Append(string.Join(" | ", table.ColumnNames.Select(_ => "---"))).AppendLine(" |");
            foreach (var row in table.Rows)
                sb.Append("| ").Append(string.Join(" | ", table.ColumnNames.Select(c => EscapeMarkdown(row[c]?.ToString() ?? "")))).AppendLine(" |");
            return sb.ToString();
        }

        // Pipes break table cells; backslash-escape them and flatten newlines so a cell stays one row.
        private static string EscapeMarkdown(string value) =>
            (value ?? "").Replace("\\", "\\\\").Replace("|", "\\|").Replace("\r\n", " ").Replace("\n", " ").Replace("\r", " ");

        /// <summary>Renders a result table as a JSON array of row objects (column → value).</summary>
        internal static string FormatJson(ETL_SQL.Data.DataTable table)
        {
            var rows = table.Rows.Select(row =>
            {
                var obj = new Dictionary<string, object?>();
                foreach (var col in table.ColumnNames) obj[col] = row[col];
                return obj;
            }).ToList();
            return System.Text.Json.JsonSerializer.Serialize(rows, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
        }

        private static readonly object _writeLock = new();
        /// <summary>Serializes <paramref name="obj"/> as a single JSON line on stdout.</summary>
        private static void WriteJson(object obj)
        {
            lock (_writeLock)
            {
                Console.WriteLine(JsonSerializer.Serialize(obj));
                Console.Out.Flush();
            }
        }

        public class ReplCommand
        {
            public string Action { get; set; } = "run";
            public string? Script { get; set; }
            public string? Path { get; set; }
            public string? Format { get; set; }
            public string? ScriptPath { get; set; }
            public string? WorkspaceRoot { get; set; }
            public string? MasterPassword { get; set; }
            public bool InteractiveMode { get; set; }
        }
    }
}
