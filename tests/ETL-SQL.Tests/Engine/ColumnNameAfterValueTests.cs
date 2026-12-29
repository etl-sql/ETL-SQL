using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>A number, a variable or <c>!</c> was taken as the name of the column before it (#454).</summary>
public sealed class ColumnNameAfterValueTests
{
    private const string Setup = "DECLARE @b INT = 2; CREATE TABLE #t (a INT); INSERT INTO #t VALUES (7); ";

    [Theory]
    [Trait("CompatBreak", "0.24")]
    [InlineData("SELECT a 1 FROM #t;")]
    [InlineData("SELECT a 1.5 FROM #t;")]
    [InlineData("SELECT a 1e3 FROM #t;")]
    [InlineData("SELECT a AS 1 FROM #t;")]
    [InlineData("SELECT a @b FROM #t;")]
    [InlineData("SELECT a AS @b FROM #t;")]
    [InlineData("SELECT 5!;")]
    [InlineData("SELECT a FROM #t 5;")]
    [InlineData("SELECT 0b101;")]
    [InlineData("SELECT 0o17;")]
    [InlineData("SELECT 5abc;")]
    [InlineData("SELECT 1.5f;")]
    [InlineData("SELECT 1e3x;")]
    public async Task AValueThatIsNotAName_IsAnError(string query) =>
        await Assert.ThrowsAnyAsync<ETLException>(() => RunAsync(Setup + query));

    [Theory]
    [InlineData("SELECT a [1] FROM #t;", "1")]
    [InlineData("SELECT a AS [1] FROM #t;", "1")]
    [InlineData("SELECT a \"@b\" FROM #t;", "@b")]
    [InlineData("SELECT 5 abc;", "abc")]
    [InlineData("SELECT 5 AS abc;", "abc")]
    [InlineData("SELECT 5[abc];", "abc")]
    [InlineData("SELECT a 'x y' FROM #t;", "x y")]
    [InlineData("SELECT a date FROM #t;", "date")]
    [InlineData("SELECT t.a FROM #t t;", "a")]
    public async Task AName_StillWorks(string query, string expected) =>
        Assert.Equal([expected], (await RunAsync(Setup + query)).ColumnNames);

    private static async Task<DataTable> RunAsync(string sql)
    {
        await using var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        await evaluator.Evaluate(new Lexer(sql).TokenizeToScript());
        return evaluator.LastResult!;
    }
}
