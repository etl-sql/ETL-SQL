using System.Data.Odbc;
using ETL_SQL.Connectors.Odbc;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Data;
using MySqlConnector;
using Npgsql;
using Testcontainers.MySql;
using Testcontainers.PostgreSql;
using Xunit;

namespace ETL_SQL.Tests.Integration.Connectors;

/// <summary>
/// GitHub #260: an open ODBC transaction does not prove that the table takes part in it. A replacement is refused before
/// the first change unless the table is known to undo it.
/// CI installs both drivers (odbc-mariadb and odbc-postgresql).
/// </summary>
[Trait("Category", "Integration")]
[Trait("Connector", "ODBC")]
[Trait("CompatBreak", "0.24")]
public sealed class OdbcReplacementGuaranteeTests
{
    private const string Kept = "7:keep,8:keep";
    private const string MySqlRows = "SELECT GROUP_CONCAT(CONCAT(a, ':', b) ORDER BY a) FROM d";

    private static IAsyncEnumerable<DataTable> New(params string[] keys) => keys.Select(k => ScriptedSource.Batch(k, "new")).ToAsyncEnumerable();

    /// <summary>With a primary key, a statement changes only its own rows (#635). Without one, it checks and writes back the whole table.</summary>
    private static async Task KeepsTheOtherSessionsChangeAsync(OdbcDataSource db, Func<string, Task<string>> native, string rows)
    {
        const string seed = "DELETE FROM d; INSERT INTO d VALUES ('7','keep'),('8','keep')";
        const string insert = "INSERT INTO d VALUES ('9', 'other')", update = "UPDATE d SET b = 'other' WHERE a = '8'", delete = "DELETE FROM d WHERE a = '8'";

        Assert.True(await ((IRowChanges)db.WithTable("d")).CanChangeByRowAsync(CancellationToken.None));
        await RowChangeTest.StopsOnlyForItsOwnRowsAsync("db.d", () => db, () => native(seed), () => native(rows),
            change => native(change switch { "insert" => insert, "update" => update, _ => delete }));

        await native("DROP TABLE d; CREATE TABLE d (a VARCHAR(20), b VARCHAR(20))");
        Assert.False(await ((IRowChanges)db.WithTable("d")).CanChangeByRowAsync(CancellationToken.None));
        await RewriteTest.KeepsTheOtherSessionsChangeAsync("db.d", () => db, () => native(seed), () => native(rows), insert, update, delete, native);
    }

    [OdbcDriverFact("MariaDB Unicode")]
    public async Task MySql_OnlyAnInnoDbTableIsReplaced()
    {
        // The connector quotes names with double quotes.
        await using var server = new MySqlBuilder("mysql:8.0").WithUsername("root").WithCommand("--sql-mode=ANSI_QUOTES", "--transaction-isolation=READ-COMMITTED").Build();
        await server.StartAsync();
        var native = new MySqlConnectionStringBuilder(server.GetConnectionString());
        await using var other = new MySqlConnection(native.ConnectionString);
        await other.OpenAsync();
        async Task<string> Native(string sql) => $"{await new MySqlCommand(sql, other).ExecuteScalarAsync()}";
        await using var db = new OdbcDataSource(SystemExecutionContext.Instance, new OdbcConnectionStringBuilder
        {
            ["Driver"] = "MariaDB Unicode",
            ["Server"] = native.Server,
            ["Port"] = $"{native.Port}",
            ["Database"] = native.Database,
            ["UID"] = native.UserID,
            ["PWD"] = native.Password
        }.ConnectionString);
        async Task Refused(string table = "d")
        {
            // The second key is refused by the server, after a DELETE that MyISAM could not undo.
            var error = await Assert.ThrowsAsync<ExecutionException>(() => db.WithTable(table).WriteBatches(New("1", "1"), append: false));
            Assert.Contains("ODBC_REPLACE_UNSAFE", error.Message);
            Assert.Equal(Kept, await Native(MySqlRows));
        }

        await Native("CREATE TABLE d (a VARCHAR(20) PRIMARY KEY, b VARCHAR(20)) ENGINE = MyISAM COMMENT = 'x\n) ENGINE=InnoDB'; INSERT INTO d VALUES ('7','keep'),('8','keep')");
        await Refused();
        await db.BeginTransactionAsync();
        await Refused();
        await db.CommitAsync(); // the refusal changed nothing, so the transaction is still usable
        // An error from the server during that check may have ended the transaction, so it can only be rolled back.
        await db.BeginTransactionAsync();
        await Assert.ThrowsAsync<ExecutionException>(() => db.WithTable("missing").WriteBatches(New("1"), append: false));
        await Assert.ThrowsAsync<ExecutionException>(() => db.WithTable("d").WriteBatches(New("9"), append: true));
        await db.RollbackAsync();
        Assert.Equal(Kept, await Native(MySqlRows));
        await Native("CREATE VIEW v AS SELECT * FROM d");
        await Refused("v");

        await Native("ALTER TABLE d ENGINE = InnoDB");
        var failed = await Assert.ThrowsAsync<ExecutionException>(() => db.WithTable("d").WriteBatches(New("1", "1"), append: false));
        Assert.DoesNotContain("ODBC_REPLACE_UNSAFE", failed.Message);
        Assert.Equal(Kept, await Native(MySqlRows));

        // A temporary table hides the permanent one of the same name.
        await db.BeginTransactionAsync();
        await db.ExecuteRawSql("CREATE TEMPORARY TABLE d (a VARCHAR(20) PRIMARY KEY, b VARCHAR(20)) ENGINE = MyISAM").ToListAsync();
        await Refused();
        await db.RollbackAsync();

        // READ COMMITTED lets a new row in although every row is locked. The DELETE then removes more than was checked.
        await Assert.ThrowsAsync<DestinationChangedException>(() => ((ICheckedReplacement)db.WithTable("d")).ReplaceAsync(New("1"), async (current, token) =>
        {
            await foreach (var batch in current.WithCancellation(token)) Assert.NotNull(batch);
            await Native("INSERT INTO d VALUES ('9', 'other')");
        }, CancellationToken.None));
        Assert.Equal(Kept + ",9:other", await Native(MySqlRows));
        await KeepsTheOtherSessionsChangeAsync(db, Native, MySqlRows);

        await db.WithTable("d").WriteBatches(New("1", "2"), append: false);
        Assert.Equal("1:new,2:new", await Native(MySqlRows));
    }

