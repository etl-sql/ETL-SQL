using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core.Parser;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Integration;

/// <summary>A server whose commit message <see cref="CommitCuttingProxy"/> can recognize.</summary>
public interface ICommitTarget
{
    int Port { get; }
    bool IsCommit(byte[] data, int count);
}

/// <summary>Rows ('1','x'), ('2','x')… one per batch, then a failure, a last value, or a wait until cancelled.</summary>
internal sealed class ScriptedSource(int rows, bool fail, string? lastValue = null, string lastKey = "99") : IDataSource
{
    public const string Failure = "the scripted source failed";
    public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public string Path => "";
    public Dictionary<string, string>? Options => null;
    public string ConnectorType => "SCRIPTED";

    public static DataTable Batch(string a, string b)
    {
        var table = new DataTable();
        table.SetColumns(["a", "b"]);
        table.Rows.Add(new Row(table.Schema, [a, b]));
        return table;
    }

    public IAsyncEnumerable<DataTable> ReadBatches(int batchSize = 10000) => ReadBatches(batchSize, CancellationToken.None);

    public async IAsyncEnumerable<DataTable> ReadBatches(int batchSize, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        for (var i = 1; i <= rows; i++) yield return Batch($"{i}", "x");
        if (fail) throw new InvalidOperationException(Failure);
        if (lastValue != null)
        {
            yield return Batch(lastKey, lastValue);
            yield break;
        }
        Waiting.TrySetResult();
        await new TaskCompletionSource().Task.WaitAsync(cancellationToken);
    }

    public Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append = false) => throw new NotSupportedException();
    public Task<IEnumerable<string>> GetColumnsAsync() => Task.FromResult<IEnumerable<string>>(["a", "b"]);
    public object? Snapshot() => null;
    public void Restore(object? snapshot) { }
    public IDataSource WithTable(string tableName) => this;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>A table that another session changes once, right after a statement has read it and before it writes.</summary>
internal sealed class ChangedAfterRead(IDataSource table, Func<Task> change) : ICheckedReplacement, IRowChanges
{
    private bool _changed;
    public string Path => table.Path;
    public Dictionary<string, string>? Options => table.Options;
    public string ConnectorType => table.ConnectorType;
    public WriteContract Writes => table.Writes;

    public IAsyncEnumerable<DataTable> ReadBatches(int batchSize = 10000) => ReadBatches(batchSize, CancellationToken.None);

