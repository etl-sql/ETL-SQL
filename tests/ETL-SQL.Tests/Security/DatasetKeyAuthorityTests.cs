using System.Text.Json;
using ETL_SQL.Core.Security;
using Xunit;

namespace ETL_SQL.Tests.Security;

public sealed class DatasetKeyAuthorityTests
{
    private static byte[] KeyBytes(byte marker) => Enumerable.Repeat(marker, 32).ToArray();

    private static KeyMaterialDescriptor Desc(
        string scope = "tenant-alpha",
        KeyPurpose purpose = KeyPurpose.Dataset,
        string version = "v2",
        bool isCurrent = true,
        string provider = "vault",
        string keyId = "dataset-key") =>
        new(provider, keyId, scope, purpose, version, isCurrent);

    private sealed class CapturingProvider(Func<KeyMaterialRequest, ResolvedKeyMaterial> factory) : IKeyMaterialProvider
    {
        public List<KeyMaterialRequest> Requests { get; } = [];
        public List<ResolvedKeyMaterial> Leases { get; } = [];

        public ValueTask<ResolvedKeyMaterial> ResolveAsync(
            KeyMaterialRequest request,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            var lease = factory(request);
            Leases.Add(lease);
            return ValueTask.FromResult(lease);
        }
    }

    [Fact]
    public void Constructor_RejectsNullProviderOrBlankScope()
    {
        var provider = new CapturingProvider(_ => new ResolvedKeyMaterial(Desc(), KeyBytes(1)));
        Assert.Throws<ArgumentNullException>(() => new HostDerivedDatasetKeyAuthority(null!, "tenant-alpha"));
        Assert.Throws<ArgumentException>(() => new HostDerivedDatasetKeyAuthority(provider, ""));
        Assert.Throws<ArgumentException>(() => new HostDerivedDatasetKeyAuthority(provider, "   "));
    }

    [Fact]
    public async Task ResolveForWriteAsync_UsesHostDerivedScopeAndDatasetPurpose()
    {
        var provider = new CapturingProvider(_ => new ResolvedKeyMaterial(Desc(version: "v2", isCurrent: true), KeyBytes(7)));
        var authority = new HostDerivedDatasetKeyAuthority(provider, "  tenant-alpha  ");

        Assert.Equal("tenant-alpha", authority.TenantScope);

        using var lease = await authority.ResolveForWriteAsync();

        var req = Assert.Single(provider.Requests);
        Assert.Equal("tenant-alpha", req.Scope);
        Assert.Equal(KeyPurpose.Dataset, req.Purpose);
        Assert.Null(req.Version);
        Assert.Equal("v2", lease.Descriptor.Version);
        Assert.Equal(KeyBytes(7), lease.Bytes.ToArray());
    }

    [Theory]
    [InlineData("tenant-beta", KeyPurpose.Dataset, true, "v2")]
    [InlineData("tenant-alpha", KeyPurpose.Artifact, true, "v2")]
    [InlineData("tenant-alpha", KeyPurpose.Credential, true, "v2")]
    [InlineData("tenant-alpha", KeyPurpose.Dataset, false, "v1")]
    [InlineData("tenant-alpha", KeyPurpose.Dataset, true, " ")]
    public async Task ResolveForWriteAsync_RejectsInvalidDescriptorAndDisposesLease(
        string returnedScope,
        KeyPurpose returnedPurpose,
        bool isCurrent,
        string version)
    {
        var provider = new CapturingProvider(_ =>
            new ResolvedKeyMaterial(Desc(returnedScope, returnedPurpose, version, isCurrent), KeyBytes(9)));
        var authority = new HostDerivedDatasetKeyAuthority(provider, "tenant-alpha");

        await Assert.ThrowsAsync<InvalidOperationException>(() => authority.ResolveForWriteAsync().AsTask());

        var lease = Assert.Single(provider.Leases);
        Assert.Throws<ObjectDisposedException>(() => _ = lease.Bytes);
    }

