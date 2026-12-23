using ETL_SQL.App;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Functions;

/// <summary>A call without a required argument names the function; it used to report a list index.</summary>
public class MissingArgumentTests
{
    [Theory]
    [InlineData("SELECT UPPER();", "UPPER")]
    [InlineData("SELECT LOWER;", "LOWER")]
    [InlineData("SELECT LEFT('abc');", "LEFT")]
    [InlineData("SELECT COALESCE(LOWER(), 'x');", "LOWER")]
    [InlineData("SELECT UPPER() AS v FROM #t;", "UPPER")]
    [InlineData("SELECT g, SUM(n) AS v FROM #t GROUP BY g HAVING COUNT;", "COUNT")]
    public async Task AMissingArgument_IsReportedByFunctionName(string sql, string function)
    {
        var error = await Assert.ThrowsAsync<ExecutionException>(() => RunAsync(sql));

        Assert.Contains($"{function} is missing an argument", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("SELECT SUM() AS v FROM #t;", "SUM requires an input expression.")]
    [InlineData("SELECT g, MAX() AS v FROM #t GROUP BY g;", "MAX requires an input expression.")]
    [InlineData("SELECT g, STDEV() AS v FROM #t GROUP BY g;", "STDEV requires an input expression.")]
    [InlineData("SELECT g, STRING_AGG() AS v FROM #t GROUP BY g;", "STRING_AGG requires an input expression.")]
    [InlineData("SELECT g, CORR(n) AS v FROM #t GROUP BY g;", "CORR requires two input expressions.")]
    public async Task AnAggregateWithoutItsInput_SaysSo(string sql, string message)
    {
        var error = await Assert.ThrowsAsync<ExecutionException>(() => RunAsync(sql));

        Assert.Contains(message, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("SELECT COUNT() AS v FROM #t;")]
    [InlineData("SELECT COUNT(*) AS v FROM #t;")]
    [InlineData("SELECT GETDATE() AS v;")]
    [InlineData("SELECT GETDATE AS v;")]
    [InlineData("SELECT ROW_NUMBER() OVER (ORDER BY n) AS v FROM #t;")]
    public async Task FunctionsThatNeedNoArgument_StillRun(string sql) => await RunAsync(sql);

    private static async Task RunAsync(string sql)
    {
        await using var services = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
        var evaluator = services.GetRequiredService<Evaluator>();
        foreach (var script in new[] { "CREATE TABLE #t (g VARCHAR(5), n INT); INSERT INTO #t VALUES ('a', 1), ('b', 2);", sql })
            await evaluator.Evaluate(new Parser(new Lexer(script).Tokenize(), script).Parse());
    }
}
