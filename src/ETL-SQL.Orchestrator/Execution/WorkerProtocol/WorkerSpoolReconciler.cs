using System;
using System.IO;
using ETL_SQL.Core.Governance;
using ETL_SQL.Core.Governance.WorkerProtocol;

namespace ETL_SQL.Orchestrator.Execution.WorkerProtocol;

/// <summary>
/// What the parent knows about an attempt when it reconciles that attempt's spool after the fact (from its attempt row at
/// activation). When it does not know whether the worker accepted or what the worker reported, it must say accepted with no
/// report: the import is then never "complete as reported".
/// </summary>
public sealed record WorkerAuditAttemptContext(
    Guid AttemptId,
    string? TenantId,
    WorkerAuditCapacity Capacity,
    bool AcceptedObserved,
    WorkerAuditReport? WorkerReport)
{
    internal string? ReservedQuarantinePath { get; init; }
    internal string? AuditStatus { get; init; }
}

/// <param name="Imported">Run directories whose spool was imported and which were deleted.</param>
/// <param name="Quarantined">Run directories moved under the quarantine root, or left in place because the move failed.</param>
/// <param name="Orphans">Run directories with an audit spool and no attempt the parent knows; quarantined unimported.</param>
/// <param name="Retried">Quarantined run directories whose import now succeeded and which were deleted.</param>
/// <param name="ScratchRemoved">Leftover private spool copies removed from the quarantine root.</param>
/// <param name="OrphansUnrecorded">Orphans whose authoritative event the enrolled outbox refused; they are quarantined all the same.</param>
public sealed record WorkerSpoolReconciliation(int Imported, int Quarantined, int Orphans, int Retried, int ScratchRemoved,
    int OrphansUnrecorded = 0);

/// <summary>
/// Restart reconciliation and gate input for cold worker spools (PA P6 c3; the design contract).
/// <para>
/// Layout: the cold dispatcher stages each attempt's run directory directly under one run root, named by the attempt id
/// (<c>N</c> format), and passes one quarantine root to <see cref="WorkerAuditIngestor"/>. Run directories with any other name,
/// or whose attempt the parent no longer knows, are orphans.
/// </para>
/// <para>
/// Dormant: nothing in product calls this yet. At activation the cold dispatcher runs <see cref="ReconcileAtStartup"/> before it
/// launches anything, <see cref="RetryQuarantined"/> on a timer, and passes <see cref="Measure"/> to
/// <see cref="SecurityEventHealthGate.EnsureExecutionAllowed"/> at admission and before <c>DeliveryPossible</c>. None of them
/// may run concurrently with another of them for the same roots.
/// </para>
/// </summary>
public static class WorkerSpoolReconciler
{
    public const string OrphanPrefix = "orphan-";
    public const string OrphanReason = "AUDIT_INGEST_FAILED: orphan run directory";
    private const string ParentActor = "orchestrator";

    /// <summary>
    /// Imports every spool left in the run root by a previous parent process. Call it only while no worker of this run root is
    /// alive (before the first launch after a start): a live worker's spool would be imported, and its directory moved, under it.
    /// </summary>
    public static WorkerSpoolReconciliation ReconcileAtStartup(
        string runRoot, string quarantineRoot, Func<Guid, WorkerAuditAttemptContext?> resolve, ISecurityEventOutbox enrolled)
    {
        ArgumentException.ThrowIfNullOrEmpty(runRoot);
        ArgumentException.ThrowIfNullOrEmpty(quarantineRoot);
        ArgumentNullException.ThrowIfNull(resolve);
        ArgumentNullException.ThrowIfNull(enrolled);
        int imported = 0, quarantined = 0, orphans = 0, unrecorded = 0;
        if (!Directory.Exists(runRoot)) return new(0, 0, 0, 0, 0);

        foreach (var runDirectory in Directory.GetDirectories(runRoot))
        {
            var name = Path.GetFileName(runDirectory);
            var context = TryReadAttemptId(name, out var attemptId) ? resolve(attemptId) : null;
            if (context is null || context.AttemptId != attemptId)
            {
                if (!HasSpool(runDirectory)) continue;
                if (!QuarantineOrphan(runDirectory, name, quarantineRoot, enrolled)) unrecorded++;
                orphans++;
                continue;
            }

            var outcome = WorkerAuditIngestor.Ingest(Request(context, runDirectory, quarantineRoot), enrolled);
            if (outcome.MayDeleteRunDirectory)
            {
                Directory.Delete(runDirectory, recursive: true);
                imported++;
            }
            else
            {
                quarantined++;
            }
        }
        return new(imported, quarantined, orphans, 0, 0, unrecorded);
    }

    /// <summary>
    /// Retries the import of quarantined run directories whose gap can heal (the parent's own outbox refused an append), and
    /// removes leftover private spool copies. A directory is deleted only after its import succeeded; a missing, corrupt or
    /// orphan spool stays until an audited operator action.
    /// </summary>
    public static WorkerSpoolReconciliation RetryQuarantined(
        string quarantineRoot, Func<Guid, WorkerAuditAttemptContext?> resolve, ISecurityEventOutbox enrolled)
    {
        ArgumentException.ThrowIfNullOrEmpty(quarantineRoot);
        ArgumentNullException.ThrowIfNull(resolve);
        ArgumentNullException.ThrowIfNull(enrolled);
        int retried = 0, scratchRemoved = 0;
        if (!Directory.Exists(quarantineRoot)) return new(0, 0, 0, 0, 0);

        foreach (var directory in Directory.GetDirectories(quarantineRoot))
        {
            var name = Path.GetFileName(directory);
            if (name.StartsWith(WorkerAuditIngestor.ScratchPrefix, StringComparison.Ordinal))
            {
                Directory.Delete(directory, recursive: true);
                scratchRemoved++;
                continue;
            }
            if (!TryReadAttemptId(name, out var attemptId) || !IsRetryable(directory + WorkerAuditIngestor.GapMarkerSuffix))
                continue;
            if (resolve(attemptId) is not { } context || context.AttemptId != attemptId)
                continue;

            var outcome = WorkerAuditIngestor.Ingest(Request(context, directory, quarantineRoot), enrolled);
            if (!outcome.MayDeleteRunDirectory) continue;
            Directory.Delete(directory, recursive: true);
            File.Delete(directory + WorkerAuditIngestor.GapMarkerSuffix);
            retried++;
        }
        return new(0, 0, 0, retried, scratchRemoved);
    }

