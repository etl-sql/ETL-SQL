using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core;
using ETL_SQL.Core.Common;
using ETL_SQL.Data;
using ETL_SQL.TUI.UI;
using Xunit;

namespace ETL_SQL.Tests.UI
{
    /// <summary>
    /// REPL protocol safety: control commands answered while a script runs, secret variables
    /// masked on stdout, and exports governed by the shared filesystem write policy.
    /// </summary>
    public class ReplUiSafetyTests : IDisposable
    {
        private readonly TextWriter _originalOut = Console.Out;
        private readonly TextReader _originalIn = Console.In;

        public ReplUiSafetyTests()
        {
            ETL_SQL.TUI.Program.ServiceProvider ??= ETL_SQL.TUI.TuiDependencyInjectionSetup.BuildServiceProvider();
        }

        public void Dispose()
        {
            Console.SetOut(_originalOut);
            Console.SetIn(_originalIn);
        }

        [Fact]
        public async Task CancelAndPing_AreHandledWhileAScriptRuns()
        {
            var output = new SignallingWriter();
            var input = new QueueReader();
            Console.SetOut(output);
            Console.SetIn(input);

            var repl = new ReplUi(new CliContext { IsJsonMode = true }, ETL_SQL.TUI.Program.ServiceProvider);
            var session = Task.Run(repl.RunAsync);

            // The delay far exceeds every wait below, so "done" within 10s of cancel proves cancellation.
            input.Push("{\"action\":\"run\",\"script\":\"WAITFOR DELAY '00:01:00';\"}");
            Assert.True(output.WaitFor("\"type\":\"progress\"", TimeSpan.FromSeconds(15)), output.Text);

            input.Push("{\"action\":\"ping\"}");
            Assert.True(output.WaitFor("\"type\":\"pong\"", TimeSpan.FromSeconds(5)), "ping was not answered while the script ran");
            input.Push("{\"action\":\"cancel\"}");
            Assert.True(output.WaitFor("\"type\":\"done\"", TimeSpan.FromSeconds(10)), "cancel did not stop the running script");
            input.Push("{\"action\":\"exit\"}");

            await session.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Contains("Execution cancellation requested.", output.Text);
            Assert.Contains("\"exitCode\":1", output.Text);
        }

