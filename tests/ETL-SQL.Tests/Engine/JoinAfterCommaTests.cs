using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>`a, b RIGHT JOIN c` is `a, (b RIGHT JOIN c)` in other databases. We ran `(a, b) RIGHT JOIN c`, which has other rows (#469).</summary>
[Trait("CompatBreak", "0.24")]
public sealed class JoinAfterCommaTests
{
    private const string Tables = "CREATE TABLE #a (x INT); INSERT INTO #a VALUES (1), (2); CREATE TABLE #b (y INT); INSERT INTO #b VALUES (1); "
        + "CREATE TABLE #c (z INT); INSERT INTO #c VALUES (1), (9); ";

    [Theory]
    [InlineData("RIGHT")]
    [InlineData("FULL")]
    public async Task AnOuterJoinAfterAComma_IsRefused(string type) =>
        Assert.Contains($"{type} JOIN does not work after a comma",
            await QueryResultText.ErrorAsync($"{Tables}SELECT x FROM #a, #b {type} JOIN #c ON y = z;"));

    [Fact]
    public async Task AParenthesis_JoinsTheCommaListFirst() =>
        Assert.Equal("n: 3", await QueryResultText.RunAsync($"{Tables}SELECT COUNT(*) AS n FROM (#a, #b) RIGHT JOIN #c ON y = z;"));
}
