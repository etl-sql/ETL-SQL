using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace ETL_SQL.Orchestrator.Storage.Dispatch
{
    /// <summary>Which table a hold lives in: a hold made by dispatch, or one taken from legacy history by the migration.</summary>
    internal enum HoldKind
    {
        Dispatch,
        Legacy,
    }

    /// <summary>
    /// RC-1 filter. The tenant is required: a listing never spans tenants. A null or empty tenant
    /// means the unscoped tenant, not every tenant. <see cref="MinAge"/> selects holds at least that old, in DB time.
    /// </summary>
    internal sealed record HoldFilter(string? Tenant, string? JobId = null, string? Reason = null, TimeSpan? MinAge = null, int Limit = 100);

    /// <summary>One open hold in an RC-1 listing. A legacy hold's reason is <c>LEGACY</c> and it keeps the original status.</summary>
    internal sealed record OpenHold(
        string HoldId, HoldKind Kind, string? JobId, string Reason, string? OriginalStatus, long CreatedAtUs, string? Disposition);

    /// <summary>An RC-1 page: the open holds, oldest first, and whether more remain beyond the limit.</summary>
    internal sealed record OpenHoldPage(IReadOnlyList<OpenHold> Holds, bool Truncated);

    /// <summary>An audit row of a hold: the T10 kind, the actor, the reason and when (DB time).</summary>
    internal sealed record HoldAuditEntry(string Kind, string Actor, string Reason, long CreatedAtUs);

    /// <summary>
    /// RC-2 hold detail. Evidence appears by reference (id and kind) only, never its stored text, and
    /// the receipt by class and digest only: the detail carries no secret value. <see cref="CreatingNode"/> is the lease
    /// owner of the attempt's admission. A legacy hold has no occurrence, attempt, node or receipt.
    /// </summary>
    internal sealed record HoldDetail(
        string HoldId,
        HoldKind Kind,
        string? JobId,
        string? OccurrenceId,
        string? AttemptId,
        long? HistoryId,
        string Reason,
        string? OriginalStatus,
        long CreatedAtUs,
        string? CreatingNode,
        bool ReceiptPresent,
        string? ReceiptEvidenceClass,
        string? ReceiptResultSha256,
        IReadOnlyList<string> EvidenceReferences,
        string? Disposition,
        long? ReleasedAtUs,
        IReadOnlyList<HoldAuditEntry> Audit);

    /// <summary>
    /// RC-6 observability: open holds of both kinds, the age of the oldest in DB time, and whether
    /// that age passes <see cref="DispatchAuthorityStore.OldestHoldWarningAge"/>.
    /// </summary>
    internal sealed record HoldMetrics(int OpenDispatch, int OpenLegacy, int OpenRestored, TimeSpan? OldestAge, bool Warning)
    {
        public int Open => OpenDispatch + OpenLegacy + OpenRestored;
    }

    /// <summary>One open restored-state quarantine: its scope, the loss interval, and when (DB time).</summary>
    internal sealed record RestoredQuarantine(string ScopeKind, string ScopeId, long IntervalStartUs, long IntervalEndUs, long CreatedAtUs);

    /// <summary>The restore inventory: open restored-state quarantines, oldest first, and whether more remain beyond the limit.</summary>
    internal sealed record RestoreInventory(IReadOnlyList<RestoredQuarantine> Quarantines, bool Truncated);

    internal sealed partial class DispatchAuthorityStore
    {
        /// <summary>RC-6: a hold open longer than this raises the health warning. A constant by design, not a setting.</summary>
        public static readonly TimeSpan OldestHoldWarningAge = TimeSpan.FromHours(24);

        /// <summary>The most holds one RC-1 page returns.</summary>
        public const int MaxHoldPage = 500;

        private const string LegacyReason = "LEGACY";

        /// <summary>
        /// RC-1: the open holds of one tenant, both kinds, oldest first, filtered by job, reason and minimum age, at most
        /// <see cref="HoldFilter.Limit"/> (bounded by <see cref="MaxHoldPage"/>). Read-only; available while suspended.
        /// </summary>
        public Task<DispatchOutcome<OpenHoldPage>> ListOpenHoldsAsync(HoldFilter filter, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(filter);
            var limit = Math.Clamp(filter.Limit, 1, MaxHoldPage);
            return RunAsync("READ", LockTarget.None, null, async tx =>
            {
                var tenant = TenantKeyOf(filter.Tenant);
                var createdBefore = filter.MinAge is { } age ? tx.NowUs - (long)(age.Ticks / 10) : (long?)null;
                // Each filter adds a clause only when given, so no parameter is ever an untyped null.
                var where = new List<string>();
                var parameters = new List<(string Name, object? Value)> { ("@t", tenant), ("@limit", limit + 1) };
                if (filter.JobId is not null) { where.Add("job_id = @job"); parameters.Add(("@job", filter.JobId)); }
                if (filter.Reason is not null) { where.Add("reason = @reason"); parameters.Add(("@reason", filter.Reason)); }
                if (createdBefore is not null) { where.Add("created_at_us <= @before"); parameters.Add(("@before", createdBefore.Value)); }
                var rows = await tx.QueryAsync($"""
                    SELECT hold_id, kind, job_id, reason, original_status, created_at_us, disposition FROM (
                        SELECT hold_id, 'Dispatch' AS kind, job_id, reason_code AS reason, CAST(NULL AS TEXT) AS original_status, created_at_us, disposition
                          FROM holds WHERE released_at_us IS NULL AND tenant_key = @t
                        UNION ALL
                        SELECT hold_id, 'Legacy' AS kind, job_id, '{LegacyReason}' AS reason, original_status, created_at_us, disposition
                          FROM legacy_holds WHERE released_at_us IS NULL AND tenant_key = @t
                    ) open_holds
                    {(where.Count == 0 ? string.Empty : "WHERE " + string.Join(" AND ", where))}
                    ORDER BY created_at_us, hold_id
                    LIMIT @limit;
                    """, parameters.ToArray()).ConfigureAwait(false);
                var holds = rows.Take(limit).Select(row => new OpenHold(
                    row.Str("hold_id")!,
                    Enum.Parse<HoldKind>(row.Str("kind")!),
                    row.Str("job_id"),
                    row.Str("reason")!,
                    row.Str("original_status"),
                    row.Long("created_at_us")!.Value,
                    row.Str("disposition"))).ToList();
                return Decision<OpenHoldPage>.Replay(new OpenHoldPage(holds, rows.Count > limit));
            }, ct);
        }

        /// <summary>
        /// RC-2: one hold of the tenant, open or released, with its audit rows. A hold of another tenant reads as
        /// <see cref="DispatchCodes.NotFound"/>, the same as a missing one. Read-only; available while suspended.
        /// </summary>
        public Task<DispatchOutcome<HoldDetail>> ReadHoldDetailAsync(string? tenant, string holdId, CancellationToken ct = default) =>
            RunAsync("READ", LockTarget.None, null, async tx =>
            {
                var tenantKey = TenantKeyOf(tenant);
                var audit = await HoldAuditAsync(tx, holdId).ConfigureAwait(false);
                var hold = await tx.SingleAsync("""
                    SELECT h.job_id, h.occurrence_id, h.attempt_id, h.reason_code, h.created_at_us, h.disposition, h.released_at_us,
                           a.history_id, a.lease_owner, r.evidence_class, r.result_sha256
                      FROM holds h
                      LEFT JOIN dispatch_attempts a ON a.attempt_id = h.attempt_id
                      LEFT JOIN dispatch_receipts r ON r.attempt_id = h.attempt_id
                     WHERE h.hold_id = @h AND h.tenant_key = @t;
                    """, ("@h", holdId), ("@t", tenantKey)).ConfigureAwait(false);
                if (hold is not null)
                {
                    var attemptId = hold.Str("attempt_id")!;
                    var evidence = await tx.QueryAsync(
                        "SELECT evidence_id, kind FROM dispatch_evidence WHERE attempt_id = @a ORDER BY recorded_at_us, evidence_id;", ("@a", attemptId))
                        .ConfigureAwait(false);
                    return Decision<HoldDetail>.Replay(new HoldDetail(
                        holdId, HoldKind.Dispatch, hold.Str("job_id"), hold.Str("occurrence_id"), attemptId, hold.Long("history_id"),
                        hold.Str("reason_code")!, null, hold.Long("created_at_us")!.Value, hold.Str("lease_owner"),
                        hold.Str("evidence_class") is not null, hold.Str("evidence_class"), hold.Str("result_sha256"),
                        evidence.Select(e => e.Str("kind") + ":" + e.Str("evidence_id")).ToList(),
                        hold.Str("disposition"), hold.Long("released_at_us"), audit));
                }

                var legacy = await tx.SingleAsync("""
                    SELECT job_id, source_history_id, original_status, created_at_us, disposition, released_at_us
                      FROM legacy_holds WHERE hold_id = @h AND tenant_key = @t;
                    """, ("@h", holdId), ("@t", tenantKey)).ConfigureAwait(false);
                if (legacy is null) return Decision<HoldDetail>.Refuse(DispatchCodes.NotFound);
                return Decision<HoldDetail>.Replay(new HoldDetail(
                    holdId, HoldKind.Legacy, legacy.Str("job_id"), null, null, legacy.Long("source_history_id"),
                    LegacyReason, legacy.Str("original_status"), legacy.Long("created_at_us")!.Value, null,
                    false, null, null, Array.Empty<string>(),
                    legacy.Str("disposition"), legacy.Long("released_at_us"), audit));
            }, ct);

        /// <summary>
        /// RC-6: the open-hold count of both kinds and the age of the oldest, over every tenant (a store health figure),
        /// with the warning when that age passes <see cref="OldestHoldWarningAge"/>. Holds never expire (RC-8): the
        /// warning reports age and changes nothing. Read-only; available while suspended.
        /// </summary>
        public Task<DispatchOutcome<HoldMetrics>> ReadHoldMetricsAsync(CancellationToken ct = default) =>
            RunAsync("READ", LockTarget.None, null, async tx =>
            {
                var dispatch = (await tx.SingleAsync("SELECT COUNT(*) AS n, MIN(created_at_us) AS oldest FROM holds WHERE released_at_us IS NULL;")
                    .ConfigureAwait(false))!;
                var legacy = (await tx.SingleAsync("SELECT COUNT(*) AS n, MIN(created_at_us) AS oldest FROM legacy_holds WHERE released_at_us IS NULL;")
                    .ConfigureAwait(false))!;
                var restored = (await tx.SingleAsync("SELECT COUNT(*) AS n, MIN(created_at_us) AS oldest FROM dispatch_quarantines WHERE released_at_us IS NULL;")
                    .ConfigureAwait(false))!;
                var oldest = new[] { dispatch.Long("oldest"), legacy.Long("oldest"), restored.Long("oldest") }.Where(v => v is not null).Select(v => v!.Value).DefaultIfEmpty(-1).Min();
                TimeSpan? age = oldest < 0 ? null : TimeSpan.FromTicks(Math.Max(0, tx.NowUs - oldest) * 10);
                return Decision<HoldMetrics>.Replay(new HoldMetrics(
                    (int)dispatch.Long("n")!.Value, (int)legacy.Long("n")!.Value, (int)restored.Long("n")!.Value, age, age > OldestHoldWarningAge));
            }, ct);

        /// <summary>
        /// The restore inventory: every open restored-state quarantine, oldest first,
        /// at most <paramref name="limit"/> (bounded by <see cref="MaxHoldPage"/>). A restore is a store event, so this read
        /// is store-wide, not tenant-scoped: its caller must be a store operator (activation obligation). Read-only;
        /// available while suspended. Each entry is released through <see cref="ReleaseQuarantineAsync"/>.
        /// </summary>
        public Task<DispatchOutcome<RestoreInventory>> ReadRestoreInventoryAsync(int limit = 100, CancellationToken ct = default)
        {
            var bound = Math.Clamp(limit, 1, MaxHoldPage);
            return RunAsync("READ", LockTarget.None, null, async tx =>
            {
                var rows = await tx.QueryAsync("""
                    SELECT scope_kind, scope_id, interval_start_us, interval_end_us, created_at_us FROM dispatch_quarantines
                     WHERE released_at_us IS NULL ORDER BY created_at_us, scope_kind, scope_id LIMIT @limit;
                    """, ("@limit", bound + 1)).ConfigureAwait(false);
                var entries = rows.Take(bound).Select(row => new RestoredQuarantine(
                    row.Str("scope_kind")!, row.Str("scope_id")!, row.Long("interval_start_us")!.Value,
                    row.Long("interval_end_us")!.Value, row.Long("created_at_us")!.Value)).ToList();
                return Decision<RestoreInventory>.Replay(new RestoreInventory(entries, rows.Count > bound));
            }, ct);
        }

        private static async Task<IReadOnlyList<HoldAuditEntry>> HoldAuditAsync(DispatchTx tx, string holdId)
        {
            var rows = await tx.QueryAsync(
                "SELECT kind, actor, reason, created_at_us FROM reconciliation_dispositions WHERE hold_id = @h ORDER BY created_at_us, disposition_id;",
                ("@h", holdId)).ConfigureAwait(false);
            return rows.Select(row => new HoldAuditEntry(row.Str("kind")!, row.Str("actor")!, row.Str("reason")!, row.Long("created_at_us")!.Value)).ToList();
        }
    }
}
