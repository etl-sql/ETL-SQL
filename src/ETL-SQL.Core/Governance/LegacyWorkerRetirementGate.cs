using System;

namespace ETL_SQL.Core.Governance;

/// <summary>
/// Default-off retirement gate for legacy one-shot worker modes (<c>runner</c> and
/// <c>run --inputs-stdin</c>). Remains inactive while durable cold-worker dispatch is disabled so
/// existing hosts are unchanged; when explicitly enabled, both legacy entry points fail closed
/// before reading stdin or launching a warm runner.
/// </summary>
public static class LegacyWorkerRetirementGate
{
    public const string EnvironmentVariableName = "ETLSQL_RETIRE_LEGACY_WORKERS";
    public const string RefusalCode = "LEGACY_WORKER_MODE_RETIRED";
    public const int RefusalExitCode = 2;

    public static bool IsRetired(string? overrideValue = null)
    {
        var raw = overrideValue ?? Environment.GetEnvironmentVariable(EnvironmentVariableName);
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var trimmed = raw.Trim();
        return string.Equals(trimmed, "1", StringComparison.Ordinal)
               || string.Equals(trimmed, "true", StringComparison.OrdinalIgnoreCase);
    }
}
