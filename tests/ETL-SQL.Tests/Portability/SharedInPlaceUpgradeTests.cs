using System.Net;
using System.Net.Http.Json;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Multitenancy;
using ETL_SQL.Orchestrator.Storage;
using ETL_SQL.Portal;
using ETL_SQL.Portal.Data;
using ETL_SQL.Portal.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace ETL_SQL.Tests.Portability;

/// <summary>
/// SA07 — Shared in-place upgrade (sa06-shared-lifecycle-transitions.md §2). Tenants A and B share one
/// Orchestrator store. Upgrading A fences A's work only: a scheduler that took a lease on A's job
/// before the fence cannot record a run after it, B's scheduling is untouched, and the upgrade
/// re-enables exactly the jobs it disabled.
/// </summary>
[Trait("Category", "DeploymentProfile")]
public sealed class SharedInPlaceUpgradeTests : IDisposable
{
    private const string TenantA = "tenant-alpha";
    private const string TenantB = "tenant-beta";
    private const string ReleaseN = "v0.23.1";
    private const string ReleaseNext = "v0.24.0";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"shared-upgrade-{Guid.NewGuid():N}");

    public SharedInPlaceUpgradeTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task ASchedulerHoldingAPreFenceLeaseCannotCommitAfterTheFence()
    {
        var store = await StoreAsync();
        var aJob = await SaveJobAsync(store, TenantA, "alpha-load");
        var bJob = await SaveJobAsync(store, TenantB, "beta-load");
        var lease = TimeSpan.FromMinutes(10);

        // Release-N schedulers hold both tenants' jobs when the upgrade fences A.
        var aToken = (await store.AcquireJobLeaseAsync(aJob.Id, "scheduler-n", lease))!.Value;
        var bToken = (await store.AcquireJobLeaseAsync(bJob.Id, "scheduler-n", lease))!.Value;
        var draining = await UpgradeAsync(store, TenantA, "upgrade-a");
        Assert.Equal("Draining", draining.Status);

        // A's pre-fence holder cannot commit; B's can, because B was not fenced.
        var ranAt = DateTime.UtcNow;
        Assert.False(await store.TryUpdateJobLastRunFencedAsync(aJob.Id, ranAt, null, aToken));
        Assert.False(await store.ValidateFenceTokenAsync(aJob.Id, aToken));
        Assert.True(await store.TryUpdateJobLastRunFencedAsync(bJob.Id, ranAt, null, bToken));
        Assert.Null((await store.GetJobAsync(TenantA, aJob.Name))!.LastRun);

        // The holder lets go, the upgrade completes, and the old token still cannot commit.
        await store.ReleaseJobLeaseAsync(aJob.Id, "scheduler-n");
        Assert.Equal("Completed", (await UpgradeAsync(store, TenantA, "upgrade-a")).Status);
        Assert.False(await store.TryUpdateJobLastRunFencedAsync(aJob.Id, ranAt, null, aToken));

        // A release-N+1 scheduler takes a fresh lease and commits.
        var nextToken = (await store.AcquireJobLeaseAsync(aJob.Id, "scheduler-n1", lease))!.Value;
        Assert.True(nextToken > aToken);
        Assert.True(await store.TryUpdateJobLastRunFencedAsync(aJob.Id, ranAt, null, nextToken));
    }

    [Fact]
    public async Task TheUpgradeReEnablesOnlyTheJobsItFencedAndLeavesBAlone()
    {
        var store = await StoreAsync();
        await SaveJobAsync(store, TenantA, "alpha-enabled");
        await SaveJobAsync(store, TenantA, "alpha-paused", enabled: false);
        var bJob = await SaveJobAsync(store, TenantB, "beta-load");

        var result = await UpgradeAsync(store, TenantA, "upgrade-a");

        Assert.Equal("Completed", result.Status);
        Assert.Equal(ReleaseNext, result.State.ActiveRelease);
        Assert.True((await store.GetJobAsync(TenantA, "alpha-enabled"))!.IsEnabled);
        Assert.False((await store.GetJobAsync(TenantA, "alpha-paused"))!.IsEnabled);
        var bAfter = (await store.GetJobAsync(TenantB, bJob.Name))!;
        Assert.Equal((bJob.IsEnabled, bJob.Version), (bAfter.IsEnabled, bAfter.Version));
        Assert.Equal(ReleaseN, (await store.GetSharedTenantStateAsync(TenantContext.FromVerifiedCredential(TenantB)))!.ActiveRelease);
    }

    [Fact]
    public async Task BothTenantsUpgradeInPlaceFromReleaseNWithContinuityAndTheNewSchema()
    {
        var (portal, store) = await SharedDeploymentAtReleaseNAsync();
        var before = await ContinuityAsync(portal, store);

        // N+1 opens the same stores: the Portal migrates forward over both tenants' rows, and the
        // Orchestrator store (no schema change between these releases) is reopened by N+1 code.
        await using (var db = new PortalDbContext(portal))
            await db.Database.MigrateAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        store = new SQLiteJobHistoryStore(Path.Combine(_root, "orchestrator.db"));
        await store.InitializeAsync();

        foreach (var tenant in new[] { TenantA, TenantB })
            Assert.Equal("Completed", (await LifecycleAsync(portal, store, SharedTenantLifecycleKind.Upgrade, tenant)).Status);

        Assert.Equal(before, await ContinuityAsync(portal, store));
        await using (var db = new PortalDbContext(portal))
        {
            Assert.Empty(await db.Database.GetPendingMigrationsAsync());
            Assert.True(await TableExistsAsync(db, "native_client_sessions"));
            Assert.True(await TableExistsAsync(db, "studio_run_idempotencies"));
            Assert.All(await db.SharedTenantLifecycles.ToListAsync(), state =>
                Assert.Equal(("Active", ReleaseNext), (state.State, state.ActiveRelease)));
        }
        foreach (var tenant in new[] { TenantA, TenantB })
        {
            Assert.Equal(ReleaseNext, (await store.GetSharedTenantStateAsync(TenantContext.FromVerifiedCredential(tenant)))!.ActiveRelease);
            Assert.All((await store.GetAllJobsAsync()).Where(j => j.TenantId == tenant), job => Assert.True(job.IsEnabled));
        }
    }

    [Fact]
    public async Task APartialMigrationIsRecoveredFromTheFencedRestorePointInASeparateStoreNotByMigratingDown()
    {
        var (portal, store) = await SharedDeploymentAtReleaseNAsync();

        // Fence both tenants first (work is still draining), so the restore point is itself fenced.
        foreach (var tenant in new[] { TenantA, TenantB })
            Assert.Equal("Draining", (await LifecycleAsync(portal, store, SharedTenantLifecycleKind.Upgrade, tenant,
                externalWork: 1)).Status);
        var fenced = await ContinuityAsync(portal, store);
        var restorePoint = await RestorePointAsync("restore-point");

        // The upgrade stops part way: one N+1 migration applied, the next not.
        await using (var db = new PortalDbContext(portal))
        {
            await db.GetInfrastructure().GetRequiredService<IMigrator>().MigrateAsync("AddNativeClientAuth");
            Assert.Contains("20261125003400_AddStudioRunIdempotency", await db.Database.GetPendingMigrationsAsync());
        }

        // Recovery restores the restore point into a separate store; the partial store is left as
        // evidence, never migrated down.
        var recovered = await RecoverAsync(restorePoint, "recovered");
        Assert.Equal(fenced, await ContinuityAsync(recovered.Portal, recovered.Store));
        await using (var db = new PortalDbContext(recovered.Portal))
        {
            Assert.Equal("20261102143137_TenantQualifyReportAlertNames", (await db.Database.GetAppliedMigrationsAsync()).Last());
            Assert.False(await TableExistsAsync(db, "native_client_sessions"));
            Assert.All(await db.SharedTenantLifecycles.ToListAsync(), state => Assert.Equal("Upgrading", state.State));
        }
        await using (var db = new PortalDbContext(portal))
            Assert.True(await TableExistsAsync(db, "native_client_sessions"));

        // Fenced: no scheduler can claim either tenant's work in the recovered store.
        foreach (var job in await recovered.Store.GetAllJobsAsync())
            Assert.Null(await recovered.Store.AcquireJobLeaseAsync(job.Id, "scheduler-recovered", TimeSpan.FromMinutes(5)));
    }

    /// <summary>A Shared Portal at release N's schema and one Orchestrator store, both tenants provisioned by the saga.</summary>
    private async Task<(DbContextOptions<PortalDbContext> Portal, SQLiteJobHistoryStore Store)> SharedDeploymentAtReleaseNAsync()
    {
        var portal = new DbContextOptionsBuilder<PortalDbContext>()
            .UseSqlite($"Data Source={Path.Combine(_root, "portal.db")}").Options;
        await using (var db = new PortalDbContext(portal))
        {
            await db.GetInfrastructure().GetRequiredService<IMigrator>().MigrateAsync("TenantQualifyReportAlertNames");
            Assert.False(await TableExistsAsync(db, "native_client_sessions"));
            await SharedTenantSeed.SeedPortalTenantAsync(db, TenantA, 101, 201, 301, "alpha-upgrade-marker");
            await SharedTenantSeed.SeedPortalTenantAsync(db, TenantB, 102, 202, 302, "beta-upgrade-marker");
        }

        var store = new SQLiteJobHistoryStore(Path.Combine(_root, "orchestrator.db"));
        await store.InitializeAsync();
        await SharedTenantSeed.SeedOrchestratorTenantAsync(store, TenantA, "alpha-upgrade-marker");
        await SharedTenantSeed.SeedOrchestratorTenantAsync(store, TenantB, "beta-upgrade-marker");
        foreach (var tenant in new[] { TenantA, TenantB })
            Assert.Equal("Completed", (await LifecycleAsync(portal, store, SharedTenantLifecycleKind.Provision, tenant)).Status);
        return (portal, store);
    }

    /// <summary>The Portal lifecycle saga, with its Orchestrator half applied to the real store.</summary>
    private static async Task<SharedTenantLifecycleDto> LifecycleAsync(DbContextOptions<PortalDbContext> portal,
        SQLiteJobHistoryStore store, SharedTenantLifecycleKind kind, string tenant, int externalWork = 0)
    {
        await using var db = new PortalDbContext(portal);
        var now = DateTimeOffset.UtcNow;
        var grant = PlatformAccessGrant.Issue(tenant, "platform-operator", $"change-{kind}-{tenant}", "SA07 upgrade",
            now.AddHours(1), now);
        var authority = new SharedTenantLifecycleAuthority(kind, TenantContext.FromPlatformGrant(grant, now),
            grant.OperatorPrincipal, grant.AuthorizationReference, grant.Reason, grant.ExpiresUtc,
            kind == SharedTenantLifecycleKind.Provision ? ReleaseN : ReleaseNext, 3, 2048, 4,
            IdentityAuthority: kind == SharedTenantLifecycleKind.Provision
                ? new SharedIdentityAuthorityDefinition($"{tenant}.example.test", $"{tenant}.login.example.test",
                    $"https://id.example.test/{tenant}", $"{tenant}-client", $"SECRET:{tenant}-oidc")
                : null);
        return await new SharedTenantLifecycleService(db, new PortalConfig { SharedTenancy = { Enabled = true } },
            new StoreLifecycle(store, externalWork)).ApplyAsync(authority, execute: true, now);
    }

    /// <summary>
    /// Each tenant's portable state by stable ID, count and hash, Portal and Orchestrator. Lifecycle
    /// state, enablement and row versions are excluded: the fence is meant to change those.
    /// </summary>
    private static async Task<string> ContinuityAsync(DbContextOptions<PortalDbContext> portal, SQLiteJobHistoryStore store)
    {
        await using var db = new PortalDbContext(portal);
        var lines = new List<string>();
        foreach (var tenant in new[] { TenantA, TenantB })
        {
            var rows = new List<string>();
            rows.AddRange(await db.Users.IgnoreQueryFilters().Where(u => u.TenantId == tenant)
                .Select(u => $"user:{u.Id}:{u.UserName}:{u.Email}").ToListAsync());
            rows.AddRange(await db.Groups.IgnoreQueryFilters().Where(g => g.TenantId == tenant)
                .Select(g => $"group:{g.Id}:{g.Name}").ToListAsync());
            var folderIds = await db.Folders.IgnoreQueryFilters().Where(f => f.TenantId == tenant).Select(f => f.Id).ToListAsync();
            rows.AddRange(await db.Folders.IgnoreQueryFilters().Where(f => f.TenantId == tenant)
                .Select(f => $"folder:{f.Id}:{f.Path}:{f.OwnerId}").ToListAsync());
            rows.AddRange(await db.FolderAcls.Where(a => folderIds.Contains(a.FolderId))
                .Select(a => $"acl:{a.FolderId}:{a.GroupId}:{a.Permission}").ToListAsync());
            rows.AddRange(await db.Reports.IgnoreQueryFilters().Where(r => r.TenantId == tenant)
                .Select(r => $"report:{r.Id}:{r.Name}:{r.ScriptPath}").ToListAsync());
            rows.AddRange(await db.PortalSharedConnections.IgnoreQueryFilters().Where(c => c.TenantId == tenant)
                .Select(c => $"connection:{c.Alias}:{c.ConnectorType}:{c.OptionsJson}").ToListAsync());
            rows.AddRange((await store.GetAllJobsAsync()).Where(j => j.TenantId == tenant)
                .Select(j => $"job:{j.Id}:{j.Name}:{j.Script}"));
            rows.AddRange((await store.GetSchedulesAsync(int.MaxValue)).Where(s => s.TenantId == tenant)
                .Select(s => $"schedule:{s.Id}:{s.Name}:{s.Cron}"));
            rows.AddRange((await store.GetNotificationsAsync(int.MaxValue)).Where(n => n.TenantId == tenant)
                .Select(n => $"notification:{n.Id}:{n.Name}:{n.ConnectionName}"));
            rows.Sort(StringComparer.Ordinal);
            Assert.Contains(rows, row => row.StartsWith("job:", StringComparison.Ordinal));
            lines.Add($"{tenant}:{rows.Count}:{SharedTenantSeed.Hash(System.Text.Encoding.UTF8.GetBytes(string.Join("\n", rows)))}");
        }
        return string.Join("|", lines);
    }

    /// <summary>An online SQLite backup of both stores: the pre-upgrade restore point.</summary>
    private async Task<string> RestorePointAsync(string name)
    {
        var directory = Path.Combine(_root, name);
        Directory.CreateDirectory(directory);
        foreach (var file in new[] { "portal.db", "orchestrator.db" })
        {
            await using var source = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(_root, file)}");
            await using var target = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(directory, file)}");
            await source.OpenAsync();
            await target.OpenAsync();
            source.BackupDatabase(target);
        }
        return directory;
    }

    private async Task<(DbContextOptions<PortalDbContext> Portal, SQLiteJobHistoryStore Store)> RecoverAsync(
        string restorePoint, string name)
    {
        var directory = Path.Combine(_root, name);
        Directory.CreateDirectory(directory);
        foreach (var file in new[] { "portal.db", "orchestrator.db" })
            File.Copy(Path.Combine(restorePoint, file), Path.Combine(directory, file));
        var store = new SQLiteJobHistoryStore(Path.Combine(directory, "orchestrator.db"));
        await store.InitializeAsync();
        return (new DbContextOptionsBuilder<PortalDbContext>()
            .UseSqlite($"Data Source={Path.Combine(directory, "portal.db")}").Options, store);
    }

    private static async Task<bool> TableExistsAsync(PortalDbContext db, string table)
    {
        var connection = db.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open) await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = $name";
        var parameter = command.CreateParameter();
        parameter.ParameterName = "$name";
        parameter.Value = table;
        command.Parameters.Add(parameter);
        return Convert.ToInt64(await command.ExecuteScalarAsync()) > 0;
    }

    /// <summary>The saga's Orchestrator half, applied directly to the store the tenants share.</summary>
    private sealed class StoreLifecycle(SQLiteJobHistoryStore store, int externalWork) : ISharedTenantLifecycleOrchestratorClient
    {
        public async Task<HttpResponseMessage?> ApplySharedTenantLifecycleAsync(
            TenantContext platformTenant, SharedTenantLifecycleCommand command, CancellationToken cancellationToken = default)
        {
            var result = await store.ApplySharedTenantLifecycleAsync(
                TenantContext.FromVerifiedCredential(platformTenant.Tenant.Value),
                command with { ExternalActiveWork = externalWork }, cancellationToken);
            return new HttpResponseMessage(result.Status == "Draining" ? HttpStatusCode.Accepted : HttpStatusCode.OK)
            {
                Content = JsonContent.Create(result)
            };
        }
    }

    private async Task<SQLiteJobHistoryStore> StoreAsync()
    {
        var store = new SQLiteJobHistoryStore(Path.Combine(_root, "orchestrator.db"));
        await store.InitializeAsync();
        foreach (var tenant in new[] { TenantA, TenantB })
            await store.ApplySharedTenantLifecycleAsync(TenantContext.FromVerifiedCredential(tenant),
                Command("provision-" + tenant, SharedTenantLifecycleKind.Provision, ReleaseN));
        return store;
    }

    private static async Task<JobDefinition> SaveJobAsync(SQLiteJobHistoryStore store, string tenant, string name,
        bool enabled = true)
    {
        await store.SaveJobAsync(new JobDefinition(name, $"RUN SCRIPT 'pipelines/{name}.etlsql';", 1, "HOUR",
            null, null, null, IsEnabled: enabled, TenantId: tenant));
        return (await store.GetJobAsync(tenant, name))!;
    }

    private static Task<SharedTenantLifecycleResult> UpgradeAsync(SQLiteJobHistoryStore store, string tenant, string operation) =>
        store.ApplySharedTenantLifecycleAsync(TenantContext.FromVerifiedCredential(tenant),
            Command(operation, SharedTenantLifecycleKind.Upgrade, ReleaseNext));

    private static SharedTenantLifecycleCommand Command(string operation, SharedTenantLifecycleKind kind, string release) =>
        new(operation, kind, "platform-operator", "change-" + operation, release, 3, 2048, 4, DateTimeOffset.UtcNow);
}
