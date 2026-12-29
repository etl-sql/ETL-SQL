namespace ETL_SQL.Core.Security;

/// <summary>
/// Non-secret logical key requirement metadata safe for manifests and portable exports.
/// Contains no key bytes and no caller-supplied scope authority.
/// </summary>
public sealed record DatasetLogicalKeyRequirement(
    string Provider,
    string KeyId,
    string Version,
    KeyPurpose Purpose = KeyPurpose.Dataset);

/// <summary>
/// Policy options governing host-derived dataset key resolution.
/// </summary>
/// <param name="ApprovedHistoricalVersions">
/// Optional allowlist of historical (non-current) key versions permitted for reads.
/// When <c>null</c>, any historical version returned by the provider for the bound tenant scope
/// and dataset purpose is permitted. When provided (including an empty collection), non-current
/// versions must appear in this allowlist (case-insensitive ordinal comparison).
/// </param>
public sealed record DatasetKeyAuthorityOptions(
    IReadOnlyCollection<string>? ApprovedHistoricalVersions = null);

/// <summary>
/// Trusted-host boundary for resolving dataset encryption keys. The tenant scope and
/// <see cref="KeyPurpose.Dataset"/> are fixed by the host when the authority is constructed;
/// callers cannot supply or override scope or purpose.
/// </summary>
public interface IDatasetKeyAuthority
{
    string TenantScope { get; }

    /// <summary>Resolves the current dataset key version for a write operation.</summary>
    ValueTask<ResolvedKeyMaterial> ResolveForWriteAsync(CancellationToken cancellationToken = default);

    /// <summary>Resolves a stamped dataset key version for a read operation.</summary>
    ValueTask<ResolvedKeyMaterial> ResolveForReadAsync(
        string stampedVersion,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Executes an operation with a write-key lease scoped to the duration of the callback.
    /// Zeroization applies only to the lease's own internal buffer upon disposal.
    /// </summary>
    ValueTask<TResult> UseWriteKeyAsync<TResult>(
        Func<ResolvedKeyMaterial, CancellationToken, ValueTask<TResult>> operation,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Executes an operation with a read-key lease scoped to the duration of the callback.
    /// Zeroization applies only to the lease's own internal buffer upon disposal.
    /// </summary>
    ValueTask<TResult> UseReadKeyAsync<TResult>(
        string stampedVersion,
        Func<ResolvedKeyMaterial, CancellationToken, ValueTask<TResult>> operation,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Produces non-secret logical key metadata for manifests or exports after validating
    /// that the descriptor matches this authority's tenant scope and dataset purpose.
    /// </summary>
    DatasetLogicalKeyRequirement DescribeRequirement(KeyMaterialDescriptor descriptor);
}

/// <summary>
/// Default <see cref="IDatasetKeyAuthority"/> implementation backed by an
/// <see cref="IKeyMaterialProvider"/>. Enforces host-derived tenant scope,
/// <see cref="KeyPurpose.Dataset"/>, current-version writes, stamped historical-version
/// allowlist checks on reads, and immediate lease disposal on rejection.
/// </summary>
public sealed class HostDerivedDatasetKeyAuthority : IDatasetKeyAuthority
{
    private readonly IKeyMaterialProvider _provider;
    private readonly HashSet<string>? _approvedHistoricalVersions;

    public HostDerivedDatasetKeyAuthority(
        IKeyMaterialProvider provider,
        string hostDerivedTenantScope,
        DatasetKeyAuthorityOptions? options = null)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        if (string.IsNullOrWhiteSpace(hostDerivedTenantScope))
            throw new ArgumentException("A host-derived tenant scope is required.", nameof(hostDerivedTenantScope));

        TenantScope = hostDerivedTenantScope.Trim();

        if (options?.ApprovedHistoricalVersions is not null)
        {
            _approvedHistoricalVersions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var version in options.ApprovedHistoricalVersions)
            {
                if (!string.IsNullOrWhiteSpace(version))
                    _approvedHistoricalVersions.Add(version.Trim());
            }
        }
    }

    public string TenantScope { get; }

    public async ValueTask<ResolvedKeyMaterial> ResolveForWriteAsync(CancellationToken cancellationToken = default)
    {
        var lease = await _provider.ResolveAsync(
            new KeyMaterialRequest(TenantScope, KeyPurpose.Dataset, Version: null),
            cancellationToken);

        try
        {
            ValidateDescriptor(lease.Descriptor);
            if (!lease.Descriptor.IsCurrent)
                throw new InvalidOperationException("Dataset write resolution must return the current key version.");
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    public async ValueTask<ResolvedKeyMaterial> ResolveForReadAsync(
        string stampedVersion,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(stampedVersion))
            throw new ArgumentException("A stamped dataset key version is required for reads.", nameof(stampedVersion));

        var version = stampedVersion.Trim();
        var lease = await _provider.ResolveAsync(
            new KeyMaterialRequest(TenantScope, KeyPurpose.Dataset, version),
            cancellationToken);

        try
        {
            ValidateDescriptor(lease.Descriptor);
            if (!string.Equals(lease.Descriptor.Version, version, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Dataset key provider returned version '{lease.Descriptor.Version}' instead of requested '{version}'.");
            }

            if (!lease.Descriptor.IsCurrent
                && _approvedHistoricalVersions is not null
                && !_approvedHistoricalVersions.Contains(version))
            {
                throw new UnauthorizedAccessException(
                    "Dataset key version is not approved for historical reads.");
            }

            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    public async ValueTask<TResult> UseWriteKeyAsync<TResult>(
        Func<ResolvedKeyMaterial, CancellationToken, ValueTask<TResult>> operation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        using var lease = await ResolveForWriteAsync(cancellationToken);
        return await operation(lease, cancellationToken);
    }

    public async ValueTask<TResult> UseReadKeyAsync<TResult>(
        string stampedVersion,
        Func<ResolvedKeyMaterial, CancellationToken, ValueTask<TResult>> operation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        using var lease = await ResolveForReadAsync(stampedVersion, cancellationToken);
        return await operation(lease, cancellationToken);
    }

    public DatasetLogicalKeyRequirement DescribeRequirement(KeyMaterialDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ValidateDescriptor(descriptor);
        return new DatasetLogicalKeyRequirement(
            descriptor.Provider,
            descriptor.KeyId,
            descriptor.Version,
            descriptor.Purpose);
    }

    private void ValidateDescriptor(KeyMaterialDescriptor descriptor)
    {
        if (descriptor.Purpose != KeyPurpose.Dataset)
        {
            throw new InvalidOperationException(
                $"Dataset key resolution expected purpose '{KeyPurpose.Dataset}' but received '{descriptor.Purpose}'.");
        }

        if (!string.Equals(descriptor.Scope, TenantScope, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Dataset key resolution expected tenant scope '{TenantScope}' but received '{descriptor.Scope}'.");
        }

        if (string.IsNullOrWhiteSpace(descriptor.Version))
            throw new InvalidOperationException("Dataset key descriptor must specify a non-empty version.");
    }
}
