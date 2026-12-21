using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core.Parser;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>
/// GitHub #257: a run cancelled inside BEGIN TRANSACTION left the database transaction open, because
/// the end-of-run rollback was handed the run's own, already cancelled, token and gave up before
/// touching a connection. These tests use recording transactional connections that behave like the
/// real connectors: each implements only the token-less RollbackAsync, so the interface's token
/// overload refuses a cancelled token, as PostgreSQL's does.
///
/// <para>The contract under test: when the outermost run ends (normally, by error or by
/// cancellation) with transactions open, every enlisted connection is rolled back, engine state
/// (temp tables, variables) returns to its value at BEGIN TRANSACTION, and @@TRANCOUNT is 0. A nested
/// run (EXEC, RUN SCRIPT) does not end its caller's transaction.</para>
/// </summary>
public sealed class TransactionCancellationRecoveryTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "etlsql-gh257-" + Guid.NewGuid().ToString("N"));

    public TransactionCancellationRecoveryTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    private static Script Parse(string sql) => new Parser(new Lexer(sql).Tokenize(), sql).Parse();

    private static Evaluator NewEvaluator(out List<string> messages)
    {
        var provider = DependencyInjectionSetup.BuildServiceProvider();
        var logger = provider.GetRequiredService<ILogger>();
        logger.SuppressConsole = true;
        var captured = new List<string>();
        logger.OnMessage += (message, _, _) => { lock (captured) captured.Add(message); };
        messages = captured;
        return provider.GetRequiredService<Evaluator>();
    }

    private static async Task<Exception?> RunCancelled(Evaluator ev, string sql)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        return await Record.ExceptionAsync(() => ev.Evaluate(Parse(sql), cts.Token));
    }

    private const string CancelledTransaction = """
        BEGIN TRY
          BEGIN TRANSACTION;
          INSERT INTO #t VALUES (2);
          INSERT INTO a.t SELECT 2 AS x;
          INSERT INTO b.t SELECT 2 AS x;
          SET @v = 'changed';
          WAITFOR DELAY '00:00:30';
          COMMIT;
        END TRY
        BEGIN CATCH
          ROLLBACK;
          THROW;
        END CATCH;
        """;

    [Fact]
    public async Task Cancellation_RollsBackEveryConnection_RestoresEngineState_AndClearsTranCount()
    {
        var ev = NewEvaluator(out _);
        var first = new RecordingTransactionalSource("first");
        var second = new RecordingTransactionalSource("second");
        ev.Connections["a"] = first;
        ev.Connections["b"] = second;
        await ev.Evaluate(Parse("CREATE TABLE #t (x INT);\nINSERT INTO #t VALUES (1);\nDECLARE @v VARCHAR(20) = 'original';"));

        var error = await RunCancelled(ev, CancelledTransaction);

        Assert.IsAssignableFrom<OperationCanceledException>(error);
        Assert.Equal(0, ev.TranCount);
        Assert.Equal((1, 1, 0), (first.Begins, first.Rollbacks, first.Commits));
        Assert.Equal((1, 1, 0), (second.Begins, second.Rollbacks, second.Commits));

        await ev.Evaluate(Parse("SELECT x FROM #t;"));
        Assert.Equal(new[] { 1m }, ev.LastResult!.Rows.Select(r => Convert.ToDecimal(r["x"])).ToArray());
        Assert.Equal("original", ev.GetVariable("@v"));
    }

    [Fact]
    public async Task Cancellation_OneConnectionFailingToRollBack_DoesNotStopTheOthers()
    {
        var ev = NewEvaluator(out var messages);
        var failing = new RecordingTransactionalSource("failing") { FailRollback = true };
        var healthy = new RecordingTransactionalSource("healthy");
        ev.Connections["a"] = failing;
        ev.Connections["b"] = healthy;
        await ev.Evaluate(Parse("CREATE TABLE #t (x INT);\nDECLARE @v VARCHAR(20) = 'original';"));

        var error = await RunCancelled(ev, CancelledTransaction);

        // The cancellation is what the caller sees; the rollback failure is reported, not swallowed.
        Assert.IsAssignableFrom<OperationCanceledException>(error);
        Assert.Equal(0, ev.TranCount);
        Assert.Equal(1, failing.Rollbacks);
        Assert.Equal(1, healthy.Rollbacks);
        Assert.Contains(messages, m => m.Contains("failing", StringComparison.Ordinal) && m.Contains("roll", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AfterCancellation_TheSameEvaluatorRunsAndCommitsANewTransaction()
    {
        // A long-running host (REPL, Studio, worker) keeps its evaluator after a cancelled run.
        var ev = NewEvaluator(out _);
        var db = new RecordingTransactionalSource("db");
        ev.Connections["a"] = db;
        ev.Connections["b"] = new RecordingTransactionalSource("other");
        await ev.Evaluate(Parse("CREATE TABLE #t (x INT);\nDECLARE @v VARCHAR(20) = 'original';"));
        await RunCancelled(ev, CancelledTransaction);

        await ev.Evaluate(Parse("BEGIN TRANSACTION;\nINSERT INTO #t VALUES (3);\nINSERT INTO a.t SELECT 3 AS x;\nCOMMIT;"));

        Assert.Equal(0, ev.TranCount);
        Assert.Equal((2, 1, 1), (db.Begins, db.Rollbacks, db.Commits));
    }

    [Fact]
    public async Task ARunEndingWithAnOpenTransaction_IsStillRolledBack()
    {
        var ev = NewEvaluator(out _);
        var db = new RecordingTransactionalSource("db");
        ev.Connections["a"] = db;
        ev.Connections["b"] = new RecordingTransactionalSource("other");

        await ev.Evaluate(Parse("BEGIN TRANSACTION;\nINSERT INTO a.t SELECT 1 AS x;"));

        Assert.Equal(0, ev.TranCount);
        Assert.Equal((1, 1, 0), (db.Begins, db.Rollbacks, db.Commits));
    }

    [Theory]
    [InlineData("exec")]
    [InlineData("run")]
    public async Task ANestedRun_DoesNotEndItsCallersTransaction(string route)
    {
        var ev = NewEvaluator(out _);
        var db = new RecordingTransactionalSource("db");
        ev.Connections["a"] = db;
        ev.Connections["b"] = new RecordingTransactionalSource("other");
        var child = Path.Combine(_directory, "child.sql").Replace('\\', '/');
        await File.WriteAllTextAsync(child, "PRINT 'child';");
        var nested = route == "exec" ? "EXEC ('PRINT ''child'';');" : $"RUN SCRIPT '{child}';";

        await ev.Evaluate(Parse($"""
            BEGIN TRANSACTION;
            INSERT INTO a.t SELECT 1 AS x;
            {nested}
            DECLARE @depth INT = @@TRANCOUNT;
            COMMIT;
            """));

        Assert.Equal(1, Convert.ToInt32(ev.GetVariable("@depth")));
        Assert.Equal((1, 0, 1), (db.Begins, db.Rollbacks, db.Commits));
    }

    [Fact]
    public async Task CancellationInsideANestedRun_RollsBackTheCallersTransactionOnce()
    {
        var ev = NewEvaluator(out _);
        var db = new RecordingTransactionalSource("db");
        ev.Connections["a"] = db;
        ev.Connections["b"] = new RecordingTransactionalSource("other");
        await ev.Evaluate(Parse("CREATE TABLE #t (x INT);"));

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var error = await RunCancelled(ev, "BEGIN TRANSACTION;\nINSERT INTO #t VALUES (1);\nINSERT INTO a.t SELECT 1 AS x;\nEXEC ('WAITFOR DELAY ''00:02:00'';');\nCOMMIT;");

        // The nested run keeps the caller's token, so cancelling stops the WAITFOR inside the EXEC.
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(60), $"the cancelled run took {clock.Elapsed}"); // flaky-time-bound-ok: cancelling at 300 ms ends the run in well under a second; an uncancelled nested WAITFOR runs the full 120 s
        Assert.IsAssignableFrom<OperationCanceledException>(error);
        Assert.Equal(0, ev.TranCount);
        Assert.Equal((1, 1, 0), (db.Begins, db.Rollbacks, db.Commits));
        await ev.Evaluate(Parse("SELECT COUNT(*) AS n FROM #t;"));
        Assert.Equal(0m, Convert.ToDecimal(ev.LastResult!.Rows[0]["n"]));
    }

    [Fact]
    public async Task ACallerOwnedTransaction_SurvivesCancellation_AndTheHostCanRollItBack()
    {
        // AutoRollbackOnFinish OFF: the host owns transactions across runs. A cancelled run leaves the
        // transaction to the host, and the host's rollback must still work with the run cancelled.
        var ev = NewEvaluator(out _);
        ev.AutoRollbackOnFinish = false;
        var db = new RecordingTransactionalSource("db");
        ev.Connections["a"] = db;
        ev.Connections["b"] = new RecordingTransactionalSource("other");
        await ev.Evaluate(Parse("CREATE TABLE #t (x INT);\nDECLARE @v VARCHAR(20) = 'original';"));

        var error = await RunCancelled(ev, CancelledTransaction);

        Assert.IsAssignableFrom<OperationCanceledException>(error);
        Assert.Equal(1, ev.TranCount);
        Assert.Equal((1, 0, 0), (db.Begins, db.Rollbacks, db.Commits));

        await ev.RollbackAllTransactions();

        Assert.Equal(0, ev.TranCount);
        Assert.Equal((1, 1, 0), (db.Begins, db.Rollbacks, db.Commits));
        Assert.Equal("original", ev.GetVariable("@v"));
    }

    [Fact]
    public async Task ACallerOwnedTransaction_IsRolledBackBySessionResetAfterCancellation()
    {
        var ev = NewEvaluator(out _);
        ev.AutoRollbackOnFinish = false;
        var db = new RecordingTransactionalSource("db");
        ev.Connections["a"] = db;
        ev.Connections["b"] = new RecordingTransactionalSource("other");
        await ev.Evaluate(Parse("CREATE TABLE #t (x INT);\nDECLARE @v VARCHAR(20) = 'original';"));
        await RunCancelled(ev, CancelledTransaction);

        await ev.ResetSessionAsync();

        Assert.Equal(0, ev.TranCount);
        Assert.Equal(1, db.Rollbacks);
    }

    [Fact]
    public async Task AnExplicitRollback_ReachesEveryConnection_AndReportsTheOneThatFailed()
    {
        var ev = NewEvaluator(out _);
        var failing = new RecordingTransactionalSource("failing") { FailRollback = true };
        var healthy = new RecordingTransactionalSource("healthy");
        ev.Connections["a"] = failing;
        ev.Connections["b"] = healthy;
        await ev.Evaluate(Parse("DECLARE @v VARCHAR(20) = 'original';"));

        var error = await Record.ExceptionAsync(() => ev.Evaluate(Parse(
            "BEGIN TRANSACTION;\nINSERT INTO a.t SELECT 1 AS x;\nINSERT INTO b.t SELECT 1 AS x;\nSET @v = 'changed';\nROLLBACK;")));

        Assert.NotNull(error);
        Assert.Contains("'a'", error!.Message, StringComparison.Ordinal);
        Assert.Equal(0, ev.TranCount);
        Assert.Equal((1, 1), (failing.Rollbacks, healthy.Rollbacks));
        Assert.Equal("original", ev.GetVariable("@v"));
    }
    /// <summary>
    /// A transactional connection that records its calls. Like PostgresDataSource, it implements only
    /// the token-less methods, so the interface's token overloads refuse a cancelled token.
    /// </summary>
    private sealed class RecordingTransactionalSource(string name) : ITransactionalDataSource
    {
        private int _begins, _commits, _rollbacks;
        private bool _open;

        public int Begins => _begins;
        public int Commits => _commits;
        public int Rollbacks => _rollbacks;
        public bool FailRollback { get; init; }

        public string Path => name;
        public Dictionary<string, string>? Options => null;
        public string ConnectorType => "RECORDING_TEST";

        public Task BeginTransactionAsync()
        {
            Interlocked.Increment(ref _begins);
            _open = true;
            return Task.CompletedTask;
        }

        public Task CommitAsync()
        {
            if (!_open) return Task.CompletedTask;
            Interlocked.Increment(ref _commits);
            _open = false;
            return Task.CompletedTask;
        }

        public Task RollbackAsync()
        {
            if (!_open) return Task.CompletedTask;
            Interlocked.Increment(ref _rollbacks);
            _open = false;
            return FailRollback
                ? Task.FromException(new InvalidOperationException($"{name}: the server closed the connection during rollback."))
                : Task.CompletedTask;
        }

        public async IAsyncEnumerable<DataTable> ReadBatches(int batchSize = 10000)
        {
            await Task.CompletedTask;
            yield break;
        }

        public Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append = false) => Task.CompletedTask;
        public Task<IEnumerable<string>> GetColumnsAsync() => Task.FromResult<IEnumerable<string>>(["x"]);
        public object? Snapshot() => null;
        public void Restore(object? snapshot) { }
        public IDataSource WithTable(string tableName) => this;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
