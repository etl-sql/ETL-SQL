using System.Runtime.CompilerServices;
using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core.Parser;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>
/// Cancelling a run stops an <c>EXECUTE conn BEGIN ... END</c> block. The handler used to call
/// <c>ExecuteRawSql</c> without the run's token, so only connectors that fall back to their own
/// execution context's token could stop.
/// </summary>
public sealed class NativeBlockCancellationTests
{
    private static Script Parse(string sql) => new Parser(new Lexer(sql).Tokenize(), sql).Parse();

    private static Evaluator NewEvaluator(out IServiceProvider provider)
    {
        provider = DependencyInjectionSetup.BuildServiceProvider();
        provider.GetRequiredService<ILogger>().SuppressConsole = true;
        return provider.GetRequiredService<Evaluator>();
    }

    [Fact]
    public async Task CancellingTheRun_StopsABlock_OnAConnectorThatOnlyHonorsTheTokenItIsGiven()
    {
        var evaluator = NewEvaluator(out var provider);
        await using var lifetime = provider as IAsyncDisposable;
        var source = new EndlessRowsSource();
        evaluator.Connections["db"] = source;

        using var cts = new CancellationTokenSource();
        source.FirstBatchSent = () => cts.Cancel();

        var run = evaluator.Evaluate(Parse("EXECUTE db INTO #rows\nBEGIN\n    SELECT n FROM endless;\nEND"), cts.Token);

        // The evaluator also stops between statements, so the run ends cancelled either way. Without
        // the token the block itself ran to the end first: all 100 batches.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.Equal(1, source.BatchesSent);
    }

    [Fact]
    public async Task CancellingTheRun_StopsASqliteBlock()
    {
        var directory = Path.Combine(Path.GetTempPath(), "etlsql-cancel-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var evaluator = NewEvaluator(out var provider);
            await using var lifetime = provider as IAsyncDisposable;
            var dir = directory.Replace('\\', '/');
            await evaluator.Evaluate(Parse($"CREATE CONNECTION db AS SQLITE(DATABASE = '{dir}/c.db');"));

            // Five million rows take seconds to stream and buffer; the run is cancelled long before.
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
            var run = evaluator.Evaluate(Parse(
                "EXECUTE db INTO #rows\nBEGIN\n" +
                "    WITH RECURSIVE c(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM c WHERE n < 5000000)\n" +
                "    SELECT n FROM c;\nEND"), cts.Token);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>
    /// A connector with no execution context of its own: it stops only when the token passed to
    /// <c>ExecuteRawSql</c> is cancelled, and otherwise sends all of its batches.
    /// </summary>
    private sealed class EndlessRowsSource : IDatabaseSource
    {
        public Action? FirstBatchSent { get; set; }
        public int BatchesSent { get; private set; }

        public string ConnectionString => "endless";
        public string Path => "endless";
        public string Dialect => "SQLITE";
        public ETL_SQL.Core.Dialects.SqlDialect SqlDialect => TestDialects.Of(Dialect);
        public bool SupportsSqlPushdown => true;
        public Dictionary<string, string>? Options => null;
        public string ConnectorType => "ENDLESS";

        public IAsyncEnumerable<DataTable> ExecuteRawSql(string sql, IEnumerable<object?>? parameters = null) =>
            ExecuteRawSql(sql, parameters, CancellationToken.None);

        public async IAsyncEnumerable<DataTable> ExecuteRawSql(
            string sql, IEnumerable<object?>? parameters, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            for (int batchNumber = 0; batchNumber < 100; batchNumber++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var batch = new DataTable { ResultSetIndex = 0 };
                batch.SetColumns(["n"]);
                var row = batch.NewRow();
                row[0] = batchNumber;
                await batch.AddRowAsync(row);
                yield return batch;
                BatchesSent++;
                if (batchNumber == 0) FirstBatchSent?.Invoke();
                await Task.Yield();
            }
        }

        public async IAsyncEnumerable<DataTable> ReadBatches(int batchSize = 10000) { await Task.CompletedTask; yield break; }
        public Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append = false) => Task.CompletedTask;
        public Task<string> GetVersionAsync() => Task.FromResult("1");
        public HashSet<string> GetSupportedFunctions() => [];
        public Task<IEnumerable<string>> GetTablesAsync() => Task.FromResult(Enumerable.Empty<string>());
        public Task<IEnumerable<string>> GetViewsAsync() => Task.FromResult(Enumerable.Empty<string>());
        public Task<IEnumerable<string>> GetColumnsAsync(string tableName) => Task.FromResult(Enumerable.Empty<string>());
        public Task<IEnumerable<string>> GetColumnsAsync() => Task.FromResult(Enumerable.Empty<string>());
        public object? Snapshot() => null;
        public void Restore(object? snapshot) { }
        public IDataSource WithTable(string tableName) => this;
        public Task TruncateAsync() => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
