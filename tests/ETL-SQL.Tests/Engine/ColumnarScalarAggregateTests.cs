using System.Globalization;
using ETL_SQL.App;
using ETL_SQL.Core;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>
/// An aggregate without GROUP BY returns one row, also when the native aggregate plan can't compute it. These used to be
/// evaluated once per input row of a column-stored temp table.
/// </summary>
public class ColumnarScalarAggregateTests
{
    [Theory]
    [InlineData("COUNT(DISTINCT v)", "2")]
    [InlineData("SUM(DISTINCT v)", "11")]
    [InlineData("COUNT(*) + 1", "4")]
    [InlineData("SUM(v * 2)", "32")]
    [InlineData("MAX(v) - MIN(v)", "1")]
    [InlineData("STRING_AGG(v, '-')", "5-5-6")]
    [InlineData("CASE WHEN COUNT(*) > 2 THEN 'many' ELSE 'few' END", "many")]
    public async Task An_aggregate_without_group_by_returns_one_row(string expression, string expected)
    {
        foreach (var persistent in new[] { true, false })
        {
            await using var services = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
            var evaluator = services.GetRequiredService<Evaluator>();
            evaluator.IsPersistentSession = persistent;
            var script = "CREATE TABLE #t (id INT, v INT); INSERT INTO #t VALUES (1, 5), (2, 5), (3, 6); "
                + $"SELECT {expression} AS n FROM #t WHERE id > 0;";
            await evaluator.Evaluate(new Parser(new Lexer(script).Tokenize(), script).Parse());

            var row = Assert.Single(evaluator.LastResult!.Rows);
            Assert.Equal(expected, Convert.ToString(row["n"], CultureInfo.InvariantCulture));
        }
    }
}