    public async IAsyncEnumerable<DataTable> ReadBatches(int batchSize, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var batch in table.ReadBatches(batchSize, cancellationToken)) yield return batch;
        if (_changed) yield break;
        _changed = true;
        await change();
    }

    public Task<bool> CanChangeByRowAsync(CancellationToken cancellationToken) => ((IRowChanges)table).CanChangeByRowAsync(cancellationToken);
    public Task<IReadOnlyList<string>> GetColumnsForChangeAsync(CancellationToken cancellationToken) => ((IRowChanges)table).GetColumnsForChangeAsync(cancellationToken);
    public async IAsyncEnumerable<KeyedBatch> ReadForChangeAsync(IReadOnlyList<string> columns, int batchSize, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var batch in ((IRowChanges)table).ReadForChangeAsync(columns, batchSize, cancellationToken)) yield return batch;
        if (_changed) yield break;
        _changed = true;
        await change();
    }

    public Task<WriteResult> ApplyAsync(IAsyncEnumerable<RowChange> changes, CancellationToken cancellationToken) =>
        ((IRowChanges)table).ApplyAsync(changes, cancellationToken);
    public Task<WriteResult> ReplaceAsync(IAsyncEnumerable<DataTable> batches, CurrentRowsCheck check, CancellationToken cancellationToken) =>
        ((ICheckedReplacement)table).ReplaceAsync(batches, check, cancellationToken);
    public Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append = false) => table.WriteBatches(batches, append);
    public Task<WriteResult> WriteAsync(IAsyncEnumerable<DataTable> batches, bool append, CancellationToken cancellationToken) =>
        table.WriteAsync(batches, append, cancellationToken);
    public Task<IReadOnlyList<WriteNotice>> CheckAsync(WritePlan plan, CancellationToken cancellationToken) => table.CheckAsync(plan, cancellationToken);
    public Task<IEnumerable<string>> GetColumnsAsync() => table.GetColumnsAsync();
    public object? Snapshot() => null;
    public void Restore(object? snapshot) { }
    public IDataSource WithTable(string tableName) => new ChangedAfterRead(table.WithTable(tableName), change);
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>UPDATE, DELETE and MERGE rewrite the whole table when the engine computes them (#260), and TRANSFORM always does (#587).</summary>
internal static class RewriteTest
{
    public static async Task KeepsTheOtherSessionsChangeAsync(
        string target, Func<IDataSource> database, Func<Task> seed, Func<Task<string>> rows, string insert9, string update8, string delete8, Func<string, Task> other)
    {
        foreach (var (statement, result) in new[]
        {
            ($"UPDATE {target} SET b = 'new' WHERE a = '7';", "7:new,8:keep"),
            ($"DELETE FROM {target} WHERE a = '7';", "8:keep"),
            ($"MERGE INTO {target} AS t USING scripted AS s ON t.a = s.a WHEN MATCHED THEN UPDATE SET b = 'new';", "7:new,8:keep"),
            ($"TRANSFORM {target} USING DEDUPLICATE (KEY_COLS = 'a');", "7:keep,8:keep")
        })
        {
            foreach (var (change, expected) in new[]
            {
                (insert9, "7:keep,8:keep,9:other"), (update8, "7:keep,8:other"), (delete8, "7:keep"), ("", result)
            })
            {
                await seed();
                var ev = ReplaceTestRun.Evaluator(new ScriptedSource(0, fail: false, lastValue: "x", lastKey: "7"));
                ev.Connections["db"] = new ChangedAfterRead(database(), () => change.Length == 0 ? Task.CompletedTask : other(change));
                var error = await ReplaceTestRun.RunAsync(ev, statement);
                if (change.Length == 0) Assert.Null(error);
                else Assert.Contains("DESTINATION_CHANGED", $"{error}");
                Assert.True(expected == await rows(), $"{statement} / {change}: expected {expected}, found {await rows()}");
            }
        }
    }
}

/// <summary>UPDATE, DELETE and MERGE change only the matching rows (#342), so only a change to one of those stops them.</summary>
internal static class RowChangeTest
{
    public static async Task StopsOnlyForItsOwnRowsAsync(
        string target, Func<IDataSource> database, Func<Task> seed, Func<Task<string>> rows, Func<string, Task> other)
    {
        foreach (var (statement, key, own) in new[]
        {
            ("UPDATE {0} SET b = 'new' WHERE a = '{1}';", "7", "7:new"),
            ("DELETE FROM {0} WHERE a = '{1}';", "7", ""),
            ("MERGE INTO {0} AS t USING scripted AS s ON t.a = s.a WHEN MATCHED THEN UPDATE SET b = 'new';", "7", "7:new"),
            ("UPDATE {0} SET b = 'new' WHERE a = '{1}';", "8", ""),
            ("DELETE FROM {0} WHERE a = '{1}';", "8", ""),
            ("MERGE INTO {0} AS t USING scripted AS s ON t.a = s.a WHEN MATCHED THEN UPDATE SET b = 'new';", "8", "")
        })
        {
            foreach (var (change, others) in new[] { ("insert", "8:keep,9:other"), ("update", "8:other"), ("delete", "") })
            {
                await seed();
                var ev = ReplaceTestRun.Evaluator(new ScriptedSource(0, fail: false, lastValue: "x", lastKey: key));
                ev.Connections["db"] = new ChangedAfterRead(database(), () => other(change));
                var error = await ReplaceTestRun.RunAsync(ev, string.Format(statement, target, key));

                var conflict = key == "8" && change != "insert"; // the other session changes row 8
                if (conflict) Assert.Contains("DESTINATION_CHANGED", $"{error}");
                else Assert.Null(error);
                var expected = (key, change) switch
                {
                    ("7", _) => string.Join(",", new[] { own, others }.Where(part => part.Length > 0)),
                    (_, "insert") => statement.StartsWith("DELETE") ? "7:keep,9:other" : "7:keep,8:new,9:other",
                    _ => string.Join(",", new[] { "7:keep", others }.Where(part => part.Length > 0))
                };
                Assert.True(expected == await rows(), $"{statement} {key} / {change}: expected {expected}, found {await rows()}");
            }
        }
    }
}

/// <summary>
/// Updates the row that has <c>value</c> in a column, and deletes the one with b = 'delete', through the connector itself
/// (#635), so that no database can run the statement instead.
/// </summary>
internal static class RowKeyTest
{
    public static async Task ChangesItsRowsAsync(IDataSource table, string value)
    {
        var rows = (IRowChanges)table;
        var columns = await rows.GetColumnsForChangeAsync(CancellationToken.None);
        var read = new List<(RowKey Key, List<object?> Values)>();
        await foreach (var batch in rows.ReadForChangeAsync(columns, 1, CancellationToken.None))
            for (var i = 0; i < batch.Rows.Rows.Count; i++) read.Add((batch.Keys[i], [.. columns.Select(column => batch.Rows.Rows[i][column])]));
        var name = columns.Single(column => column.Equals("b", StringComparison.OrdinalIgnoreCase));
        var changes = read.Where(row => row.Values.Contains("delete")).Select(row => new RowChange(RowChangeKind.Delete, row.Key, new Dictionary<string, object?>()))
            .Append(new RowChange(RowChangeKind.Update, read.Single(row => row.Values.Contains(value)).Key, new Dictionary<string, object?> { [name] = "new" })).ToList();
        Assert.Equal(new WriteResult(changes.Count), await rows.ApplyAsync(changes.ToAsyncEnumerable(), CancellationToken.None));
    }
}

/// <summary>Forwards a database connection and cuts it at the commit, before or after the server receives it.</summary>
internal sealed class CommitCuttingProxy : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _accepting;
    private int _commits;

    public CommitCuttingProxy(ICommitTarget server, bool forwardCommit)
    {
        _listener.Start();
        _accepting = AcceptAsync(server, forwardCommit);
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public int Commits => Volatile.Read(ref _commits);

    private async Task AcceptAsync(ICommitTarget server, bool forwardCommit)
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_stop.Token); }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { return; }
            _ = ServeAsync(client, server, forwardCommit);
        }
    }

    private async Task ServeAsync(TcpClient client, ICommitTarget server, bool forwardCommit)
    {
        using var toClient = client;
        using var toServer = new TcpClient();
        await toServer.ConnectAsync(IPAddress.Loopback, server.Port, _stop.Token);
        var committing = false;

        async Task Pump(NetworkStream from, NetworkStream to, bool fromClient)
        {
            var buffer = new byte[64 * 1024];
            int read;
            while ((read = await from.ReadAsync(buffer, _stop.Token)) > 0)
            {
                if (fromClient && server.IsCommit(buffer, read))
                {
                    Interlocked.Increment(ref _commits);
                    Volatile.Write(ref committing, true);
                    if (forwardCommit) await to.WriteAsync(buffer.AsMemory(0, read), _stop.Token);
                    else return;
                    continue;
                }
                if (!fromClient && Volatile.Read(ref committing)) return; // the server's answer never arrives
                await to.WriteAsync(buffer.AsMemory(0, read), _stop.Token);
            }
        }

        try { await await Task.WhenAny(Pump(client.GetStream(), toServer.GetStream(), true), Pump(toServer.GetStream(), client.GetStream(), false)); }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or SocketException) { return; }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        await _accepting;
        _stop.Dispose();
    }
}

internal static class ReplaceTestRun
{
    public static Evaluator Evaluator(ScriptedSource? source)
    {
        var provider = DependencyInjectionSetup.BuildServiceProvider();
        provider.GetRequiredService<ILogger>().SuppressConsole = true;
        var ev = provider.GetRequiredService<Evaluator>();
        ev.BatchSize = 1;
        if (source != null) ev.Connections["scripted"] = source;
        return ev;
    }

    /// <summary>Runs a script and returns its error. A replacement that waits for its own lock fails instead of hanging.</summary>
    public static async Task<Exception?> RunAsync(Evaluator evaluator, string sql, CancellationToken cancellationToken = default)
    {
        await using var ev = evaluator;
        var script = new Parser(new Lexer(sql).Tokenize(), sql).Parse();
        return await Record.ExceptionAsync(() => ev.Evaluate(script, cancellationToken).WaitAsync(TimeSpan.FromMinutes(1)));
    }
}
