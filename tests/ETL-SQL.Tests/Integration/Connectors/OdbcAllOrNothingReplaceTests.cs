using System.Data.Odbc;
using ETL_SQL.Connectors.Odbc;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using Microsoft.Data.SqlClient;
using Testcontainers.MsSql;
using Xunit;

namespace ETL_SQL.Tests.Integration.Connectors;

/// <summary>GitHub #260: a replaced ODBC table keeps its previous rows until the new ones are committed.</summary>
[Trait("Category", "Integration")]
[Trait("Connector", "ODBC")]
public sealed class OdbcAllOrNothingReplaceTests(OdbcAllOrNothingReplaceTests.Server server) : IClassFixture<OdbcAllOrNothingReplaceTests.Server>
{
    private const string Kept = "7:keep,8:keep";

    public sealed class Server : ICommitTarget, IAsyncLifetime
    {
        private readonly MsSqlContainer _container = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();
        private readonly bool _hasDriver = new SqlServerOdbcFactAttribute().Skip is null;
        public Task InitializeAsync() => _hasDriver ? _container.StartAsync() : Task.CompletedTask;
        public async Task DisposeAsync() => await _container.DisposeAsync();
        public int Port => _container.GetMappedPublicPort(1433);
        public string Native => _container.GetConnectionString();

        public string Odbc(int? port = null)
        {
            var sql = new SqlConnectionStringBuilder(Native);
            return new OdbcConnectionStringBuilder
            {
                ["Driver"] = SqlServerOdbcFactAttribute.Driver,
                ["Server"] = $"127.0.0.1,{port ?? Port}",
                ["Database"] = sql.InitialCatalog,
                ["UID"] = sql.UserID,
                ["PWD"] = sql.Password,
                ["Encrypt"] = "no", // so the proxy can recognize the commit
                ["ConnectRetryCount"] = "0"
            }.ConnectionString;
        }

        // TDS transaction manager request (packet type 14) whose request type is 7, commit.
        public bool IsCommit(byte[] data, int count)
        {
            if (count < 14 || data[0] != 14) return false;
            var at = 8 + BitConverter.ToInt32(data, 8);
            return at + 2 <= count && BitConverter.ToUInt16(data, at) == 7;
        }
    }

    [SqlServerOdbcFact]
    public async Task ASourceOrAWriteThatFails_LeavesThePreviousRows()
    {
        foreach (var source in new[]
        {
            new ScriptedSource(0, fail: true),
            new ScriptedSource(3, fail: true),
            new ScriptedSource(3, fail: false, lastValue: new string('x', 50))
        })
        {
            await Seed();
            Assert.NotNull(await Run("SELECT a, b INTO db.d FROM scripted;", source));
            Assert.Equal(Kept, await Rows());
        }
    }

