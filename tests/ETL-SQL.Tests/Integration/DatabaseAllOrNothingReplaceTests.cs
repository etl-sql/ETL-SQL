using System.Data.Common;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Parser;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using MySqlConnector;
using Npgsql;
using Oracle.ManagedDataAccess.Client;
using Testcontainers.MsSql;
using Testcontainers.MySql;
using Testcontainers.Oracle;
using Testcontainers.PostgreSql;
using Xunit;

namespace ETL_SQL.Tests.Integration;

public sealed class PostgresAllOrNothingReplaceTests(PostgresAllOrNothingReplaceTests.Server server)
    : DatabaseAllOrNothingReplaceTests(server), IClassFixture<PostgresAllOrNothingReplaceTests.Server>
{
    public sealed class Server : IReplaceTestServer, IAsyncLifetime
    {
        private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:16-alpine").Build();
        public Task InitializeAsync() => _container.StartAsync();
        public async Task DisposeAsync() { NpgsqlConnection.ClearAllPools(); await _container.DisposeAsync(); }
        public string Type => "POSTGRES";
        public string LockTimeout => "SET lock_timeout = '500ms'";
        public int Port => new NpgsqlConnectionStringBuilder(_container.GetConnectionString()).Port;
        public string ConnectionString(int? port = null) =>
            new NpgsqlConnectionStringBuilder(_container.GetConnectionString()) { Host = "127.0.0.1", Port = port ?? Port, Pooling = false }.ConnectionString;
        public DbConnection Open() => new NpgsqlConnection(ConnectionString());
        // The whole query message, because the driver's own startup batch also contains the word.
        public bool IsCommit(byte[] data, int count) => Encoding.Latin1.GetString(data, 0, count).Contains("Q\0\0\0\u000bCOMMIT\0", StringComparison.Ordinal);
    }
}

public sealed class SqlServerAllOrNothingReplaceTests(SqlServerAllOrNothingReplaceTests.Server server)
    : DatabaseAllOrNothingReplaceTests(server), IClassFixture<SqlServerAllOrNothingReplaceTests.Server>
{
    public sealed class Server : IReplaceTestServer, IAsyncLifetime
    {
        private readonly MsSqlContainer _container = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();
        public Task InitializeAsync() => _container.StartAsync();
        public async Task DisposeAsync() { SqlConnection.ClearAllPools(); await _container.DisposeAsync(); }
        public string Type => "MSSQL";
        public string LockTimeout => "SET LOCK_TIMEOUT 500";
        public int Port => _container.GetMappedPublicPort(1433);
        // Unencrypted after login, so the proxy can recognize the commit. No reconnect behind the test's back.
        public string ConnectionString(int? port = null) => new SqlConnectionStringBuilder(_container.GetConnectionString())
        {
            DataSource = $"127.0.0.1,{port ?? Port}",
            Encrypt = SqlConnectionEncryptOption.Optional,
            Pooling = false,
            ConnectRetryCount = 0
        }.ConnectionString;
        public DbConnection Open() => new SqlConnection(ConnectionString());

        // TDS: packet type 14 is a transaction manager request; after the 8-byte packet header and the
        // length-prefixed ALL_HEADERS block comes the request type, where 7 is commit.
        public bool IsCommit(byte[] data, int count)
        {
            if (count < 14 || data[0] != 14) return false;
            var at = 8 + BitConverter.ToInt32(data, 8);
            return at + 2 <= count && BitConverter.ToUInt16(data, at) == 7;
        }
    }
}

