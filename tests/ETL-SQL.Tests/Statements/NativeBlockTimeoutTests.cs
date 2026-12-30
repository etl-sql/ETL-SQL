using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Formatting;
using ETL_SQL.Core.Parser;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using ETL_SQL.Orchestrator;
using ETL_SQL.Tests.Integration;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Statements;

/// <summary>
/// NT02 tests: OPTION (TIMEOUT_SECONDS = n) parsing, canonical formatting, governance ceiling
/// enforcement before any SQL is sent, per-call option propagation, and live SQLite timeout override.
/// </summary>
public sealed class NativeBlockTimeoutTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "etlsql-nt02-" + Guid.NewGuid().ToString("N"));

    public NativeBlockTimeoutTests()
    {
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private sealed class SpyDatabaseSource : IDatabaseSource
    {
        public int ExecuteCalls { get; private set; }
        public RawSqlExecutionOptions? LastOptions { get; private set; }
        public string? LastSql { get; private set; }

        public string ConnectionString => "spy://local";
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

        public async IAsyncEnumerable<DataTable> ExecuteRawSql(
            string sql,
            IEnumerable<object?>? parameters,
            RawSqlExecutionOptions options,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            ExecuteCalls++;
            LastOptions = options;
            LastSql = sql;
            var dt = new DataTable { ResultSetIndex = 0 };
            dt.SetColumns(["ok"]);
            var row = dt.NewRow();
            row[0] = 1m;
            await dt.AddRowAsync(row);
            yield return dt;
        }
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

    [Fact]
    public void ParserAndFormatter_ExecuteAndExecAt_RoundTripOptionClause()
    {
        var sql = """
            EXECUTE db INTO #out WITH (id = 1) OPTION (TIMEOUT_SECONDS = 120) BEGIN
            SELECT 1;
            END;
            EXECUTE db INTO #outNoWith OPTION (TIMEOUT_SECONDS = 60) BEGIN
            SELECT 1;
            END;
            EXEC ('SELECT 1') AT db INTO #out2 WITH (1) OPTION (TIMEOUT_SECONDS = 45, RETRY = 2);
            EXEC ('SELECT 1') AT db INTO #out3 OPTION (TIMEOUT_SECONDS = 30);
            """;

        var script = new Parser(new Lexer(sql).Tokenize(), sql).Parse();
        Assert.Empty(script.Diagnostics);
        Assert.Equal(4, script.Statements.Count);

        var pushdown = Assert.IsType<ExecutePushdownStatement>(script.Statements[0]);
        Assert.NotNull(pushdown.Options);
        Assert.NotNull(pushdown.Options!.TimeoutSeconds);
        Assert.Null(pushdown.Options.RetryCount);

        var pushdownNoWith = Assert.IsType<ExecutePushdownStatement>(script.Statements[1]);
        Assert.Equal("#outNoWith", pushdownNoWith.IntoTable?.TableName);
        Assert.NotNull(pushdownNoWith.Options?.TimeoutSeconds);

        var exec = Assert.IsType<ExecStatement>(script.Statements[2]);
        Assert.NotNull(exec.Options);
        Assert.NotNull(exec.Options!.TimeoutSeconds);
        Assert.NotNull(exec.Options.RetryCount);

        var execNoWith = Assert.IsType<ExecStatement>(script.Statements[3]);
        Assert.Equal("#out3", execNoWith.IntoTable?.TableName);
        Assert.NotNull(execNoWith.Options?.TimeoutSeconds);

        var formattedPushdown = AstSerializer.Format(pushdown);
        Assert.Contains("INTO #out WITH (id = 1) OPTION (TIMEOUT_SECONDS = 120) BEGIN", formattedPushdown);

        var formattedExec = AstSerializer.Format(exec);
        Assert.Contains("INTO #out2 WITH (1) OPTION (TIMEOUT_SECONDS = 45, RETRY = 2);", formattedExec);

        // Re-parse formatted output cleanly.
        var reparsed = new Parser(new Lexer(formattedPushdown + "\n" + formattedExec).Tokenize()).Parse();
        Assert.Empty(reparsed.Diagnostics);
    }

    [Theory]
    [InlineData("EXECUTE db OPTION () BEGIN SELECT 1; END;")]
    [InlineData("EXECUTE db OPTION (BOGUS = 5) BEGIN SELECT 1; END;")]
    [InlineData("EXECUTE db OPTION (TIMEOUT_SECONDS = 10, TIMEOUT_SECONDS = 20) BEGIN SELECT 1; END;")]
    [InlineData("EXEC ('SELECT 1') AT db OPTION (UNKNOWN_OPT = 1);")]
    public void Parser_InvalidOptionClause_ReportsSyntaxError(string sql)
    {
        var script = new Parser(new Lexer(sql).Tokenize(), sql).Parse();
        Assert.NotEmpty(script.Diagnostics);
    }

    [Theory]
    [InlineData("EXECUTE spy OPTION (TIMEOUT_SECONDS = 31) BEGIN SELECT 1; END;")]
    [InlineData("EXEC ('SELECT 1') AT spy OPTION (TIMEOUT_SECONDS = 31);")]
    public async Task GovernanceCeiling_ValueAboveLimit_FailsBeforeAnySqlIsSent(string sql)
    {
        var eval = CreateEvaluator(new Dictionary<string, string?>
        {
            ["Engine:MaxNativeBlockTimeoutSeconds"] = "30"
        });
        var spy = new SpyDatabaseSource();
        eval.Connections["spy"] = spy;

        var ex = await Assert.ThrowsAsync<ExecutionException>(() => eval.Evaluate(TestHelpers.Parse(sql)));

        Assert.Contains("Engine:MaxNativeBlockTimeoutSeconds", ex.Message);
        Assert.Contains("30", ex.Message);
        Assert.Equal(0, spy.ExecuteCalls);
    }

    [Theory]
    [InlineData("EXECUTE spy OPTION (TIMEOUT_SECONDS = 0) BEGIN SELECT 1; END;")]
    [InlineData("EXECUTE spy OPTION (TIMEOUT_SECONDS = -5) BEGIN SELECT 1; END;")]
    [InlineData("EXECUTE spy OPTION (TIMEOUT_SECONDS = 'abc') BEGIN SELECT 1; END;")]
    [InlineData("EXEC ('SELECT 1') AT spy OPTION (TIMEOUT_SECONDS = 0);")]
    public async Task NonPositiveOrInvalidTimeout_FailsBeforeAnySqlIsSent(string sql)
    {
        var eval = CreateEvaluator();
        var spy = new SpyDatabaseSource();
        eval.Connections["spy"] = spy;

        await Assert.ThrowsAsync<ExecutionException>(() => eval.Evaluate(TestHelpers.Parse(sql)));
        Assert.Equal(0, spy.ExecuteCalls);
    }

    [Fact]
    public async Task ValidTimeoutOption_LiteralAndVariable_PropagatesToExecuteRawSql()
    {
        var eval = CreateEvaluator(new Dictionary<string, string?>
        {
            ["Engine:MaxNativeBlockTimeoutSeconds"] = "120"
        });
        var spy = new SpyDatabaseSource();
        eval.Connections["spy"] = spy;

        var sql = """
            DECLARE @t INT = 75;
            EXECUTE spy OPTION (TIMEOUT_SECONDS = @t) BEGIN SELECT 1; END;
            """;
        await eval.Evaluate(TestHelpers.Parse(sql));

        Assert.Equal(1, spy.ExecuteCalls);
        Assert.Equal(75, spy.LastOptions?.TimeoutSeconds);

        await eval.Evaluate(TestHelpers.Parse("EXEC ('SELECT 2') AT spy OPTION (TIMEOUT_SECONDS = 90);"));
        Assert.Equal(2, spy.ExecuteCalls);
        Assert.Equal(90, spy.LastOptions?.TimeoutSeconds);
    }

    [Fact]
    public async Task SqliteLive_BlockLongerThanConnectionTimeout_SucceedsWithOption()
    {
        var dbPath = Path.Combine(_dir, "timeout_test.db");
        var escapedPath = dbPath.Replace("\\", "/");
        var eval = CreateEvaluator();

        await eval.Evaluate(TestHelpers.Parse($"""
            CREATE CONNECTION sq AS SQLITE(DATABASE = '{escapedPath}', TIMEOUT_SECONDS = 1);
            EXECUTE sq BEGIN
                CREATE TABLE items (id INTEGER PRIMARY KEY, val TEXT);
                INSERT INTO items VALUES (1, 'seed');
            END;
            """));

        // Hold an exclusive write lock on a second SQLite connection for 2.2 seconds.
        // Without OPTION (TIMEOUT_SECONDS = 10), the connection's 1s timeout fails.
        using (var locker = new SqliteConnection($"Data Source={dbPath}"))
        {
            await locker.OpenAsync();
            using var beginCmd = locker.CreateCommand();
            beginCmd.CommandText = "BEGIN EXCLUSIVE;";
            await beginCmd.ExecuteNonQueryAsync();

            var releaseTask = Task.Run(async () =>
            {
                await Task.Delay(2200);
                using var commitCmd = locker.CreateCommand();
                commitCmd.CommandText = "COMMIT;";
                await commitCmd.ExecuteNonQueryAsync();
            });

            await Assert.ThrowsAsync<ExecutionException>(() => eval.Evaluate(TestHelpers.Parse("""
                EXECUTE sq BEGIN
                    INSERT INTO items VALUES (2, 'should-timeout');
                END;
                """)));

            await releaseTask;
        }

        // Now hold the same 2.2-second exclusive lock, but run the block with OPTION (TIMEOUT_SECONDS = 10).
        using (var locker = new SqliteConnection($"Data Source={dbPath}"))
        {
            await locker.OpenAsync();
            using var beginCmd = locker.CreateCommand();
            beginCmd.CommandText = "BEGIN EXCLUSIVE;";
            await beginCmd.ExecuteNonQueryAsync();

            var releaseTask = Task.Run(async () =>
            {
                await Task.Delay(2200);
                using var commitCmd = locker.CreateCommand();
                commitCmd.CommandText = "COMMIT;";
                await commitCmd.ExecuteNonQueryAsync();
            });

            await eval.Evaluate(TestHelpers.Parse("""
                EXECUTE sq OPTION (TIMEOUT_SECONDS = 10) BEGIN
                    INSERT INTO items VALUES (3, 'succeeded-with-option');
                END;
                """));

            await releaseTask;
        }

        await eval.Evaluate(TestHelpers.Parse("EXECUTE sq INTO #check BEGIN SELECT COUNT(*) AS cnt FROM items WHERE id = 3; END;"));
        Assert.Equal(1m, Convert.ToDecimal(eval.LastResult!.Rows[0][0]));
    }
}

/// <summary>
/// Container database live tests for NT02 across SQL Server, PostgreSQL, MySQL, and Oracle.
/// </summary>
[Trait("Category", "Integration")]
[Collection("Database collection")]
public sealed class NativeBlockTimeoutIntegrationTests(DatabaseFixture fixture)
{
    private readonly DatabaseFixture _fixture = fixture;

    [Fact]
    public async Task SqlServer_BlockLongerThanConnectionTimeout_SucceedsWithOption()
    {
        var eval = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        await eval.Evaluate(TestHelpers.Parse(
            $"CREATE CONNECTION ms AS MSSQL('{_fixture.SqlConnectionString}', TIMEOUT_SECONDS = 1);"));

        await Assert.ThrowsAsync<ExecutionException>(() => eval.Evaluate(TestHelpers.Parse("""
            EXECUTE ms BEGIN
                WAITFOR DELAY '00:00:02';
                SELECT 1 AS ok;
            END;
            """)));

        await eval.Evaluate(TestHelpers.Parse("""
            EXECUTE ms INTO #ok OPTION (TIMEOUT_SECONDS = 10) BEGIN
                WAITFOR DELAY '00:00:02';
                SELECT 42 AS ok;
            END;
            """));
        Assert.Equal(42m, Convert.ToDecimal(eval.LastResult!.Rows[0][0]));
    }

    [Fact]
    public async Task Postgres_BlockLongerThanConnectionTimeout_SucceedsWithOption()
    {
        var eval = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        await eval.Evaluate(TestHelpers.Parse(
            $"CREATE CONNECTION pg AS POSTGRES('{_fixture.PostgresConnectionString}', TIMEOUT_SECONDS = 1);"));

        await Assert.ThrowsAsync<ExecutionException>(() => eval.Evaluate(TestHelpers.Parse("""
            EXECUTE pg BEGIN
                SELECT pg_sleep(2);
            END;
            """)));

        await eval.Evaluate(TestHelpers.Parse("""
            EXECUTE pg INTO #ok OPTION (TIMEOUT_SECONDS = 10) BEGIN
                SELECT pg_sleep(2), 42 AS ok;
            END;
            """));
        Assert.Equal(42m, Convert.ToDecimal(eval.LastResult!.Rows[0][1]));
    }

    [Fact]
    public async Task Oracle_BlockLongerThanConnectionTimeout_SucceedsWithOption()
    {
        var eval = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        await eval.Evaluate(TestHelpers.Parse(
            $"CREATE CONNECTION ora AS ORACLE('{_fixture.OracleConnectionString}', TIMEOUT_SECONDS = 1);"));

        await Assert.ThrowsAsync<ExecutionException>(() => eval.Evaluate(TestHelpers.Parse("""
            EXECUTE ora BEGIN
                BEGIN DBMS_SESSION.SLEEP(2); END;
            END;
            """)));

        await eval.Evaluate(TestHelpers.Parse("""
            EXECUTE ora OPTION (TIMEOUT_SECONDS = 10) BEGIN
                BEGIN DBMS_SESSION.SLEEP(2); END;
            END;
            """));
    }
}

[Trait("Category", "Integration")]
[Collection("MySQL collection")]
public sealed class MySqlNativeBlockTimeoutIntegrationTests(MySqlFixture fixture)
{
    private readonly MySqlFixture _fixture = fixture;

    [Fact]
    public async Task MySql_BlockLongerThanConnectionTimeout_SucceedsWithOption()
    {
        var eval = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        await eval.Evaluate(TestHelpers.Parse(
            $"CREATE CONNECTION my AS MYSQL('{_fixture.MySqlConnectionString}', TIMEOUT_SECONDS = 1);"));

        await eval.Evaluate(TestHelpers.Parse("""
            EXECUTE my OPTION (TIMEOUT_SECONDS = 10) BEGIN
                CREATE TABLE IF NOT EXISTS nt02_lock_test (id INT PRIMARY KEY);
                DELETE FROM nt02_lock_test;
            END;
            """));

        // Hold a table write lock on a separate connection for 2.2 seconds.
        // Without OPTION, the 1s connection timeout aborts the blocked INSERT; with OPTION (TIMEOUT_SECONDS = 10) it succeeds.
        await using (var locker = new MySqlConnector.MySqlConnection(_fixture.MySqlConnectionString))
        {
            await locker.OpenAsync();
            await using var lockCmd = locker.CreateCommand();
            lockCmd.CommandText = "LOCK TABLES nt02_lock_test WRITE;";
            await lockCmd.ExecuteNonQueryAsync();

            var unlockTask = Task.Run(async () =>
            {
                await Task.Delay(2200);
                await using var unlockCmd = locker.CreateCommand();
                unlockCmd.CommandText = "UNLOCK TABLES;";
                await unlockCmd.ExecuteNonQueryAsync();
            });

            await Assert.ThrowsAsync<ExecutionException>(() => eval.Evaluate(TestHelpers.Parse("""
                EXECUTE my BEGIN
                    INSERT INTO nt02_lock_test VALUES (1);
                END;
                """)));

            await unlockTask;
        }

        await using (var locker = new MySqlConnector.MySqlConnection(_fixture.MySqlConnectionString))
        {
            await locker.OpenAsync();
            await using var lockCmd = locker.CreateCommand();
            lockCmd.CommandText = "LOCK TABLES nt02_lock_test WRITE;";
            await lockCmd.ExecuteNonQueryAsync();

            var unlockTask = Task.Run(async () =>
            {
                await Task.Delay(2200);
                await using var unlockCmd = locker.CreateCommand();
                unlockCmd.CommandText = "UNLOCK TABLES;";
                await unlockCmd.ExecuteNonQueryAsync();
            });

            await eval.Evaluate(TestHelpers.Parse("""
                EXECUTE my INTO #ok OPTION (TIMEOUT_SECONDS = 10) BEGIN
                    INSERT INTO nt02_lock_test VALUES (2);
                    SELECT 42 AS ok;
                END;
                """));

            await unlockTask;
        }

        Assert.Equal(42m, Convert.ToDecimal(eval.LastResult!.Rows[0][0]));
    }
}
