using ETL_SQL.Core;
using ETL_SQL.Core.Data;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Statements;

/// <summary>MERGE knew a table only by its alias, or by the names T and S (#464).</summary>
public sealed class MergeTableNameTests
{
    [Theory]
    [Trait("CompatBreak", "0.24")]
    [InlineData("MERGE INTO #ck USING #s ON #ck.a = #s.a WHEN MATCHED THEN UPDATE SET b = #ck.b + #s.b;", "1:12")]
    [InlineData("MERGE INTO #ck USING #s ON #ck.a = #s.a WHEN NOT MATCHED THEN INSERT (a, b) VALUES (#s.a, #s.b);", "1:5 2:8")]
    [InlineData("MERGE INTO #ck USING #s ON #ck.a = #s.a AND #s.b > 7 WHEN NOT MATCHED BY SOURCE AND #ck.b = 5 THEN DELETE;", "")]
    [InlineData("MERGE INTO #ck AS t USING #s ON t.a = #s.a WHEN MATCHED THEN UPDATE SET b = #s.b;", "1:7")]
    [InlineData("MERGE INTO #ck USING #s AS x ON #ck.a = x.a WHEN MATCHED THEN UPDATE SET b = x.b;", "1:7")]
    [InlineData("MERGE INTO plain USING #s ON plain.a = #s.a WHEN MATCHED THEN UPDATE SET b = #s.b;", "1:5", "1:7")]
    [InlineData("MERGE INTO #ck AS s USING #s AS t ON s.a = t.a WHEN MATCHED THEN UPDATE SET b = t.b;", "1:7")]
    public async Task ATableWithoutAnAlias_IsKnownByItsName(string merge, string expected, string plain = "1:5")
    {
        await using var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        await evaluator.Evaluate(new Lexer("""
            CREATE TABLE #ck (a INT, b INT); INSERT INTO #ck VALUES (1, 5);
            CREATE TABLE plain (a INT, b INT); INSERT INTO plain VALUES (1, 5);
            CREATE TABLE #s (a INT, b INT); INSERT INTO #s VALUES (1, 7), (2, 8);
            """ + merge).TokenizeToScript());
        Assert.Equal(expected, await RowsAsync("#ck"));
        Assert.Equal(plain, await RowsAsync("plain"));

        async Task<string> RowsAsync(string table)
        {
            await evaluator.Evaluate(new Lexer($"SELECT a, b FROM {table} ORDER BY a;").TokenizeToScript());
            return string.Join(" ", evaluator.LastResult!.Rows.Select(row => $"{row["a"]}:{TypeConverter.ToInvariantText(row["b"])}"));
        }
    }

    /// <summary>With one name for both tables, <c>ON x.a = x.a</c> compares a column with itself and matches every row.</summary>
    [Theory]
    [Trait("CompatBreak", "0.24")]
    [InlineData("MERGE INTO #ck USING #ck ON #ck.a = #ck.a WHEN MATCHED THEN DELETE;")]
    [InlineData("MERGE INTO #ck AS x USING #s AS X ON x.a = X.a WHEN MATCHED THEN DELETE;")]
    [InlineData("MERGE INTO #ck USING #s AS [#CK] ON #ck.a = #ck.a WHEN MATCHED THEN DELETE;")]
    [InlineData("MERGE INTO one.ck USING two.ck ON ck.a = ck.a WHEN MATCHED THEN DELETE;")]
    public async Task TwoTablesWithOneName_AreRefused(string merge)
    {
        await using var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        await evaluator.Evaluate(new Lexer("""
            CREATE TABLE #ck (a INT, b INT); INSERT INTO #ck VALUES (1, 5), (3, 6);
            CREATE TABLE #s (a INT, b INT); INSERT INTO #s VALUES (2, 7);
            CREATE CONNECTION one AS SQLITE('Data Source=:memory:');
            CREATE CONNECTION two AS SQLITE('Data Source=:memory:');
            """).TokenizeToScript());

        var error = await Assert.ThrowsAnyAsync<ETL_SQL.Core.Common.Exceptions.ETLException>(() => evaluator.Evaluate(new Lexer(merge).TokenizeToScript()));

        Assert.Contains("same name", error.Message, StringComparison.Ordinal);
        await evaluator.Evaluate(new Lexer("SELECT COUNT(*) AS n FROM #ck;").TokenizeToScript());
        Assert.Equal(2, Convert.ToInt32(evaluator.LastResult!.Rows[0]["n"]));
    }
}
