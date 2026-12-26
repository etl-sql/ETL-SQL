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
/// Settled writes are folded into per-target counters so only open writes stay tracked in lists.
/// Does not classify run outcomes or replace <see cref="EffectRegister"/>.
/// </summary>
public sealed class TargetWriteOutcomes
{
    private readonly object _sync = new();
    private readonly Dictionary<TargetIdentity, TargetCounters> _counters = new(TargetIdentityComparer.Instance);
    private readonly HashSet<WriteSlot> _openAttempted = [];
    private readonly Dictionary<object, List<WriteSlot>> _openByTransaction = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<TargetIdentity, List<WriteSlot>> _openByTarget = new(TargetIdentityComparer.Instance);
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

    /// <summary>Number of currently open (unfolded) write slots retained in memory.</summary>
    internal int OpenSlotCount
    {
        get
        {
            lock (_sync)
            {
                var count = 0;
                foreach (var list in _openByTarget.Values) count += list.Count;
                return count;
            }
        }
    }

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
            _openAttempted.Add(slot);
            AddOpenByTargetLocked(slot);
            if (transaction != null) AddOpenByTransactionLocked(transaction, slot);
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
            var counters = GetOrCreateCountersLocked(target).For(metricKind);
            var normalizedRows = Math.Max(0, rows);
            counters.HasObserved = true;
            counters.HasUnknown = true;
            counters.Unknown += normalizedRows;
            if (streamingAcknowledged) counters.StreamingAcknowledged += normalizedRows;
            counters.FirstUnknownDetail ??= FormatUnknownDetail(normalizedRows, position, streamingAcknowledged, reason);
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
            var normalizedRows = Math.Max(0, rows);
            if (isEnlistedInOpenTransaction && transaction != null)
            {
                var slot = new WriteSlot(target, metricKind, transaction, position, false)
                {
                    State = WriteOutcomeState.Written,
                    Rows = normalizedRows,
                };
                AddOpenByTargetLocked(slot);
                AddOpenByTransactionLocked(transaction, slot);
                return;
            }

