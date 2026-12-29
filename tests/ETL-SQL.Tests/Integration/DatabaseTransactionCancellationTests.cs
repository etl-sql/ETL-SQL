using System.Data.Common;
using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using MySqlConnector;
using Npgsql;
using Testcontainers.MsSql;
using Testcontainers.MySql;
using Testcontainers.PostgreSql;
using Xunit;

namespace ETL_SQL.Tests.Integration;

/// <summary>
/// GitHub #257 on real databases: a run cancelled inside BEGIN TRANSACTION, part way through a write,
/// used to leave its database transaction open (on PostgreSQL "idle in transaction", holding the
/// destination's lock) until the process exited. The evaluator stays alive after the cancellation, as
/// a REPL, Studio, serve or worker host does, and each check runs on a separate session. The WAITFOR
/// after the write makes the cancellation land while the transaction holds the write's locks, however
/// fast the write itself is.
///
/// <para>PostgreSQL and SQL Server run the reported SELECT INTO, whose TRUNCATE is transactional there.
/// MySQL's TRUNCATE commits implicitly (#260), so MySQL appends with INSERT INTO.</para>
/// </summary>
[Trait("Category", "Integration")]
public sealed class DatabaseTransactionCancellationTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "etlsql-gh257-db-" + Guid.NewGuid().ToString("N"));

    public DatabaseTransactionCancellationTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    private sealed record Database(
        string Connector,
        Func<DbConnection> Open,
        string LockTimeout,
        string LockingCount,
        string OpenTransactions);

    private static Database Postgres(string cs) => new(
        $"POSTGRES('{cs}')",
        () => new NpgsqlConnection(cs),
        "SET lock_timeout = '5s'",
        "SELECT COUNT(*) FROM d",
        "SELECT COUNT(*) FROM pg_stat_activity WHERE datname = current_database() AND state LIKE 'idle in transaction%'");

    private static Database SqlServer(string cs) => new(
        $"MSSQL('{cs}')",
        () => new SqlConnection(cs),
        "SET LOCK_TIMEOUT 5000",
        "SELECT COUNT(*) FROM d",
        "SELECT COUNT(*) FROM sys.dm_exec_sessions WHERE open_transaction_count > 0 AND session_id <> @@SPID");

    private static Database MySql(string cs) => new(
        $"MYSQL('{cs}')",
        () => new MySqlConnection(cs),
        "SET SESSION innodb_lock_wait_timeout = 5",
        // InnoDB reads without locking; a locking read waits for rows another transaction still holds.
        "SELECT COUNT(*) FROM d FOR UPDATE",
        "SELECT COUNT(*) FROM information_schema.innodb_trx WHERE trx_mysql_thread_id <> CONNECTION_ID()");

    private static async Task<long> Scalar(Database db, string sql)
    {
        await using var connection = db.Open();
        await connection.OpenAsync();
        await using (var setup = connection.CreateCommand())
        {
            // A lock left behind by the cancelled run fails the read here instead of hanging the test.
            setup.CommandText = db.LockTimeout;
            await setup.ExecuteNonQueryAsync();
        }
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 30;
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static async Task Execute(Database db, params string[] statements)
    {
        await using var connection = db.Open();
        await connection.OpenAsync();
        foreach (var sql in statements)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task Postgres_CancelledSelectInto_IsRolledBack_ReleasesItsLock_AndKeepsPriorWork()
    {
        await using var container = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await container.StartAsync();
        await Run(Postgres(container.GetConnectionString()), "SELECT a, b INTO db.d FROM big;");
        NpgsqlConnection.ClearAllPools();
    }

    [Fact]
    public async Task SqlServer_CancelledSelectInto_IsRolledBack_ReleasesItsLock_AndKeepsPriorWork()
    {
        await using var container = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();
        await container.StartAsync();
        await Run(SqlServer(container.GetConnectionString()), "SELECT a, b INTO db.d FROM big;");
        SqlConnection.ClearAllPools();
    }

    [Fact]
    public async Task MySql_CancelledInsert_IsRolledBack_ReleasesItsLocks_AndKeepsPriorWork()
    {
        // The MySQL connector writes with MySqlBulkCopy, which needs LOCAL INFILE on both sides.
        await using var container = new MySqlBuilder("mysql:8.0").WithUsername("root").WithCommand("--local-infile=1").Build();
        await container.StartAsync();
        await Run(MySql(container.GetConnectionString() + ";AllowLoadLocalInfile=true"), "INSERT INTO db.d SELECT a, b FROM big;");
        MySqlConnection.ClearAllPools();
    }

    private async Task Run(Database db, string write)
    {
        await Execute(db,
            "CREATE TABLE d (a VARCHAR(20), b VARCHAR(20))",
            "INSERT INTO d VALUES ('7', 'keep'), ('8', 'keep')",
            "CREATE TABLE run_log (m VARCHAR(20))");
        var big = Path.Combine(_directory, "big.csv").Replace('\\', '/');
        await File.WriteAllTextAsync(big, "a,b\n" + string.Concat(Enumerable.Range(0, 200_000).Select(i => $"{i},v{i}\n")));

        var provider = DependencyInjectionSetup.BuildServiceProvider();
        provider.GetRequiredService<ILogger>().SuppressConsole = true;
        var ev = provider.GetRequiredService<Evaluator>();
        ev.BatchSize = 1;
        await ev.Evaluate(Parse($"CREATE CONNECTION db AS {db.Connector};\nCREATE CONNECTION big AS FLATFILE(PATH='{big}');"));

        using (var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(1500)))
        {
            var error = await Record.ExceptionAsync(() => ev.Evaluate(Parse($"""
                INSERT INTO db.run_log SELECT 'before' AS m;
                BEGIN TRY
                  BEGIN TRANSACTION;
                  {write}
                  WAITFOR DELAY '00:00:30';
                  COMMIT;
                END TRY
                BEGIN CATCH
                  ROLLBACK;
                  THROW;
                END CATCH;
                """), cts.Token));
            Assert.IsAssignableFrom<OperationCanceledException>(error);
        }

        // Transaction state: nothing open in the engine or on the server.
        Assert.Equal(0, ev.TranCount);
        Assert.Equal(0L, await Scalar(db, db.OpenTransactions));

        // Lock released and the write undone; work committed before the transaction is kept.
        Assert.Equal(2L, await Scalar(db, db.LockingCount));
        Assert.Equal(2L, await Scalar(db, "SELECT COUNT(*) FROM d WHERE b = 'keep'"));
        Assert.Equal(1L, await Scalar(db, "SELECT COUNT(*) FROM run_log WHERE m = 'before'"));

        // The same long-lived evaluator runs and commits a new transaction.
        await ev.Evaluate(Parse("BEGIN TRANSACTION;\nINSERT INTO db.run_log SELECT 'after' AS m;\nCOMMIT;"));
        Assert.Equal(0, ev.TranCount);
        Assert.Equal(2L, await Scalar(db, "SELECT COUNT(*) FROM run_log"));
    }

    private static Script Parse(string sql) => new Parser(new Lexer(sql).Tokenize(), sql).Parse();
}
