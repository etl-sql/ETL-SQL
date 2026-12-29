using ETL_SQL.App;
using ETL_SQL.Core;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>
/// A spilled GROUP BY chooses the native plan or the row plan for each partition. An all-NULL or a mixed key goes to the
/// row plan, the others to the native one. The answer must not depend on which partition used which plan.
/// </summary>
public class SpilledAggregatePlanTests
{
    private const string Data =
        "CREATE TABLE #t (a INT, b INT, c STRING);"
        + "INSERT INTO #t VALUES (1, 10, 'x'), (2, NULL, 'y'), (NULL, 30, NULL), (2, 20, 'z');"
        + "SELECT c, b, CASE WHEN a = 1 THEN 'one' ELSE a END AS m INTO #m FROM #t;";

    private const string Spill =
        "SET EXTERNAL_SORT_CHUNK_SIZE = 2; SET JOIN_SPILL_THRESHOLD = 1; SET WINDOW_SPILL_THRESHOLD = 1;";

    [Theory]
    [InlineData("SELECT c, COUNT(*) FROM #t GROUP BY c ORDER BY c")]
    [InlineData("SELECT c, COUNT(*) FROM #t GROUP BY c ORDER BY c DESC")]
    [InlineData("SELECT c, SUM(b), MIN(b), MAX(b), AVG(b), COUNT(b) FROM #t GROUP BY c ORDER BY c")]
    [InlineData("SELECT c, SUM(b) FROM #t GROUP BY c ORDER BY SUM(b), c")]
    [InlineData("SELECT c, COUNT(*) FROM #t GROUP BY c ORDER BY COUNT(*) DESC, c")]
    [InlineData("SELECT c, SUM(b) FROM #t GROUP BY c HAVING SUM(b) > 10 ORDER BY c")]
    [InlineData("SELECT c, a, COUNT(*) FROM #t GROUP BY c, a ORDER BY c, a")]
    [InlineData("SELECT c, COUNT(*) + 1 FROM #t GROUP BY c ORDER BY c")]
    [InlineData("SELECT c, SUM(b), RANK() OVER (ORDER BY SUM(b)) FROM #t GROUP BY c ORDER BY c")]
    [InlineData("SELECT m, COUNT(*) FROM #m GROUP BY m ORDER BY m")]
    [InlineData("SELECT DISTINCT COUNT(*) FROM #t GROUP BY c")]
    public async Task Partitions_with_different_plans_give_the_answer_of_a_query_in_memory(string query)
    {
        var expected = await RunAsync("", query, "Arrow");

        Assert.Equal(expected, await RunAsync(Spill, query, "Arrow"));
        Assert.Equal(expected, await RunAsync(Spill, query, "Json"));
    }

    private static async Task<string> RunAsync(string settings, string query, string format)
    {
        await using var services = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
        var evaluator = services.GetRequiredService<Evaluator>();
        evaluator.SpillFormat = format;
        evaluator.IsPersistentSession = false;
        var script = settings + Data + query + ";";
        await evaluator.Evaluate(new Parser(new Lexer(script).Tokenize(), script).Parse());

        Assert.Equal(settings.Length > 0, evaluator.Telemetry.TotalSpilledBytes > 0);
        var result = evaluator.LastResult!;
        return string.Join("\n", result.Rows.Select(row => string.Join(" | ",
            Enumerable.Range(0, result.ColumnNames.Count).Select(i => row[i] is { } value ? $"{value.GetType().Name} {value}" : "null"))));
    }
}
