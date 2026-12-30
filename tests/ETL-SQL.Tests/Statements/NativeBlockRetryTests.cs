using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using ETL_SQL.Orchestrator;
using ETL_SQL.Tests.Integration;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Statements;

/// <summary>
/// NT03 tests: opt-in OPTION (RETRY = n) on EXECUTE and EXEC ... AT for classified transient
/// errors (SQL Server deadlock 1205, PostgreSQL SQLSTATE 40001, lost connection before first row),
/// refusal inside BEGIN TRANSACTION and after rows arrive, and governance ceiling enforcement.
/// </summary>
public sealed class NativeBlockRetryTests
{
    private sealed class FaultInjectingDatabaseSource(
        Func<int, IAsyncEnumerable<DataTable>> handler) : IDatabaseSource
    {
        public int ExecuteCalls { get; private set; }
        public string ConnectionString => "fault://local";
        public string Dialect => "SQLITE";
        public ETL_SQL.Core.Dialects.SqlDialect SqlDialect => TestDialects.Of(Dialect);
        public bool SupportsSqlPushdown => true;
        public string Path => "";
        public Dictionary<string, string>? Options => null;
        public string ConnectorType => "SQLITE";
        public object? Snapshot() => null;
        public void Restore(object? state) { }
        public IDataSource WithTable(string tableName) => this;
        public Task<string> GetVersionAsync() => Task.FromResult("1.0");
        public HashSet<string> GetSupportedFunctions() => [];
        public Task<IEnumerable<string>> GetViewsAsync() => Task.FromResult(Enumerable.Empty<string>());
        public Task<IEnumerable<string>> GetColumnsAsync(string tableName) => Task.FromResult(Enumerable.Empty<string>());
        public Task<IEnumerable<string>> GetTablesAsync() => Task.FromResult(Enumerable.Empty<string>());
        public Task<IEnumerable<string>> GetColumnsAsync() => Task.FromResult(Enumerable.Empty<string>());
        public IAsyncEnumerable<DataTable> ReadBatches(int batchSize = 10000) => AsyncEnumerable.Empty<DataTable>();
        public Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append = false) => Task.CompletedTask;
        public Task<bool> ExistsAsync() => Task.FromResult(true);
        public Task<bool> DeleteAsync() => Task.FromResult(false);
        public Task<bool> TestConnectionAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public IAsyncEnumerable<DataTable> ExecuteRawSql(string sql, IEnumerable<object?>? parameters = null) =>
            ExecuteRawSql(sql, parameters, new RawSqlExecutionOptions(), CancellationToken.None);

