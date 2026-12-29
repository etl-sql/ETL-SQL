using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Core.Common;
using ETL_SQL.Services;
using ETL_SQL.Tests.Core;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Statements
{
    public class AcademySampleTests
    {
        private static readonly string SampleDirectory = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "..",
            "samples", "11_Academy", "001_Cross_Source_Join"));

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task QuarantineLesson_SeparatesRejectedOrders(bool corrected)
        {
            var lesson = Path.GetFullPath(Path.Combine(SampleDirectory, "..", "002_Quarantine_Rows"));
            var sql = await File.ReadAllTextAsync(Path.Combine(lesson, "check_orders.etlsql"));
            var csv = await File.ReadAllTextAsync(Path.Combine(lesson, "orders.csv"));
            var workspace = Directory.CreateTempSubdirectory("academy-orders-");
            try
            {
                await File.WriteAllTextAsync(Path.Combine(workspace.FullName, "orders.csv"),
                    corrected ? csv.Replace("Wset", "West") : csv);
                await using var services = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
                services.GetRequiredService<SecurityService>().IsTestMode = true;
                var evaluator = services.GetRequiredService<Evaluator>();
                evaluator.WorkingDirectory = workspace.FullName;
                await evaluator.Evaluate(TestHelpers.Parse(sql));
                var accepted = evaluator.LastResult!.Rows;
                string[] expected = corrected ? ["101:North", "102:West", "103:South"] : ["101:North", "103:South"];
                Assert.Equal(expected, accepted.Select(row => $"{row["order_id"]}:{row["region"]}"));

                await evaluator.Evaluate(TestHelpers.Parse("SELECT order_id, region, __dq_rule FROM #rejected;"));
                var rejected = evaluator.LastResult!.Rows;
                if (corrected) Assert.Empty(rejected);
                else
                {
                    var row = Assert.Single(rejected);
                    Assert.Equal("102", row["order_id"]?.ToString());
                    Assert.Equal("Wset", row["region"]);
                    Assert.Equal("IN ('North', 'South', 'West')", row["__dq_rule"]);
                }
            }
            finally
            {
                workspace.Delete(recursive: true);
            }
        }

        [Theory]
        [InlineData("direct.etlsql")]
        [InlineData("staged.etlsql")]
        public async Task CrossSourceJoin_RefreshesExpectedOutputOnRepeatRuns(string fileName)
        {
            var expected = await File.ReadAllLinesAsync(Path.Combine(SampleDirectory, "expected.csv"));
            // The fixture is an unquoted CSV with numeric IDs and NULL as the SQL-null marker.
            var expectedRows = expected.Skip(1).Select(line =>
            {
                var fields = line.Split(',');
                return new object[]
                {
                    int.Parse(fields[0], CultureInfo.InvariantCulture),
                    fields[1],
                    fields[2] == "NULL" ? null! : fields[2]
                };
            }).ToArray();
            var expectedColumns = expected[0].Split(',');
            var originalCsv = await File.ReadAllTextAsync(Path.Combine(SampleDirectory, "customer_regions.csv"));
            var source = await File.ReadAllTextAsync(Path.Combine(SampleDirectory, fileName));
            var workspace = Directory.CreateTempSubdirectory("etl-sql-academy-");
            try
            {
                var scriptPath = Path.Combine(workspace.FullName, fileName);
                var csvPath = Path.Combine(workspace.FullName, "customer_regions.csv");
                await File.WriteAllTextAsync(scriptPath, source);
                await File.WriteAllTextAsync(csvPath, originalCsv);

                // Each script gets its own evaluator, reused across runs as in the editor.
                var services = DependencyInjectionSetup.BuildServiceProvider();
                services.GetRequiredService<SecurityService>().IsTestMode = true;
                await using var evaluator = services.GetRequiredService<Evaluator>();
                evaluator.CurrentScriptPath = scriptPath;
                evaluator.WorkingDirectory = workspace.FullName;

                async Task RunAndCompare(object[][] rows)
                {
                    // The REPL applies the request's mode before executing the script.
                    evaluator.InteractiveMode = false;
                    var script = TestHelpers.Parse(source);
                    Assert.DoesNotContain(script.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
                    await evaluator.Evaluate(script);

                    var result = evaluator.LastResult;
                    Assert.NotNull(result);
                    Assert.Equal(expectedColumns, result.ColumnNames);
                    TestHelpers.AssertRowsMatch(result, rows);
                }

                await RunAndCompare(expectedRows);
                await RunAndCompare(expectedRows);

                await File.WriteAllTextAsync(csvPath, originalCsv.TrimEnd('\r', '\n') + "\n103,West\n");
                var editedRows = expectedRows[..^1].Append(new object[] { 103, "User_103", "West" }).ToArray();
                await RunAndCompare(editedRows);

                await File.WriteAllTextAsync(csvPath, originalCsv);
                await RunAndCompare(expectedRows);
            }
            finally
            {
                workspace.Delete(recursive: true);
            }
        }
    }
}
