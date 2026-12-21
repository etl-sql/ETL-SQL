using Microsoft.EntityFrameworkCore;

namespace ETL_SQL.Portal.Data;

/// <summary>
/// Portal-side deduplication of report refreshes caused by dispatch completions. Deduplication rests on
/// the unique (completion, report) row, not on the retention of any idempotency key. Dormant: no caller yet.
/// </summary>
public static class ReportRefreshLedger
{
    /// <summary>The longest completion ID accepted (the dispatch store uses 32-character attempt IDs).</summary>
    public const int MaxCompletionIdLength = 64;

    /// <summary>
    /// Claims the refresh of <paramref name="reportId"/> for <paramref name="completionId"/>. Returns
    /// whether this call created the claim, and the row as it now stands. Only the call that created
    /// it may treat the refresh as new; any other caller sees the existing row and must not start a
    /// second refresh.
    /// </summary>
    public static async Task<(bool Created, ReportRefreshTrigger Trigger)> ClaimAsync(
        PortalDbContext db, string tenantId, string completionId, int reportId, DateTime now, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(completionId);
        if (completionId.Length > MaxCompletionIdLength)
            throw new ArgumentException($"A completion ID is at most {MaxCompletionIdLength} characters.", nameof(completionId));

        // One statement, the same on SQLite and PostgreSQL: the unique index decides, so two consumers
        // that race on the same completion cannot both create a claim.
        var created = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO report_refresh_triggers (tenant_id, completion_id, report_id, state, attempt_id, claimed_at, enqueued_at)
            VALUES ({tenantId}, {completionId}, {reportId}, {ReportRefreshTriggerStates.Claimed}, NULL, {now}, NULL)
            ON CONFLICT (completion_id, report_id) DO NOTHING
            """, ct).ConfigureAwait(false);
        var trigger = await db.ReportRefreshTriggers.AsNoTracking()
            .SingleAsync(t => t.CompletionId == completionId && t.ReportId == reportId, ct).ConfigureAwait(false);
        return (created == 1, trigger);
    }

    /// <summary>
    /// Records that the claimed refresh was admitted as <paramref name="attemptId"/>. Returns false when
    /// the row is not in the claimed state (already recorded, or never claimed); nothing changes then.
    /// </summary>
    public static async Task<bool> MarkEnqueuedAsync(
        PortalDbContext db, string completionId, int reportId, string attemptId, DateTime now, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentException.ThrowIfNullOrWhiteSpace(attemptId);
        var rows = await db.ReportRefreshTriggers
            .Where(t => t.CompletionId == completionId && t.ReportId == reportId && t.State == ReportRefreshTriggerStates.Claimed)
            .ExecuteUpdateAsync(s => s
                .SetProperty(t => t.State, ReportRefreshTriggerStates.Enqueued)
                .SetProperty(t => t.AttemptId, attemptId)
                .SetProperty(t => t.EnqueuedAt, now), ct).ConfigureAwait(false);
        return rows == 1;
    }
}
