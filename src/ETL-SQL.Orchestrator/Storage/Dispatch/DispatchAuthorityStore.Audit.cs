using ETL_SQL.Core.Governance;
using ETL_SQL.Core.Governance.WorkerProtocol;
using ETL_SQL.Orchestrator.Execution.WorkerProtocol;

namespace ETL_SQL.Orchestrator.Storage.Dispatch;

internal sealed partial class DispatchAuthorityStore
{
    private const string PendingAuditSql = "(audit_status IS NULL OR audit_status IN ('GAP(import_failed)', 'GAP(parent_append_failed)'))";

    private string? ColdSpoolPath(string attemptId) => _coldRunRoot is null ? null
        : WorkerAuditSpoolLayout.PathOf(Path.Combine(_coldRunRoot, attemptId));

    // Page by attempt ID so a failed import cannot starve later attempts at startup.
    internal Task<DispatchOutcome<IReadOnlyList<Guid>>> PendingAuditsAsync(Guid? after = null, CancellationToken ct = default)
    {
        if (_coldNodeId is null)
            return Task.FromResult(new DispatchOutcome<IReadOnlyList<Guid>>(DispatchOutcomeKind.Refused, null, DispatchCodes.WrongTarget, null));
        return RunAsync("READ", LockTarget.None, null, async tx =>
        {
            var rows = await tx.QueryAsync($"""
                SELECT attempt_id, spool_path FROM dispatch_attempts
                WHERE spool_node_id = @node AND {PendingAuditSql} AND spool_max_bytes IS NOT NULL
                  AND attempt_id > @after ORDER BY attempt_id LIMIT 128;
                """, ("@node", _coldNodeId), ("@after", after?.ToString("N") ?? "")).ConfigureAwait(false);
            var ids = new List<Guid>(rows.Count);
            foreach (var row in rows)
            {
                var key = row.Str("attempt_id");
                if (!Guid.TryParseExact(key, "N", out var id) || id.ToString("N") != key || row.Str("spool_path") != ColdSpoolPath(key))
                    return Decision<IReadOnlyList<Guid>>.Refuse(DispatchCodes.WrongTarget);
                ids.Add(id);
            }
            return Decision<IReadOnlyList<Guid>>.Accept(ids);
        }, ct);
    }

    // A crash between the receipt and report leaves the conservative accepted-without-report state.
    internal Task<DispatchOutcome<WorkerAuditAttemptContext>> ResolveAuditAsync(Guid id, string runRoot,
        WorkerReportFrame? result = null, CancellationToken ct = default) =>
        ResolveAuditCoreAsync(id, runRoot, result, null, ct);

