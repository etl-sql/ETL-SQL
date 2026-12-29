using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Parser;
using ETL_SQL.Data;
using ETL_SQL.Tests.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Statements
{
    public class WhatIfTests
    {
        [Fact]
        public async Task TestWhatIfInsertSuppression()
        {
            var ev = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();

            // 1. Setup table
            await ev.Evaluate(Parse("CREATE TABLE #WhatIfTest (ID INT);"));

            // 2. Enable WHAT_IF
            await ev.Evaluate(Parse("SET WHAT_IF ON;"));
            Assert.True(ev.IsWhatIf);

            // 3. Attempt INSERT
            await ev.Evaluate(Parse("INSERT INTO #WhatIfTest (ID) VALUES (1);"));

            // 4. Verify no rows
            var res = await ev.ExecuteQuery(Parse("SELECT COUNT(*) AS C FROM #WhatIfTest;").Statements[0]).FirstAsync();
            Assert.Equal(0, Convert.ToInt32(res.Rows[0]["C"]));

            // 5. Disable WHAT_IF
            await ev.Evaluate(Parse("SET WHAT_IF OFF;"));
            Assert.False(ev.IsWhatIf);

            // 6. Attempt INSERT again
            await ev.Evaluate(Parse("INSERT INTO #WhatIfTest (ID) VALUES (1);"));

            // 7. Verify row exists
            var res2 = await ev.ExecuteQuery(Parse("SELECT COUNT(*) AS C FROM #WhatIfTest;").Statements[0]).FirstAsync();
            Assert.Equal(1, Convert.ToInt32(res2.Rows[0]["C"]));
        }

        [Fact]
        public async Task TestWhatIfUpdateDeleteSuppression()
        {
            var ev = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();

            await ev.Evaluate(Parse("CREATE TABLE #T (ID INT); INSERT INTO #T VALUES (1);"));

            await ev.Evaluate(Parse("SET WHAT_IF ON;"));

            // Attempt UPDATE
            await ev.Evaluate(Parse("UPDATE #T SET ID = 2;"));
            var resUpdate = await ev.ExecuteQuery(Parse("SELECT ID FROM #T;").Statements[0]).FirstAsync();
            Assert.Equal(1, resUpdate.Rows[0]["ID"]);

            // Attempt DELETE
            await ev.Evaluate(Parse("DELETE FROM #T;"));
            var resDelete = await ev.ExecuteQuery(Parse("SELECT COUNT(*) AS C FROM #T;").Statements[0]).FirstAsync();
            Assert.Equal(1, Convert.ToInt32(resDelete.Rows[0]["C"]));
        }

        [Fact]
        public async Task TestWhatIfMergeSuppression()
        {
            var ev = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();

            await ev.Evaluate(Parse("CREATE TABLE #Src (ID INT); INSERT INTO #Src VALUES (1);"));
            await ev.Evaluate(Parse("CREATE TABLE #Tgt (ID INT);"));

            await ev.Evaluate(Parse("SET WHAT_IF ON;"));

            string mergeSql = @"
                MERGE INTO #Tgt AS T
                USING #Src AS S ON T.ID = S.ID
                WHEN NOT MATCHED BY TARGET THEN
                    INSERT (ID) VALUES (S.ID);";

            await ev.Evaluate(Parse(mergeSql));

            var res = await ev.ExecuteQuery(Parse("SELECT COUNT(*) AS C FROM #Tgt;").Statements[0]).FirstAsync();
            Assert.Equal(0, Convert.ToInt32(res.Rows[0]["C"]));
        }

        [Fact]
        public async Task TestWhatIfMergeUpdateSuppression()
        {
            var ev = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();

            await ev.Evaluate(Parse("CREATE TABLE #Src (ID INT, Val INT); INSERT INTO #Src VALUES (1, 100);"));
            await ev.Evaluate(Parse("CREATE TABLE #Tgt (ID INT, Val INT); INSERT INTO #Tgt VALUES (1, 10);"));

            await ev.Evaluate(Parse("SET WHAT_IF ON;"));

            string mergeSql = @"
                MERGE INTO #Tgt AS T
                USING #Src AS S ON T.ID = S.ID
                WHEN MATCHED THEN
                    UPDATE SET Val = S.Val;";

            await ev.Evaluate(Parse(mergeSql));

            var res = await ev.ExecuteQuery(Parse("SELECT Val FROM #Tgt;").Statements[0]).FirstAsync();
            Assert.Equal(10, res.Rows[0]["Val"]);
        }

        [Fact]
        public async Task TestWhatIfForkPropagation()
        {
            var ev = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
            await ev.Evaluate(Parse("SET WHAT_IF ON;"));

            var forked = (Evaluator)ev.Fork();
            Assert.True(forked.IsWhatIf);

            await ev.Evaluate(Parse("SET WHAT_IF OFF;"));
            var forked2 = (Evaluator)ev.Fork();
            Assert.False(forked2.IsWhatIf);
        }

        [Fact]
        public async Task TestWhatIfConnectionSuppression()
        {
            var ev = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
            await ev.Evaluate(Parse("SET WHAT_IF ON;"));

            // Should not create the connection
            await ev.Evaluate(Parse("CREATE CONNECTION TestConn AS MOCKDB();"));
            Assert.False(ev.Connections.ContainsKey("TestConn"));
        }

        [Fact]
        public async Task TestWhatIfAlterTableSuppression()
        {
            var ev = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
            await ev.Evaluate(Parse("CREATE TABLE #T (ID INT);"));

            await ev.Evaluate(Parse("SET WHAT_IF ON;"));
            await ev.Evaluate(Parse("ALTER TABLE #T ADD Name VARCHAR(50);"));

            var cols = await (await ev.ResolveDataSourceAsync(new TableReference("#T"))).GetColumnsAsync();
            Assert.Single(cols);
            Assert.Equal("ID", cols.First());
        }

        [Fact]
        public async Task TestWhatIfDockerSuppression()
        {
            var ev = DependencyInjectionSetup.BuildServiceProvider(new Dictionary<string, string?>
            {
                ["Governance:Docker:AllowedImages:0"] = "postgres:latest"
            }).GetRequiredService<Evaluator>();
            await ev.Evaluate(Parse("SET WHAT_IF ON;"));

            // USE DOCKER should be suppressed
            await ev.Evaluate(Parse("USE DOCKER ('postgres:latest') AS whatif_only;"));
            Assert.Null(ev.DockerManager.GetConnectionString(DockerScope.For(ev), "whatif_only"));
        }

        [Fact]
        public async Task TestWhatIfExecuteNativeSuppression()
        {
            var ev = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
            await ev.Evaluate(Parse("CREATE TABLE #T (ID INT);"));
            await ev.Evaluate(Parse("CREATE CONNECTION m AS MOCKDB();"));

            await ev.Evaluate(Parse("SET WHAT_IF ON;"));

            // This pushdown should be suppressed
            string sql = "EXECUTE m BEGIN INSERT INTO #T VALUES (1) END;";
            await ev.Evaluate(Parse(sql));

            var res = await ev.ExecuteQuery(Parse("SELECT COUNT(*) AS C FROM #T;").Statements[0]).FirstAsync();
            Assert.Equal(0, Convert.ToInt32(res.Rows[0]["C"]));
        }

        [Fact]
        public async Task TestWhatIfLocalExecIntoLeavesExistingTargetUnchanged_AndNormalLoadsRows()
        {
            var ev = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
            await ev.Evaluate(Parse(@"
                CREATE TABLE #Src (ID INT, Label VARCHAR(20));
                INSERT INTO #Src VALUES (1, 'old');
                CREATE TABLE #Target (ID INT, Label VARCHAR(20));
                INSERT INTO #Target VALUES (99, 'keep');"));

            await ev.Evaluate(Parse("SET WHAT_IF ON;"));
            await ev.Evaluate(Parse("EXEC ('SELECT 2 AS ID, ''fresh'' AS Label;') INTO #Target;"));
            await ev.Evaluate(Parse("EXEC ('SELECT 3 AS ID, ''new'' AS Label;') INTO #Uncreated;"));

            Assert.False(ev.Connections.ContainsKey("#Uncreated"));
            var previewRes = await ev.ExecuteQuery(Parse("SELECT ID, Label FROM #Target;").Statements[0]).FirstAsync();
            Assert.Single(previewRes.Rows);
            Assert.Equal(99m, Convert.ToDecimal(previewRes.Rows[0]["ID"]));
            Assert.Equal("keep", previewRes.Rows[0]["Label"]);

            await ev.Evaluate(Parse("SET WHAT_IF OFF;"));
            await ev.Evaluate(Parse("EXEC ('SELECT 2 AS ID, ''fresh'' AS Label;') INTO #Target;"));

            var normalRes = await ev.ExecuteQuery(Parse("SELECT ID, Label FROM #Target;").Statements[0]).FirstAsync();
            Assert.Single(normalRes.Rows);
            Assert.Equal(2m, Convert.ToDecimal(normalRes.Rows[0]["ID"]));
            Assert.Equal("fresh", normalRes.Rows[0]["Label"]);
        }

        [Fact]
        public async Task TestWhatIfExecuteRemoteBlockIntoLeavesExistingTargetUnchanged_AndNormalLoadsRows()
        {
            var ev = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
            var mockDb = new MockDatabaseSource();
            ev.Connections["mock"] = mockDb;

            var seeded = new DataTable();
            seeded.SetColumns(["ID", "Label"]);
            var row = seeded.NewRow();
            row["ID"] = 7m;
            row["Label"] = "remote";
            await seeded.AddRowAsync(row);
            mockDb.SeededResults.Add(seeded);

            await ev.Evaluate(Parse(@"
                CREATE TABLE #Target (ID INT, Label VARCHAR(20));
                INSERT INTO #Target VALUES (50, 'existing');
                SELECT 1 AS StaleCol;"));
            Assert.NotEmpty(ev.LastResultSets);

            var remoteBlock = new ExecuteRemoteBlockStatement(
                new LiteralExpression("mock", TokenType.STRING),
                new BlockStatement(Parse("SELECT ID, Label FROM items;").Statements),
                new TableReference("#Target"));

            await ev.Evaluate(Parse("SET WHAT_IF ON;"));
            await ev.Evaluate(new Script { Statements = [remoteBlock] });

            Assert.Empty(mockDb.ExecutedSql);
            var previewRes = await ev.ExecuteQuery(Parse("SELECT ID, Label FROM #Target;").Statements[0]).FirstAsync();
            Assert.Single(previewRes.Rows);
            Assert.Equal(50m, Convert.ToDecimal(previewRes.Rows[0]["ID"]));
            Assert.Equal("existing", previewRes.Rows[0]["Label"]);

            await ev.Evaluate(Parse("SET WHAT_IF OFF;"));
            await ev.Evaluate(new Script { Statements = [remoteBlock] });

            Assert.Single(mockDb.ExecutedSql);
            var normalRes = await ev.ExecuteQuery(Parse("SELECT ID, Label FROM #Target;").Statements[0]).FirstAsync();
            Assert.Single(normalRes.Rows);
            Assert.Equal(7m, Convert.ToDecimal(normalRes.Rows[0]["ID"]));
            Assert.Equal("remote", normalRes.Rows[0]["Label"]);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task PreviewUsesDeclaredFilesWithoutPublishingConnections(bool existing)
        {
            var dir = Directory.CreateTempSubdirectory("preview-");
            try
            {
                await using var ev = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
                var source = Path.Combine(dir.FullName, "full.csv");
                var target = Path.Combine(dir.FullName, "new.csv");
                await File.WriteAllTextAsync(source, "a,b\n1,2\n", CancellationToken.None);
                if (existing) await File.WriteAllTextAsync(target, "original", CancellationToken.None);
                await ev.Evaluate(Parse($"""
                    SET WHAT_IF ON;
                    CREATE CONNECTION s AS FLATFILE(PATH='{source.Replace("'", "''")}');
                    CREATE CONNECTION d AS FLATFILE(PATH='{target.Replace("'", "''")}');
                    SELECT a, b INTO d FROM s;
                    """));
                Assert.False(ev.Connections.ContainsKey("s"));
                Assert.False(ev.Connections.ContainsKey("d"));
                Assert.Equal(existing, File.Exists(target));
                if (existing) Assert.Equal("original", await File.ReadAllTextAsync(target, CancellationToken.None));

                await ev.Evaluate(Parse("SET WHAT_IF OFF;"));
                var error = await Assert.ThrowsAsync<ExecutionException>(() => ev.Evaluate(Parse("SELECT 1 AS a INTO d;")));
                Assert.Contains("Unknown source", error.Message);
                await ev.Evaluate(Parse("SET WHAT_IF ON;"));
                await Assert.ThrowsAsync<ExecutionException>(() => ev.Evaluate(Parse("SELECT 1 AS a INTO d;")));
            }
            finally
            {
                dir.Delete(recursive: true);
            }
        }


        [Fact]
        public async Task PreviewChecksMissingSourcesAndReleasesNames()
        {
            await using var ev = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
            var missing = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.csv").Replace("'", "''");
            await ev.Evaluate(Parse($"SET WHAT_IF ON; CREATE CONNECTION s AS FLATFILE(PATH='{missing}');"));
            var error = await Assert.ThrowsAnyAsync<ExecutionException>(() => ev.Evaluate(Parse("SELECT * INTO #result FROM s;")));
            Assert.Contains("not found", error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.False(ev.Connections.ContainsKey("#result"));
            await ev.Evaluate(Parse("DROP CONNECTION s;"));
            await Assert.ThrowsAsync<ExecutionException>(() => ev.Evaluate(Parse("SELECT 1 AS a INTO s;")));
        }

        [Fact]
        public async Task PreviewEnforcesCapacityAndSqliteDestinationRules()
        {
            await using var ev = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
            ev.MaxConnectionsPerScript = ev.Connections.Count + 1;
            await ev.Evaluate(Parse("SET WHAT_IF ON; CREATE CONNECTION dst AS SQLITE(DATABASE=':memory:');"));
            var limit = await Assert.ThrowsAsync<ExecutionException>(() =>
                ev.Evaluate(Parse("CREATE CONNECTION extra AS SQLITE(DATABASE=':memory:');")));
            Assert.Contains("Live connections limit", limit.Message);
            var error = await Assert.ThrowsAnyAsync<ExecutionException>(() =>
                ev.Evaluate(Parse("SELECT 1 AS a INTO dst.items;")));
            Assert.Contains("PersistentDestination", error.Message);
            await ev.ResetSessionAsync();
            await ev.Evaluate(Parse("SET WHAT_IF ON;"));
            await Assert.ThrowsAsync<ExecutionException>(() => ev.Evaluate(Parse("SELECT 1 AS a INTO dst.items;")));
        }

        private static Script Parse(string sql)
        {
            var lexer = new Lexer(sql);
            var tokens = lexer.Tokenize();
            return new Parser(tokens).Parse();
        }
    }
}