    [SqlServerOdbcFact]
    public async Task ACancelledWrite_LeavesThePreviousRows()
    {
        await Seed();
        await using var ev = Evaluator();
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

    [SqlServerOdbcFact]
    public async Task AReplacement_CanReadItsOwnTable_AndCanBeRolledBack()
    {
        await Seed();
        Assert.Null(await Run("BEGIN TRANSACTION;\nSELECT a, 'new' AS b INTO db.d FROM db.d;\nROLLBACK;"));
        Assert.Equal(Kept, await Rows());
        Assert.Null(await Run("BEGIN TRANSACTION;\nSELECT a, 'new' AS b INTO db.d FROM db.d;\nCOMMIT;"));
        Assert.Equal("7:new,8:new", await Rows());
        Assert.Null(await Run("SELECT a, b INTO db.d FROM db.d WHERE a = '8';"));
        Assert.Equal("8:new", await Rows());
        Assert.Null(await Run("SELECT a, b INTO db.d FROM db.d WHERE a = 'none';"));
        Assert.Equal("", await Rows());
    }

    [SqlServerOdbcFact]
    [Trait("CompatBreak", "0.24")]
    public async Task AfterAFailedReplacementInATransaction_OnlyRollbackIsPossible()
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
            """;
        // The server itself refuses the duplicate key, after the table was emptied inside the transaction.
        ScriptedSource Duplicate() => new(3, fail: false, lastValue: "x", lastKey: "1");

        foreach (var next in new[] { "COMMIT;", "INSERT INTO db.d VALUES ('9', 'tx');\nCOMMIT;" })
        {
            await Seed();
            Assert.Contains("Use ROLLBACK", $"{await Run($"{script}\n{next}", Duplicate())}");
            Assert.Equal(Kept, await Rows());
        }

        await Seed();
        Assert.Null(await Run(script.Replace("PRINT 'caught';", "ROLLBACK;") + "\nINSERT INTO db.d VALUES ('9', 'after');", Duplicate()));
        Assert.Equal(Kept + ",9:after", await Rows());
    }

    [SqlServerOdbcFact]
    public async Task AConnectionLostDuringCommit_ReportsAnUnknownOutcome()
    {
        foreach (var serverGetsIt in new[] { true, false })
        {
            await Seed();
            await using var proxy = new CommitCuttingProxy(server, forwardCommit: serverGetsIt);
            await using var db = new OdbcDataSource(SystemExecutionContext.Instance, server.Odbc(proxy.Port), "d");
            var error = await Assert.ThrowsAsync<ExecutionException>(() =>
                db.WriteBatches(new[] { ScriptedSource.Batch("1", "new") }.ToAsyncEnumerable(), append: false));
            Assert.Contains("unknown", error.Message);
            Assert.Equal(TransientFailureKind.None, error.TransientKind);
            Assert.Equal(1, proxy.Commits);
            Assert.Equal(serverGetsIt ? "1:new" : Kept, await Rows());
        }
    }

    [SqlServerOdbcFact]
    [Trait("CompatBreak", "0.24")]
    public async Task ARewrite_NeverUndoesAnotherSessionsChange()
    {
        await using var db = new OdbcDataSource(SystemExecutionContext.Instance, server.Odbc());
        await RewriteTest.KeepsTheOtherSessionsChangeAsync("db.d", () => db, Seed, Rows,
            "INSERT INTO d VALUES ('9', 'other')", "UPDATE d SET b = 'other' WHERE a = '8'", "DELETE FROM d WHERE a = '8'", sql => Query(sql));
    }

    /// <summary>The server may have ended the transaction, for example in a deadlock, so nothing may be saved after such an error.</summary>
    [SqlServerOdbcFact]
    public async Task AfterTheLockFailsInATransaction_OnlyRollbackIsPossible()
    {
        await Seed();
        await using var holder = new SqlConnection(server.Native);
        await holder.OpenAsync();
        await using (var hold = new SqlCommand("BEGIN TRANSACTION; UPDATE d SET b = b WHERE a = '8'", holder)) await hold.ExecuteNonQueryAsync();

        await using var db = new OdbcDataSource(SystemExecutionContext.Instance, server.Odbc());
        await db.BeginTransactionAsync();
        await foreach (var _ in db.ExecuteRawSql("SET LOCK_TIMEOUT 500")) { }
        var checkedRows = false;
        var error = await Assert.ThrowsAnyAsync<ExecutionException>(() => ((ICheckedReplacement)db.WithTable("d")).ReplaceAsync(
            new[] { ScriptedSource.Batch("1", "new") }.ToAsyncEnumerable(), (_, _) => { checkedRows = true; return Task.CompletedTask; }, CancellationToken.None));
        Assert.False(checkedRows, $"{error}");
        await using (var release = new SqlCommand("ROLLBACK", holder)) await release.ExecuteNonQueryAsync();

        await Assert.ThrowsAsync<ExecutionException>(() => db.WithTable("d").WriteBatches(new[] { ScriptedSource.Batch("9", "late") }.ToAsyncEnumerable(), append: true));
        await db.RollbackAsync();
        Assert.Equal(Kept, await Rows());
    }

    private Evaluator Evaluator(ScriptedSource? source = null)
    {
        var ev = ReplaceTestRun.Evaluator(source);
        ev.Connections["db"] = new OdbcDataSource(ev, server.Odbc());
        return ev;
    }

    private Task<Exception?> Run(string sql, ScriptedSource? source = null) => ReplaceTestRun.RunAsync(Evaluator(source), sql);

    private Task<string> Seed() => Query("DROP TABLE IF EXISTS d; CREATE TABLE d (a VARCHAR(20) NOT NULL PRIMARY KEY, b VARCHAR(20)); INSERT INTO d VALUES ('7', 'keep'), ('8', 'keep')");

    private Task<string> Rows() => Query("SELECT STRING_AGG(a + ':' + b, ',') WITHIN GROUP (ORDER BY a) FROM d");

    private async Task<string> Query(string sql)
    {
        await using var connection = new SqlConnection(server.Native);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        return $"{await command.ExecuteScalarAsync()}";
    }
}
