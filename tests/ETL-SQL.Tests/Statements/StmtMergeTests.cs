using System;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Statements
{
    public class MergeTests : IAsyncLifetime
    {
        private Evaluator _evaluator = null!;
        private IServiceProvider _serviceProvider = null!;

        public async Task InitializeAsync()
        {
            _serviceProvider = DependencyInjectionSetup.BuildServiceProvider();
            _evaluator = _serviceProvider.GetRequiredService<Evaluator>();
            await Task.CompletedTask;
        }

        public async Task DisposeAsync()
        {
            await _evaluator.DisposeAsync();
        }

        [Fact]
        public async Task Merge_UpdateInsert_Works()
        {
            // Setup Target
            var script1 = new Lexer(@"
                CREATE TABLE #Target (ID INT, Name STRING, Val INT);
                INSERT INTO #Target VALUES (1, 'Alice', 10), (2, 'Bob', 20);
            ").TokenizeToScript();
            await _evaluator.Evaluate(script1);

            // Setup Source
            var script2 = new Lexer(@"
                CREATE TABLE #Source (ID INT, Name STRING, Val INT);
                INSERT INTO #Source VALUES (1, 'Alice', 100), (3, 'Charlie', 30);
            ").TokenizeToScript();
            await _evaluator.Evaluate(script2);

            // Merge
            var mergeScript = new Lexer(@"
                MERGE INTO #Target AS T
                USING #Source AS S
                ON T.ID = S.ID
                WHEN MATCHED THEN
                    UPDATE SET Val = S.Val
                WHEN NOT MATCHED THEN
                    INSERT (ID, Name, Val) VALUES (S.ID, S.Name, S.Val);
            ").TokenizeToScript();
            await _evaluator.Evaluate(mergeScript);

            // Verify
            var selectScript = new Lexer("SELECT * FROM #Target ORDER BY ID;").TokenizeToScript();
            await _evaluator.Evaluate(selectScript);
            var result = _evaluator.LastResult;

            Assert.NotNull(result);
            Assert.Equal(3, result!.Rows.Count);
            Assert.NotNull(result.Rows[0]["Val"]);
            Assert.Equal(100, Convert.ToInt32(result.Rows[0]["Val"])); // Updated
            Assert.NotNull(result.Rows[1]["Val"]);
            Assert.Equal(20, Convert.ToInt32(result.Rows[1]["Val"]));  // Unchanged
            Assert.NotNull(result.Rows[2]["Val"]);
            Assert.Equal(30, Convert.ToInt32(result.Rows[2]["Val"]));  // Inserted
            Assert.Equal("Charlie", result.Rows[2]["Name"]);
        }

        [Fact]
        public async Task Merge_HashOptimization_UsesSqlEqualityAcrossCompatibleKeyTypes()
        {
            await _evaluator.Evaluate(new Lexer(@"
                CREATE TABLE #TargetSoftKey (ID INT, Name STRING);
                INSERT INTO #TargetSoftKey VALUES (1, 'one'), (2, 'old');
                CREATE TABLE #SourceSoftKey (ID STRING, Name STRING);
                INSERT INTO #SourceSoftKey VALUES ('2', 'updated'), ('3', 'inserted');

                MERGE INTO #TargetSoftKey AS T
                USING #SourceSoftKey AS S
                ON T.ID = S.ID
                WHEN MATCHED THEN UPDATE SET Name = S.Name
                WHEN NOT MATCHED BY TARGET THEN INSERT (ID, Name) VALUES (S.ID, S.Name);

                SELECT ID, Name FROM #TargetSoftKey ORDER BY ID;
            ").TokenizeToScript());

            Assert.Collection(
                _evaluator.LastResult!.Rows,
                row => { Assert.Equal(1, Convert.ToInt32(row["ID"])); Assert.Equal("one", row["Name"]); },
                row => { Assert.Equal(2, Convert.ToInt32(row["ID"])); Assert.Equal("updated", row["Name"]); },
                row => { Assert.Equal(3, Convert.ToInt32(row["ID"])); Assert.Equal("inserted", row["Name"]); });
        }

        [Fact]
        public async Task Merge_Delete_Works()
        {
            // Setup
            var setup = new Lexer(@"
                CREATE TABLE #T1 (ID INT, Status STRING);
                INSERT INTO #T1 VALUES (1, 'Active'), (2, 'Active'), (3, 'Old');
                CREATE TABLE #S1 (ID INT, Action STRING);
                INSERT INTO #S1 VALUES (1, 'Keep'), (3, 'Delete');
            ").TokenizeToScript();
            await _evaluator.Evaluate(setup);

            // Merge with condition
            var merge = new Lexer(@"
                MERGE #T1 AS T
                USING #S1 AS S
                ON T.ID = S.ID
                WHEN MATCHED AND S.Action = 'Delete' THEN
                    DELETE
                WHEN MATCHED THEN
                    UPDATE SET Status = 'Updated';
            ").TokenizeToScript();
            await _evaluator.Evaluate(merge);

            // Verify
            await _evaluator.Evaluate(new Lexer("SELECT * FROM #T1 ORDER BY ID;").TokenizeToScript());
            var result = _evaluator.LastResult;

            Assert.NotNull(result);
            Assert.Equal(2, result!.Rows.Count);
            Assert.NotNull(result.Rows[0]["ID"]);
            Assert.Equal(1, Convert.ToInt32(result.Rows[0]["ID"]));
            Assert.Equal("Updated", result.Rows[0]["Status"]);
            Assert.NotNull(result.Rows[1]["ID"]);
            Assert.Equal(2, Convert.ToInt32(result.Rows[1]["ID"]));
            Assert.Equal("Active", result.Rows[1]["Status"]);
        }

        [Fact]
        public async Task Merge_NotMatchedBySource_Works()
        {
            // Setup
            var setup = new Lexer(@"
                CREATE TABLE #T2 (ID INT, Name STRING);
                INSERT INTO #T2 VALUES (1, 'A'), (2, 'B'), (3, 'C');
                CREATE TABLE #S2 (ID INT);
                INSERT INTO #S2 VALUES (1), (2);
            ").TokenizeToScript();
            await _evaluator.Evaluate(setup);

            // Merge - Delete target rows not in source
            var merge = new Lexer(@"
                MERGE #T2 AS T
                USING #S2 AS S
                ON T.ID = S.ID
                WHEN NOT MATCHED BY SOURCE THEN
                    DELETE;
            ").TokenizeToScript();
            await _evaluator.Evaluate(merge);

            // Verify
            await _evaluator.Evaluate(new Lexer("SELECT * FROM #T2 ORDER BY ID;").TokenizeToScript());
            var result = _evaluator.LastResult;

            Assert.NotNull(result);
            Assert.Equal(2, result!.Rows.Count);
            Assert.DoesNotContain(result.Rows, r =>
            {
                Assert.NotNull(r["ID"]);
                return Convert.ToInt32(r["ID"]) == 3;
            });
        }

        [Fact]
        public async Task Merge_SubquerySource_Works()
        {
            await _evaluator.Evaluate(new Lexer("CREATE TABLE #Final (K INT, V STRING);").TokenizeToScript());

            var merge = new Lexer(@"
                MERGE #Final AS T
                USING (SELECT 1 AS K, 'New' AS V) AS S
                ON T.K = S.K
                WHEN NOT MATCHED THEN
                    INSERT (K, V) VALUES (S.K, S.V);
            ").TokenizeToScript();
            await _evaluator.Evaluate(merge);

            await _evaluator.Evaluate(new Lexer("SELECT * FROM #Final;").TokenizeToScript());
            Assert.NotNull(_evaluator.LastResult);
            Assert.Single(_evaluator.LastResult!.Rows);
            Assert.Equal("New", _evaluator.LastResult.Rows[0]["V"]);
        }

        [Fact]
        public async Task Merge_FailsBeforeExceedingOperatorMemoryGrant()
        {
            _evaluator.OperatorMemoryGrantMB = 1;
            await using var target = new InMemoryDataSource();
            await using var source = new InMemoryDataSource();
            var schema = new[]
            {
                new ColumnDefinition("ID", "INT", false),
                new ColumnDefinition("Payload", "STRING", false)
            };
            target.SetSchema(schema);
            source.SetSchema(schema);
            await target.WriteBatches(new[] { Rows(100) }.ToAsyncEnumerable());
            await source.WriteBatches(new[] { Rows(100) }.ToAsyncEnumerable());
            _evaluator.Connections["#bounded_target"] = target;
            _evaluator.Connections["#bounded_source"] = source;
            var merge = new Lexer(@"
                MERGE #bounded_target AS T
                USING #bounded_source AS S
                ON T.ID = S.ID
                WHEN MATCHED THEN UPDATE SET Payload = S.Payload;
            ").TokenizeToScript();

            var error = await Assert.ThrowsAsync<ExecutionException>(() => _evaluator.Evaluate(merge));

            Assert.Contains("bounded memory grant", error.Message, StringComparison.OrdinalIgnoreCase);

            static DataTable Rows(int count)
            {
                var table = new DataTable();
                table.SetColumns(new[] { "ID", "Payload" });
                var payload = new string('x', 4096);
                for (var id = 0; id < count; id++)
                {
                    var row = table.NewRow();
                    row["ID"] = id;
                    row["Payload"] = payload;
                    table.Rows.Add(row);
                }
                return table;
            }
        }
    }
}
