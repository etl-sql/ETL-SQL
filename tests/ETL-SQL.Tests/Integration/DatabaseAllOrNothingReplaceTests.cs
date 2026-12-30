using System.Data.Common;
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

    /// <summary>#633: a trigger can leave a row out, and COPY reports no error then.</summary>
    [Fact]
    [Trait("CompatBreak", "0.25")]
    public async Task ARowThatATriggerLeavesOut_FailsTheStatement_AndNothingIsSaved()
    {
        await Seed();
        await Execute("CREATE OR REPLACE FUNCTION skip_one() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN IF NEW.a = '2' THEN RETURN NULL; END IF; RETURN NEW; END $$",
            "CREATE TRIGGER skips BEFORE INSERT ON d FOR EACH ROW EXECUTE FUNCTION skip_one()");
        foreach (var write in new[] { "INSERT INTO db.d (a, b) SELECT a, b FROM #n;", "SELECT a, b INTO db.d FROM #n;" })
        {
            var (_, error) = await Run("SELECT '1' AS a, 'new' AS b INTO #n; INSERT INTO #n VALUES ('2', 'new');\n" + write);
            Assert.Contains("POSTGRES [ROWS_NOT_CONFIRMED]: 2 rows were sent, and the system confirmed 1", $"{error}");
            Assert.Equal(Kept, await Rows());
        }

        // In the script's own transaction, rows from before the statement are not counted.
        var (_, caught) = await Run("""
            SELECT '1' AS a, 'new' AS b INTO #n;
            BEGIN TRANSACTION;
            INSERT INTO db.d (a, b) SELECT a, b FROM #n;
            UPDATE #n SET a = '3' WHERE a = '1';
            INSERT INTO db.d (a, b) SELECT a, b FROM #n;
            COMMIT;
            """);
        Assert.Null(caught);
        Assert.Equal("1:new,3:new," + Kept, await Rows());
    }

    /// <summary>An older kind of partitioning: the trigger moves each row to a child table. No row is lost.</summary>
    [Fact]
    public async Task ARowThatATriggerMovesToAChildTable_IsConfirmed()
    {
        await Execute("DROP TABLE IF EXISTS parent CASCADE", "CREATE TABLE parent (a VARCHAR(20), b VARCHAR(20))", "CREATE TABLE child () INHERITS (parent)",
            "CREATE OR REPLACE FUNCTION to_child() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN INSERT INTO child VALUES (NEW.*); RETURN NULL; END $$",
            "CREATE TRIGGER moves BEFORE INSERT ON parent FOR EACH ROW EXECUTE FUNCTION to_child()");
        var (_, error) = await Run("SELECT '1' AS a, 'new' AS b INTO #n;\nINSERT INTO db.parent (a, b) SELECT a, b FROM #n;");
        Assert.Null(error);
        Assert.Equal("1", await Scalar("SELECT COUNT(*) FROM child"));
    }

    /// <summary>Such a transaction keeps seeing the rows from its start, so it could not notice a change.</summary>
    [Fact]
    public async Task ARewriteIsRefused_WhenTheTransactionCannotSeeTheLatestRows()
    {
        await Seed();
        var (_, error) = await Run("""
            BEGIN TRANSACTION;
            EXECUTE db BEGIN SET TRANSACTION ISOLATION LEVEL REPEATABLE READ END;
            TRANSFORM db.d USING DEDUPLICATE (KEY_COLS = 'a');
            COMMIT;
            """);
        Assert.Contains("READ COMMITTED", $"{error}");
        Assert.Equal(Kept, await Rows());
    }

    /// <summary>#635: here the server itself notices that a row changed after the transaction began.</summary>
    [Fact]
    [Trait("CompatBreak", "0.25")]
    public async Task WithRepeatableRead_ARowChangeStopsOnlyForAChangedRow()
    {
        foreach (var other in new[] { "7", "8" })
        {
            await Seed();
            await using var ev = await Evaluator();
            var db = (ITransactionalDataSource)ev.Connections["db"];
            await db.BeginTransactionAsync();
            await foreach (var _ in ((IDatabaseSource)db).ExecuteRawSql("SET TRANSACTION ISOLATION LEVEL REPEATABLE READ")) { }
            await foreach (var _ in db.WithTable("d").ReadBatches()) { }
            await Execute($"UPDATE d SET b = 'other' WHERE a = '{other}'");
            var error = await Record.ExceptionAsync(() => RowKeyTest.ChangesItsRowsAsync(db.WithTable("d"), "7"));
            await db.CommitAsync();
            if (other == "7") Assert.IsType<DestinationChangedException>(error);
            else Assert.Null(error);
            Assert.Equal(other == "7" ? "7:other,8:keep" : "7:new,8:other", await Rows());
        }
    }

    [Theory]
    [InlineData("BIGINT", "9007199254740993", "2", true)]
    [InlineData("NUMERIC(28,10)", "1.0000000001", "2", true)]
    [InlineData("TEXT", "'Ünï\\\"''ł'", "'x'", true)]
    [InlineData("CHAR(10)", "'ab'", "'x'", true)]
    [InlineData("UUID", "'0E984725-C51C-4BF4-9960-E1C80E27ABA0'", "gen_random_uuid()", true)]
    [InlineData("DATE", "'2026-01-02'", "'2026-01-03'", true)]
    [InlineData("TIMESTAMP", "'2026-01-02 03:04:05.123456'", "'2026-01-03'", true)]
    [InlineData("TIMESTAMPTZ", "'2026-01-02 03:04:05.123456+02'", "'2026-01-03'", true)]
    [InlineData("BYTEA", "'\\x00ff5c'", "'\\x01'", true)]
    [InlineData("INET", "'10.0.0.1'", "'10.0.0.2'", false)]
    [InlineData("DOUBLE PRECISION", "0.1", "2", false)]
    public Task ARowIsFoundByItsKey_IfTheTypeAllowsThat(string type, string first, string second, bool byRow) => FindsItsRow(type, first, second, byRow);

    [Fact]
    [Trait("CompatBreak", "0.25")]
    public async Task AChangeThatATriggerLeavesOut_FailsTheStatement_AndNothingIsSaved()
    {
        await Seed();
        await Execute("CREATE OR REPLACE FUNCTION keep_7() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN IF OLD.a = '7' THEN RETURN NULL; END IF; RETURN COALESCE(NEW, OLD); END $$",
            "CREATE TRIGGER keeps BEFORE UPDATE OR DELETE ON d FOR EACH ROW EXECUTE FUNCTION keep_7()");
        foreach (var change in new[] { "UPDATE SET b = 'new'", "DELETE" })
        {
            var (_, error) = await Run($"SELECT a INTO #s FROM db.d;\nMERGE INTO db.d AS t USING #s AS s ON t.a = s.a WHEN MATCHED THEN {change};");
            Assert.Contains("POSTGRES [ROWS_NOT_CONFIRMED]: 2 rows were sent, and the system confirmed 1", $"{error}");
            Assert.Equal(Kept, await Rows());
        }
    }

    /// <summary>The children of an inherited table may repeat a key of the parent.</summary>
    [Fact]
    public async Task ATableWithInheritedChildren_IsNotChangedByRow()
    {
        await Execute("DROP TABLE IF EXISTS old CASCADE", "CREATE TABLE old (a VARCHAR(20) PRIMARY KEY, b VARCHAR(20))", "CREATE TABLE older () INHERITS (old)");
        await using var ev = await Evaluator();
        Assert.False(await ((IRowChanges)ev.Connections["db"].WithTable("old")).CanChangeByRowAsync(CancellationToken.None));
    }
}

