using System;
using System.IO;

namespace ETL_SQL.Core.Governance.WorkerProtocol;

/// <summary>
/// The per-run audit spool's capacity, carried in the assignment and bound by its inputs digest.
/// A full spool is an append failure: the worker stops the run, it never drops an event.
/// </summary>
public sealed record WorkerAuditCapacity(long MaxBytes, int MaxEvents)
{
    /// <summary>The largest spool an assignment may ask for: the existing outbox default.</summary>
    public const long MaximumBytes = 64L * 1024 * 1024;

    /// <summary>The most events an assignment may ask for: the existing outbox default.</summary>
    public const int MaximumEvents = 100_000;

    /// <summary>
    /// The capacity an assignment carries unless the parent sets another. No owner value exists yet, so it is the
    /// existing outbox default.
    /// </summary>
    public static WorkerAuditCapacity Default { get; } = new(MaximumBytes, MaximumEvents);

    public bool IsValid => MaxBytes is >= 1 and <= MaximumBytes && MaxEvents is >= 1 and <= MaximumEvents;
}

/// <summary>
/// Where a cold worker's audit spool lives: <c>&lt;run dir&gt;/audit/spool.db</c>, under the run directory's owner-only
/// protection. The location is fixed, never carried in a frame, so the parent and the worker derive
/// the same path from the run directory alone.
/// </summary>
public static class WorkerAuditSpoolLayout
{
    public const string DirectoryName = "audit";
    public const string FileName = "spool.db";

    public static string DirectoryOf(string runDirectory)
    {
        ArgumentException.ThrowIfNullOrEmpty(runDirectory);
        return Path.Combine(runDirectory, DirectoryName);
    }

    public static string PathOf(string runDirectory) => Path.Combine(DirectoryOf(runDirectory), FileName);
}

/// <summary>
/// What the worker reports about its spool in the <c>result</c> frame. <see cref="Fault"/> is set
/// once any event was lost or the spool failed its readiness check; <see cref="Dropped"/> counts the events whose
/// append failed. Both are worker-reported: a compromised worker can omit events with a healthy spool (L-6), so the
/// parent records a gap on a fault and never records completeness on the worker's word.
/// </summary>
public sealed record WorkerAuditReport(bool Fault, long Dropped)
{
    public static WorkerAuditReport Clean { get; } = new(false, 0);

    /// <summary>A dropped event always sets the fault; a fault may have no drop (a spool found full or missing).</summary>
    public bool IsConsistent => Dropped >= 0 && (Fault || Dropped == 0);
}
