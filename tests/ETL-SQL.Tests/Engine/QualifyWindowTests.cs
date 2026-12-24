using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>
/// A window function that stands only in QUALIFY gave no rows (#354). A grouped
/// query with a window function skipped its GROUP BY when it spilled (#355).
/// </summary>
public class QualifyWindowTests
{
    private const string Setup =
        "CREATE TABLE #t (id INT, g INT, v INT); INSERT INTO #t VALUES (1, 1, 5), (2, 1, 6), (3, 2, 7), (4, 2, 8); "
        + "CREATE TABLE #b (id INT, q INT); INSERT INTO #b VALUES (1, 10), (2, 20), (3, 30), (4, 40); ";

    [Theory]
    [InlineData("SELECT id, v FROM #t QUALIFY ROW_NUMBER() OVER (ORDER BY v DESC) <= 2", "id,v: 3,7 | 4,8")]
    [InlineData("SELECT id FROM #t QUALIFY ROW_NUMBER() OVER (PARTITION BY g ORDER BY v DESC) = 1", "id: 2 | 4")]
    [InlineData("SELECT id FROM #t WHERE v < 8 QUALIFY ROW_NUMBER() OVER (PARTITION BY g ORDER BY v DESC) = 1", "id: 2 | 3")]
    [InlineData("SELECT id, SUM(v) OVER (PARTITION BY g) AS s FROM #t QUALIFY ROW_NUMBER() OVER (ORDER BY v DESC) <= 2", "id,s: 3,15 | 4,15")]
    [InlineData("SELECT id FROM #t QUALIFY ROW_NUMBER() OVER (ORDER BY v) BETWEEN 2 AND 3", "id: 2 | 3")]
    [InlineData("SELECT id FROM #t QUALIFY v = MAX(v) OVER (PARTITION BY g)", "id: 2 | 4")]
    [InlineData("SELECT * FROM #t QUALIFY ROW_NUMBER() OVER (ORDER BY v DESC) = 1", "id,g,v: 4,2,8")]
    [InlineData("SELECT DISTINCT g FROM #t QUALIFY ROW_NUMBER() OVER (ORDER BY v DESC) <= 3", "g: 1 | 2")]
    [InlineData("SELECT TOP 1 id FROM #t QUALIFY ROW_NUMBER() OVER (ORDER BY v DESC) <= 3 ORDER BY v", "id: 2")]
    [InlineData("SELECT t.id, b.q FROM #t t JOIN #b b ON t.id = b.id QUALIFY ROW_NUMBER() OVER (PARTITION BY t.g ORDER BY t.v DESC) = 1", "id,q: 2,20 | 4,40")]
    public Task Qualify_calculates_its_own_window(string query, string expected)
        => QueryResultText.AssertEverywhereAsync(Setup + query, expected);

    [Theory]
    [InlineData("SELECT g, SUM(v) AS s FROM #t GROUP BY g QUALIFY ROW_NUMBER() OVER (ORDER BY SUM(v) DESC) = 1", "g,s: 2,15")]
    [InlineData("SELECT g FROM #t GROUP BY g QUALIFY ROW_NUMBER() OVER (ORDER BY SUM(v) DESC) = 1", "g: 2")]
    [InlineData("SELECT g, MAX(v) AS m FROM #t GROUP BY g QUALIFY RANK() OVER (ORDER BY SUM(v)) = 1", "g,m: 1,6")]
    [InlineData("SELECT g, COUNT(*) AS n FROM #t GROUP BY g HAVING SUM(v) > 1 QUALIFY ROW_NUMBER() OVER (ORDER BY g DESC) = 1", "g,n: 2,2")]
    [InlineData("SELECT g, SUM(v) AS s, ROW_NUMBER() OVER (ORDER BY SUM(v) DESC) AS rn FROM #t GROUP BY g QUALIFY rn = 1", "g,s,rn: 2,15,1")]
    [InlineData("SELECT DISTINCT g FROM #t GROUP BY g QUALIFY ROW_NUMBER() OVER (ORDER BY SUM(v) DESC) = 1", "g: 2")]
    [InlineData("SELECT g, MAX(v) AS m INTO #x FROM #t GROUP BY g QUALIFY RANK() OVER (ORDER BY SUM(v) DESC) = 1; SELECT * FROM #x", "g,m: 2,8")]
    public Task Qualify_can_use_an_aggregate_of_the_group(string query, string expected)
        => QueryResultText.AssertEverywhereAsync(Setup + query, expected);

    [Theory]
    [InlineData("SELECT g, ROW_NUMBER() OVER (ORDER BY g) AS rn FROM #t GROUP BY g", "g,rn: 1,1 | 2,2")]
    [InlineData("SELECT g, ROW_NUMBER() OVER (ORDER BY SUM(v) DESC) AS rn FROM #t GROUP BY g", "g,rn: 1,2 | 2,1")]
    [InlineData("SELECT g, id, ROW_NUMBER() OVER (PARTITION BY g ORDER BY id) AS rn FROM #t GROUP BY g, id", "g,id,rn: 1,1,1 | 1,2,2 | 2,3,1 | 2,4,2")]
    [InlineData("SELECT g, SUM(SUM(v)) OVER (ORDER BY g) AS running FROM #t GROUP BY g", "g,running: 1,11 | 2,26")]
    public Task Grouping_comes_before_the_window(string query, string expected)
        => QueryResultText.AssertEverywhereAsync(Setup + query, expected);
}
