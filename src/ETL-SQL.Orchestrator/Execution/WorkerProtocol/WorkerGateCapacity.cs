using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace ETL_SQL.Orchestrator.Execution.WorkerProtocol;

/// <summary>
/// Value-free state of the delivery-gate capacity: counts and an age only, never a binding, job,
/// tenant or gate value.
/// </summary>
/// <param name="Capacity">Most gate invocations that may be outstanding at once in this process.</param>
/// <param name="Outstanding">
/// Gate invocations still holding their slot, whether or not their launch still waits: the underlying
/// call has not ended, or the launcher's cancellation of its token (every callback that cancellation
/// runs) has not ended.
/// </param>
/// <param name="OldestOutstandingAge">How long the oldest outstanding invocation has held its slot; null when none is outstanding.</param>
/// <param name="Saturations">Launches refused for an insufficient lease margin or a full gate within the wait budget, since process start.</param>
/// <param name="CancellationCallbackFaults">Gate cancellation callbacks that threw, since process start.</param>
public readonly record struct WorkerGateCapacitySnapshot(
    int Capacity, int Outstanding, TimeSpan? OldestOutstandingAge, long Saturations, long CancellationCallbackFaults);

/// <summary>
/// A finite bound on outstanding delivery-gate invocations across launches (AT-C5B).
/// A slot is taken before the gate is called and is held, through a <see cref="WorkerGateInvocation"/>,
/// until every launcher-owned obligation of that invocation has ended: the gate's own invocation (its
/// synchronous part has returned and the task it returned has completed) and, when the launcher
/// cancelled the gate's token, that cancellation with every callback it ran and the disposal of the
/// token source. Neither the launch stopping its wait, nor the caller's timeout, cancellation or
/// return, nor the gate's task completing on its own frees it. Each invocation frees its slot exactly
/// once. A gate, or a gate callback, that never returns keeps its slot for the life of the process,
/// which <see cref="Snapshot"/> shows; the launcher cannot end such code, and no more than
/// <see cref="Capacity"/> of them can exist, so the launcher-owned threads, pool work, tasks, token
/// sources and registrations held by abandoned gate calls stay bounded. Resources a gate creates on
/// its own are not counted.
/// </summary>
internal sealed class WorkerGateCapacity
{
    private readonly SemaphoreSlim _slots;
    private readonly ConcurrentDictionary<long, long> _started = new();
    private long _next;
    private long _saturations;
    private long _callbackFaults;

    internal WorkerGateCapacity(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        Capacity = capacity;
        _slots = new SemaphoreSlim(capacity, capacity);
    }

    /// <summary>The process-wide capacity every launch shares (<see cref="ColdWorkerLauncher.MaximumOutstandingGateInvocations"/>).</summary>
    internal static WorkerGateCapacity Shared { get; } = new(ColdWorkerLauncher.MaximumOutstandingGateInvocations);

    internal int Capacity { get; }

    /// <summary>
    /// Takes a slot, waiting at most <paramref name="budget"/>. Null when none was free in time (the
    /// launch fails closed). Cancellation throws <see cref="OperationCanceledException"/>.
    /// </summary>
    internal async Task<Lease?> TryAcquireAsync(TimeSpan budget, CancellationToken cancellationToken)
    {
        if (budget < TimeSpan.Zero) budget = TimeSpan.Zero;
        if (!await _slots.WaitAsync(budget, cancellationToken).ConfigureAwait(false))
        {
            RecordSaturation();
            return null;
        }
        var id = Interlocked.Increment(ref _next);
        _started[id] = Stopwatch.GetTimestamp();
        return new Lease(this, id);
    }

    internal void RecordSaturation() => Interlocked.Increment(ref _saturations);

    internal void RecordCallbackFault() => Interlocked.Increment(ref _callbackFaults);

    internal WorkerGateCapacitySnapshot Snapshot()
    {
        var now = Stopwatch.GetTimestamp();
        long? oldest = null;
        foreach (var started in _started.Values)
            oldest = oldest is { } current ? Math.Min(current, started) : started;
        return new(Capacity, _started.Count, oldest is { } value ? Stopwatch.GetElapsedTime(value, now) : null,
            Interlocked.Read(ref _saturations), Interlocked.Read(ref _callbackFaults));
    }

    /// <summary>One occupied slot. <see cref="Release"/> frees it the first time only.</summary>
    internal sealed class Lease(WorkerGateCapacity owner, long id)
    {
        private int _released;

        /// <summary>True when this call freed the slot; false when it was already free.</summary>
        internal bool Release()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0) return false;
            owner._started.TryRemove(id, out _);
            owner._slots.Release();
            return true;
        }
    }
}

/// <summary>
/// The launcher-owned lifetime of one gate invocation (AT-C5B): it owns the invocation's capacity
/// slot and the source of the gate's token, and frees both only when its two obligations have ended.
/// <list type="bullet">
/// <item><see cref="UnderlyingEnded"/>: the gate's own invocation has ended and its answer was offered.</item>
/// <item><see cref="CleanupEnded"/>: the launcher has stopped waiting and has nothing more to signal,
/// either because no cancellation was needed, or because <see cref="Cancel"/> has returned, so every
/// callback it ran has ended (or thrown).</item>
/// </list>
/// Each obligation counts once; the second to end disposes the token source and then frees the slot,
/// exactly once, on whatever thread it ends. The source is therefore never disposed while it can
/// still be cancelled, and a callback that never returns keeps the slot occupied.
/// </summary>
internal sealed class WorkerGateInvocation
{
    private readonly WorkerGateCapacity.Lease _lease;
    private readonly CancellationTokenSource _source;
    private int _pending = 2;
    private int _underlyingEnded;
    private int _cleanupEnded;

    internal WorkerGateInvocation(WorkerGateCapacity.Lease lease, CancellationTokenSource source)
    {
        _lease = lease;
        _source = source;
        Token = source.Token;
    }

    /// <summary>The gate's token: never linked to the caller's token or to any timer.</summary>
    internal CancellationToken Token { get; }

    /// <summary>
    /// Signals the gate's token and runs its callbacks on the calling thread. Only the launcher's
    /// cleanup calls this, before <see cref="CleanupEnded"/>, so the source is not yet disposed.
    /// </summary>
    internal void Cancel() => _source.Cancel();

    /// <summary>True when this call freed the slot (it was the last obligation to end).</summary>
    internal bool UnderlyingEnded() => End(ref _underlyingEnded);

    /// <summary>True when this call freed the slot (it was the last obligation to end).</summary>
    internal bool CleanupEnded() => End(ref _cleanupEnded);

    private bool End(ref int obligation)
    {
        if (Interlocked.Exchange(ref obligation, 1) != 0) return false;
        if (Interlocked.Decrement(ref _pending) != 0) return false;
        _source.Dispose();
        return _lease.Release();
    }
}
