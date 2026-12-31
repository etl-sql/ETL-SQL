using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Core;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Dialects;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>Functions that had a page before the engine had them (#403). The SQL logic tests check the values of the others.</summary>
public sealed class AddedFunctionTests
{
    [Theory]
    [InlineData("HOUR(CAST('14:30:15' AS TIME))", "14")]
    [InlineData("MINUTE(CAST('14:30:15' AS TIME))", "30")]
    [InlineData("SECOND(CAST('14:30:15' AS TIME))", "15")]
    [InlineData("HOUR('no date')", null)]
    [InlineData("DATETRUNC('month', CAST('2026-05-17' AS DATE))", "2026-05-01")]
    [InlineData("TRUNCATE(1234.5, -2)", "1200.0")]
    [InlineData("TRUNCATE(NULL, 2)", null)]
    [InlineData("QUOTIENT(NULL, 0)", null)]
    [InlineData("RANDOM_INT(4, 4)", "4")]
    [InlineData("RANDOM_INT(NULL, 4)", null)]
    [InlineData("RANDOM_DECIMAL(1, NULL)", null)]
    public async Task Gives_the_documented_value(string call, string? expected) =>
        Assert.Equal(expected, TypeConverter.ToInvariantText(await ValueOf($"SELECT {call} AS v;")));

    [Theory]
    [InlineData("QUOTIENT(5, 0)", "zero")]
    [InlineData("RANDOM_INT(5, 1)", "RANDOM_INT")]
    [InlineData("RANDOM_DECIMAL(5, 1)", "RANDOM_DECIMAL")]
    [InlineData("TRUNCATE(5.5)", "TRUNCATE")]
    public async Task Refuses_a_wrong_argument(string call, string text)
    {
        var error = await Assert.ThrowsAnyAsync<Exception>(() => ValueOf($"SELECT {call} AS v;"));
        Assert.Contains(text, error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Random_values_stay_in_the_range_and_reach_both_ends()
    {
        await using var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        await evaluator.Evaluate(new Lexer(
            "SELECT RANDOM() AS r, RANDOM_INT(1, 3) AS i, RANDOM_DECIMAL(-2, 2.5) AS d FROM GENERATE_SERIES(1, 500);").TokenizeToScript());
        var rows = evaluator.LastResult!.Rows;
        decimal[] Values(string name) => rows.Select(row => Convert.ToDecimal(row[name], CultureInfo.InvariantCulture)).ToArray();

        Assert.All(Values("r"), value => Assert.InRange(value, 0m, 0.9999999999999999m));
        Assert.All(Values("d"), value => Assert.InRange(value, -2m, 2.5m));
        Assert.Equal([1m, 2m, 3m], Values("i").Distinct().Order());
        Assert.True(Values("r").Distinct().Count() > 400);
    }

    // SQL Server has the function under another name.
    [Theory]
    [InlineData("CEIL(a)", "CEILING(a)")]
    [InlineData("LN(a)", "LOG(a)")]
    [InlineData("POW(a, b)", "POWER(CAST(a AS FLOAT), b)")]
    [InlineData("LISTAGG(a, b)", "STRING_AGG(CONVERT(NVARCHAR(MAX), a, 121), b)")]
    [InlineData("HOUR(a)", "DATEPART(HOUR, a)")]
    public async Task Sql_server_gets_its_own_name(string call, string expected)
    {
        await using var services = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
        var query = (SelectStatement)new Lexer($"SELECT {call} FROM t").TokenizeToScript().Statements[0];
        Assert.Equal(expected, services.GetRequiredService<Evaluator>().CompileExpression(query.Columns[0].Expression, TestDialects.Of("MSSQL")).Sql);
    }

    private static async Task<object?> ValueOf(string sql)
    {
        await using var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        await evaluator.Evaluate(new Lexer(sql).TokenizeToScript());
        return Assert.Single(evaluator.LastResult!.Rows)["v"];
    }
}
