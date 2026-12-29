using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Core;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Statements
{
    public class BulkInsertErrorTests
    {
        private readonly Evaluator _evaluator;
        private readonly ServiceProvider _serviceProvider;

        public BulkInsertErrorTests()
        {
            _serviceProvider = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
            _evaluator = _serviceProvider.GetRequiredService<Evaluator>();
        }

        private class FailingDataSource : IDataSource
        {
            public int SuccessfulWrites { get; private set; }
            public int FailedWrites { get; private set; }
            public List<Row> Rows { get; } = new List<Row>();
            public string Path => "FAIL_MOCK";
            public Dictionary<string, string>? Options => null;
            public string ConnectorType => "FAIL_MOCK";
            public WriteContract Writes => new(ReplaceMethod.EmptyThenFill, ChangeMethod.Rewrite);

            public async IAsyncEnumerable<DataTable> ReadBatches(int batchSize = 10000)
            {
                var dt = new DataTable();
                dt.SetColumns(new[] { "ID", "Name" });
                foreach (var row in Rows) await dt.AddRowAsync(row);
                yield return dt;
                await Task.CompletedTask;
            }

            public async Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append = false)
            {
                await foreach (var batch in batches)
                {
                    // Fail if any row has Name = "FAIL"
                    foreach (var row in batch.Rows)
                    {
                        if (row["Name"]?.ToString() == "FAIL")
                        {
                            FailedWrites++;
                            throw new Exception("Simulated row failure");
                        }
                    }
                    Rows.AddRange(batch.Rows);
                    SuccessfulWrites++;
                }
            }

            public Task<IEnumerable<string>> GetColumnsAsync() => Task.FromResult((IEnumerable<string>)new[] { "ID", "Name" });
            public object? Snapshot() => null;
            public void Restore(object? snapshot) { }
            public IDataSource WithTable(string tableName) => this;
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            public Task TruncateAsync() { Rows.Clear(); return Task.CompletedTask; }
        }

        /// <summary>A skipped row is not in @@ROWCOUNT, but it still counts for the limit on rows (#436).</summary>
        [Fact]
        public async Task SkippedRowsCountForTheRowLimit()
        {
            string csvPath = System.IO.Path.GetTempFileName() + ".csv";
            File.WriteAllLines(csvPath, ["ID,Name", "1,FAIL", "2,FAIL"]);
            _evaluator.Connections["ErrorTable"] = new FailingDataSource();
            _evaluator.MaxRowsProcessed = 5;
            var load = $"BULK INSERT ErrorTable FROM '{csvPath}' WITH (FIRSTROW = 2, MAXERRORS = 2);";
            try
            {
                await _evaluator.Evaluate(new Parser(new Lexer(load + load).Tokenize()).Parse());
                Assert.Equal(0, _evaluator.Telemetry.LastStatementRowsProcessed);
                await Assert.ThrowsAnyAsync<Exception>(() => _evaluator.Evaluate(new Parser(new Lexer(load).Tokenize()).Parse()));
            }
            finally
            {
                File.Delete(csvPath);
            }
        }

        [Fact]
        [Trait("CompatBreak", "0.24")]
        public async Task TestBulkInsertWithMaxErrors()
        {
            // 1. Setup Data
            string csvPath = System.IO.Path.GetTempFileName() + ".csv";
            File.WriteAllLines(csvPath, new[]
            {
                "ID,Name",
                "1,Alice",
                "2,FAIL", // This should fail
                "3,Bob",
                "4,FAIL", // This should fail
                "5,Charlie"
            });

            var failingDs = new FailingDataSource();
            _evaluator.Connections["ErrorTable"] = failingDs;

            try
            {
                // 2. Execute Script with MAXERRORS = 2
                // Note: The whole batch (5 rows) will likely fail initially, 
                // then it fallback to row-by-row.
                string script = $@"
                    BULK INSERT ErrorTable FROM '{csvPath.Replace("\\", "\\\\")}'
                    WITH (FIELDTERMINATOR = ',', FIRSTROW = 2, MAXERRORS = 2, BATCHSIZE = 10);
                ";

                var parser = new Parser(new Lexer(script).Tokenize());
                await _evaluator.Evaluate(parser.Parse());

                // 3. Assert
                Assert.Equal(3, failingDs.Rows.Count); // Alice, Bob, Charlie should be written
                // Bisect strategy: 1 full-batch fail + intermediate sub-batch fails + 2 leaf-row fails = 6 total.
                // More write attempts than the old row-by-row (which was 3), but far fewer for low-error-rate
                // large batches (O(N + M·log N) vs O(N)).
                Assert.Equal(6, failingDs.FailedWrites);
                Assert.Equal(3, (int)_evaluator.Telemetry.LastStatementRowsProcessed); // @@ROWCOUNT (#436)
            }
            finally
            {
                if (File.Exists(csvPath)) File.Delete(csvPath);
            }
        }

        // with a register attached, a failed batch is not bisected,
        // since it may have been applied in part; the statement fails and the batch stays uncertain.
        [Fact]
        public async Task WithARegisterAFailedBatchIsNotBisected()
        {
            string csvPath = System.IO.Path.GetTempFileName() + ".csv";
            File.WriteAllLines(csvPath, new[] { "ID,Name", "1,Alice", "2,FAIL", "3,Bob" });
            var failingDs = new FailingDataSource();
            _evaluator.Connections["ErrorTable"] = failingDs;
            try
            {
                string script = $@"
                    BULK INSERT ErrorTable FROM '{csvPath.Replace("\\", "\\\\")}'
                    WITH (FIELDTERMINATOR = ',', FIRSTROW = 2, MAXERRORS = 2, BATCHSIZE = 10);
                ";
                var register = new EffectRegister();
                using (MutationGuard.Attach(register))
                {
                    var error = await Assert.ThrowsAnyAsync<Exception>(() => _evaluator.Evaluate(new Parser(new Lexer(script).Tokenize()).Parse()));
                    Assert.Contains("may have been applied in part", error.ToString());
                }

                Assert.Equal(1, failingDs.FailedWrites);
                Assert.Empty(failingDs.Rows);
                Assert.Equal(EffectOutcome.Uncertain, Assert.Single(register.Entries()).Outcome);
            }
            finally
            {
                if (File.Exists(csvPath)) File.Delete(csvPath);
            }
        }

        [Fact]
        public async Task TestBulkInsertExceedingMaxErrors()
        {
            // 1. Setup Data
            string csvPath = System.IO.Path.GetTempFileName() + ".csv";
            File.WriteAllLines(csvPath, new[]
            {
                "ID,Name",
                "1,Alice",
                "2,FAIL",
                "3,FAIL",
                "4,FAIL", // 3rd failure
                "5,Bob"
            });

            var failingDs = new FailingDataSource();
            _evaluator.Connections["ErrorTableOver"] = failingDs;

            try
            {
                // 2. Execute Script with MAXERRORS = 1 (should fail on 2nd error)
                string script = $@"
                    BULK INSERT ErrorTableOver FROM '{csvPath.Replace("\\", "\\\\")}'
                    WITH (FIELDTERMINATOR = ',', FIRSTROW = 2, MAXERRORS = 1);
                ";

                var parser = new Parser(new Lexer(script).Tokenize());

                var ex = await Assert.ThrowsAsync<ETL_SQL.Core.Common.Exceptions.ExecutionException>(async () =>
                    await _evaluator.Evaluate(parser.Parse()));

                Assert.Contains("Max errors (1) exceeded", ex.Message);
            }
            finally
            {
                if (File.Exists(csvPath)) File.Delete(csvPath);
            }
        }
    }
}
