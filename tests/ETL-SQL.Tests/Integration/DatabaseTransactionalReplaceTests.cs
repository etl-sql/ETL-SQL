using System.Data.Common;
using System.Diagnostics;
using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Testcontainers.MsSql;
using Testcontainers.PostgreSql;
using Xunit;

namespace ETL_SQL.Tests.Integration;

/// <summary>
/// GitHub #234 (C-4, QA finding on e7606c776): the documented recovery pattern for replacing a
/// database table, SELECT INTO inside BEGIN TRY / BEGIN TRANSACTION, must commit a clean replacement
/// and roll back a failed one because of the real error. The connector truncated the destination on
/// the transaction's connection and then read its columns on a second connection, which waited on the
/// transaction's own lock until the command timed out: a clean load never committed, and a failing one
/// rolled back only because of the timeout.
/// </summary>
[Trait("Category", "Integration")]
public sealed class DatabaseTransactionalReplaceTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "etlsql-gh234-tx-" + Guid.NewGuid().ToString("N"));

    public DatabaseTransactionalReplaceTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    private const string Pattern = """
        DECLARE @err VARCHAR(400) = '';
        BEGIN TRY
          BEGIN TRANSACTION;
          SELECT a, 100 / (CAST(a AS INT) - @fail_at) AS b INTO db.d FROM src;
          COMMIT;
        END TRY
        BEGIN CATCH
          ROLLBACK;
          -- After ROLLBACK: it restores variables to their values at BEGIN TRANSACTION.
          SET @err = ERROR_MESSAGE();
        END CATCH;
        """;

    [Fact]
    public async Task Postgres_DocumentedPattern_CommitsACleanReplacement_AndRollsBackOnTheRealError()
    {
        await using var container = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await container.StartAsync();
        var cs = container.GetConnectionString();
        await RunBoth($"POSTGRES('{cs}')", () => new NpgsqlConnection(cs));
        NpgsqlConnection.ClearAllPools();
    }

    [Fact]
    public async Task Postgres_AFailedMetadataReadInsideATransaction_DoesNotAbortIt()
    {
        // PostgreSQL aborts a transaction on any failed statement. Metadata reads now run on the
        // transaction's connection, so a failed one (a table that does not exist) must not take the
        // transaction's earlier and later work with it.
        await using var container = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await container.StartAsync();
        var cs = container.GetConnectionString();
        await Seed(() => new NpgsqlConnection(cs));
        var provider = DependencyInjectionSetup.BuildServiceProvider();
        provider.GetRequiredService<ILogger>().SuppressConsole = true;
        var ev = provider.GetRequiredService<Evaluator>();
        await ev.Evaluate(Parse($"CREATE CONNECTION db AS POSTGRES('{cs}');"));
        var db = (ETL_SQL.Connectors.Postgres.PostgresDataSource)ev.Connections["db"];

        await db.BeginTransactionAsync();
        await foreach (var _ in db.ExecuteRawSql("INSERT INTO d VALUES ('1', 'tx')")) { }
        await Assert.ThrowsAnyAsync<Exception>(() => db.GetColumnsAsync("no_such_table"));
        await foreach (var _ in db.ExecuteRawSql("INSERT INTO d VALUES ('2', 'tx')")) { }
        await db.CommitAsync();

        Assert.Equal("1:tx,2:tx,7:keep,8:keep", await Rows(() => new NpgsqlConnection(cs)));
        NpgsqlConnection.ClearAllPools();
    }

    [Fact]
    public async Task SqlServer_DocumentedPattern_CommitsACleanReplacement_AndRollsBackOnTheRealError()
    {
        await using var container = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();
        await container.StartAsync();
        var cs = container.GetConnectionString();
        await RunBoth($"MSSQL('{cs}')", () => new SqlConnection(cs));
        SqlConnection.ClearAllPools();
    }

    private async Task RunBoth(string connector, Func<DbConnection> open)
    {
        var src = Path.Combine(_directory, "src.csv").Replace('\\', '/');
        await File.WriteAllTextAsync(src, "a\n1\n2\n3\n4\n5\n");

        // Failure part way: the source row a = 3 divides by zero after rows 1 and 2 were written.
        await Seed(open);
        var (failed, failedElapsed) = await RunPattern(connector, src, failAt: 3);
        Assert.Contains("Divide by zero", failed, StringComparison.OrdinalIgnoreCase);
        Assert.True(failedElapsed < TimeSpan.FromSeconds(20), $"the failing run took {failedElapsed}"); // flaky-time-bound-ok: secondary check; the error text and rows above discriminate the #234 lock wait, and a five-row run takes about a second
        Assert.Equal("7:keep,8:keep", await Rows(open));

        // Clean replacement: commits all five rows promptly.
        var (clean, cleanElapsed) = await RunPattern(connector, src, failAt: 99);
        Assert.Equal("", clean);
        Assert.True(cleanElapsed < TimeSpan.FromSeconds(20), $"the clean run took {cleanElapsed}"); // flaky-time-bound-ok: secondary check; the committed rows below discriminate the #234 lock wait, and a five-row run takes about a second
        Assert.Equal("1:-1,2:-1,3:-1,4:-1,5:-1", await Rows(open));
    }

    private static async Task Seed(Func<DbConnection> open)
    {
        await using var connection = open();
        await connection.OpenAsync();
        foreach (var sql in new[] { "CREATE TABLE d (a VARCHAR(20), b VARCHAR(20))", "INSERT INTO d VALUES ('7', 'keep'), ('8', 'keep')" })
        {
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync();
        }
    }

    /// <summary>Rows of d as "a:b", ordered by a; the clean case's b values are compared by sign only.</summary>
    private static async Task<string> Rows(Func<DbConnection> open)
    {
        await using var connection = open();
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT a, b FROM d ORDER BY a";
        command.CommandTimeout = 30;
        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var b = reader.GetString(1);
            rows.Add($"{reader.GetString(0)}:{(decimal.TryParse(b, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var n) ? Math.Sign(n).ToString(System.Globalization.CultureInfo.InvariantCulture) : b)}");
        }
        return string.Join(",", rows);
    }

    private static async Task<(string Error, TimeSpan Elapsed)> RunPattern(string connector, string src, int failAt)
    {
        var provider = DependencyInjectionSetup.BuildServiceProvider();
        provider.GetRequiredService<ILogger>().SuppressConsole = true;
        var ev = provider.GetRequiredService<Evaluator>();
        ev.BatchSize = 1;
        await ev.Evaluate(Parse($"CREATE CONNECTION db AS {connector};\nCREATE CONNECTION src AS FLATFILE(PATH='{src}');\nDECLARE @fail_at INT = {failAt};"));

        var clock = Stopwatch.StartNew();
        await ev.Evaluate(Parse(Pattern));
        clock.Stop();

        Assert.Equal(0, ev.TranCount);
        return (ev.GetVariable("@err")?.ToString() ?? "", clock.Elapsed);
    }

    private static Script Parse(string sql) => new Parser(new Lexer(sql).Tokenize(), sql).Parse();
}
