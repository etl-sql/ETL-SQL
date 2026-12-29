using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>
/// A window function over a grouped query. Inside an expression it was NULL, and it knew only the keys that the query
/// selects under their own names.
/// </summary>
[Trait("CompatBreak", "0.24")]
public class GroupedWindowExpressionTests
{
    private const string Setup =
        "CREATE TABLE #t (a INT, b INT, g VARCHAR(5)); INSERT INTO #t VALUES (100, 1, 'a'), (150, 2, 'a'), (30, 3, 'b'), (20, 3, 'b'); ";

    [Theory]
    [InlineData("SELECT b, SUM(a) - LAG(SUM(a)) OVER (ORDER BY b) AS d FROM #t GROUP BY b", "b,d: 1,null | 2,50 | 3,-100")]
    [InlineData("SELECT b, SUM(a) AS s, s - LAG(s) OVER (ORDER BY b) AS d FROM #t GROUP BY b", "b,s,d: 1,100,null | 2,150,50 | 3,50,-100")]
    [InlineData("SELECT g, SUM(a) * 100 / SUM(SUM(a)) OVER () > 50 AS half FROM #t GROUP BY g", "g,half: a,True | b,False")]
    [InlineData("SELECT g, CASE WHEN RANK() OVER (ORDER BY SUM(a)) = 1 THEN 'low' ELSE g END AS c FROM #t GROUP BY g", "g,c: a,a | b,low")]
    [InlineData("SELECT g, COALESCE(LAG(SUM(a)) OVER (ORDER BY g), 0) AS c FROM #t GROUP BY g", "g,c: a,0 | b,250")]
    [InlineData("SELECT SUM(a) + SUM(SUM(a)) OVER () AS s FROM #t", "s: 600")]
    [InlineData("SELECT DISTINCT g, COUNT(*) + COUNT(*) OVER () AS n FROM #t GROUP BY g", "g,n: a,4 | b,4")]
    [InlineData("SELECT TOP 1 b, SUM(a) - LAG(SUM(a)) OVER (ORDER BY b) AS d FROM #t GROUP BY b ORDER BY d DESC", "b,d: 2,50")]
    [InlineData("SELECT b, SUM(a) - LAG(SUM(a)) OVER (ORDER BY b) AS d FROM #t GROUP BY b QUALIFY d > 0", "b,d: 2,50")]
    public Task An_expression_can_hold_a_window_function(string query, string expected)
        => QueryResultText.AssertEverywhereAsync(Setup + query, expected);

    [Theory]
    [InlineData("SELECT LAG(SUM(a)) OVER (ORDER BY b) AS l FROM #t GROUP BY b", "l: 100 | 150 | null")]
    [InlineData("SELECT b AS k, LAG(SUM(a)) OVER (ORDER BY b) AS l FROM #t GROUP BY b", "k,l: 1,null | 2,100 | 3,150")]
    [InlineData("SELECT b AS a, LAG(SUM(a)) OVER (ORDER BY b) AS l FROM #t GROUP BY b", "a,l: 1,null | 2,100 | 3,150")]
    [InlineData("SELECT b % 2 AS k, LAG(SUM(a)) OVER (ORDER BY b % 2) AS l FROM #t GROUP BY b % 2", "k,l: 0,null | 1,150")]
    [InlineData("SELECT UPPER(g) AS u, RANK() OVER (ORDER BY UPPER(g) DESC) AS r FROM #t GROUP BY UPPER(g)", "u,r: A,2 | B,1")]
    [InlineData("SELECT UPPER(g) AS u, RANK() OVER (ORDER BY g DESC) AS r FROM #t GROUP BY g", "u,r: A,2 | B,1")]
    [InlineData("SELECT g, b + LAG(b) OVER (ORDER BY b) AS n FROM #t GROUP BY g, b", "g,n: a,3 | a,null | b,5")]
    [InlineData("SELECT x.g, RANK() OVER (ORDER BY x.b DESC) AS r FROM #t x GROUP BY x.g, x.b", "g,r: a,2 | a,3 | b,1")]
    [InlineData("SELECT x.g, RANK() OVER (ORDER BY b DESC) AS r FROM #t x GROUP BY x.g, x.b", "g,r: a,2 | a,3 | b,1")]
    [InlineData("SELECT g, SUM(SUM(a)) FILTER (WHERE COUNT(*) = 2 AND g = 'b') OVER () AS s FROM #t GROUP BY g", "g,s: a,50 | b,50")]
    [InlineData("SELECT g FROM #t GROUP BY g, b QUALIFY RANK() OVER (ORDER BY b DESC) = 1", "g: b")]
    [InlineData("SELECT g FROM #t GROUP BY g, b QUALIFY b < 3 AND RANK() OVER (ORDER BY b) = 1", "g: a")]
    [InlineData("SELECT TOP 1 g FROM #t GROUP BY g, b ORDER BY RANK() OVER (ORDER BY b DESC)", "g: b")]
    [InlineData("SELECT g, SUM(a) AS s, RANK() OVER (PARTITION BY GROUPING(b) ORDER BY b) AS r FROM #t GROUP BY GROUPING SETS ((g), (g, b)) QUALIFY GROUPING(b) = 1", "g,s,r: a,250,1 | b,50,1")]
    [InlineData("SELECT g, SUM(a) - SUM(SUM(a)) OVER (PARTITION BY GROUPING(g)) AS r FROM #t GROUP BY ROLLUP (g)", "g,r: a,-50 | b,-250 | null,0")]
    public Task A_window_can_use_every_key_of_the_group(string query, string expected)
        => QueryResultText.AssertEverywhereAsync(Setup + query, expected);

    [Theory]
    [InlineData("SELECT b, a - LAG(a) OVER (ORDER BY b, a) AS d FROM #t QUALIFY d > 5", "b,d: 2,50 | 3,10")]
    [InlineData("SELECT b, a - LAG(a) OVER (ORDER BY b, a) AS a FROM #t QUALIFY a > 5", "b,a: 2,50 | 3,10")]
    [InlineData("SELECT b, LAG(a) OVER (ORDER BY b, a) + LEAD(a) OVER (ORDER BY b, a) AS d FROM #t QUALIFY d > 150", "b,d: 3,180")]
    [InlineData("SELECT a AS original, RANK() OVER (ORDER BY a DESC) AS a FROM #t QUALIFY a = 1", "original,a: 150,1")]
    public Task Qualify_compares_the_value_of_the_column(string query, string expected)
        => QueryResultText.AssertEverywhereAsync(Setup + query, expected);

    [Theory]
    [InlineData("PERCENTILE_CONT(a, 0.5)")]
    [InlineData("PERCENTILE_CONT(0.5)")]
    [InlineData("PERCENTILE_DISC(0.5)")]
    [InlineData("PERCENTILE_CONT(a, 0.5) OVER (ORDER BY b)")]
    public async Task A_percentile_without_an_order_is_an_error(string call)
    {
        await using var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        var sql = Setup + $"SELECT {call} AS p FROM #t;";

        var error = await Assert.ThrowsAsync<ExecutionException>(() => evaluator.Evaluate(new Parser(new Lexer(sql).Tokenize()).Parse()));

        Assert.Contains("WITHIN GROUP (ORDER BY", error.Message);
    }
}
