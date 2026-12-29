namespace ETL_SQL.Portal.Data;

/// <summary>
/// One report refresh caused by one dispatch completion. The row is unique on
/// (<see cref="CompletionId"/>, <see cref="ReportId"/>) and never expires, so delivering the same
/// completion again (for example after a lost acknowledgement) cannot cause a second refresh, however
/// long ago the first one ran. Dormant: no caller yet.
/// </summary>
public sealed class ReportRefreshTrigger
{
    public long Id { get; set; }
    public string TenantId { get; set; } = "";
    public string CompletionId { get; set; } = "";
    public int ReportId { get; set; }
    public string State { get; set; } = ReportRefreshTriggerStates.Claimed;
    public string? AttemptId { get; set; }
    public DateTime ClaimedAt { get; set; }
    public DateTime? EnqueuedAt { get; set; }
}

/// <summary>States of a <see cref="ReportRefreshTrigger"/>.</summary>
public static class ReportRefreshTriggerStates
{
    /// <summary>
    /// The refresh is owned by this completion but not yet confirmed as admitted. A consumer that finds
    /// a claimed row re-admits under the same refresh idempotency key; it never claims a second row.
    /// </summary>
    public const string Claimed = "Claimed";

    /// <summary>The refresh was admitted; the attempt is recorded.</summary>
    public const string Enqueued = "Enqueued";
}
