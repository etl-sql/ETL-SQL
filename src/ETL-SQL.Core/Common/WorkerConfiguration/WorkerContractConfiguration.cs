using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Primitives;

namespace ETL_SQL.Common.WorkerConfiguration;

/// <summary>
/// The single configuration source of a job worker: the validated projection, read-only, with no
/// reload and no other provider beside it. Consumers read it through the ordinary
/// <see cref="IConfiguration"/> interfaces, so no consumer changes are needed.
/// </summary>
public static class WorkerContractConfiguration
{
    /// <summary>
    /// Builds the worker's whole configuration from one projection, after re-verifying that it is a
    /// complete projection of the current contract and that its digest matches its content.
    /// </summary>
    public static IConfigurationRoot Build(WorkerConfigurationProjection projection) => Build(projection, observer: null);

    /// <summary>Test seam: <paramref name="observer"/> sees every key a consumer asks for.</summary>
    internal static IConfigurationRoot Build(WorkerConfigurationProjection projection, Action<string>? observer)
    {
        ArgumentNullException.ThrowIfNull(projection);
        Verify(projection);
        return new WorkerContractConfigurationRoot(new WorkerContractConfigurationProvider(projection, observer));
    }

    /// <summary>True when <paramref name="configuration"/> is a worker contract root.</summary>
    public static bool IsContractRoot(IConfiguration? configuration) => configuration is WorkerContractConfigurationRoot;

    private static void Verify(WorkerConfigurationProjection projection)
    {
        var catalog = WorkerSettingCatalog.Entries;
        if (projection.ContractVersion != WorkerSettingCatalog.ContractVersion)
            throw new WorkerContractValidationException("The projection was made for another contract version.");
        if (projection.Settings.Count != catalog.Count)
            throw new WorkerContractValidationException("The projection does not cover the contract.");
        foreach (var (path, setting) in projection.Settings)
        {
            if (!catalog.TryGetValue(path, out var entry)
                || !string.Equals(entry.Path, setting.Path, StringComparison.Ordinal)
                || entry.Shape != setting.Shape)
                throw new WorkerContractValidationException("The projection holds a field outside the contract.");
        }
        var digest = WorkerConfigurationProjector.ComputeDigest(projection.ContractVersion, projection.AssignmentKind,
            projection.Settings, catalog);
        if (!string.Equals(digest, projection.Digest, StringComparison.Ordinal))
            throw new WorkerContractValidationException("The projection does not match its digest.");
    }
}

/// <summary>A projection that cannot become a worker configuration. The message never carries a value.</summary>
public sealed class WorkerContractValidationException(string message) : InvalidOperationException(message);

/// <summary>
/// The worker's configuration root. Writes are ignored, <see cref="Reload"/> does nothing, the reload
/// token never fires, and the provider collection is immutable.
/// </summary>
public sealed class WorkerContractConfigurationRoot : IConfigurationRoot
{
    private static readonly IChangeToken NeverChanges = new CancellationChangeToken(System.Threading.CancellationToken.None);
    private readonly WorkerContractConfigurationProvider _provider;

    internal WorkerContractConfigurationRoot(WorkerContractConfigurationProvider provider)
    {
        _provider = provider;
        Providers = ImmutableArray.Create<IConfigurationProvider>(provider);
    }

    public WorkerConfigurationProjection Projection => _provider.Projection;

    /// <summary>Paths delivered as authoritative empty collections.</summary>
    public IReadOnlySet<string> ExplicitEmptyPaths => _provider.ExplicitEmptyPaths;

    public IEnumerable<IConfigurationProvider> Providers { get; }

    public string? this[string key]
    {
        get => _provider.TryGet(key, out var value) ? value : null;
        set { /* Immutable: writes through IConfiguration are ignored. */ }
    }

    public IConfigurationSection GetSection(string key) => new ConfigurationSection(this, key);

    public IEnumerable<IConfigurationSection> GetChildren() =>
        _provider.GetChildKeys([], null)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(GetSection)
            .ToArray();

    public IChangeToken GetReloadToken() => NeverChanges;

    /// <summary>Immutable: nothing reloads the contract.</summary>
    public void Reload()
    {
    }
}

/// <summary>
/// Presents a projection exactly as configuration providers present the same state today: a value,
/// indexed children (original indices kept), an explicitly empty list (the key with an empty value
/// and no children, as an empty JSON array reads), or nothing.
/// </summary>
public sealed class WorkerContractConfigurationProvider : ConfigurationProvider, IConfigurationProvider
{
    private static readonly IChangeToken NeverChanges = new CancellationChangeToken(System.Threading.CancellationToken.None);
    private readonly Action<string>? _observer;

    internal WorkerContractConfigurationProvider(WorkerConfigurationProjection projection, Action<string>? observer)
    {
        Projection = projection;
        _observer = observer;
        var data = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var empty = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var setting in projection.Settings.Values)
        {
            switch (setting.State)
            {
                case WorkerProjectedState.Empty:
                    data[setting.Path] = string.Empty;
                    empty.Add(setting.Path);
                    break;
                case WorkerProjectedState.Values when setting.Shape == WorkerSettingShape.Scalar:
                    data[setting.Path] = setting.Value;
                    break;
                case WorkerProjectedState.Values:
                    foreach (var element in setting.Elements)
                        data[ConfigurationPath.Combine(setting.Path, element.Index.ToString(CultureInfo.InvariantCulture))] = element.Value;
                    break;
            }
        }
        Data = data.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
        ExplicitEmptyPaths = empty.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
    }

    public WorkerConfigurationProjection Projection { get; }

    /// <summary>Paths delivered as authoritative empty collections.</summary>
    public IReadOnlySet<string> ExplicitEmptyPaths { get; }

    public override bool TryGet(string key, out string? value)
    {
        _observer?.Invoke(key);
        return base.TryGet(key, out value);
    }

    public override IEnumerable<string> GetChildKeys(IEnumerable<string> earlierKeys, string? parentPath)
    {
        if (parentPath is not null) _observer?.Invoke(parentPath);
        return base.GetChildKeys(earlierKeys, parentPath);
    }

    /// <summary>Immutable: nothing reloads the contract.</summary>
    public override void Load()
    {
    }

    /// <summary>Immutable: writes are ignored.</summary>
    public override void Set(string key, string? value)
    {
    }

    IChangeToken IConfigurationProvider.GetReloadToken() => NeverChanges;
}
