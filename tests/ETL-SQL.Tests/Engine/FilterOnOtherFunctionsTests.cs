using Xunit;
using static ETL_SQL.Tests.Engine.QueryResultText;

namespace ETL_SQL.Tests.Engine;

/// <summary>FILTER was ignored for a function that is not an aggregate (#523).</summary>
[Trait("CompatBreak", "0.24")]
public class FilterOnOtherFunctionsTests
{
    private const string Empty = "CREATE TABLE #t (x INT, g VARCHAR(5)); ";
    private const string Rows = Empty + "INSERT INTO #t VALUES (1,'a'), (2,'a'), (3,'b'), (4,'b'); ";

    [Theory]
    [InlineData("ROW_NUMBER", "SELECT ROW_NUMBER() FILTER (WHERE x > 2) OVER (ORDER BY x) AS r FROM #t")]
    [InlineData("RANK", "SELECT RANK() FILTER (WHERE x > 2) OVER (ORDER BY x) AS r FROM #t")]
    [InlineData("NTILE", "SELECT NTILE(2) FILTER (WHERE x > 2) OVER (ORDER BY x) AS r FROM #t")]
    [InlineData("LAG", "SELECT LAG(x) FILTER (WHERE x <> 2) OVER (ORDER BY x) AS r FROM #t")]
    [InlineData("LEAD", "SELECT LEAD(x) FILTER (WHERE x <> 2) OVER w AS r FROM #t WINDOW w AS (ORDER BY x)")]
    [InlineData("FIRST_VALUE", "SELECT 1 + FIRST_VALUE(x) FILTER (WHERE x > 2) OVER (ORDER BY x) AS r FROM #t")]
    [InlineData("LAST_VALUE", "SELECT x FROM #t QUALIFY LAST_VALUE(x) FILTER (WHERE x > 2) OVER (ORDER BY x) = 3")]
    [InlineData("NTH_VALUE", "SELECT x FROM #t ORDER BY NTH_VALUE(x, 1) FILTER (WHERE x > 2) OVER (ORDER BY x)")]
    [InlineData("LAG", "SELECT g, LAG(SUM(x)) FILTER (WHERE g = 'a') OVER (ORDER BY g) AS r FROM #t GROUP BY g")]
    [InlineData("UPPER", "SELECT UPPER(g) FILTER (WHERE x > 2) AS r FROM #t")]
    [InlineData("UPPER", "SELECT SUM(LENGTH(UPPER(g) FILTER (WHERE x > 2))) AS r FROM #t")]
    [InlineData("ABS", "SELECT x FROM #t WHERE ABS(x) FILTER (WHERE x > 2) = 1")]
    [InlineData("ABS", "SELECT COUNT(*) AS n FROM #t GROUP BY ABS(x) FILTER (WHERE x > 2)")]
    [InlineData("ABS", "SELECT x FROM #t ORDER BY ABS(x) FILTER (WHERE x > 2)")]
    [InlineData("ABS", "SELECT a.x FROM #t a JOIN #t b ON ABS(a.x) FILTER (WHERE a.x > 2) = b.x")]
    public async Task AQueryIsRefusedForEveryTable(string function, string query)
    {
        foreach (var script in new[] { Rows + query, Spill + Rows + query, Empty + query })
            Assert.Contains($"{function} is not an aggregate function of ETL-SQL, so it cannot have FILTER.", await ErrorAsync(script));
    }

    [Theory]
    [InlineData("DECLARE @a VARCHAR(5) = UPPER('a') FILTER (WHERE 1 = 1); SELECT @a AS a")]
    [InlineData(Rows + "UPDATE #t SET g = UPPER(g) FILTER (WHERE x > 2); SELECT g FROM #t")]
    [InlineData("SELECT UPPER('a') FILTER (WHERE 1 = 2) AS a")]
    public async Task AnExpressionOutsideATableQueryIsRefused(string script) =>
        Assert.Contains("UPPER is not an aggregate function of ETL-SQL", await ErrorAsync(script));

    [Fact]
    public async Task AggregatesKeepTheirFilter()
    {
        await AssertEverywhereAsync(Rows + "SELECT g, SUM(x) FILTER (WHERE x > 1) AS s, COUNT(*) FILTER (WHERE ABS(x) = 4) AS n FROM #t GROUP BY g", "g,s,n: a,2,0 | b,7,1");
        await AssertEverywhereAsync(Rows + "SELECT x, SUM(x) FILTER (WHERE x <> 2) OVER (ORDER BY x) AS s FROM #t", "x,s: 1,1 | 2,1 | 3,4 | 4,8");
    }
}
