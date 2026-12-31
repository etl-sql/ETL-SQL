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

/// <summary>What publishing took out of a script, as the store keeps it for each version (#770).</summary>
public sealed class BundleValueStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"etlsql_bundle_values_{Guid.NewGuid():N}");
    private readonly string _db;
    private readonly SQLiteJobHistoryStore _store;

    public BundleValueStoreTests()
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
    public async Task EachVersionKeepsItsOwnValues_AndSharesUnchangedOnes()
    {
        await PublishAsync(null, "nightly", 1, new BundlePublishValue("dw", "one"), new BundlePublishValue("mail", "same"));
        var first = await ValuesAsync(null, "nightly", 1);
        await PublishAsync(null, "NIGHTLY", 2, new BundlePublishValue("dw", "two"),
            new BundlePublishValue("mail", "read before", first.Single(v => v.Name == "mail").Id));

        var second = await ValuesAsync(null, "Nightly", 2);

        Assert.Equal([("dw", "one"), ("mail", "same")], first.Select(v => (v.Name, v.Content)));
        // The stored value counts, because an administrator may have changed it since it was read.
        Assert.Equal([("dw", "two"), ("mail", "same")], second.Select(v => (v.Name, v.Content)));
        Assert.Equal(first[1].Id, second[1].Id);
        Assert.Equal(first, await ValuesAsync(null, "nightly", 1));
        Assert.Empty(await ValuesAsync(null, "nightly", 3));
    }

    [Fact]
    public async Task AValueThatIsNotThisBundles_IsNeverShared()
    {
        await PublishAsync(null, "finance", 1, new BundlePublishValue("dw", "finance only"));
        var other = Assert.Single(await ValuesAsync(null, "finance", 1));

        await PublishAsync(null, "mine", 1, new BundlePublishValue("dw", "mine", other.Id));
        await PublishAsync("tenant-a", "finance", 1, new BundlePublishValue("dw", "tenant a", other.Id));

        Assert.Equal("mine", Assert.Single(await ValuesAsync(null, "mine", 1)).Content);
        Assert.Equal("tenant a", Assert.Single(await ValuesAsync("tenant-a", "finance", 1)).Content);
        Assert.Empty(await ValuesAsync("tenant-b", "finance", 1));
    }

    [Fact]
    public async Task ValuesGoWithTheLastVersionThatUsesThem()
    {
        await PublishAsync(null, "nightly", 1, new BundlePublishValue("old", "old"), new BundlePublishValue("dw", "kept"));
        var kept = (await ValuesAsync(null, "nightly", 1)).Single(v => v.Name == "dw");
        await PublishAsync(null, "other", 1, new BundlePublishValue("dw", "other"));
        for (var version = 2; version <= 6; version++)
            await PublishAsync(null, "nightly", version, new BundlePublishValue("dw", "kept", kept.Id));

        Assert.Empty(await ValuesAsync(null, "nightly", 1));
        Assert.Equal(kept, Assert.Single(await ValuesAsync(null, "nightly", 6)));
        Assert.Equal(["kept", "other"], (await StoredAsync()).Order());
    }

    [Fact]
    public async Task ValuesMoveWithTheBundleToATenant()
    {
        await PublishAsync(null, "nightly", 1, new BundlePublishValue("dw", "one"));
        var before = await ValuesAsync(null, "nightly", 1);

        await _store.ReassignDefaultBundlesAsync(TenantContext.FromVerifiedCredential("tenant-a"), includeUnbound: true);

        Assert.Single(before);
        Assert.Equal(before, await ValuesAsync("tenant-a", "nightly", 1));
        Assert.Empty(await ValuesAsync(null, "nightly", 1));
    }

    private Task<System.Collections.Generic.IReadOnlyList<BundleValue>> ValuesAsync(string? tenant, string bundle, int version) =>
        _store.GetBundleValuesAsync(tenant, bundle, version);

    private async Task PublishAsync(string? tenant, string bundle, int version, params BundlePublishValue[] values)
    {
        var request = new BundlePublishRequest(bundle, "main.etlsql",
            [new BundlePublishFile("main.etlsql", "SELECT 1;", "h", 9, "application/etlsql")],
            [], $"hash-{version}", "MACHINE", null, "tester", null)
        { Values = values };
        var published = tenant is null
            ? await _store.PublishBundleAsync(request, BundlePublishAuthority.Unchecked)
            : await ((ITenantBundleStore)_store).PublishBundleAsync(
                TenantContext.FromVerifiedCredential(tenant), request, BundlePublishAuthority.Unchecked);
        Assert.Equal(version, published.Version);
    }

    private async Task<string[]> StoredAsync()
    {
        await using var connection = new SqliteConnection($"Data Source={_db}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT group_concat(content, '|') FROM bundle_values;";
        return ((string)(await command.ExecuteScalarAsync())!).Split('|');
    }
}
