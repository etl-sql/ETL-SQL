using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Analysis.Linting;
using ETL_SQL.App;
using ETL_SQL.Core;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine;
using ETL_SQL.Reporting;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Docs
{
    /// <summary>
    /// Runs the doc samples a new user is told to paste and run, not just parse them. Parsing alone
    /// let the Quickstart ship reading a column MOCKDB does not have and let both map recipes ship
    /// with visuals that failed to build.
    ///
    /// Covered: Quickstart blocks that use MOCKDB, the VS Code walkthrough samples, every report recipe block (inline data) except
    /// ones that need the reader's own file or connection, the eng.profile examples, and the first block
    /// of each ETL recipe whose curated description says "Runs as-is". Each block is linted like the CLI does (lint
    /// errors block a run) and evaluated; report blocks must also build with no failed visual.
    /// </summary>
    public class RunnableDocSampleTests
    {
        private static readonly string RepoRoot =
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));

        private const string RunsAsIsMarker = "Runs as-is";

        public static IEnumerable<object[]> RunnableBlocks()
        {
            var quickstart = Path.Combine(RepoRoot, "docs", "guides", "onboarding", "QUICKSTART.md");
            foreach (var (id, code) in CookbookVerificationTests.ExtractSqlBlocks(File.ReadAllText(quickstart), "QUICKSTART.md"))
            {
                if (code.Contains("MOCKDB()", StringComparison.OrdinalIgnoreCase))
                    yield return new object[] { id, IsReport(code), code };
            }

            // The VS Code Get Started walkthrough samples; a vitest test keeps them equal to the
            // extension README's "Try It Right Now" blocks.
            var walkthrough = Path.Combine(RepoRoot, "src", "etl-sql-vscode", "media", "walkthrough");
            foreach (var path in Directory.GetFiles(walkthrough).Where(p => p.EndsWith(".etlsql") || p.EndsWith(".rptsql")).OrderBy(p => p))
                yield return new object[] { "walkthrough/" + Path.GetFileName(path), path.EndsWith(".rptsql"), File.ReadAllText(path) };

            // The agent skill's samples are what an agent copies first; blocks needing files run in
            // AgentSkill_CsvLoadAndDryRun_RunAsWritten instead.
            foreach (var (id, code) in CookbookVerificationTests.ExtractSqlBlocks(File.ReadAllText(AgentSkillPath), "SKILL.md"))
            {
                if (code.Contains("MOCKDB()", StringComparison.OrdinalIgnoreCase))
                    yield return new object[] { id, false, code };
            }

            // These two named eng.profile columns that do not exist, which parsing can't catch (#179).
            foreach (var page in new[] { "guides/operations/tuning-pipeline-performance.md", "reference/set-commands/set-profiling.md" })
            {
                var profileBlocks = CookbookVerificationTests
                    .ExtractSqlBlocks(File.ReadAllText(Path.Combine(RepoRoot, "docs", page)), Path.GetFileName(page))
                    .Where(b => b.Code.Contains("eng.profile", StringComparison.OrdinalIgnoreCase)).ToList();
                if (profileBlocks.Count == 0) throw new InvalidOperationException($"{page} has no eng.profile example to run.");
                foreach (var (id, code) in profileBlocks)
                    yield return new object[] { id, false, code };
            }

            foreach (var path in RecipeFiles("report"))
            {
                foreach (var (id, code) in CookbookVerificationTests.ExtractSqlBlocks(File.ReadAllText(path), Path.GetFileName(path)))
                {
                    // Needs a GeoJSON file or a connection the reader supplies.
                    if (code.Contains("MAP_FILE", StringComparison.OrdinalIgnoreCase) ||
                        code.Contains("your_conn", StringComparison.OrdinalIgnoreCase))
                        continue;
                    yield return new object[] { id, true, code };
                }
            }

            foreach (var path in RecipeFiles("etl"))
            {
                var markdown = File.ReadAllText(path);
                if (!markdown.Contains(RunsAsIsMarker, StringComparison.Ordinal)) continue;
                var (id, code) = CookbookVerificationTests.ExtractSqlBlocks(markdown, Path.GetFileName(path)).First();
                yield return new object[] { id, false, code };
            }
        }

        [Theory]
        [MemberData(nameof(RunnableBlocks))]
        public async Task DocSample_RunsAsWritten(string id, bool isReport, string code)
        {
            var script = new Parser(new Lexer(code).Tokenize(), code).Parse();
            var parseErrors = script.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
            Assert.True(parseErrors.Count == 0, $"{id} does not parse: {string.Join("; ", parseErrors.Select(e => e.Message))}");

            var linter = new Linter();
            foreach (var type in typeof(ILintRule).Assembly.GetTypes()
                         .Where(t => typeof(ILintRule).IsAssignableFrom(t) && !t.IsInterface && !t.IsAbstract))
            {
                if (Activator.CreateInstance(type) is ILintRule rule) linter.AddRule(rule);
            }
            var lintErrors = (await linter.AnalyzeAsync(script, new DefaultLintContext { DocumentUri = id }))
                .Where(r => r.Severity == LintSeverity.Error).ToList();
            Assert.True(lintErrors.Count == 0, $"{id} fails lint: {string.Join("; ", lintErrors.Select(e => $"line {e.LineNumber}: {e.Message}"))}");

            var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
            evaluator.RedirectOutput = true;
            evaluator.DisplayExecuteTree = false;
            await evaluator.Evaluate(script); // an execution error throws and fails the case

            if (!isReport) return;
            var manifest = await new ManifestBuilder(evaluator).BuildAsync(id.Split(':')[0] + ".rptsql");
            var failed = manifest.Visuals.Where(v => v.Error != null).Select(v => $"{v.Name}: {v.Error}").ToList();
            Assert.True(manifest.Error == null && failed.Count == 0,
                $"{id} report build failed: {manifest.Error} {string.Join("; ", failed)}");
        }

        // A text month column sorts Apr, Aug, Dec, ...; the recipe orders by a month number instead.
        [Fact]
        public async Task ComboRecipe_PlotsMonthsInCalendarOrder()
        {
            var path = Path.Combine(RepoRoot, "docs", "cookbooks", "report", "combo-chart.md");
            var (id, code) = CookbookVerificationTests.ExtractSqlBlocks(File.ReadAllText(path), "combo-chart.md").First();
            var script = new Parser(new Lexer(code).Tokenize(), code).Parse();
            var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
            evaluator.RedirectOutput = true;
            evaluator.DisplayExecuteTree = false;
            await evaluator.Evaluate(script);
            var manifest = await new ManifestBuilder(evaluator).BuildAsync(id.Split(':')[0] + ".rptsql");

            string[] MonthsOf(string visual)
            {
                var v = manifest.Visuals.Single(x => x.Name == visual);
                var month = v.Columns.FindIndex(c => string.Equals(c, "month", StringComparison.OrdinalIgnoreCase));
                return v.Rows.Select(r => r[month]!).Distinct().ToArray();
            }

            Assert.Equal(new[] { "Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec" }, MonthsOf("RevUnitsCombo"));
            Assert.Equal(new[] { "Jan", "Feb", "Mar", "Apr" }, MonthsOf("StackedRevenue"));
        }

        // The skill's CSV → SQLite block followed by its WHAT_IF block, against a real fixture: the
        // load must land every row and the dry-run DELETE must leave the null-state row in place.
        [Fact]
        public async Task AgentSkill_CsvLoadAndDryRun_RunAsWritten()
        {
            var blocks = CookbookVerificationTests.ExtractSqlBlocks(File.ReadAllText(AgentSkillPath), "SKILL.md").ToList();
            var load = blocks.Single(b => b.Code.Contains("AS FLATFILE(", StringComparison.Ordinal)).Code;
            var dryRun = blocks.Single(b => b.Code.Contains("SET WHAT_IF ON", StringComparison.Ordinal)).Code;

            var root = Path.Combine(Path.GetTempPath(), "etlsql_agent_skill_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(root, "input"));
            Directory.CreateDirectory(Path.Combine(root, "output"));
            try
            {
                File.WriteAllText(Path.Combine(root, "input", "customers.csv"), "id,name,state\n1, Ann ,ny\n2,Bob,\n3,Cy, ca\n");
                var rooted = root.Replace('\\', '/') + "/";
                var code = (load + "\n" + dryRun)
                    .Replace("'input/", "'" + rooted + "input/", StringComparison.Ordinal)
                    .Replace("'output/", "'" + rooted + "output/", StringComparison.Ordinal)
                    + "\nASSERT (SELECT COUNT(*) FROM dw.Customer) = 3, 'WHAT_IF DELETE removed rows';"
                    + "\nASSERT (SELECT COUNT(*) FROM dw.Customer WHERE state IS NULL) = 1, 'NULL_AS did not map the blank state';"
                    + "\nASSERT (SELECT name FROM dw.Customer WHERE id = 1) = 'Ann', 'TRIM did not apply';";

                var script = new Parser(new Lexer(code).Tokenize(), code).Parse();
                Assert.DoesNotContain(script.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
                var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
                evaluator.RedirectOutput = true;
                evaluator.DisplayExecuteTree = false;
                await evaluator.Evaluate(script);

                Assert.True(File.Exists(Path.Combine(root, "output", "customer.openlineage.jsonl")), "lineage export was not written");
            }
            finally
            {
                SqliteConnection.ClearAllPools(); // pooled handles keep warehouse.db locked on Windows
                Directory.Delete(root, recursive: true);
            }
        }

        private static string AgentSkillPath => Path.Combine(RepoRoot, "tools", "agent-skills", "etl-sql", "SKILL.md");

        private static IEnumerable<string> RecipeFiles(string collection) =>
            Directory.GetFiles(Path.Combine(RepoRoot, "docs", "cookbooks", collection), "*.md")
                .Where(p => !string.Equals(Path.GetFileName(p), "README.md", StringComparison.OrdinalIgnoreCase))
                .OrderBy(p => p, StringComparer.Ordinal);

        private static bool IsReport(string code) =>
            code.Contains("CREATE VISUAL", StringComparison.OrdinalIgnoreCase) ||
            code.Contains("CREATE PAGE", StringComparison.OrdinalIgnoreCase);
    }
}
