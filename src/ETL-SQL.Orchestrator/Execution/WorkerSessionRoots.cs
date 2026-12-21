using System;
using System.IO;
using ETL_SQL.Core.Common;
using Microsoft.Extensions.Configuration;

namespace ETL_SQL.Orchestrator.Execution;

/// <summary>
/// Where worker session state lives, derived only from the parent's own configuration. Shared by
/// the R1 dispatcher and the cold worker assignment factory, so both place a tenant's sessions in
/// the same partition.
/// </summary>
internal static class WorkerSessionRoots
{
    /// <summary>Partition name for runs without a tenant (the legacy session root).</summary>
    internal const string UnscopedTenantPartition = "_unscoped";

    /// <summary>Default leaf name of the tenant session root, a sibling of the legacy root.</summary>
    internal const string TenantSessionRootSuffix = "-tenants";

    /// <summary>The session root every unscoped run (and every pre-0.24 run) used.</summary>
    internal static string ResolveLegacySessionRoot(IConfiguration? configuration)
    {
        var configured = configuration?["Session:Root"];
        var root = string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ETL-SQL", "Sessions")
            : configured;
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
    }

    /// <summary>
    /// Root of the per-tenant session partitions. It sits beside the legacy root, never inside it:
    /// an unscoped worker's session reaper deletes old top-level folders under its own root, so a
    /// partition inside the legacy root could be removed by a run from outside the tenant.
    /// </summary>
    internal static string ResolveTenantSessionsRoot(IConfiguration? configuration)
    {
        var legacy = ResolveLegacySessionRoot(configuration);
        var configured = configuration?["Session:TenantRoot"];
        var root = string.IsNullOrWhiteSpace(configured)
            ? legacy + TenantSessionRootSuffix
            : Path.TrimEndingDirectorySeparator(Path.GetFullPath(configured));
        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        if (root.Equals(legacy, comparison)
            || root.StartsWith(legacy + Path.DirectorySeparatorChar, comparison)
            || legacy.StartsWith(root + Path.DirectorySeparatorChar, comparison))
        {
            throw new InvalidOperationException(
                "Session:TenantRoot must not be the same as, inside, or above Session:Root.");
        }
        return root;
    }

    /// <summary>The session root a worker for <paramref name="tenantPartition"/> uses; null when unscoped.</summary>
    internal static string? ResolveTenantSessionRoot(IConfiguration? configuration, string tenantPartition)
    {
        if (tenantPartition == UnscopedTenantPartition)
            return null;
        var root = ResolveTenantSessionsRoot(configuration);
        var path = Path.GetFullPath(Path.Combine(root, tenantPartition));
        if (!SafePath.IsWithinRoot(root, path)
            || !string.Equals(Path.GetFileName(path), tenantPartition, StringComparison.Ordinal))
            throw new InvalidOperationException("Tenant session path escapes its root.");
        return path;
    }
}