    private async Task<DispatchOutcome<WorkerAuditAttemptContext>> ResolveAuditCoreAsync(Guid id, string runRoot,
        WorkerReportFrame? result, string? reservePath, CancellationToken ct)
    {
        var key = id.ToString("N");
        if (!Path.IsPathFullyQualified(runRoot))
            return new(DispatchOutcomeKind.Refused, null, DispatchCodes.WrongTarget, null);
        var expected = WorkerAuditSpoolLayout.PathOf(Path.Combine(Path.GetFullPath(runRoot), key));
        if (expected != ColdSpoolPath(key))
            return new(DispatchOutcomeKind.Refused, null, DispatchCodes.WrongTarget, null);
        var lookup = await TargetOfAttemptAsync(key, ct).ConfigureAwait(false);
        if (lookup.Kind != DispatchOutcomeKind.Replayed)
            return ForwardFailure<LockTarget, WorkerAuditAttemptContext>(lookup);
        var target = lookup.Value;
        return await RunAsync("AuditResolve", target, null, async tx =>
        {
            var row = await ReadAttemptAsync(tx, key).ConfigureAwait(false);
            if (row is null || row.Str("spool_node_id") != _coldNodeId || row.Str("spool_path") != expected || row.Str("tenant_key") is not { Length: > 0 } tenant
                || row.Long("spool_max_bytes") is not long bytes
                || row.Long("spool_max_events") is not (>= 1 and <= WorkerAuditCapacity.MaximumEvents))
                return Decision<WorkerAuditAttemptContext>.Refuse(DispatchCodes.WrongTarget);
            var capacity = new WorkerAuditCapacity(bytes, (int)row.Long("spool_max_events")!.Value);
            if (!capacity.IsValid) return Decision<WorkerAuditAttemptContext>.Refuse(DispatchCodes.WrongTarget);
            if (!await IsLocallyRetiredForAuditAsync(tx, key, row.Str("phase"), row.Long("producer_set_closed")).ConfigureAwait(false))
                return Decision<WorkerAuditAttemptContext>.Refuse(DispatchCodes.ProducersOutstanding);
            var reserved = row.Str("audit_quarantine_path");
            if (reservePath is not null)
            {
                if (reserved is not null && reserved != reservePath)
                    return Decision<WorkerAuditAttemptContext>.Refuse(DispatchCodes.WrongTarget);
                // Freeze the report and destination before the outbox or a directory move can take effect.
                if (reserved is null)
                    await tx.ExecExactAsync(1, """
                        UPDATE dispatch_attempts SET audit_quarantine_path = @path
                        WHERE attempt_id = @a AND audit_quarantine_path IS NULL;
                        """, ("@path", reservePath), ("@a", key)).ConfigureAwait(false);
            }
            WorkerAuditReport? report = null;
            if (row.Long("audit_fault") is 0 or 1 && row.Long("audit_dropped") is long dropped)
            {
                var stored = new WorkerAuditReport(row.Long("audit_fault") == 1, dropped);
                if (stored.IsConsistent) report = stored;
            }
            if (result is not null)
            {
                var receipt = await tx.TextAsync("SELECT result_sha256 FROM dispatch_receipts WHERE attempt_id = @a;",
                    ("@a", key)).ConfigureAwait(false);
                if (result.Kind != WorkerProtocolConstants.KindResult || result.Audit is not { IsConsistent: true } audit
                    || result.Correlation is not { Phase: WorkerProtocolConstants.PhaseAccepted, Sequence: 2 } correlation
                    || correlation.AttemptId != id || correlation.AssignmentId.ToString("N") != row.Str("assignment_id")
                    || receipt != WorkerExecutionBindings.Sha256(result.Serialize()))
                    return Decision<WorkerAuditAttemptContext>.Refuse(DispatchCodes.WrongTarget);
                // Do not turn an already recorded gap into a clean outbox event on a later retry.
                if (report is null && (reserved is not null || row.Str("audit_status") is not null))
                    return Decision<WorkerAuditAttemptContext>.Refuse(DispatchCodes.WrongPhase);
                if (report is null)
                    await tx.ExecExactAsync(1, """
                        UPDATE dispatch_attempts SET audit_fault = @f, audit_dropped = @d
                        WHERE attempt_id = @a AND audit_fault IS NULL AND audit_dropped IS NULL;
                        """, ("@f", audit.Fault ? 1 : 0), ("@d", audit.Dropped), ("@a", key)).ConfigureAwait(false);
                else if (report != audit)
                    return Decision<WorkerAuditAttemptContext>.Refuse(DispatchCodes.WrongTarget);
                report = audit;
            }
            return Decision<WorkerAuditAttemptContext>.Accept(new(id, tenant == "~unscoped" ? null : tenant,
                capacity, AcceptedObserved: row.Long("authorized_at_us") is not null, WorkerReport: report)
            {
                ReservedQuarantinePath = reserved,
                AuditStatus = row.Str("audit_status")
            });
        }, ct).ConfigureAwait(false);
    }

