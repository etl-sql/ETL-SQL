using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>GENERATE_SERIES returns the whole series or an error, never a part of it (#444).</summary>
public class GenerateSeriesTests
{
    [Theory]
    [InlineData("1, 1000000", 1000000)]
    [InlineData("1000000, 1, -1", 1000000)]
    [InlineData("9223372036854775805, 9223372036854775807", 3)]
    [InlineData("-9223372036854775807, -9223372036854775808, -1", 2)]
    [InlineData("1, 9223372036854775807, 9223372036854775806", 2)]
    [InlineData("1.0, 3.0", 3)]
    [InlineData("3, 1", 0)]
    public async Task ASeriesIsComplete(string arguments, int rows) =>
        Assert.Equal(rows, Convert.ToInt32(await ScalarAsync($"SELECT COUNT(*) AS n FROM GENERATE_SERIES({arguments});")));

    [Theory]
    [Trait("CompatBreak", "0.24")]
    [InlineData("1, 1000001", "1,000,000")]
    [InlineData("1000001, 1, -1", "1,000,000")]
    [InlineData("-9223372036854775808, 9223372036854775807", "1,000,000")]
    [InlineData("1, 5, 1.5", "whole number")]
    [InlineData("0.5, 5", "whole number")]
    [InlineData("1, 5.5", "whole number")]
    public async Task ASeriesThatCannotBeComplete_IsAnError(string arguments, string message)
    {
        var error = await Assert.ThrowsAnyAsync<ExecutionException>(() => ScalarAsync($"SELECT COUNT(*) AS n FROM GENERATE_SERIES({arguments});"));
        Assert.Contains(message, error.Message);
    }

    private static async Task<object?> ScalarAsync(string sql)
    {
        await using var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        await evaluator.Evaluate(new Lexer(sql).TokenizeToScript());
        return evaluator.LastResult!.Rows[0][0];
    }
}
