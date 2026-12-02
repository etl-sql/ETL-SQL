using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Connectors;

/// <summary>
/// EXECUTE ... INTO on a real SQLite file: the last result-producing rowset wins. SQLite read only
/// the first rowset, so SELECT 11; SELECT 22; captured 11.
/// </summary>
public sealed class SqliteExecuteCaptureTests
{
    private static Script Parse(string sql) => new Parser(new Lexer(sql).Tokenize(), sql).Parse();

    private static async Task WithSqlite(Func<Evaluator, string, Task> test)
    {
        var directory = Path.Combine(Path.GetTempPath(), "etlsql-exec-capture-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "c.db");
        try
        {
            var provider = DependencyInjectionSetup.BuildServiceProvider();
            await using var providerLifetime = provider as IAsyncDisposable;
            provider.GetRequiredService<ILogger>().SuppressConsole = true;
            var evaluator = provider.GetRequiredService<Evaluator>();
            await evaluator.Evaluate(Parse($"CREATE CONNECTION db AS SQLITE(DATABASE='{path.Replace('\\', '/')}');"));
            await test(evaluator, path);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task<ETL_SQL.Data.DataTable> Capture(Evaluator ev, string body)
    {
        await ev.Evaluate(Parse($"EXECUTE db INTO #r\nBEGIN\n{body}\nEND"));
        await ev.Evaluate(Parse("SELECT * FROM #r;"));
        return ev.LastResult!;
    }

    private static long Num(object? value) => Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public async Task LastRowset_Wins() => await WithSqlite(async (ev, _) =>
    {
        var r = await Capture(ev, "SELECT 11 AS v; SELECT 22 AS v;");
        Assert.Equal(22L, Num(Assert.Single(r.Rows)["v"]));
    });

    [Fact]
    public async Task LastRowset_BringsItsOwnColumns() => await WithSqlite(async (ev, _) =>
    {
        var r = await Capture(ev, "SELECT 1 AS a, 2 AS b; SELECT 'x' AS name;");
        Assert.Equal(["name"], r.ColumnNames);
        Assert.Equal("x", Assert.Single(r.Rows)["name"]);
    });

    [Fact]
    public async Task StatementsWithoutRowsets_DoNotReplaceIt() => await WithSqlite(async (ev, _) =>
    {
        var r = await Capture(ev, "CREATE TABLE t(x INTEGER); SELECT 5 AS v; INSERT INTO t VALUES (1); DROP TABLE t;");
        Assert.Equal(5L, Num(Assert.Single(r.Rows)["v"]));
    });

    [Fact]
    public async Task EmptyFinalRowset_IsCapturedWithItsSchema() => await WithSqlite(async (ev, _) =>
    {
        var r = await Capture(ev, "SELECT 1 AS a; SELECT 2 AS b WHERE 1 = 0;");
        Assert.Empty(r.Rows);
        Assert.Equal(["b"], r.ColumnNames);
    });

    [Fact]
    public async Task NoRowsetAtAll_KeepsTheRowCountResult() => await WithSqlite(async (ev, _) =>
    {
        var r = await Capture(ev, "CREATE TABLE t(x INTEGER); INSERT INTO t VALUES (1), (2);");
        Assert.Equal(["RowsAffected"], r.ColumnNames);
    });

    [Fact]
    public async Task LargeRowset_StaysOneResultSet() => await WithSqlite(async (ev, _) =>
    {
        await ev.Evaluate(Parse("""
            EXECUTE db INTO #r
            BEGIN
                WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 10000) SELECT i FROM n;
                WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 10001) SELECT i AS j FROM n;
            END
            """));
        Assert.Equal(2, ev.LastResultSets.Count);
        await ev.Evaluate(Parse("SELECT COUNT(*) AS n FROM #r;"));
        Assert.Equal(10001L, Num(Assert.Single(ev.LastResult!.Rows)["n"]));
    });

    [Fact]
    public async Task LaterFailure_LeavesTheDestinationAsItWas() => await WithSqlite(async (ev, path) =>
    {
        await Capture(ev, "SELECT 'before' AS v;");

        await Assert.ThrowsAnyAsync<Exception>(() => ev.Evaluate(Parse(
            "EXECUTE db INTO #r\nBEGIN\nCREATE TABLE side(x INTEGER); INSERT INTO side VALUES (1); SELECT 'after' AS v; SELECT * FROM missing_table;\nEND")));

        await ev.Evaluate(Parse("SELECT * FROM #r;"));
        Assert.Equal("before", Assert.Single(ev.LastResult!.Rows)["v"]);

        // A raw block is not wrapped in a transaction: statements before the failure stay done.
        await using var check = new SqliteConnection($"Data Source={path};Pooling=False");
        await check.OpenAsync();
        using var cmd = check.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM side";
        Assert.Equal(1L, (long)(await cmd.ExecuteScalarAsync())!);
    });

    [Fact]
    public async Task DynamicExec_CountsRowsetsNotBatches_AndItsIntoStillConcatenates() => await WithSqlite(async (ev, _) =>
    {
        // EXEC (...) AT keeps its established INTO: every rowset, under the first one's columns.
        // Changing it to the block's last-rowset rule is left to an owner decision.
        await ev.Evaluate(Parse("""
            DECLARE @sql VARCHAR(400) = 'WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 10001) SELECT i AS v FROM n; SELECT 0 AS v;';
            EXEC (@sql) AT db INTO #d;
            """));
        Assert.Equal(2, ev.LastResultSets.Count);
        Assert.Equal(10001, ev.LastResultSets[0].Rows.Count);
        await ev.Evaluate(Parse("SELECT COUNT(*) AS n FROM #d;"));
        Assert.Equal(10002L, Num(Assert.Single(ev.LastResult!.Rows)["n"]));
    });
}
