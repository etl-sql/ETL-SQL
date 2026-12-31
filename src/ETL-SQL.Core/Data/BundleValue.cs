using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace ETL_SQL.Core.Data;

/// <summary>Something that publishing took out of a script, such as a connection. The script refers to it by name.</summary>
/// <param name="Content">Encrypted. The store never opens it.</param>
/// <param name="StoredId">
/// The stored value that an earlier version of the bundle uses, if this is still the same one. Then the new version
/// uses it too, and gets what an administrator changes in it.
/// </param>
public sealed record BundlePublishValue(string Name, string Content, string? StoredId = null);

/// <inheritdoc cref="BundlePublishValue"/>
public sealed record BundleValue(string Id, string Name, string Content);

public interface IBundleValueStore
{
    /// <summary>What a version of a bundle refers to. Empty if the version doesn't exist.</summary>
    Task<IReadOnlyList<BundleValue>> GetBundleValuesAsync(
        string? tenantId, string bundleName, int version, CancellationToken cancellationToken = default);
}
