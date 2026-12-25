using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using ETL_SQL.Core.Common.Exceptions;

namespace ETL_SQL.Core.Execution.Effects;

/// <summary>Internal per-write outcome states (reuses the Stage 1A DD vocabulary).</summary>
public enum WriteOutcomeState
{
    Attempted,
    Written,
    Committed,
    RolledBack,
    Unknown,
}

/// <summary>Distinguishes primary destination writes from attributed quarantine writes.</summary>
public enum WriteMetricKind
{
    Written,
    Quarantined,
}

/// <summary>Fail-closed evaluation status for a per-target write metric predicate (PO D-2, D-5).</summary>
public enum TargetEvaluationStatus
{
    Settled,
    ObservedZero,
    UnevaluatedUnobserved,
    UnevaluatedPending,
    UnevaluatedUnknown,
    DryRunSettled,
    DryRunUnsupported,
}

/// <summary>Evaluation result of one <c>ROWS_WRITTEN</c> or <c>ROWS_QUARANTINED</c> predicate.</summary>
public sealed record TargetMetricEvaluation(
    TargetEvaluationStatus Status,
    long Value,
    long PendingRows,
    long RolledBackRows,
    long UnknownRows,
    long RejectedRows,
    long StreamingAcknowledgedRows,
    string? DiagnosticDetail);

/// <summary>Read-only per-target summary row for CLI <c>--quality-summary</c> and JSON output (PO D-9).</summary>
public sealed record TargetWriteSummary(
    string DisplayName,
    string TargetKind,
    long Committed,
    long Pending,
    long RolledBack,
    long Unknown,
    long Quarantined,
    long QuarantinePending,
    long QuarantineRolledBack,
    long QuarantineUnknown,
    long QuarantineRejected,
    long StreamingAcknowledged,
    bool IsDryRun,
    long? DryRunWouldWrite,
    long? DryRunWouldQuarantine);

/// <summary>Settled per-target metric record persisted to job history (excludes dry runs and unsettled metrics).</summary>
public sealed record TargetWriteRunMetric(
    string TargetKey,
    string DisplayName,
    string TargetKind,
    long? RowsWritten,
    long? RowsQuarantined,
    bool IsReplayRun = false);

/// <summary>
/// Thread-safe per-attempt tally of write outcomes keyed by <see cref="TargetIdentity"/>.
/// Shared by reference across nested evaluators, included scripts, and parallel forks (E-4).
/// Does not classify run outcomes or replace <see cref="EffectRegister"/>.
/// </summary>
public sealed class TargetWriteOutcomes
{
    private readonly object _sync = new();
    private readonly List<WriteSlot> _entries = [];
    private readonly List<DryRunSlot> _dryRunEntries = [];
    private readonly Dictionary<TargetIdentity, long> _quarantineRejected = new(TargetIdentityComparer.Instance);
    private readonly Dictionary<TargetIdentity, long> _quarantineBufferedPending = new(TargetIdentityComparer.Instance);
    private readonly Dictionary<TargetIdentity, TargetIdentity> _knownTargets = new(TargetIdentityComparer.Instance);
    private bool _sealed;
    private bool _isReplayRun;

    /// <summary>True when this attempt ran under <c>REPLAY QUARANTINE</c> (excluded from HISTORICAL baselines per PO D-6b).</summary>
    public bool IsReplayRun
    {
        get { lock (_sync) return _isReplayRun; }
        set { lock (_sync) _isReplayRun = value; }
    }

    public bool IsSealed { get { lock (_sync) return _sealed; } }

    /// <summary>Begins tracking a write operation in <see cref="WriteOutcomeState.Attempted"/> state.</summary>
    public WriteOutcomeScope BeginWrite(
        TargetIdentity target,
        WriteMetricKind metricKind,
        object? transaction = null,
        StatementPosition? position = null,
        bool isStreamingSink = false)
    {
        ArgumentNullException.ThrowIfNull(target);
        lock (_sync)
        {
            RememberTargetLocked(target);
            var slot = new WriteSlot(target, metricKind, transaction, position, isStreamingSink);
            _entries.Add(slot);
            return new WriteOutcomeScope(this, slot);
        }
    }

