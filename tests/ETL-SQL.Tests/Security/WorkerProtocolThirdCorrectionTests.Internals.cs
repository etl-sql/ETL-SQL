using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Orchestrator.Execution.WorkerProtocol;
using Xunit;

namespace ETL_SQL.Tests.Security;

/// <summary>
/// The internal half of the third-correction regressions: the decision is driven on a fake
/// monotonic clock, the assignment channel is observed for its first byte, and capacity runs on a
/// private instance, so saturation and isolation do not depend on what other classes left behind.
/// </summary>
public sealed partial class WorkerProtocolThirdCorrectionTests
{
    // ── observing the assignment channel ───────────────────────────────────────────────────────

    /// <summary>
    /// Wraps the parent's end of the worker's input. The first write sets <see cref="FirstByte"/>
    /// before any byte is forwarded; with <paramref name="holdFirstWrite"/> that write then waits for
    /// its token, so the test can interrupt the launch after write eligibility was consumed.
    /// </summary>
    private sealed class ObservedChannel(Stream inner, bool holdFirstWrite = false) : Stream
    {
        private long _bytes;
        public TaskCompletionSource FirstByte { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public long BytesWritten => Interlocked.Read(ref _bytes);

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (FirstByte.TrySetResult() && holdFirstWrite)
            {
                var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                await using var _ = cancellationToken.Register(() => held.TrySetCanceled(cancellationToken));
                await held.Task.ConfigureAwait(false);
            }
            Interlocked.Add(ref _bytes, buffer.Length);
            await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer, offset, count).GetAwaiter().GetResult();
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
        public override void Flush() => inner.Flush();
        public override ValueTask DisposeAsync() => inner.DisposeAsync();
        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    /// <summary>Seams with <paramref name="capacity"/>; the task completes with the wrapped channel when the launcher has its pipe.</summary>
    private static (ColdWorkerLauncher.LaunchSeams Seams, Task<ObservedChannel> Channel) Observe(WorkerGateCapacity capacity, bool holdFirstWrite = false)
    {
        var created = new TaskCompletionSource<ObservedChannel>(TaskCreationOptions.RunContinuationsAsynchronously);
        return (new ColdWorkerLauncher.LaunchSeams(capacity, inner =>
        {
            var observed = new ObservedChannel(inner, holdFirstWrite);
            created.TrySetResult(observed);
            return observed;
        }), created.Task);
    }

    // ── the decision on a fake clock (items 1, 3, 4, 9) ────────────────────────────────────────

    private static ColdWorkerDeliveryDecision Decision(long deadline, Func<long> clock, Action? onWrite = null) =>
        new(deadline, Guid.NewGuid(), Stream.Null, onWrite ?? (() => { }), clock);

    [Fact]
    public void ATC5A_AYesAtOrAfterTheDeadlineIsATimeoutEvenBeforeTheTimerFires()
    {
        long now = 1_000;
        foreach (var (at, expected) in new[] { (999L, DeliveryVerdict.WriteAuthorized), (1_000L, DeliveryVerdict.TimedOut), (5_000L, DeliveryVerdict.TimedOut) })
        {
            now = at;
            var writes = 0;
            var decision = Decision(1_000, () => now, () => writes++);
            Assert.Equal(expected, decision.Answer(true));
            Assert.Equal(expected == DeliveryVerdict.WriteAuthorized ? 1 : 0, writes);
            Assert.Equal(expected == DeliveryVerdict.WriteAuthorized, decision.TakeWriteAuthority() is not null);
        }
    }

    [Fact]
    public void ATC5A_NothingAuthorizesAWriteOnceTimeoutOrCancellationWasReported()
    {
        foreach (var report in new Func<ColdWorkerDeliveryDecision, bool>[] { d => d.Expire(), d => d.Cancel() })
        {
            var writes = 0;
            var decision = Decision(long.MaxValue, () => 0, () => writes++);
            Assert.True(report(decision));
            Assert.NotEqual(DeliveryVerdict.WriteAuthorized, decision.Answer(true));
            Assert.False(decision.Expire());
            Assert.False(decision.Cancel());
            Assert.Null(decision.TakeWriteAuthority());
            Assert.Equal(0, writes);
        }
    }

    [Fact]
    public void ATC5A_OnceTheWriteDecisionWinsALaterInterruptionChangesNothing()
    {
        var writes = 0;
        var decision = Decision(long.MaxValue, () => 0, () => writes++);
        Assert.Equal(DeliveryVerdict.WriteAuthorized, decision.Answer(true));
        Assert.False(decision.Cancel());
        Assert.False(decision.Expire());
        Assert.Equal(DeliveryVerdict.WriteAuthorized, decision.Verdict);
        Assert.Equal(1, writes);
    }

