namespace ETL_SQL.Tests.Engine;

/// <summary>An unknown function is an error, also when no row reaches it (#391).</summary>
public class UnknownFunctionTests
{
    private const string Setup = "CREATE TABLE #t (a INT, b INT); INSERT INTO #t VALUES (1, 10), (2, 20), (3, NULL); ";

    [Theory]
    [InlineData("SELECT NO_SUCH(a) AS n FROM #t WHERE a > 100;")]
    [InlineData("SELECT COUNT_IF(a > 1) AS n FROM #t WHERE a > 100;")]
    [InlineData("SELECT NO_SUCH(a) AS n INTO #x FROM #t WHERE a > 100;")]
    [InlineData("SELECT a FROM #t WHERE a > 100 AND NO_SUCH(a) = 1;")]
    [InlineData("SELECT CASE WHEN a > 100 THEN NO_SUCH(a) ELSE a END AS n FROM #t;")]
    [InlineData("SELECT a FROM #t WHERE a IN (SELECT NO_SUCH(a) FROM #t WHERE a > 100);")]
    [InlineData("WITH c AS (SELECT NO_SUCH(a) AS n FROM #t WHERE a > 100) SELECT n FROM c;")]
    [InlineData("SELECT a FROM #t WHERE a > 100 UNION ALL SELECT NO_SUCH(a) FROM #t WHERE a > 100;")]
    [InlineData("INSERT INTO #t SELECT NO_SUCH(a), 1 FROM #t WHERE a > 100;")]
    [InlineData("UPDATE #t SET a = NO_SUCH(a) WHERE a > 100;")]
    [InlineData("DELETE FROM #t WHERE a > 100 AND NO_SUCH(a) = 1;")]
    [InlineData("MERGE INTO #t AS t USING (SELECT 1 AS a WHERE 1 = 0) AS s ON t.a = s.a WHEN MATCHED THEN UPDATE SET b = NO_SUCH(s.a);")]
    [InlineData("SELECT * FROM NO_SUCH(1) AS f WHERE 1 = 0;")]
    [InlineData("SELECT * FROM GENERATE_SERIES(1, NO_SUCH(2)) AS f WHERE 1 = 0;")]
    public async Task Is_refused_without_rows(string statement) =>
        Assert.Contains("Unknown function: ", await QueryResultText.ErrorAsync(Setup + statement));

    [Theory]
    [InlineData("CREATE FUNCTION twice(@x INT) RETURNS INT AS BEGIN RETURN @x * 2; END; SELECT twice(a) AS n FROM #t WHERE a = 2;", "n: 4")]
    [InlineData("SELECT CHAR_LENGTH('ab') AS n, OCTET_LENGTH('ab') AS o WHERE CURRENT_DATE <= CURRENT_TIMESTAMP;", "n,o: 2,2")]
    [InlineData("SELECT a, ROW_NUMBER() OVER (ORDER BY a DESC) AS n FROM #t WHERE a = 1;", "a,n: 1,1")]
    [InlineData("SELECT STDEV(a) AS s, STRING_AGG(a, ',') AS l FROM #t;", "s,l: 1,1,2,3")]
    public async Task Known_functions_still_work(string statement, string expected) =>
        Assert.Equal(expected, await QueryResultText.RunAsync(Setup + statement));

    [Theory]
    [InlineData("ANY")]
    [InlineData("SOME")]
    [InlineData("EVERY")]
    public async Task A_list_is_no_condition(string function) =>
        Assert.Contains($"{function} needs a condition", await QueryResultText.ErrorAsync($"SELECT 2 = {function}([1, 2, 3]) AS r;"));

    [Theory]
    [InlineData("CAST('11:30' AS TIME)", "11:30:00")]
    [InlineData("CAST(CAST('11:30:15.5' AS TIME) AS TIME)", "11:30:15.5000000")]
    [InlineData("CAST(CAST('2026-01-02 03:04:05' AS DATETIME) AS TIME)", "03:04:05")]
    [InlineData("TRY_CAST('11' AS TIME)", "")]
    public async Task Time_needs_hours_and_minutes(string expression, string expected) =>
        Assert.Equal(expected, await QueryResultText.RunAsync($"SELECT COALESCE(CAST({expression} AS VARCHAR(30)), '') AS r;") is var text ? text["r: ".Length..] : "");

    [Fact]
    public async Task Time_without_colon_is_refused() =>
        Assert.Contains("The value is not a time", await QueryResultText.ErrorAsync("SELECT CAST('11' AS TIME) AS r;"));
}
