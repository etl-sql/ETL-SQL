using System;
using System.Collections.Generic;
using System.Linq;
using ETL_SQL.Common;
using ETL_SQL.Common.WorkerConfiguration;

namespace ETL_SQL.Orchestrator.Execution;

internal static class WorkerEnvironment
{
    private static readonly HashSet<string> Roots = WorkerSettingCatalog.Entries.Keys
        .Concat(WorkerSettingCatalog.Excluded.Select(entry => entry.Path))
        .Concat(WorkerConfigurationBoundary.PrivilegedServicePaths)
        .Concat(WorkerConfigurationBoundary.AuthorizedWorkerPaths)
        .Select(path => path.Split(':')[0]).ToHashSet(StringComparer.OrdinalIgnoreCase);

    internal static bool IsConfiguration(string normalized) =>
        Roots.Contains(normalized.Split(':', 2)[0]);

    /// <summary>
    /// True when the key belongs to a contract entry (the entry itself, a list element or a record
    /// field) that is Host-scoped and may come from the environment. Anything else under a
    /// configuration root is stripped and not projected, so it never reaches the projector, where an
    /// ineligible security input would refuse every launch.
    /// </summary>
    internal static bool IsEnvironmentHostSetting(string path)
    {
        var candidate = path;
        while (!WorkerSettingCatalog.TryGet(candidate, out _))
        {
            var cut = candidate.LastIndexOf(':');
            if (cut <= 0) return false;
            candidate = candidate[..cut];
        }
        var owner = WorkerSettingCatalog.Entries[candidate];
        return owner.Scope == WorkerSettingScope.Host
            && owner.Sources.HasFlag(WorkerSettingSources.Environment);
    }

    internal static Dictionary<string, string> Project()
    {
        // The public FromValues overload expects configuration paths. Keep collisions
        // visible to the projector and leave assignment-owned fields to the parent.
        var values = WorkerConfigurationLayers.ProcessEnvironment()
            .Select(pair => KeyValuePair.Create(pair.Key.Replace("__", ":", StringComparison.Ordinal), pair.Value))
            .Where(pair => IsEnvironmentHostSetting(pair.Key));
        var layer = WorkerConfigurationLayers.FromValues(WorkerSettingSources.Environment, values);
        var projection = WorkerConfigurationProjector.Project([layer], new WorkerAssignmentInput
        {
            Kind = WorkerAssignmentKind.HostJob,
            // Assignment-scoped placeholders: never emitted below; the executor sets the real values.
            ParentValues = new Dictionary<string, string?>
            {
                ["Governance:Tools:RequireUseGrants"] = "false",
                [ETL_SQL.Core.Governance.LegacyCatalogAdmission.ConfigurationPath] = "deny",
            }
        }).GetProjectionOrThrow();

        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var setting in projection.Settings.Values)
        {
            var entry = WorkerSettingCatalog.Entries[setting.Path];
            if (entry.Scope != WorkerSettingScope.Host || !entry.Sources.HasFlag(WorkerSettingSources.Environment)
                || entry.RequiresSecretProviderGrant || WorkerConfigurationBoundary.IsPrivileged(setting.Path))
                continue;
            var key = setting.Path.Replace(":", "__", StringComparison.Ordinal);
            if (setting.Source == layer.Name && setting.Value is not null)
                result[key] = setting.Value;
            foreach (var item in setting.Elements)
                if (item.Source == layer.Name)
                    result[$"{key}__{item.Index}"] = item.Value;
        }
        return result;
    }
}