            var counters = GetOrCreateCountersLocked(target).For(metricKind);
            counters.HasObserved = true;
            counters.Committed += normalizedRows;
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
            if (!_openByTransaction.TryGetValue(transaction, out var slots)) return;
            for (int i = slots.Count - 1; i >= 0; i--)
            {
                var slot = slots[i];
                if (slot.State != WriteOutcomeState.Written) continue;
                slot.State = WriteOutcomeState.Committed;
                FoldSlotIntoCountersLocked(slot);
                RemoveOpenByTargetLocked(slot);
                slots.RemoveAt(i);
            }
            if (slots.Count == 0) _openByTransaction.Remove(transaction);
        }
    }

    /// <summary>E-3 transition: marks <see cref="WriteOutcomeState.Attempted"/> or <see cref="WriteOutcomeState.Written"/> entries as unknown.</summary>
    public void ReportTransactionCommitUncertain(object? transaction, string? reason = null)
    {
        if (transaction is null) return;
        lock (_sync)
        {
            if (!_openByTransaction.TryGetValue(transaction, out var slots)) return;
            foreach (var slot in slots)
            {
                if (slot.State is WriteOutcomeState.Attempted or WriteOutcomeState.Written)
                {
                    _openAttempted.Remove(slot);
                    slot.State = WriteOutcomeState.Unknown;
                    slot.DiagnosticReason ??= reason ?? "transaction commit outcome is unknown";
                    // Keep in _openByTransaction and _openByTarget so a subsequent confirmed rollback
                    // on this transaction can still transition it to RolledBack.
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
            if (!_openByTransaction.TryGetValue(transaction, out var slots)) return;
            for (int i = slots.Count - 1; i >= 0; i--)
            {
                var slot = slots[i];
                if (confirmed)
                {
                    if (slot.State is WriteOutcomeState.Written or WriteOutcomeState.Unknown or WriteOutcomeState.Attempted)
                    {
                        _openAttempted.Remove(slot);
                        slot.State = WriteOutcomeState.RolledBack;
                        FoldSlotIntoCountersLocked(slot);
                        RemoveOpenByTargetLocked(slot);
                        slots.RemoveAt(i);
                    }
                }
                else if (slot.State is WriteOutcomeState.Written or WriteOutcomeState.Attempted)
                {
                    _openAttempted.Remove(slot);
                    slot.State = WriteOutcomeState.Unknown;
                    slot.DiagnosticReason ??= reason ?? "transaction rollback was not confirmed";
                    FoldSlotIntoCountersLocked(slot);
                    RemoveOpenByTargetLocked(slot);
                    slots.RemoveAt(i);
                }
                else if (slot.State == WriteOutcomeState.Unknown)
                {
                    FoldSlotIntoCountersLocked(slot);
                    RemoveOpenByTargetLocked(slot);
                    slots.RemoveAt(i);
                }
            }
            if (slots.Count == 0) _openByTransaction.Remove(transaction);
        }
    }

    /// <summary>Seals the tally at attempt end: any still-attempted entry becomes unknown (E-4).</summary>
    public void Seal()
    {
        lock (_sync)
        {
            if (_sealed) return;
            if (_openAttempted.Count > 0)
            {
                foreach (var slot in _openAttempted)
                {
                    if (slot.State != WriteOutcomeState.Attempted) continue;
                    slot.State = WriteOutcomeState.Unknown;
                    slot.DiagnosticReason ??= "write was still in progress when execution ended";
                    FoldSlotIntoCountersLocked(slot);
                    RemoveOpenByTargetLocked(slot);
                    if (slot.Transaction != null) RemoveOpenByTransactionLocked(slot.Transaction, slot);
                }
                _openAttempted.Clear();
            }
            _sealed = true;
        }
    }

    /// <summary>Resets all state for a fresh run attempt (e.g. persistent REPL run or resume attempt per PO D-8).</summary>
    public void Clear()
    {
        lock (_sync)
        {
            _counters.Clear();
            _openAttempted.Clear();
            _openByTransaction.Clear();
            _openByTarget.Clear();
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

            var counters = _counters.TryGetValue(matched, out var tc) ? tc.For(metricKind) : null;
            var openSlots = _openByTarget.TryGetValue(matched, out var list) ? list : null;
            bool hasOpenForKind = false;
            if (openSlots != null)
            {
                foreach (var s in openSlots)
                {
                    if (s.MetricKind == metricKind)
                    {
                        hasOpenForKind = true;
                        break;
                    }
                }
            }

            var pendingBuffered = metricKind == WriteMetricKind.Quarantined ? bufferedPending : 0;
            bool hasObserved = (counters?.HasObserved ?? false) || hasOpenForKind;
            if (!hasObserved && pendingBuffered == 0)
            {
                return new TargetMetricEvaluation(
                    TargetEvaluationStatus.UnevaluatedUnobserved,
                    0, 0, 0, 0, rejectedRows, 0,
                    "no write to this target was observed in this run");
            }

            long committed = counters?.Committed ?? 0;
            long pending = pendingBuffered;
            long rolledBack = counters?.RolledBack ?? 0;
            long unknown = counters?.Unknown ?? 0;
            long streamingAck = counters?.StreamingAcknowledged ?? 0;
            string? unknownDetail = counters?.FirstUnknownDetail;
            string? pendingDetail = pendingBuffered > 0
                ? $"{pendingBuffered:N0} quarantine rows buffered awaiting flush"
                : null;
            bool hasUnknown = counters?.HasUnknown ?? false;
            bool hasPending = pendingBuffered > 0;
            bool hasOpenTxPending = false;

            if (openSlots != null)
            {
                foreach (var entry in openSlots)
                {
                    if (entry.MetricKind != metricKind) continue;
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
                _counters.TryGetValue(target, out var tc);
                var wCounters = tc?.Written;
                var qCounters = tc?.Quarantined;

                long committed = wCounters?.Committed ?? 0;
                long pending = 0;
                long rolledBack = wCounters?.RolledBack ?? 0;
                long unknown = wCounters?.Unknown ?? 0;
                long qCommitted = qCounters?.Committed ?? 0;
                long qPending = 0;
                long qRolledBack = qCounters?.RolledBack ?? 0;
                long qUnknown = qCounters?.Unknown ?? 0;
                long streamingAck = (wCounters?.StreamingAcknowledged ?? 0) + (qCounters?.StreamingAcknowledged ?? 0);

                bool hasRealEntries = (wCounters?.HasObserved ?? false) || (qCounters?.HasObserved ?? false);
                if (_openByTarget.TryGetValue(target, out var openSlots) && openSlots.Count > 0)
                {
                    hasRealEntries = true;
                    foreach (var entry in openSlots)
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
                }

                _quarantineRejected.TryGetValue(target, out var qRejected);
                _quarantineBufferedPending.TryGetValue(target, out var qBuffered);
                qPending += qBuffered;

                var dryRuns = _dryRunEntries
                    .Where(d => TargetIdentityComparer.Instance.Equals(d.Target, target))
                    .ToList();
                bool isDryRun = dryRuns.Count > 0 && !hasRealEntries;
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
            _openAttempted.Remove(slot);
            slot.Rows = Math.Max(0, rows);

            if (!completed)
            {
                slot.State = WriteOutcomeState.Unknown;
                slot.DiagnosticReason = unknownReason ?? "write did not complete";
                FoldAndRemoveSlotLocked(slot);
                return;
            }

            // PO D-7: receiver acknowledgment is not durable commitment; streaming sinks are deferred from ROWS_WRITTEN.
            if (slot.IsStreamingSink)
            {
                slot.StreamingAcknowledged = true;
                slot.State = WriteOutcomeState.Unknown;
                slot.DiagnosticReason = unknownReason ?? "receiver acknowledgment is not durable commitment (streaming sink deferred)";
                FoldAndRemoveSlotLocked(slot);
                return;
            }

            if (!isConfirmed)
            {
                slot.State = WriteOutcomeState.Unknown;
                slot.DiagnosticReason = unknownReason ?? "connector did not confirm the written row count";
                FoldAndRemoveSlotLocked(slot);
                return;
            }

            if (isEnlistedInOpenTransaction && slot.Transaction != null)
            {
                slot.State = WriteOutcomeState.Written;
                return;
            }

            slot.State = WriteOutcomeState.Committed;
            FoldAndRemoveSlotLocked(slot);
        }
    }

    private void FoldAndRemoveSlotLocked(WriteSlot slot)
    {
        FoldSlotIntoCountersLocked(slot);
        RemoveOpenByTargetLocked(slot);
        if (slot.Transaction != null)
            RemoveOpenByTransactionLocked(slot.Transaction, slot);
    }

    private void FoldSlotIntoCountersLocked(WriteSlot slot)
    {
        var counters = GetOrCreateCountersLocked(slot.Target).For(slot.MetricKind);
        counters.HasObserved = true;
        if (slot.StreamingAcknowledged) counters.StreamingAcknowledged += slot.Rows;

        switch (slot.State)
        {
            case WriteOutcomeState.Committed:
                counters.Committed += slot.Rows;
                break;
            case WriteOutcomeState.RolledBack:
                counters.RolledBack += slot.Rows;
                break;
            case WriteOutcomeState.Unknown:
                counters.HasUnknown = true;
                counters.Unknown += slot.Rows;
                counters.FirstUnknownDetail ??= FormatUnknownDetail(slot);
                break;
        }
    }

    private TargetCounters GetOrCreateCountersLocked(TargetIdentity target)
    {
        if (!_counters.TryGetValue(target, out var tc))
        {
            tc = new TargetCounters();
            _counters[target] = tc;
        }
        return tc;
    }

    private void AddOpenByTargetLocked(WriteSlot slot)
    {
        if (!_openByTarget.TryGetValue(slot.Target, out var list))
        {
            list = [];
            _openByTarget[slot.Target] = list;
        }
        list.Add(slot);
    }

    private void RemoveOpenByTargetLocked(WriteSlot slot)
    {
        if (!_openByTarget.TryGetValue(slot.Target, out var list)) return;
        list.Remove(slot);
        if (list.Count == 0) _openByTarget.Remove(slot.Target);
    }

    private void AddOpenByTransactionLocked(object transaction, WriteSlot slot)
    {
        if (!_openByTransaction.TryGetValue(transaction, out var list))
        {
            list = [];
            _openByTransaction[transaction] = list;
        }
        list.Add(slot);
    }

    private void RemoveOpenByTransactionLocked(object transaction, WriteSlot slot)
    {
        if (!_openByTransaction.TryGetValue(transaction, out var list)) return;
        list.Remove(slot);
        if (list.Count == 0) _openByTransaction.Remove(transaction);
    }

    private long? ComputeSettledLocked(TargetIdentity target, WriteMetricKind metricKind)
    {
        var counters = _counters.TryGetValue(target, out var tc) ? tc.For(metricKind) : null;
        bool hasObserved = counters?.HasObserved ?? false;
        long committed = counters?.Committed ?? 0;

        if (_openByTarget.TryGetValue(target, out var openSlots))
        {
            foreach (var entry in openSlots)
            {
                if (entry.MetricKind != metricKind) continue;
                hasObserved = true;
                if (entry.State is WriteOutcomeState.Attempted or WriteOutcomeState.Written or WriteOutcomeState.Unknown)
                    return null;
                if (entry.State == WriteOutcomeState.Committed)
                    committed += entry.Rows;
            }
        }

        if (!hasObserved) return null;
        if (metricKind == WriteMetricKind.Quarantined
            && _quarantineBufferedPending.TryGetValue(target, out var buffered) && buffered > 0)
            return null;
        if (counters?.HasUnknown == true) return null;
        return committed;
    }

    private TargetIdentity ResolveMatchedTargetLocked(
        TargetIdentity queryTarget,
        WriteMetricKind metricKind,
        bool isWhatIf,
        bool isUnqualifiedPredicate,
        string? jobName)
    {
        bool HasMatch(TargetIdentity t)
        {
            if (isWhatIf)
                return _dryRunEntries.Any(d => d.MetricKind == metricKind && TargetIdentityComparer.Instance.Equals(d.Target, t));
            if (_counters.TryGetValue(t, out var tc) && tc.For(metricKind).HasObserved)
                return true;
            if (_openByTarget.TryGetValue(t, out var open) && open.Any(e => e.MetricKind == metricKind))
                return true;
            return metricKind == WriteMetricKind.Quarantined && _quarantineBufferedPending.ContainsKey(t);
        }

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

    private static string FormatUnknownDetail(WriteSlot slot) =>
        FormatUnknownDetail(slot.Rows, slot.Position, slot.StreamingAcknowledged, slot.DiagnosticReason);

    private static string FormatUnknownDetail(long rows, StatementPosition? position, bool streamingAcknowledged, string? diagnosticReason)
    {
        var location = position is { Line: > 0 } pos ? $" at line {pos.Line}" : string.Empty;
        if (streamingAcknowledged)
            return diagnosticReason ?? $"receiver acknowledgment is not durable commitment ({rows:N0} acknowledged{location})";
        if (!string.IsNullOrWhiteSpace(diagnosticReason))
            return diagnosticReason.Contains("line ", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(location)
                ? diagnosticReason
                : $"{diagnosticReason}{location}";
        return rows > 0
            ? $"outcome of {rows:N0} rows unknown{location}"
            : $"write outcome is unknown{location}";
    }

    private sealed class TargetCounters
    {
        public MetricCounters Written { get; } = new();
        public MetricCounters Quarantined { get; } = new();

        public MetricCounters For(WriteMetricKind kind) =>
            kind == WriteMetricKind.Quarantined ? Quarantined : Written;
    }

    private sealed class MetricCounters
    {
        public bool HasObserved { get; set; }
        public long Committed { get; set; }
        public long RolledBack { get; set; }
        public long Unknown { get; set; }
        public bool HasUnknown { get; set; }
        public string? FirstUnknownDetail { get; set; }
        public long StreamingAcknowledged { get; set; }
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
