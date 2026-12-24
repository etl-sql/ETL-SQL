using System;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Functions;

/// <summary>Text functions return what their reference pages say (#374).</summary>
public sealed class TextFunctionReferenceTests
{
    [Theory]
    [InlineData("SUBSTR('hello', -2)", "lo")]
    [InlineData("SUBSTR('hello', -4, 2)", "el")]
    [InlineData("SUBSTR('hello', 2, 3)", "ell")]
    [InlineData("SUBSTR('hi', -5)", "hi")]
    [InlineData("SUBSTRING('hello', -2, 4)", "h")]
    [InlineData("TRANSLATE('abcde', 'aabcc', '14235')", "123de")]
    [InlineData(@"REGEXP_REPLACE('John Smith', '(\w+) (\w+)', '\2, \1')", "Smith, John")]
    [InlineData("REGEXP_REPLACE('a1b2', '([0-9])', '<$1>', 1, 2)", "a1b<2>")]
    [InlineData(@"REGEXP_REPLACE('a1b2', '([0-9])', '\15')", "a15b25")]
    public async Task GivesTheDocumentedText(string expression, string expected) =>
        Assert.Equal(expected, await Scalar(expression));

    [Theory]
    [InlineData("REPEAT('ab', NULL)")]
    [InlineData("REPLICATE('ab', NULL)")]
    public async Task ANullCountGivesNull(string expression) => Assert.Null(await Scalar(expression));

    [Theory]
    [InlineData("REGEXP_LIKE('a', '(')")]
    [InlineData("REGEXP_SUBSTR('a', '(')")]
    [InlineData("REGEXP_REPLACE('a', '(', 'b')")]
    [InlineData("REGEXP_INSTR('a', '(')")]
    [InlineData("REGEXP_COUNT('a', '(')")]
    [InlineData("REGEXP_MATCHES('a', '(')")]
    [InlineData("'a' ~ '('")]
    [InlineData("'a' ~* '('")]
    public async Task AnInvalidPatternIsAnError(string expression)
    {
        var error = await Assert.ThrowsAnyAsync<ExecutionException>(() => Scalar(expression));
        Assert.Contains("Invalid regular expression", error.Message);
    }

    private static async Task<object?> Scalar(string expression)
    {
        var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        await evaluator.Evaluate(new Lexer($"SELECT {expression} AS v;").TokenizeToScript());
        var value = Assert.Single(evaluator.LastResult!.Rows)["v"];
        return value == DBNull.Value ? null : value;
    }
}
