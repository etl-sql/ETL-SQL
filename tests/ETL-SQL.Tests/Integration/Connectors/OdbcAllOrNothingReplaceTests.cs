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
public sealed class OdbcAllOrNothingReplaceTests(OdbcAllOrNothingReplaceTests.Server server) : ConnectorContractTests(server), IClassFixture<OdbcAllOrNothingReplaceTests.Server>
{
    // The shared tests, skipped where the driver is not installed.
    [SqlServerOdbcFact] public override Task WhatItDeclares_IsWhatHappens() => base.WhatItDeclares_IsWhatHappens();
    [SqlServerOdbcFact] public override Task AReplacementThatFails_LeavesThePreviousRows() => base.AReplacementThatFails_LeavesThePreviousRows();
    [SqlServerOdbcFact] public override Task ACancelledReplacement_LeavesThePreviousRows() => base.ACancelledReplacement_LeavesThePreviousRows();
    [SqlServerOdbcFact] public override Task AReplacement_CanReadWhatItReplaces_AndCanBeEmpty() => base.AReplacement_CanReadWhatItReplaces_AndCanBeEmpty();
    [SqlServerOdbcFact] public override Task AFailedReplacementInATransaction_NeverLosesTheRows() => base.AFailedReplacementInATransaction_NeverLosesTheRows();
    [SqlServerOdbcFact] public override Task ACheckedRewrite_NeverUndoesAnotherSessionsChange() => base.ACheckedRewrite_NeverUndoesAnotherSessionsChange();
    [SqlServerOdbcFact] public override Task AConnectionLostWhileTheRowsArePublished_ReportsAnUnknownOutcome_AndIsNotRetried() => base.AConnectionLostWhileTheRowsArePublished_ReportsAnUnknownOutcome_AndIsNotRetried();

    public sealed class Server : ICommitTarget, IContractFixture, IAsyncLifetime
    {
        public string Connector => "ODBC";
        public string Table => "d";
        public IDataSource Connect(IExecutionContext context, int? port = null) => IContractFixture.Create("ODBC", context, Odbc(port));
        public Task SeedAsync() => QueryAsync("DROP TABLE IF EXISTS d; CREATE TABLE d (a VARCHAR(20) NOT NULL PRIMARY KEY, b VARCHAR(20)); INSERT INTO d VALUES ('7', 'keep'), ('8', 'keep')");
        public Task<string> RowsAsync() => QueryAsync("SELECT STRING_AGG(a + ':' + b, ',') WITHIN GROUP (ORDER BY a) FROM d");
        public Task OtherSessionAsync(string change) => QueryAsync(change switch
        {
            "insert" => "INSERT INTO d VALUES ('9', 'other')",
            "update" => "UPDATE d SET b = 'other' WHERE a = '8'",
            _ => "DELETE FROM d WHERE a = '8'"
        });

        public async Task<string> QueryAsync(string sql)
        {
            await using var connection = new SqlConnection(Native);
            await connection.OpenAsync();
            await using var command = new SqlCommand(sql, connection);
            return $"{await command.ExecuteScalarAsync()}";
        }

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

    private Task Seed() => server.SeedAsync();
    private Task<string> Rows() => server.RowsAsync();
}
