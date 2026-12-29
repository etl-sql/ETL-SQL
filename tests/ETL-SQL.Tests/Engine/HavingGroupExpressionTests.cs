using Xunit;
using static ETL_SQL.Tests.Engine.QueryResultText;

namespace ETL_SQL.Tests.Engine;

/// <summary>HAVING could not use a GROUP BY expression with an operator, such as <c>a % 2</c> (#520).</summary>
public class HavingGroupExpressionTests
{
    private const string Rows = "CREATE TABLE #t (a INT, s VARCHAR(5), d DATE); "
        + "INSERT INTO #t VALUES (7,'x','2026-01-05'), (9,'x','2026-02-05'), (8,'y','2027-01-05'), (NULL,NULL,NULL); ";

    [Theory]
    [InlineData("SELECT a % 2 AS x, COUNT(*) AS c FROM #t GROUP BY a % 2 HAVING a % 2 = 1", "x,c: 1,2")]
    [InlineData("SELECT COUNT(*) AS c FROM #t GROUP BY a % 2 HAVING (a % 2) + 1 IN (1, 2) AND COUNT(*) > 1", "c: 2")]
    [InlineData("SELECT COUNT(*) AS c FROM #t GROUP BY a % 2 HAVING ABS(a % 2) BETWEEN 0 AND 0 OR a % 2 IS NULL", "c: 1 | 1")]
    [InlineData("SELECT x, COUNT(*) AS c FROM (SELECT a AS x FROM #t) q GROUP BY x, -x HAVING -x = -8", "x,c: 8,1")]
    // An aggregate reads the rows, also when it contains the text of a key.
    [InlineData("SELECT COUNT(*) AS c FROM #t GROUP BY a % 2 HAVING SUM(a % 2) = 2 AND a % 2 = 1", "c: 2")]
    [InlineData("SELECT SUM(a % 2) AS c FROM #t GROUP BY a % 2 HAVING SUM(a % 2) = 2", "c: 2")]
    [InlineData("SELECT COUNT(*) AS c FROM #t GROUP BY s || 'z' HAVING s || 'z' = 'xz'", "c: 2")]
    [InlineData("SELECT COUNT(*) AS c FROM #t GROUP BY CASE WHEN a > 7 THEN 'big' ELSE 'small' END HAVING CASE WHEN a > 7 THEN 'big' ELSE 'small' END = 'big'", "c: 2")]
    [InlineData("SELECT COUNT(*) AS c FROM #t GROUP BY a IS NULL HAVING a IS NULL", "c: 1")]
    [InlineData("SELECT COUNT(*) AS c FROM #t GROUP BY CAST(a AS VARCHAR(5)) HAVING CAST(a AS VARCHAR(5)) = '7'", "c: 1")]
    [InlineData("SELECT COUNT(*) AS c FROM #t GROUP BY YEAR(d) HAVING YEAR(d) = 2026", "c: 2")]
    [InlineData("SELECT COUNT(*) AS c FROM #t GROUP BY YEAR(d) + 1 HAVING YEAR(d) + 1 = 2028", "c: 1")]
    // The alias, and the expression that the alias names.
    [InlineData("SELECT a % 2 AS x, COUNT(*) AS c FROM #t GROUP BY x HAVING a % 2 = 1", "x,c: 1,2")]
    [InlineData("SELECT a % 2 AS x, COUNT(*) AS c FROM #t GROUP BY a % 2 HAVING x = 1", "x,c: 1,2")]
    // A key that is a column, inside an expression.
    [InlineData("SELECT COUNT(*) AS c FROM #t GROUP BY a HAVING a % 2 = 1", "c: 1 | 1")]
    [InlineData("SELECT COUNT(*) AS c FROM #t t GROUP BY t.a % 2 HAVING t.a % 2 = 1", "c: 2")]
    [InlineData("SELECT COUNT(*) AS c FROM #t t JOIN (SELECT 1 AS one) o ON 1 = 1 GROUP BY a % 2 HAVING a % 2 = 1", "c: 2")]
    public Task AGroupedQuery(string query, string expected) => AssertEverywhereAsync(Rows + query, expected);

    [Theory]
    [InlineData("SELECT a % 2 AS x, s, COUNT(*) AS c FROM #t WHERE a > 0 GROUP BY GROUPING SETS ((a % 2), (s)) HAVING a % 2 = 1", "x,s,c: 1,null,2")]
    [InlineData("SELECT a % 2 AS x, s, COUNT(*) AS c FROM #t WHERE a > 0 GROUP BY GROUPING SETS ((a % 2), (s)) HAVING a % 2 IS NULL", "x,s,c: null,x,2 | null,y,1")]
    [InlineData("SELECT a % 2 AS x, COUNT(*) AS c FROM #t WHERE a > 0 GROUP BY ROLLUP (a % 2) HAVING COALESCE(a % 2, 5) > 0", "x,c: 1,2 | null,3")]
    [InlineData("SELECT s, COUNT(*) AS c FROM #t WHERE a > 0 GROUP BY CUBE (a % 2, s) HAVING a % 2 = 1 AND GROUPING(a % 2) = 0", "s,c: null,2 | x,2")]
    [InlineData("SELECT COUNT(*) AS c FROM #t WHERE a > 0 GROUP BY ROLLUP (YEAR(d)) HAVING YEAR(d) IS NULL", "c: 3")]
    public Task GroupingSets(string query, string expected) => AssertEverywhereAsync(Rows + query, expected);

    [Theory]
    [InlineData("SELECT COUNT(*) AS c FROM #t GROUP BY a % 2 HAVING a % 3 = 1")]
    [InlineData("SELECT COUNT(*) AS c FROM #t GROUP BY a % 2 HAVING a = 7")]
    public async Task AColumnThatIsNoKeyIsStillAnError(string query)
    {
        foreach (var script in new[] { Rows + query, Spill + Rows + query })
            Assert.Contains("'a'", await ErrorAsync(script));
    }
}
