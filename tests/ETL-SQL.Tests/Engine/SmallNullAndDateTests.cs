namespace ETL_SQL.Tests.Engine;

/// <summary>#399</summary>
public class SmallNullAndDateTests
{
    [Theory]
    [InlineData("'a%' LIKE 'a!%' ESCAPE NULL")]
    [InlineData("'a%' NOT LIKE 'a!%' ESCAPE NULL")]
    [InlineData("LPAD('a', 3, NULL)")]
    [InlineData("RPAD('a', 3, NULL)")]
    [InlineData("TRY_CAST('1111-11' AS DATE)")]
    [InlineData("TRY_CAST('2026-05' AS DATETIME)")]
    [InlineData("TRY_CAST('5/2026' AS DATE)")]
    [InlineData("TRY_CAST('2026-05' AS DATETIMEOFFSET)")]
    [InlineData("TRY_CAST('1-2' AS DATE)")]
    [InlineData("TRY_CAST('2026-05 10:00' AS DATETIME)")]
    public async Task Gives_null(string expression) =>
        Assert.Equal("r: null", await QueryResultText.RunAsync($"SELECT {expression} AS r;"));

    [Theory]
    [InlineData("LPAD('a', 3)", "  a")]
    [InlineData("CAST(CAST('2026-05-01 10:00' AS DATETIME) AS VARCHAR(30))", "2026-05-01 10:00:00")]
    [InlineData("CAST(CAST('5 March 2026' AS DATE) AS VARCHAR(30))", "2026-03-05")]
    [InlineData("CAST(CAST('2026-05-01T10:00:00' AS DATETIME) AS VARCHAR(30))", "2026-05-01 10:00:00")]
    [InlineData("CAST(CAST('20260501' AS DATE) AS VARCHAR(30))", "2026-05-01")]
    public async Task Still_works(string expression, string expected) =>
        Assert.Equal("r: " + expected, await QueryResultText.RunAsync($"SELECT {expression} AS r;"));

    [Fact]
    public async Task A_year_and_month_is_no_date()
    {
        var error = await QueryResultText.ErrorAsync("SELECT CAST('2026-05' AS DATE) AS r;");
        Assert.Contains("Failed to cast a VARCHAR value to type 'DATE'", error);
        Assert.DoesNotContain("2026-05", error);
    }

    [Fact]
    public async Task Merge_names_a_missing_target() =>
        Assert.Contains("Unknown MERGE target '#nope'", await QueryResultText.ErrorAsync(
            "SELECT 1 AS k INTO #s; MERGE INTO #nope AS t USING #s AS s ON t.k = s.k WHEN NOT MATCHED THEN INSERT (k) VALUES (s.k);"));
}