    // Called by the single owner of a run root. Outbox I/O is outside the dispatch transaction.
    // Only the acknowledged outcome can grant cleanup of an imported run.
    internal async Task<DispatchOutcome<WorkerAuditIngestOutcome>> IngestFinishedAuditAsync(Guid id, string runRoot,
        string quarantineRoot, ISecurityEventOutbox enrolled, CancellationToken ct = default)
    {
        if (!Path.IsPathFullyQualified(quarantineRoot))
            return new(DispatchOutcomeKind.Refused, null, DispatchCodes.WrongTarget, null);
        quarantineRoot = Path.GetFullPath(quarantineRoot);
        var key = id.ToString("N");
        var held = Path.Combine(quarantineRoot, key);
        var marker = held + WorkerAuditIngestor.GapMarkerSuffix;
        var exists = Directory.Exists(held);
        if (File.Exists(held) || new DirectoryInfo(held).LinkTarget is not null || new FileInfo(marker).LinkTarget is not null)
            return new(DispatchOutcomeKind.Refused, null, DispatchCodes.WrongTarget, null);
        var resolved = await ResolveAuditCoreAsync(id, runRoot, null, exists ? null : held, ct).ConfigureAwait(false);
        if (resolved.Kind != DispatchOutcomeKind.Acknowledged || resolved.Value is not { } context)
            return new(resolved.Kind, null, resolved.Code, resolved.Error, resolved.ReconciliationAttemptId);

        var lookup = await TargetOfAttemptAsync(key, ct).ConfigureAwait(false);
        if (lookup.Kind != DispatchOutcomeKind.Replayed)
            return lookup is { Kind: DispatchOutcomeKind.Refused, Code: DispatchCodes.NotFound }
                ? new(DispatchOutcomeKind.Refused, null, DispatchCodes.WrongTarget, null)
                : ForwardFailure<LockTarget, WorkerAuditIngestOutcome>(lookup);
        var target = lookup.Value;
        ct.ThrowIfCancellationRequested();
        var source = Path.Combine(Path.GetFullPath(runRoot), key);
        WorkerAuditIngestOutcome? retained = null;
        if (exists)
        {
            if (context.ReservedQuarantinePath != held || Directory.Exists(source))
                return new(DispatchOutcomeKind.Refused, null, DispatchCodes.WrongTarget, null);
            if (!WorkerSpoolReconciler.IsRetryable(marker))
            {
                // A crash after the move can leave only the reserved destination and its gap marker.
                // The marker cannot prove event delivery or authorize deletion.
                var gap = await File.ReadAllTextAsync(marker, ct).ConfigureAwait(false);
                if (context.AuditStatus is not null || gap is not ("missing" or "corrupt"))
                    return new(DispatchOutcomeKind.Refused, null, DispatchCodes.WrongPhase, null);
                retained = new(gap == "missing" ? WorkerAuditGap.Missing : WorkerAuditGap.Corrupt,
                    0, 0, Recorded: false, QuarantinedTo: held, MayDeleteRunDirectory: false);
            }
            source = held;
        }
        if (File.Exists(source) || new DirectoryInfo(source).LinkTarget is not null)
            return new(DispatchOutcomeKind.Refused, null, DispatchCodes.WrongTarget, null);
        if (context.AuditStatus is "GAP(missing)" or "GAP(corrupt)")
            return new(DispatchOutcomeKind.Refused, null, DispatchCodes.WrongPhase, null);
        var outcome = retained ?? WorkerAuditIngestor.Ingest(new(id, source,
            context.TenantId, context.Capacity, context.AcceptedObserved, context.WorkerReport, quarantineRoot), enrolled);
        if (exists) outcome = outcome with { QuarantinedTo = held };
        var status = outcome.Gap switch
        {
            WorkerAuditGap.None => "complete as reported",
            WorkerAuditGap.Missing => "GAP(missing)",
            WorkerAuditGap.Corrupt => "GAP(corrupt)",
            WorkerAuditGap.ImportFailed => "GAP(import_failed)",
            WorkerAuditGap.WorkerFault => "GAP(worker_fault)",
            WorkerAuditGap.ParentAppendFailed => "GAP(parent_append_failed)",
            _ => throw new InvalidOperationException("Unknown audit status.")
        };
        return await RunAsync("AuditStatus", target, null, async tx =>
        {
            var current = await ReadAttemptAsync(tx, key).ConfigureAwait(false);
            if (current is null
                || !await IsLocallyRetiredForAuditAsync(tx, key, current.Str("phase"), current.Long("producer_set_closed")).ConfigureAwait(false))
                return Decision<WorkerAuditIngestOutcome>.Refuse(DispatchCodes.ProducersOutstanding);
            var changed = await tx.ExecAsync("""
                UPDATE dispatch_attempts SET audit_status = @status, audit_source_path = @source
                WHERE attempt_id = @a AND spool_node_id = @node AND spool_path = @path AND audit_quarantine_path = @held
                  AND (audit_status IS NULL OR (audit_status = @status AND audit_source_path = @source)
                       OR audit_status IN ('GAP(import_failed)', 'GAP(parent_append_failed)'));
                """, ("@status", status), ("@source", source), ("@node", _coldNodeId), ("@path", ColdSpoolPath(key)),
                ("@held", held), ("@a", key)).ConfigureAwait(false);
            return changed == 1 ? Decision<WorkerAuditIngestOutcome>.Accept(outcome)
                : Decision<WorkerAuditIngestOutcome>.Refuse(DispatchCodes.WrongPhase);
        }, ct).ConfigureAwait(false);
    }

    // Confirmed local process termination permits audit spool import because only a local process
    // can write the spool. It never closes producer_set_closed or clears remote_continuation.
    private static async Task<bool> IsLocallyRetiredForAuditAsync(
        DispatchTx tx, string attemptId, string? phase, long? producerSetClosed)
    {
        if (!AttemptPhases.IsTerminal(phase))
            return false;
        if (producerSetClosed == 1)
            return true;

        var total = await CountAsync(tx,
            "SELECT COUNT(*) FROM producers WHERE attempt_id = @a;",
            ("@a", attemptId)).ConfigureAwait(false);
        if (total == 0)
            return string.Equals(phase, AttemptPhases.ClosedUndelivered, StringComparison.Ordinal);

        var unretired = await CountAsync(tx,
            "SELECT COUNT(*) FROM producers WHERE attempt_id = @a AND (local_retired_at_us IS NULL OR local_retired_by IS NULL);",
            ("@a", attemptId)).ConfigureAwait(false);
        return unretired == 0;
    }
}
