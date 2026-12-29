using ETL_SQL.App.Portability;
using ETL_SQL.Core.Data;
using ETL_SQL.Orchestrator.Storage;

namespace ETL_SQL.Tests.Portability;

/// <summary>
/// SA08 — an Enterprise promotion into one tenant of a Shared deployment
/// (sa06-shared-lifecycle-transitions.md §2). The target store already serves tenant B. Every
/// refusal is checked before anything is written: the Orchestrator store and the Portal stay
/// exactly as they were.
/// </summary>
[Trait("Category", "DeploymentProfile")]
public sealed class SharedPromotionImporterTests : IDisposable
{
    private const string TenantA = "tenant-alpha";
    private const string TenantB = "tenant-beta";
    private const string Bootstrap = """
        EXECUTE portal BEGIN
          CREATE GROUP 'analysts';
        END;
        """;

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"shared-promotion-{Guid.NewGuid():N}");

    public SharedPromotionImporterTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task AnEnterprisePromotionLandsInTheNamedTenantDisabledAndLeavesBAlone()
    {
        var package = await EnterprisePackageAsync();
        var shared = await SharedStoreWithBAsync();
        var bBefore = await SnapshotAsync(shared, TenantB);
        var portal = new RecordingPortal("Create");

        var result = await ImportAsync(package, shared, portal, owned: ["mail"]);

        Assert.True(result.Applied, result.Refusal);
        Assert.True(portal.Applied);
        var job = (await shared.GetJobAsync(TenantA, "load"))!;
        Assert.False(job.IsEnabled);
        Assert.Equal("RUN SCRIPT 'pipelines/enterprise.etlsql';", job.Script);
        Assert.NotNull(await shared.GetScheduleAsync(TenantA, "nightly"));
        Assert.Equal("SHARED:mail", (await shared.GetNotificationAsync(TenantA, "alert"))!.ConnectionName);
        Assert.Equal(bBefore, await SnapshotAsync(shared, TenantB));
    }

    [Fact]
    public async Task ACollisionInTheTenantRefusesWithNothingWritten()
    {
        var package = await EnterprisePackageAsync();
        var shared = await SharedStoreWithBAsync();
        await shared.SaveJobAsync(new JobDefinition("load", "RUN SCRIPT 'pipelines/alpha-own.etlsql';", 1, "HOUR",
            null, null, null, TenantId: TenantA));
        var before = await SnapshotAsync(shared);
        var portal = new RecordingPortal("Create");

        var result = await ImportAsync(package, shared, portal, owned: ["mail"]);

        Assert.False(result.Applied);
        Assert.Contains("OP003", result.Refusal, StringComparison.Ordinal);
        Assert.False(portal.Applied);
        Assert.Equal(before, await SnapshotAsync(shared));
    }

    [Fact]
    public async Task APortalCollisionInTheTenantRefusesWithNothingWritten()
    {
        var package = await EnterprisePackageAsync();
        var shared = await SharedStoreWithBAsync();
        var before = await SnapshotAsync(shared);
        var portal = new RecordingPortal("Collision");

        var result = await ImportAsync(package, shared, portal, owned: ["mail"]);

        Assert.False(result.Applied);
        Assert.Contains("already holds", result.Refusal, StringComparison.Ordinal);
        Assert.False(portal.Applied);
        Assert.Equal(before, await SnapshotAsync(shared));
    }

    [Theory]
    [InlineData("SHARED:mail", "SHARED:beta_mail")]
    [InlineData("pipelines/enterprise", "SHARED:beta_warehouse")]
    public async Task ABindingToAConnectionTheTenantDoesNotOwnRefusesWithNothingWritten(string source, string target)
    {
        var package = await EnterprisePackageAsync();
        var shared = await SharedStoreWithBAsync();
        var before = await SnapshotAsync(shared);
        var portal = new RecordingPortal("Create");

        // B owns beta_mail and beta_warehouse. A's alias list, which is all the importer can see, does not.
        var result = await ImportAsync(package, shared, portal, owned: ["mail"],
            bindings: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [source] = target });

        Assert.False(result.Applied);
        Assert.Contains(target, result.Refusal, StringComparison.Ordinal);
        Assert.DoesNotContain(TenantB, result.Refusal, StringComparison.Ordinal);
        Assert.False(portal.Applied);
        Assert.Equal(before, await SnapshotAsync(shared));
    }

    [Fact]
    public async Task ANotificationConnectionTheTenantDoesNotOwnRefuses()
    {
        var package = await EnterprisePackageAsync();
        var shared = await SharedStoreWithBAsync();
        var before = await SnapshotAsync(shared);

        var result = await ImportAsync(package, shared, new RecordingPortal("Create"), owned: []);

        Assert.False(result.Applied);
        Assert.Contains("SHARED:mail", result.Refusal, StringComparison.Ordinal);
        Assert.Equal(before, await SnapshotAsync(shared));
    }

    [Fact]
    public async Task AConnectionTheBootstrapCreatesIsTheTenants()
    {
        var package = await EnterprisePackageAsync();
        var shared = await SharedStoreWithBAsync();
        const string bootstrap = """
            EXECUTE portal BEGIN
              CREATE CONNECTION mail AS SMTP(HOST = 'smtp.example.test');
            END;
            """;

        var result = await SharedPromotionImporter.ImportAsync(
            new SharedPromotionImportRequest(package, bootstrap, Empty(), TenantA),
            new RecordingPortal("Create"), new Aliases([]), shared, shared, shared);

        Assert.True(result.Applied, result.Refusal);
        Assert.Equal(["mail"], SharedPromotionImporter.DeclaredConnectionAliases(bootstrap));
    }

    [Fact]
    public async Task ADryRunRunsEveryCheckAndWritesNothing()
    {
        var package = await EnterprisePackageAsync();
        var shared = await SharedStoreWithBAsync();
        var before = await SnapshotAsync(shared);
        var portal = new RecordingPortal("Create");

        var result = await SharedPromotionImporter.ImportAsync(
            new SharedPromotionImportRequest(package, Bootstrap, Empty(), TenantA, DryRun: true),
            portal, new Aliases(["mail"]), shared, shared, shared);

        Assert.False(result.Applied);
        Assert.Null(result.Refusal);
        Assert.Single(result.PortalPlan);
        Assert.False(portal.Applied);
        Assert.Equal(before, await SnapshotAsync(shared));
    }

    private Task<SharedPromotionImportResult> ImportAsync(
        OrchestratorPromotionPackageService.Package package, SQLiteJobHistoryStore shared, RecordingPortal portal,
        IReadOnlyCollection<string> owned, IReadOnlyDictionary<string, string>? bindings = null) =>
        SharedPromotionImporter.ImportAsync(
            new SharedPromotionImportRequest(package, Bootstrap, bindings ?? Empty(), TenantA),
            portal, new Aliases(owned), shared, shared, shared);

    private static Dictionary<string, string> Empty() => new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The Enterprise source: a single-tenant store, so every row is in the unbound scope.</summary>
    private async Task<OrchestratorPromotionPackageService.Package> EnterprisePackageAsync()
    {
        var source = await StoreAsync("enterprise");
        await source.SaveJobAsync(new JobDefinition("load", "RUN SCRIPT 'pipelines/enterprise.etlsql';", 1, "HOUR",
            null, null, null, TargetPath: "pipelines/enterprise"));
        await source.SaveScheduleAsync(new ScheduleDefinition("nightly", "0 2 * * *", "UTC"));
        await source.SaveNotificationAsync(new NotificationDefinition("alert", "SHARED:mail", "ops@example.test"));
        return await OrchestratorPromotionPackageService.ExportAsync(source, source, source);
    }

    /// <summary>The Shared target, already serving B with the same object names.</summary>
    private async Task<SQLiteJobHistoryStore> SharedStoreWithBAsync()
    {
        var shared = await StoreAsync("shared");
        await shared.SaveJobAsync(new JobDefinition("load", "RUN SCRIPT 'pipelines/beta.etlsql';", 1, "HOUR",
            null, null, null, TenantId: TenantB));
        await shared.SaveScheduleAsync(new ScheduleDefinition("nightly", "0 3 * * *", "UTC", TenantId: TenantB));
        await shared.SaveNotificationAsync(new NotificationDefinition("alert", "SHARED:beta_mail", "beta@example.test",
            TenantId: TenantB));
        return shared;
    }

    private async Task<SQLiteJobHistoryStore> StoreAsync(string name)
    {
        var store = new SQLiteJobHistoryStore(Path.Combine(_root, name + ".db"));
        await store.InitializeAsync();
        return store;
    }

    /// <summary>Every job, schedule and notification in the store, or in one tenant of it.</summary>
    private static async Task<string> SnapshotAsync(SQLiteJobHistoryStore store, string? tenant = null)
    {
        bool In(string? rowTenant) => tenant is null || rowTenant == tenant;
        var jobs = (await store.GetAllJobsAsync()).Where(j => In(j.TenantId))
            .Select(j => $"job:{j.TenantId}:{j.Name}:{j.Script}:{j.IsEnabled}:{j.Version}");
        var schedules = (await store.GetSchedulesAsync(int.MaxValue)).Where(s => In(s.TenantId))
            .Select(s => $"schedule:{s.TenantId}:{s.Name}:{s.Cron}:{s.Version}");
        var notifications = (await store.GetNotificationsAsync(int.MaxValue)).Where(n => In(n.TenantId))
            .Select(n => $"notification:{n.TenantId}:{n.Name}:{n.ConnectionName}:{n.Version}");
        return string.Join("|", jobs.Concat(schedules).Concat(notifications).Order(StringComparer.Ordinal));
    }

    private sealed class Aliases(IReadOnlyCollection<string> owned) : ITenantConnectionAliasSource
    {
        public Task<IReadOnlySet<string>> ListAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlySet<string>>(owned.ToHashSet(StringComparer.OrdinalIgnoreCase));
    }

    private sealed class RecordingPortal(string action) : IPortalConfigurationTarget
    {
        public bool Applied { get; private set; }

        public Task<IReadOnlyList<PortalPlanEntry>> PlanAsync(
            string script, IReadOnlyDictionary<string, string> bindings, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<PortalPlanEntry>>([new PortalPlanEntry("CreatePortalGroupStatement", "analysts", action)]);

        public Task ApplyAsync(string script, IReadOnlyDictionary<string, string> bindings, CancellationToken ct)
        {
            Applied = true;
            return Task.CompletedTask;
        }
    }
}