    [OdbcDriverFact("PostgreSQL Unicode")]
    public async Task Postgres_OnlyAnOrdinaryTableIsReplaced()
    {
        await using var server = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await server.StartAsync();
        var native = new NpgsqlConnectionStringBuilder(server.GetConnectionString());
        await using var other = new NpgsqlConnection(native.ConnectionString);
        await other.OpenAsync();
        async Task<string> Native(string sql) => $"{await new NpgsqlCommand(sql, other).ExecuteScalarAsync()}";
        const string rows = "SELECT string_agg(a || ':' || b, ',' ORDER BY a) FROM d";
        await using var db = new OdbcDataSource(SystemExecutionContext.Instance, new OdbcConnectionStringBuilder
        {
            ["Driver"] = "PostgreSQL Unicode",
            ["Server"] = native.Host!,
            ["Port"] = $"{native.Port}",
            ["Database"] = native.Database!,
            ["UID"] = native.Username!,
            ["PWD"] = native.Password!
        }.ConnectionString);

        await Native("""
            CREATE TABLE d (a VARCHAR(20) PRIMARY KEY, b VARCHAR(20)); INSERT INTO d VALUES ('7','keep'),('8','keep');
            CREATE EXTENSION file_fdw; CREATE SERVER f FOREIGN DATA WRAPPER file_fdw;
            CREATE FOREIGN TABLE far (a VARCHAR(20), b VARCHAR(20)) SERVER f OPTIONS (filename '/etc/hostname');
            CREATE TABLE parts (a VARCHAR(20), b VARCHAR(20)) PARTITION BY LIST (a);
            CREATE FOREIGN TABLE parts_far PARTITION OF parts FOR VALUES IN ('1') SERVER f OPTIONS (filename '/etc/hostname')
            """);
        foreach (var table in new[] { "far", "parts" })
            Assert.Contains("ODBC_REPLACE_UNSAFE",
                (await Assert.ThrowsAsync<ExecutionException>(() => db.WithTable(table).WriteBatches(New("1"), append: false))).Message);

        await Assert.ThrowsAsync<ExecutionException>(() => db.WithTable("d").WriteBatches(New("1", "1"), append: false));
        Assert.Equal(Kept, await Native(rows));
        await KeepsTheOtherSessionsChangeAsync(db, Native, rows);
        await db.WithTable("d").WriteBatches(New("1", "2"), append: false);
        Assert.Equal("1:new,2:new", await Native(rows));
    }
}

public sealed class OdbcTransactionSupportTests
{
    [Theory]
    [InlineData("Microsoft SQL Server", OdbcDataSource.TransactionSupport.EveryTable)]
    [InlineData("MySQL", OdbcDataSource.TransactionSupport.DependsOnMySqlEngine)]
    [InlineData("MariaDB", OdbcDataSource.TransactionSupport.DependsOnMySqlEngine)]
    [InlineData("PostgreSQL", OdbcDataSource.TransactionSupport.DependsOnPostgresKind)]
    [InlineData("Databricks", OdbcDataSource.TransactionSupport.Unknown)]
    [InlineData("ACCESS", OdbcDataSource.TransactionSupport.Unknown)]
    [InlineData("", OdbcDataSource.TransactionSupport.Unknown)]
    public void AnUnknownDatabaseIsNotAssumedToBeSafe(string product, object expected) =>
        Assert.Equal(expected, OdbcDataSource.GetTransactionSupport(product));
}
