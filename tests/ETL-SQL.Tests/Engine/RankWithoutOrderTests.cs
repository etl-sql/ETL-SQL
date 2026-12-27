using System;
using System.Threading.Tasks;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>A rank needs an order. Without one, only a small table gave the error (#524).</summary>
[Trait("CompatBreak", "0.24")]
public class RankWithoutOrderTests
{
    [Theory]
    [InlineData("RANK")]
    [InlineData("DENSE_RANK")]
    [InlineData("PERCENT_RANK")]
    [InlineData("CUME_DIST")]
    public async Task A_rank_without_an_order_is_an_error_for_every_table(string function)
    {
        foreach (var limits in new[] { "", QueryResultText.Spill })
            foreach (var rows in new[] { "", "INSERT INTO #t VALUES (1, 1), (2, 1), (3, 2);" })
            {
                var error = await Record.ExceptionAsync(() => QueryResultText.RunAsync(
                    $"{limits} CREATE TABLE #t (x INT, y INT); {rows} SELECT x, {function}() OVER (PARTITION BY y) AS r FROM #t;"));
                Assert.True(error != null, $"No error. On disk: {limits.Length > 0}, empty table: {rows.Length == 0}");
                Assert.Contains($"{function}() requires an ORDER BY clause in the OVER window.", error.Message, StringComparison.Ordinal);
            }
    }

    [Theory]
    [InlineData("ROW_NUMBER()")]
    [InlineData("NTILE(2)")]
    [InlineData("SUM(x)")]
    public async Task Other_functions_work_without_an_order(string function)
    {
        foreach (var limits in new[] { "", QueryResultText.Spill })
            Assert.NotEmpty(await QueryResultText.RunAsync(
                $"{limits} CREATE TABLE #t (x INT, y INT); INSERT INTO #t VALUES (1, 1); SELECT x, {function} OVER (PARTITION BY y) AS r FROM #t;"));
    }
}
