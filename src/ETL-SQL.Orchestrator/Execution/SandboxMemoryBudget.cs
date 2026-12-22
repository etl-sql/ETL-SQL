namespace ETL_SQL.Orchestrator.Execution;

/// <summary>
/// Splits a sandbox's memory ceiling between the job's heap and everything else in the container.
/// Without a split, a job near the ceiling is killed with no result, or stalls: under gVisor a full
/// container can re-read its own program files endlessly instead of running out of memory (#306).
/// </summary>
internal static class SandboxMemoryBudget
{
    /// <summary>
    /// Memory for the runtime, native libraries and program files. Measured under gVisor: smaller
    /// containers stalled or were killed, whatever the heap limit.
    /// </summary>
    private const long RuntimeReserveBytes = 128L * 1024 * 1024;

    /// <summary>The smallest ceiling a hardened sandbox accepts.</summary>
    internal const long HardenedMinimumBytes = 256L * 1024 * 1024;

    /// <summary>
    /// The managed heap limit: .NET's own container default of 75%, less where that would not leave the
    /// reserve, and never under half.
    /// </summary>
    internal static long HeapLimitBytes(long containerBytes) =>
        Math.Min(containerBytes / 4 * 3, Math.Max(containerBytes - RuntimeReserveBytes, containerBytes / 2));

    // COMPAT_BREAK: 0.24 — any positive limit used to be accepted.
    internal static void RequireHardenedMinimum(long containerBytes, string source)
    {
        if (containerBytes < HardenedMinimumBytes)
            throw new InvalidOperationException(
                $"{source} sets MaxMemoryBytes to {containerBytes}. A hardened sandbox needs at least " +
                $"{HardenedMinimumBytes} (256 MB); a smaller one can stall instead of failing.");
    }
}