        public IAsyncEnumerable<DataTable> ExecuteRawSql(
            string sql,
            IEnumerable<object?>? parameters,
            RawSqlExecutionOptions options,
            CancellationToken cancellationToken = default)
        {
            ExecuteCalls++;
            return handler(ExecuteCalls);
        }
    }

    private static async IAsyncEnumerable<DataTable> SingleRowResult(decimal value)
    {
        var dt = new DataTable { ResultSetIndex = 0 };
        dt.SetColumns(["ok"]);
        var row = dt.NewRow();
        row[0] = value;
        await dt.AddRowAsync(row);
        yield return dt;
    }

    private static async IAsyncEnumerable<DataTable> ThrowBeforeFirstRow(
        string message, TransientFailureKind kind)
    {
        await Task.Yield();
        throw new ExecutionException(message) { TransientKind = kind };
#pragma warning disable CS0162
        yield break;
#pragma warning restore CS0162
    }

    private static async IAsyncEnumerable<DataTable> ThrowAfterFirstRow(
        string message, TransientFailureKind kind)
    {
        var dt = new DataTable { ResultSetIndex = 0 };
        dt.SetColumns(["ok"]);
        var row = dt.NewRow();
        row[0] = 1m;
        await dt.AddRowAsync(row);
        yield return dt;
        throw new ExecutionException(message) { TransientKind = kind };
    }

    private static Evaluator CreateEvaluator(Dictionary<string, string?>? settings = null)
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(settings ?? [])
            .Build();
        services.AddSingleton<IConfiguration>(config);
        services.AddSingleton<ETL_SQL.Common.ILogger>(NullLogger.Instance);
        services.AddLogging();
        services.AddEtlSqlEngine(config);
        return services.BuildServiceProvider().GetRequiredService<Evaluator>();
    }

    [Theory]
    [InlineData(TransientFailureKind.Deadlock)]
    [InlineData(TransientFailureKind.SerializationFailure)]
    [InlineData(TransientFailureKind.ConnectionLost)]
    public async Task ExecuteAndExecAt_RetriesClassifiedTransientErrorAndSucceeds(TransientFailureKind kind)
    {
        var eval = CreateEvaluator();
        var source = new FaultInjectingDatabaseSource(attempt =>
            attempt == 1
                ? ThrowBeforeFirstRow($"transient {kind}", kind)
                : SingleRowResult(42m));
        eval.Connections["db"] = source;

        await eval.Evaluate(TestHelpers.Parse("""
            EXECUTE db INTO #out OPTION (RETRY = 2) BEGIN
                SELECT 42 AS ok;
            END;
            """));

        Assert.Equal(2, source.ExecuteCalls);
        Assert.Equal(42m, Convert.ToDecimal(eval.LastResult!.Rows[0][0]));

        var source2 = new FaultInjectingDatabaseSource(attempt =>
            attempt <= 2
                ? ThrowBeforeFirstRow($"transient {kind}", kind)
                : SingleRowResult(99m));
        eval.Connections["db2"] = source2;

        await eval.Evaluate(TestHelpers.Parse("EXEC ('SELECT 99 AS ok') AT db2 INTO #out2 OPTION (RETRY = 2);"));
        Assert.Equal(3, source2.ExecuteCalls);
        Assert.Equal(99m, Convert.ToDecimal(eval.LastResult!.Rows[0][0]));
    }

    [Fact]
    public async Task NonTransientError_IsNeverRetried()
    {
        var eval = CreateEvaluator();
        var source = new FaultInjectingDatabaseSource(_ =>
            ThrowBeforeFirstRow("syntax error near FROM", TransientFailureKind.None));
        eval.Connections["db"] = source;

        await Assert.ThrowsAsync<ExecutionException>(() => eval.Evaluate(TestHelpers.Parse("""
            EXECUTE db OPTION (RETRY = 3) BEGIN
                SELECT FROM;
            END;
            """)));

        Assert.Equal(1, source.ExecuteCalls);
    }

    [Fact]
    public async Task TransientErrorAfterFirstRowArrives_IsNotRetried()
    {
        var eval = CreateEvaluator();
        var source = new FaultInjectingDatabaseSource(_ =>
            ThrowAfterFirstRow("connection reset mid-stream", TransientFailureKind.ConnectionLost));
        eval.Connections["db"] = source;

        await Assert.ThrowsAsync<ExecutionException>(() => eval.Evaluate(TestHelpers.Parse("""
            EXECUTE db INTO #out OPTION (RETRY = 3) BEGIN
                SELECT 1 AS ok;
            END;
            """)));

        Assert.Equal(1, source.ExecuteCalls);
    }

    [Theory]
    [InlineData("BEGIN TRANSACTION;\nEXECUTE db OPTION (RETRY = 2) BEGIN SELECT 1; END;\nCOMMIT;")]
    [InlineData("BEGIN TRANSACTION;\nEXEC ('SELECT 1') AT db OPTION (RETRY = 2);\nCOMMIT;")]
    public async Task RetryInsideBeginTransaction_IsRefusedBeforeAnySqlIsSent(string sql)
    {
        var eval = CreateEvaluator();
        var source = new FaultInjectingDatabaseSource(_ => SingleRowResult(1m));
        eval.Connections["db"] = source;

        var ex = await Assert.ThrowsAsync<ExecutionException>(() => eval.Evaluate(TestHelpers.Parse(sql)));

        Assert.Contains("BEGIN TRANSACTION", ex.Message);
        Assert.Contains("rolls back", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, source.ExecuteCalls);
    }

    [Fact]
    public async Task RetryZeroInsideBeginTransaction_IsAllowed()
    {
        var eval = CreateEvaluator();
        var source = new FaultInjectingDatabaseSource(_ => SingleRowResult(1m));
        eval.Connections["db"] = source;

        await eval.Evaluate(TestHelpers.Parse("""
            BEGIN TRANSACTION;
            EXECUTE db OPTION (RETRY = 0) BEGIN SELECT 1; END;
            COMMIT;
            """));

        Assert.Equal(1, source.ExecuteCalls);
    }

    [Fact]
    public async Task GovernanceCeiling_RetryAboveLimit_FailsBeforeAnySqlIsSent()
    {
        var eval = CreateEvaluator(new Dictionary<string, string?>
        {
            ["Engine:MaxNativeBlockRetries"] = "1"
        });
        var source = new FaultInjectingDatabaseSource(_ => SingleRowResult(1m));
        eval.Connections["db"] = source;

        var ex = await Assert.ThrowsAsync<ExecutionException>(() => eval.Evaluate(TestHelpers.Parse("""
            EXECUTE db OPTION (RETRY = 2) BEGIN SELECT 1; END;
            """)));

        Assert.Contains("Engine:MaxNativeBlockRetries", ex.Message);
        Assert.Equal(0, source.ExecuteCalls);
    }
}

/// <summary>
/// Live container database tests for NT03: SQL Server deadlock (1205) and PostgreSQL serialization
/// failure (SQLSTATE 40001), plus refusal inside BEGIN TRANSACTION.
/// </summary>
[Trait("Category", "Integration")]
[Collection("Database collection")]
public sealed class NativeBlockRetryIntegrationTests(DatabaseFixture fixture)
{
    private readonly DatabaseFixture _fixture = fixture;

