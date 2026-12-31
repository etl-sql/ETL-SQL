using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Multitenancy;
using ETL_SQL.Orchestrator.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace ETL_SQL.Tests.Orchestration;

/// <summary>Who owns a published bundle, as the store records it (#770).</summary>
public sealed class BundleOwnershipStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"etlsql_bundle_owner_{Guid.NewGuid():N}");
    private readonly string _db;
    private readonly SQLiteJobHistoryStore _store;

    public BundleOwnershipStoreTests()
    {
        Directory.CreateDirectory(_dir);
        _db = Path.Combine(_dir, "orch.db");
        _store = new SQLiteJobHistoryStore(_db);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public async Task FirstVersion_RecordsItsOwner_AndLaterVersionsKeepIt()
    {
        await _store.PublishBundleAsync(Bundle("nightly", "h1"), BundlePublishAuthority.New("group:7"));
        var first = await OwnershipAsync(null, "nightly");

        await _store.PublishBundleAsync(Bundle("NIGHTLY", "h2"), new BundlePublishAuthority(first!.ObjectId, "user:9"));

        Assert.Equal("group:7", first.Owner);
        Assert.Equal(OrchestratorObjectKind.Bundle, first.ObjectKind);
        Assert.Equal(first, await OwnershipAsync(null, "Nightly"));
    }

    [Fact]
    public async Task PublishWithoutAnOwner_LeavesTheBundleUnowned()
    {
        await _store.PublishBundleAsync(Bundle("nightly", "h1"), BundlePublishAuthority.Unchecked);

        Assert.Null((await OwnershipAsync(null, "nightly"))!.Owner);
        var unowned = Assert.Single(await _store.GetUnownedObjectsAsync(null));
        Assert.Equal((OrchestratorObjectKind.Bundle, "nightly"), (unowned.ObjectKind, unowned.Name));
    }

    [Theory]
    [InlineData("h1")]
    [InlineData("h2")]
    public async Task SecondFirstPublisher_IsRefused(string hash)
    {
        await _store.PublishBundleAsync(Bundle("nightly", "h1"), BundlePublishAuthority.New("user:1"));

        await Assert.ThrowsAsync<BundleOwnershipChangedException>(() =>
            _store.PublishBundleAsync(Bundle("Nightly", hash), BundlePublishAuthority.New("user:2")));

        Assert.Equal("user:1", (await OwnershipAsync(null, "nightly"))!.Owner);
        Assert.Single(await _store.GetVersionsAsync("nightly"));
    }

    [Fact]
    public async Task ManyFirstPublishersAtOnce_OnlyOneWins()
    {
        await _store.InitializeAsync();
        var results = await Task.WhenAll(Enumerable.Range(1, 8).Select(i => Task.Run(async () =>
        {
            try
            {
                await _store.PublishBundleAsync(Bundle("nightly", $"h{i}"), BundlePublishAuthority.New($"user:{i}"));
                return $"user:{i}";
            }
            catch (BundleOwnershipChangedException)
            {
                return null;
            }
        })));

        Assert.Equal(Assert.Single(results, r => r is not null), (await OwnershipAsync(null, "nightly"))!.Owner);
        Assert.Single(await _store.GetVersionsAsync("nightly"));
    }

    [Fact]
    public async Task SameNameInTwoTenants_HasTwoOwners()
    {
        ITenantBundleStore tenants = _store;
        await tenants.PublishBundleAsync(Tenant("tenant-a"), Bundle("nightly", "a"), BundlePublishAuthority.New("user:1"));
        await tenants.PublishBundleAsync(Tenant("tenant-b"), Bundle("nightly", "b"), BundlePublishAuthority.New("group:2"));

        var a = await OwnershipAsync("tenant-a", "nightly");
        var b = await OwnershipAsync("tenant-b", "nightly");
        Assert.Equal(("user:1", "tenant-a"), (a!.Owner, a.TenantId));
        Assert.Equal(("group:2", "tenant-b"), (b!.Owner, b.TenantId));
        Assert.NotEqual(a.ObjectId, b.ObjectId);
        Assert.Null(await OwnershipAsync(null, "nightly"));
    }

    [Fact]
    public async Task BundleWithoutAnOwnerRecord_IsUnowned_AndNobodyCanClaimItByPublishing()
    {
        // A database from an earlier version, or a server that still runs one and shares this database.
        await _store.InitializeAsync();
        await ExecuteAsync("""
            INSERT INTO bundle_versions (tenant_id, bundle_name, version, entry_path, content_hash, published_at)
            VALUES ('', 'old', 1, 'main.etlsql', 'h', '2026-10-01T00:00:00Z');
            """);

        await Assert.ThrowsAsync<BundleOwnershipChangedException>(() =>
            _store.PublishBundleAsync(Bundle("old", "h2"), BundlePublishAuthority.New("user:2")));

        var old = await OwnershipAsync(null, "old");
        Assert.NotNull(old);
        Assert.Null(old.Owner);
        Assert.Equal(old.ObjectId, await _store.ResolveObjectIdAsync(null, OrchestratorObjectKind.Bundle, "OLD"));
    }

    [Fact]
    public async Task DatabaseFromAnEarlierVersion_GetsTheOwnerRecords()
    {
        await _store.PublishBundleAsync(Bundle("nightly", "h1"), BundlePublishAuthority.Unchecked);
        await ExecuteAsync("DROP TABLE bundles;");

        var upgraded = new SQLiteJobHistoryStore(_db);
        await upgraded.InitializeAsync();

        Assert.Equal("nightly", Assert.Single(await upgraded.GetUnownedObjectsAsync(null)).Name);
    }

    [Fact]
    public async Task GroupCanOwnABundle_ButNothingElse()
    {
        await _store.PublishBundleAsync(Bundle("nightly", "h1"), BundlePublishAuthority.Unchecked);
        var id = (await OwnershipAsync(null, "nightly"))!.ObjectId;

        Assert.True(await _store.SetObjectOwnerAsync(id, OrchestratorObjectKind.Bundle, "group:7"));

        Assert.Equal("group:7", (await OwnershipAsync(null, "nightly"))!.Owner);
        foreach (var kind in Enum.GetValues<OrchestratorObjectKind>().Where(k => k != OrchestratorObjectKind.Bundle))
            await Assert.ThrowsAsync<ArgumentException>(() => _store.SetObjectOwnerAsync("x", kind, "group:7"));
    }

    [Fact]
    public async Task MovingABundleToATenant_KeepsItsOwnerAndGrants()
    {
        await _store.PublishBundleAsync(Bundle("nightly", "h1"), BundlePublishAuthority.New("group:7"));
        var before = await OwnershipAsync(null, "nightly");
        await _store.SaveObjectGrantAsync(new OrchestratorObjectGrant(before!.ObjectId, OrchestratorObjectKind.Bundle,
            OrchestratorPrincipalKind.User, "3", OrchestratorObjectPermission.Manage, "user:1"));

        await _store.ReassignDefaultBundlesAsync(Tenant("tenant-a"), includeUnbound: true);

        Assert.Equal(before with { TenantId = "tenant-a" }, await OwnershipAsync("tenant-a", "nightly"));
        Assert.Null(await OwnershipAsync(null, "nightly"));
        Assert.Single(await _store.GetObjectGrantsAsync(before.ObjectId));
    }

    [Fact]
    public async Task MovingVersionsIntoABundleOfTheTenant_KeepsTheTenantsOwner()
    {
        ITenantBundleStore tenants = _store;
        await _store.PublishBundleAsync(Bundle("nightly", "h1"), BundlePublishAuthority.New("user:1"));
        var source = await OwnershipAsync(null, "nightly");
        await _store.SaveObjectGrantAsync(new OrchestratorObjectGrant(source!.ObjectId, OrchestratorObjectKind.Bundle,
            OrchestratorPrincipalKind.User, "3", OrchestratorObjectPermission.Manage, "user:1"));
        await tenants.PublishBundleAsync(Tenant("tenant-a"), Bundle("nightly", "a1"), BundlePublishAuthority.New("user:2"));
        await ExecuteAsync("""
            PRAGMA foreign_keys = OFF;
            UPDATE bundle_files SET version = 2 WHERE tenant_id = 'tenant-a';
            UPDATE bundle_versions SET version = 2 WHERE tenant_id = 'tenant-a';
            """);

        await _store.ReassignDefaultBundlesAsync(Tenant("tenant-a"), includeUnbound: true);

        Assert.Equal("user:2", (await OwnershipAsync("tenant-a", "nightly"))!.Owner);
        Assert.Null(await OwnershipAsync(null, "nightly"));
        Assert.Empty(await _store.GetObjectGrantsAsync(source.ObjectId));
    }

    private Task<OrchestratorObjectOwnership?> OwnershipAsync(string? tenant, string name) =>
        _store.GetObjectOwnershipAsync(tenant, OrchestratorObjectKind.Bundle, name);

    private static TenantContext Tenant(string id) => TenantContext.FromVerifiedCredential(id);

    private static BundlePublishRequest Bundle(string name, string hash) => new(
        name, "main.etlsql",
        [new BundlePublishFile("main.etlsql", "SELECT 1;", hash, 9, "application/etlsql")],
        [], hash, "MACHINE", null, "tester", null);

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={_db}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }
}