    /// <summary>Directly records an entry in <see cref="WriteOutcomeState.Unknown"/> state (e.g. pushed-down MERGE).</summary>
    public void RecordUnknown(
        TargetIdentity target,
        WriteMetricKind metricKind,
        long rows,
        string reason,
        StatementPosition? position = null,
        bool isStreamingSink = false,
        bool streamingAcknowledged = false)
    {
        ArgumentNullException.ThrowIfNull(target);
        lock (_sync)
        {
            RememberTargetLocked(target);
            _entries.Add(new WriteSlot(target, metricKind, null, position, isStreamingSink)
            {
                State = WriteOutcomeState.Unknown,
                Rows = Math.Max(0, rows),
                StreamingAcknowledged = streamingAcknowledged,
                DiagnosticReason = reason,
            });
        }
    }

    /// <summary>Directly records a settled write (used for atomic multi-target captures after commit/swap).</summary>
    public void RecordCompleted(
        TargetIdentity target,
        WriteMetricKind metricKind,
        long rows,
        object? transaction,
        bool isEnlistedInOpenTransaction,
        StatementPosition? position = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        lock (_sync)
        {
            RememberTargetLocked(target);
            var state = isEnlistedInOpenTransaction && transaction != null
                ? WriteOutcomeState.Written
                : WriteOutcomeState.Committed;
            _entries.Add(new WriteSlot(target, metricKind, state == WriteOutcomeState.Written ? transaction : null, position, false)
            {
                State = state,
                Rows = Math.Max(0, rows),
            });
        }
    }

    /// <summary>Records a dry-run (<c>WHAT IF</c>) would-write evaluation (PO D-5). Never enters history.</summary>
    public void RecordDryRun(
        TargetIdentity target,
        WriteMetricKind metricKind,
        long? wouldWriteRows,
        string? unsupportedReason = null,
        StatementPosition? position = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        lock (_sync)
        {
            RememberTargetLocked(target);
            _dryRunEntries.Add(new DryRunSlot(target, metricKind, wouldWriteRows, unsupportedReason, position));
        }
    }

    /// <summary>Tracks rows rejected by data-quality rules for the intended destination (kept distinct from persisted per PO D-6).</summary>
    public void RecordQuarantineRejected(TargetIdentity intendedTarget, long rows)
    {
        ArgumentNullException.ThrowIfNull(intendedTarget);
        if (rows <= 0) return;
        lock (_sync)
        {
            RememberTargetLocked(intendedTarget);
            _quarantineRejected.TryGetValue(intendedTarget, out var current);
            _quarantineRejected[intendedTarget] = current + rows;
        }
    }

    /// <summary>Tracks rows currently buffered in <c>QuarantineWriter</c> awaiting drain (PO D-6 pending state).</summary>
    public void AddQuarantineBufferedPending(TargetIdentity intendedTarget, long rows)
    {
        ArgumentNullException.ThrowIfNull(intendedTarget);
        if (rows <= 0) return;
        lock (_sync)
        {
            RememberTargetLocked(intendedTarget);
            _quarantineBufferedPending.TryGetValue(intendedTarget, out var current);
            _quarantineBufferedPending[intendedTarget] = current + rows;
        }
    }

    /// <summary>Decrements buffered pending rows when <c>QuarantineWriter</c> begins draining them.</summary>
    public void ClearQuarantineBufferedPending(TargetIdentity intendedTarget, long rows)
    {
        ArgumentNullException.ThrowIfNull(intendedTarget);
        if (rows <= 0) return;
        lock (_sync)
        {
            if (!_quarantineBufferedPending.TryGetValue(intendedTarget, out var current)) return;
            var next = current - rows;
            if (next <= 0) _quarantineBufferedPending.Remove(intendedTarget);
            else _quarantineBufferedPending[intendedTarget] = next;
        }
    }

