using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>A FLOAT, MONEY or DECIMAL result that is whole was an integer, so a division after it dropped the fraction (#467).</summary>
[Trait("CompatBreak", "0.24")]
public sealed class DivisionTypeTests
{
    [Theory]
    [InlineData("CAST(64 AS FLOAT) * 1", "64")]
    [InlineData("SQRT(16) / 8", "0.5")]
    [InlineData("100.00 / 10.00", "10.0")]
    [InlineData("100.00 / 10.00 / 4", "2.5")]
    [InlineData("CAST(10 AS MONEY) / 4", "2.5")]
    [InlineData("7 / 2", "3")]
    [InlineData("SAFE_DIVIDE(10, 2)", "5.0")]
    [InlineData("FLOOR(3.5)", "3.0")]
    [InlineData("FLOOR(3)", "3")]
    [InlineData("'10' / 5 / 4", "0.5")]
    [InlineData("-CAST(0 AS FLOAT)", "0")]
    public async Task AWholeResult_KeepsItsType(string expression, string expected) =>
        Assert.Equal($"v: {expected}", await QueryResultText.RunAsync($"SELECT {expression} AS v;"));
}
