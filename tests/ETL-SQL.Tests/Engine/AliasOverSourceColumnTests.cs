using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>
/// An output column with the name of another source column had the value of the source column after a window function, and
/// <c>ORDER BY</c> used the source column for a sort on disk (#428). More cases are in <c>alias_over_source_column.test</c>.
/// </summary>
[Trait("CompatBreak", "0.24")]
public sealed class AliasOverSourceColumnTests
{
    private const string Setup = "CREATE TABLE #t (k INT, w INT); INSERT INTO #t VALUES (3, 10), (2, 20), (1, 30); ";

    [Theory]
    [InlineData("SELECT w AS k, ROW_NUMBER() OVER (ORDER BY #t.k) AS n FROM #t ORDER BY n", "k,n: 30,1 | 20,2 | 10,3")]
    [InlineData("SELECT w AS k FROM #t QUALIFY ROW_NUMBER() OVER (ORDER BY #t.k) = 1", "k: 30")]
    [InlineData("SELECT w AS k FROM #t ORDER BY k", "k: 10 | 20 | 30")]
    [InlineData("SELECT k FROM #t ORDER BY RANK() OVER (ORDER BY w DESC)", "k: 1 | 2 | 3")]
    public Task The_output_column_has_its_own_value(string query, string expected)
        => QueryResultText.AssertEverywhereAsync(Setup + query, expected, sorted: false);
}
