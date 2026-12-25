namespace ETL_SQL.Tests.Engine;

/// <summary>CAST and column types ignored precision, scale and length, and accepted an unknown type name (#375).</summary>
public class TypeLimitTests
{
    [Theory]
    [InlineData("CAST('123.456' AS DECIMAL(5,2))", "123.46")]
    [InlineData("CAST(-2.5 AS DECIMAL(5,0))", "-3")]
    [InlineData("CAST(2.345 AS NUMERIC(5, 2))", "2.35")]
    [InlineData("CAST(0.123 AS DECIMAL(2,2))", "0.12")]
    [InlineData("CONVERT(DECIMAL(5,1), 12.55)", "12.6")]
    [InlineData("CAST('abcdef' AS VARCHAR(3))", "abc")]
    [InlineData("CAST(12345 AS CHAR(2))", "12")]
    [InlineData("CONVERT(NVARCHAR(3), 'abcdef')", "abc")]
    [InlineData("CAST('abcdef' AS VARCHAR(MAX))", "abcdef")]
    [InlineData("CAST(CAST('0x010203' AS VARBINARY(2)) AS VARCHAR(20))", "0x0102")]
    [InlineData("CAST(123 AS INT(3))", "123")]
    [InlineData("TRY_CAST(1234567 AS DECIMAL(5,0))", "null")]
    [InlineData("TRY_CAST(999.5 AS DECIMAL(3,0))", "null")]
    [InlineData("TRY_CAST(12345 AS INT(3))", "null")]
    [InlineData("TRY_CAST(NULL AS DECIMAL(5,2))", "null")]
    public async Task Cast_applies_the_limits_of_the_type(string expression, string expected)
    {
        Assert.Equal("r: " + expected, await QueryResultText.RunAsync($"SELECT {expression} AS r;"));
        Assert.Equal("r: " + expected, await QueryResultText.RunAsync($"SELECT 1 AS k INTO #t; SELECT {expression} AS r FROM #t;"));
    }

    [Theory]
    [InlineData("SELECT CAST(1234567 AS DECIMAL(5,0)) AS r;", "more than 5 digit(s) before the decimal point")]
    [InlineData("SELECT CAST(0.995 AS DECIMAL(2,2)) AS r;", "DECIMAL(2,2) cannot hold")]
    [InlineData("SELECT CAST(1 AS DECIMAL(2,5)) AS r;", "the scale between 0 and the precision")]
    [InlineData("SELECT CAST(12345 AS INT(3)) AS r;", "the type does not allow it")]
    [InlineData("SELECT CAST('abc' AS NOSUCH) AS r;", "Unknown type 'NOSUCH'")]
    [InlineData("SELECT CAST('a' AS CHAR(8001)) AS r;", "at most 8000")]
    [InlineData("SELECT TRY_CAST('a' AS nchar(8001)) AS r;", "at most 8000")]
    [InlineData("DECLARE @x CHAR(8001);", "at most 8000")]
    [InlineData("CREATE TABLE #t (a CHAR(8001));", "at most 8000")]
    [InlineData("SELECT CAST(NULL AS NOSUCH) AS r;", "Unknown type 'NOSUCH'")]
    [InlineData("SELECT TRY_CAST('abc' AS NOSUCH) AS r;", "Unknown type 'NOSUCH'")]
    [InlineData("SELECT TRY_CONVERT(NOSUCH, 'abc') AS r;", "Unknown type 'NOSUCH'")]
    [InlineData("DECLARE @x NOSUCH = 1;", "Unknown type 'NOSUCH'")]
    [InlineData("CREATE TABLE #t (a NOSUCH);", "Unknown type 'NOSUCH'")]
    [InlineData("CREATE TABLE #t (a INT); ALTER TABLE #t ADD b NOSUCH;", "Unknown type 'NOSUCH'")]
    public async Task A_value_or_type_that_does_not_fit_is_an_error(string script, string expected) =>
        Assert.Contains(expected, await QueryResultText.ErrorAsync(script));

