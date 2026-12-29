namespace ETL_SQL.Core.Governance;

public sealed class SecurityEventDeliveryUnavailableException(string message)
    : ETL_SQL.Services.SecurityException(message), ISecurityEventEmittedException;

/// <summary>
/// What the parent's job worker spools add to its own outbox health: events in spools not yet imported,
/// their bytes and the oldest of them, and spools that could not be imported (quarantined, or unreadable where they lie).
/// </summary>
public sealed record WorkerSpoolBacklog(int PendingEvents, long Bytes, DateTimeOffset? OldestPendingUtc, int TerminalFailures)
{
    public static WorkerSpoolBacklog None { get; } = new(0, 0, null, 0);
}

/// <summary>
/// Applies signed fail-closed queue thresholds before top-level script execution. No threshold is
/// active unless it is present in the captured enterprise policy.
/// </summary>
public static class SecurityEventHealthGate
{
    /// <param name="spoolBacklog">
    /// The parent's job worker spools (PA P6 c3, the design contract), measured only when a threshold is active. Their events,
    /// bytes and oldest event count with the outbox's own, and their terminal failures with its failed deliveries. A
    /// measurement that fails closes the gate, as an unreadable outbox does.
    /// </param>
    public static void EnsureExecutionAllowed(
        ExecutionPolicySnapshot snapshot,
        ISecurityEventOutbox? outbox = null,
        DateTimeOffset? nowUtc = null,
        BootstrapSecurityEventReporter? reporter = null,
        Func<WorkerSpoolBacklog>? spoolBacklog = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        // A job worker checks its own audit spool instead: evaluating the spool as if it were the
        // enrolled outbox would always look healthy. The parent applies the thresholds.
        if (SecurityEventRuntime.IsWorkerAuditMode)
        {
            SecurityEventRuntime.EnsureWorkerAuditSpoolReady();
            return;
        }
        if (!snapshot.IsEnrolled) return;

        var terminalLimit = Threshold(snapshot, "SecurityEvents:FailClosedMaxTerminalFailures");
        var ageLimit = Threshold(snapshot, "SecurityEvents:FailClosedMaxOldestEventSeconds");
        var pendingLimit = Threshold(snapshot, "SecurityEvents:FailClosedMaxPendingEvents");
        var byteLimit = Threshold(snapshot, "SecurityEvents:FailClosedMaxOutboxBytes");
        if (terminalLimit is null && ageLimit is null && pendingLimit is null && byteLimit is null)
            return;

        outbox ??= SecurityEventRuntime.LocalOutbox;
        if (outbox is null)
            throw Denial("Security event fail-closed monitoring is enabled but the durable outbox is unavailable.", reporter);

        SecurityEventOutboxHealth health;
        try
        {
            health = outbox.GetHealth();
        }
        catch
        {
            throw Denial("Security event fail-closed monitoring could not read the durable outbox.", reporter);
        }
        var spools = WorkerSpoolBacklog.None;
        if (spoolBacklog is not null)
        {
            try
            {
                spools = spoolBacklog() ?? throw new InvalidOperationException("No worker spool measurement.");
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                throw Denial("Security event fail-closed monitoring could not read the worker audit spools.", reporter);
            }
        }
        var failedCount = health.FailedCount + (long)spools.TerminalFailures;
        var pendingCount = health.PendingCount + (long)spools.PendingEvents;
        var storedBytes = health.StoredBytes + spools.Bytes;
        var oldestPending = health.OldestPendingUtc is { } outboxOldest && spools.OldestPendingUtc is { } spoolOldest
            ? (outboxOldest < spoolOldest ? outboxOldest : spoolOldest)
            : health.OldestPendingUtc ?? spools.OldestPendingUtc;
        if (terminalLimit is { } failures && failedCount >= failures)
            throw Denial($"Security event terminal delivery failures ({failedCount}) reached the fail-closed limit ({failures}).", reporter);
        if (pendingLimit is { } pending && pendingCount >= pending)
            throw Denial($"Security event pending backlog ({pendingCount}) reached the fail-closed limit ({pending}).", reporter);
        if (ageLimit is { } age && oldestPending is { } oldest)
        {
            var ageSeconds = Math.Max(0, ((nowUtc ?? DateTimeOffset.UtcNow) - oldest).TotalSeconds);
            if (ageSeconds >= age)
                throw Denial($"Oldest pending security event age ({(long)ageSeconds}s) reached the fail-closed limit ({age}s).", reporter);
        }
        if (byteLimit is { } bytes && storedBytes >= bytes)
            throw Denial($"Security event outbox size ({storedBytes} bytes) reached the fail-closed limit ({bytes} bytes).", reporter);
    }

    private static long? Threshold(ExecutionPolicySnapshot snapshot, string key)
    {
        if (!snapshot.GovernedValues.TryGetValue(key, out var raw)
            || !long.TryParse(raw, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var value)
            || value < 1)
            return null;
        return value;
    }

    private static SecurityEventDeliveryUnavailableException Denial(
        string reason,
        BootstrapSecurityEventReporter? reporter)
    {
        var exception = new SecurityEventDeliveryUnavailableException(reason);
        (reporter ?? BootstrapSecurityEventReporter.CreateDefault(SecurityEventOutboxPaths.Bootstrap()))
            .Report("security-event-health-gate", exception);
        return exception;
    }
}
