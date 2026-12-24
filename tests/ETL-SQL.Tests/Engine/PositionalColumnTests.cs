using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>
/// INSERT ... SELECT, UNION ALL and recursive CTEs matched columns by name first, so a query with the same names in
/// another order put values in the wrong columns (#352). They use the position, as documented.
/// </summary>
public class PositionalColumnTests
{
    private const string Setup =
        "CREATE TABLE #t (a INT, b INT); INSERT INTO #t VALUES (1, 10), (2, 20); CREATE TABLE #x (a INT, b INT); ";

    [Theory]
    [InlineData("INSERT INTO #x (a, b) SELECT b, a FROM #t; SELECT * FROM #x", "a,b: 10,1 | 20,2")]
    [InlineData("INSERT INTO #x SELECT b, a FROM #t; SELECT * FROM #x", "a,b: 10,1 | 20,2")]
    [InlineData("INSERT INTO #x (b, a) SELECT a, b FROM #t; SELECT * FROM #x", "a,b: 10,1 | 20,2")]
    [InlineData("INSERT INTO #x (b) SELECT a FROM #t; SELECT * FROM #x", "a,b: null,1 | null,2")]
    [InlineData("SELECT a, b FROM #t UNION ALL SELECT b, a FROM #t", "a,b: 1,10 | 10,1 | 2,20 | 20,2")]
    [InlineData("SELECT a, b FROM #t UNION SELECT b, a FROM #t", "a,b: 1,10 | 10,1 | 2,20 | 20,2")]
    [InlineData("SELECT a, b FROM #t UNION ALL BY NAME SELECT b, a FROM #t", "a,b: 1,10 | 1,10 | 2,20 | 2,20")]
    [InlineData("WITH RECURSIVE q(a, b) AS (SELECT 1 AS a, 100 AS b UNION ALL SELECT q.b AS b, q.a + 1 AS a FROM q WHERE q.a < 3) SELECT * FROM q", "a,b: 1,100 | 100,2")]
    public Task Columns_are_matched_by_position(string query, string expected)
        => QueryResultText.AssertEverywhereAsync(Setup + query, expected);

    [Fact]
    public Task Omitted_columns_get_their_default()
        => QueryResultText.AssertEverywhereAsync(
            Setup + "CREATE TABLE #d (a INT, b INT NOT NULL DEFAULT 7, c INT); INSERT INTO #d (c, a) SELECT b, a FROM #t; INSERT INTO #d (a) VALUES (3); SELECT * FROM #d",
            "a,b,c: 1,7,10 | 2,7,20 | 3,7,null");

    [Theory]
    [InlineData("INSERT INTO #x SELECT a FROM #t", "INSERT INTO #x: the query returns 1 column(s), but 2 are needed")]
    [InlineData("INSERT INTO #x SELECT a, b, a + b AS c FROM #t", "INSERT INTO #x: the query returns 3 column(s), but 2 are needed")]
    [InlineData("SELECT a, b FROM #t UNION ALL SELECT a FROM #t", "UNION ALL: the query returns 1 column(s), but 2 are needed")]
    [InlineData("SELECT a, b FROM #t UNION SELECT a FROM #t", "UNION: the query returns 1 column(s), but 2 are needed")]
    [InlineData("SELECT a, b, a + b AS c INTO #x FROM #t", "INTO #x: the table exists and has no column 'c'")]
    public async Task A_column_without_a_place_is_an_error(string query, string expected)
        => Assert.Contains(expected, await QueryResultText.ErrorAsync(Setup + query));

    [Fact]
    public async Task A_refused_insert_or_into_changes_nothing()
    {
        const string attempt = "INSERT INTO #x VALUES (7, 8); BEGIN TRY {0}; END TRY BEGIN CATCH PRINT 'refused'; END CATCH; SELECT * FROM #x";
        foreach (var statement in new[] { "INSERT INTO #x SELECT a FROM #t", "SELECT a, b, a + b AS c INTO #x FROM #t" })
            Assert.Equal("a,b: 7,8", await QueryResultText.RunAsync(Setup + attempt.Replace("{0}", statement)));
    }

    [Fact]
    public async Task Select_into_an_existing_table_matches_by_name()
        => Assert.Equal("a,b: 1,10 | 2,20", await QueryResultText.RunAsync(Setup + "SELECT b, a INTO #x FROM #t; SELECT * FROM #x"));

    [Theory]
    [InlineData("INSERT INTO #x SELECT b, a FROM #t", true)]
    [InlineData("INSERT INTO #x SELECT a, b FROM #t", false)]
    [InlineData("INSERT INTO #x SELECT a AS p, b AS q FROM #t", false)]
    public async Task The_same_names_in_another_order_give_a_warning(string statement, bool warns)
    {
        var log = new List<string>();
        await QueryResultText.RunAsync(Setup + statement + "; SELECT 1 AS done", log: log);
        Assert.Equal(warns, log.Any(line => line.Contains("'b' goes into 'a'")));
    }
}
