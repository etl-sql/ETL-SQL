using ETL_SQL.App;
using ETL_SQL.Core.Functions;
using ETL_SQL.Tests.Engine;
using Microsoft.Extensions.DependencyInjection;

namespace ETL_SQL.Tests.Functions;

/// <summary>A call with too many or too few arguments was accepted (#376).</summary>
public class ArgumentCountTests
{
    [Fact]
    public void Every_function_says_how_many_arguments_it_takes()
    {
        var registry = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<ETL_SQL.Engine.Evaluator>().FunctionRegistry;
        Assert.Empty(registry.GetRegisteredNames().Where(name => registry.GetSignature(name) == null).Order());
    }

    [Theory]
    [InlineData("UPPER(str): text", 1, 1)]
    [InlineData("LOG(n[, base]): text", 1, 2)]
    [InlineData("F(a [, b]): text", 1, 2)]
    [InlineData("F([a]): text", 0, 1)]
    [InlineData("F(): text", 0, 0)]
    [InlineData("CURRENT_DATE: text", 0, 0)]
    [InlineData("F(a[, b[, c[, d]]]): text", 1, 4)]
    [InlineData("F(v1, v2, ...): text", 1, null)]
    [InlineData("F(str[, c1, c2, ...]): text", 1, null)]
    [InlineData("F(k1, v1, k2, v2, ...): text", 2, null)]
    [InlineData("F(sep, str1, str2, ...): text", 2, null)]
    [InlineData("F(val, search, result, ..., default): text", 3, null)]
    [InlineData("F(expr AS type): text", 2, 2)]
    [InlineData("F(list[, 'ASC'|'DESC']): text (more)", 1, 2)]
    [InlineData("F(a, b(c, d)): text", 2, 2)]
    public void The_help_text_gives_the_limits(string help, int least, int? most)
    {
        var signature = FunctionSignature.Parse(help.StartsWith("F(") ? "F" : help.Split('(', ':')[0], help)!;
        Assert.Equal((least, most), (signature.Least, signature.Most));
    }

    [Theory]
    [InlineData("UPPER('a', 'b')", "UPPER(str) takes 1 argument, and the call has 2.")]
    [InlineData("LTRIM('hello', 'he')", "LTRIM(str) takes 1 argument, and the call has 2.")]
    [InlineData("ABS(-1, 2, 3)", "takes 1 argument, and the call has 3.")]
    [InlineData("DATEADD(day, 1)", "takes 3 arguments, and the call has 2.")]
    [InlineData("COALESCE()", "takes at least 1 argument, and the call has 0.")]
    [InlineData("GENERATE_SERIES(3)", "takes 2 to 3 arguments, and the call has 1.")]
    [InlineData("ROUND(1.5, 1, 0, 9)", "ROUND(")]
    public async Task A_wrong_number_is_an_error(string call, string expected)
    {
        Assert.Contains(expected, await QueryResultText.ErrorAsync($"SELECT {call} AS r;"));
        Assert.Contains(expected, await QueryResultText.ErrorAsync($"SELECT 1 AS id INTO #t; SELECT {call} AS r FROM #t;"));
    }

    [Theory]
    [InlineData("SELECT UPPER(s, 'x') AS r FROM #t;", "and the call has")]
    [InlineData("SELECT s FROM #t WHERE UPPER(s, 'x') = 'A';", "and the call has")]
    [InlineData("SELECT ABS(n, 1) AS r FROM #t;", "and the call has")]
    [InlineData("SELECT LEN(s, n) AS r FROM #t;", "and the call has")]
    [InlineData("SELECT ISNULL(s) AS r FROM #t;", "and the call has")]
    [InlineData("SELECT SUBSTRING(s, 1, 2, 3) AS r FROM #t;", "Expected ')' after SUBSTRING")]
    [InlineData("SELECT COUNT(*) AS r FROM #t GROUP BY UPPER(s, 'x');", "and the call has")]
    [InlineData("SELECT s FROM #t ORDER BY UPPER(s, 'x');", "and the call has")]
    [InlineData("UPDATE #t SET s = UPPER(s, 'x') WHERE n = 1;", "and the call has")]
    [InlineData("SELECT SUM(n, 2) AS r FROM #t;", "takes one argument")]
    [InlineData("SELECT MAX(n, 2) AS r FROM #t;", "takes one argument")]
    [InlineData("SELECT COUNT(n, 2) AS r FROM #t;", "takes one argument")]
    public async Task It_is_an_error_for_the_columns_of_a_table(string statement, string expected) =>
        Assert.Contains(expected, await QueryResultText.ErrorAsync("CREATE TABLE #t (s VARCHAR(5), n INT); INSERT INTO #t VALUES ('a', 1), ('b', 2); " + statement));
}