    /// <summary>E-3 transition: marks all <see cref="WriteOutcomeState.Written"/> entries for <paramref name="transaction"/> as committed.</summary>
    public void ReportTransactionCommitted(object? transaction)
    {
        if (transaction is null) return;
        lock (_sync)
        {
            foreach (var slot in _entries)
            {
                if (ReferenceEquals(slot.Transaction, transaction) && slot.State == WriteOutcomeState.Written)
                    slot.State = WriteOutcomeState.Committed;
            }
        }
    }

    /// <summary>E-3 transition: marks <see cref="WriteOutcomeState.Attempted"/> or <see cref="WriteOutcomeState.Written"/> entries as unknown.</summary>
    public void ReportTransactionCommitUncertain(object? transaction, string? reason = null)
    {
        if (transaction is null) return;
        lock (_sync)
        {
            foreach (var slot in _entries)
            {
                if (ReferenceEquals(slot.Transaction, transaction)
                    && slot.State is WriteOutcomeState.Attempted or WriteOutcomeState.Written)
                {
                    slot.State = WriteOutcomeState.Unknown;
                    slot.DiagnosticReason ??= reason ?? "transaction commit outcome is unknown";
                }
            }
        }
    }

    /// <summary>E-3 transition: marks entries for <paramref name="transaction"/> rolled back when confirmed, or unknown otherwise.</summary>
    public void ReportTransactionRolledBack(object? transaction, bool confirmed, string? reason = null)
    {
        if (transaction is null) return;
        lock (_sync)
        {
            foreach (var slot in _entries)
            {
                if (!ReferenceEquals(slot.Transaction, transaction)) continue;
                if (confirmed)
                {
                    if (slot.State is WriteOutcomeState.Written or WriteOutcomeState.Unknown or WriteOutcomeState.Attempted)
                        slot.State = WriteOutcomeState.RolledBack;
                }
                else if (slot.State is WriteOutcomeState.Written or WriteOutcomeState.Attempted)
                {
                    slot.State = WriteOutcomeState.Unknown;
                    slot.DiagnosticReason ??= reason ?? "transaction rollback was not confirmed";
                }
            }
        }
    }

    /// <summary>Seals the tally at attempt end: any still-attempted entry becomes unknown (E-4).</summary>
    public void Seal()
    {
        lock (_sync)
        {
            if (_sealed) return;
            foreach (var slot in _entries)
            {
                if (slot.State == WriteOutcomeState.Attempted)
                {
                    slot.State = WriteOutcomeState.Unknown;
                    slot.DiagnosticReason ??= "write was still in progress when execution ended";
                }
            }
            _sealed = true;
        }
    }

    /// <summary>Resets all state for a fresh run attempt (e.g. persistent REPL run or resume attempt per PO D-8).</summary>
    public void Clear()
    {
        lock (_sync)
        {
            _entries.Clear();
            _dryRunEntries.Clear();
            _quarantineRejected.Clear();
            _quarantineBufferedPending.Clear();
            _knownTargets.Clear();
            _sealed = false;
            _isReplayRun = false;
        }
    }

