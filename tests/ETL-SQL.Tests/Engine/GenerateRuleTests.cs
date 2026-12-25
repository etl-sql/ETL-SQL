using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>The rules of GENERATE do what the reference page says, and a wrong rule is an error (#435).</summary>
public class GenerateRuleTests
{
    [Theory]
    [InlineData("SEQUENCE", "MIN(v)", "1")]
    [InlineData("SEQUENCE", "MAX(v)", "300")]
    [InlineData("SEQUENCE()", "MIN(v)", "1")]
    [InlineData("SEQUENCE(5)", "MAX(v)", "304")]
    [InlineData("SEQUENCE(10, -2)", "MIN(v)", "-588")]
    [InlineData("VALUE(x)", "MIN(v)", "x")]
    [InlineData("VALUE(''a, b'')", "MAX(v)", "a, b")]
    [InlineData("CHOICE(''a'',''b'',''c'')", "COUNT(DISTINCT v)", "3")]
    [InlineData("RANDOM(North, South)", "COUNT(DISTINCT v)", "2")]
    [InlineData("RANDOM(7, 9)", "SUM(CASE WHEN v IN ('7', '9') THEN 1 ELSE 0 END)", "300")]
    [InlineData("RANDOM(12)", "MIN(LEN(v))", "12")]
    [InlineData("RANDOM(12)", "COUNT(DISTINCT v)", "300")]
    [InlineData("RANDOM_INT(3, 5)", "MIN(v)", "3")]
    [InlineData("RANDOM_INT(3, 5)", "MAX(v)", "5")]
    [InlineData("RANDOM_INT(2147483647, 2147483647)", "MAX(v)", "2147483647")]
    [InlineData("RANDOM_DATE(2024-01-30, 2024-02-01)", "COUNT(DISTINCT v)", "3")]
    [InlineData("RANDOM_DATE(2024-01-30, 2024-02-01)", "FORMAT(MIN(v), 'yyyy-MM-dd HH:mm')", "2024-01-30 00:00")]
    [InlineData("RANDOM_DATE(2024-01-30, 2024-02-01)", "FORMAT(MAX(v), 'yyyy-MM-dd HH:mm')", "2024-02-01 00:00")]
    [InlineData("just a text", "MIN(v)", "just a text")]
    [InlineData("Hello (world)", "MIN(v)", "Hello (world)")]
    [Trait("CompatBreak", "0.24")]
    public async Task ARuleGivesItsValues(string rule, string expression, string expected) =>
        Assert.Equal($"r: {expected}", await QueryResultText.RunAsync(
            $"GENERATE 300 ROWS INTO #g WITH (SEED = 7) AS (v = '{rule}'); SELECT {expression} AS r FROM #g;"));

    [Theory]
    [InlineData("NOSUCH(1)", "NOSUCH")]
    [InlineData("SEQUENCE(abc)", "abc")]
    [InlineData("SEQUENCE(1, x)", "x")]
    [InlineData("SEQUENCE(2024-01-01, 1, FORTNIGHT)", "FORTNIGHT")]
    [InlineData("RANDOM()", "RANDOM")]
    [InlineData("CHOICE()", "CHOICE")]
    [InlineData("RANDOM_INT(5)", "RANDOM_INT")]
    [InlineData("RANDOM_INT(5, 1)", "RANDOM_INT")]
    [InlineData("RANDOM_INT(a, 9)", "RANDOM_INT")]
    [InlineData("RANDOM_DECIMAL(5, 1)", "RANDOM_DECIMAL")]
    [InlineData("RANDOM_DATE(2024-02-01, 2024-01-01)", "RANDOM_DATE")]
    [InlineData("RANDOM_DATE(2024-02-01)", "RANDOM_DATE")]
    [Trait("CompatBreak", "0.24")]
    public async Task AWrongRuleIsAnErrorAndKeepsTheOldRows(string rule, string text)
    {
        Assert.Contains(text, await QueryResultText.ErrorAsync($"GENERATE 2 ROWS INTO #g AS (v = '{rule}');"));
        Assert.Equal("n: 1", await QueryResultText.RunAsync(
            $"SELECT 1 AS v INTO #g; BEGIN TRY GENERATE 2 ROWS INTO #g AS (v = '{rule}'); END TRY BEGIN CATCH PRINT 'x'; END CATCH; SELECT COUNT(*) AS n FROM #g;"));
    }

    [Fact]
    public async Task ARandomTextObeysTheLimitForText() =>
        Assert.Contains("String result size (101", await QueryResultText.ErrorAsync(
            "SET MAX_STRING_RESULT_SIZE = 100; GENERATE 1 ROWS INTO #g AS (v = 'RANDOM(101)');"));

    [Fact]
    [Trait("CompatBreak", "0.24")]
    public async Task ASeedThatIsNotAWholeNumberIsAnError() =>
        Assert.Contains("SEED", await QueryResultText.ErrorAsync("GENERATE 2 ROWS INTO #g WITH (SEED = 'abc') AS (v = 'RANDOM(8)');"));
}
