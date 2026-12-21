namespace ETL_SQL.Core.Execution.Effects;

/// <summary>What happened to one potentially effectful send.</summary>
public enum EffectOutcome
{
    /// <summary>Recorded immediately before the send; the send has not been concluded.</summary>
    Begun,
    /// <summary>The operation's own contract supports the conclusion that it took effect.</summary>
    Completed,
    /// <summary>The send may or may not have taken effect.</summary>
    Uncertain,
    /// <summary>Undone by a confirmed rollback of the provider transaction it was enlisted in.</summary>
    RolledBack,
}

/// <summary>Whether remote work may still be running after a send concluded.</summary>
public enum RemoteContinuation
{
    /// <summary>An existing contract proves the remote work ended.</summary>
    No,
    /// <summary>The remote side is known to continue (for example a server-side copy that was started).</summary>
    Yes,
    /// <summary>Nothing proves either way: every acknowledged handoff without a proving contract.</summary>
    Unknown,
}

/// <summary>The kind of send, as instrumented at the innermost send site.</summary>
public enum EffectKind
{
    /// <summary>A synchronous database statement on a session the engine controls.</summary>
    DatabaseStatement,
    /// <summary>A write through a local file handle that the engine closes.</summary>
    LocalFile,
    /// <summary>A local child process that the engine reaps.</summary>
    LocalProcess,
    /// <summary>A gateway operation observed in a terminal state.</summary>
    GatewayOperation,
    /// <summary>An HTTP or webhook request.</summary>
    Http,
    /// <summary>A message publish.</summary>
    MessagePublish,
    /// <summary>An email submission.</summary>
    EmailSubmit,
    /// <summary>A cloud SDK write or asynchronous job.</summary>
    CloudWrite,
    /// <summary>A remote file transfer.</summary>
    RemoteFileTransfer,
    /// <summary>A write to a source that does not say what kind of effect it is; its remote continuation is always unknown.</summary>
    Unclassified,
}

/// <summary>
/// One register entry: the three independent facts of the design contract R-1. <paramref name="Key"/> is the
/// deduplication key the sender fixed before the first send and reuses on every resend, when the
/// receiver honours one: the BigQuery job ID); entries that share
/// it are resends of one operation. <paramref name="Position"/> is the script position of the statement
/// that made the send, when the engine reported one.
/// </summary>
public sealed record EffectEntry(
    long Sequence,
    EffectKind Kind,
    string Target,
    EffectOutcome Outcome,
    bool HandoffAcknowledged,
    RemoteContinuation RemoteContinuation,
    string? Key = null,
    StatementPosition? Position = null);

/// <summary>
/// Where a statement starts in the script that ran it: a position, never the statement's text or data.
/// The line is relative to that script, so a statement in an included or EXEC'd script gives its line there.
/// </summary>
public readonly record struct StatementPosition(int Line, int Column);

/// <summary>Why a register does not settle the attempt's outcome.</summary>
[Flags]
public enum EffectAmbiguity
{
    None = 0,
    /// <summary>No register was produced for the attempt.</summary>
    Absent = 1,
    /// <summary>The register was not sealed.</summary>
    NotSealed = 2,
    /// <summary>More sends were begun than the register could hold.</summary>
    Overflowed = 4,
    /// <summary>At least one send is uncertain and no confirmed rollback covers it.</summary>
    Uncertain = 8,
    /// <summary>A send was attempted after sealing.</summary>
    BegunAfterSeal = 16,
}

/// <summary>The fixed-size sealed summary.</summary>
public sealed record EffectRegisterSummary(
    bool Sealed,
    bool Overflowed,
    long Begun,
    long Completed,
    long Uncertain,
    long RolledBack,
    long BegunAfterSeal,
    long RemoteContinuationOpen,
    long HandoffsAcknowledged)
{
    /// <summary>
    /// Record dispatch policy: an outcome is settled only by a register that is present, complete, sealed and
    /// not overflowed, with no uncertain entries outside a covering rollback. Anything else is
    /// ambiguous, whatever the run reported.
    /// </summary>
    public static EffectAmbiguity Assess(EffectRegisterSummary? summary)
    {
        if (summary is null) return EffectAmbiguity.Absent;
        var ambiguity = EffectAmbiguity.None;
        if (!summary.Sealed || summary.Begun > 0) ambiguity |= EffectAmbiguity.NotSealed;
        if (summary.Overflowed) ambiguity |= EffectAmbiguity.Overflowed;
        if (summary.Uncertain > 0) ambiguity |= EffectAmbiguity.Uncertain;
        if (summary.BegunAfterSeal > 0) ambiguity |= EffectAmbiguity.BegunAfterSeal;
        return ambiguity;
    }
}