    /// <summary>Evaluates <paramref name="metricKind"/> for <paramref name="queryTarget"/> using fail-closed rules (PO D-2, D-5, D-7).</summary>
    public TargetMetricEvaluation Evaluate(
        TargetIdentity queryTarget,
        WriteMetricKind metricKind,
        bool isWhatIf,
        bool isUnqualifiedPredicate,
        string? jobName = null)
    {
        ArgumentNullException.ThrowIfNull(queryTarget);
        lock (_sync)
        {
            var matched = ResolveMatchedTargetLocked(queryTarget, metricKind, isWhatIf, isUnqualifiedPredicate, jobName);
            _quarantineRejected.TryGetValue(matched, out var rejectedRows);
            _quarantineBufferedPending.TryGetValue(matched, out var bufferedPending);

            if (isWhatIf)
            {
                var dryRuns = _dryRunEntries
                    .Where(d => d.MetricKind == metricKind && TargetIdentityComparer.Instance.Equals(d.Target, matched))
                    .ToList();
                if (dryRuns.Count == 0)
                {
                    return new TargetMetricEvaluation(
                        TargetEvaluationStatus.UnevaluatedUnobserved,
                        0, 0, 0, 0, rejectedRows, 0,
                        "no write to this target was observed in this run");
                }

                var unsupported = dryRuns.FirstOrDefault(d => !d.WouldWriteRows.HasValue);
                if (unsupported != null)
                {
                    return new TargetMetricEvaluation(
                        TargetEvaluationStatus.DryRunUnsupported,
                        0, 0, 0, 0, rejectedRows, 0,
                        unsupported.UnsupportedReason ?? "dry run not supported for this operation");
                }

                return new TargetMetricEvaluation(
                    TargetEvaluationStatus.DryRunSettled,
                    dryRuns.Sum(d => d.WouldWriteRows!.Value),
                    0, 0, 0, rejectedRows, 0, null);
            }

            var relevant = _entries
                .Where(e => e.MetricKind == metricKind && TargetIdentityComparer.Instance.Equals(e.Target, matched))
                .ToList();

            var pendingBuffered = metricKind == WriteMetricKind.Quarantined ? bufferedPending : 0;
            if (relevant.Count == 0 && pendingBuffered == 0)
            {
                return new TargetMetricEvaluation(
                    TargetEvaluationStatus.UnevaluatedUnobserved,
                    0, 0, 0, 0, rejectedRows, 0,
                    "no write to this target was observed in this run");
            }

            long committed = 0, pending = pendingBuffered, rolledBack = 0, unknown = 0, streamingAck = 0;
            string? unknownDetail = null;
            string? pendingDetail = pendingBuffered > 0
                ? $"{pendingBuffered:N0} quarantine rows buffered awaiting flush"
                : null;
            bool hasUnknown = false;
            bool hasPending = pendingBuffered > 0;
            bool hasOpenTxPending = false;

            foreach (var entry in relevant)
            {
                if (entry.StreamingAcknowledged) streamingAck += entry.Rows;
                switch (entry.State)
                {
                    case WriteOutcomeState.Committed:
                        committed += entry.Rows;
                        break;
                    case WriteOutcomeState.RolledBack:
                        rolledBack += entry.Rows;
                        break;
                    case WriteOutcomeState.Written:
                        hasPending = true;
                        hasOpenTxPending = true;
                        pending += entry.Rows;
                        break;
                    case WriteOutcomeState.Attempted:
                        hasPending = true;
                        pending += entry.Rows;
                        pendingDetail ??= entry.Position is { Line: > 0 } pos
                            ? $"write in progress at line {pos.Line}"
                            : "write in progress";
                        break;
                    case WriteOutcomeState.Unknown:
                        hasUnknown = true;
                        unknown += entry.Rows;
                        unknownDetail ??= FormatUnknownDetail(entry);
                        break;
                }
            }

            if (hasUnknown)
            {
                return new TargetMetricEvaluation(
                    TargetEvaluationStatus.UnevaluatedUnknown,
                    committed, pending, rolledBack, unknown, rejectedRows, streamingAck,
                    unknownDetail ?? "write outcome is unknown");
            }

            if (hasPending)
            {
                var detail = hasOpenTxPending
                    ? $"{pending:N0} rows written in an open transaction; {committed:N0} committed"
                    : pendingDetail ?? $"{pending:N0} rows pending; {committed:N0} committed";
                return new TargetMetricEvaluation(
                    TargetEvaluationStatus.UnevaluatedPending,
                    committed, pending, rolledBack, unknown, rejectedRows, streamingAck,
                    detail);
            }

            return new TargetMetricEvaluation(
                committed == 0 ? TargetEvaluationStatus.ObservedZero : TargetEvaluationStatus.Settled,
                committed, 0, rolledBack, 0, rejectedRows, streamingAck, null);
        }
    }

