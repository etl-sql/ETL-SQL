using System;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Governance.WorkerProtocol;
using Xunit;

namespace ETL_SQL.Tests.Security;

/// <summary>The private pipe behind the service channel. Each end checks which process holds the other.</summary>
public sealed class WorkerServicePipeTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);
    private static int NotThisProcess => Environment.ProcessId + 4;

    [Fact]
    public async Task TheExpectedProcessConnectsAndBothEndsTalk()
    {
        await using var listener = WorkerServiceListener.Create();
        var accepting = listener.AcceptAsync(Environment.ProcessId, CancellationToken.None);
        await using var worker = await WorkerServicePipe.ConnectAsync(listener.Address, Wait);
        await using var parent = await accepting.WaitAsync(Wait);

        await WorkerFrameCodec.WriteAsync(worker, new byte[] { 1, 2 }, 16);
        Assert.Equal(new byte[] { 1, 2 }, (await WorkerFrameCodec.ReadAsync(parent, 16, Wait)).Body);
        await WorkerFrameCodec.WriteAsync(parent, new byte[] { 3 }, 16);
        Assert.Equal(new byte[] { 3 }, (await WorkerFrameCodec.ReadAsync(worker, 16, Wait)).Body);
    }

    [Fact]
    public async Task AnotherProcessIsDisconnectedAndNeverServed()
    {
        await using var listener = WorkerServiceListener.Create();
        using var stop = new CancellationTokenSource();
        var accepting = listener.AcceptAsync(NotThisProcess, stop.Token);
        // A plain client: the worker's own would already refuse a pipe that closes on it.
        await using var intruder = new NamedPipeClientStream(".", listener.Address[(listener.Address.IndexOf(':') + 1)..],
            PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await intruder.ConnectAsync((int)Wait.TotalMilliseconds);

        Assert.True((await WorkerFrameCodec.ReadAsync(intruder, 16, Wait)).Status
            is WorkerFrameReadStatus.EndOfStream or WorkerFrameReadStatus.Truncated);
        Assert.False(accepting.IsCompleted);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => accepting);
    }

    [Fact]
    public async Task AWorkerRefusesAPipeHeldByAnotherProcess()
    {
        await using var listener = WorkerServiceListener.Create();
        var name = listener.Address[(listener.Address.IndexOf(':') + 1)..];
        await Assert.ThrowsAsync<WorkerServiceChannelException>(() => WorkerServicePipe.ConnectAsync($"{NotThisProcess}:{name}", Wait));
    }

    [Theory]
    [InlineData("")]
    [InlineData("no-process")]
    [InlineData("12:")]
    [InlineData("x:etlsql-svc-0123456789abcdef0123456789abcdef")]
    [InlineData("12:../../other")]
    [InlineData("12:docker_engine")]
    public async Task AMalformedAddressIsRefused(string address) =>
        await Assert.ThrowsAsync<WorkerServiceChannelException>(() => WorkerServicePipe.ConnectAsync(address, Wait));

    [Fact]
    public async Task ConnectingToNothingFailsInTime() =>
        await Assert.ThrowsAsync<WorkerServiceChannelException>(() =>
            WorkerServicePipe.ConnectAsync($"{Environment.ProcessId}:etlsql-svc-{Guid.NewGuid():N}", TimeSpan.FromMilliseconds(200)));

    [Fact]
    public void EveryListenerHasItsOwnName()
    {
        using var first = WorkerServiceListener.Create();
        using var second = WorkerServiceListener.Create();
        Assert.NotEqual(first.Address, second.Address);
    }
}