/// <summary>A send was attempted after the attempt's register was sealed.</summary>
public sealed class EffectRegisterSealedException()
    : InvalidOperationException("The attempt's effect register is sealed; no further send may begin.");

/// <summary>
/// A send was attempted after the attempt's register reached its capacity. The send is refused before it starts,
/// so no effect happens that the register cannot record; the register is marked overflowed, which keeps the outcome
/// unsettled (E-5) and holds the attempt for recovery.
/// </summary>
public sealed class EffectRegisterCapacityExceededException()
    : InvalidOperationException("The attempt's effect register is full; no further send may begin.");

/// <summary>
/// The per-attempt effect register. One instance is shared by every
/// nested evaluator, included script and parallel writer of an attempt, so every member is
/// thread-safe. Dormant: no product path creates one yet.
/// </summary>
public sealed class EffectRegister
{
    /// <summary>Default entry capacity; a send past it is refused and marks the register overflowed.</summary>
    public const int DefaultCapacity = 100_000;

    private readonly object _sync = new();
    private readonly int _capacity;
    private readonly List<Slot> _entries = [];
    private readonly Dictionary<object, string> _enlistments = new(ReferenceEqualityComparer.Instance);
    private long _sequence;
    private bool _sealed;
    private bool _overflowed;
    private long _begunAfterSeal;

    public EffectRegister(int capacity = DefaultCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        _capacity = capacity;
    }

    /// <summary>
    /// Record 42c D-4: the remote-continuation default for each kind. Only the four contracts that
    /// prove the remote work ended give <see cref="RemoteContinuation.No"/>.
    /// </summary>
    public static RemoteContinuation DefaultRemoteContinuation(EffectKind kind) => kind switch
    {
        EffectKind.DatabaseStatement or EffectKind.LocalFile or EffectKind.LocalProcess
            or EffectKind.GatewayOperation => RemoteContinuation.No,
        _ => RemoteContinuation.Unknown,
    };

    public bool IsSealed { get { lock (_sync) return _sealed; } }

    /// <summary>The number of sends begun so far. A send refused for capacity never began and is not counted.</summary>
    public long Sequence { get { lock (_sync) return _sequence; } }

