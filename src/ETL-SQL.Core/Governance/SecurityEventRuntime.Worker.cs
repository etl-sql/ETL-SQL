namespace ETL_SQL.Core.Governance;

/// <summary>
/// A job worker could not record a security event, so the run stops. The message carries only the
/// fixed code; the cause stays in <see cref="Cause"/> for the worker's own log.
/// </summary>
public sealed class AuditUnavailableException(Exception cause)
    : ETL_SQL.Services.SecurityException(
        $"{AuditUnavailableException.Code}: a security event could not be recorded; the run was stopped."),
      ISecurityEventEmittedException
{
    public const string Code = "AUDIT_UNAVAILABLE";

    public Exception Cause { get; } = cause;
}

/// <summary>
/// Worker audit mode. A job worker records every security event in a
/// per-run spool, synchronously, and a lost event is never only counted: it stops the run at the next
/// statement and denies every further governed operation.
/// </summary>
public static partial class SecurityEventRuntime
{
    private static WorkerAuditSpool? _workerSpool;
    private static Exception? _workerAuditFault;
    private static long _workerDroppedCount;

    /// <summary>True once <see cref="EnterWorkerAuditMode"/> has run in this process.</summary>
    public static bool IsWorkerAuditMode => Volatile.Read(ref _workerSpool) is not null;

    /// <summary>The first lost event's cause, or null while every event has been recorded.</summary>
    public static Exception? WorkerAuditFault => Volatile.Read(ref _workerAuditFault);

    /// <summary>
    /// Installs <paramref name="spool"/> as the process sink, for the rest of the process. The sink can
    /// no longer be replaced, and a later outbox configuration (enrolled or standalone) throws.
    /// <paramref name="maxBytes"/> and <paramref name="maxEvents"/> are the spool's capacity, checked by
    /// <see cref="EnsureWorkerAuditSpoolReady"/>.
    /// </summary>
    public static void EnterWorkerAuditMode(ISecurityEventOutbox spool, long maxBytes, int maxEvents)
    {
        ArgumentNullException.ThrowIfNull(spool);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBytes, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxEvents, 1);
        lock (SinkSync)
        {
            if (_workerSpool is not null)
                throw new InvalidOperationException("Worker audit mode is already installed.");
            Volatile.Write(ref _sink, spool);
            Volatile.Write(ref _workerSpool, new WorkerAuditSpool(spool, maxBytes, maxEvents));
        }
    }

    /// <summary>
    /// The worker's report on its spool for the <c>result</c> frame (PA P6 c2): whether a fault was recorded, and how
    /// many appends failed in worker mode. Not meaningful outside worker mode.
    /// </summary>
    public static WorkerProtocol.WorkerAuditReport CurrentWorkerAuditReport() =>
        new(Volatile.Read(ref _workerAuditFault) is not null, Interlocked.Read(ref _workerDroppedCount));

    /// <summary>Throws the run-stopping exception once a worker has lost an event.</summary>
    public static void ThrowIfWorkerAuditFault()
    {
        if (Volatile.Read(ref _workerAuditFault) is { } fault)
            throw new AuditUnavailableException(fault);
    }

    /// <summary>
    /// The worker's replacement for the enrolled-outbox health gate: the spool must exist and have
    /// capacity left. A missing, unreadable or full spool records the fault and stops the run.
    /// </summary>
    public static void EnsureWorkerAuditSpoolReady()
    {
        ThrowIfWorkerAuditFault();
        var spool = Volatile.Read(ref _workerSpool)
            ?? throw new InvalidOperationException("Worker audit mode is not installed.");
        Exception? failure = null;
        try
        {
            if (!File.Exists(spool.Outbox.DatabasePath))
                failure = new FileNotFoundException("The worker audit spool is missing.");
            else
            {
                var health = spool.Outbox.GetHealth();
                if (health.StoredBytes >= spool.MaxBytes || health.PendingCount >= spool.MaxEvents)
                    failure = new SecurityEventOutboxFullException("The worker audit spool is full.");
            }
        }
        catch (Exception unreadable)
        {
            failure = unreadable;
        }
        if (failure is null) return;
        RecordWorkerAuditFailure(failure);
        ThrowIfWorkerAuditFault();
    }

    private static void RecordWorkerAuditFailure(Exception failure)
    {
        if (Volatile.Read(ref _workerSpool) is null) return;
        Interlocked.CompareExchange(ref _workerAuditFault, failure, null);
    }

    /// <summary>An event a worker could not append: counted, and the fault recorded.</summary>
    private static void RecordWorkerAuditDrop(Exception failure)
    {
        if (Volatile.Read(ref _workerSpool) is null) return;
        Interlocked.Increment(ref _workerDroppedCount);
        RecordWorkerAuditFailure(failure);
    }

    private static void ThrowIfWorkerAuditSinkLocked()
    {
        if (_workerSpool is not null)
            throw new InvalidOperationException("The worker audit spool cannot be replaced.");
    }

    /// <summary>Leaves worker audit mode; tests only, because the mode is otherwise process-wide.</summary>
    internal static void ResetWorkerAuditModeForTests()
    {
        lock (SinkSync)
        {
            Volatile.Write(ref _workerSpool, null);
            Volatile.Write(ref _workerAuditFault, null);
            Interlocked.Exchange(ref _workerDroppedCount, 0);
            Volatile.Write(ref _sink, NullSecurityEventSink.Instance);
        }
    }

    private sealed record WorkerAuditSpool(ISecurityEventOutbox Outbox, long MaxBytes, int MaxEvents);
}
