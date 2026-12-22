using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Engine;
using ETL_SQL.Engine.Lineage;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Analysis
{
    /// <summary>
    /// Lineage identity: the OpenLineage job name comes from explicit job or script identity, script author metadata is
    /// present only when declared, and the account the process runs as reaches neither lineage tags nor exports.
    /// </summary>
    [Trait("CompatBreak", "0.24")]
    public class LineageIdentityTests
    {
        // ── job.name precedence ──────────────────────────────────────────────

        [Fact]
        public void JobName_PrefersTheRunsJobName()
        {
            var metadata = new Dictionary<string, string> { ["job"] = "declared-job", ["name"] = "declared-name", ["author"] = "someone" };
            Assert.Equal("nightly-load", LineageJobName.Resolve("nightly-load", metadata, @"C:\scripts\load.etlsql"));
        }

        [Fact]
        public void JobName_ThenTheDeclaredJobThenTheDeclaredName()
        {
            Assert.Equal("declared-job", LineageJobName.Resolve(null,
                new Dictionary<string, string> { ["job"] = "declared-job", ["name"] = "declared-name" }, "load.etlsql"));
            Assert.Equal("declared-name", LineageJobName.Resolve(" ",
                new Dictionary<string, string> { ["job"] = " ", ["name"] = "declared-name" }, "load.etlsql"));
        }

        [Theory]
        [InlineData(@"C:\data\scripts\load.etlsql", "load")]
        [InlineData(@"\\server\share\team\load.etlsql", "load")]
        [InlineData("/srv/data/scripts/load.etlsql", "load")]
        [InlineData("load.etlsql", "load")]
        [InlineData("C:load.etlsql", "load")]
        [InlineData("bundle://sales/3/main.etlsql", "main")]
        [InlineData(" spaced .etlsql", "spaced")]
        public void JobName_ThenTheScriptFileStemWithoutAnyDirectory(string path, string expected)
        {
            var name = LineageJobName.Resolve(null, new Dictionary<string, string>(), path);
            Assert.Equal(expected, name);
            Assert.DoesNotContain('/', name);
            Assert.DoesNotContain('\\', name);
            Assert.DoesNotContain(':', name);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData(@"C:\scripts\")]
        [InlineData("..")]
        [InlineData(".")]
        [InlineData("/scripts/.etlsql")]
        public void JobName_FallsBackToTheAnonymousName(string? path)
        {
            Assert.Equal(LineageJobName.Anonymous, LineageJobName.Resolve(null, null, path));
        }

        [Fact]
        public void JobName_IsNeverTheAuthor()
        {
            var metadata = new Dictionary<string, string> { ["author"] = "someone" };
            Assert.Equal(LineageJobName.Anonymous, LineageJobName.Resolve(null, metadata, null));
        }

        // ── author metadata ──────────────────────────────────────────────────

        [Fact]
        public async Task AnUndeclaredAuthorIsAbsentFromLineageTags()
        {
            var sp = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
            var eval = sp.GetRequiredService<Evaluator>();

            await TestHelpers.Execute(eval, "PRINT 'no header';");

            Assert.False(eval.LineageTracker.GlobalMetadata.ContainsKey("author"));
            await TestHelpers.Execute(eval, "SELECT tag_name FROM eng.tags WHERE tag_name = 'author';");
            Assert.Empty(eval.LastResult!.Rows);
        }

        [Fact]
        public async Task DeclaredMetadataIsKept()
        {
            var sp = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
            var eval = sp.GetRequiredService<Evaluator>();

            await TestHelpers.Execute(eval, """
                /*
                   @author: Ada
                   @owner: data-platform
                   @domain: finance
                */
                PRINT 'declared';
                """);

            Assert.Equal("Ada", eval.LineageTracker.GlobalMetadata["author"]);
            Assert.Equal("data-platform", eval.LineageTracker.GlobalMetadata["owner"]);
            Assert.Equal("finance", eval.LineageTracker.GlobalMetadata["domain"]);
        }

        [Fact]
        public async Task MergeTracksResolvedInputsAndAllColumnOwners()
        {
            await using var services = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
            var eval = services.GetRequiredService<Evaluator>();
            await TestHelpers.Execute(eval, """
                DECLARE @counter INT = 1;
                SELECT 1 AS id /* @owner: 'Team A'; */, 'x' AS label /* @owner: 'Team B'; @domain: sales; */ INTO #src_t;
                CREATE TABLE #tgt_t (id INT, label VARCHAR(20));
                BEGIN TRANSACTION;
                MERGE INTO #tgt_t AS tgt USING #src_t AS src ON tgt.id = src.id
                WHEN MATCHED THEN UPDATE SET tgt.label = src.label
                WHEN NOT MATCHED THEN INSERT (id, label) VALUES (src.id, src.label);
                ROLLBACK;
                """);

            var entries = eval.LineageTracker.GetFullLineage().ToList();
            Assert.Single(entries, e => e.TargetTable == "#src_t" && e.TargetColumn == "label");
            var actions = entries.Where(e => e.Operation is "MERGE INSERT" or "MERGE UPDATE").ToList();
            Assert.Equal(3, actions.Count);
            foreach (var action in actions)
            {
                Assert.Equal("#src_t", Assert.Single(action.SourceTables));
                Assert.Equal(action.TargetColumn == "id" ? "Team A" : "Team B", action.Metadata["owner"]);
                if (action.TargetColumn == "label") Assert.Equal("sales", action.Metadata["domain"]);
            }

            var json = OpenLineageExporter.BuildRunEvent(eval.LineageTracker, "test", "merge");
            using var doc = JsonDocument.Parse(json);
            var outputs = doc.RootElement.GetProperty("outputs").EnumerateArray().ToList();
            Assert.DoesNotContain(outputs, o => o.GetProperty("name").GetString() == "VARIABLE");
            var target = outputs.Single(o => o.GetProperty("name").GetString() == "#tgt_t");
            var tags = target.GetProperty("facets").GetProperty("tags").GetProperty("tags");
            Assert.Equal(3, tags.GetArrayLength());
        }

        // ── exports ──────────────────────────────────────────────────────────

        [Fact]
        public async Task AnExportWithoutDeclaredIdentityNamesTheAnonymousJobAndCarriesNoAuthor()
        {
            var sp = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
            var eval = sp.GetRequiredService<Evaluator>();
            var file = Path.GetTempFileName();
            try
            {
                await TestHelpers.Execute(eval, $@"
                    CREATE TABLE #src (id INT);
                    INSERT INTO #src VALUES (1);
                    CREATE TABLE #dst (id INT);
                    INSERT INTO #dst SELECT id FROM #src;
                    EXPORT LINEAGE AS OPENLINEAGE TO '{file.Replace("\\", "\\\\")}';");

                var line = (await File.ReadAllLinesAsync(file)).First(l => !string.IsNullOrWhiteSpace(l));
                using var doc = JsonDocument.Parse(line);
                Assert.Equal(LineageJobName.Anonymous, doc.RootElement.GetProperty("job").GetProperty("name").GetString());
                Assert.DoesNotContain("\"author\"", line, StringComparison.OrdinalIgnoreCase);
                // A very short account name could occur by chance in a GUID or timestamp; such hosts check the tags only.
                var account = ETL_SQL.Core.Common.ProcessActor.Current;
                if (account.Length >= 4)
                    Assert.DoesNotContain(account, line, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                File.Delete(file);
            }
        }

        [Fact]
        public async Task AnExportNamesTheDeclaredJobAndKeepsTheDeclaredAuthorAsATag()
        {
            var sp = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
            var eval = sp.GetRequiredService<Evaluator>();
            var file = Path.GetTempFileName();
            try
            {
                await TestHelpers.Execute(eval, $@"
                    /*
                       @job: revenue-rollup
                       @author: Ada
                    */
                    CREATE TABLE #src (id INT);
                    INSERT INTO #src VALUES (1);
                    CREATE TABLE #dst (id INT);
                    INSERT INTO #dst SELECT id FROM #src;
                    EXPORT LINEAGE AS OPENLINEAGE TO '{file.Replace("\\", "\\\\")}';");

                var line = (await File.ReadAllLinesAsync(file)).First(l => !string.IsNullOrWhiteSpace(l));
                using var doc = JsonDocument.Parse(line);
                Assert.Equal("revenue-rollup", doc.RootElement.GetProperty("job").GetProperty("name").GetString());
                Assert.Contains("Ada", line);
            }
            finally
            {
                File.Delete(file);
            }
        }

        [Fact]
        public async Task AutoExportUsesTheRunsJobName()
        {
            var file = Path.GetTempFileName();
            try
            {
                var sp = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider(
                    new Dictionary<string, string?> { ["Lineage:OpenLineageFile"] = file });
                var eval = sp.GetRequiredService<Evaluator>();
                eval.JobName = "scheduled-rollup";

                await TestHelpers.Execute(eval, "CREATE TABLE #a (x INT); INSERT INTO #a VALUES (1); CREATE TABLE #b (x INT); INSERT INTO #b SELECT x FROM #a;");

                var line = (await File.ReadAllLinesAsync(file)).First(l => !string.IsNullOrWhiteSpace(l));
                using var doc = JsonDocument.Parse(line);
                Assert.Equal("scheduled-rollup", doc.RootElement.GetProperty("job").GetProperty("name").GetString());
                Assert.DoesNotContain("\"author\"", line, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                File.Delete(file);
            }
        }

        // ── adjacent surfaces ────────────────────────────────────────────────

        /// <summary>
        /// The lineage tracker, tag table and exporters never read the process account; the local permissions catalog
        /// is the only place the account appears as <c>actor_identity</c>, and nothing that builds lineage reads it.
        /// </summary>
        [Fact]
        public void LineageAndExportCodeNeverReadsTheProcessAccount()
        {
            var root = RepoRoot();
            var lineageSources = new[]
                {
                    Path.Combine(root, "src", "ETL-SQL.Core", "LineageTracker.cs"),
                    Path.Combine(root, "src", "ETL-SQL.Engine", "Storage", "LineageTagsDataSource.cs"),
                    Path.Combine(root, "src", "ETL-SQL.Engine", "Handlers", "LineageStatementHandler.cs"),
                }
                .Concat(Directory.GetFiles(Path.Combine(root, "src", "ETL-SQL.Engine", "Lineage"), "*.cs", SearchOption.AllDirectories));
            foreach (var file in lineageSources)
            {
                var text = File.ReadAllText(file);
                Assert.False(text.Contains("ProcessActor", StringComparison.Ordinal), file);
                Assert.False(text.Contains("Environment.UserName", StringComparison.Ordinal), file);
                Assert.False(text.Contains("actor_identity", StringComparison.Ordinal), file);
            }

            var evaluator = File.ReadAllText(Path.Combine(root, "src", "ETL-SQL.Engine", "Evaluator.cs"));
            Assert.DoesNotContain("GlobalMetadata[\"author\"] =", evaluator, StringComparison.Ordinal);
        }

        private static string RepoRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "ETL-SQL.slnx")))
                dir = dir.Parent;
            Assert.NotNull(dir);
            return dir!.FullName;
        }
    }
}
