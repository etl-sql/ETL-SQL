namespace ETL_SQL.Tests.Engine;

/// <summary>GROUP BY and HAVING use a column before a select item with the same alias, as other databases do (#396).</summary>
public class GroupByColumnNameTests
{
    private const string Setup = "CREATE TABLE #x (a INT, x INT); INSERT INTO #x VALUES (1,10), (1,20), (2,20), (2,30), (3,5); ";

    [Theory]
    [InlineData("SELECT a % 2 AS a, COUNT(*) AS c FROM #x GROUP BY a;", "a,c: 0,2 | 1,1 | 1,2")]
    [InlineData("SELECT a % 2 AS a, COUNT(*) AS c FROM #x GROUP BY 1;", "a,c: 0,2 | 1,3")]
    [InlineData("SELECT a % 2 AS a, COUNT(*) AS c FROM #x GROUP BY a % 2;", "a,c: 0,2 | 1,3")]
    [InlineData("SELECT a % 2 AS a, COUNT(*) AS c FROM #x GROUP BY ALL;", "a,c: 0,2 | 1,3")]
    [InlineData("SELECT a % 2 AS b, COUNT(*) AS c FROM #x GROUP BY b;", "b,c: 0,2 | 1,3")]
    [InlineData("SELECT a + 1 AS a, COUNT(*) AS c FROM #x GROUP BY a HAVING a = 1;", "a,c: 2,2")]
    [InlineData("SELECT SUM(x) AS a FROM #x GROUP BY a;", "a: 30 | 5 | 50")]
    [InlineData("SELECT SUM(x) AS a FROM #x GROUP BY a HAVING a = 3;", "a: 5")]
    [InlineData("SELECT a AS x, x AS a, COUNT(*) AS c FROM #x GROUP BY a, x HAVING a = 3;", "x,a,c: 3,5,1")]
    [InlineData("SELECT a, SUM(x) AS x FROM #x GROUP BY a HAVING x > 40;", "a,x: 2,50")]
    [InlineData("SELECT a + 1 AS b, COUNT(*) AS c FROM #x GROUP BY b HAVING b = 2;", "b,c: 2,2")]
    [InlineData("SELECT 5 - a AS a, COUNT(*) AS c FROM #x GROUP BY ROLLUP (a);", "a,c: 2,1 | 3,2 | 4,2 | null,5")]
    [InlineData("SELECT COALESCE(a, 0) AS a, COUNT(*) AS c FROM #x GROUP BY ROLLUP (a) HAVING a IS NULL;", "a,c: 0,5")]
    [InlineData("SELECT a % 2 AS a, x % 2 AS x, COUNT(*) AS c FROM #x GROUP BY GROUPING SETS ((a), (x));", "a,x,c: 0,null,2 | 1,null,1 | 1,null,2 | null,0,1 | null,0,1 | null,0,2 | null,1,1")]
    [InlineData("SELECT t.a % 2 AS a, COUNT(*) AS c FROM #x t JOIN (SELECT a AS k, x AS y FROM #x) u ON t.x = u.y AND t.a = u.k GROUP BY a;", "a,c: 0,2 | 1,1 | 1,2")]
    [InlineData("SELECT q.a % 2 AS a, COUNT(*) AS c FROM (SELECT a FROM #x) q GROUP BY a;", "a,c: 0,2 | 1,1 | 1,2")]
    [InlineData("SELECT a % 2 AS a, COUNT(*) AS c FROM #x WHERE 1 = 0 GROUP BY a;", "a,c: ")]
    public Task The_column_comes_first(string query, string expected) =>
        QueryResultText.AssertEverywhereAsync(Setup + query, expected);

    [Fact]
    public async Task Order_by_still_uses_the_alias() =>
        Assert.Equal("a: 2 | 3 | 4", await QueryResultText.RunAsync(Setup + "SELECT 5 - a AS a FROM #x GROUP BY a ORDER BY a;", sorted: false));

    [Fact]
    public async Task Another_column_under_that_name_is_refused() =>
        Assert.Contains("Column 'x' is not in GROUP BY", await QueryResultText.ErrorAsync(Setup + "SELECT x AS a, COUNT(*) AS c FROM #x GROUP BY a;"));
}
