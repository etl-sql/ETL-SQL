using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary><c>1e3</c> was the number 1 with the column name <c>e3</c> (#453).</summary>
[Trait("CompatBreak", "0.24")]
public sealed class ExponentNumberTests
{
    [Theory]
    [InlineData("1e3", 1000d)]
    [InlineData("1.5E2", 150d)]
    [InlineData("2e-1", 0.2)]
    [InlineData("2E+1", 20d)]
    [InlineData("1_000e1", 10000d)]
    [InlineData("-1e300", -1e300)]
    public async Task ANumberWithAnExponent_IsAFloat(string expression, double expected)
    {
        Assert.Equal(expected, Assert.IsType<double>(await ValueAsync($"SELECT {expression} AS v;")));
        var written = Parse($"SELECT {expression} AS v;").ToSql();
        Assert.Equal(expected, Assert.IsType<double>(await ValueAsync(written)));
    }

    [Theory]
    [InlineData("SELECT 4 * 1e3;", 4000)]
    [InlineData("SELECT 4e0 + 1;", 5)]
    [InlineData("SELECT COUNT(*) FROM #t WHERE x >= 1e3;", 2)]
    [InlineData("SELECT COUNT(*) FROM #t WHERE x = 1e3;", 1)]
    [InlineData("SELECT COUNT(*) FROM #t WHERE x + 1 < 1.001e3;", 1)]
    [InlineData("SELECT COUNT(*) FROM #t WHERE x IN (1e3, 2e3);", 2)]
    [InlineData("SELECT COUNT(*) FROM #t WHERE x BETWEEN 1e0 AND 1e1;", 1)]
    [InlineData("DECLARE @f INT = 2e3; SELECT COUNT(*) FROM #t WHERE x = @f;", 1)]
    public async Task ItWorks_InAnExpression(string query, int expected) =>
        Assert.Equal(expected, Convert.ToInt32(await ValueAsync($"CREATE TABLE #t (x INT); INSERT INTO #t VALUES (1), (1e3), (2000); {query}")));

    [Fact]
    public void ANameThatFollowsANumber_IsStillAName() =>
        Assert.Equal(["1", "e3x"], new Lexer("1e3x").Tokenize().Take(2).Select(token => token.Value));

    [Fact]
    public async Task ANumberThatIsTooLarge_IsAnError()
    {
        var error = await Assert.ThrowsAnyAsync<ETLException>(() => ValueAsync("SELECT 1e999;"));
        Assert.Contains("1e999", error.Message);
    }

    private static Script Parse(string sql) => new Parser(new Lexer(sql).Tokenize(), sql).Parse();

    private static async Task<object?> ValueAsync(string sql)
    {
        await using var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        await evaluator.Evaluate(new Lexer(sql).TokenizeToScript());
        return evaluator.LastResult!.Rows[0][evaluator.LastResult.ColumnNames[0]];
    }
}
