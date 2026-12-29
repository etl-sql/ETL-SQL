using System.Security.Cryptography;
using ETL_SQL.App.Portability;
using ETL_SQL.Core.Portability;
using ETL_SQL.Orchestrator.Storage;
using Microsoft.Data.Sqlite;

namespace ETL_SQL.Tests.Portability;

/// <summary>
/// SA33: the target's own record of applied bundles decides whether a delta is in order. Each case
/// imports real bundles through <see cref="TenantBundleImporter"/> into a real SQLite record.
/// </summary>
public sealed class TenantImportLineageTests : IDisposable
{
    private const string Target = "tenant-target";
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"tenant-lineage-{Guid.NewGuid():N}");
    private readonly SQLiteJobHistoryStore _store;
    private int _bundles;

    public TenantImportLineageTests()
    {
        Directory.CreateDirectory(_root);
        _store = new SQLiteJobHistoryStore(Path.Combine(_root, "orchestrator.db"));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private sealed class FakePortal : IPortalConfigurationTarget
    {
        public int Applies { get; private set; }
        public Exception? FailWith { get; set; }

        public Task<IReadOnlyList<PortalPlanEntry>> PlanAsync(
            string script, IReadOnlyDictionary<string, string> bindings, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<PortalPlanEntry>>([]);

        public Task ApplyAsync(string script, IReadOnlyDictionary<string, string> bindings, CancellationToken ct)
        {
            if (FailWith is not null) throw FailWith;
            Applies++;
            return Task.CompletedTask;
        }
    }

    private static TenantExportConsistencyPoint Point(string revision, string tenant = "tenant-acme", bool fenced = false) =>
        TenantExportConsistencyCoordinator.Declare(tenant, [new("portal", revision)], [], fenced ? 1 : 0, fenced,
            DateTimeOffset.Parse("2026-12-01T00:00:00Z"));

    private async Task<string> BundleAsync(TenantBundleExportMode mode, TenantExportConsistencyPoint point,
        string? baseDigest = null, string tenant = "tenant-acme")
    {
        var payload = new TenantBundlePayload("catalog:portal-configuration", "catalog",
            "application/x-etlsql", "catalog/portal-configuration.etlsql", "CREATE FOLDER 'Sales';");
        var hash = Convert.ToHexString(SHA256.HashData(payload.Content)).ToLowerInvariant();
        var dir = Path.Combine(_root, $"bundle-{++_bundles}");
        await TenantBundleWriter.WriteAsync(dir, new TenantBundleRequest(
            $"bundle-{_bundles}", DateTimeOffset.Parse("2026-12-01T00:00:00Z"), "0.24.0", "Enterprise", tenant,
            mode, point.Digest, [payload], [], [],
            DeclaredConsistencyPoint: point,
            Inventory: [new("catalog:portal-configuration", "catalog", TenantInventoryDisposition.Included,
                payload.Content.Length, hash, "user:owner", [], null, null, tenant)],
            BaseConsistencyPointDigest: baseDigest));
        return dir;
    }

    private Task<TenantImportResult> ImportAsync(string bundle, FakePortal portal, string? operatorBase = null) =>
        TenantBundleImporter.ImportAsync(bundle,
            new TenantImportOptions(new Dictionary<string, string>(), RequireSignature: false, ExpectedBaseConsistencyPointDigest: operatorBase),
            portal, orchestrator: null, CancellationToken.None, new TenantImportLineageTarget(_store, Target));

    [Fact]
    public async Task ABaseThenDeltasInOrderApplyAndAreRecorded()
    {
        var portal = new FakePortal();
        var p0 = Point("r0"); var p1 = Point("r1"); var p2 = Point("r2", fenced: true);

        Assert.True((await ImportAsync(await BundleAsync(TenantBundleExportMode.FullEligibleTenantExport, p0), portal)).Applied);
        Assert.True((await ImportAsync(await BundleAsync(TenantBundleExportMode.IncrementalDelta, p1, p0.Digest), portal)).Applied);
        Assert.True((await ImportAsync(await BundleAsync(TenantBundleExportMode.FinalCutoverDelta, p2, p1.Digest), portal)).Applied);

        var head = await _store.ReadHeadAsync(Target);
        Assert.Equal((3L, p2.Digest, true, TenantAppliedPointState.Applied),
            (head!.Sequence, head.ConsistencyDigest, head.IsFinal, head.State));
        Assert.Equal(3, portal.Applies);
    }

    [Fact]
    public async Task ReplayedOutOfOrderAndMixedSourceDeltasAreRefusedBeforeMutation()
    {
        var portal = new FakePortal();
        var p0 = Point("r0"); var p1 = Point("r1"); var p2 = Point("r2");
        await ImportAsync(await BundleAsync(TenantBundleExportMode.FullEligibleTenantExport, p0), portal);
        var delta1 = await BundleAsync(TenantBundleExportMode.IncrementalDelta, p1, p0.Digest);
        await ImportAsync(delta1, portal);
        var applied = portal.Applies;

        var replay = await ImportAsync(delta1, portal);
        Assert.Contains("replayed", replay.RefusalReason!, StringComparison.Ordinal);

        // Skips delta 2: its base is the head's base, not the head.
        var outOfOrder = await ImportAsync(await BundleAsync(TenantBundleExportMode.IncrementalDelta, p2, p0.Digest), portal);
        Assert.Contains("out-of-order", outOfOrder.RefusalReason!, StringComparison.Ordinal);

        var other = Point("r2", tenant: "tenant-other");
        var mixed = await ImportAsync(
            await BundleAsync(TenantBundleExportMode.IncrementalDelta, other, p1.Digest, tenant: "tenant-other"), portal);
        Assert.Contains("mixed-source", mixed.RefusalReason!, StringComparison.Ordinal);

        Assert.All([replay, outOfOrder, mixed], r => Assert.False(r.Applied));
        Assert.Equal(applied, portal.Applies);
        Assert.Equal(2L, (await _store.ReadHeadAsync(Target))!.Sequence);
    }

    [Fact]
    public async Task ADeltaWithNoAppliedBaseIsRefused()
    {
        var portal = new FakePortal();
        var result = await ImportAsync(
            await BundleAsync(TenantBundleExportMode.IncrementalDelta, Point("r1"), Point("r0").Digest), portal);

        Assert.False(result.Applied);
        Assert.Contains("no applied base", result.RefusalReason!, StringComparison.Ordinal);
        Assert.Equal(0, portal.Applies);
    }

    [Fact]
    public async Task NothingImportsAfterTheFinalCutoverDelta()
    {
        var portal = new FakePortal();
        var p0 = Point("r0"); var p1 = Point("r1", fenced: true);
        await ImportAsync(await BundleAsync(TenantBundleExportMode.FullEligibleTenantExport, p0), portal);
        await ImportAsync(await BundleAsync(TenantBundleExportMode.FinalCutoverDelta, p1, p0.Digest), portal);

        var afterDelta = await ImportAsync(await BundleAsync(TenantBundleExportMode.IncrementalDelta, Point("r2"), p1.Digest), portal);
        var afterFull = await ImportAsync(await BundleAsync(TenantBundleExportMode.FullEligibleTenantExport, Point("r3")), portal);

        Assert.All([afterDelta, afterFull], r => Assert.Contains("post-final", r.RefusalReason!, StringComparison.Ordinal));
        Assert.Equal(2, portal.Applies);
    }

    [Fact]
    public async Task AnOperatorBaseThatDisagreesWithTheRecordIsRefused()
    {
        var portal = new FakePortal();
        var p0 = Point("r0");
        await ImportAsync(await BundleAsync(TenantBundleExportMode.FullEligibleTenantExport, p0), portal);

        var result = await ImportAsync(
            await BundleAsync(TenantBundleExportMode.IncrementalDelta, Point("r1"), p0.Digest), portal, operatorBase: "stale");

        Assert.False(result.Applied);
        Assert.Contains("--base-consistency-point", result.RefusalReason!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFailedApplyKeepsItsClaimSoOnlyTheSameBundleCanContinue()
    {
        var portal = new FakePortal();
        var p0 = Point("r0"); var p1 = Point("r1");
        await ImportAsync(await BundleAsync(TenantBundleExportMode.FullEligibleTenantExport, p0), portal);
        var delta = await BundleAsync(TenantBundleExportMode.IncrementalDelta, p1, p0.Digest);

        portal.FailWith = new InvalidOperationException("portal unavailable");
        await Assert.ThrowsAsync<InvalidOperationException>(() => ImportAsync(delta, portal));
        Assert.Equal(TenantAppliedPointState.Applying, (await _store.ReadHeadAsync(Target))!.State);
        portal.FailWith = null;

        // A different delta from the same base must not land on a partly changed tenant.
        var rival = await ImportAsync(
            await BundleAsync(TenantBundleExportMode.IncrementalDelta, Point("r1b"), p0.Digest), portal);
        Assert.Contains("did not finish", rival.RefusalReason!, StringComparison.Ordinal);

        Assert.True((await ImportAsync(delta, portal)).Applied);
        var head = (await _store.ReadHeadAsync(Target))!;
        Assert.Equal((2L, TenantAppliedPointState.Applied), (head.Sequence, head.State));
    }

    [Fact]
    public async Task AResumeMustMatchTheClaimsModeBaseAndSource()
    {
        var portal = new FakePortal();
        var p0 = Point("r0"); var p1 = Point("r1");
        await ImportAsync(await BundleAsync(TenantBundleExportMode.FullEligibleTenantExport, p0), portal);
        // A claim left with a different base than the bundle now presenting the same id and point.
        Assert.True(await _store.TryReserveAsync(new TenantAppliedPoint(Target, 2, "bundle-2", "tenant-acme",
            TenantBundleExportMode.IncrementalDelta, "some-other-base", p1.Digest, false,
            TenantAppliedPointState.Applying, DateTimeOffset.UtcNow)));

        var result = await ImportAsync(await BundleAsync(TenantBundleExportMode.IncrementalDelta, p1, p0.Digest), portal);

        Assert.False(result.Applied);
        Assert.Contains("did not finish", result.RefusalReason!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnInterruptedImportBlocksOtherBundlesUntilItIsRerun()
    {
        var portal = new FakePortal();
        var p0 = Point("r0"); var p1 = Point("r1");
        await ImportAsync(await BundleAsync(TenantBundleExportMode.FullEligibleTenantExport, p0), portal);
        var delta1 = await BundleAsync(TenantBundleExportMode.IncrementalDelta, p1, p0.Digest);
        // A process that died mid-apply leaves its claim behind.
        Assert.True(await _store.TryReserveAsync(new TenantAppliedPoint(Target, 2, "bundle-2", "tenant-acme",
            TenantBundleExportMode.IncrementalDelta, p0.Digest, p1.Digest, false,
            TenantAppliedPointState.Applying, DateTimeOffset.UtcNow)));

        var other = await ImportAsync(await BundleAsync(TenantBundleExportMode.IncrementalDelta, Point("r2"), p1.Digest), portal);
        Assert.Contains("did not finish", other.RefusalReason!, StringComparison.Ordinal);

        Assert.True((await ImportAsync(delta1, portal)).Applied);
        Assert.Equal(TenantAppliedPointState.Applied, (await _store.ReadHeadAsync(Target))!.State);
    }

    [Fact]
    public async Task TwoImportsCannotClaimTheSameSlot()
    {
        var claim = new TenantAppliedPoint(Target, 1, "bundle-a", "tenant-acme",
            TenantBundleExportMode.FullEligibleTenantExport, null, "digest-a", false,
            TenantAppliedPointState.Applying, DateTimeOffset.UtcNow);

        Assert.True(await _store.TryReserveAsync(claim));
        Assert.False(await _store.TryReserveAsync(claim with { BundleId = "bundle-b", ConsistencyDigest = "digest-b" }));
        Assert.False(await _store.TryReserveAsync(claim with { Sequence = 2 }));
    }

    [Fact]
    public async Task TenantsHaveSeparateRecords()
    {
        var portal = new FakePortal();
        var p0 = Point("r0");
        await ImportAsync(await BundleAsync(TenantBundleExportMode.FullEligibleTenantExport, p0), portal);

        Assert.Null(await _store.ReadHeadAsync("tenant-elsewhere"));
        Assert.False(await _store.ContainsAsync("tenant-elsewhere", p0.Digest));
    }
}
