using System;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>A function with the name of a built-in function was accepted, but never called (#405).</summary>
[Trait("CompatBreak", "0.24")]
public sealed class BuiltInFunctionNameTests
{
    [Theory]
    [InlineData("CREATE FUNCTION ABS")]
    [InlineData("CREATE OR ALTER FUNCTION abs")]
    [InlineData("CREATE FUNCTION QUOTIENT")]
    [InlineData("CREATE FUNCTION MEDIAN")]
    [InlineData("CREATE FUNCTION PREV")]
    public async Task The_name_of_a_built_in_function_is_refused(string create)
    {
        var error = await Assert.ThrowsAsync<ExecutionException>(() => RunAsync($"SELECT 1 AS a;\n{create}(@a INT) RETURNS INT AS BEGIN RETURN 99; END;"));
        Assert.Contains("built-in function", error.Message);
        Assert.Contains(create.Split(' ')[^1], error.Message);
        Assert.Equal(2, error.Line);
    }

    [Fact]
    public async Task Another_name_is_accepted_and_called() =>
        Assert.Equal("99", await RunAsync("CREATE FUNCTION MY_ABS(@a INT) RETURNS INT AS BEGIN RETURN 99; END; SELECT MY_ABS(-6) AS v;"));

    private static async Task<string?> RunAsync(string script)
    {
        await using var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        await evaluator.Evaluate(new Lexer(script).TokenizeToScript());
        return evaluator.LastResult?.Rows[0][0]?.ToString();
    }
}