    /// <summary>
    /// The spool backlog for the parent's health gate: events, payload bytes and the oldest event of every un-imported spool in
    /// the run root, each read only from a private copy; and, as terminal failures, every run directory in the quarantine root
    /// plus every un-imported spool that cannot be read. A live run's spool (<paramref name="isLive"/>) is skipped: its worker
    /// holds it open, it is bounded by its assignment's capacity, and it is counted once the run has ended and until it is
    /// imported. Throws only when a root cannot be listed, which the gate treats as unreadable.
    /// </summary>
    public static WorkerSpoolBacklog Measure(string runRoot, string quarantineRoot, Func<Guid, bool> isLive)
    {
        ArgumentException.ThrowIfNullOrEmpty(runRoot);
        ArgumentException.ThrowIfNullOrEmpty(quarantineRoot);
        ArgumentNullException.ThrowIfNull(isLive);
        long events = 0, bytes = 0;
        var terminal = 0;
        DateTimeOffset? oldest = null;
        if (Directory.Exists(runRoot))
        {
            foreach (var runDirectory in Directory.GetDirectories(runRoot))
            {
                if (!HasSpool(runDirectory)) continue;
                if (TryReadAttemptId(Path.GetFileName(runDirectory), out var attemptId) && isLive(attemptId)) continue;
                try
                {
                    var spool = WorkerAuditIngestor.MeasureSpool(
                        WorkerAuditSpoolLayout.PathOf(runDirectory), WorkerAuditCapacity.Default, quarantineRoot);
                    events += spool.Events;
                    bytes += spool.Bytes;
                    if (spool.Oldest is { } at && (oldest is null || at < oldest)) oldest = at;
                }
                catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or InvalidDataException or IOException
                                               or UnauthorizedAccessException)
                {
                    terminal++;
                }
            }
        }
        if (Directory.Exists(quarantineRoot))
        {
            foreach (var directory in Directory.GetDirectories(quarantineRoot))
            {
                if (!Path.GetFileName(directory).StartsWith(WorkerAuditIngestor.ScratchPrefix, StringComparison.Ordinal))
                    terminal++;
            }
        }
        return new((int)Math.Min(events, int.MaxValue), bytes, oldest, terminal);
    }

    // Guid parsing accepts whitespace and upper case. Only the exact directory created for the attempt belongs to it.
    internal static bool TryReadAttemptId(string name, out Guid id) =>
        Guid.TryParseExact(name, "N", out id) && name == id.ToString("N");

    private static WorkerAuditIngestRequest Request(WorkerAuditAttemptContext context, string runDirectory, string quarantineRoot) =>
        new(context.AttemptId, runDirectory, context.TenantId, context.Capacity, context.AcceptedObserved, context.WorkerReport,
            quarantineRoot);

    internal static bool HasSpool(string runDirectory)
    {
        var audit = WorkerAuditSpoolLayout.DirectoryOf(runDirectory);
        return File.Exists(audit) || Directory.Exists(audit) || new FileInfo(audit).LinkTarget is not null;
    }

    /// <summary>Only a gap of the parent's own making can heal by retrying; an unreadable or missing marker is retried.</summary>
    internal static bool IsRetryable(string marker)
    {
        string gap;
        try
        {
            gap = File.ReadAllText(marker).Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
        return gap == WorkerAuditIngestor.GapCode(WorkerAuditGap.ImportFailed)
            || gap == WorkerAuditIngestor.GapCode(WorkerAuditGap.ParentAppendFailed);
    }

    /// <summary>
    /// Records the orphan authoritatively and moves it under the quarantine root, where the gate counts it as a terminal
    /// failure until an audited operator action. False when the record was refused; the move happens either way.
    /// </summary>
    internal static bool QuarantineOrphan(string runDirectory, string name, string quarantineRoot, ISecurityEventOutbox enrolled)
    {
        var securityEvent = SecurityEventContract.Create(SecurityEventSeverity.Error, SecurityEventType.AuditIngestion,
            ParentActor, ParentActor, "run-directory", SecurityEventDecision.Failed, OrphanReason);
        bool recorded;
        try
        {
            enrolled.Emit(securityEvent);
            recorded = true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            recorded = false;
        }
        WorkerAuditIngestor.EnsureQuarantineRoot(quarantineRoot);
        // A taken name belongs to earlier evidence. The new orphan gets a unique one, so both are kept and the run
        // directory isn't reported again at every start.
        var target = Path.Combine(quarantineRoot, OrphanPrefix + name);
        if (Path.Exists(target) || new FileInfo(target).LinkTarget is not null) target += "-" + Guid.NewGuid().ToString("N");
        Directory.Move(runDirectory, target);
        return recorded;
    }
}
