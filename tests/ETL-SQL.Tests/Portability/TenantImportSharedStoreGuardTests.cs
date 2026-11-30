using ETL_SQL.App.Portability;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Portability;
using ETL_SQL.Orchestrator.Storage;

namespace ETL_SQL.Tests.Portability;

/// <summary>
/// TEMPORARY — delete with SA32, together with <c>OrchestratorPackageTarget.CheckTargetAsync</c> and
/// <c>SharedStoreRefusalAsync</c>. Until Orchestrator import takes a target tenant, tenant import must
/// refuse a package spanning tenants or a target store that already holds another tenant, and must
/// refuse before the Portal half is applied (sa06-shared-lifecycle-transitions.md §1, §6).
/// </summary>
public sealed class TenantImportSharedStoreGuardTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"tenant-guard-{Guid.NewGuid():N}");
    private readonly string _storePath = Path.Combine(Path.GetTempPath(), $"tenant-guard-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        if (File.Exists(_storePath)) File.Delete(_storePath);
    }

    private static JobDefinition Job(string name, string? tenantId) =>
        new(name, "PRINT 'x';", 1, "HOUR", null, null, null, TenantId: tenantId);

    private static OrchestratorPromotionPackageService.Package PackageWith(params JobDefinition[] jobs) =>
        new("etl-sql.orchestrator-promotion/v1", DateTimeOffset.UtcNow,
            jobs, [], [], [], [], [], [], [], []);

    private async Task<SQLiteJobHistoryStore> StoreHoldingAsync(params JobDefinition[] jobs)
    {
        var store = new SQLiteJobHistoryStore(_storePath);
        await store.InitializeAsync();
        foreach (var job in jobs) await store.SaveJobAsync(job);
        return store;
    }

    [Fact]
    public async Task APackageForAnotherTenantIsRefusedWhenTheStoreAlreadyHoldsATenant()
    {
        var store = await StoreHoldingAsync(Job("a-load", "tenant-a"));

        var refusal = await OrchestratorPackageTarget.SharedStoreRefusalAsync(
            PackageWith(Job("b-load", "tenant-b")), store, store);

        Assert.NotNull(refusal);
        Assert.Contains("SA32", refusal, StringComparison.Ordinal);
        Assert.DoesNotContain("tenant-a", refusal, StringComparison.Ordinal); // never names another tenant
    }

    [Fact]
    public async Task APackageSpanningTwoTenantsIsRefused()
    {
        var store = await StoreHoldingAsync();

        var refusal = await OrchestratorPackageTarget.SharedStoreRefusalAsync(
            PackageWith(Job("a-load", "tenant-a"), Job("b-load", "tenant-b")), store, store);

        Assert.NotNull(refusal);
        Assert.Contains("2 tenants", refusal, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)] // empty target store
    [InlineData(true)]  // the store holds only the package's own tenant (a re-import)
    public async Task ASingleTenantPackageProceedsIntoAStoreHoldingNoOtherTenant(bool sameTenantAlreadyPresent)
    {
        var store = sameTenantAlreadyPresent
            ? await StoreHoldingAsync(Job("a-load", "tenant-a"))
            : await StoreHoldingAsync();

        Assert.Null(await OrchestratorPackageTarget.SharedStoreRefusalAsync(
            PackageWith(Job("a-load", "tenant-a")), store, store));
    }

    [Fact]
    public async Task APackageWithNoOrchestratorObjectsProceedsWhateverTheStoreHolds()
    {
        var store = await StoreHoldingAsync(Job("a-load", "tenant-a"), Job("b-load", "tenant-b"));

        Assert.Null(await OrchestratorPackageTarget.SharedStoreRefusalAsync(PackageWith(), store, store));
    }

    [Fact]
    public async Task APackageCarryingOnlyAnotherTenantsRunsIsRefused()
    {
        // No jobs, schedules or notifications, but import still writes runs under their own tenant.
        var store = await StoreHoldingAsync(Job("a-load", "tenant-a"));
        var started = new DateTime(2026, 11, 1, 2, 0, 0, DateTimeKind.Utc);
        var package = PackageWith() with
        {
            QualityHistory = [new JobHistoryEntry(7, "b-load", started, started.AddMinutes(1), "SUCCESS", null,
                TenantId: "tenant-b")]
        };

        Assert.NotNull(await OrchestratorPackageTarget.SharedStoreRefusalAsync(package, store, store));
    }

    [Fact]
    public async Task AnUntenantedPackageWithPortalHostLineageProceedsIntoAnUntenantedStore()
    {
        // Solo/Enterprise rows have a null tenant, and their lineage sits in the "portal-host"
        // partition. Both mean "no tenant", so this ordinary single-tenant import is not refused.
        var store = await StoreHoldingAsync(Job("existing", null));
        var package = PackageWith(Job("load", null)) with
        {
            LineageAndTags = [new LineageHistoryEntry(1, DateTime.UtcNow, "load", null, "warehouse.t", null,
                [], "INSERT", new Dictionary<string, string>(), null, 0)]
        };

        Assert.Null(await OrchestratorPackageTarget.SharedStoreRefusalAsync(package, store, store));
    }

    [Fact]
    public async Task APortalHostJobIsARealTenantOutsideLineage()
    {
        // "portal-host" means untenanted only for lineage rows. A job under it is a tenant like any
        // other, so it cannot slip into a store that holds a different tenant.
        var store = await StoreHoldingAsync(Job("a-load", "tenant-a"));

        Assert.NotNull(await OrchestratorPackageTarget.SharedStoreRefusalAsync(
            PackageWith(Job("host-load", "portal-host")), store, store));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheImporterRefusesBeforeApplyingAnything_IncludingOnADryRun(bool dryRun)
    {
        var store = await StoreHoldingAsync(Job("a-load", "tenant-a"));
        await TenantBundleWriter.WriteAsync(_root, new TenantBundleRequest(
            "bundle-1", DateTimeOffset.Parse("2026-11-29T09:00:00Z"), "0.24.0", "Enterprise", "tenant-b",
            TenantBundleExportMode.ConfigurationAndArtifacts, "consistency-1",
            [
                new TenantBundlePayload("catalog:portal-configuration", "catalog", "application/x-etlsql",
                    "catalog/portal-configuration.etlsql", "CREATE FOLDER 'Sales';"),
                new TenantBundlePayload("catalog:orchestrator-promotion", "catalog", "application/json",
                    "catalog/orchestrator-promotion.json",
                    System.Text.Json.JsonSerializer.Serialize(PackageWith(Job("b-load", "tenant-b"))))
            ],
            [], []));
        var portal = new RecordingPortal();

        var result = await TenantBundleImporter.ImportAsync(_root,
            new TenantImportOptions(new Dictionary<string, string>(), DryRun: dryRun),
            portal, new OrchestratorPackageTarget(store, store, store));

        Assert.Equal(TenantPortabilityExitCode.BundleInvalid, result.ExitCode);
        Assert.False(result.Applied);
        Assert.False(portal.Applied);
        Assert.Contains("SA32", result.RefusalReason!, StringComparison.Ordinal);
        var job = Assert.Single(await store.GetAllJobsAsync());
        Assert.Equal("tenant-a", job.TenantId);
    }

    private sealed class RecordingPortal : IPortalConfigurationTarget
    {
        public bool Applied { get; private set; }

        public Task<IReadOnlyList<PortalPlanEntry>> PlanAsync(
            string script, IReadOnlyDictionary<string, string> bindings, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<PortalPlanEntry>>([new PortalPlanEntry("Folder", "Sales", "Create")]);

        public Task ApplyAsync(string script, IReadOnlyDictionary<string, string> bindings, CancellationToken ct)
        {
            Applied = true;
            return Task.CompletedTask;
        }
    }
}
