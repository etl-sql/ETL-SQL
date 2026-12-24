namespace ETL_SQL.Tests.Engine;

/// <summary>#386: an aggregate over an outer column in a subquery without FROM ran for each row.</summary>
public class OuterAggregateTests
{
    private const string Rows = "CREATE TABLE #t (p INT, g INT); INSERT INTO #t VALUES (1, 2), (3, 2), (5, 7); ";

    [Theory]
    [InlineData("SELECT (SELECT SUM(p)) AS c FROM #t;", "SUM(p)")]
    [InlineData("SELECT p, (SELECT MAX(#t.p) + 1) AS c FROM #t;", "MAX(")]
    [InlineData("SELECT g, (SELECT COUNT(p)) AS c FROM #t GROUP BY g;", "COUNT(p)")]
    [InlineData("SELECT p FROM #t WHERE EXISTS (SELECT 1 HAVING SUM(p) > 1);", "SUM(p)")]
    [InlineData("SELECT p FROM #t WHERE p IN (SELECT MAX(p));", "MAX(p)")]
    public async Task It_is_refused(string statement, string aggregate)
    {
        var error = await QueryResultText.ErrorAsync(Rows + statement);
        Assert.Contains(aggregate, error);
        Assert.Contains("'p' is a column of the outer query", error);
    }

    [Theory]
    [InlineData("SELECT p, (SELECT COUNT(*)) AS c FROM #t;", "p,c: 1,1 | 3,1 | 5,1")]
    [InlineData("DECLARE @d DATE = '2024-01-01'; SELECT p, (SELECT DAY(MAX(DATEADD(day, 1, @d)))) AS c FROM #t;", "p,c: 1,2 | 3,2 | 5,2")]
    [InlineData("SELECT p, (SELECT MAX(v) FROM (VALUES (p), (g)) AS x(v)) AS c FROM #t;", "p,c: 1,2 | 3,3 | 5,7")]
    [InlineData("SELECT p, (SELECT SUM(u.p) FROM #t AS u WHERE u.g = o.g) AS c FROM #t AS o;", "p,c: 1,4 | 3,4 | 5,5")]
    [InlineData("SELECT p, (SELECT p + 1) AS c FROM #t;", "p,c: 1,2 | 3,4 | 5,6")]
    public async Task Other_subqueries_still_run(string statement, string expected) =>
        await QueryResultText.AssertEverywhereAsync(Rows + statement, expected);
}
