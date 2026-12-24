namespace ETL_SQL.Tests.Engine;

/// <summary>#389: a second CREATE TABLE replaced the table, and its rows were lost.</summary>
public class ExistingTableTests
{
    [Theory]
    [InlineData("#a")]
    [InlineData("@a")]
    [InlineData("a")]
    public async Task A_second_create_is_an_error_and_keeps_the_rows(string table)
    {
        var script = $"CREATE TABLE {table} (x INT); INSERT INTO {table} VALUES (1); ";
        Assert.Contains($"The table {table} exists.", await QueryResultText.ErrorAsync(script + $"CREATE TABLE {table} (x INT);"));
        await QueryResultText.AssertEverywhereAsync(
            script + $"BEGIN TRY CREATE TABLE {table} (y INT); END TRY BEGIN CATCH PRINT 'refused'; END CATCH; SELECT x FROM {table};", "x: 1");
    }

    [Fact]
    public async Task A_table_from_select_into_is_kept_too() =>
        Assert.Contains("The table #a exists.", await QueryResultText.ErrorAsync("SELECT 1 AS x INTO #a; CREATE TABLE #a (x INT);"));

    [Theory]
    [InlineData("CREATE OR REPLACE TABLE {0} (y INT); INSERT INTO {0} VALUES (2); SELECT * FROM {0};", "y: 2")]
    [InlineData("DROP TABLE {0}; CREATE TABLE {0} (y INT); INSERT INTO {0} VALUES (2); SELECT * FROM {0};", "y: 2")]
    [InlineData("DROP TABLE IF EXISTS {0}; CREATE TABLE {0} (y INT); INSERT INTO {0} VALUES (2); SELECT * FROM {0};", "y: 2")]
    [InlineData("CREATE TABLE IF NOT EXISTS {0} (x INT); SELECT * FROM {0};", "x: 1")]
    public async Task The_other_ways_work(string script, string expected)
    {
        foreach (var table in new[] { "#a", "@a", "a" })
            await QueryResultText.AssertEverywhereAsync($"CREATE TABLE {table} (x INT); INSERT INTO {table} VALUES (1); " + string.Format(script, table), expected);
    }

    [Theory]
    [InlineData("CREATE PROCEDURE p AS BEGIN CREATE OR REPLACE TABLE #w (x INT); INSERT INTO #w VALUES (1); END; EXEC p; EXEC p; SELECT * FROM #w;", "x: 1")]
    [InlineData("CREATE FUNCTION f() RETURNS INT AS BEGIN CREATE OR REPLACE TABLE #w (x INT); INSERT INTO #w VALUES (1); RETURN (SELECT COUNT(*) FROM #w); END; SELECT f() AS a, f() AS b;", "a,b: 1,1")]
    [InlineData("DECLARE @i INT = 0; WHILE @i < 2 BEGIN CREATE OR REPLACE TABLE #w (x INT); INSERT INTO #w VALUES (@i); SET @i = @i + 1; END; SELECT * FROM #w;", "x: 1")]
    public Task Repeated_code_can_replace_its_table(string script, string expected) => QueryResultText.AssertEverywhereAsync(script, expected);
}
