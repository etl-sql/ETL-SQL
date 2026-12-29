using System;
using System.Threading;

namespace ETL_SQL.Core.Data;

/// <summary>
/// The hosted worker's store-less assertion (the design contract): once a job worker denies
/// orchestration stores, constructing one in that process throws. The worker denies them before it builds any service,
/// so an orchestration store, its dialect or the store factory can never be reached in a worker, and nothing can fall back
/// to the default SQLite orchestration database. SQLite connectors, session metadata and the audit spool are not
/// orchestration stores and are unaffected.
/// </summary>
public static class OrchestrationStoreGuard
{
    private static int _denied;

    /// <summary>True once this process has denied orchestration stores.</summary>
    public static bool IsDenied => Volatile.Read(ref _denied) != 0;

    /// <summary>Denies orchestration stores for the rest of this process's life. Idempotent and irreversible.</summary>
    public static void DenyInThisProcess() => Interlocked.Exchange(ref _denied, 1);

    /// <summary>Called by every orchestration store, dialect and factory constructor.</summary>
    public static void ThrowIfDenied(Type storeType)
    {
        ArgumentNullException.ThrowIfNull(storeType);
        if (IsDenied)
            throw new OrchestrationStoreDeniedException(storeType);
    }

    /// <summary>Restores the default (allowed) for an in-process test; never called by a host.</summary>
    internal static void AllowForTests() => Interlocked.Exchange(ref _denied, 0);
}

/// <summary>An orchestration store was constructed in a process that denied them.</summary>
public sealed class OrchestrationStoreDeniedException(Type storeType)
    : InvalidOperationException($"An orchestration store ({storeType.Name}) cannot be constructed in a hosted job worker.")
{
    public Type StoreType { get; } = storeType;
}
