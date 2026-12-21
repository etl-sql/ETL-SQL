using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Governance.WorkerProtocol;
using ETL_SQL.Orchestrator.Execution.WorkerProtocol;
using Xunit;

namespace ETL_SQL.Tests.Security;

/// <summary>
/// Fourth AT correction (AT-C5B, the design contract): a gate slot stays occupied until every launcher-owned
/// obligation of its invocation has ended: the underlying call, and, when the launcher cancelled the
/// gate's token, every callback that cancellation ran and the disposal of the token source. At
/// 253da2b78 the slot was freed as soon as the gate's task completed, so a gate whose cancellation
/// callback ends the gate's task and then blocks let launches pile up blocked callbacks, token
/// sources and pool threads with no bound while the capacity reported nothing outstanding.
/// These cases use only what 253da2b78 already had, so they also reproduce that defect.
/// </summary>
public sealed partial class WorkerProtocolThirdCorrectionTests
{
    /// <summary>
    /// A gate whose cancellation callback first ends the gate's own task (with false, or a fault),
    /// then, when <paramref name="blockCallback"/>, blocks until the test releases it, then optionally
    /// throws. The gate's task is therefore complete while its callback still holds the thread that
    /// cancelled the token. Counts are taken inside the callback, so the test observes the actual
    /// number of simultaneously blocked callbacks, not a diagnostic. Disposing releases every
    /// callback and waits until each one has left.
    /// </summary>
    private sealed class CallbackOutlivesTaskGate(bool faultTask = false, bool throwAfterRelease = false, bool blockCallback = true)
        : IWorkerDeliveryGate, IDisposable
    {
        private static readonly TimeSpan Cap = TimeSpan.FromMinutes(2);
        private readonly ManualResetEventSlim _release = new(false);
        private readonly SemaphoreSlim _callbackEntered = new(0);
        private readonly SemaphoreSlim _called = new(0);
        private readonly List<Task<bool>> _returned = [];
        private readonly Lock _lock = new();
        private readonly object _exitGate = new();
        private int _calls;
        private int _entered;
        private int _exited;
        private int _blocked;
        private int _maxBlocked;

        public int Calls => Volatile.Read(ref _calls);
        public int CallbacksEntered => Volatile.Read(ref _entered);
        public int CallbacksExited => Volatile.Read(ref _exited);
        public int Blocked => Volatile.Read(ref _blocked);
        public int MaxBlocked => Volatile.Read(ref _maxBlocked);

        public Task<bool> LastReturned
        {
            get { lock (_lock) return _returned[^1]; }
        }

        public void Release() => _release.Set();

        /// <summary>Completes when one more call has registered its callback; cancelling the wait consumes nothing.</summary>
        public Task CalledAsync(CancellationToken cancellationToken) => _called.WaitAsync(cancellationToken);

        /// <summary>Completes when one more callback has ended the gate's task (and, if blocking, is now blocked).</summary>
        public async Task CallbackEnteredAsync()
        {
            if (!await _callbackEntered.WaitAsync(Bound).ConfigureAwait(false))
                throw new TimeoutException("the gate's cancellation callback never ran");
        }

        public Task<bool> TryEnterDeliveryPossibleAsync(WorkerAttemptBinding binding, CancellationToken cancellationToken)
        {
            var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_lock) _returned.Add(answer.Task);
            Interlocked.Increment(ref _calls);
            cancellationToken.Register(() =>
            {
                Interlocked.Increment(ref _entered);
                if (faultTask)
                    answer.TrySetException(new InvalidOperationException("synthetic gate failure"));
                else
                    answer.TrySetResult(false);
                if (blockCallback)
                {
                    var now = Interlocked.Increment(ref _blocked);
                    for (var seen = Volatile.Read(ref _maxBlocked); now > seen; seen = Volatile.Read(ref _maxBlocked))
                        if (Interlocked.CompareExchange(ref _maxBlocked, now, seen) == seen) break;
                    _callbackEntered.Release();
                    try
                    {
                        _release.Wait(Cap);
                    }
                    finally
                    {
                        Interlocked.Decrement(ref _blocked);
                    }
                }
                else
                {
                    _callbackEntered.Release();
                }
                lock (_exitGate)
                {
                    Interlocked.Increment(ref _exited);
                    Monitor.PulseAll(_exitGate);
                }
                if (throwAfterRelease) throw new InvalidOperationException("synthetic callback failure");
            });
            _called.Release();
            return answer.Task;
        }

