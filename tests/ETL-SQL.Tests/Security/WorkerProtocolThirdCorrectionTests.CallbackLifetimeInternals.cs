using System;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Orchestrator.Execution.WorkerProtocol;
using Xunit;

namespace ETL_SQL.Tests.Security;

/// <summary>
/// Fourth AT correction, internal half: the two obligations of one gate invocation,
/// driven directly so their orderings and races are exercised without a worker process.
/// </summary>
public sealed partial class WorkerProtocolThirdCorrectionTests
{
    /// <summary>Items 2, 10: neither obligation alone frees the slot or disposes the source, in either order, and repeats count once.</summary>
    [Fact]
    public async Task ATC5B_OneObligationAloneNeverFreesTheSlot()
    {
        var capacity = new WorkerGateCapacity(1);
        foreach (var underlyingFirst in new[] { true, false })
        {
            var lease = Assert.IsType<WorkerGateCapacity.Lease>(await capacity.TryAcquireAsync(TimeSpan.Zero, CancellationToken.None));
            var source = new CancellationTokenSource();
            var invocation = new WorkerGateInvocation(lease, source);
            Func<bool> first = underlyingFirst ? invocation.UnderlyingEnded : invocation.CleanupEnded;
            Func<bool> second = underlyingFirst ? invocation.CleanupEnded : invocation.UnderlyingEnded;

            Assert.False(first());
            Assert.False(first());
            Assert.Equal(1, capacity.Snapshot().Outstanding);
            Assert.Null(await capacity.TryAcquireAsync(TimeSpan.Zero, CancellationToken.None));
            _ = source.Token; // not disposed: this would throw

            Assert.True(second());
            Assert.False(second());
            Assert.False(first());
            Assert.Equal(0, capacity.Snapshot().Outstanding);
            Assert.Throws<ObjectDisposedException>(() => source.Token);
        }
        Assert.Equal(new WorkerGateCapacitySnapshot(1, 0, null, 2, 0), capacity.Snapshot());
    }

    /// <summary>
    /// Item 12: the gate's own end and the launcher's cancellation cleanup released together, many
    /// times. Exactly one of them frees the slot, every callback runs once, the source is disposed
    /// only after the cancellation returned, and no slot is gained or lost.
    /// </summary>
    [Fact]
    public async Task ATC5B_UnderlyingEndAndCancellationCleanupRacingFreeTheSlotExactlyOnce()
    {
        var capacity = new WorkerGateCapacity(1);
        for (var round = 0; round < 2_000; round++)
        {
            var lease = Assert.IsType<WorkerGateCapacity.Lease>(await capacity.TryAcquireAsync(TimeSpan.Zero, CancellationToken.None));
            var source = new CancellationTokenSource();
            var invocation = new WorkerGateInvocation(lease, source);
            var callbacks = 0;
            var disposedDuringCallback = false;
            invocation.Token.Register(() =>
            {
                Interlocked.Increment(ref callbacks);
                try
                {
                    _ = source.Token;
                }
                catch (ObjectDisposedException)
                {
                    disposedDuringCallback = true;
                }
            });
            using var start = new Barrier(2);
            var freed = new bool[2];
            await Task.WhenAll(
                Task.Run(() =>
                {
                    start.SignalAndWait();
                    freed[0] = invocation.UnderlyingEnded();
                }),
                Task.Run(() =>
                {
                    start.SignalAndWait();
                    try
                    {
                        invocation.Cancel();
                    }
                    finally
                    {
                        freed[1] = invocation.CleanupEnded();
                    }
                })).WaitAsync(Bound);
            Assert.Equal(1, (freed[0] ? 1 : 0) + (freed[1] ? 1 : 0));
            Assert.Equal(1, callbacks);
            Assert.False(disposedDuringCallback);
            Assert.Throws<ObjectDisposedException>(() => source.Token);
            Assert.Equal(0, capacity.Snapshot().Outstanding);
        }
        // A double release would have let a second slot through.
        var only = await capacity.TryAcquireAsync(TimeSpan.Zero, CancellationToken.None);
        Assert.NotNull(only);
        Assert.Null(await capacity.TryAcquireAsync(TimeSpan.Zero, CancellationToken.None));
        Assert.True(only.Release());
    }

    /// <summary>Item 13: a callback that throws still ends the cleanup obligation once the cancellation returns.</summary>
    [Fact]
    public async Task ATC5B_AThrowingCallbackStillEndsTheCleanupObligation()
    {
        var capacity = new WorkerGateCapacity(1);
        var lease = Assert.IsType<WorkerGateCapacity.Lease>(await capacity.TryAcquireAsync(TimeSpan.Zero, CancellationToken.None));
        var invocation = new WorkerGateInvocation(lease, new CancellationTokenSource());
        invocation.Token.Register(() => throw new InvalidOperationException("synthetic callback failure"));
        Assert.False(invocation.UnderlyingEnded());
        var freed = false;
        Assert.Throws<AggregateException>(() =>
        {
            try
            {
                invocation.Cancel();
            }
            finally
            {
                freed = invocation.CleanupEnded();
            }
        });
        Assert.True(freed);
        Assert.Equal(0, capacity.Snapshot().Outstanding);
    }
}
