using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace ETL_SQL.Orchestrator.Storage.Dispatch
{
    /// <summary>What a quarantine covers.</summary>
    internal static class QuarantineScopes
    {
        public const string Job = "job";
        public const string Occurrence = "occurrence";
        public const string ClientKeys = "client-keys";
        public const string AllTenants = "*";
        public const string RestoredState = "RESTORED_STATE";
    }

    /// <summary>One attempt or producer the old store still showed as able to act when it was fenced.</summary>
    internal sealed record FencedAuthority(string Kind, string Id, string AttemptId, string? JobId, string State);

    /// <summary>The fence: when it took effect, the generation every node must now be reprovisioned past, and what was outstanding.</summary>
    internal sealed record FenceRecord(long FencedAtUs, long Generation, IReadOnlyList<FencedAuthority> Outstanding);

    /// <summary>What a quarantine of the loss interval covered.</summary>
    internal sealed record QuarantineReport(IReadOnlyList<string> Jobs, IReadOnlyList<string> Occurrences, bool ClientKeys);

    internal sealed partial class DispatchAuthorityStore
    {
        /// <summary>
        /// The store half of <c>admin dispatch fence</c>: suspends dispatch, advances the
        /// authority generation so every node's activation record is stale even where it could not be deleted, records the
        /// fence time, and returns the attempts and producers that could still act, for the operator to account for. It
        /// needs no activation: it is how authority is withdrawn.
        /// </summary>
        public Task<DispatchOutcome<FenceRecord>> FenceAsync(string actor, string reason, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(actor) || string.IsNullOrWhiteSpace(reason))
                return Task.FromResult(new DispatchOutcome<FenceRecord>(DispatchOutcomeKind.Refused, null, DispatchCodes.AcknowledgementRequired, null));
            return RunAsync("FENCE", LockTarget.None, null, async tx =>
            {
                await tx.ExecExactAsync(1, """
                    UPDATE orchestrator_store_compat
                       SET dispatch_suspended = 1, suspend_reason = @reason, authority_generation = authority_generation + 1, updated_at_us = @now
                     WHERE id = 1;
                    """, ("@reason", "FENCE: " + reason), ("@now", tx.NowUs)).ConfigureAwait(false);
                var generation = Convert.ToInt64(
                    await tx.ScalarAsync("SELECT authority_generation FROM orchestrator_store_compat WHERE id = 1;").ConfigureAwait(false),
                    CultureInfo.InvariantCulture);

                var outstanding = new List<FencedAuthority>();
                foreach (var row in await tx.QueryAsync("""
                    SELECT attempt_id, job_id, phase FROM dispatch_attempts
                     WHERE phase IN ('Created','Reserved','DeliveryPossible') ORDER BY attempt_id;
                    """).ConfigureAwait(false))
                    outstanding.Add(new("attempt", row.Str("attempt_id")!, row.Str("attempt_id")!, row.Str("job_id"), row.Str("phase")!));
                foreach (var row in await tx.QueryAsync("""
                    SELECT p.producer_id, p.attempt_id, a.job_id, p.producer_kind, p.local_state, p.handoff_accounting
                      FROM producers p JOIN dispatch_attempts a ON a.attempt_id = p.attempt_id
                     WHERE p.local_state = 'Active' OR p.handoff_accounting = 'Open' ORDER BY p.producer_id;
                    """).ConfigureAwait(false))
                    outstanding.Add(new("producer:" + row.Str("producer_kind"), row.Str("producer_id")!, row.Str("attempt_id")!, row.Str("job_id"),
                        row.Str("local_state") + "/" + row.Str("handoff_accounting")));

                await AppendDispositionAsync(tx, Guid.NewGuid().ToString("N"), "FENCE", null, null, null, actor, reason, null,
                    string.Create(CultureInfo.InvariantCulture, $"generation={generation};outstanding={outstanding.Count}")).ConfigureAwait(false);
                return Decision<FenceRecord>.Accept(new FenceRecord(tx.NowUs, generation, outstanding));
            }, ct);
        }

        /// <summary>
        /// <c>admin dispatch quarantine</c>: after a restore or
        /// promotion, quarantines everything that could have been active in the loss interval, so nothing it covers starts
        /// again until reconciled and released. Only while dispatch is suspended. It covers:
        /// <list type="bullet">
        /// <item>every job with an occurrence, attempt, lease or resolution in the interval, a due time at or before its
        /// end, or an attempt still in flight;</item>
        /// <item>every jobless occurrence created, leased or resolved in the interval;</item>
        /// <item>client idempotency keys: a key absent from the store is refused, because it may have been admitted on the
        /// lost primary.</item>
        /// </list>
        /// An interval that cannot be bounded is not quarantined: the deployment stays suspended.
        /// </summary>
        public Task<DispatchOutcome<QuarantineReport>> QuarantineRestoredScopeAsync(
            long intervalStartUs, long intervalEndUs, string actor, string reason, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(actor) || string.IsNullOrWhiteSpace(reason))
                return Task.FromResult(new DispatchOutcome<QuarantineReport>(DispatchOutcomeKind.Refused, null, DispatchCodes.AcknowledgementRequired, null));
            return RunAsync("QUARANTINE", LockTarget.None, null, async tx =>
            {
                if (intervalEndUs < intervalStartUs || intervalEndUs > tx.NowUs)
                    return Decision<QuarantineReport>.Refuse(DispatchCodes.IntervalInvalid);
                var suspended = Convert.ToInt64(
                    await tx.ScalarAsync("SELECT dispatch_suspended FROM orchestrator_store_compat WHERE id = 1;").ConfigureAwait(false) ?? 0L,
                    CultureInfo.InvariantCulture);
                if (suspended == 0) return Decision<QuarantineReport>.Refuse(DispatchCodes.NotSuspended);

                var jobs = new SortedSet<string>(StringComparer.Ordinal);
                foreach (var row in await tx.QueryAsync("SELECT id, next_run, dd_lease_expires_us FROM jobs WHERE deleted_at_us IS NULL;").ConfigureAwait(false))
                {
                    if (row.Long("dd_lease_expires_us") is { } lease && lease >= intervalStartUs) jobs.Add(row.Str("id")!);
                    else if (ParseMicros(row.Str("next_run")) is { } due && due <= intervalEndUs) jobs.Add(row.Str("id")!);
                }
                foreach (var row in await tx.QueryAsync("SELECT job_id, next_run FROM job_schedules;").ConfigureAwait(false))
                    if (ParseMicros(row.Str("next_run")) is { } due && due <= intervalEndUs) jobs.Add(row.Str("job_id")!);
                foreach (var row in await tx.QueryAsync("""
                    SELECT job_id FROM occurrences
                     WHERE job_id IS NOT NULL AND (created_at_us >= @s OR resolved_at_us >= @s OR lease_expires_us >= @s)
                    UNION
                    SELECT job_id FROM dispatch_attempts
                     WHERE job_id IS NOT NULL
                       AND (created_at_us >= @s OR terminal_at_us >= @s OR phase IN ('Created','Reserved','DeliveryPossible'));
                    """, ("@s", intervalStartUs)).ConfigureAwait(false))
                    jobs.Add(row.Str("job_id")!);

                var occurrences = (await tx.QueryAsync("""
                    SELECT occurrence_id FROM occurrences
                     WHERE job_id IS NULL AND (created_at_us >= @s OR resolved_at_us >= @s OR lease_expires_us >= @s)
                     ORDER BY occurrence_id;
                    """, ("@s", intervalStartUs)).ConfigureAwait(false)).Select(r => r.Str("occurrence_id")!).ToList();

                foreach (var job in jobs)
                    await OpenQuarantineAsync(tx, QuarantineScopes.Job, job, intervalStartUs, intervalEndUs).ConfigureAwait(false);
                foreach (var occurrence in occurrences)
                    await OpenQuarantineAsync(tx, QuarantineScopes.Occurrence, occurrence, intervalStartUs, intervalEndUs).ConfigureAwait(false);
                await OpenQuarantineAsync(tx, QuarantineScopes.ClientKeys, QuarantineScopes.AllTenants, intervalStartUs, intervalEndUs).ConfigureAwait(false);

                await AppendDispositionAsync(tx, Guid.NewGuid().ToString("N"), "QUARANTINE", null, null, null, actor, reason, null,
                    string.Create(CultureInfo.InvariantCulture,
                        $"interval={intervalStartUs}..{intervalEndUs};jobs={jobs.Count};occurrences={occurrences.Count};client-keys=1")).ConfigureAwait(false);
                return Decision<QuarantineReport>.Accept(new QuarantineReport(jobs.ToList(), occurrences, true));
            }, ct);
        }

        /// <summary>
        /// Releases one quarantine after reconciliation, with the actor and reason recorded.
        /// Available at AS-0: it never authorizes execution; the scope's own predicates still apply afterwards.
        /// </summary>
        public Task<DispatchOutcome<bool>> ReleaseQuarantineAsync(
            string scopeKind, string scopeId, string actor, string reason, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(actor) || string.IsNullOrWhiteSpace(reason))
                return Task.FromResult(new DispatchOutcome<bool>(DispatchOutcomeKind.Refused, false, DispatchCodes.AcknowledgementRequired, null));
            return RunAsync("QUARANTINE-RELEASE", LockTarget.None, null, async tx =>
            {
                var opId = Guid.NewGuid().ToString("N");
                var rows = await tx.ExecAsync("""
                    UPDATE dispatch_quarantines SET released_at_us = @now, release_op_id = @op
                     WHERE scope_kind = @k AND scope_id = @id AND released_at_us IS NULL;
                    """, ("@now", tx.NowUs), ("@op", opId), ("@k", scopeKind), ("@id", scopeId)).ConfigureAwait(false);
                if (rows != 1) return Decision<bool>.Refuse(DispatchCodes.NotFound);
                await AppendDispositionAsync(tx, opId, "QUARANTINE-RELEASE", null, null, null, actor, reason, null, scopeKind + ":" + scopeId)
                    .ConfigureAwait(false);
                return Decision<bool>.Accept(true);
            }, ct);
        }

        private static Task OpenQuarantineAsync(DispatchTx tx, string scopeKind, string scopeId, long startUs, long endUs) =>
            tx.ExecAsync("""
                INSERT INTO dispatch_quarantines
                    (quarantine_id, scope_kind, scope_id, reason_code, interval_start_us, interval_end_us, created_at_us)
                SELECT @id, @k, @scope, @reason, @start, @end, @now
                 WHERE NOT EXISTS (SELECT 1 FROM dispatch_quarantines WHERE scope_kind = @k AND scope_id = @scope AND released_at_us IS NULL);
                """,
                ("@id", Guid.NewGuid().ToString("N")), ("@k", scopeKind), ("@scope", scopeId), ("@reason", QuarantineScopes.RestoredState),
                ("@start", startUs), ("@end", endUs), ("@now", tx.NowUs));

        private static async Task<bool> QuarantinedAsync(DispatchTx tx, string scopeKind, string scopeId) =>
            await CountAsync(tx, "SELECT COUNT(*) FROM dispatch_quarantines WHERE scope_kind = @k AND scope_id = @id AND released_at_us IS NULL;",
                ("@k", scopeKind), ("@id", scopeId)).ConfigureAwait(false) > 0;
    }
}
