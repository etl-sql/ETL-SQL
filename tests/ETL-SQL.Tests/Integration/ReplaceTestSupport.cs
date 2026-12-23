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