    [Fact]
    public async Task SqlServer_Deadlock1205_IsRetriedAndRefusedInTransaction()
    {
        var eval = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        await eval.Evaluate(TestHelpers.Parse(
            $"CREATE CONNECTION ms AS MSSQL('{_fixture.SqlConnectionString}');"));

        await eval.Evaluate(TestHelpers.Parse("""
            EXECUTE ms BEGIN
                IF OBJECT_ID('dbo.nt03_deadlock', 'U') IS NOT NULL DROP TABLE dbo.nt03_deadlock;
                CREATE TABLE dbo.nt03_deadlock (id INT PRIMARY KEY, v INT NOT NULL);
                INSERT INTO dbo.nt03_deadlock VALUES (1, 0), (2, 0);
            END;
            """));

        // Verify refusal inside BEGIN TRANSACTION first.
        var txEx = await Assert.ThrowsAsync<ExecutionException>(() => eval.Evaluate(TestHelpers.Parse("""
            BEGIN TRANSACTION;
            EXECUTE ms OPTION (RETRY = 2) BEGIN
                UPDATE dbo.nt03_deadlock SET v = v + 1 WHERE id = 1;
            END;
            COMMIT;
            """)));
        Assert.Contains("BEGIN TRANSACTION", txEx.Message);
        if (eval.TranCount > 0) await eval.RollbackAllTransactions();

        // Trigger a real SQL Server deadlock (error 1205): the background connection holds row 2
        // with HIGH deadlock priority, while our ETL-SQL block holds row 1 with LOW priority and
        // requests row 2. SQL Server kills our block with 1205; OPTION (RETRY = 3) retries and succeeds.
        using var ready = new ManualResetEventSlim(false);
        var blockerTask = Task.Run(async () =>
        {
            await using var conn = new SqlConnection(_fixture.SqlConnectionString);
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SET DEADLOCK_PRIORITY HIGH;
                BEGIN TRAN;
                UPDATE dbo.nt03_deadlock SET v = v + 10 WHERE id = 2;
                """;
            await cmd.ExecuteNonQueryAsync();
            ready.Set();

            await Task.Delay(350);
            cmd.CommandText = """
                UPDATE dbo.nt03_deadlock SET v = v + 10 WHERE id = 1;
                COMMIT;
                """;
            await cmd.ExecuteNonQueryAsync();
        });

        ready.Wait(TimeSpan.FromSeconds(10));

        await eval.Evaluate(TestHelpers.Parse("""
            EXECUTE ms INTO #res OPTION (RETRY = 3) BEGIN
                SET DEADLOCK_PRIORITY LOW;
                BEGIN TRAN;
                UPDATE dbo.nt03_deadlock SET v = v + 1 WHERE id = 1;
                WAITFOR DELAY '00:00:00.5';
                UPDATE dbo.nt03_deadlock SET v = v + 1 WHERE id = 2;
                COMMIT;
                SELECT v FROM dbo.nt03_deadlock WHERE id = 1;
            END;
            """));

        await blockerTask;
        Assert.Equal(11m, Convert.ToDecimal(eval.LastResult!.Rows[0][0]));
    }

    [Fact]
    public async Task Postgres_SerializationFailure40001_IsRetriedAndRefusedInTransaction()
    {
        var eval = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        await eval.Evaluate(TestHelpers.Parse(
            $"CREATE CONNECTION pg AS POSTGRES('{_fixture.PostgresConnectionString}');"));

        await eval.Evaluate(TestHelpers.Parse("""
            EXECUTE pg BEGIN
                DROP SEQUENCE IF EXISTS nt03_pg_attempts;
                CREATE SEQUENCE nt03_pg_attempts START 1;
            END;
            """));

        // Verify refusal inside BEGIN TRANSACTION before any SQL runs.
        var txEx = await Assert.ThrowsAsync<ExecutionException>(() => eval.Evaluate(TestHelpers.Parse("""
            BEGIN TRANSACTION;
            EXECUTE pg OPTION (RETRY = 2) BEGIN
                SELECT nextval('nt03_pg_attempts');
            END;
            COMMIT;
            """)));
        Assert.Contains("BEGIN TRANSACTION", txEx.Message);
        if (eval.TranCount > 0) await eval.RollbackAllTransactions();

        // Attempt 1 raises a real PostgreSQL SQLSTATE 40001 serialization_failure;
        // OPTION (RETRY = 2) retries and attempt 2 succeeds.
        await eval.Evaluate(TestHelpers.Parse("""
            EXECUTE pg INTO #res OPTION (RETRY = 2) BEGIN
                DO $$
                BEGIN
                    IF nextval('nt03_pg_attempts') = 1 THEN
                        RAISE EXCEPTION 'could not serialize access due to concurrent update' USING ERRCODE = '40001';
                    END IF;
                END
                $$;
                SELECT currval('nt03_pg_attempts') AS attempts;
            END;
            """));

        Assert.Equal(2m, Convert.ToDecimal(eval.LastResult!.Rows[0][0]));
    }
}