public sealed class MySqlAllOrNothingReplaceTests(MySqlAllOrNothingReplaceTests.Server server)
    : DatabaseAllOrNothingReplaceTests(server), IClassFixture<MySqlAllOrNothingReplaceTests.Server>
{
    public sealed class Server : IReplaceTestServer, IAsyncLifetime
    {
        private readonly MySqlContainer _container = new MySqlBuilder("mysql:8.0").WithUsername("root").WithCommand("--local-infile=1").Build();
        public Task InitializeAsync() => _container.StartAsync();
        public async Task DisposeAsync() { await MySqlConnection.ClearAllPoolsAsync(); await _container.DisposeAsync(); }
        public string Type => "MYSQL";
        public string LockTimeout => "SET innodb_lock_wait_timeout = 1";
        public int Port => _container.GetMappedPublicPort(3306);
        public string ConnectionString(int? port = null) => new MySqlConnectionStringBuilder(_container.GetConnectionString())
        {
            Server = "127.0.0.1",
            Port = (uint)(port ?? Port),
            SslMode = MySqlSslMode.None,
            AllowPublicKeyRetrieval = true,
            Pooling = false
        }.ConnectionString;
        public DbConnection Open() => new MySqlConnection(ConnectionString());

        // Packet: 3-byte length, sequence number, then 3 for a text query, whose text ends the packet.
        public bool IsCommit(byte[] data, int count) => count is > 10 and < 32 && data[4] == 3
            && Encoding.Latin1.GetString(data, 0, count).EndsWith("commit", StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ATableWithoutTransactions_IsStillReplaced_ButRefusedInsideATransaction()
    {
        await Execute("DROP TABLE IF EXISTS d", "CREATE TABLE d (a VARCHAR(20) NOT NULL PRIMARY KEY, b VARCHAR(20)) ENGINE = MyISAM",
            "INSERT INTO d VALUES ('7', 'keep'), ('8', 'keep')");
        var (_, error) = await Run("BEGIN TRANSACTION;\nSELECT a, 'new' AS b INTO db.d FROM db.d;\nCOMMIT;");
        Assert.Contains("MYSQL_REPLACE_TRANSACTION", $"{error}");
        Assert.Equal(Kept, await Rows());

        (_, error) = await Run("SELECT a, 'new' AS b INTO db.d FROM db.d;");
        Assert.Null(error);
        Assert.Equal("7:new,8:new", await Rows());
    }

    [Fact]
    public async Task AfterDdlCommittedTheTransaction_AReplacementIsRefused()
    {
        await Seed();
        await Execute("DROP TABLE IF EXISTS other");
        var (_, error) = await Run("BEGIN TRANSACTION;\nEXECUTE db BEGIN CREATE TABLE other (x INT) END;\nSELECT a, 'new' AS b INTO db.d FROM db.d;\nCOMMIT;");
        Assert.Contains("already committed this transaction", $"{error}");
        Assert.Equal(Kept, await Rows());
    }

    [Theory]
    [Trait("CompatBreak", "0.24")]
    [InlineData("statement")]
    [InlineData("replacement")]
    [InlineData("procedure")]
    public async Task AfterADeadlock_LaterStatementsFailUntilRollback(string victim)
    {
        await Seed();
        await Execute("DROP PROCEDURE IF EXISTS change8", "CREATE PROCEDURE change8() UPDATE d SET b = 'tx' WHERE a = '8'");
        await using var other = server.Open();
        await other.OpenAsync();
        await using var ev = await Evaluator();
        var db = (ITransactionalDataSource)ev.Connections["db"];
        await db.BeginTransactionAsync();
        async Task Sql(string sql)
        {
            await foreach (var _ in ((IDatabaseSource)db).ExecuteRawSql(sql)) { }
        }
        await Sql("INSERT INTO d VALUES ('6', 'tx')");

        // The other session changes more rows, so the server picks this one as the victim.
        await using (var first = other.CreateCommand())
        {
            first.CommandText = "START TRANSACTION; INSERT INTO d VALUES ('91','o'),('92','o'),('93','o'),('94','o'),('95','o'); UPDATE d SET b = 'other' WHERE a = '8'";
            await first.ExecuteNonQueryAsync();
        }
        var blocked = Record.ExceptionAsync(() => victim switch
        {
            "replacement" => db.WithTable("d").WriteBatches(new[] { ScriptedSource.Batch("1", "new") }.ToAsyncEnumerable(), append: false),
            "procedure" => ((IStoredProcedureSource)db).ExecuteProcedureAsync("change8", [], CancellationToken.None),
            _ => Sql("UPDATE d SET b = 'tx' WHERE a = '8'")
        });
        await ETL_SQL.TestSupport.LoadAwareWait.UntilAsync(
            "MySQL to report the blocked transaction",
            async _ => await Scalar("SELECT COUNT(*) FROM information_schema.innodb_trx WHERE trx_state = 'LOCK WAIT'"),
            waiting => waiting == "1",
            TimeSpan.FromSeconds(10),
            TimeSpan.FromMilliseconds(200));
        await using (var second = other.CreateCommand())
        {
            second.CommandText = "UPDATE d SET b = 'other' WHERE a = '6'; ROLLBACK";
            await second.ExecuteNonQueryAsync();
        }

        Assert.NotNull(await blocked);
        var later = await Assert.ThrowsAnyAsync<Exception>(() => Sql("INSERT INTO d VALUES ('9', 'tx')"));
        Assert.Contains("ended the transaction", $"{later}");
        Assert.Equal(Kept, await Rows());
        await db.RollbackAsync();
        await Sql("INSERT INTO d VALUES ('9', 'after')");
        Assert.Equal(Kept + ",9:after", await Rows());
    }

    [Theory]
    [Trait("CompatBreak", "0.24")]
    [InlineData(false)]
    [InlineData(true)] // the server setting that makes a lock timeout end the whole transaction
    public async Task AfterALockTimeout_TheTransactionContinuesOnlyIfTheServerKeptIt(bool rollbackOnTimeout)
    {
        await using var container = new MySqlBuilder("mysql:8.0").WithUsername("root")
            .WithCommand($"--innodb-rollback-on-timeout={(rollbackOnTimeout ? 1 : 0)}", "--innodb-lock-wait-timeout=1").Build();
        await container.StartAsync();
        await using var other = new MySqlConnection(container.GetConnectionString());
        await other.OpenAsync();
        async Task<string> Other(string sql)
        {
            await using var command = new MySqlCommand(sql, other);
            return $"{await command.ExecuteScalarAsync()}";
        }
        await Other("CREATE TABLE d (a INT PRIMARY KEY, b VARCHAR(20)); INSERT INTO d VALUES (8, 'keep')");
        await Other("START TRANSACTION; UPDATE d SET b = 'held' WHERE a = 8");

        await using var ev = await Evaluator();
        await using var db = new ETL_SQL.Connectors.MySql.MySqlDataSource(ev, container.GetConnectionString());
        async Task Sql(string sql)
        {
            await foreach (var _ in db.ExecuteRawSql(sql)) { }
        }
        await db.BeginTransactionAsync();
        await Sql("INSERT INTO d VALUES (6, 'tx')");
        await Assert.ThrowsAnyAsync<Exception>(() => Sql("UPDATE d SET b = 'tx' WHERE a = 8"));
        await Other("ROLLBACK");

        if (rollbackOnTimeout)
        {
            Assert.Contains("ended the transaction", $"{await Assert.ThrowsAnyAsync<Exception>(() => Sql("INSERT INTO d VALUES (9, 'tx')"))}");
            await db.RollbackAsync();
            Assert.Equal("8", await Other("SELECT GROUP_CONCAT(a ORDER BY a) FROM d"));
        }
        else
        {
            await Sql("INSERT INTO d VALUES (9, 'tx')");
            await db.CommitAsync();
            Assert.Equal("6,8,9", await Other("SELECT GROUP_CONCAT(a ORDER BY a) FROM d"));
        }
    }

    [Fact]
    public async Task AViewOrATemporaryTable_IsRefusedUnchanged()
    {
        await Seed();
        await Execute("DROP VIEW IF EXISTS v", "CREATE VIEW v AS SELECT a, b FROM d");
        await using var ev = await Evaluator();
        var db = (ITransactionalDataSource)ev.Connections["db"];
        var rows = () => new[] { ScriptedSource.Batch("1", "new") }.ToAsyncEnumerable();
        Assert.Contains("MYSQL_REPLACE_VIEW", $"{await Record.ExceptionAsync(() => db.WithTable("v").WriteBatches(rows(), append: false))}");
        Assert.Equal(Kept, await Rows());

        await db.BeginTransactionAsync();
        await foreach (var _ in ((IDatabaseSource)db).ExecuteRawSql("CREATE TEMPORARY TABLE tmp (a VARCHAR(20), b VARCHAR(20)) ENGINE = MyISAM")) { }
        Assert.Contains("MYSQL_REPLACE_TRANSACTION", $"{await Record.ExceptionAsync(() => db.WithTable("tmp").WriteBatches(rows(), append: false))}");
        await db.RollbackAsync();
    }
}

public sealed class OracleAllOrNothingReplaceTests(OracleAllOrNothingReplaceTests.Server server)
    : DatabaseAllOrNothingReplaceTests(server), IClassFixture<OracleAllOrNothingReplaceTests.Server>
{
    public sealed class Server : IReplaceTestServer, IAsyncLifetime
    {
        private readonly OracleContainer _container = new OracleBuilder("gvenzl/oracle-free:latest").WithPassword("Oracle123").Build();
        public Task InitializeAsync() => _container.StartAsync();
        public async Task DisposeAsync() { OracleConnection.ClearAllPools(); await _container.DisposeAsync(); }
        public string Type => "ORACLE";
        public string? LockTimeout => null; // a reader never waits
        public int Port => _container.GetMappedPublicPort(1521);
        public string ConnectionString(int? port = null) => new OracleConnectionStringBuilder(_container.GetConnectionString())
        {
            DataSource = $"127.0.0.1:{port ?? Port}/FREEPDB1",
            Pooling = false
        }.ConnectionString;
        public DbConnection Open() => new OracleConnection(ConnectionString());

        // TNS data packet (type 6). It ends with the function call 3, 14 (commit), a sequence number and 0.
        public bool IsCommit(byte[] data, int count) => count is > 13 and < 40 && data[4] == 6 && data[count - 4] == 3 && data[count - 3] == 14;
    }

    [Fact]
    public async Task AReplacement_WritesEveryColumnType()
    {
        await Execute("DROP TABLE IF EXISTS kinds", """
            CREATE TABLE kinds (n NUMBER(20,6), f BINARY_DOUBLE, c CHAR(3), t TIMESTAMP(6), z TIMESTAMP(3) WITH TIME ZONE,
              l CLOB, r RAW(8), txt VARCHAR2(40), day DATE, empty VARCHAR2(5))
            """);
        var batch = new DataTable();
        batch.SetColumns(["n", "f", "c", "t", "z", "l", "r", "txt", "day", "empty"]);
        batch.Rows.Add(new Row(batch.Schema, ["12345678901234.123456", 0.5, "abc", new DateTime(2026, 12, 23, 1, 2, 3, 456),
            new DateTimeOffset(2026, 12, 23, 1, 2, 3, TimeSpan.FromHours(-6)), new string('é', 40_000), new byte[] { 0, 9, 255 }, 1.5m, "2026-12-22", ""]));
        batch.Rows.Add(new Row(batch.Schema, new object?[10]));
        await using var ev = await Evaluator();

        await ev.Connections["db"].WithTable("kinds").WriteBatches(new[] { batch }.ToAsyncEnumerable(), append: false);

        Assert.Equal("2", await Scalar("SELECT COUNT(*) FROM kinds"));
        Assert.Equal("1", await Scalar("""
            SELECT COUNT(*) FROM kinds WHERE n = 12345678901234.123456 AND f = 0.5 AND c = 'abc'
              AND t = TIMESTAMP '2026-12-23 01:02:03.456' AND z = TIMESTAMP '2026-12-23 01:02:03 -06:00' AND EXTRACT(TIMEZONE_HOUR FROM z) = -6
              AND DBMS_LOB.GETLENGTH(l) = 40000 AND r = HEXTORAW('0009FF') AND txt = '1.5' AND day = DATE '2026-12-22' AND empty IS NULL
            """));
    }

    [Fact]
    public async Task AnAppendedValueThatIsTooLong_FailsInsteadOfBeingCut()
    {
        await Seed();
        await using var ev = await Evaluator();
        await Assert.ThrowsAsync<ExecutionException>(() => ev.Connections["db"].WithTable("d")
            .WriteBatches(new[] { ScriptedSource.Batch("1", new string('x', 50)) }.ToAsyncEnumerable(), append: true));
        Assert.Equal(Kept, await Rows());
    }

    [Fact]
    public async Task AValueThatDoesNotFitItsColumn_IsNotInTheError()
    {
        await Execute("DROP TABLE IF EXISTS d", "CREATE TABLE d (a NUMBER PRIMARY KEY, b VARCHAR2(20))", "INSERT INTO d VALUES (7, 'keep')");
        await using var ev = await Evaluator();
        var error = await Assert.ThrowsAsync<ExecutionException>(() =>
            ev.Connections["db"].WithTable("d").WriteBatches(new[] { ScriptedSource.Batch("secret-value", "x") }.ToAsyncEnumerable(), append: false));
        Assert.DoesNotContain("secret-value", $"{error}");
        Assert.Equal("1", await Scalar("SELECT COUNT(*) FROM d WHERE a = 7"));
    }
}

public interface IReplaceTestServer
{
    string Type { get; }
    string? LockTimeout { get; }
    int Port { get; }
    string ConnectionString(int? port = null);
    DbConnection Open();
    bool IsCommit(byte[] data, int count);
}

/// <summary>
/// GitHub #260: a statement that replaces a PostgreSQL, SQL Server, MySQL or Oracle table publishes the whole new result, or
/// leaves the previous rows. The table used to be emptied before the query ran, and committed at once.
/// </summary>
[Trait("Category", "Integration")]
public abstract class DatabaseAllOrNothingReplaceTests(IReplaceTestServer server) : IDisposable
{
    protected const string Kept = "7:keep,8:keep";
    private readonly string _root = Directory.CreateTempSubdirectory("etlsql-gh260-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string P(string name) => Path.Combine(_root, name).Replace('\\', '/');

    // ---- the source fails ----------------------------------------------------------------------------

    [Theory]
    [InlineData(0)] // before the first row
    [InlineData(3)] // after several batches
    public async Task ASourceThatFails_LeavesThePreviousRows(int rowsFirst)
    {
        await Seed();
        var (_, error) = await Run("SELECT a, b INTO db.d FROM scripted;", new ScriptedSource(rowsFirst, fail: true));
        Assert.Contains(ScriptedSource.Failure, $"{error}");
        Assert.Equal(Kept, await Rows());
    }

    [Theory]
    [InlineData("GENERATE 5 ROWS INTO db.d AS (a = 'CHOICE(same)', b = 'CHOICE(x)');")]
    [InlineData("TRANSFORM db.d FROM scripted USING CLEAN (COLS = 'b', RULES = 'TRIM');")]
    [InlineData("COMPARE DATASETS scripted WITH #a KEY (a) INTO db.d;")]
    public async Task EveryRoute_LeavesThePreviousRows_WhenItFails(string statement)
    {
        await Seed();
        var (_, error) = await Run("CREATE TABLE #a (a VARCHAR(10), b VARCHAR(10));\nINSERT INTO #a VALUES ('1', 'x');\n" + statement,
            new ScriptedSource(3, fail: true));
        Assert.NotNull(error);
        Assert.Equal(Kept, await Rows());
    }

    [Fact]
    public async Task ACancelledRun_LeavesThePreviousRows()
    {
        await Seed();
        var source = new ScriptedSource(3, fail: false);
        await using var ev = await Evaluator(source);
        using var cts = new CancellationTokenSource();

        var run = Record.ExceptionAsync(() => ev.Evaluate(Parse("SELECT a, b INTO db.d FROM scripted;"), cts.Token));
        await source.Waiting.Task.WaitAsync(TimeSpan.FromMinutes(1));
        Assert.Equal(Kept, await Rows()); // a second session still reads them while the source runs
        await cts.CancelAsync();

        Assert.IsAssignableFrom<OperationCanceledException>(await run);
        Assert.Equal(Kept, await Rows());
    }

    // ---- the write fails -----------------------------------------------------------------------------

    [Fact]
    public async Task AWriteThatFailsPartWay_LeavesThePreviousRows()
    {
        await Seed();
        var (_, error) = await Run("SELECT a, b INTO db.d FROM scripted;", new ScriptedSource(3, fail: false, lastValue: new string('x', 50)));
        Assert.NotNull(error);
        Assert.Equal(Kept, await Rows());
    }

    [Fact]
    public async Task ACancelledWrite_LeavesThePreviousRows()
    {
        await Seed();
        await using var ev = await Evaluator();
        using var cts = new CancellationTokenSource();
        async IAsyncEnumerable<DataTable> CancelAfterOne()
        {
            yield return ScriptedSource.Batch("1", "new");
            await cts.CancelAsync();
            yield return ScriptedSource.Batch("2", "new");
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ev.Connections["db"].WithTable("d").WriteBatches(CancelAfterOne(), append: false, cts.Token));
        Assert.Equal(Kept, await Rows());
    }

    [Fact]
    public async Task ASecondSession_NeverSeesTheTableEmptyDuringTheWrite()
    {
        await Seed();
        await using var ev = await Evaluator();
        Exception? blocked = null;
        string? seen = null;
        async IAsyncEnumerable<DataTable> ReadBetweenBatches()
        {
            yield return ScriptedSource.Batch("1", "new");
            blocked = await Record.ExceptionAsync(async () => seen = await Rows(server.LockTimeout));
            yield return ScriptedSource.Batch("2", "new");
        }

        await ev.Connections["db"].WithTable("d").WriteBatches(ReadBetweenBatches(), append: false);

        if (server.Type is "MYSQL" or "ORACLE") Assert.Equal(Kept, seen); // it reads the previous rows without waiting
        else Assert.IsAssignableFrom<DbException>(blocked); // it waits for the commit; here it gives up on the lock
        Assert.Equal("1:new,2:new", await Rows());
    }

    // ---- success -------------------------------------------------------------------------------------

    [Fact]
    public async Task AQueryCanReadTheTableItReplaces()
    {
        await Seed();
        var (_, error) = await Run("SELECT a, b INTO db.d FROM db.d WHERE a = '8';");
        Assert.Null(error);
        Assert.Equal("8:keep", await Rows());

        (_, error) = await Run("BEGIN TRANSACTION;\nSELECT a, 'tx' AS b INTO db.d FROM db.d;\nCOMMIT;");
        Assert.Null(error);
        Assert.Equal("8:tx", await Rows());
    }

    [Fact]
    public async Task AnEmptyResult_EmptiesTheTable()
    {
        await Seed();
        var (_, error) = await Run("SELECT a, b INTO db.d FROM db.d WHERE a = 'none';");
        Assert.Null(error);
        Assert.Equal("", await Rows());
    }

    [Fact]
    public async Task ALargeResult_IsWrittenWhole_WithItsTypes()
    {
        await Execute("DROP TABLE IF EXISTS typed", "CREATE TABLE typed (id INT, n DECIMAL(20,6), d DATE, t VARCHAR(50), missing INT)");
        await using var ev = await Evaluator();
        ev.BatchSize = 100;
        ev.MaxInMemoryBatches = 2; // the saved result must go to the spill store
        await ev.Evaluate(Parse("""
            GENERATE 5000 ROWS INTO #g AS (id = 'SEQUENCE(1,1)');
            SELECT id, CAST(id AS DECIMAL(20,6)) / 8 AS n, CAST('2026-12-22' AS DATE) AS d, CONCAT('tab', CHAR(9), 'é', id) AS t, NULL AS missing
            INTO db.typed FROM #g;
            """));

        Assert.Equal("5000", await Scalar($"SELECT COUNT(*) FROM typed WHERE missing IS NULL AND d = {(server.Type == "ORACLE" ? "DATE " : "")}'2026-12-22' AND n = CAST(id AS DECIMAL(20,6)) / 8"));
        Assert.Equal("tab\té4321", await Scalar("SELECT t FROM typed WHERE id = 4321"));
    }

    // ---- inside the script's own transaction ---------------------------------------------------------

    [Fact]
    public async Task ACaughtFailureThenCommit_KeepsThePreviousRowsAndTheTransactionsOtherWork()
    {
        foreach (var source in new[]
        {
            new ScriptedSource(3, fail: true),
            new ScriptedSource(3, fail: false, lastValue: "x", lastKey: "1") // the server itself refuses the duplicate key
        })
        {
            await Seed();
            var (ev, error) = await Run("""
                DECLARE @caught VARCHAR(10) = 'no';
                BEGIN TRANSACTION;
                INSERT INTO db.d VALUES ('6', 'tx');
                BEGIN TRY
                  SELECT a, b INTO db.d FROM scripted;
                END TRY
                BEGIN CATCH
                  SET @caught = 'yes';
                END CATCH;
                INSERT INTO db.d VALUES ('9', 'tx');
                COMMIT;
                """, source);
            Assert.Null(error);
            Assert.Equal("yes", ev.GetVariable("@caught"));
            Assert.Equal("6:tx,7:keep,8:keep,9:tx", await Rows());
        }
    }

    /// <summary>
    /// SQL Server ends the whole transaction for some errors, such as a bulk value longer than its column. The driver
    /// then ran later statements outside any transaction, so they were saved although COMMIT failed.
    /// </summary>
    [Fact]
    [Trait("CompatBreak", "0.24")]
    public async Task AfterAFailureThatMayEndTheTransaction_NothingIsHalfSaved_AndRollbackWorks()
    {
        const string script = """
            BEGIN TRANSACTION;
            INSERT INTO db.d VALUES ('6', 'tx');
            BEGIN TRY
              SELECT a, b INTO db.d FROM scripted;
            END TRY
            BEGIN CATCH
              PRINT 'caught';
            END CATCH;
            INSERT INTO db.d VALUES ('9', 'tx');
            """;
        await Seed();
        var (_, error) = await Run(script + "\nCOMMIT;", new ScriptedSource(3, fail: false, lastValue: new string('x', 50)));
        if (server.Type == "MSSQL")
        {
            Assert.Contains("ended the transaction", Assert.IsAssignableFrom<Exception>(error).Message);
            Assert.Equal(Kept, await Rows());
        }
        else
        {
            Assert.Null(error);
            Assert.Equal("6:tx,7:keep,8:keep,9:tx", await Rows());
        }

        await Seed();
        (_, error) = await Run(script.Replace("PRINT 'caught';", "ROLLBACK;"), new ScriptedSource(3, fail: false, lastValue: new string('x', 50)));
        Assert.Null(error);
        Assert.Equal((server.Type == "ORACLE" ? "6:tx," : "") + "7:keep,8:keep,9:tx", await Rows()); // the last INSERT runs after the rollback, on its own
    }

    [Fact]
    public async Task ARolledBackReplacement_LeavesThePreviousRows()
    {
        await Seed();
        var (_, error) = await Run("BEGIN TRANSACTION;\nSELECT a, 'new' AS b INTO db.d FROM db.d;\nROLLBACK;");
        Assert.Null(error);
        Assert.Equal(server.Type == "ORACLE" ? "7:new,8:new" : Kept, await Rows()); // Oracle takes no part in ETL-SQL transactions
    }

    // ---- the connection is lost during the commit ------------------------------------------------------

    [Theory]
    [InlineData(true, "1:new")]
    [InlineData(false, Kept)]
    public async Task AConnectionLostDuringCommit_ReportsAnUnknownOutcome_AndIsNotRetried(bool serverGetsIt, string expected)
    {
        await Seed();
        await using var proxy = new CommitCuttingProxy(server, forwardCommit: serverGetsIt);
        await using var ev = await Evaluator(port: proxy.Port);

        var error = await Assert.ThrowsAsync<ExecutionException>(() =>
            ev.Connections["db"].WithTable("d").WriteBatches(new[] { ScriptedSource.Batch("1", "new") }.ToAsyncEnumerable(), append: false));

        Assert.Contains("unknown", error.Message);
        Assert.Equal(TransientFailureKind.None, error.TransientKind);
        Assert.Equal(1, proxy.Commits);
        Assert.Equal(expected, await Rows());
    }

    [Fact]
    public async Task BulkInsert_StillSkipsBadRows()
    {
        await Seed();
        await File.WriteAllTextAsync(P("bulk.csv"), $"a,b\n1,ok\n2,{new string('x', 50)}\n3,ok\n");
        var (_, error) = await Run($"BULK INSERT db.d FROM '{P("bulk.csv")}' WITH (FORMAT = 'CSV', FIRSTROW = 2, MAXERRORS = 5);");
        if (server.Type == "MYSQL")
        {
            Assert.Contains("MYSQL_WRITE_PARTIAL", $"{error}"); // it never retries a failed batch row by row (#262)
            Assert.Equal("1:ok,7:keep,8:keep", await Rows());
            return;
        }
        Assert.Null(error);
        Assert.Equal("1:ok,3:ok,7:keep,8:keep", await Rows());
    }

    // ---- helpers -------------------------------------------------------------------------------------

    protected async Task Execute(params string[] statements)
    {
        await using var connection = server.Open();
        await connection.OpenAsync();
        foreach (var sql in statements)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync();
        }
    }

    protected Task Seed() => Execute("DROP TABLE IF EXISTS d", "CREATE TABLE d (a VARCHAR(20) NOT NULL PRIMARY KEY, b VARCHAR(20))",
        "INSERT INTO d VALUES ('7', 'keep'), ('8', 'keep')");

    protected async Task<string> Scalar(string sql)
    {
        await using var connection = server.Open();
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return $"{await command.ExecuteScalarAsync()}";
    }

    protected async Task<string> Rows(string? setup = null)
    {
        await using var connection = server.Open();
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"{setup}{(setup is null ? "" : "; ")}SELECT a, b FROM d ORDER BY a";
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<string>();
        while (await reader.ReadAsync()) rows.Add($"{reader.GetString(0)}:{reader.GetString(1)}");
        return string.Join(",", rows);
    }

    private protected async Task<Evaluator> Evaluator(ScriptedSource? source = null, int? port = null)
    {
        var provider = DependencyInjectionSetup.BuildServiceProvider();
        provider.GetRequiredService<ILogger>().SuppressConsole = true;
        var ev = provider.GetRequiredService<Evaluator>();
        ev.BatchSize = 1;
        await ev.Evaluate(Parse($"CREATE CONNECTION db AS {server.Type}('{server.ConnectionString(port)}');"));
        if (source != null) ev.Connections["scripted"] = source;
        return ev;
    }

    private protected async Task<(Evaluator Evaluator, Exception? Error)> Run(string sql, ScriptedSource? source = null)
    {
        var ev = await Evaluator(source);
        // A replacement that waits for its own lock must fail the test, not hang it.
        var error = await Record.ExceptionAsync(() => ev.Evaluate(Parse(sql)).WaitAsync(TimeSpan.FromMinutes(1)));
        return (ev, error);
    }

    private static Script Parse(string sql) => new Parser(new Lexer(sql).Tokenize(), sql).Parse();

    /// <summary>Rows ('1','x'), ('2','x')… one per batch, then a failure, a last value, or a wait until cancelled.</summary>
    private protected sealed class ScriptedSource(int rows, bool fail, string? lastValue = null, string lastKey = "99") : IDataSource
    {
        public const string Failure = "the scripted source failed";
        public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Path => "";
        public Dictionary<string, string>? Options => null;
        public string ConnectorType => "SCRIPTED";

        public static DataTable Batch(string a, string b)
        {
            var table = new DataTable();
            table.SetColumns(["a", "b"]);
            table.Rows.Add(new Row(table.Schema, [a, b]));
            return table;
        }

        public IAsyncEnumerable<DataTable> ReadBatches(int batchSize = 10000) => ReadBatches(batchSize, CancellationToken.None);

        public async IAsyncEnumerable<DataTable> ReadBatches(int batchSize, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            for (var i = 1; i <= rows; i++) yield return Batch($"{i}", "x");
            if (fail) throw new InvalidOperationException(Failure);
            if (lastValue != null)
            {
                yield return Batch(lastKey, lastValue);
                yield break;
            }
            Waiting.TrySetResult();
            await new TaskCompletionSource().Task.WaitAsync(cancellationToken);
        }

        public Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append = false) => throw new NotSupportedException();
        public Task<IEnumerable<string>> GetColumnsAsync() => Task.FromResult<IEnumerable<string>>(["a", "b"]);
        public object? Snapshot() => null;
        public void Restore(object? snapshot) { }
        public IDataSource WithTable(string tableName) => this;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>Forwards a database connection and cuts it at the commit, before or after the server receives it.</summary>
    private sealed class CommitCuttingProxy : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _accepting;
        private int _commits;

        public CommitCuttingProxy(IReplaceTestServer server, bool forwardCommit)
        {
            _listener.Start();
            _accepting = AcceptAsync(server, forwardCommit);
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        public int Commits => Volatile.Read(ref _commits);

        private async Task AcceptAsync(IReplaceTestServer server, bool forwardCommit)
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_stop.Token); }
                catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { return; }
                _ = ServeAsync(client, server, forwardCommit);
            }
        }

        private async Task ServeAsync(TcpClient client, IReplaceTestServer server, bool forwardCommit)
        {
            using var toClient = client;
            using var toServer = new TcpClient();
            await toServer.ConnectAsync(IPAddress.Loopback, server.Port, _stop.Token);
            var committing = false;

            async Task Pump(NetworkStream from, NetworkStream to, bool fromClient)
            {
                var buffer = new byte[64 * 1024];
                int read;
                while ((read = await from.ReadAsync(buffer, _stop.Token)) > 0)
                {
                    if (fromClient && server.IsCommit(buffer, read))
                    {
                        Interlocked.Increment(ref _commits);
                        Volatile.Write(ref committing, true);
                        if (forwardCommit) await to.WriteAsync(buffer.AsMemory(0, read), _stop.Token);
                        else return;
                        continue;
                    }
                    if (!fromClient && Volatile.Read(ref committing)) return; // the server's answer never arrives
                    await to.WriteAsync(buffer.AsMemory(0, read), _stop.Token);
                }
            }

            try { await await Task.WhenAny(Pump(client.GetStream(), toServer.GetStream(), true), Pump(toServer.GetStream(), client.GetStream(), false)); }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or SocketException) { return; }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            await _accepting;
            _stop.Dispose();
        }
    }
}
