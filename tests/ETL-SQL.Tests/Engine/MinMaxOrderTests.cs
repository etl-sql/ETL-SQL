using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>
/// GitHub #350: MIN and MAX order values as ORDER BY does. They had a comparison of their own, which failed on a
/// column with numbers and text, and which followed the language of the machine for text.
/// </summary>
public sealed class MinMaxOrderTests
{
    private const string Mixed = """
        CREATE TABLE #s (g INT, k INT); INSERT INTO #s VALUES (1, 1), (1, 2), (1, 3);
        SELECT g, k, CASE WHEN k = 1 THEN 'abc' WHEN k = 2 THEN 5 ELSE 12.5 END AS v INTO #m FROM #s;
        """;

    private static async Task<DataTable> Run(string sql)
    {
        var provider = DependencyInjectionSetup.BuildServiceProvider();
        await using var lifetime = provider as IAsyncDisposable;
        provider.GetRequiredService<ILogger>().SuppressConsole = true;
        var evaluator = provider.GetRequiredService<Evaluator>();
        await evaluator.Evaluate(new Parser(new Lexer(sql).Tokenize(), sql).Parse());
        return evaluator.LastResult!;
    }

    [Theory]
    [InlineData("SELECT MIN(v) AS lo, MAX(v) AS hi FROM #m;")]
    [InlineData("SELECT MIN(v) AS lo, MAX(v) AS hi FROM #m GROUP BY g;")]
    [InlineData("SELECT TOP 1 MIN(v) OVER () AS lo, MAX(v) OVER () AS hi FROM #m ORDER BY k;")]
    [InlineData("SELECT TOP 1 MIN(v) OVER (PARTITION BY g) AS lo, MAX(v) OVER (PARTITION BY g) AS hi FROM #m ORDER BY k;")]
    public async Task Numbers_come_before_text(string query)
    {
        var row = (await Run(Mixed + query)).Rows[0];

        Assert.Equal(5m, Convert.ToDecimal(row["lo"]));
        Assert.Equal("abc", row["hi"]);
    }

    [Theory]
    [InlineData("('00123'), ('0045'), ('Zebra'), ('_x')")]
    [InlineData("('b'), ('A'), ('c'), ('B2')")]
    [InlineData("('9'), ('10'), ('5x')")]
    [InlineData("('2026-01-02'), ('2025-12-31'), ('10'), ('none')")]
    [InlineData("('co-op'), ('coop'), ('CO_OP'), ('éclair'), ('zoo')")]
    public async Task Text_has_the_first_and_last_value_of_ORDER_BY(string values)
    {
        var fill = $"CREATE TABLE #t (s VARCHAR(20)); INSERT INTO #t VALUES {values};";
        var sorted = (await Run(fill + "SELECT s FROM #t ORDER BY s;")).Rows;
        var row = (await Run(fill + "SELECT MIN(s) AS lo, MAX(s) AS hi FROM #t;")).Rows[0];

        Assert.Equal(sorted[0]["s"], row["lo"]);
        Assert.Equal(sorted[^1]["s"], row["hi"]);
    }

    [Fact]
    public async Task Binary_values_have_an_order()
    {
        var row = (await Run("""
            CREATE TABLE #b (v VARBINARY(10));
            INSERT INTO #b VALUES (CAST('Yg==' AS VARBINARY)), (CAST('YQ==' AS VARBINARY)), (CAST('YWE=' AS VARBINARY));
            SELECT MIN(v) AS lo, MAX(v) AS hi FROM #b;
            """)).Rows[0];

        Assert.Equal("a"u8.ToArray(), row["lo"]);
        Assert.Equal("b"u8.ToArray(), row["hi"]);
    }
}