    /// <summary>Cancellation, expiry and a yes released together: exactly one wins, and a write happens only when the yes won.</summary>
    [Fact]
    public async Task ATC5A_CancellationExpiryAndAYesRacingSettleExactlyOnce()
    {
        for (var round = 0; round < 2_000; round++)
        {
            var writes = 0;
            var decision = Decision(long.MaxValue, () => 0, () => Interlocked.Increment(ref writes));
            using var start = new Barrier(3);
            var wins = new int[3];
            var racers = new[]
            {
                Task.Run(() => { start.SignalAndWait(); if (decision.Cancel()) wins[0]++; }),
                Task.Run(() => { start.SignalAndWait(); if (decision.Expire()) wins[1]++; }),
                Task.Run(() => { start.SignalAndWait(); if (decision.Answer(true) == DeliveryVerdict.WriteAuthorized) wins[2]++; }),
            };
            await Task.WhenAll(racers).WaitAsync(Bound);
            Assert.Equal(1, wins[0] + wins[1] + wins[2]);
            Assert.Equal(wins[2], writes);
            Assert.Equal(wins[2] == 1, decision.TakeWriteAuthority() is not null);
            Assert.Null(decision.TakeWriteAuthority());
        }
    }

    [Fact]
    public void ATC5A_TheWriteAuthorityIsSingleUseAndBoundToItsInvocationAndChannel()
    {
        var invocation = Guid.NewGuid();
        using var channel = new MemoryStream();
        var decision = new ColdWorkerDeliveryDecision(long.MaxValue, invocation, channel, () => { }, () => 0);
        Assert.Equal(DeliveryVerdict.WriteAuthorized, decision.Answer(true));
        var authority = decision.TakeWriteAuthority();
        Assert.NotNull(authority);
        Assert.Null(decision.TakeWriteAuthority());
        Assert.False(authority.TryConsume(Guid.NewGuid(), channel));
        using var other = new MemoryStream();
        Assert.False(authority.TryConsume(invocation, other));
        Assert.True(authority.TryConsume(invocation, channel));
        Assert.False(authority.TryConsume(invocation, channel));
    }

    // ── first-byte eligibility observed on the real launcher (items 1, 2, 4, 9, 10) ────────────

    [Fact]
    public async Task ATC5A_NoAssignmentByteFollowsALateYesWhileTheGateCallbackBlocks()
    {
        var gate = Hold(new HostileGate(answer: true, blockCallback: true));
        var (seams, channel) = Observe(new WorkerGateCapacity(4));
        var outcome = await ColdWorkerLauncher.RunAsync(FakeRequest("c5a-observed", TimeSpan.FromSeconds(1)), gate, seams, CancellationToken.None)
            .WaitAsync(Bound);
        Assert.Equal(ColdWorkerObservation.NotDelivered, outcome.Observation);
        Assert.Equal(ColdWorkerReasons.DeliveryGateTimeout, outcome.Reason);
        var observed = await channel.WaitAsync(Bound);
        Assert.False(observed.FirstByte.Task.IsCompleted);
        Assert.Equal(0, observed.BytesWritten);
        // The gate's callback still blocks a pool thread; the launcher returned regardless.
        Assert.Equal(1, gate.CallbacksEntered);
    }

    [Fact]
    public async Task ATC5A_AnInterruptionAfterWriteEligibilityIsDeliveryUncertain()
    {
        var gate = Hold(new HostileGate(answer: true, blockCallback: false, answerOnlyWhenReleased: true));
        gate.Release();
        var (seams, channel) = Observe(new WorkerGateCapacity(4), holdFirstWrite: true);
        using var cancel = new CancellationTokenSource();
        var run = ColdWorkerLauncher.RunAsync(FakeRequest("c5a-consumed", TimeSpan.FromSeconds(30)), gate, seams, cancel.Token);
        await (await channel.WaitAsync(Bound)).FirstByte.Task.WaitAsync(Bound);
        await cancel.CancelAsync();
        var outcome = await run.WaitAsync(Bound);
        Assert.Equal(ColdWorkerObservation.DeliveryUncertain, outcome.Observation);
        Assert.True(outcome.Cancelled);
    }

    [Fact]
    public async Task ATC5A_PositiveControl_ATimelyYesReachesTheFirstByteAndCompletes()
    {
        var gate = Hold(new HostileGate(answer: true, blockCallback: false, answerOnlyWhenReleased: true));
        gate.Release();
        var capacity = new WorkerGateCapacity(4);
        var (seams, channel) = Observe(capacity);
        var outcome = await ColdWorkerLauncher.RunAsync(FakeRequest("c5a-observed-ok", TimeSpan.FromSeconds(30)), gate, seams, CancellationToken.None)
            .WaitAsync(Bound);
        Assert.Equal(ColdWorkerObservation.Completed, outcome.Observation);
        Assert.True((await channel.WaitAsync(Bound)).BytesWritten > 0);
        Assert.Equal(0, capacity.Snapshot().Outstanding);
    }

    // ── capacity on a private instance (items 5, 6, 7, 8) ─────────────────────────────────────