    [Fact]
    public Task A_column_rounds_to_its_scale() => QueryResultText.AssertEverywhereAsync(
        "CREATE TABLE #t (id INT, d DECIMAL(5,1), n NUMERIC(6,3)); INSERT INTO #t VALUES (1, 12.55, 1.23456), (2, -0.05, 2); "
        + "INSERT INTO #t SELECT id + 2, d + 0.05, n FROM #t; UPDATE #t SET n = 0.0005 WHERE id = 2; SELECT id, d * 10 AS d, n * 1000 AS n FROM #t;",
        "id,d,n: 1,126.0,1235.000 | 2,-1.0,1.000 | 3,127.0,1235.000 | 4,-1.0,2000.0");

    [Theory]
    [InlineData("INSERT INTO #t VALUES (1, 'a', 12345)")]
    [InlineData("INSERT INTO #t VALUES (1, 'abcdef', 1)")]
    [InlineData("INSERT INTO #t SELECT 1, 'abcdef', 1")]
    [InlineData("INSERT INTO #t SELECT 1, 'a', 12345")]
    [InlineData("INSERT INTO #t VALUES (1000, 'a', 1)")]
    [InlineData("INSERT INTO #t SELECT 1000, 'a', 1")]
    [InlineData("INSERT INTO #t SELECT id, s, d FROM #u")]
    [InlineData("UPDATE #t SET s = 'abcdef' WHERE id = 0")]
    [InlineData("UPDATE #t SET s = s || 'd' WHERE id = 0")]
    [InlineData("UPDATE #t SET d = d * 10 WHERE id = 0")]
    public async Task A_column_refuses_a_value_that_does_not_fit(string insert)
    {
        foreach (var byColumn in new[] { false, true })
        {
            var script = "CREATE TABLE #u (id INT(3), s VARCHAR(9), d DECIMAL(5,1)); INSERT INTO #u VALUES (1, 'abcdef', 1); "
                + "CREATE TABLE #t (id INT(3), s VARCHAR(3), d DECIMAL(5,1)); INSERT INTO #t VALUES (0, 'abc', 9999.9); "
                + $"BEGIN TRY {insert}; END TRY BEGIN CATCH PRINT 'refused'; END CATCH; SELECT id, s, d FROM #t;";
            Assert.Equal("id,s,d: 0,abc,9999.9", await QueryResultText.RunAsync(script, byColumn: byColumn));
        }
    }

    [Fact]
    public Task Truncate_string_cuts_the_text() => QueryResultText.AssertEverywhereAsync(
        "SET TRUNCATE_STRING ON; CREATE TABLE #t (s VARCHAR(3)); INSERT INTO #t VALUES ('abcdef'); INSERT INTO #t SELECT 'xyz1'; SELECT s FROM #t;",
        "s: abc | xyz");

    [Theory]
    [InlineData("DECLARE @t TABLE; SELECT 1 AS r;")]
    [InlineData("DECLARE @l LIST(INT) = (1, 2); SELECT 1 AS r;")]
    [InlineData("DECLARE @m MINMAX(INT) = (1, 2); SELECT 1 AS r;")]
    [InlineData("DECLARE @s SECRET = 'x'; SELECT 1 AS r;")]
    [InlineData("DECLARE @s ANY = 1; SELECT @s AS r;")]
    [InlineData("SELECT CAST(1 AS sql_variant) AS r;")]
    [InlineData("CREATE TABLE #t (r INT(5,+) IDENTITY, v INT); INSERT INTO #t VALUES (9); SELECT r FROM #t;")]
    public async Task A_known_type_is_accepted(string script) => Assert.Equal("r: 1", await QueryResultText.RunAsync(script));

    [Fact]
    public async Task A_variable_rounds_to_its_scale() =>
        Assert.Equal("d: 12.6", await QueryResultText.RunAsync("DECLARE @d DECIMAL(5,1) = 12.55; SELECT @d AS d;"));
}
