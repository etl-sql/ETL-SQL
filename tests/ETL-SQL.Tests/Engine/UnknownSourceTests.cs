using System;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Core;
using ETL_SQL.Core.Data;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>
/// Reading a temp table or dataset nothing created must fail. Reads and writes shared one
/// resolution path that created an empty table for any unknown <c>#name</c> or <c>&amp;name</c>,
/// so a misspelt table returned no rows and the script succeeded.
/// </summary>
public sealed class UnknownSourceTests
{
    [Theory]
    [InlineData("SELECT * FROM #mistyped;", "#mistyped")]
    [InlineData("SELECT * FROM &mistyped;", "&mistyped")]
    [InlineData("SELECT COUNT(*) AS n FROM #mistyped;", "#mistyped")]
    [InlineData("SELECT a FROM #mistyped WHERE a > 1 ORDER BY a;", "#mistyped")]
    [InlineData("SELECT t.a FROM (SELECT 1 AS a) t JOIN #mistyped m ON t.a = m.a;", "#mistyped")]
    [InlineData("SELECT t.a FROM (SELECT 1 AS a) t LEFT JOIN #mistyped m ON t.a = m.a;", "#mistyped")]
    [InlineData("SELECT a FROM (SELECT * FROM #mistyped) s;", "#mistyped")]
    [InlineData("SELECT 1 AS a WHERE EXISTS (SELECT 1 FROM #mistyped);", "#mistyped")]
    [InlineData("CREATE TABLE #real (a INT); INSERT INTO #real SELECT a FROM #mistyped;", "#mistyped")]
    [InlineData("SELECT a INTO #copy FROM #mistyped;", "#mistyped")]
    [InlineData("CREATE TABLE #real (a INT); SELECT a FROM #real UNION ALL SELECT a FROM #mistyped;", "#mistyped")]
    [InlineData("TRUNCATE TABLE #mistyped;", "#mistyped")]
    [InlineData("ALTER TABLE #mistyped ADD b INT;", "#mistyped")]
    public async Task ReadingASourceNothingCreatedFails(string sql, string name)
    {
        var failure = await Assert.ThrowsAnyAsync<Exception>(() => Run(sql));
        Assert.Contains($"Unknown source '{name}'", failure.ToString());
    }

    [Theory]
    [InlineData("DELETE FROM #mistyped WHERE a = 1;")]
    [InlineData("UPDATE #mistyped SET a = 1;")]
    public async Task ChangingRowsOfASourceNothingCreatedFails(string sql)
    {
        var failure = await Assert.ThrowsAnyAsync<Exception>(() => Run(sql));
        Assert.Matches("Unknown.*#mistyped", failure.ToString());
    }

    // #397. Before v0.24.0 each of these created the table, so a misspelt name took the rows without a message.
    [Theory]
    [Trait("CompatBreak", "0.24")]
    [InlineData("INSERT INTO #mistyped VALUES (1);")]
    [InlineData("INSERT INTO #mistyped (a, b) VALUES (1, 2);")]
    [InlineData("INSERT INTO #mistyped SELECT 1 AS a;")]
    [InlineData("INSERT INTO &mistyped SELECT 1 AS a;")]
    public async Task InsertingIntoATableNothingCreatedFailsAndCreatesNothing(string sql)
    {
        await using var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        var failure = await Assert.ThrowsAnyAsync<Exception>(() => evaluator.Evaluate(new Lexer(sql).TokenizeToScript()));
        Assert.Matches("Unknown INSERT target '[#&]mistyped'.*CREATE TABLE.*SELECT ... INTO", failure.ToString());
        Assert.DoesNotContain(evaluator.Connections.Keys, name => name.EndsWith("mistyped", StringComparison.Ordinal));
    }

    // #402. The load reported its rows, but the table it created had no columns, so every value was lost.
    [Theory]
    [Trait("CompatBreak", "0.24")]
    [InlineData("#mistyped")]
    [InlineData("#mistyped (a, b)")]
    [InlineData("&mistyped")]
    public async Task BulkInsertingIntoATableNothingCreatedFailsAndCreatesNothing(string target)
    {
        await WithCsv(async (evaluator, path) =>
        {
            var failure = await Assert.ThrowsAnyAsync<Exception>(() => evaluator.Evaluate(
                new Lexer($"BULK INSERT {target} FROM '{path}' WITH (HEADER = TRUE);").TokenizeToScript()));
            Assert.Matches("Unknown BULK INSERT target '[#&]mistyped'.*CREATE TABLE", failure.ToString());
            Assert.DoesNotContain(evaluator.Connections.Keys, name => name.EndsWith("mistyped", StringComparison.Ordinal));
        });
    }

