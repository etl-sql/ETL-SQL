using ETL_SQL.App.Portability;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Multitenancy;
using ETL_SQL.Core.Portability;
using ETL_SQL.Core.Quality;
using ETL_SQL.Orchestrator.Storage;
using Target = ETL_SQL.Orchestrator.Storage.OrchestratorPromotionPackageService.ImportTarget;

namespace ETL_SQL.Tests.Portability;

/// <summary>
/// SA32 — tenant-scoped Orchestrator import (sa06-shared-lifecycle-transitions.md §4). The target host
/// picks the tenant; package tenant IDs are provenance only. In a two-tenant store, importing into B
/// cannot create, read or collide with A's rows, even when the package came from A and uses A's names.
/// </summary>
[Trait("Category", "DeploymentProfile")]
public sealed class TenantScopedOrchestratorImportTests : IDisposable
{
    private const string TenantA = "tenant-alpha";
    private const string TenantB = "tenant-beta";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"tenant-import-{Guid.NewGuid():N}");

    public TenantScopedOrchestratorImportTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task APackageExportedFromALandsWhollyInBAndLeavesAsRowsAlone()
    {
        var source = await StoreAsync("source");
        await SeedTenantAsync(source, TenantA, script: "RUN SCRIPT 'pipelines/source.etlsql';");
        var package = await OrchestratorPromotionPackageService.ExportAsync(
            TenantContext.FromVerifiedCredential(TenantA), source, source, source);

        // The Shared target already holds tenant A, with the same names and different content.
        var shared = await StoreAsync("shared");
        await SeedTenantAsync(shared, TenantA, script: "RUN SCRIPT 'pipelines/alpha-own.etlsql';");
        var aBefore = await SnapshotAsync(shared, TenantA);

        var result = await OrchestratorPromotionPackageService.ImportAsync(package, shared, shared, shared,
            target: Target.For(TenantContext.FromHostConfiguration(TenantB)));

        Assert.Equal((1, 1, 1, 1, 1, 1, 1, 1), (result.Jobs, result.Schedules, result.Notifications,
            result.JobSchedules, result.JobNotifications, result.QualityRuns, result.QualityFailures, result.LineageEntries));

        // Everything landed in B, disabled, with its links resolved inside B.
        var job = (await shared.GetJobAsync(TenantB, "load"))!;
        Assert.Equal("RUN SCRIPT 'pipelines/source.etlsql';", job.Script);
        Assert.False(job.IsEnabled);
        var schedule = (await shared.GetScheduleAsync(TenantB, "nightly"))!;
        var notification = (await shared.GetNotificationAsync(TenantB, "alert"))!;
        Assert.Equal(schedule.Id, Assert.Single(await shared.GetJobSchedulesAsync(job.Id)).ScheduleId);
        Assert.Equal(notification.Id, Assert.Single(await shared.GetJobNotificationsAsync(job.Id)).NotificationId);
        var run = Assert.Single(await shared.GetHistoryForNameAsync(TenantB, "load"));
        Assert.Equal(job.Id, run.JobId);
        Assert.Contains(await shared.GetRecentLineageAsync(), l => l.TenantId == TenantB && l.TargetTable == "warehouse.orders");

        // A is exactly as it was: nothing created, changed or attached under A's ID.
        Assert.Equal(aBefore, await SnapshotAsync(shared, TenantA));
    }

    [Fact]
    public async Task ACollisionIsCheckedInsideTheTargetTenantOnly()
    {
        var package = await PackageFromAsync(TenantA);
        var shared = await StoreAsync("shared");
        await SeedTenantAsync(shared, TenantA, script: "RUN SCRIPT 'pipelines/alpha-own.etlsql';");

        // A's same-named job is not B's collision...
        var intoB = await OrchestratorPromotionPackageService.ValidateAsync(package, shared, shared,
            target: Target.For(TenantContext.FromHostConfiguration(TenantB)));
        Assert.True(intoB.IsValid, string.Join("; ", intoB.Findings.Select(f => f.Message)));

        // ...but B's own different job is, and nothing is written.
        await shared.SaveJobAsync(new JobDefinition("load", "RUN SCRIPT 'pipelines/beta-own.etlsql';", 1, "HOUR",
            null, null, null, TenantId: TenantB));
        var refused = await OrchestratorPromotionPackageService.ValidateAsync(package, shared, shared,
            target: Target.For(TenantContext.FromHostConfiguration(TenantB)));
        Assert.Contains(refused.Findings, f => f.Code == "OP003" && f.Resource == "job:load");
        await Assert.ThrowsAsync<InvalidOperationException>(() => OrchestratorPromotionPackageService.ImportAsync(
            package, shared, shared, shared, target: Target.For(TenantContext.FromHostConfiguration(TenantB))));
        Assert.Null(await shared.GetScheduleAsync(TenantB, "nightly"));
    }

    [Fact]
    public async Task APackageCarryingTwoSourceTenantsIsRefusedWithoutNamingEither()
    {
        var package = await PackageFromAsync(TenantA);
        var started = new DateTime(2026, 11, 1, 2, 0, 0, DateTimeKind.Utc);
        package = package with
        {
            QualityHistory = [.. package.QualityHistory,
                new JobHistoryEntry(99, "other", started, started.AddMinutes(1), "SUCCESS", null, TenantId: "tenant-gamma")]
        };
        var shared = await StoreAsync("shared");

        var validation = await OrchestratorPromotionPackageService.ValidateAsync(package, shared, shared,
            target: Target.For(TenantContext.FromHostConfiguration(TenantB)));

        var finding = Assert.Single(validation.Findings);
        Assert.Equal("OP007", finding.Code);
        Assert.DoesNotContain(TenantA, finding.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("tenant-gamma", finding.Message, StringComparison.Ordinal);
        Assert.Empty(await shared.GetAllJobsAsync());
    }

    [Fact]
    public async Task UntenantedLineageCountsAsTheSameScopeAsNullTenantRows()
    {
        // A Solo/Enterprise package: null tenant rows, lineage in the "portal-host" partition. One scope.
        var source = await StoreAsync("solo");
        await source.SaveJobAsync(new JobDefinition("load", "PRINT 'x';", 1, "HOUR", null, null, null));
        await source.SaveLineageAsync([new LineageEntry("warehouse.t", "INSERT")], "load", null, DateTime.UtcNow);
        var package = await OrchestratorPromotionPackageService.ExportAsync(source, source, source);
        var target = await StoreAsync("target");

        var validation = await OrchestratorPromotionPackageService.ValidateAsync(package, target, target,
            target: Target.For(TenantContext.FromHostConfiguration(TenantB)));

        Assert.True(validation.IsValid, string.Join("; ", validation.Findings.Select(f => f.Message)));
    }

    [Fact]
    public async Task TheUnboundTargetWritesTheSingleTenantScope()
    {
        var package = await PackageFromAsync(TenantA);
        var enterprise = await StoreAsync("enterprise");

        await OrchestratorPromotionPackageService.ImportAsync(package, enterprise, enterprise, enterprise,
            target: Target.Unbound);

        Assert.NotNull(await enterprise.GetJobAsync((string?)null, "load"));
        Assert.Null(await enterprise.GetJobAsync(TenantA, "load"));
        Assert.Single(await enterprise.GetHistoryForNameAsync(null, "load"));
        Assert.DoesNotContain(await enterprise.GetRecentLineageAsync(), l => l.TenantId == TenantA);
    }

    [Fact]
    public async Task TheUnboundTargetIsRefusedOnAStoreThatPartitionsByTenant()
    {
        var package = await PackageFromAsync(TenantA);
        var shared = await StoreAsync("shared");
        await SeedTenantAsync(shared, TenantB, script: "RUN SCRIPT 'pipelines/beta-own.etlsql';");

        var validation = await OrchestratorPromotionPackageService.ValidateAsync(package, shared, shared,
            target: Target.Unbound);

        var finding = Assert.Single(validation.Findings);
        Assert.Equal("OP008", finding.Code);
        Assert.DoesNotContain(TenantB, finding.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<InvalidOperationException>(() => OrchestratorPromotionPackageService.ImportAsync(
            package, shared, shared, shared, target: Target.Unbound));
        Assert.Null(await shared.GetJobAsync((string?)null, "load"));
    }

    [Fact]
    public async Task ATenantImportGrantsOnlyOnObjectsItCreated()
    {
        var source = await StoreAsync("source");
        await SeedTenantAsync(source, TenantA, script: "RUN SCRIPT 'pipelines/source.etlsql';");
        var sourceJob = (await source.GetJobAsync(TenantA, "load"))!;
        var sourceSchedule = (await source.GetScheduleAsync(TenantA, "nightly"))!;
        await source.SaveObjectGrantAsync(new OrchestratorObjectGrant(sourceJob.Id.Value, OrchestratorObjectKind.Job,
            OrchestratorPrincipalKind.User, "alpha-user", OrchestratorObjectPermission.Manage, "alpha-admin"));
        await source.SaveObjectGrantAsync(new OrchestratorObjectGrant(sourceSchedule.Id.Value,
            OrchestratorObjectKind.Schedule, OrchestratorPrincipalKind.User, "alpha-user",
            OrchestratorObjectPermission.Manage, "alpha-admin"));
        var package = await OrchestratorPromotionPackageService.ExportAsync(
            TenantContext.FromVerifiedCredential(TenantA), source, source, source);
        Assert.Equal(2, package.ObjectGrants!.Count);

        // B already holds an identical schedule: it matches, so the import leaves it and its ACL alone.
        var shared = await StoreAsync("shared");
        await shared.SaveScheduleAsync(new ScheduleDefinition("nightly", "0 2 * * *", "UTC", TenantId: TenantB));
        var existing = (await shared.GetScheduleAsync(TenantB, "nightly"))!;

        await OrchestratorPromotionPackageService.ImportAsync(package, shared, shared, shared,
            target: Target.For(TenantContext.FromHostConfiguration(TenantB)));

        Assert.Empty(await shared.GetObjectGrantsAsync(existing.Id.Value));
        var job = (await shared.GetJobAsync(TenantB, "load"))!;
        Assert.Equal("alpha-user", Assert.Single(await shared.GetObjectGrantsAsync(job.Id.Value)).PrincipalId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheBundleImporterRefusesAnInvalidTargetBeforeApplyingThePortalHalf(bool dryRun)
    {
        var package = await PackageFromAsync(TenantA);
        var shared = await StoreAsync("shared");
        await shared.SaveJobAsync(new JobDefinition("load", "RUN SCRIPT 'pipelines/beta-own.etlsql';", 1, "HOUR",
            null, null, null, TenantId: TenantB));
        var bundle = Path.Combine(_root, "bundle");
        await TenantBundleWriter.WriteAsync(bundle, new TenantBundleRequest(
            "bundle-1", DateTimeOffset.Parse("2026-11-29T09:00:00Z"), "0.24.0", "Enterprise", TenantA,
            TenantBundleExportMode.ConfigurationAndArtifacts, "consistency-1",
            [
                new TenantBundlePayload("catalog:portal-configuration", "catalog", "application/x-etlsql",
                    "catalog/portal-configuration.etlsql", "CREATE FOLDER 'Sales';"),
                new TenantBundlePayload("catalog:orchestrator-promotion", "catalog", "application/json",
                    "catalog/orchestrator-promotion.json", System.Text.Json.JsonSerializer.Serialize(package))
            ],
            [], []));
        var portal = new RecordingPortal();

        var result = await TenantBundleImporter.ImportAsync(bundle,
            new TenantImportOptions(new Dictionary<string, string>(), RequireSignature: false, DryRun: dryRun),
            portal, new OrchestratorPackageTarget(shared, shared, shared,
                Target.For(TenantContext.FromHostConfiguration(TenantB))));

        Assert.Equal(TenantPortabilityExitCode.BundleInvalid, result.ExitCode);
        Assert.False(result.Applied);
        Assert.False(portal.Applied);
        Assert.Contains("OP003", result.RefusalReason!, StringComparison.Ordinal);
        Assert.Equal("RUN SCRIPT 'pipelines/beta-own.etlsql';", (await shared.GetJobAsync(TenantB, "load"))!.Script);
    }

    private async Task<SQLiteJobHistoryStore> StoreAsync(string name)
    {
        var store = new SQLiteJobHistoryStore(Path.Combine(_root, name + ".db"));
        await store.InitializeAsync();
        return store;
    }

    private async Task<OrchestratorPromotionPackageService.Package> PackageFromAsync(string tenant)
    {
        var source = await StoreAsync("source-" + Guid.NewGuid().ToString("N"));
        await SeedTenantAsync(source, tenant, script: "RUN SCRIPT 'pipelines/source.etlsql';");
        return await OrchestratorPromotionPackageService.ExportAsync(
            TenantContext.FromVerifiedCredential(tenant), source, source, source);
    }

    /// <summary>One job, schedule and notification, both links, a run with a failure, and lineage.</summary>
    private static async Task SeedTenantAsync(SQLiteJobHistoryStore store, string tenant, string script)
    {
        await store.SaveJobAsync(new JobDefinition("load", script, 1, "HOUR", null, null, null, TenantId: tenant));
        await store.SaveScheduleAsync(new ScheduleDefinition("nightly", "0 2 * * *", "UTC", TenantId: tenant));
        await store.SaveNotificationAsync(new NotificationDefinition("alert", "SHARED:mail", "ops@example.test",
            TenantId: tenant));
        var job = (await store.GetJobAsync(tenant, "load"))!;
        await store.AddJobScheduleAsync(job.Id, (await store.GetScheduleAsync(tenant, "nightly"))!.Id, null);
        await store.AddJobNotificationAsync(job.Id, (await store.GetNotificationAsync(tenant, "alert"))!.Id,
            NotificationTrigger.Failure);
        var started = new DateTime(2026, 11, 1, 2, 0, 0, DateTimeKind.Utc);
        var run = await store.ImportJobHistoryAsync(new JobHistoryEntry(1, "load", started, started.AddMinutes(2),
            "FAILED", "quality gate", JobId: job.Id, TenantId: tenant));
        await store.SaveJobDataQualityFailuresAsync(run,
            [new DataQualityRuleFailureMetric("orders", "id", "not-null", "QUARANTINE", 1, "owner")]);
        await ((ITenantLineageCatalogStore)store).SaveLineageAsync(TenantContext.FromHostConfiguration(tenant),
            [new LineageEntry("warehouse.orders", "MERGE")], "load", null, started);
    }

    private static async Task<string> SnapshotAsync(SQLiteJobHistoryStore store, string tenant)
    {
        var job = await store.GetJobAsync(tenant, "load");
        var schedules = job is null ? [] : await store.GetJobSchedulesAsync(job.Id);
        var notifications = job is null ? [] : await store.GetJobNotificationsAsync(job.Id);
        var runs = await store.GetHistoryForNameAsync(tenant, "load");
        var lineage = (await store.GetRecentLineageAsync()).Where(l => l.TenantId == tenant);
        return string.Join("|",
            job?.Script, job?.Id, job?.Version,
            (await store.GetScheduleAsync(tenant, "nightly"))?.Version,
            (await store.GetNotificationAsync(tenant, "alert"))?.Version,
            schedules.Count, notifications.Count, runs.Count(), lineage.Count(),
            (await store.GetAllJobsAsync()).Count(j => j.TenantId == tenant));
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