    /// <summary>
    /// Record 42c D-2: records that <paramref name="transaction"/> (by object identity) is the
    /// provider transaction of <paramref name="connectionName"/>. Only sends begun with an enlisted
    /// transaction can be cleared by its rollback.
    /// </summary>
    public void Enlist(string connectionName, object transaction)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionName);
        ArgumentNullException.ThrowIfNull(transaction);
        lock (_sync) _enlistments[transaction] = connectionName;
    }

    /// <summary>
    /// Record dispatch policy: call immediately before the send, inside any retry loop and before any inner
    /// catch; every retry begins a new entry. Dispose the scope without <see cref="EffectScope.Complete"/>
    /// on any exception or cancellation, and the entry becomes uncertain (E-2).
    /// </summary>
    /// <exception cref="EffectRegisterSealedException">The register is sealed; the send must not happen.</exception>
    /// <param name="key">The deduplication key shared by every resend of this operation, if the receiver honours one.</param>
    public EffectScope Begin(EffectKind kind, string target, object? transaction = null, string? key = null,
        StatementPosition? position = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        lock (_sync)
        {
            if (_sealed)
            {
                _begunAfterSeal++;
                throw new EffectRegisterSealedException();
            }
            if (_entries.Count >= _capacity)
            {
                // Refused before the send starts: running it unrecorded would leave an effect nobody can account for.
                _overflowed = true;
                throw new EffectRegisterCapacityExceededException();
            }
            var sequence = ++_sequence;
            var enlisted = transaction is not null && _enlistments.ContainsKey(transaction);
            var slot = new Slot(sequence, kind, target, enlisted ? transaction : null, key, position);
            _entries.Add(slot);
            return new EffectScope(this, slot);
        }
    }

    /// <summary>
    /// Record dispatch policy: a rollback clears only entries enlisted in the same transaction, and only when
    /// the provider confirms that it rolled back an active transaction. Anything else clears nothing.
    /// </summary>
    public void ReportRollback(object transaction, bool rolledBackActiveTransaction)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        if (!rolledBackActiveTransaction) return;
        lock (_sync)
        {
            foreach (var slot in _entries)
            {
                if (ReferenceEquals(slot.Transaction, transaction)
                    && slot.Outcome is EffectOutcome.Completed or EffectOutcome.Uncertain)
                    slot.Outcome = EffectOutcome.RolledBack;
            }
        }
    }

    /// <summary>
    /// Record dispatch policy: a commit with an unknown outcome makes every enlisted entry uncertain. Also used
    /// for a rollback that failed.
    /// </summary>
    public void ReportCommitUncertain(object transaction)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        lock (_sync)
        {
            foreach (var slot in _entries)
            {
                if (ReferenceEquals(slot.Transaction, transaction) && slot.Outcome == EffectOutcome.Completed)
                    slot.Outcome = EffectOutcome.Uncertain;
            }
        }
    }

    /// <summary>
    /// Record dispatch policy and D-3: call only after every writer has joined and transaction cleanup has
    /// finished. Every entry still begun becomes uncertain; later sends are refused and counted.
    /// </summary>
    public EffectRegisterSummary Seal()
    {
        lock (_sync)
        {
            if (!_sealed)
            {
                foreach (var slot in _entries)
                {
                    if (slot.Outcome == EffectOutcome.Begun) slot.Outcome = EffectOutcome.Uncertain;
                }
                _sealed = true;
            }
            return SummaryLocked();
        }
    }

    /// <summary>The current summary; after sealing it still counts refused sends (E-4).</summary>
    public EffectRegisterSummary Summary()
    {
        lock (_sync) return SummaryLocked();
    }

    /// <summary>A copy of every entry, in begin order.</summary>
    public IReadOnlyList<EffectEntry> Entries()
    {
        lock (_sync)
        {
            return _entries.Select(slot => new EffectEntry(slot.Sequence, slot.Kind, slot.Target, slot.Outcome,
                slot.HandoffAcknowledged, slot.Remote, slot.Key, slot.Position)).ToArray();
        }
    }

    internal void Conclude(Slot? slot, bool completed, bool handoffAcknowledged, RemoteContinuation? remote)
    {
        if (slot is null) return;
        lock (_sync)
        {
            // A send concluded after sealing was already made uncertain by Seal; it stays uncertain.
            if (slot.Outcome != EffectOutcome.Begun) return;
            slot.Outcome = completed ? EffectOutcome.Completed : EffectOutcome.Uncertain;
            slot.HandoffAcknowledged = handoffAcknowledged;
            slot.Remote = remote ?? DefaultRemoteContinuation(slot.Kind);
        }
    }

    private EffectRegisterSummary SummaryLocked()
    {
        long begun = 0, completed = 0, uncertain = 0, rolledBack = 0, open = 0, handoffs = 0;
        foreach (var slot in _entries)
        {
            switch (slot.Outcome)
            {
                case EffectOutcome.Begun: begun++; break;
                case EffectOutcome.Completed: completed++; break;
                case EffectOutcome.Uncertain: uncertain++; break;
                case EffectOutcome.RolledBack: rolledBack++; break;
            }
            if (slot.Outcome != EffectOutcome.RolledBack && slot.Remote != RemoteContinuation.No) open++;
            if (slot.HandoffAcknowledged) handoffs++;
        }
        return new EffectRegisterSummary(_sealed, _overflowed, begun, completed, uncertain, rolledBack,
            _begunAfterSeal, open, handoffs);
    }

    internal sealed class Slot(long sequence, EffectKind kind, string target, object? transaction, string? key,
        StatementPosition? position)
    {
        public string? Key { get; } = key;
        public StatementPosition? Position { get; } = position;
        public long Sequence { get; } = sequence;
        public EffectKind Kind { get; } = kind;
        public string Target { get; } = target;
        public object? Transaction { get; } = transaction;
        public EffectOutcome Outcome { get; set; } = EffectOutcome.Begun;
        public bool HandoffAcknowledged { get; set; }
        // Unknown until concluded: a begun or uncertain send may still be running remotely.
        public RemoteContinuation Remote { get; set; } = RemoteContinuation.Unknown;
    }
}

/// <summary>
/// One begun send. <see cref="Complete"/> records that the operation's contract supports the
/// conclusion that it took effect; disposing without it records the send as uncertain (E-2).
/// </summary>
public sealed class EffectScope : IDisposable
{
    private readonly EffectRegister _register;
    private readonly EffectRegister.Slot? _slot;
    private int _concluded;

    internal EffectScope(EffectRegister register, EffectRegister.Slot? slot)
    {
        _register = register;
        _slot = slot;
    }

    /// <param name="handoffAcknowledged">The remote side acknowledged the handoff.</param>
    /// <param name="remote">Overrides the kind's default (D-4), for example <see cref="RemoteContinuation.Yes"/>
    /// for a started server-side copy.</param>
    public void Complete(bool handoffAcknowledged = true, RemoteContinuation? remote = null)
    {
        if (Interlocked.Exchange(ref _concluded, 1) == 0)
            _register.Conclude(_slot, completed: true, handoffAcknowledged, remote);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _concluded, 1) == 0)
            _register.Conclude(_slot, completed: false, handoffAcknowledged: false, remote: RemoteContinuation.Unknown);
    }
}