    /// <summary>Builds read-only per-target summaries for CLI and JSON output (PO D-9).</summary>
    public IReadOnlyList<TargetWriteSummary> GetSummaries()
    {
        lock (_sync)
        {
            var targets = _knownTargets.Values
                .OrderBy(t => t.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(t => t.HistoryKey, StringComparer.Ordinal)
                .ToList();

            var summaries = new List<TargetWriteSummary>(targets.Count);
            foreach (var target in targets)
            {
                long committed = 0, pending = 0, rolledBack = 0, unknown = 0, streamingAck = 0;
                long qCommitted = 0, qPending = 0, qRolledBack = 0, qUnknown = 0;

                foreach (var entry in _entries.Where(e => TargetIdentityComparer.Instance.Equals(e.Target, target)))
                {
                    if (entry.StreamingAcknowledged) streamingAck += entry.Rows;
                    if (entry.MetricKind == WriteMetricKind.Written)
                    {
                        switch (entry.State)
                        {
                            case WriteOutcomeState.Committed: committed += entry.Rows; break;
                            case WriteOutcomeState.Attempted or WriteOutcomeState.Written: pending += entry.Rows; break;
                            case WriteOutcomeState.RolledBack: rolledBack += entry.Rows; break;
                            case WriteOutcomeState.Unknown: unknown += entry.Rows; break;
                        }
                    }
                    else
                    {
                        switch (entry.State)
                        {
                            case WriteOutcomeState.Committed: qCommitted += entry.Rows; break;
                            case WriteOutcomeState.Attempted or WriteOutcomeState.Written: qPending += entry.Rows; break;
                            case WriteOutcomeState.RolledBack: qRolledBack += entry.Rows; break;
                            case WriteOutcomeState.Unknown: qUnknown += entry.Rows; break;
                        }
                    }
                }

                _quarantineRejected.TryGetValue(target, out var qRejected);
                _quarantineBufferedPending.TryGetValue(target, out var qBuffered);
                qPending += qBuffered;

                var dryRuns = _dryRunEntries
                    .Where(d => TargetIdentityComparer.Instance.Equals(d.Target, target))
                    .ToList();
                bool isDryRun = dryRuns.Count > 0 && !_entries.Any(e => TargetIdentityComparer.Instance.Equals(e.Target, target));
                long? dryWrite = null;
                long? dryQuarantine = null;
                if (dryRuns.Count > 0)
                {
                    var w = dryRuns.Where(d => d.MetricKind == WriteMetricKind.Written).ToList();
                    if (w.Count > 0 && w.All(d => d.WouldWriteRows.HasValue))
                        dryWrite = w.Sum(d => d.WouldWriteRows!.Value);
                    var q = dryRuns.Where(d => d.MetricKind == WriteMetricKind.Quarantined).ToList();
                    if (q.Count > 0 && q.All(d => d.WouldWriteRows.HasValue))
                        dryQuarantine = q.Sum(d => d.WouldWriteRows!.Value);
                }

                summaries.Add(new TargetWriteSummary(
                    TargetIdentity.SanitizeDisplayName(target.DisplayName),
                    target.Kind.ToString().ToLowerInvariant(),
                    committed,
                    pending,
                    rolledBack,
                    unknown,
                    qCommitted,
                    qPending,
                    qRolledBack,
                    qUnknown,
                    qRejected,
                    streamingAck,
                    isDryRun,
                    dryWrite,
                    dryQuarantine));
            }
            return summaries;
        }
    }

    /// <summary>Returns settled non-dry-run per-target metrics eligible for job history persistence.</summary>
    public IReadOnlyList<TargetWriteRunMetric> GetSettledHistoryMetrics()
    {
        lock (_sync)
        {
            var results = new List<TargetWriteRunMetric>();
            foreach (var target in _knownTargets.Values.OrderBy(t => t.HistoryKey, StringComparer.Ordinal))
            {
                long? settledWritten = ComputeSettledLocked(target, WriteMetricKind.Written);
                long? settledQuarantined = ComputeSettledLocked(target, WriteMetricKind.Quarantined);
                if (settledWritten.HasValue || settledQuarantined.HasValue)
                {
                    results.Add(new TargetWriteRunMetric(
                        target.HistoryKey,
                        TargetIdentity.SanitizeDisplayName(target.DisplayName),
                        target.Kind.ToString().ToLowerInvariant(),
                        settledWritten,
                        settledQuarantined,
                        _isReplayRun));
                }
            }
            return results;
        }
    }

    internal void Conclude(
        WriteSlot slot,
        bool completed,
        long rows,
        bool isEnlistedInOpenTransaction,
        bool isConfirmed,
        string? unknownReason)
    {
        lock (_sync)
        {
            if (slot.State != WriteOutcomeState.Attempted) return;
            slot.Rows = Math.Max(0, rows);

            if (!completed)
            {
                slot.State = WriteOutcomeState.Unknown;
                slot.DiagnosticReason = unknownReason ?? "write did not complete";
                return;
            }

            // PO D-7: receiver acknowledgment is not durable commitment; streaming sinks are deferred from ROWS_WRITTEN.
            if (slot.IsStreamingSink)
            {
                slot.StreamingAcknowledged = true;
                slot.State = WriteOutcomeState.Unknown;
                slot.DiagnosticReason = unknownReason ?? "receiver acknowledgment is not durable commitment (streaming sink deferred)";
                return;
            }

            if (!isConfirmed)
            {
                slot.State = WriteOutcomeState.Unknown;
                slot.DiagnosticReason = unknownReason ?? "connector did not confirm the written row count";
                return;
            }

            if (isEnlistedInOpenTransaction && slot.Transaction != null)
            {
                slot.State = WriteOutcomeState.Written;
                return;
            }

            slot.State = WriteOutcomeState.Committed;
        }
    }

    private long? ComputeSettledLocked(TargetIdentity target, WriteMetricKind metricKind)
    {
        var relevant = _entries
            .Where(e => e.MetricKind == metricKind && TargetIdentityComparer.Instance.Equals(e.Target, target))
            .ToList();
        if (relevant.Count == 0) return null;
        if (metricKind == WriteMetricKind.Quarantined
            && _quarantineBufferedPending.TryGetValue(target, out var buffered) && buffered > 0)
            return null;
        if (relevant.Any(e => e.State is WriteOutcomeState.Attempted or WriteOutcomeState.Written or WriteOutcomeState.Unknown))
            return null;
        return relevant.Where(e => e.State == WriteOutcomeState.Committed).Sum(e => e.Rows);
    }

    private TargetIdentity ResolveMatchedTargetLocked(
        TargetIdentity queryTarget,
        WriteMetricKind metricKind,
        bool isWhatIf,
        bool isUnqualifiedPredicate,
        string? jobName)
    {
        bool HasMatch(TargetIdentity t) => isWhatIf
            ? _dryRunEntries.Any(d => d.MetricKind == metricKind && TargetIdentityComparer.Instance.Equals(d.Target, t))
            : _entries.Any(e => e.MetricKind == metricKind && TargetIdentityComparer.Instance.Equals(e.Target, t))
                || (metricKind == WriteMetricKind.Quarantined && _quarantineBufferedPending.ContainsKey(t));

        if (HasMatch(queryTarget))
            return _knownTargets.TryGetValue(queryTarget, out var known) ? known : queryTarget;

        // Unqualified predicate names never cross the #temp / non-temp boundary (V-22, V-31),
        // and reject ambiguity when multiple non-temp targets share the bare table name (V-23).
        if (!isUnqualifiedPredicate || queryTarget.Kind == TargetKind.Temp)
            return queryTarget;

        var bare = queryTarget.BareObjectName;
        var candidates = _knownTargets.Values
            .Where(t => t.Kind != TargetKind.Temp
                && HasMatch(t)
                && string.Equals(t.BareObjectName, bare, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (candidates.Count > 1)
        {
            var jobPrefix = string.IsNullOrWhiteSpace(jobName) ? "" : $"ASSERT JOB {jobName}: ";
            throw new ExecutionException(
                $"{jobPrefix}'{queryTarget.DisplayName}' is ambiguous — more than one target in this run matches '{bare}' " +
                $"({string.Join(", ", candidates.Select(c => c.DisplayName))}). Use a fully qualified target reference.");
        }

        return candidates.Count == 1 ? candidates[0] : queryTarget;
    }

    private void RememberTargetLocked(TargetIdentity target)
    {
        if (!_knownTargets.ContainsKey(target))
            _knownTargets[target] = target;
    }

    private static string FormatUnknownDetail(WriteSlot slot)
    {
        var location = slot.Position is { Line: > 0 } pos ? $" at line {pos.Line}" : string.Empty;
        if (slot.StreamingAcknowledged)
            return slot.DiagnosticReason ?? $"receiver acknowledgment is not durable commitment ({slot.Rows:N0} acknowledged{location})";
        if (!string.IsNullOrWhiteSpace(slot.DiagnosticReason))
            return slot.DiagnosticReason.Contains("line ", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(location)
                ? slot.DiagnosticReason
                : $"{slot.DiagnosticReason}{location}";
        return slot.Rows > 0
            ? $"outcome of {slot.Rows:N0} rows unknown{location}"
            : $"write outcome is unknown{location}";
    }

    internal sealed class WriteSlot(
        TargetIdentity target,
        WriteMetricKind metricKind,
        object? transaction,
        StatementPosition? position,
        bool isStreamingSink)
    {
        public TargetIdentity Target { get; } = target;
        public WriteMetricKind MetricKind { get; } = metricKind;
        public object? Transaction { get; } = transaction;
        public StatementPosition? Position { get; } = position;
        public bool IsStreamingSink { get; } = isStreamingSink;
        public WriteOutcomeState State { get; set; } = WriteOutcomeState.Attempted;
        public long Rows { get; set; }
        public bool StreamingAcknowledged { get; set; }
        public string? DiagnosticReason { get; set; }
    }

    private sealed record DryRunSlot(
        TargetIdentity Target,
        WriteMetricKind MetricKind,
        long? WouldWriteRows,
        string? UnsupportedReason,
        StatementPosition? Position);
}

/// <summary>Scoped handle for one begun target write. Disposing without <see cref="Complete"/> marks it unknown.</summary>
public sealed class WriteOutcomeScope : IDisposable
{
    private readonly TargetWriteOutcomes? _owner;
    private readonly TargetWriteOutcomes.WriteSlot? _slot;
    private int _concluded;

    internal WriteOutcomeScope(TargetWriteOutcomes? owner, TargetWriteOutcomes.WriteSlot? slot)
    {
        _owner = owner;
        _slot = slot;
    }

    public void Complete(
        long rows,
        bool isEnlistedInOpenTransaction = false,
        bool isConfirmed = true,
        string? unknownReason = null)
    {
        if (Interlocked.Exchange(ref _concluded, 1) == 0 && _owner != null && _slot != null)
            _owner.Conclude(_slot, completed: true, rows, isEnlistedInOpenTransaction, isConfirmed, unknownReason);
    }

    public void Fail(long rows = 0, string? reason = null)
    {
        if (Interlocked.Exchange(ref _concluded, 1) == 0 && _owner != null && _slot != null)
            _owner.Conclude(_slot, completed: false, rows, isEnlistedInOpenTransaction: false, isConfirmed: false, reason);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _concluded, 1) == 0 && _owner != null && _slot != null)
            _owner.Conclude(_slot, completed: false, rows: 0, isEnlistedInOpenTransaction: false, isConfirmed: false, unknownReason: null);
    }
}
