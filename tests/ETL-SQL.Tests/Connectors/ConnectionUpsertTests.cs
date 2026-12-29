using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Parser;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Connectors;

/// <summary>
/// Re-running or altering a connection rebuilds it from the target it was declared with. The
/// upsert used to start from <see cref="IDataSource.Path"/>, which the database connectors fill
/// with a label, so a second F5 of CREATE CONNECTION db AS SQLITE(DATABASE = ...) opened a
/// database named "SQLITE".
/// </summary>
public sealed class ConnectionUpsertTests
{
    private static Script Parse(string sql) => new Parser(new Lexer(sql).Tokenize(), sql).Parse();

    private static async Task WithFolder(bool interactive, Func<Evaluator, string, Task> test)
    {
        var directory = Path.Combine(Path.GetTempPath(), "etlsql-upsert-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var provider = DependencyInjectionSetup.BuildServiceProvider();
            await using var providerLifetime = provider as IAsyncDisposable;
            provider.GetRequiredService<ILogger>().SuppressConsole = true;
            var evaluator = provider.GetRequiredService<Evaluator>();
            evaluator.InteractiveMode = interactive;
            await test(evaluator, directory.Replace('\\', '/'));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    private static string ConnectionStringOf(Evaluator evaluator, string name)
        => Assert.IsAssignableFrom<IDatabaseSource>(evaluator.Connections[name]).ConnectionString;

    private static async Task<long> Scalar(Evaluator evaluator, string sql)
    {
        await evaluator.Evaluate(Parse($"DROP TABLE IF EXISTS #v;\nEXECUTE db INTO #v\nBEGIN\n    {sql}\nEND\nSELECT * FROM #v;"));
        var row = Assert.Single(evaluator.LastResult!.Rows);
        return Convert.ToInt64(row[0]);
    }

    [Fact]
    public async Task InteractiveRerun_OfStructuredSqlite_KeepsItsDatabase() => await WithFolder(true, async (ev, dir) =>
    {
        var create = $"CREATE CONNECTION db AS SQLITE(DATABASE = '{dir}/a.db');";
        await ev.Evaluate(Parse(create));
        await Scalar(ev, "CREATE TABLE IF NOT EXISTS t(x INTEGER); INSERT INTO t VALUES (1); SELECT COUNT(*) FROM t;");
        var first = ev.Connections["db"];

        await ev.Evaluate(Parse(create));
        await ev.Evaluate(Parse(create));

        Assert.NotSame(first, ev.Connections["db"]);
        Assert.Contains("a.db", ConnectionStringOf(ev, "db"));
        Assert.Equal(1L, await Scalar(ev, "SELECT COUNT(*) FROM t;"));
        Assert.False(File.Exists(Path.Combine(dir, "SQLITE")));
    });

    [Fact]
    public async Task InteractiveRerun_WithANewDatabase_Retargets() => await WithFolder(true, async (ev, dir) =>
    {
        await ev.Evaluate(Parse($"CREATE CONNECTION db AS SQLITE(DATABASE = '{dir}/a.db');"));
        await Scalar(ev, "CREATE TABLE t(x INTEGER); SELECT 1;");

        await ev.Evaluate(Parse($"CREATE CONNECTION db AS SQLITE(DATABASE = '{dir}/b.db');"));

        Assert.Contains("b.db", ConnectionStringOf(ev, "db"));
        Assert.Equal(0L, await Scalar(ev, "SELECT COUNT(*) FROM sqlite_master WHERE name = 't';"));
    });

    [Fact]
    public async Task InteractiveRerun_OfAnExplicitPath_KeepsIt() => await WithFolder(true, async (ev, dir) =>
    {
        var create = $"CREATE CONNECTION db AS SQLITE('Data Source={dir}/c.db;');";
        await ev.Evaluate(Parse(create));
        await ev.Evaluate(Parse(create));
        Assert.Contains("c.db", ConnectionStringOf(ev, "db"));
        Assert.Equal(1L, await Scalar(ev, "SELECT 1;"));
    });

    [Fact]
    public async Task CreateOrAlter_OfStructuredSqlite_AddsAnOption() => await WithFolder(false, async (ev, dir) =>
    {
        await ev.Evaluate(Parse($"CREATE CONNECTION db AS SQLITE(DATABASE = '{dir}/d.db');"));
        await ev.Evaluate(Parse("CREATE OR ALTER CONNECTION db AS SQLITE(BUSY_TIMEOUT_MS = 2000);"));
        Assert.Contains("d.db", ConnectionStringOf(ev, "db"));
        Assert.Equal("2000", ev.Connections["db"].Options!["BUSY_TIMEOUT_MS"]);
        Assert.Equal(1L, await Scalar(ev, "SELECT 1;"));
    });

    [Fact]
    public async Task AlterConnection_OfStructuredSqlite_KeepsItsDatabase() => await WithFolder(false, async (ev, dir) =>
    {
        await ev.Evaluate(Parse($"CREATE CONNECTION db AS SQLITE(DATABASE = '{dir}/e.db');"));
        await ev.Evaluate(Parse("ALTER CONNECTION db WITH (BUSY_TIMEOUT_MS = 2000);"));
        Assert.Contains("e.db", ConnectionStringOf(ev, "db"));
        Assert.Equal(1L, await Scalar(ev, "SELECT 1;"));
    });

    [Fact]
    public async Task NonInteractiveRerun_IsStillRejected() => await WithFolder(false, async (ev, dir) =>
    {
        var create = $"CREATE CONNECTION db AS SQLITE(DATABASE = '{dir}/f.db');";
        await ev.Evaluate(Parse(create));
        var ex = await Assert.ThrowsAsync<ExecutionException>(() => ev.Evaluate(Parse(create)));
        Assert.Contains("already exists", ex.Message);
    });

    [Fact]
    public async Task FailedReplacement_KeepsTheEarlierConnection() => await WithFolder(true, async (ev, dir) =>
    {
        await ev.Evaluate(Parse($"CREATE CONNECTION db AS SQLITE(DATABASE = '{dir}/g.db');"));
        var before = ev.Connections["db"];

        await Assert.ThrowsAnyAsync<Exception>(() =>
            ev.Evaluate(Parse($"CREATE CONNECTION db AS SQLITE(DATABASE = '{dir}/g.db', JOURNAL_MODE = 'NOPE');")));

        Assert.Same(before, ev.Connections["db"]);
        Assert.Equal(1L, await Scalar(ev, "SELECT 1;"));
    });
}
