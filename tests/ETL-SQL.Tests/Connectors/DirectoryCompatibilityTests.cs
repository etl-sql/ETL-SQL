using System;
using System.IO;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Connectors;

[Trait("CompatBreak", "0.24")]
public sealed class DirectoryCompatibilityTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();

    public void Dispose() => _root.Delete(true);

    private async Task<Evaluator> CreateAsync()
    {
        await File.WriteAllTextAsync(Path.Combine(_root.FullName, "one.csv"), "");
        var eval = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        eval.WorkingDirectory = _root.FullName;
        eval.SecurityService.IsTestMode = true;
        eval.IsPersistentSession = false;
        await Run(eval, "CREATE CONNECTION listing AS DIRECTORY(PATH = '.', CREATE = OFF);");
        return eval;
    }

    private static Task Run(Evaluator eval, string sql) =>
        eval.Evaluate(new Parser(new Lexer(sql).Tokenize(), sql).Parse());

    [Fact]
    public async Task OrdinaryFileNameColumnDoesNotAcquireDirectoryAliases()
    {
        await using var eval = await CreateAsync();
        await Run(eval, """
            SELECT 'a' AS file_name, 'b' AS Name INTO #ordinary;
            SELECT * EXCLUDE (Name) FROM #ordinary;
            """);
        Assert.Equal("file_name", Assert.Single(eval.LastResult!.ColumnNames));
        Assert.Equal("a", Assert.Single(eval.LastResult.Rows)["file_name"]);
    }

    [Fact]
    public async Task ModifierResolvesNameOnEachSideOfJoin()
    {
        await using var eval = await CreateAsync();
        await Run(eval, """
            SELECT 'keep' AS file_name, 'one.csv' AS Name INTO #ordinary;
            SELECT * EXCLUDE (Name) FROM #ordinary w JOIN DIRECTORY('.') d ON w.Name = d.file_name;
            """);
        var result = eval.LastResult!;
        Assert.DoesNotContain("Name", result.ColumnNames);
        Assert.Equal(9, result.ColumnNames.Count);
        Assert.Equal("keep", Assert.Single(result.Rows)["file_name"]);
        await Run(eval, """
            SELECT w.Name AS original, w.file_name AS kept, d.Name AS legacy, d.file_name AS canonical, FileName AS bare
            FROM #ordinary w JOIN DIRECTORY('.') d ON w.Name = d.file_name;
            """);
        var row = Assert.Single(eval.LastResult!.Rows);
        Assert.Equal("keep", row["kept"]);
        Assert.Equal("one.csv", row["bare"]);
        Assert.Equal("one.csv", row["original"]);
        Assert.Equal("one.csv", row["legacy"]);
        Assert.Equal("one.csv", row["canonical"]);
    }

    [Theory]
    [InlineData("Json", "JOIN")]
    [InlineData("Arrow", "JOIN")]
    [InlineData("Json", "LEFT JOIN")]
    [InlineData("Arrow", "LEFT JOIN")]
    public async Task LegacyKeyOnRightSurvivesSpilledJoin(string format, string join)
    {
        await using var eval = await CreateAsync();
        await File.WriteAllTextAsync(Path.Combine(_root.FullName, "two.csv"), "");
        eval.SpillFormat = format;
        await Run(eval, $"""
            SET JOIN_SPILL_THRESHOLD = 1;
            CREATE TABLE #wanted (f VARCHAR(50));
            INSERT INTO #wanted VALUES ('one.csv'), ('missing.csv');
            SELECT w.f, d.Name AS matched FROM #wanted w {join} DIRECTORY('.') d ON w.f = d.Name;
            """);
        Assert.True(eval.Telemetry.TotalSpilledBytes > 0);
        var rows = eval.LastResult!.Rows;
        Assert.Equal(join == "JOIN" ? 1 : 2, rows.Count);
        Assert.Equal("one.csv", Assert.Single(rows, r => Equals(r["f"], "one.csv"))["matched"]);
        if (join == "LEFT JOIN")
            Assert.Null(Assert.Single(rows, r => Equals(r["f"], "missing.csv"))["matched"]);
    }

    [Theory]
    [InlineData("DIRECTORY('.')", "Name")]
    [InlineData("FILE_LIST('.')", "Name")]
    [InlineData("listing", "FileName")]
    public async Task WildcardAndLoopUseDirectoryAliases(string source, string legacy)
    {
        await using var eval = await CreateAsync();
        await Run(eval, $"SELECT * FROM {source};");
        Assert.Equal(9, eval.LastResult!.ColumnNames.Count);
        Assert.DoesNotContain(legacy, eval.LastResult.ColumnNames);
        Assert.Equal("file_name", eval.LastResult.ColumnNames[0]);
        await Run(eval, $"SELECT * EXCLUDE ({legacy}) FROM {source};");
        Assert.Equal(8, eval.LastResult!.ColumnNames.Count);
        Assert.DoesNotContain("file_name", eval.LastResult.ColumnNames);
        await Run(eval, $"SELECT * REPLACE (UPPER({legacy}) AS {legacy}) FROM {source};");
        Assert.Equal("ONE.CSV", Assert.Single(eval.LastResult!.Rows)["file_name"]);
        await Run(eval, $"SELECT * RENAME ({legacy} AS n) FROM {source};");
        Assert.Equal("one.csv", Assert.Single(eval.LastResult!.Rows)["n"]);
        await Run(eval, $"""
            SELECT * INTO #n FROM {source};
            DECLARE @seen VARCHAR(50);
            FOREACH @f IN #n BEGIN SET @seen = @f.{legacy}; END
            SELECT @seen AS seen;
            """);
        Assert.Equal("one.csv", Assert.Single(eval.LastResult!.Rows)["seen"]);
        foreach (var loop in new[] { source, $"(SELECT * FROM {source})", $"(SELECT d.* FROM {source} d)" })
        {
            await Run(eval, $"""
                DECLARE @direct VARCHAR(50);
                FOREACH @f IN {loop} BEGIN SET @direct = @f.{legacy}; END
                SELECT @direct AS seen;
                """);
            Assert.Equal("one.csv", Assert.Single(eval.LastResult!.Rows)["seen"]);
        }
    }
}