public sealed class SqlServerAllOrNothingReplaceTests(SqlServerAllOrNothingReplaceTests.Server server)
    : DatabaseAllOrNothingReplaceTests(server), IClassFixture<SqlServerAllOrNothingReplaceTests.Server>
{
    /// <summary>#633: the index's own option leaves out a row whose key is there. The run says so, and a rewrite may not lose a row that way.</summary>
    [Fact]
    [Trait("CompatBreak", "0.25")]
    public async Task ATableThatLeavesOutDuplicates_IsLoadedWithANotice_ButNotRewritten()
    {
        await Execute("DROP TABLE IF EXISTS d", "CREATE TABLE d (a VARCHAR(20) NOT NULL PRIMARY KEY WITH (IGNORE_DUP_KEY = ON), b VARCHAR(20))",
            "INSERT INTO d VALUES ('7', 'keep'), ('8', 'keep')");
        await using var ev = await Evaluator();
        ev.RedirectOutput = true;
        var db = ev.Connections["db"].WithTable("d");
        var rows = () => new[] { ScriptedSource.Batch("7", "new"), ScriptedSource.Batch("9", "new") }.ToAsyncEnumerable();

        Assert.Equal(new WriteResult(1, Skipped: 1), await db.WriteAsync(rows(), append: true, CancellationToken.None));
        Assert.Equal(Kept + ",9:new", await Rows());

        ev.SessionId = Guid.NewGuid().ToString("N"); // the logger keeps it for this flow only, and the evaluator was made in another
        await ev.Evaluate(Parse("SELECT '8' AS a, 'new' AS b INTO #n;\nINSERT INTO db.d (a, b) SELECT a, b FROM #n;"));
        Assert.Single(ev.Messages, m => m.Message.Contains("[DUPLICATES_LEFT_OUT]"));
        Assert.Equal(Kept + ",9:new", await Rows());

        var (_, error) = await Run("SELECT '9' AS a, '7' AS k INTO #n;\nMERGE INTO db.d AS t USING #n AS s ON t.a = s.a WHEN MATCHED THEN UPDATE SET a = s.k;");
        Assert.Contains("PRIMARY KEY", $"{error}");
        Assert.Equal(Kept + ",9:new", await Rows());
    }

    [Theory]
    [InlineData("BIGINT", "9007199254740993", "2", true)]
    [InlineData("DECIMAL(28,10)", "1.0000000001", "2", true)]
    [InlineData("MONEY", "1.0001", "2", true)]
    [InlineData("NVARCHAR(20)", "N'Ünï]\"''ł'", "N'x'", true)]
    [InlineData("VARCHAR(20) COLLATE Polish_CI_AS", "N'ł'", "'x'", true)]
    [InlineData("CHAR(10)", "'ab'", "'x'", true)]
    [InlineData("UNIQUEIDENTIFIER", "'0E984725-C51C-4BF4-9960-E1C80E27ABA0'", "NEWID()", true)]
    [InlineData("DATE", "'2026-01-02'", "'2026-01-03'", true)]
    [InlineData("DATETIME", "'2026-01-02T03:04:05.007'", "'2026-01-03'", true)]
    [InlineData("DATETIME2(7)", "'2026-01-02T03:04:05.1234567'", "'2026-01-03'", true)]
    [InlineData("DATETIMEOFFSET(7)", "'2026-01-02T03:04:05.1234567+02:00'", "'2026-01-03'", true)]
    [InlineData("VARBINARY(20)", "0x00FF5C", "0x01", true)]
    [InlineData("FLOAT", "0.1", "2", false)]
    public Task ARowIsFoundByItsKey_IfTheTypeAllowsThat(string type, string first, string second, bool byRow) => FindsItsRow(type, first, second, byRow);

    /// <summary>The rows that a trigger writes are in the driver's count, and must not hide a row that was left out.</summary>
    [Fact]
    [Trait("CompatBreak", "0.25")]
    public async Task ATriggersOwnRows_AreNotCountedAsChanges()
    {
        await Seed();
        await Execute("DROP TABLE IF EXISTS log", "CREATE TABLE log (a VARCHAR(20))",
            "CREATE TRIGGER logs ON d AFTER UPDATE AS INSERT INTO log SELECT a FROM inserted UNION ALL SELECT a FROM inserted");
        const string merge = "SELECT a INTO #s FROM db.d;\nMERGE INTO db.d AS t USING #s AS s ON t.a = s.a WHEN MATCHED THEN UPDATE SET b = 'new';";
        var (_, error) = await Run(merge);
        Assert.Null(error);
        Assert.Equal("7:new,8:new", await Rows());
        Assert.Equal("4", await Scalar("SELECT COUNT(*) FROM log")); // the trigger runs, as it does for an UPDATE in the database
    }

    /// <summary>#635: a value goes to a column of any type as an INSERT would send it.</summary>
    [Fact]
    public async Task ARowChange_WritesEveryColumnType()
    {
        await Execute("DROP TABLE IF EXISTS kinds", """
            CREATE TABLE kinds (id INT PRIMARY KEY, n DECIMAL(20,6), f FLOAT, c CHAR(3), t DATETIME2(7), z DATETIMEOFFSET(3), s TIME(7), l NVARCHAR(MAX),
              r VARBINARY(8), v VARCHAR(40), day DATE, x XML, g UNIQUEIDENTIFIER, m MONEY, b BIT, sv SQL_VARIANT)
            """, "INSERT INTO kinds (id) VALUES (1)", "INSERT INTO kinds (id, n, r, x, b, sv) VALUES (2, 1, 0x01, '<a/>', 1, 'x')");
        await using var ev = await Evaluator();
        var table = (IRowChanges)ev.Connections["db"].WithTable("kinds");
        var columns = await table.GetColumnsForChangeAsync(CancellationToken.None);
        var keys = (await table.ReadForChangeAsync(columns, 10, CancellationToken.None).ToListAsync()).SelectMany(batch => batch.Keys).ToList();
        var values = new Dictionary<string, object?>
        {
            ["n"] = "12345678901234.123456",
            ["f"] = 0.1,
            ["c"] = "abc",
            ["t"] = new DateTime(2026, 12, 23, 1, 2, 3).AddTicks(1234567),
            ["z"] = new DateTimeOffset(2026, 12, 23, 1, 2, 3, TimeSpan.FromHours(-6)),
            ["s"] = new TimeSpan(1, 2, 3),
            ["l"] = new string('é', 40_000),
            ["r"] = new byte[] { 0, 9, 255 },
            ["v"] = 1.5m,
            ["day"] = new DateOnly(2026, 12, 22),
            ["x"] = "<a>é</a>",
            ["g"] = "0e984725-c51c-4bf4-9960-e1c80e27aba0",
            ["m"] = 1.25m,
            ["b"] = true,
            ["sv"] = "text"
        };
        await table.ApplyAsync(new[]
        {
            new RowChange(RowChangeKind.Update, keys[0], values),
            new RowChange(RowChangeKind.Update, keys[1], values.ToDictionary(value => value.Key, _ => (object?)null))
        }.ToAsyncEnumerable(), CancellationToken.None);

        Assert.Equal("1", await Scalar("""
            SELECT COUNT(*) FROM kinds WHERE id = 1 AND n = 12345678901234.123456 AND f = 0.1 AND c = 'abc' AND t = '2026-12-23T01:02:03.1234567'
              AND z = '2026-12-23T01:02:03-06:00' AND s = '01:02:03' AND LEN(l) = 40000 AND r = 0x0009FF AND v = '1.5' AND day = '2026-12-22'
              AND CAST(x AS NVARCHAR(20)) = N'<a>é</a>' AND g = '0e984725-c51c-4bf4-9960-e1c80e27aba0' AND m = 1.25 AND b = 1 AND sv = 'text'
            """));
        Assert.Equal("1", await Scalar("SELECT COUNT(*) FROM kinds WHERE id = 2 AND COALESCE(n, f, m, b) IS NULL AND r IS NULL AND x IS NULL AND sv IS NULL AND t IS NULL"));

        // A value that does not fit stops the statement, as it does for an INSERT, and is not rounded.
        var error = await Assert.ThrowsAsync<ExecutionException>(() => table.ApplyAsync(new[]
        {
            new RowChange(RowChangeKind.Update, table.ReadForChangeAsync(columns, 10, CancellationToken.None).ToBlockingEnumerable().First().Keys[0], new Dictionary<string, object?> { ["b"] = "secret-value" })
        }.ToAsyncEnumerable(), CancellationToken.None));
        Assert.DoesNotContain("secret-value", $"{error}");
    }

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

    /// <summary>#636: a FLOAT came back with six digits, so a sum was wrong and a copy lost digits.</summary>
    [Fact]
    [Trait("CompatBreak", "0.25")]
    public async Task AFloat_IsReadWithAllItsDigits_AlsoWhenRowsChange()
    {
        await Execute("DROP TABLE IF EXISTS d", "CREATE TABLE d (a VARCHAR(20) NOT NULL PRIMARY KEY, b VARCHAR(20), f FLOAT)", "INSERT INTO d VALUES ('7', 'keep', 16777215), ('8', 'keep', 1234567)");
        Assert.Null((await Run("SELECT f INTO #f FROM db.d WHERE a = '7'; ASSERT (SELECT f FROM #f) = 16777215;")).Error);
        Assert.Null((await Run("CREATE TABLE #s (a VARCHAR(5)); INSERT INTO #s VALUES ('8'); MERGE INTO db.d AS t USING #s AS s ON t.a = s.a WHEN MATCHED THEN UPDATE SET b = 'new';")).Error);
        Assert.Equal("7:keep,8:new", await ((IReplaceTestServer)server).ReadAsync());
    }

    [Fact]
    [Trait("CompatBreak", "0.24")]
    public async Task ATableWithoutTransactions_IsNotReplacedOrRewritten()
    {
        await Execute("DROP TABLE IF EXISTS d", "CREATE TABLE d (a VARCHAR(20) NOT NULL PRIMARY KEY, b VARCHAR(20)) ENGINE = MyISAM",
            "INSERT INTO d VALUES ('7', 'keep'), ('8', 'keep')");
        foreach (var statement in new[]
        {
            "BEGIN TRANSACTION;\nSELECT a, 'new' AS b INTO db.d FROM db.d;\nCOMMIT;",
            "SELECT a, 'new' AS b INTO db.d FROM db.d;",
            "SELECT '7' AS a, 'new' AS b INTO #s;\nMERGE INTO db.d AS t USING #s AS s ON t.a = s.a WHEN MATCHED THEN UPDATE SET b = s.b;"
        })
        {
            var (_, error) = await Run(statement);
            Assert.Contains("MYSQL_REPLACE_UNSAFE", $"{error}");
            Assert.Equal(Kept, await Rows());
        }

        // What the message advises instead.
        var (_, none) = await Run("SELECT a, 'new' AS b INTO #n FROM db.d;\nTRUNCATE TABLE db.d;\nINSERT INTO db.d SELECT a, b FROM #n;");
        Assert.Null(none);
        Assert.Equal("7:new,8:new", await Rows());
    }

    [Theory]
    [InlineData("BIGINT UNSIGNED", "18446744073709551615", "2", true)]
    [InlineData("DECIMAL(28,10)", "1.0000000001", "2", true)]
    [InlineData("VARCHAR(20) CHARACTER SET utf8mb4", "'Ünï\\\\\"''ł'", "'x'", true)]
    [InlineData("CHAR(10)", "'ab'", "'x'", true)]
    [InlineData("CHAR(36)", "'0E984725-C51C-4BF4-9960-E1C80E27ABA0'", "UUID()", true)]
    [InlineData("CHAR(36) COLLATE utf8mb4_bin", "'0E984725-C51C-4BF4-9960-E1C80E27ABA0'", "UUID()", false)]
    [InlineData("DATE", "'2026-01-02'", "'2026-01-03'", true)]
    [InlineData("DATETIME(6)", "'2026-01-02 03:04:05.123456'", "'2026-01-03'", true)]
    [InlineData("VARBINARY(20)", "x'00FF5C27'", "x'01'", true)]
    [InlineData("ENUM('p','q')", "'p'", "'q'", true)]
    [InlineData("TINYINT(1)", "5", "0", false)] // the driver reads both 1 and 5 as true
    [InlineData("DOUBLE", "0.1", "2", false)]
    public Task ARowIsFoundByItsKey_IfTheTypeAllowsThat(string type, string first, string second, bool byRow) => FindsItsRow(type, first, second, byRow);

    /// <summary>With READ COMMITTED, locking every row would not keep a new one out. The driver does not use that default.</summary>
    [Fact]
    public async Task ARewriteLocksTheWholeTable_WhateverTheServersDefaultIsolation()
    {
        await Execute("SET GLOBAL transaction_isolation = 'READ-COMMITTED'");
        try
        {
            await BetweenTheCheckAndTheCommit_NoOtherSessionCanAddARow();
        }
        finally
        {
            await Execute("SET GLOBAL transaction_isolation = 'REPEATABLE-READ'");
        }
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

    [Theory]
    [InlineData("NUMBER(19)", "1234567890123456789", "2", true)]
    [InlineData("NUMBER", "1.0000000001", "2", true)]
    [InlineData("VARCHAR2(20)", "'Üni\"''x'", "'x'", true)]
    [InlineData("CHAR(10)", "'ab'", "'x'", true)]
    [InlineData("DATE", "DATE '2026-01-02'", "DATE '2026-01-03'", true)]
    [InlineData("RAW(20)", "HEXTORAW('00FF5C')", "HEXTORAW('01')", true)]
    [InlineData("TIMESTAMP(9)", "TIMESTAMP '2026-01-02 03:04:05.123456789'", "TIMESTAMP '2026-01-03 00:00:00'", false)]
    [InlineData("BINARY_DOUBLE", "0.1", "2", false)]
    public Task ARowIsFoundByItsKey_IfTheTypeAllowsThat(string type, string first, string second, bool byRow) => FindsItsRow(type, first, second, byRow);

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

public interface IReplaceTestServer : ICommitTarget, IContractFixture
{
    string Type { get; }
    string IContractFixture.Connector => Type;
    string IContractFixture.Table => "d";
    IDataSource IContractFixture.Connect(IExecutionContext context, int? port) => IContractFixture.Create(Type, context, ConnectionString(port));
    Task IContractFixture.SeedAsync() => ExecuteAsync("DROP TABLE IF EXISTS d", "CREATE TABLE d (a VARCHAR(20) NOT NULL PRIMARY KEY, b VARCHAR(20))",
        "INSERT INTO d VALUES ('7', 'keep'), ('8', 'keep')");
    Task IContractFixture.CreateTypeTableAsync(string storedAs) => ExecuteAsync("DROP TABLE IF EXISTS d", $"CREATE TABLE d (a VARCHAR(20), v {storedAs})");
    object? IContractFixture.WhatIsKept(object? value) => value switch
    {
        DateTime moment => moment.AddTicks(-(moment.Ticks % TimeSpan.TicksPerMicrosecond)),
        DateTimeOffset moment => moment.ToUniversalTime().AddTicks(-(moment.Ticks % TimeSpan.TicksPerMicrosecond)),
        TimeSpan time => time - TimeSpan.FromTicks(time.Ticks % TimeSpan.TicksPerMicrosecond),
        "" => null, // Oracle
        _ => value
    };
    Task<string> IContractFixture.RowsAsync() => ReadAsync();
    Task IContractFixture.OtherSessionAsync(string change) => ExecuteAsync(change switch
    {
        "insert" => "INSERT INTO d VALUES ('9', 'other')",
        "update" => "UPDATE d SET b = 'other' WHERE a = '8'",
        _ => "DELETE FROM d WHERE a = '8'"
    });
    string? LockTimeout { get; }
    string ConnectionString(int? port = null);
    DbConnection Open();

    async Task ExecuteAsync(params string[] statements)
    {
        await using var connection = Open();
        await connection.OpenAsync();
        foreach (var sql in statements)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync();
        }
    }

    async Task<string> ReadAsync(string? setup = null)
    {
        await using var connection = Open();
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"{setup}{(setup is null ? "" : "; ")}SELECT a, b FROM d ORDER BY a";
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<string>();
        while (await reader.ReadAsync()) rows.Add($"{reader.GetString(0)}:{reader.GetString(1)}");
        return string.Join(",", rows);
    }
}

/// <summary>
/// GitHub #260: a statement that replaces a PostgreSQL, SQL Server, MySQL or Oracle table publishes the whole new result, or
/// leaves the previous rows. The table used to be emptied before the query ran, and committed at once.
/// </summary>
[Trait("Category", "Integration")]
public abstract class DatabaseAllOrNothingReplaceTests(IReplaceTestServer server) : ConnectorContractTests(server), IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("etlsql-gh260-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string P(string name) => Path.Combine(_root, name).Replace('\\', '/');

    // ---- the source fails ----------------------------------------------------------------------------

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

    // ---- UPDATE, DELETE and MERGE that write the whole table back ------------------------------------

    [Fact]
    public async Task ARewriteInATransaction_SeesItsOwnChanges_AndARefusalLeavesTheTransactionUsable()
    {
        if (server.Type == "ORACLE") return; // it takes no part in ETL-SQL transactions
        await Seed();
        const string merge = "MERGE INTO db.d AS t USING scripted AS s ON t.a = s.a WHEN MATCHED THEN UPDATE SET b = CONCAT(t.b, '+') WHEN NOT MATCHED THEN INSERT (a, b) VALUES (s.a, s.b);\n";
        var (_, error) = await Run($"BEGIN TRANSACTION;\n{merge}{merge}COMMIT;", new ScriptedSource(0, fail: false, lastValue: "x", lastKey: "9"));
        Assert.Null(error);
        Assert.Equal(Kept + ",9:x+", await Rows());

        await Seed();
        await using var ev = await Evaluator();
        var db = (ITransactionalDataSource)ev.Connections["db"];
        await db.BeginTransactionAsync();
        await db.WithTable("d").WriteBatches(new[] { ScriptedSource.Batch("6", "tx") }.ToAsyncEnumerable(), append: true);
        await Assert.ThrowsAsync<DestinationChangedException>(() => ((ICheckedReplacement)db.WithTable("d")).ReplaceAsync(
            new[] { ScriptedSource.Batch("1", "new") }.ToAsyncEnumerable(), (_, _) => throw new DestinationChangedException("d"), CancellationToken.None));
        await db.CommitAsync();
        Assert.Equal("6:tx," + Kept, await Rows());
    }

    [Fact]
    public async Task BetweenTheCheckAndTheCommit_NoOtherSessionCanAddARow()
    {
        if (server.LockTimeout == null) return; // Oracle would wait for as long as the lock is held
        await Seed();
        await using var ev = await Evaluator();
        Exception? blocked = null;
        await ((ICheckedReplacement)ev.Connections["db"].WithTable("d")).ReplaceAsync(
            new[] { ScriptedSource.Batch("1", "new") }.ToAsyncEnumerable(),
            async (rows, token) =>
            {
                await foreach (var batch in rows.WithCancellation(token)) Assert.NotNull(batch);
                blocked = await Record.ExceptionAsync(() => Execute(server.LockTimeout, "INSERT INTO d VALUES ('9', 'other')"));
            },
            CancellationToken.None);
        Assert.IsAssignableFrom<DbException>(blocked);
        Assert.Equal("1:new", await Rows());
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

    // ---- UPDATE, DELETE and MERGE that change single rows (#635) --------------------------------------

    /// <summary>
    /// None of this worked while the whole table was written back: a generated column takes no value, and a table that
    /// another one refers to cannot be emptied.
    /// </summary>
    [Fact]
    [Trait("CompatBreak", "0.25")]
    public async Task RowChanges_KeepGeneratedColumnsAndTablesThatReferToTheTable()
    {
        var twice = server.Type == "MSSQL" ? "twice AS (k1 * 2)" : $"twice INT GENERATED ALWAYS AS (k1 * 2){(server.Type == "POSTGRES" ? " STORED" : "")}";
        await Execute("DROP TABLE IF EXISTS m_ref", "DROP TABLE IF EXISTS m",
            $"CREATE TABLE m (k1 INT NOT NULL, k2 VARCHAR(20) NOT NULL, b VARCHAR(20), {twice}, PRIMARY KEY (k1, k2))",
            "CREATE TABLE m_ref (k1 INT, k2 VARCHAR(20), FOREIGN KEY (k1, k2) REFERENCES m (k1, k2))");
        const string script = """
            GENERATE 1200 ROWS INTO #g AS (id = 'SEQUENCE(1,1)');
            INSERT INTO db.m (k1, k2, b) SELECT id, CONCAT('k', id), 'keep' FROM #g;
            INSERT INTO db.m_ref (k1, k2) VALUES (1, 'k1');
            SELECT id, CONCAT('k', id) AS k INTO #s FROM #g WHERE id <= 1150;
            INSERT INTO #s VALUES (2001, 'k2001');
            MERGE INTO db.m AS t USING #s AS s ON t.k1 = s.id AND t.k2 = s.k
              WHEN MATCHED AND s.id > 1100 THEN DELETE
              WHEN MATCHED THEN UPDATE SET b = 'new'
              WHEN NOT MATCHED THEN INSERT (k1, k2, b) VALUES (s.id, s.k, 'added');
            """;
        var (_, error) = await Run(script);
        Assert.Null(error);
        Assert.Equal("1100", await Scalar("SELECT COUNT(*) FROM m WHERE b = 'new' AND k1 <= 1100 AND twice = k1 * 2"));
        Assert.Equal("50", await Scalar("SELECT COUNT(*) FROM m WHERE b = 'keep' AND k1 > 1150"));
        Assert.Equal("1151", await Scalar("SELECT COUNT(*) FROM m"));
    }

    [Fact]
    [Trait("CompatBreak", "0.24")]
    public async Task WithoutAPrimaryKey_TheTableIsStillCheckedAndWrittenBack()
    {
        var plain = new[] { "DROP TABLE IF EXISTS d", "CREATE TABLE d (a VARCHAR(20), b VARCHAR(20))", "INSERT INTO d VALUES ('7', 'keep')", "INSERT INTO d VALUES ('8', 'keep')" };
        await Execute(plain);
        await using var ev = await Evaluator();
        Assert.False(await ((IRowChanges)ev.Connections["db"].WithTable("d")).CanChangeByRowAsync(CancellationToken.None));
        await RewriteTest.KeepsTheOtherSessionsChangeAsync("db.d", () => server.Connect(ev), () => Execute(plain), () => Rows(), "insert", "update", "delete", server.OtherSessionAsync);
    }

    [Fact]
    [Trait("CompatBreak", "0.25")]
    public async Task AStatementCanChangeAKey_ButNotThroughAKeyThatIsStillTaken()
    {
        const string merge = "MERGE INTO db.d AS t USING #s AS s ON t.a = s.a WHEN MATCHED THEN UPDATE SET a = s.k;";
        await Seed();
        var (_, error) = await Run("SELECT '7' AS a, '70' AS k INTO #s;\n" + merge);
        Assert.Null(error);
        Assert.Equal("70:keep,8:keep", await Rows());

        await Seed();
        (_, error) = await Run("SELECT '7' AS a, '8' AS k INTO #s; INSERT INTO #s VALUES ('8', '7');\n" + merge);
        Assert.NotNull(error);
        Assert.Equal(Kept, await Rows());
    }

    [Fact]
    public async Task ACaughtFailureOfARowChange_KeepsTheTransactionsOtherWork()
    {
        if (server.Type == "ORACLE") return; // it takes no part in ETL-SQL transactions
        await Seed();
        var (ev, error) = await Run("""
            DECLARE @caught VARCHAR(10) = 'no';
            CREATE TABLE #s (a VARCHAR(20)); INSERT INTO #s VALUES ('8'), ('1'), ('2');
            BEGIN TRANSACTION;
            INSERT INTO db.d VALUES ('6', 'tx');
            BEGIN TRY
              MERGE INTO db.d AS t USING #s AS s ON t.a = s.a WHEN MATCHED THEN UPDATE SET b = 'new' WHEN NOT MATCHED THEN INSERT (a, b) VALUES ('1', 'x');
            END TRY
            BEGIN CATCH
              SET @caught = 'yes';
            END CATCH;
            INSERT INTO db.d VALUES ('9', 'tx');
            COMMIT;
            """);
        Assert.Null(error);
        Assert.Equal("yes", ev.GetVariable("@caught"));
        Assert.Equal("6:tx,7:keep,8:keep,9:tx", await Rows());
    }

    protected async Task FindsItsRow(string type, string first, string second, bool byRow)
    {
        await Execute("DROP TABLE IF EXISTS k", $"CREATE TABLE k (id {type} NOT NULL PRIMARY KEY, b VARCHAR(20))",
            $"INSERT INTO k VALUES ({first}, 'keep')", $"INSERT INTO k VALUES ({second}, 'delete')");
        await using var ev = await Evaluator();
        var table = ev.Connections["db"].WithTable("k");
        Assert.Equal(byRow, await ((IRowChanges)table).CanChangeByRowAsync(CancellationToken.None));
        if (!byRow) return;
        await RowKeyTest.ChangesItsRowsAsync(table, "keep");
        Assert.Equal("1", await Scalar("SELECT COUNT(*) FROM k"));
        Assert.Equal("1", await Scalar($"SELECT COUNT(*) FROM k WHERE id = {first} AND b = 'new'"));
    }

    // ---- helpers -------------------------------------------------------------------------------------

    protected Task Execute(params string[] statements) => server.ExecuteAsync(statements);

    protected Task Seed() => server.SeedAsync();

    protected async Task<string> Scalar(string sql)
    {
        await using var connection = server.Open();
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return $"{await command.ExecuteScalarAsync()}";
    }

    protected Task<string> Rows(string? setup = null) => server.ReadAsync(setup);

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

    protected static Script Parse(string sql) => new Parser(new Lexer(sql).Tokenize(), sql).Parse();
}
