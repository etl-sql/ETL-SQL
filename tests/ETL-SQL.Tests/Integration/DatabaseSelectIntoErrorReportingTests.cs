using System.Runtime.CompilerServices;
using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core.Parser;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Testcontainers.MsSql;
using Testcontainers.PostgreSql;
using Xunit;

namespace ETL_SQL.Tests.Integration;

/// <summary>
/// GitHub #258: SELECT INTO a database table, outside a transaction, whose source fails part way or
/// whose run is cancelled, reported ObjectDisposedException instead of the source's error or the
/// cancellation. The sources here fail or wait in the middle of the write, so the timing does not
/// depend on how fast the database accepts rows.
/// </summary>
[Trait("Category", "Integration")]
public sealed class DatabaseSelectIntoErrorReportingTests
{
    [Fact]
    public async Task Postgres_ReportsTheSourceErrorAndTheCancellation()
    {
        await using var container = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await container.StartAsync();
        var cs = container.GetConnectionString();
        await Check($"POSTGRES('{cs}')", cs, sql => new NpgsqlConnection(sql));
        NpgsqlConnection.ClearAllPools();
    }

    [Fact]
    public async Task SqlServer_ReportsTheSourceErrorAndTheCancellation()
    {
        await using var container = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();
        await container.StartAsync();
        var cs = container.GetConnectionString();
        await Check($"MSSQL('{cs}')", cs, sql => new SqlConnection(sql));
        SqlConnection.ClearAllPools();
    }

    private static async Task Check(string connector, string cs, Func<string, System.Data.Common.DbConnection> open)
    {
        await using (var connection = open(cs))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE d (a VARCHAR(20), b VARCHAR(20))";
            await command.ExecuteNonQueryAsync();
        }

        // The source fails after three rows: the caller sees the source's own error.
        var failing = await Run(connector, new ScriptedSource(failAfter: 3), cancelWhenWaiting: false);
        Assert.IsNotType<ObjectDisposedException>(failing);
        Assert.Contains(ScriptedSource.FailureMessage, Flatten(failing), StringComparison.Ordinal);

        // The run is cancelled after three rows were written, while the source waits for more: the caller
        // sees the cancellation.
        var waiting = new ScriptedSource(failAfter: null);
        var cancelled = await Run(connector, waiting, cancelWhenWaiting: true);
        Assert.IsAssignableFrom<OperationCanceledException>(cancelled);
    }

    private static string Flatten(Exception? error)
    {
        var parts = new List<string>();
        for (var e = error; e != null; e = e.InnerException) parts.Add($"{e.GetType().Name}: {e.Message}");
        return string.Join(" <- ", parts);
    }

    private static async Task<Exception?> Run(string connector, ScriptedSource source, bool cancelWhenWaiting)
    {
        var provider = DependencyInjectionSetup.BuildServiceProvider();
        provider.GetRequiredService<ILogger>().SuppressConsole = true;
        var ev = provider.GetRequiredService<Evaluator>();
        ev.BatchSize = 1;
        await ev.Evaluate(Parse($"CREATE CONNECTION db AS {connector};"));
        ev.Connections["src"] = source;

        using var cts = new CancellationTokenSource();
        var run = Record.ExceptionAsync(() => ev.Evaluate(Parse("SELECT a, b INTO db.d FROM src;"), cts.Token));
        if (cancelWhenWaiting)
        {
            await source.Waiting.Task.WaitAsync(TimeSpan.FromMinutes(1));
            await cts.CancelAsync();
        }
        return await run;
    }

    private static Script Parse(string sql) => new Parser(new Lexer(sql).Tokenize(), sql).Parse();

    /// <summary>
    /// Yields three one-row batches, then throws (<c>failAfter</c> = 3) or signals <see cref="Waiting"/> and
    /// waits for the next row until the run is cancelled.
    /// </summary>
    private sealed class ScriptedSource(int? failAfter) : IDataSource
    {
        public const string FailureMessage = "scripted source failure after three rows";

        public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string Path => "scripted";
        public Dictionary<string, string>? Options => null;
        public string ConnectorType => "SCRIPTED_TEST";

        public IAsyncEnumerable<DataTable> ReadBatches(int batchSize = 10000) => ReadBatches(batchSize, CancellationToken.None);

        public async IAsyncEnumerable<DataTable> ReadBatches(int batchSize, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            for (var i = 0; ; i++)
            {
                if (failAfter is { } limit && i == limit) throw new InvalidOperationException(FailureMessage);
                if (failAfter is null && i == 3)
                {
                    Waiting.TrySetResult();
                    await new TaskCompletionSource().Task.WaitAsync(cancellationToken);
                }
                var table = new DataTable();
                table.SetColumns(new[] { "a", "b" });
                await table.AddRowAsync(new Row { ["a"] = i.ToString(System.Globalization.CultureInfo.InvariantCulture), ["b"] = "new" });
                yield return table;
            }
        }

        public Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append = false) => throw new NotSupportedException();
        public Task<IEnumerable<string>> GetColumnsAsync() => Task.FromResult<IEnumerable<string>>(["a", "b"]);
        public object? Snapshot() => null;
        public void Restore(object? snapshot) { }
        public IDataSource WithTable(string tableName) => this;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
