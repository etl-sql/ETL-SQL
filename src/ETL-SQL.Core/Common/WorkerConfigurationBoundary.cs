using System;
using System.Collections.Generic;
using System.Linq;
using ETL_SQL.Core.Governance;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Primitives;

namespace ETL_SQL.Common;

/// <summary>
/// Keeps the Orchestrator's privileged service settings out of a job worker's configuration. A
/// worker runs under the service account, so on an installed host it can read
/// <see cref="ConfigurationExtensions.InstalledSecretsFileName"/> and would otherwise load the JWT
/// signing secrets, API keys, identity-signing secrets and first-run password into its own
/// configuration. No worker code path uses them, so a worker hides them from every configuration
/// source (JSON files, the secrets file, environment variables, overrides).
/// </summary>
/// <remarks>
/// This is a configuration boundary, not a filesystem boundary: the worker process still runs as
/// the service account. Script file access to the application's settings files is blocked
/// separately by <c>SecurityService</c>.
/// </remarks>
public static class WorkerConfigurationBoundary
{
    /// <summary>
    /// Set to <c>1</c> by the Orchestrator for every process-spawned worker (one-shot and warm).
    /// Not a secret and not a privilege: it only removes settings, so setting it elsewhere is harmless.
    /// </summary>
    public const string WorkerMarkerEnvironmentName = "ETLSQL_ORCHESTRATOR_WORKER";

    /// <summary>
    /// Configuration paths a worker never sees, with everything beneath them: every
    /// installer-managed service secret, the scheduled-tool directory credentials, and service
    /// secrets whose names the general secret-key rule does not recognize.
    /// </summary>
    // COMPAT_BREAK: 0.24 — Orchestrator workers no longer read these settings from any source.
    public static readonly IReadOnlyList<string> PrivilegedServicePaths =
    [
        .. ConfigurationExtensions.InstalledSecretPaths,
        ScheduledToolPrincipalRequest.ConfigurationSection,
        "Portal:Gateway:ViewerContextHmacKey",
    ];

    /// <summary>
    /// Sections owned by the Portal and Orchestrator services. Within them, any key the shared
    /// secret-key rule (<see cref="ETL_SQL.Core.Common.SupportBundleRedactor.IsSecretKey"/>) classes as a
    /// secret is service-only. Connector and <c>Governance:Secrets</c> settings are outside these
    /// sections and stay available to scripts.
    /// </summary>
    public static readonly IReadOnlyList<string> ServiceOwnedSections = ["Portal", "Orchestrator", "SaaS"];

    /// <summary>
    /// Secret-shaped service settings a worker is authorized to read: the worker opens the
    /// Orchestrator store to look its job up, so it needs the store's connection string.
    /// </summary>
    public static readonly IReadOnlyList<string> AuthorizedWorkerPaths = ["Orchestrator:Database:ConnectionString"];

    public static bool IsOrchestratorWorker(Func<string, string?>? getEnvironmentVariable = null) =>
        (getEnvironmentVariable ?? Environment.GetEnvironmentVariable)(WorkerMarkerEnvironmentName) == "1";

    /// <summary>
    /// True when a worker must not see <paramref name="key"/>: a privileged path or anything beneath
    /// it, or a secret-shaped key inside a service-owned section, unless the key is authorized.
    /// Accepts either separator (<c>:</c> or <c>__</c>), case-insensitive like configuration keys.
    /// </summary>
    public static bool IsPrivileged(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var path = key.Replace("__", ConfigurationPath.KeyDelimiter, StringComparison.Ordinal);
        if (AuthorizedWorkerPaths.Any(p => path.Equals(p, StringComparison.OrdinalIgnoreCase)))
            return false;
        if (PrivilegedServicePaths.Any(p => IsAtOrBelow(path, p)))
            return true;
        return ServiceOwnedSections.Any(section => IsAtOrBelow(path, section)
                && path.Length > section.Length
                && ETL_SQL.Core.Common.SupportBundleRedactor.IsSecretKey(path[(section.Length + 1)..]));
    }

    private static bool IsAtOrBelow(string path, string root) =>
        path.Equals(root, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(root + ConfigurationPath.KeyDelimiter, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Wraps every source already added to <paramref name="builder"/> so privileged paths are
    /// invisible. Call after the last source is added.
    /// </summary>
    public static IConfigurationBuilder ExcludePrivilegedServiceSettings(this IConfigurationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var sources = builder.Sources;
        for (var i = 0; i < sources.Count; i++)
        {
            if (sources[i] is not PrivilegedSettingsExcludingSource)
                sources[i] = new PrivilegedSettingsExcludingSource(sources[i]);
        }
        return builder;
    }

    private sealed class PrivilegedSettingsExcludingSource(IConfigurationSource inner) : IConfigurationSource
    {
        public IConfigurationProvider Build(IConfigurationBuilder builder) =>
            new PrivilegedSettingsExcludingProvider(inner.Build(builder));
    }

    private sealed class PrivilegedSettingsExcludingProvider(IConfigurationProvider inner)
        : IConfigurationProvider, IDisposable
    {
        public bool TryGet(string key, out string? value)
        {
            if (IsPrivileged(key))
            {
                value = null;
                return false;
            }
            return inner.TryGet(key, out value);
        }

        public void Set(string key, string? value)
        {
            if (!IsPrivileged(key))
                inner.Set(key, value);
        }

        public IChangeToken GetReloadToken() => inner.GetReloadToken();

        public void Load() => inner.Load();

        public IEnumerable<string> GetChildKeys(IEnumerable<string> earlierKeys, string? parentPath)
        {
            var own = inner.GetChildKeys([], parentPath)
                .Where(child => !IsPrivileged(parentPath is null ? child : ConfigurationPath.Combine(parentPath, child)));
            return earlierKeys.Concat(own).OrderBy(k => k, ConfigurationKeyComparer.Instance);
        }

        public void Dispose() => (inner as IDisposable)?.Dispose();
    }
}