    [Fact]
    public async Task ResolveForReadAsync_ResolvesCurrentAndApprovedHistoricalVersions()
    {
        var provider = new CapturingProvider(req => req.Version?.ToLowerInvariant() switch
        {
            "v2" => new ResolvedKeyMaterial(Desc(version: "v2", isCurrent: true), KeyBytes(2)),
            "v1" => new ResolvedKeyMaterial(Desc(version: "v1", isCurrent: false), KeyBytes(1)),
            _ => throw new KeyNotFoundException()
        });
        var authority = new HostDerivedDatasetKeyAuthority(
            provider,
            "tenant-alpha",
            new DatasetKeyAuthorityOptions(ApprovedHistoricalVersions: ["v1"]));

        using (var current = await authority.ResolveForReadAsync("v2"))
        {
            Assert.Equal("v2", current.Descriptor.Version);
            Assert.Equal(KeyBytes(2), current.Bytes.ToArray());
        }

        using (var historical = await authority.ResolveForReadAsync(" V1 "))
        {
            Assert.Equal("v1", historical.Descriptor.Version);
            Assert.Equal(KeyBytes(1), historical.Bytes.ToArray());
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task ResolveForReadAsync_RejectsUnstampedVersion(string? version)
    {
        var provider = new CapturingProvider(_ => new ResolvedKeyMaterial(Desc(), KeyBytes(1)));
        var authority = new HostDerivedDatasetKeyAuthority(provider, "tenant-alpha");

        await Assert.ThrowsAsync<ArgumentException>(() => authority.ResolveForReadAsync(version!).AsTask());
        Assert.Empty(provider.Requests);
    }

    [Fact]
    public async Task ResolveForReadAsync_RejectsUnapprovedHistoricalVersionAndDisposesLease()
    {
        var provider = new CapturingProvider(_ =>
            new ResolvedKeyMaterial(Desc(version: "v0", isCurrent: false), KeyBytes(5)));
        var authority = new HostDerivedDatasetKeyAuthority(
            provider,
            "tenant-alpha",
            new DatasetKeyAuthorityOptions(ApprovedHistoricalVersions: ["v1"]));

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => authority.ResolveForReadAsync("v0").AsTask());

        var lease = Assert.Single(provider.Leases);
        Assert.Throws<ObjectDisposedException>(() => _ = lease.Bytes);
    }

    [Theory]
    [InlineData("tenant-beta", KeyPurpose.Dataset, "v1")]
    [InlineData("tenant-alpha", KeyPurpose.Checkpoint, "v1")]
    [InlineData("tenant-alpha", KeyPurpose.Dataset, "v99")]
    public async Task ResolveForReadAsync_RejectsMismatchedDescriptorAndDisposesLease(
        string returnedScope,
        KeyPurpose returnedPurpose,
        string returnedVersion)
    {
        var provider = new CapturingProvider(_ =>
            new ResolvedKeyMaterial(Desc(returnedScope, returnedPurpose, returnedVersion, isCurrent: true), KeyBytes(4)));
        var authority = new HostDerivedDatasetKeyAuthority(provider, "tenant-alpha");

        await Assert.ThrowsAsync<InvalidOperationException>(() => authority.ResolveForReadAsync("v1").AsTask());

        var lease = Assert.Single(provider.Leases);
        Assert.Throws<ObjectDisposedException>(() => _ = lease.Bytes);
    }

    [Fact]
    public async Task UseWriteKeyAsync_And_UseReadKeyAsync_DisposeLeaseOnReturnAndException()
    {
        var provider = new CapturingProvider(req =>
            new ResolvedKeyMaterial(Desc(version: req.Version ?? "v2", isCurrent: true), KeyBytes(3)));
        var authority = new HostDerivedDatasetKeyAuthority(provider, "tenant-alpha");

        var version = await authority.UseWriteKeyAsync((lease, _) => ValueTask.FromResult(lease.Descriptor.Version));
        Assert.Equal("v2", version);
        Assert.Throws<ObjectDisposedException>(() => _ = provider.Leases[0].Bytes);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            authority.UseReadKeyAsync<int>("v2", (_, _) => throw new InvalidOperationException("boom")).AsTask());
        Assert.Throws<ObjectDisposedException>(() => _ = provider.Leases[1].Bytes);
    }

    [Fact]
    public void DescribeRequirement_ExportsLogicalMetadataOnlyAndValidatesScopeAndPurpose()
    {
        var keyBytes = KeyBytes(42);
        var keyBase64 = Convert.ToBase64String(keyBytes);
        var provider = new CapturingProvider(_ => new ResolvedKeyMaterial(Desc(), keyBytes));
        var authority = new HostDerivedDatasetKeyAuthority(provider, "tenant-alpha");

        var requirement = authority.DescribeRequirement(Desc(provider: "kms", keyId: "ds-main", version: "v3"));
        var json = JsonSerializer.Serialize(requirement);

        Assert.Equal("kms", requirement.Provider);
        Assert.Equal("ds-main", requirement.KeyId);
        Assert.Equal("v3", requirement.Version);
        Assert.Equal(KeyPurpose.Dataset, requirement.Purpose);
        Assert.DoesNotContain(keyBase64, json, StringComparison.Ordinal);

        Assert.Throws<InvalidOperationException>(() =>
            authority.DescribeRequirement(Desc(scope: "tenant-beta")));
        Assert.Throws<InvalidOperationException>(() =>
            authority.DescribeRequirement(Desc(purpose: KeyPurpose.Artifact)));
    }
}
