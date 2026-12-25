using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine;

public sealed class ParallelLoopTests
{
    /// <summary>Two branches could take the same number (#449).</summary>
    [Theory]
    [InlineData("PARALLEL FOR @i = 1 TO 400 BEGIN INSERT INTO #r (v) VALUES (@i); END;", 400)]
    [InlineData("PARALLEL FOR @i = 1 TO 40 BEGIN INSERT INTO #r (v) SELECT value FROM GENERATE_SERIES(1, 50); END;", 2000)]
    public async Task EachRow_GetsItsOwnIdentityNumber(string insert, int rows)
    {
        var row = await RowAsync($"CREATE TABLE #r (id INT IDENTITY(1,1), v INT); {insert} SELECT COUNT(*) AS n, COUNT(DISTINCT id) AS d, MAX(id) AS m FROM #r;");
        Assert.Equal([rows, rows, rows], row.Select(Convert.ToInt32));
    }

    [Theory]
    [Trait("CompatBreak", "0.24")]
    [InlineData("1.5 TO 3")]
    [InlineData("1 TO 3.5")]
    [InlineData("1 TO 3 STEP 0.5")]
    [InlineData("NULL TO 3")]
    [InlineData("1 TO @none")]
    [InlineData("5 TO 1 STEP @zero")]
    [InlineData("1 TO 5 STEP @zero")]
    [InlineData("'x' TO 5")]
    public async Task ABoundThatCannotBeUsed_IsAnError(string bounds)
    {
        foreach (var loop in new[] { "FOR", "PARALLEL FOR" })
        {
            var error = await Assert.ThrowsAnyAsync<ExecutionException>(() =>
                RowAsync($"DECLARE @zero INT = 0; DECLARE @none INT = NULL; {loop} @i = {bounds} BEGIN SELECT @i AS i; END;"));
            Assert.Contains("FOR", error.Message);
        }
    }

    [Theory]
    [InlineData("1 TO 0", 0, 0)]
    [InlineData("0 TO 1 STEP -1", 0, 0)]
    [InlineData("1 TO 1", 1, 1)]
    [InlineData("5 TO 1 STEP -2", 3, 9)]
    [InlineData("'2' TO 3.0", 2, 5)]
    [InlineData("2147483646 TO 2147483647", 2, 4294967293)]
    [InlineData("3000000000 TO 3000000001", 2, 6000000001)]
    public async Task TheLoop_RunsOnceForEachNumber(string bounds, int count, long sum)
    {
        foreach (var loop in new[] { "FOR", "PARALLEL FOR" })
        {
            var row = await RowAsync($"CREATE TABLE #r (i BIGINT); {loop} @i = {bounds} BEGIN INSERT INTO #r VALUES (@i); END; SELECT COUNT(*) AS n, COALESCE(SUM(i), 0) AS s FROM #r;");
            Assert.Equal([count, sum], row.Select(Convert.ToInt64));
        }
    }

    [Fact]
    public async Task Continue_EndsOneIteration() =>
        Assert.Equal([2, 4], (await RowAsync("CREATE TABLE #r (i INT); PARALLEL FOR @i = 1 TO 3 BEGIN IF @i = 2 CONTINUE; INSERT INTO #r VALUES (@i); END; SELECT COUNT(*) AS n, SUM(i) AS s FROM #r;")).Select(Convert.ToInt32));

    [Fact]
    public async Task Break_IsAnError_InAParallelLoop()
    {
        var error = await Assert.ThrowsAnyAsync<ExecutionException>(() => RowAsync("PARALLEL FOR @i = 1 TO 3 BEGIN IF @i = 2 BREAK; END;"));
        Assert.Contains("BREAK", error.Message);
    }

    /// <summary>Each branch has its own copy, so the sum was lost (#451).</summary>
    [Theory]
    [Trait("CompatBreak", "0.24")]
    [InlineData("PARALLEL FOR @i = 1 TO 5 BEGIN SET @t = @t + 1; END;")]
    [InlineData("PARALLEL FOR @i = 1 TO 5 BEGIN IF @i > 2 BEGIN SET @T = @i + @t; END; END;")]
    [InlineData("PARALLEL FOR @i = 1 TO 5 BEGIN BEGIN TRY SET @t = @t + 1; END TRY BEGIN CATCH PRINT 'x'; END CATCH; END;")]
    [InlineData("PARALLEL FOR @i = 1 TO 5 BEGIN WHILE @i < 0 SET @t = @t + 1; END;")]
    [InlineData("PARALLEL FOR @i = 1 TO 5 BEGIN SELECT @t = @t + 1; END;")]
    [InlineData("PARALLEL FOR @i = 1 TO 5 BEGIN DECLARE @x INT = @t; SET @t = @t + @x; END;")]
    [InlineData("PARALLEL BEGIN SET @t = @t + 1; SET @t = @t + 2; END;")]
    [InlineData("PARALLEL BEGIN SET @t = 5; SET @t = @t + 2; END;")]
    public async Task ASumOverTheBranches_IsAnError(string block)
    {
        var error = await Assert.ThrowsAnyAsync<ExecutionException>(() => RowAsync($"DECLARE @t INT = 0; {block} SELECT @t AS t;"));
        Assert.Contains("@t", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("PARALLEL FOR @i = 1 TO 5 BEGIN SET @t = @i * 2; SET @t = @t + 1; END;", 11)]
    [InlineData("PARALLEL FOR @i = 1 TO 5 BEGIN DECLARE @x INT = 1; SET @x = @x + 1; END;", 0)]
    [InlineData("PARALLEL FOR @i = 1 TO 5 BEGIN DECLARE @x INT = 1, @y INT = 2; SET @y = @y + @x; END;", 0)]
    [InlineData("PARALLEL FOR @i = 1 TO 1 BEGIN SET @t = @t + 1; END;", 1)]
    [InlineData("PARALLEL FOR @i = 1 TO 5 BEGIN IF @i = 2 SET @t = 7; END;", 7)]
    [InlineData("PARALLEL FOR @i = 1 TO 5 BEGIN SET @s = 'like @s'; END;", 0)]
    [InlineData("PARALLEL FOR @i = 1 TO 5 BEGIN SET @t = @i; IF @i = 5 CONTINUE; SET @t = 0; END;", 5)]
    [InlineData("PARALLEL BEGIN SET @t = @t + 1; SET @u = @u + 2; END; SET @t = @t + @u;", 3)]
    public async Task AVariableThatEachBranchUsesForItself_Works(string block, int expected) =>
        Assert.Equal(expected, Convert.ToInt32((await RowAsync($"DECLARE @t INT = 0; DECLARE @u INT = 0; DECLARE @s VARCHAR(20) = ''; {block} SELECT @t AS t;"))[0]));

    private static async Task<object?[]> RowAsync(string sql)
    {
        await using var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        await evaluator.Evaluate(new Lexer(sql).TokenizeToScript()).WaitAsync(TimeSpan.FromSeconds(30));
        var result = evaluator.LastResult!;
        return result.ColumnNames.Select(name => result.Rows[0][name]).ToArray();
    }
}