        public void Dispose()
        {
            _release.Set();
            lock (_exitGate)
            {
                while (CallbacksExited < CallbacksEntered)
                    if (!Monitor.Wait(_exitGate, TimeSpan.FromSeconds(30)))
                        throw new InvalidOperationException("a gate callback did not end after release");
            }
        }
    }

    /// <summary>
    /// Waits for a condition the code under test settles on another thread (a slot freed by a pool
    /// work item), within <see cref="Bound"/>; the same yielding wait as the third-correction cases.
    /// </summary>
    private static async Task<bool> EventuallyAsync(Func<bool> condition)
    {
        var waited = Stopwatch.StartNew();
        while (!condition())
        {
            if (waited.Elapsed > Bound) return false;
            await Task.Yield();
        }
        return true;
    }

    /// <summary>
    /// Launches through <paramref name="gate"/>. With <paramref name="gateCalled"/>, the caller cancels
    /// as soon as that signal says the gate holds this launch's call; a launch that ends first (it
    /// never reached the gate) is not cancelled.
    /// </summary>
    private async Task<(ColdWorkerOutcome Outcome, ObservedChannel Channel, TimeSpan Elapsed, bool GateCalled)> LaunchAsync(
        string run, IWorkerDeliveryGate gate, Func<int> calls, WorkerGateCapacity capacity, TimeSpan gateTimeout,
        Func<CancellationToken, Task>? gateCalled = null)
    {
        var (seams, channel) = Observe(capacity);
        using var cancel = new CancellationTokenSource();
        var before = calls();
        var clock = Stopwatch.StartNew();
        var launch = ColdWorkerLauncher.RunAsync(FakeRequest(run, gateTimeout), gate, seams, cancel.Token);
        if (gateCalled is not null)
        {
            using var stop = new CancellationTokenSource();
            var called = gateCalled(stop.Token);
            if (await Task.WhenAny(launch, called).WaitAsync(Bound) == called)
                await cancel.CancelAsync();
            else
                await stop.CancelAsync();
            await called.ContinueWith(static _ => { }, TaskScheduler.Default);
        }
        var outcome = await launch.WaitAsync(Bound);
        clock.Stop();
        return (outcome, await channel.WaitAsync(Bound), clock.Elapsed, calls() != before);
    }

    // ── items 1–11: a callback that outlives its gate's task keeps the slot ────────────────────────

    /// <summary>Timeout path (reproduces the independent finding: 8 of 8 entered, 0 saturations, 0 outstanding).</summary>
    [Fact]
    public Task ATC5B_ACallbackOutlivingItsTimedOutGateKeepsTheSlotUntilItEnds() =>
        CallbackOutlivesTheGateAsync(cancelPath: false);

    /// <summary>Caller-cancellation path (reproduces the independent finding: 6 of 6 entered, 0 saturations, 0 outstanding).</summary>
    [Fact]
    public Task ATC5B_ACallbackOutlivingItsCancelledGateKeepsTheSlotUntilItEnds() =>
        CallbackOutlivesTheGateAsync(cancelPath: true);

    private async Task CallbackOutlivesTheGateAsync(bool cancelPath)
    {
        const int slots = 2, launches = 6;
        var capacity = new WorkerGateCapacity(slots);
        var gate = Hold(new CallbackOutlivesTaskGate());
        // The cancellation path needs a budget long enough that the caller, not the deadline, ends the
        // launches that reach the gate; saturated launches then wait that budget for a slot.
        var budget = cancelPath ? TimeSpan.FromSeconds(3) : TimeSpan.FromMilliseconds(300);
        var reasons = new List<string?>();
        for (var launch = 0; launch < launches; launch++)
        {
            var (outcome, channel, elapsed, called) = await LaunchAsync(
                $"c5b4-{(cancelPath ? "cancel" : "timeout")}-{launch}", gate, () => gate.Calls, capacity, budget, cancelPath ? gate.CalledAsync : null);
            _output.WriteLine($"launch {launch}: {outcome.Observation} {outcome.Reason} cancelled={outcome.Cancelled} in {elapsed.TotalSeconds:F1}s " +
                $"called={called} blocked={gate.Blocked} outstanding={capacity.Snapshot().Outstanding}");
            reasons.Add(outcome.Reason);

            // Item 7: the caller returns within its bound, whatever the gate's callbacks do.
            Assert.True(elapsed < TimeSpan.FromSeconds(20), $"launch {launch} returned after {elapsed.TotalSeconds:F1}s"); // flaky-time-bound-ok: each launch budget is at most 3 s; a caller held by the gate callback blocks until the test releases it
            // Item 8: no losing or saturated launch writes an assignment byte.
            Assert.Equal(ColdWorkerObservation.NotDelivered, outcome.Observation);
            Assert.False(channel.FirstByte.Task.IsCompleted);
            Assert.Equal(0, channel.BytesWritten);
            if (!called) continue;

            // Item 1: the gate's own task has completed while its callback still blocks.
            await gate.CallbackEnteredAsync();
            Assert.True(gate.LastReturned.IsCompleted);
            Assert.Equal(cancelPath, outcome.Cancelled);
            Assert.Equal(cancelPath ? ColdWorkerReasons.Cancelled : ColdWorkerReasons.DeliveryGateTimeout, outcome.Reason);
        }

        // Items 3–6: only the capacity's launches reached the gate; the rest failed closed; the
        // blocked callbacks never exceeded the capacity; the retained reservations are reported.
        var held = capacity.Snapshot();
        _output.WriteLine($"calls={gate.Calls} maxBlocked={gate.MaxBlocked} outstanding={held.Outstanding} saturations={held.Saturations}");
        Assert.Equal(slots, gate.Calls);
        Assert.True(gate.MaxBlocked <= slots, $"{gate.MaxBlocked} callbacks blocked at once with {slots} slots");
        Assert.Equal(slots, gate.Blocked);
        Assert.Equal(slots, held.Outstanding);
        Assert.NotNull(held.OldestOutstandingAge);
        Assert.Equal(launches - slots, held.Saturations);
        Assert.Equal(launches - slots, reasons.FindAll(reason => reason == ColdWorkerReasons.DeliveryGateSaturated).Count);

        // Item 2: completed gate tasks did not free anything while their callbacks block.
        Assert.Equal(slots, capacity.Snapshot().Outstanding);

        // Items 9 and 10: releasing the callbacks frees each slot exactly once.
        gate.Release();
        Assert.True(await EventuallyAsync(() => capacity.Snapshot().Outstanding == 0), "slots not freed after the callbacks ended");
        Assert.Equal(new WorkerGateCapacitySnapshot(slots, 0, null, launches - slots, 0), capacity.Snapshot());
        var leases = new List<WorkerGateCapacity.Lease>();
        for (var slot = 0; slot < slots; slot++)
            leases.Add(Assert.IsType<WorkerGateCapacity.Lease>(await capacity.TryAcquireAsync(TimeSpan.Zero, CancellationToken.None)));
        Assert.Null(await capacity.TryAcquireAsync(TimeSpan.Zero, CancellationToken.None));
        foreach (var lease in leases) Assert.True(lease.Release());

        // Item 11: a later valid launch reaches its gate and completes.
        var prompt = Hold(new HostileGate(answer: true, blockCallback: false, answerOnlyWhenReleased: true));
        prompt.Release();
        var (after, afterChannel, _, _) = await LaunchAsync($"c5b4-{(cancelPath ? "cancel" : "timeout")}-after", prompt, () => prompt.Calls,
            capacity, TimeSpan.FromSeconds(30));
        Assert.Equal(ColdWorkerObservation.Completed, after.Observation);
        Assert.True(afterChannel.BytesWritten > 0);
        Assert.True(await EventuallyAsync(() => capacity.Snapshot().Outstanding == 0));
    }

    // ── item 13: exceptional completion and callback failure ───────────────────────────────────────

    /// <summary>
    /// The gate's task faults instead of answering, and/or its callback throws once released: the
    /// slot is still held while the callback blocks, and is freed exactly once after it ends.
    /// </summary>
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ATC5B_AFaultedGateOrAFailingCallbackKeepsTheSlotUntilTheCallbackEnds(bool faultTask, bool throwAfterRelease)
    {
        var capacity = new WorkerGateCapacity(1);
        var gate = Hold(new CallbackOutlivesTaskGate(faultTask, throwAfterRelease));
        var (first, firstChannel, _, called) = await LaunchAsync("c5b4-fault", gate, () => gate.Calls, capacity,
            TimeSpan.FromMilliseconds(300));
        Assert.True(called);
        Assert.Equal((ColdWorkerObservation.NotDelivered, ColdWorkerReasons.DeliveryGateTimeout), (first.Observation, first.Reason));
        Assert.Equal(0, firstChannel.BytesWritten);
        await gate.CallbackEnteredAsync();
        Assert.True(gate.LastReturned.IsCompleted);
        Assert.Equal(faultTask, gate.LastReturned.IsFaulted);

        // Still held: a launch with a prompt gate fails closed without calling it.
        var prompt = Hold(new HostileGate(answer: true, blockCallback: false, answerOnlyWhenReleased: true));
        prompt.Release();
        var (saturated, saturatedChannel, _, _) = await LaunchAsync("c5b4-fault-saturated", prompt, () => prompt.Calls, capacity,
            TimeSpan.FromMilliseconds(500));
        Assert.Equal((ColdWorkerObservation.NotDelivered, ColdWorkerReasons.DeliveryGateSaturated), (saturated.Observation, saturated.Reason));
        Assert.Equal(0, prompt.Calls);
        Assert.Equal(0, saturatedChannel.BytesWritten);
        Assert.Equal(1, capacity.Snapshot().Outstanding);

        gate.Release();
        Assert.True(await EventuallyAsync(() => capacity.Snapshot().Outstanding == 0), "slot not freed after the callback ended");
        Assert.True(await EventuallyAsync(() => capacity.Snapshot().CancellationCallbackFaults == (throwAfterRelease ? 1 : 0)));
        Assert.Equal(new WorkerGateCapacitySnapshot(1, 0, null, 1, throwAfterRelease ? 1 : 0), capacity.Snapshot());

        var (after, _, _, _) = await LaunchAsync("c5b4-fault-after", prompt, () => prompt.Calls, capacity,
            TimeSpan.FromSeconds(30));
        Assert.Equal(ColdWorkerObservation.Completed, after.Observation);
        Assert.Equal(1, prompt.Calls);
    }

    // ── item 12: underlying completion racing the cancellation cleanup ─────────────────────────────

    /// <summary>
    /// A cooperative gate whose own thread returns no once its token is signalled, while the launcher's
    /// cleanup runs the gate's callback on another thread (the token's wait handle is set before any
    /// callback runs). Both orders are driven without timing: on odd calls the callback waits until the
    /// gate's thread has returned, on even calls the gate's thread waits until the callback has
    /// finished. With one slot, every launch must still reach its gate, every callback must run once,
    /// and nothing may be left outstanding. Simultaneous ends are raced directly in
    /// <see cref="ATC5B_UnderlyingEndAndCancellationCleanupRacingFreeTheSlotExactlyOnce"/>.
    /// </summary>
    [Fact]
    public async Task ATC5B_GateCompletionRacingTheCancellationCleanupFreesTheSlotOnce()
    {
        const int launches = 8;
        var capacity = new WorkerGateCapacity(1);
        var gate = Hold(new CooperativeGate());
        for (var launch = 0; launch < launches; launch++)
        {
            // The previous launch's cleanup ends while this launch starts its worker; any wait for the
            // slot is inside this budget.
            var (outcome, channel, _, called) = await LaunchAsync($"c5b4-race-{launch}", gate, () => gate.Calls, capacity,
                TimeSpan.FromMilliseconds(200));
            Assert.True(called, $"launch {launch} did not reach its gate");
            Assert.Equal((ColdWorkerObservation.NotDelivered, ColdWorkerReasons.DeliveryGateTimeout), (outcome.Observation, outcome.Reason));
            Assert.Equal(0, channel.BytesWritten);
        }
        Assert.Equal(launches, gate.Calls);
        Assert.True(await EventuallyAsync(() => capacity.Snapshot().Outstanding == 0));
        Assert.Equal(launches, gate.Callbacks);
        Assert.Equal(new WorkerGateCapacitySnapshot(1, 0, null, 0, 0), capacity.Snapshot());
    }

    private sealed class CooperativeGate : IWorkerDeliveryGate, IDisposable
    {
        private int _calls;
        private int _callbacks;
        public int Calls => Volatile.Read(ref _calls);
        public int Callbacks => Volatile.Read(ref _callbacks);

        public Task<bool> TryEnterDeliveryPossibleAsync(WorkerAttemptBinding binding, CancellationToken cancellationToken)
        {
            var callbackFirst = Interlocked.Increment(ref _calls) % 2 == 0;
            var cap = TimeSpan.FromMinutes(2);
            var returned = new ManualResetEventSlim(false);
            var callbackDone = new ManualResetEventSlim(false);
            cancellationToken.Register(() =>
            {
                if (!callbackFirst) returned.Wait(cap);
                Interlocked.Increment(ref _callbacks);
                callbackDone.Set();
            });
            cancellationToken.WaitHandle.WaitOne(cap);
            if (callbackFirst) callbackDone.Wait(cap);
            returned.Set();
            return Task.FromResult(false);
        }

        public void Dispose()
        {
        }
    }

    // ── item 14: no retention without cancellation ─────────────────────────────────────────────────

    /// <summary>Refusals and a yes, one slot: each frees its slot when its call ends, with no cancellation and no wait.</summary>
    [Fact]
    public async Task ATC5B_PositiveControl_AnsweredGatesDoNotRetainTheirSlot()
    {
        var capacity = new WorkerGateCapacity(1);
        for (var launch = 0; launch < 3; launch++)
        {
            var refusing = Hold(new HostileGate(answer: false, blockCallback: false, answerOnlyWhenReleased: true));
            refusing.Release();
            var (refused, channel, _, called) = await LaunchAsync($"c5b4-refused-{launch}", refusing, () => refusing.Calls, capacity,
                TimeSpan.FromMilliseconds(500));
            Assert.True(called, $"refusal {launch} did not reach its gate");
            Assert.Equal((ColdWorkerObservation.NotDelivered, ColdWorkerReasons.DeliveryRefused), (refused.Observation, refused.Reason));
            Assert.Equal(0, channel.BytesWritten);
            Assert.True(await EventuallyAsync(() => capacity.Snapshot().Outstanding == 0));
        }
        var yes = Hold(new HostileGate(answer: true, blockCallback: false, answerOnlyWhenReleased: true));
        yes.Release();
        var (completed, yesChannel, _, _) = await LaunchAsync("c5b4-yes", yes, () => yes.Calls, capacity,
            TimeSpan.FromMilliseconds(500));
        Assert.Equal(ColdWorkerObservation.Completed, completed.Observation);
        Assert.True(yesChannel.BytesWritten > 0);
        Assert.True(await EventuallyAsync(() => capacity.Snapshot().Outstanding == 0));
        Assert.Equal(new WorkerGateCapacitySnapshot(1, 0, null, 0, 0), capacity.Snapshot());
    }
}
