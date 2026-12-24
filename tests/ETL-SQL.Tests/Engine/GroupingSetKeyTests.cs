namespace ETL_SQL.Tests.Engine;

/// <summary>The keys and the total row of GROUPING SETS, in memory and on disk (#392).</summary>
public class GroupingSetKeyTests
{
    private const string Setup = "CREATE TABLE #t (a INT, b INT); INSERT INTO #t VALUES (1, 10), (2, 20), (2, 20); ";

    [Theory]
    [InlineData("SELECT a, COUNT(*) AS c FROM #t t GROUP BY GROUPING SETS ((a), (t.a)) ORDER BY 1;", "a,c: 1,1 | 1,1 | 2,2 | 2,2")]
    [InlineData("SELECT t.a, t.b, COUNT(*) AS c FROM #t t GROUP BY GROUPING SETS ((a), (t.b)) ORDER BY 3, 1, 2;", "a,b,c: 1,null,1 | 2,null,2 | null,10,1 | null,20,2")]
    [InlineData("SELECT b AS a, COUNT(*) AS c FROM #t GROUP BY GROUPING SETS ((b), ()) ORDER BY 2, 1;", "a,c: 10,1 | 20,2 | null,3")]
    [InlineData("SELECT a + 1 AS n, GROUPING(a) AS g, SUM(b) AS s FROM #t GROUP BY ROLLUP (a) ORDER BY 2, 1;", "n,g,s: 2,0,10 | 3,0,40 | null,1,50")]
    [InlineData("SELECT GROUPING(a) AS g FROM #t WHERE 1 = 0 GROUP BY GROUPING SETS ((a), ());", "g: 1")]
    [InlineData("SELECT a, COUNT(*) AS c FROM #t WHERE 1 = 0 GROUP BY ROLLUP (a);", "a,c: null,0")]
    [InlineData("SELECT a, b, SUM(b) AS s FROM #t WHERE 1 = 0 GROUP BY CUBE (a, b);", "a,b,s: null,null,null")]
    [InlineData("SELECT a, COUNT(*) AS c FROM #t WHERE 1 = 0 GROUP BY GROUPING SETS ((a), (b));", "a,c: ")]
    [InlineData("SELECT a, COUNT(*) AS c FROM #t WHERE 1 = 0 GROUP BY ROLLUP (a) HAVING COUNT(*) > 0;", "a,c: ")]
    public Task Same_answer_in_memory_and_on_disk(string query, string expected) =>
        QueryResultText.AssertEverywhereAsync(Setup + query, expected);
}
