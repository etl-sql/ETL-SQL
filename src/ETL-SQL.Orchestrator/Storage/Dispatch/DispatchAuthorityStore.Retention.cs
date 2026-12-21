namespace ETL_SQL.Orchestrator.Storage.Dispatch
{
    internal sealed partial class DispatchAuthorityStore
    {
        // Attempts that a person had to settle, or whose outcome was never certain, are evidence and stay for good. So does
        // every other attempt of their run. The rest of the list is work that still needs the run.
        private const string PrunableRun = $"""
            o.state = 'Resolved' AND o.resolved_at_us <= @cutoff
            AND NOT EXISTS (
                SELECT 1 FROM dispatch_attempts a WHERE a.occurrence_id = o.occurrence_id AND (
                    a.phase NOT IN ('Succeeded', 'Failed', 'ClosedUndelivered')
                    OR a.close_reason IN ('INVARIANT_VIOLATION', 'CONFIRMATION_UNACKNOWLEDGED')
                    OR a.producer_set_closed <> 1
                    OR (a.spool_max_bytes IS NOT NULL AND {PendingAuditSql})
                    OR EXISTS (SELECT 1 FROM legacy_holds l WHERE l.source_history_id = a.history_id)
                    OR EXISTS (SELECT 1 FROM reconciliation_dispositions d WHERE d.attempt_id = a.attempt_id)
                    OR EXISTS (SELECT 1 FROM notification_deliveries n WHERE n.attempt_id = a.attempt_id AND n.state <> 'Sent')
                    OR EXISTS (SELECT 1 FROM dispatch_service_operations s WHERE s.attempt_id = a.attempt_id AND s.completed_at_us IS NULL)
                    OR EXISTS (SELECT 1 FROM occurrences r WHERE r.resume_of_attempt_id = a.attempt_id)))
            AND NOT EXISTS (SELECT 1 FROM holds h WHERE h.occurrence_id = o.occurrence_id)
            AND NOT EXISTS (SELECT 1 FROM idem_keys k WHERE k.occurrence_id = o.occurrence_id AND (k.retain_until_us IS NULL OR k.retain_until_us > @now))
            AND NOT EXISTS (SELECT 1 FROM completion_outbox c WHERE c.occurrence_id = o.occurrence_id)
            AND NOT EXISTS (SELECT 1 FROM dispatch_quarantines q WHERE q.released_at_us IS NULL AND q.scope_id IN (o.occurrence_id, o.job_id))
            AND NOT EXISTS (SELECT 1 FROM jobs p WHERE p.interval_pending_occurrence = o.occurrence_id)
            """;

        // In this order: the guards let a row go only while its attempt still exists and is released.
        private static readonly string[] PruneStatements =
        [
            .. new[] { "job_column_metrics", "job_data_quality_failures", "job_statement_metrics" }.Select(table =>
                $"DELETE FROM {table} WHERE job_history_id IN (SELECT history_id FROM dispatch_attempts WHERE occurrence_id = @o);"),
            "DELETE FROM job_history WHERE id IN (SELECT history_id FROM dispatch_attempts WHERE occurrence_id = @o);",
            .. new[] { "producers", "dispatch_reservations", "dispatch_cancels", "dispatch_receipts", "dispatch_evidence",
                    "notification_deliveries", "dispatch_service_operations" }.Select(table =>
                $"DELETE FROM {table} WHERE attempt_id IN (SELECT attempt_id FROM dispatch_attempts WHERE occurrence_id = @o);"),
            "DELETE FROM idem_keys WHERE occurrence_id = @o;",
            "DELETE FROM dispatch_attempts WHERE occurrence_id = @o;",
        ];

        // Ordinary resolved runs whose producers are all locally retired and whose audit is verified/imported
        // may have verbose job history removed even while remote continuation remains open/unknown. The
        // occurrence, attempt, producer, receipt, and evidence rows stay intact so unresolved remote effects,
        // execution identity, and reconciliation obligations are preserved.
        private const string PrunableOrdinaryHistoryRun = $"""
            o.state = 'Resolved' AND o.resolved_at_us <= @cutoff
            AND EXISTS (SELECT 1 FROM dispatch_attempts a WHERE a.occurrence_id = o.occurrence_id)
            AND EXISTS (SELECT 1 FROM job_history h JOIN dispatch_attempts a ON a.history_id = h.id WHERE a.occurrence_id = o.occurrence_id)
            AND NOT EXISTS (
                SELECT 1 FROM dispatch_attempts a WHERE a.occurrence_id = o.occurrence_id AND (
                    a.phase NOT IN ('Succeeded', 'Failed', 'ClosedUndelivered')
                    OR a.close_reason IN ('INVARIANT_VIOLATION', 'CONFIRMATION_UNACKNOWLEDGED')
                    OR (a.spool_max_bytes IS NOT NULL AND {PendingAuditSql})
                    OR (a.producer_set_closed <> 1 AND (
                        NOT EXISTS (SELECT 1 FROM producers p WHERE p.attempt_id = a.attempt_id)
                        OR EXISTS (SELECT 1 FROM producers p WHERE p.attempt_id = a.attempt_id AND (
                            p.local_state IS NULL
                            OR p.local_state NOT IN ('Exited', 'Retired')
                            OR p.local_retired_by IS NULL
                            OR p.local_retired_at_us IS NULL))))
                    OR EXISTS (SELECT 1 FROM legacy_holds l WHERE l.source_history_id = a.history_id)
                    OR EXISTS (SELECT 1 FROM reconciliation_dispositions d WHERE d.attempt_id = a.attempt_id)
                    OR EXISTS (SELECT 1 FROM notification_deliveries n WHERE n.attempt_id = a.attempt_id AND n.state <> 'Sent')
                    OR EXISTS (SELECT 1 FROM dispatch_service_operations s WHERE s.attempt_id = a.attempt_id AND s.completed_at_us IS NULL)
                    OR EXISTS (SELECT 1 FROM occurrences r WHERE r.resume_of_attempt_id = a.attempt_id)))
            AND NOT EXISTS (SELECT 1 FROM holds h WHERE h.occurrence_id = o.occurrence_id)
            AND NOT EXISTS (SELECT 1 FROM idem_keys k WHERE k.occurrence_id = o.occurrence_id AND (k.retain_until_us IS NULL OR k.retain_until_us > @now))
            AND NOT EXISTS (SELECT 1 FROM completion_outbox c WHERE c.occurrence_id = o.occurrence_id)
            AND NOT EXISTS (SELECT 1 FROM dispatch_quarantines q WHERE q.released_at_us IS NULL AND q.scope_id IN (o.occurrence_id, o.job_id))
            AND NOT EXISTS (SELECT 1 FROM jobs p WHERE p.interval_pending_occurrence = o.occurrence_id)
            """;

        private static readonly string[] PruneOrdinaryHistoryStatements =
        [
            .. new[] { "job_column_metrics", "job_data_quality_failures", "job_statement_metrics" }.Select(table =>
                $"DELETE FROM {table} WHERE job_history_id IN (SELECT history_id FROM dispatch_attempts WHERE occurrence_id = @o);"),
            "DELETE FROM job_history WHERE id IN (SELECT history_id FROM dispatch_attempts WHERE occurrence_id = @o);",
        ];

        /// <summary>
        /// Deletes verbose run history rows for ordinary resolved runs older than <paramref name="retention"/>
        /// once every producer is locally retired and audit import is verified, while preserving the durable
        /// occurrence, attempt, producer, receipt, and evidence records so unresolved remote effects and
        /// reconciliation obligations remain intact. Never modifies <c>producer_set_closed</c> or
        /// <c>remote_continuation</c>.
        /// </summary>
        public async Task<DispatchOutcome<int>> PruneOrdinaryHistoryAsync(TimeSpan retention, int limit = 500, CancellationToken ct = default)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(retention, TimeSpan.Zero);
            var window = (long)retention.TotalMicroseconds;
            var found = await RunAsync("HISTORY-PRUNE-READ", LockTarget.None, null, async tx =>
                Decision<List<LockTarget[]>>.Accept((await tx.QueryAsync($"""
                    SELECT o.occurrence_id, j.id AS job_id FROM occurrences o LEFT JOIN jobs j ON j.id = o.job_id
                     WHERE {PrunableOrdinaryHistoryRun} ORDER BY o.resolved_at_us, o.occurrence_id LIMIT @limit;
                    """, ("@cutoff", tx.NowUs - window), ("@now", tx.NowUs), ("@limit", limit)).ConfigureAwait(false))
                    .ConvertAll(row => new[]
                    {
                        LockTarget.Occurrence(row.Str("occurrence_id")!),
                        row.Str("job_id") is { } job ? LockTarget.Job(job) : LockTarget.Occurrence(row.Str("occurrence_id")!),
                    })), ct).ConfigureAwait(false);
            if (found is not { Kind: DispatchOutcomeKind.Acknowledged, Value: { } runs })
                return new(found.Kind, 0, found.Code, found.Error);

            var removed = 0;
            foreach (var run in runs)
            {
                var outcome = await RunAsync("HISTORY-PRUNE", run[1], null, async tx =>
                {
                    var id = run[0].Id;
                    if (await CountAsync(tx, $"SELECT COUNT(*) FROM occurrences o WHERE o.occurrence_id = @o AND {PrunableOrdinaryHistoryRun};",
                            ("@o", id), ("@cutoff", tx.NowUs - window), ("@now", tx.NowUs)).ConfigureAwait(false) == 0)
                        return Decision<bool>.Accept(false);
                    await tx.ExecAsync("UPDATE dispatch_attempts SET release_for_delete = 1 WHERE occurrence_id = @o;", ("@o", id)).ConfigureAwait(false);
                    foreach (var statement in PruneOrdinaryHistoryStatements)
                        await tx.ExecAsync(statement, ("@o", id)).ConfigureAwait(false);
                    await tx.ExecAsync("UPDATE dispatch_attempts SET release_for_delete = 0 WHERE occurrence_id = @o;", ("@o", id)).ConfigureAwait(false);
                    return Decision<bool>.Accept(true);
                }, ct).ConfigureAwait(false);
                if (outcome.Kind != DispatchOutcomeKind.Acknowledged)
                    return new(outcome.Kind, removed, outcome.Code, outcome.Error);
                if (outcome.Value) removed++;
            }
            return new(DispatchOutcomeKind.Acknowledged, removed, null, null);
        }

        /// <summary>
        /// Removes ordinary runs that finished longer ago than <paramref name="retention"/>, each whole and with its history, the
        /// oldest first and at most <paramref name="limit"/>. A run that anything still needs stays, and one that was ever held
        /// stays for good. Returns how many runs it removed.
        /// </summary>
        public async Task<DispatchOutcome<int>> PruneRunsAsync(TimeSpan retention, int limit = 500, CancellationToken ct = default)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(retention, TimeSpan.Zero);
            var window = (long)retention.TotalMicroseconds;
            var found = await RunAsync("RUN-PRUNE-READ", LockTarget.None, null, async tx =>
                Decision<List<LockTarget[]>>.Accept((await tx.QueryAsync($"""
                    SELECT o.occurrence_id, j.id AS job_id FROM occurrences o LEFT JOIN jobs j ON j.id = o.job_id
                     WHERE {PrunableRun} ORDER BY o.resolved_at_us, o.occurrence_id LIMIT @limit;
                    """, ("@cutoff", tx.NowUs - window), ("@now", tx.NowUs), ("@limit", limit)).ConfigureAwait(false))
                    .ConvertAll(row => new[]
                    {
                        LockTarget.Occurrence(row.Str("occurrence_id")!),
                        row.Str("job_id") is { } job ? LockTarget.Job(job) : LockTarget.Occurrence(row.Str("occurrence_id")!),
                    })), ct).ConfigureAwait(false);
            if (found is not { Kind: DispatchOutcomeKind.Acknowledged, Value: { } runs })
                return new(found.Kind, 0, found.Code, found.Error);

            var removed = 0;
            foreach (var run in runs)
            {
                // Each run on its own and under its job's lock, so a long list never blocks a start, and what was read is checked again.
                var outcome = await RunAsync("RUN-PRUNE", run[1], null, async tx =>
                {
                    var id = run[0].Id;
                    if (await CountAsync(tx, $"SELECT COUNT(*) FROM occurrences o WHERE o.occurrence_id = @o AND {PrunableRun};",
                            ("@o", id), ("@cutoff", tx.NowUs - window), ("@now", tx.NowUs)).ConfigureAwait(false) == 0)
                        return Decision<bool>.Accept(false);
                    await tx.ExecAsync("UPDATE dispatch_attempts SET release_for_delete = 1 WHERE occurrence_id = @o;", ("@o", id)).ConfigureAwait(false);
                    foreach (var statement in PruneStatements)
                        await tx.ExecAsync(statement, ("@o", id)).ConfigureAwait(false);
                    await tx.ExecExactAsync(1, "DELETE FROM occurrences WHERE occurrence_id = @o;", ("@o", id)).ConfigureAwait(false);
                    return Decision<bool>.Accept(true);
                }, ct).ConfigureAwait(false);
                if (outcome.Kind != DispatchOutcomeKind.Acknowledged)
                    return new(outcome.Kind, removed, outcome.Code, outcome.Error);
                if (outcome.Value) removed++;
            }
            return new(DispatchOutcomeKind.Acknowledged, removed, null, null);
        }
    }
}
