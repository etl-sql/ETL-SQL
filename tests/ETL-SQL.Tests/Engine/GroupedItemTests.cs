using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>
/// An expression over a group key, an ungrouped column, an unknown function and any other error in a grouped query all
/// returned NULL (#360).
/// </summary>
public class GroupedItemTests
{
    private const string Rows =
        "DECLARE @x INT = 5; CREATE TABLE #t (id INT, s STRING); INSERT INTO #t VALUES (1, 'a'), (2, 'b'), (2, 'b'); ";

    [Theory]
    [InlineData("STRPOS('abc', 'b')", "STRPOS")]
    [InlineData("SEQUENCE(1, 1)", "SEQUENCE")]
    [InlineData("SOURCE_MIN(1)", "SOURCE_MIN")]
    [InlineData("SOURCE_MAX(1)", "SOURCE_MAX")]
    public async Task ContextualNamesAreNotLocalScalars(string expression, string name)
    {
        Assert.Contains("Unknown function: " + name, await QueryResultText.ErrorAsync($"SELECT {expression} AS x"));
    }

    [Theory]
    [InlineData("SELECT TOTAL(id), LIST_AGG(s, '/'), GROUP_CONCAT(s) FROM #t", "5,a/b/b,a,b,b")]
    [InlineData("SELECT TOTAL(id), SUM(id) FROM #t WHERE id = 0", "0,null")]
    [InlineData("SELECT UPPER(s) AS u, COUNT(*) AS n FROM #t GROUP BY s ORDER BY u", "A,1 | B,2")]
    [InlineData("SELECT id + 1 AS k, COUNT(*) AS n FROM #t GROUP BY id ORDER BY k", "2,1 | 3,2")]
    [InlineData("SELECT (id + 1) * 2 AS k FROM #t GROUP BY id + 1 ORDER BY k", "4 | 6")]
    [InlineData("SELECT CASE WHEN s = 'a' THEN 'yes' ELSE 'no' END AS k FROM #t GROUP BY s ORDER BY k", "no | yes")]
    [InlineData("SELECT id * SUM(id) AS k FROM #t GROUP BY id ORDER BY k", "1 | 8")]
    [InlineData("SELECT q.s || '!' AS u FROM #t q GROUP BY q.s ORDER BY u", "a! | b!")]
    [InlineData("SELECT s AS a, t.id AS b FROM #t t GROUP BY t.s, id ORDER BY a", "a,1 | b,2")]
    [InlineData("SELECT @x + id AS k FROM #t GROUP BY id ORDER BY k", "6 | 7")]
    [InlineData("SELECT id + 1 AS k, k * 2 AS m FROM #t GROUP BY k ORDER BY k", "2,4 | 3,6")]
    [InlineData("SELECT 7 AS k, COUNT(*) AS n FROM #t", "7,3")]
    [InlineData("SELECT (SELECT MAX(b.id) FROM #t b WHERE b.s = a.s) AS m FROM #t a GROUP BY a.s ORDER BY m", "1 | 2")]
    [InlineData("SELECT UPPER(s) AS u, id, GROUPING(id) AS g, COUNT(*) AS n FROM #t GROUP BY ROLLUP (s, id) ORDER BY n, g, u",
        "A,1,0,1 | A,null,1,1 | B,2,0,2 | B,null,1,2 | null,null,1,3")]
    [InlineData("SELECT TOTAL(id) OVER () AS x, LIST_AGG(s, ',') OVER () AS y FROM #t", "5,a,b,b | 5,a,b,b | 5,a,b,b")]
    // Positions and aliases in ROLLUP, CUBE and GROUPING SETS.
    [InlineData("SELECT id % 2 AS x, COUNT(*) AS n FROM #t GROUP BY GROUPING SETS ((1), (x), (id % 2)) ORDER BY x", "0,2 | 0,2 | 0,2 | 1,1 | 1,1 | 1,1")]
    [InlineData("SELECT id % 2 AS x, COUNT(*) AS n, GROUPING(x) AS g FROM #t GROUP BY ROLLUP (1) ORDER BY g, x", "0,2,0 | 1,1,0 | null,3,1")]
    public async Task A_select_item_can_use_the_group_keys(string query, string expected)
    {
        foreach (var byColumn in new[] { false, true })
            foreach (var spill in new[] { "", QueryResultText.Spill })
            {
                var result = await QueryResultText.RunAsync(spill + Rows + query, sorted: false, byColumn);
                Assert.Equal(expected, result[(result.IndexOf(": ", StringComparison.Ordinal) + 2)..]);
            }
    }

    [Theory]
    [InlineData("SELECT id, s FROM #t GROUP BY id", "Column 's' is not in GROUP BY")]
    [InlineData("SELECT id, UPPER(s) AS x FROM #t GROUP BY id", "Column 's' is not in GROUP BY")]
    [InlineData("SELECT s, COUNT(*) AS n FROM #t", "Column 's' is not in GROUP BY")]
    [InlineData("SELECT s, COUNT(*) AS n FROM #t WHERE 1 = 0", "Column 's' is not in GROUP BY")]
    [InlineData("SELECT id, 1 / 0 AS x FROM #t GROUP BY id", "Divide by zero")]
    [InlineData("SELECT NOSUCH(id) AS x FROM #t GROUP BY id", "Unknown function: NOSUCH")]
    [InlineData("SELECT NOSUCH(id) OVER (ORDER BY id) AS x FROM #t", "Unknown aggregate or window function: NOSUCH")]
    [InlineData("SELECT UPPER(s) OVER (ORDER BY id) AS x FROM #t", "UPPER is not an aggregate or window function")]
    public async Task A_mistake_in_a_grouped_query_is_an_error(string query, string expected)
    {
        Assert.Contains(expected, await QueryResultText.ErrorAsync(Rows + query));
        Assert.Contains(expected, await QueryResultText.ErrorAsync(QueryResultText.Spill + Rows + query));
    }
}