    [Fact]
    public async Task ATC5B_SaturationFailsClosedRetainsSlotsAfterTheCallerAndReleasesThemOnce()
    {
        var capacity = new WorkerGateCapacity(2);
        var gates = new List<HostileGate>();
        var outcomes = new List<ColdWorkerOutcome>();
        for (var launch = 0; launch < 4; launch++)
        {
            var gate = Hold(new HostileGate(answer: true, blockCallback: false, answerOnlyWhenReleased: true));
            gates.Add(gate);
            var (seams, _) = Observe(capacity);
            var clock = Stopwatch.StartNew();
            outcomes.Add(await ColdWorkerLauncher.RunAsync(FakeRequest($"c5b-private-{launch}", TimeSpan.FromMilliseconds(500)), gate, seams,
                CancellationToken.None).WaitAsync(Bound));
            clock.Stop();
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), $"launch {launch} took {clock.Elapsed.TotalSeconds:F1}s"); // flaky-time-bound-ok: each launch budget is 500 ms; a gate that holds the caller never answers until released
        }
        Assert.Equal(new[] { 1, 1, 0, 0 }, gates.ConvertAll(gate => gate.Calls));
        Assert.Equal(
            new[] { ColdWorkerReasons.DeliveryGateTimeout, ColdWorkerReasons.DeliveryGateTimeout, ColdWorkerReasons.DeliveryGateSaturated, ColdWorkerReasons.DeliveryGateSaturated },
            outcomes.ConvertAll(outcome => outcome.Reason));
        Assert.All(outcomes, outcome => Assert.Equal(ColdWorkerObservation.NotDelivered, outcome.Observation));

        // Every caller has returned, and the two slots are still held by the calls that never ended.
        var held = capacity.Snapshot();
        Assert.Equal(2, held.Outstanding);
        Assert.Equal(2, held.Saturations);
        Assert.NotNull(held.OldestOutstandingAge);

        // Ending one call frees exactly one slot; a later launch then reaches its gate.
        gates[0].Dispose();
        var freed = Stopwatch.StartNew();
        while (capacity.Snapshot().Outstanding != 1 && freed.Elapsed < Bound) await Task.Yield();
        Assert.Equal(1, capacity.Snapshot().Outstanding);
        var prompt = Hold(new HostileGate(answer: true, blockCallback: false, answerOnlyWhenReleased: true));
        prompt.Release();
        var (ok, _) = Observe(capacity);
        var completed = await ColdWorkerLauncher.RunAsync(FakeRequest("c5b-private-after", TimeSpan.FromSeconds(30)), prompt, ok, CancellationToken.None)
            .WaitAsync(Bound);
        Assert.Equal(ColdWorkerObservation.Completed, completed.Observation);
        gates[1].Dispose();
        while (capacity.Snapshot().Outstanding != 0 && freed.Elapsed < Bound) await Task.Yield();
        Assert.Equal(new WorkerGateCapacitySnapshot(2, 0, null, 2, 0), capacity.Snapshot());
    }

    [Fact]
    public async Task ATC5B_ALeaseIsReleasedExactlyOnce()
    {
        var capacity = new WorkerGateCapacity(1);
        var lease = await capacity.TryAcquireAsync(TimeSpan.Zero, CancellationToken.None);
        Assert.NotNull(lease);
        Assert.Null(await capacity.TryAcquireAsync(TimeSpan.Zero, CancellationToken.None));
        Assert.True(lease.Release());
        Assert.False(lease.Release());
        var again = await capacity.TryAcquireAsync(TimeSpan.Zero, CancellationToken.None);
        Assert.NotNull(again);
        // A double release would have let a second slot through.
        Assert.Null(await capacity.TryAcquireAsync(TimeSpan.Zero, CancellationToken.None));
        Assert.True(again.Release());
    }

    /// <summary>A launch whose gate hangs and one whose gate answers at once, side by side: neither affects the other.</summary>
    [Fact]
    public async Task ATC5B_ConcurrentLaunchesStayIsolated()
    {
        var capacity = new WorkerGateCapacity(4);
        var hanging = Hold(new HostileGate(answer: true, blockCallback: true));
        var prompt = Hold(new HostileGate(answer: true, blockCallback: false, answerOnlyWhenReleased: true));
        prompt.Release();
        var (hangSeams, hangChannel) = Observe(capacity);
        var (okSeams, okChannel) = Observe(capacity);
        var slow = ColdWorkerLauncher.RunAsync(FakeRequest("c5b-iso-hang", TimeSpan.FromSeconds(2)), hanging, hangSeams, CancellationToken.None);
        var fast = ColdWorkerLauncher.RunAsync(FakeRequest("c5b-iso-ok", TimeSpan.FromSeconds(30)), prompt, okSeams, CancellationToken.None);
        var outcomes = await Task.WhenAll(slow, fast).WaitAsync(Bound);
        Assert.Equal((ColdWorkerObservation.NotDelivered, ColdWorkerReasons.DeliveryGateTimeout), (outcomes[0].Observation, outcomes[0].Reason));
        Assert.Equal(ColdWorkerObservation.Completed, outcomes[1].Observation);
        Assert.Equal(0, (await hangChannel.WaitAsync(Bound)).BytesWritten);
        Assert.True((await okChannel.WaitAsync(Bound)).BytesWritten > 0);
        var hangBinding = Assert.Single(hanging.Bindings);
        var okBinding = Assert.Single(prompt.Bindings);
        Assert.NotEqual(hangBinding, okBinding);
    }
}
