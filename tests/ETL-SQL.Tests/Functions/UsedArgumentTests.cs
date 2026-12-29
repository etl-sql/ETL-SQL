using ETL_SQL.Tests.Engine;

namespace ETL_SQL.Tests.Functions;

/// <summary>Arguments that the reference describes and that the functions ignored.</summary>
public class UsedArgumentTests
{
    [Theory]
    [InlineData("'03-04-2024', 'DD-MM-YYYY'", "2024-04-03")]
    [InlineData("'03/04/2024', 'dd/MM/yyyy'", "2024-04-03")]
    [InlineData("'03/04/2024', 'MM/DD/YYYY'", "2024-03-04")]
    [InlineData("'3-4-2024', 'DD-MM-YYYY'", "2024-04-03")]
    [InlineData("'2024-04-03', 'YYYY-DD-MM'", "2024-03-04")]
    [InlineData("'2024-04-03', 'yyyy-MM-dd'", "2024-04-03")]
    [InlineData("'2024-04-03', 'yyyy-mm-dd'", "2024-04-03")]
    [InlineData("'20240403', 'YYYYMMDD'", "2024-04-03")]
    [InlineData("20240403, 'YYYYMMDD'", "2024-04-03")]
    [InlineData("'030424', 'DDMMYY'", "2024-04-03")]
    [InlineData("'03-APR-2024', 'DD-MON-YYYY'", "2024-04-03")]
    [InlineData("'April 3, 2024', 'MONTH DD, YYYY'", "2024-04-03")]
    [InlineData("'2024-04-03 23:59:58', 'YYYY-MM-DD HH24:MI:SS'", "2024-04-03")]
    [InlineData("'2024-04-03T23:59:58', 'yyyy-MM-ddTHH:mm:ss'", "2024-04-03")]
    [InlineData("'2024-04-03 11:59 PM', 'YYYY-MM-DD HH:MI AM'", "2024-04-03")]
    [InlineData("CAST('2024-04-03' AS DATE), 'DD-MM-YYYY'", "2024-04-03")]
    [InlineData("'2024-04-03'", "2024-04-03")]
    [InlineData("'2024-04-03', 'DD-MM-YYYY'", "null")]
    [InlineData("'31-02-2024', 'DD-MM-YYYY'", "null")]
    [InlineData("'not a date'", "null")]
    [InlineData("NULL, 'DD-MM-YYYY'", "null")]
    public async Task To_date_uses_its_format(string arguments, string expected) =>
        Assert.Equal("d: " + expected, await QueryResultText.RunAsync($"SELECT CAST(TO_DATE({arguments}) AS VARCHAR(10)) AS d;"));

    [Theory]
    [InlineData("SELECT TO_DATE('2024-04-03', 'YYYY-WW') AS d;", "does not know 'WW'")]
    [InlineData("SELECT TO_DATE('2024-100', 'YYYY-DDD') AS d;", "does not know 'DDD'")]
    [InlineData("SELECT TIMEFROMPARTS(10, 20, 30, 10, 1) AS t;", "out of range")]
    [InlineData("SELECT TIMEFROMPARTS(24, 0, 0, 0, 0) AS t;", "out of range")]
    [InlineData("SELECT TIMEFROMPARTS(1, 0, 0, 0, 8) AS t;", "out of range")]
    public async Task An_unusable_argument_is_an_error(string script, string expected) =>
        Assert.Contains(expected, await QueryResultText.ErrorAsync(script));

    [Theory]
    [InlineData("10, 20, 30, 5, 1", "10:20:30.5000000")]
    [InlineData("10, 20, 30, 5, 3", "10:20:30.0050000")]
    [InlineData("10, 20, 30, 1234567, 7", "10:20:30.1234567")]
    [InlineData("23, 59, 59, 0, 0", "23:59:59")]
    public async Task Timefromparts_uses_its_precision(string arguments, string expected) =>
        Assert.Equal("t: " + expected, await QueryResultText.RunAsync($"SELECT TIMEFROMPARTS({arguments}) AS t;"));

    [Fact]
    public async Task Rand_with_a_seed_gives_the_same_number()
    {
        Assert.Equal("a: True", await QueryResultText.RunAsync("SELECT RAND(5) = RAND(5) AND RAND(5) <> RAND(6) AND RAND() <> RAND() AS a;"));
        Assert.Equal(await QueryResultText.RunAsync("SELECT RAND(5) AS a;"), await QueryResultText.RunAsync("SELECT RAND(5) AS a;"));
    }
}
