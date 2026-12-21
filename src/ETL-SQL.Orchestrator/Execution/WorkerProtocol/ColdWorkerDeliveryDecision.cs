using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace ETL_SQL.Orchestrator.Execution.WorkerProtocol;

/// <summary>How one launch's local delivery decision settled.</summary>
internal enum DeliveryVerdict
{
    Pending,
    /// <summary>The gate said yes before the local deadline: this launch may begin its one write.</summary>
    WriteAuthorized,
    /// <summary>The local deadline passed first, or the gate's yes came at or after it.</summary>
    TimedOut,
    /// <summary>The caller cancelled first.</summary>
    Cancelled,
    /// <summary>The gate said no, failed, or returned no answer.</summary>
    Refused,
}

/// <summary>
/// The one local decision of a launch whether to begin writing its assignment (AT-C5A). Expiry of the
/// launcher's own monotonic deadline, the caller's cancellation and the gate's answer are serialized
/// under one lock, and the first to arrive settles the decision for good: a later answer, expiry or
/// cancellation changes nothing. A yes counts only when the clock, read under the lock, is still
/// before the deadline, so a late timer, a slow continuation or a blocked cancellation callback cannot
/// turn a late yes into a write. Only <see cref="DeliveryVerdict.WriteAuthorized"/> produces a
/// <see cref="WriteAuthority"/>, once, bound to this invocation and its channel; the launcher marks the
/// write as started inside the same lock, so any interruption after that is reported conservatively.
/// </summary>
/// <remarks>
/// This is local transport authority only. It is not durable authorization: this subsystem's
/// reservation and confirmation (contract) are separate, and a <see cref="DeliveryVerdict.TimedOut"/>
/// or <see cref="DeliveryVerdict.Cancelled"/> decision proves only that this launcher writes nothing.
/// </remarks>
internal sealed class ColdWorkerDeliveryDecision
{
    private readonly Lock _lock = new();
    private readonly TaskCompletionSource<DeliveryVerdict> _settled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly long _deadline;
    private readonly Func<long> _clock;
    private readonly Action _onWriteAuthorized;
    private readonly Guid _invocation;
    private readonly Stream _channel;
    private DeliveryVerdict _verdict = DeliveryVerdict.Pending;
    private WriteAuthority? _authority;

    /// <param name="deadline">The local deadline as a <see cref="Stopwatch"/> timestamp (monotonic).</param>
    /// <param name="invocation">This launch, to which the write authority is bound.</param>
    /// <param name="channel">The assignment channel, to which the write authority is bound.</param>
    /// <param name="onWriteAuthorized">Runs under the lock when the write decision wins (the launcher marks the write started).</param>
    /// <param name="clock">The monotonic clock; <see cref="Stopwatch.GetTimestamp"/> unless a test supplies one.</param>
    internal ColdWorkerDeliveryDecision(long deadline, Guid invocation, Stream channel, Action onWriteAuthorized, Func<long>? clock = null)
    {
        _deadline = deadline;
        _invocation = invocation;
        _channel = channel;
        _onWriteAuthorized = onWriteAuthorized;
        _clock = clock ?? Stopwatch.GetTimestamp;
    }

    /// <summary>Completes when the decision settles; its continuations never run on the settling thread.</summary>
    internal Task<DeliveryVerdict> Settled => _settled.Task;

    internal DeliveryVerdict Verdict
    {
        get
        {
            lock (_lock) return _verdict;
        }
    }

    /// <summary>The launcher's own deadline fired. True when this settled the decision.</summary>
    internal bool Expire() => Settle(DeliveryVerdict.TimedOut);

    /// <summary>The caller cancelled. True when this settled the decision.</summary>
    internal bool Cancel() => Settle(DeliveryVerdict.Cancelled);

    /// <summary>The gate's underlying invocation ended with <paramref name="permitted"/>. Returns the decision as it now stands.</summary>
    internal DeliveryVerdict Answer(bool permitted)
    {
        lock (_lock)
        {
            if (_verdict != DeliveryVerdict.Pending) return _verdict;
            var verdict = !permitted ? DeliveryVerdict.Refused
                : _clock() >= _deadline ? DeliveryVerdict.TimedOut
                : DeliveryVerdict.WriteAuthorized;
            if (verdict == DeliveryVerdict.WriteAuthorized)
            {
                _authority = new WriteAuthority(_invocation, _channel);
                _onWriteAuthorized();
            }
            _verdict = verdict;
            _settled.TrySetResult(verdict);
            return verdict;
        }
    }

    /// <summary>The write authority, once and only after <see cref="DeliveryVerdict.WriteAuthorized"/>; otherwise null.</summary>
    internal WriteAuthority? TakeWriteAuthority()
    {
        lock (_lock)
        {
            var authority = _authority;
            _authority = null;
            return authority;
        }
    }

    private bool Settle(DeliveryVerdict verdict)
    {
        lock (_lock)
        {
            if (_verdict != DeliveryVerdict.Pending) return false;
            _verdict = verdict;
            _settled.TrySetResult(verdict);
            return true;
        }
    }

    /// <summary>Single-use permission to begin one assignment write, bound to one invocation and one channel.</summary>
    internal sealed class WriteAuthority(Guid invocation, Stream channel)
    {
        private int _used;

        /// <summary>True exactly once, and only for the invocation and channel it was issued for.</summary>
        internal bool TryConsume(Guid forInvocation, Stream forChannel) =>
            forInvocation == invocation && ReferenceEquals(forChannel, channel) && Interlocked.Exchange(ref _used, 1) == 0;
    }
}
