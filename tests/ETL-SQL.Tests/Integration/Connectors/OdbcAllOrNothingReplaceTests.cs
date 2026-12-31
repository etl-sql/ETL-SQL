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
    [SqlServerOdbcFact] public override Task TheRowsItConfirms_AreTheRowsThatArrived() => base.TheRowsItConfirms_AreTheRowsThatArrived();
    [SqlServerOdbcFact] public override Task TheCheckBeforeAWrite_ChangesNothing_AndAcceptsAnOrdinaryTable() => base.TheCheckBeforeAWrite_ChangesNothing_AndAcceptsAnOrdinaryTable();
    [SqlServerOdbcFact] public override Task ARowChange_StopsOnlyIfAnotherSessionChangedTheSameRow() => base.ARowChange_StopsOnlyIfAnotherSessionChangedTheSameRow();
    [SqlServerOdbcFact] public override Task RowChangesThatFailPartWay_LeaveEveryRow() => base.RowChangesThatFailPartWay_LeaveEveryRow();
    [SqlServerOdbcFact] public override Task AMerge_UpdatesDeletesAndInserts() => base.AMerge_UpdatesDeletesAndInserts();
    [SqlServerOdbcFact] public override Task AConnectionLostWhileRowChangesAreCommitted_NeverClaimsAWrongOutcome() => base.AConnectionLostWhileRowChangesAreCommitted_NeverClaimsAWrongOutcome();

    [SqlServerOdbcFact] public override Task AnError_NeverShowsAValue() => base.AnError_NeverShowsAValue();
    [SqlServerOdbcFact] public override Task EveryTypeComesBackTheSame_OrIsRefused() => base.EveryTypeComesBackTheSame_OrIsRefused();

    public sealed class Server : ICommitTarget, IContractFixture, IAsyncLifetime
    {
        public string Connector => "ODBC";
        public string Table => "d";
        public IDataSource Connect(IExecutionContext context, int? port = null) => IContractFixture.Create("ODBC", context, Odbc(port));
        public Task SeedAsync() => QueryAsync("DROP TABLE IF EXISTS d; CREATE TABLE d (a VARCHAR(20) NOT NULL PRIMARY KEY, b VARCHAR(20)); INSERT INTO d VALUES ('7', 'keep'), ('8', 'keep')");
        public Task CreateTypeTableAsync(string storedAs) => QueryAsync($"DROP TABLE IF EXISTS d; CREATE TABLE d (a VARCHAR(20), v {storedAs})");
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

    /// <summary>#636: GETDATE() has seven digits after the second, and every such load failed. The old DATETIME type takes milliseconds.</summary>
    [SqlServerOdbcFact]
    [Trait("CompatBreak", "0.25")]
    public async Task TimesAndNulls_FitTheColumn_AlsoWhenRowsChange()
    {
        await server.QueryAsync("DROP TABLE IF EXISTS k; CREATE TABLE k (id INT PRIMARY KEY, old DATETIME, happened DATETIME2, d DATE, o DATETIMEOFFSET, t TIME, b VARBINARY(10))");
        const string values = "CAST('2026-12-23 01:02:03.1234567' AS DATETIME2(7)) AS old, CAST('2026-12-23 01:02:03.1234567' AS DATETIME2(7)) AS happened, CAST('2026-12-23' AS DATE) AS d, "
            + "CAST('2026-12-23T01:02:03.5-06:00' AS DATETIMEOFFSET) AS o, CAST('01:02:03.25' AS TIME) AS t, NULL AS b";
        const string expected = "2026-12-23T01:02:03.123|2026-12-23T01:02:03.1234567|2026-12-23|2026-12-23 01:02:03.5000000 -06:00|01:02:03.2500000|none";
        Task<string> Row(int id) => server.QueryAsync($"SELECT CONCAT(CONVERT(VARCHAR(30), old, 126), '|', CONVERT(VARCHAR(30), happened, 126), '|', d, '|', o, '|', t, '|', IIF(b IS NULL, 'none', 'some')) FROM k WHERE id = {id}");

        Assert.Null(await Run($"INSERT INTO db.k (id, old, happened, d, o, t, b) SELECT 1 AS id, {values};"));
        Assert.Equal(expected, await Row(1));
        await server.QueryAsync("INSERT INTO k (id, b) VALUES (2, 0x01)");
        Assert.Null(await Run($"SELECT 2 AS id, {values} INTO #s; MERGE INTO db.k AS t USING #s AS s ON t.id = s.id WHEN MATCHED THEN UPDATE SET old = s.old, happened = s.happened, d = s.d, o = s.o, t = s.t, b = s.b;"));
        Assert.Equal(expected, await Row(2));
        Assert.Null(await Run("SELECT o INTO #o FROM db.k WHERE id = 1; ASSERT (SELECT CAST(o AS VARCHAR) FROM #o) = CAST(CAST('2026-12-23T01:02:03.5-06:00' AS DATETIMEOFFSET) AS VARCHAR);"));
    }

    [SqlServerOdbcFact]
    [Trait("CompatBreak", "0.25")]
    public async Task RowChanges_KeepGeneratedColumnsAndTablesThatReferToTheTable()
    {
        await server.QueryAsync("""
            DROP TABLE IF EXISTS child; DROP TABLE IF EXISTS m;
            CREATE TABLE m (k1 INT NOT NULL, k2 VARCHAR(20) NOT NULL, b VARCHAR(20), n INT IDENTITY, twice AS (k1 * 2), PRIMARY KEY (k1, k2));
            CREATE TABLE child (k1 INT, k2 VARCHAR(20), FOREIGN KEY (k1, k2) REFERENCES m (k1, k2));
            INSERT INTO m (k1, k2, b) SELECT value, CONCAT('k', value), 'keep' FROM GENERATE_SERIES(1, 250); INSERT INTO child VALUES (1, 'k1')
            """);
        Assert.Null(await Run("SELECT k1, k2 INTO #s FROM db.m WHERE k1 <= 220;\nMERGE INTO db.m AS t USING #s AS s ON t.k1 = s.k1 AND t.k2 = s.k2 "
            + "WHEN MATCHED AND s.k1 > 210 THEN DELETE WHEN MATCHED THEN UPDATE SET b = 'new';"));
        Assert.Equal("210/30/240", await server.QueryAsync("SELECT CONCAT(SUM(IIF(b = 'new' AND k1 <= 210, 1, 0)), '/', SUM(IIF(b = 'keep' AND k1 > 220, 1, 0)), '/', COUNT(IIF(n = k1, 1, NULL))) FROM m"));
    }

    [SqlServerOdbcTheory]
    [InlineData("BIGINT", "9007199254740993", "2", true)]
    [InlineData("DECIMAL(28,10)", "1.0000000001", "2", true)]
    [InlineData("NVARCHAR(20)", "N'Ünï]\"ł'", "N'x'", true)]
    [InlineData("CHAR(10)", "'ab'", "'x'", true)]
    [InlineData("UNIQUEIDENTIFIER", "'0E984725-C51C-4BF4-9960-E1C80E27ABA0'", "NEWID()", true)]
    [InlineData("DATETIME2(7)", "'2026-01-02T03:04:05.1234567'", "'2026-01-03'", false)]
    [InlineData("FLOAT", "0.1", "2", false)]
    public async Task ARowIsFoundByItsKey_IfTheTypeAllowsThat(string type, string first, string second, bool byRow)
    {
        await server.QueryAsync("DROP TABLE IF EXISTS k");
        await server.QueryAsync($"CREATE TABLE k (id {type} NOT NULL PRIMARY KEY, b VARCHAR(20)); INSERT INTO k VALUES ({first}, 'keep'), ({second}, 'delete')");
        await using var db = new OdbcDataSource(SystemExecutionContext.Instance, server.Odbc());
        var table = db.WithTable("k");
        Assert.Equal(byRow, await ((IRowChanges)table).CanChangeByRowAsync(CancellationToken.None));
        if (!byRow) return;
        await RowKeyTest.ChangesItsRowsAsync(table, "keep");
        Assert.Equal("new", await server.QueryAsync("SELECT STRING_AGG(b, ',') FROM k"));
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
