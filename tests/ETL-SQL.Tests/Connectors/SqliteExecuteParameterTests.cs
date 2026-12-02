using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Connectors;

/// <summary>
/// EXECUTE ... WITH against a real SQLite file. Before the fix only the compiler's @p0 names bound:
/// ? failed with "Must add values for the following parameters: , " and ?1 with "... ?1, ?2".
/// </summary>
public sealed class SqliteExecuteParameterTests
{
    private static Script Parse(string sql) => new Parser(new Lexer(sql).Tokenize(), sql).Parse();

    private static async Task WithSqlite(Func<Evaluator, Task> test)
    {
        var directory = Path.Combine(Path.GetTempPath(), "etlsql-exec-params-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "p.db");
        try
        {
            var provider = DependencyInjectionSetup.BuildServiceProvider();
            await using var providerLifetime = provider as IAsyncDisposable;
            provider.GetRequiredService<ILogger>().SuppressConsole = true;
            var evaluator = provider.GetRequiredService<Evaluator>();
            await evaluator.Evaluate(Parse($"CREATE CONNECTION db AS SQLITE(DATABASE='{path.Replace('\\', '/')}');"));
            await test(evaluator);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    // Pass-through values come back as SQLite stores them; a decimal WITH value is TEXT, such as "3.0".
    private static long Num(object? value) => (long)Convert.ToDecimal(value, System.Globalization.CultureInfo.InvariantCulture);

    private static async Task<Dictionary<string, object?>> Row(Evaluator evaluator, string script)
    {
        await evaluator.Evaluate(Parse(script + "\nSELECT * FROM #out;"));
        var row = Assert.Single(evaluator.LastResult!.Rows);
        return new Dictionary<string, object?>(row.Columns, StringComparer.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("SELECT ? AS a", 3L)]
    [InlineData("SELECT ? + ? AS a", 7L)]
    [InlineData("SELECT ?1 AS a", 3L)]
    [InlineData("SELECT ?2 - ?1 AS a", 1L)]
    [InlineData("SELECT ?1 * ?1 + ?2 AS a", 13L)]
    [InlineData("SELECT @p0 + @p1 AS a", 7L)]
    [InlineData("SELECT ? AS x, ?2 AS a", 4L)]
    public async Task Markers_BindNatively(string select, long expected) => await WithSqlite(async ev =>
    {
        var row = await Row(ev, $"EXECUTE db INTO #out WITH (3, 4)\nBEGIN\n    {select};\nEND");
        Assert.Equal(expected, Num(row["a"]));
    });

    [Fact]
    public async Task MultiDigitIndex_BindsTheTenthValue() => await WithSqlite(async ev =>
    {
        var row = await Row(ev, "EXECUTE db INTO #out WITH (1,2,3,4,5,6,7,8,9,10,11)\nBEGIN\n    SELECT ?10 AS a, ?11 AS b, ?1 AS c;\nEND");
        Assert.Equal(10L, Num(row["a"]));
        Assert.Equal(11L, Num(row["b"]));
        Assert.Equal(1L, Num(row["c"]));
    });

    [Fact]
    public async Task Values_KeepTheirTypes() => await WithSqlite(async ev =>
    {
        var row = await Row(ev, """
            DECLARE @name VARCHAR(50) = 'O''Brien? yes';
            DECLARE @amount DECIMAL(10,2) = 12.50;
            DECLARE @day DATE = '2026-01-02';
            DECLARE @missing INT = NULL;
            EXECUTE db INTO #out WITH (@name, @amount, @day, @missing, 42)
            BEGIN
                SELECT ?1 AS name, ?2 * 2 AS doubled, ?3 AS day, ?4 IS NULL AS was_null, ?5 + 1 AS n;
            END
            """);
        Assert.Equal("O'Brien? yes", row["name"]);
        Assert.Equal(25.0, Convert.ToDouble(row["doubled"]), 3);
        Assert.StartsWith("2026-01-02", Convert.ToString(row["day"], System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(1L, Num(row["was_null"]));
        Assert.Equal(43L, Num(row["n"]));
    });

    [Fact]
    public async Task QuestionMarksInLiteralsAndIdentifiers_AreNotParameters() => await WithSqlite(async ev =>
    {
        var row = await Row(ev, """
            EXECUTE db INTO #out WITH (5)
            BEGIN
                -- why ?
                SELECT '?' AS q, 'it''s ?1' AS s, ? AS v, 1 AS [what?] /* ?2 */;
            END
            """);
        Assert.Equal("?", row["q"]);
        Assert.Equal("it's ?1", row["s"]);
        Assert.Equal(5L, Num(row["v"]));
        Assert.Equal(1L, Num(row["what?"]));
    });

    [Fact]
    public async Task MultiStatementBlock_BindsAcrossStatements() => await WithSqlite(async ev =>
    {
        var row = await Row(ev, """
            EXECUTE db INTO #out WITH (7, 'seven')
            BEGIN
                CREATE TABLE items(id INTEGER, label TEXT);
                INSERT INTO items VALUES (?1, ?2);
                SELECT label AS a FROM items WHERE id = ?1;
            END
            """);
        Assert.Equal("seven", row["a"]);
    });

    [Fact]
    public async Task RunScript_SendsTheBlockTextAsWritten() => await WithSqlite(async ev =>
    {
        // RUN SCRIPT parsed the child without its source, so the block was rebuilt from ETL-SQL
        // tokens: [what?] lost its brackets and its ? became a parameter.
        var child = Path.Combine(Path.GetTempPath(), "etlsql-exec-child-" + Guid.NewGuid().ToString("N") + ".etlsql");
        await File.WriteAllTextAsync(child, """
            EXECUTE db INTO #out WITH (5)
            BEGIN
                SELECT '?' AS q, ? AS v, 1 AS [what?];
            END
            """);
        try
        {
            var row = await Row(ev, $"RUN SCRIPT '{child.Replace('\\', '/')}';");
            Assert.Equal("?", row["q"]);
            Assert.Equal(5L, Num(row["v"]));
            Assert.Equal(1L, Num(row["what?"]));
        }
        finally
        {
            File.Delete(child);
        }
    });

    [Fact]
    public async Task NoWith_LeavesNativeTextAlone() => await WithSqlite(async ev =>
    {
        var row = await Row(ev, "EXECUTE db INTO #out\nBEGIN\n    SELECT '?1' AS a;\nEND");
        Assert.Equal("?1", row["a"]);
    });

    [Theory]
    [InlineData("SELECT ?0 AS a", "?0")]
    [InlineData("SELECT ?3 AS a", "?3")]
    [InlineData("SELECT ?, ?, ? AS a", "bare marker number 3")]
    public async Task BadMarkers_AreReportedByName(string select, string expected) => await WithSqlite(async ev =>
    {
        var ex = await Assert.ThrowsAnyAsync<Exception>(() =>
            ev.Evaluate(Parse($"EXECUTE db INTO #out WITH (3, 4)\nBEGIN\n    {select};\nEND")));
        Assert.Contains(expected, ex.ToString());
    });
}
