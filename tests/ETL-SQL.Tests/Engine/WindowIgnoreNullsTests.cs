using System;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Core;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary><c>IGNORE NULLS</c> in the parser and the formatter (#410). The results are in <c>window_ignore_nulls.test</c>.</summary>
public sealed class WindowIgnoreNullsTests
{
    [Theory]
    [InlineData("IGNORE NULLS", true)]
    [InlineData("ignore nulls", true)]
    [InlineData("RESPECT NULLS", false)]
    [InlineData("", false)]
    public void The_formatter_keeps_the_clause(string clause, bool ignore)
    {
        var sql = Column($"LAST_VALUE(x) {clause} OVER (ORDER BY id)").ToSql();
        Assert.Equal(ignore, sql.Contains(") IGNORE NULLS OVER (", StringComparison.Ordinal));
        Assert.Equal(sql, Column(sql).ToSql());
    }

    [Theory]
    [InlineData("SUM(x) IGNORE NULLS OVER (ORDER BY id)")]
    [InlineData("LAST_VALUE(x) IGNORE NULLS")]
    public async Task The_error_names_the_functions_that_take_the_clause(string expression)
    {
        var error = await Assert.ThrowsAnyAsync<Exception>(() => Values($"CREATE TABLE #t (id INT, x INT); SELECT {expression} FROM #t;", 20));
        Assert.Contains("FIRST_VALUE, LAST_VALUE, NTH_VALUE, LAG and LEAD", error.ToString());
    }

    [Theory]
    [InlineData("LAST_VALUE(x) IGNORE NULLS OVER (PARTITION BY g ORDER BY k)")]
    [InlineData("FIRST_VALUE(x) IGNORE NULLS OVER (PARTITION BY g ORDER BY k)")]
    [InlineData("LAST_VALUE(x) IGNORE NULLS OVER (PARTITION BY g ORDER BY id ROWS UNBOUNDED PRECEDING)")]
    [InlineData("LAG(x, 3, -1) IGNORE NULLS OVER (PARTITION BY g ORDER BY id)")]
    [InlineData("LEAD(x, 3, -1) IGNORE NULLS OVER (PARTITION BY g ORDER BY id)")]
    [InlineData("NTH_VALUE(x, 4) IGNORE NULLS OVER (PARTITION BY g ORDER BY id)")]
    public async Task A_partition_on_disk_gives_the_same_values(string expression)
    {
        // LAST_VALUE and FIRST_VALUE with a shared key: the known values of one key are all equal, so that the
        // order inside the key does not matter.
        var values = string.Join(", ", Enumerable.Range(1, 900)
            .Select(n => $"({n}, {n % 2}, {n / 6}, {(n * 7919 % 5 == 0 ? (n / 6).ToString() : "NULL")})"));
        var script = $"CREATE TABLE #t (id INT, g INT, k INT, x INT); INSERT INTO #t VALUES {values}; "
            + $"SELECT id, {expression} AS v FROM #t ORDER BY id;";

        var memory = await Values(script, 1_000_000);
        Assert.Contains(memory, v => !v.EndsWith('='));
        Assert.Equal(memory, await Values(script, 20));
    }

    private static async Task<string[]> Values(string script, int threshold)
    {
        var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        evaluator.WindowSpillThreshold = threshold;
        await evaluator.Evaluate(new Lexer(script).TokenizeToScript());
        return evaluator.LastResult!.Rows.Select(r => $"{r["id"]}={r["v"]}").ToArray();
    }

    private static Expression Column(string expression)
    {
        var script = new Parser(new Lexer($"SELECT {expression} FROM t;").Tokenize()).Parse();
        return script.Statements.OfType<SelectStatement>().Single().Columns[0].Expression;
    }
}