    [Fact]
    public async Task ADryRunWarnsAboutABulkInsertIntoATableNothingCreated()
    {
        await WithCsv(async (evaluator, path) =>
        {
            await evaluator.Evaluate(new Lexer(
                $"SET WHAT_IF ON; BULK INSERT #made FROM '{path}' WITH (HEADER = TRUE); SET WHAT_IF OFF;").TokenizeToScript());
            Assert.Contains(evaluator.Messages, message => message.Message.Contains("WHAT IF: nothing has created '#made'", StringComparison.Ordinal));
            Assert.DoesNotContain("#made", evaluator.Connections.Keys);
        });
    }

    [Fact]
    public async Task BulkInsertFillsATableTheScriptCreated()
    {
        await WithCsv(async (evaluator, path) =>
        {
            await evaluator.Evaluate(new Lexer(
                $"CREATE TABLE #made (a INT, b INT); BULK INSERT #made FROM '{path}' WITH (HEADER = TRUE); SELECT a + b AS v FROM #made;").TokenizeToScript());
            Assert.Equal("3", TypeConverter.ToInvariantText(Assert.Single(evaluator.LastResult!.Rows)["v"]));
        });
    }

    private static async Task WithCsv(Func<Evaluator, string, Task> test)
    {
        var folder = System.IO.Directory.CreateTempSubdirectory("bulk-");
        try
        {
            var path = System.IO.Path.Combine(folder.FullName, "b.csv");
            await System.IO.File.WriteAllTextAsync(path, "a,b\n1,2\n");
            await using var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
            await test(evaluator, path);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    // A dry run does not create the table of INTO, so a correct script must not fail in it.
    [Theory]
    [InlineData("SELECT 1 AS a INTO #made;")]
    [InlineData("EXEC ('SELECT 1 AS a') INTO #made;")]
    public async Task ADryRunWarnsAboutATableNothingCreated(string create)
    {
        await using var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        await evaluator.Evaluate(new Lexer($"SET WHAT_IF ON; {create} INSERT INTO #made VALUES (2);").TokenizeToScript());
        Assert.Contains(evaluator.Messages, message => message.Message.Contains("WHAT IF: nothing has created '#made'", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ADryRunDoesNotMakeTheTableKnownToTheRealRun()
    {
        await using var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        var failure = await Assert.ThrowsAnyAsync<Exception>(() => evaluator.Evaluate(
            new Lexer("SET WHAT_IF ON; SELECT 1 AS a INTO #made; INSERT INTO #made VALUES (2); SET WHAT_IF OFF; INSERT INTO #made VALUES (2);").TokenizeToScript()));
        Assert.Contains("Unknown INSERT target '#made'", failure.ToString());
    }

    [Fact]
    public async Task AFailedReadDoesNotCreateTheTable()
    {
        var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        await Assert.ThrowsAnyAsync<Exception>(() => evaluator.Evaluate(new Lexer("SELECT * FROM #mistyped;").TokenizeToScript()));
        await Assert.ThrowsAnyAsync<Exception>(() => evaluator.Evaluate(new Lexer("SELECT * FROM #mistyped;").TokenizeToScript()));
    }

    [Theory]
    [InlineData("SELECT 7 AS a INTO #made; SELECT a AS v FROM #made;")]
    [InlineData("CREATE TABLE #made (a INT); INSERT INTO #made VALUES (7); SELECT a AS v FROM #made;")]
    [InlineData("SELECT 7 AS a INTO &made; SELECT a AS v FROM &made;")]
    [InlineData("WITH made AS (SELECT 7 AS a) SELECT a AS v FROM made;")]
    [InlineData("EXEC ('SELECT 7 AS a') INTO #made; SELECT a AS v FROM #made;")]
    [InlineData("DECLARE @sql STRING = 'SELECT 7 AS a'; EXEC (@sql) INTO #made; SELECT a AS v FROM #made;")]
    public async Task ASourceTheScriptCreatedStillReads(string sql)
    {
        var rows = await Run(sql);
        Assert.StartsWith("7", TypeConverter.ToInvariantText(Assert.Single(rows)["v"]));
    }

    [Fact]
    public async Task ExecIntoFailsWhenTheSqlReturnsNothing()
    {
        var failure = await Assert.ThrowsAnyAsync<Exception>(() => Run("EXEC ('DECLARE @x INT = 1;') INTO #made;"));
        Assert.Contains("returned no result set", failure.ToString());
    }

    [Fact]
    public async Task AnEmptyCreatedTableReadsAsNoRows()
    {
        Assert.Empty(await Run("CREATE TABLE #made (a INT); SELECT a AS v FROM #made;"));
    }

    private static async Task<Row[]> Run(string sql)
    {
        var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        await evaluator.Evaluate(new Lexer(sql).TokenizeToScript());
        return evaluator.LastResult!.Rows.ToArray();
    }
}