        private static readonly string RepoRoot =
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));

        /// <summary>
        /// The editor keeps one REPL evaluator per file, so F5 twice re-runs every CREATE CONNECTION
        /// against a live session. The bundled walkthrough starter and the Quickstart's first script
        /// opt in with SET INTERACTIVE_MODE ON and must run twice, then serve a selected query from
        /// the staged #temp table (sessions-and-variables.md, "Editor sessions").
        /// </summary>
        [Fact]
        public void BundledStarters_RunTwiceAndThenASelectionInOneEditorSession()
        {
            var walkthrough = File.ReadAllText(Path.Combine(RepoRoot, "src", "etl-sql-vscode", "media", "walkthrough", "pipeline.etlsql"));
            var quickstart = ETL_SQL.Tests.Docs.CookbookVerificationTests
                .ExtractSqlBlocks(File.ReadAllText(Path.Combine(RepoRoot, "docs", "guides", "onboarding", "QUICKSTART.md")), "QUICKSTART.md")
                .Select(b => b.Item2)
                .Single(code => code.Contains("-- hello_pipeline.etlsql", StringComparison.Ordinal));

            var walkthroughRuns = RunInOneSession(walkthrough, walkthrough, "SELECT TotalOrders FROM #summary WHERE Region = 'North America';");
            Assert.All(walkthroughRuns, run => Assert.Contains("\"exitCode\":0", run));
            Assert.Contains("\"TotalOrders\":62", walkthroughRuns[2]);

            var quickstartRuns = RunInOneSession(quickstart, quickstart, "SELECT COUNT(*) AS Regions FROM #regional_summary;");
            Assert.All(quickstartRuns, run => Assert.Contains("\"exitCode\":0", run));
            Assert.Contains("\"Regions\":4", quickstartRuns[2]);
        }

        /// <summary>Without the opt-in, a repeated CREATE CONNECTION stays an error, as the guide documents.</summary>
        [Fact]
        public void RepeatedCreateConnection_FailsWithoutInteractiveMode()
        {
            const string script = "CREATE CONNECTION demo AS MOCKDB();\nSELECT COUNT(*) AS n FROM demo.Orders;";
            var runs = RunInOneSession(script, script);
            Assert.Contains("\"exitCode\":0", runs[0]);
            Assert.Contains("\"exitCode\":1", runs[1]);
            // stdout is JSON, which escapes the quotes around the name, so match the rest.
            Assert.Contains("already exists. Use ALTER CONNECTION to modify it.", runs[1]);
        }

        /// <summary>Sends each script as one editor "run" to a single REPL and returns each run's stdout.</summary>
        private List<string> RunInOneSession(params string[] scripts)
        {
            var output = new SignallingWriter();
            var input = new QueueReader();
            Console.SetOut(output);
            Console.SetIn(input);

            var repl = new ReplUi(new CliContext { IsJsonMode = true }, ETL_SQL.TUI.Program.ServiceProvider);
            var session = Task.Run(repl.RunAsync);
            var runs = new List<string>();
            try
            {
                Assert.True(output.WaitFor("\"status\":\"ready\"", TimeSpan.FromSeconds(30)), output.Text);
                foreach (var script in scripts)
                {
                    var start = output.Text.Length;
                    input.Push(System.Text.Json.JsonSerializer.Serialize(new { action = "run", script }));
                    Assert.True(output.WaitFor("\"type\":\"done\"", TimeSpan.FromSeconds(60), start), output.Text[start..]);
                    runs.Add(output.Text[start..]);
                }
            }
            finally
            {
                input.Push("{\"action\":\"exit\"}");
                session.Wait(TimeSpan.FromSeconds(10));
            }
            return runs;
        }

        [Fact]
        public void UserVariables_MaskSecretAndSensitiveValues()
        {
            var vars = new Dictionary<string, object?>
            {
                ["@token"] = "plain-token-value",
                ["@pwd"] = "plain-password",
                ["@conn"] = "Server=x;Password=leaky;",
                ["@n"] = 7m,
                ["@@ROWCOUNT"] = 1m,
            };
            var meta = new Dictionary<string, VariableMetadata>
            {
                ["@token"] = new() { IsSecret = true },
                ["@pwd"] = new() { IsSensitive = true },
            };

            var result = ReplUi.BuildUserVariables(vars, n => meta.TryGetValue(n, out var m) ? m : null)
                .ToDictionary(v => v.Name);
            var json = System.Text.Json.JsonSerializer.Serialize(result.Values);

            Assert.Equal(SecretRedactor.Mask, result["@token"].Value);
            Assert.Equal(SecretRedactor.Mask, result["@pwd"].Value);
            Assert.DoesNotContain("plain-token-value", json);
            Assert.DoesNotContain("plain-password", json);
            Assert.DoesNotContain("leaky", json);
            Assert.Equal("7", result["@n"].Value);
            Assert.False(result.ContainsKey("@@ROWCOUNT"));
            Assert.Contains("\"name\":\"@n\"", json);
        }

        [Theory]
        [InlineData("script.etlsql")]
        [InlineData("report.rptsql")]
        [InlineData("query.sql")]
        public void ExportPath_RefusesScriptFiles(string fileName)
        {
            var evaluator = (Evaluator)ETL_SQL.TUI.Program.ServiceProvider.GetService(typeof(Evaluator))!;
            var dir = Path.Combine(Path.GetTempPath(), "etlsql_repl_export_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var previousDirectory = evaluator.WorkingDirectory;
            try
            {
                evaluator.WorkingDirectory = dir;
                Assert.ThrowsAny<ETL_SQL.Services.SecurityException>(
                    () => ReplUi.AuthorizeExportPath(evaluator, fileName));
                var allowed = ReplUi.AuthorizeExportPath(evaluator, "results.csv");
                Assert.Equal(Path.Combine(dir, "results.csv"), allowed, ignoreCase: OperatingSystem.IsWindows());
            }
            finally
            {
                evaluator.WorkingDirectory = previousDirectory;
                Directory.Delete(dir, recursive: true);
            }
        }

        /// <summary>Hands lines to the REPL one at a time, blocking until the test pushes the next.</summary>
        private sealed class QueueReader : TextReader
        {
            private readonly BlockingCollection<string> _lines = new();
            public void Push(string line) => _lines.Add(line);
            public override string? ReadLine() =>
                _lines.TryTake(out var line, TimeSpan.FromSeconds(60)) ? line : null;
        }

        /// <summary>Thread-safe stdout capture that can wait for a marker to appear.</summary>
        private sealed class SignallingWriter : TextWriter
        {
            private readonly StringBuilder _text = new();
            private readonly object _gate = new();
            public override Encoding Encoding => Encoding.UTF8;

            public string Text { get { lock (_gate) return _text.ToString(); } }

            public override void Write(char value)
            {
                lock (_gate) { _text.Append(value); Monitor.PulseAll(_gate); }
            }

            public override void Write(string? value)
            {
                lock (_gate) { _text.Append(value); Monitor.PulseAll(_gate); }
            }

            /// <summary>Waits for <paramref name="marker"/> at or after character <paramref name="from"/>.</summary>
            public bool WaitFor(string marker, TimeSpan timeout, int from = 0)
            {
                var deadline = DateTime.UtcNow + timeout;
                lock (_gate)
                {
                    while (!Seen())
                    {
                        var left = deadline - DateTime.UtcNow;
                        if (left <= TimeSpan.Zero || !Monitor.Wait(_gate, left))
                            return Seen();
                    }
                    return true;
                }

                bool Seen() => _text.ToString(from, _text.Length - from).Contains(marker, StringComparison.Ordinal);
            }
        }
    }
}
