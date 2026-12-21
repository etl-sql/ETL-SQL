using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using ETL_SQL.App;
using ETL_SQL.App.Portability;
using ETL_SQL.Connectors.Portal;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Governance;
using ETL_SQL.Core.Multitenancy;
using ETL_SQL.Orchestrator.Storage;
using ETL_SQL.Portal.Data;
using ETL_SQL.Portal.Services;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static ETL_SQL.Tests.Portability.SharedTenantSeed;

namespace ETL_SQL.Portal.Tests;

/// <summary>
/// SA08 — promotion into Shared (sa06-shared-lifecycle-transitions.md §2). An Enterprise Portal
/// bootstrap and Orchestrator promotion package import into tenant A, which the lifecycle saga has
/// just provisioned on a live Shared Portal and Orchestrator that already serve B. The importer
/// signs in with A's administrator token and learns A's connections from the Portal, so B's
/// connections are invisible to it. Imported jobs arrive disabled; enabling one is a tenant-scoped
/// Orchestrator request, and B's request for A's job finds nothing.
/// </summary>
[Trait("Category", "DeploymentProfile")]
public sealed partial class SharedPromotionIntoTenantTests : IDisposable
{
    private const string EnterpriseTenant = "portal-host";
    private const string TenantA = "tenant-alpha";
    private const string TenantB = "tenant-beta";
    private const string MarkerA = "alpha-promotion-marker";
    private const string MarkerB = "beta-promotion-marker";
    private const string BetaConnection = "beta_warehouse";
    private const string OrchestratorKey = "test-orch-key-12345";

    private static readonly string AlphaConnection = MarkerA.Replace('-', '_') + "_connection";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"shared-promotion-{Guid.NewGuid():N}");

    public SharedPromotionIntoTenantTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task AnEnterprisePromotionLandsInASagaProvisionedTenantDisabledAndOnlyThatTenantCanActivateIt()
    {
        var (bootstrap, package) = await EnterpriseSourceAsync();
        // The Portal is declared first so it is disposed last: the federated Orchestrator runs jobs in
        // worker processes, which must stop before the Portal removes the directory they write to.
        using var portal = new SharedPortalFactory();
        _ = portal.CreateClient();
        using var orchestrator = new OrchestratorWebFactory(requireFederatedIdentity: true);
        using var orchestratorClient = orchestrator.CreateClient();
        var store = orchestrator.Services.GetRequiredService<SQLiteJobHistoryStore>();
        await SeedOrchestratorTenantAsync(store, TenantB, MarkerB);
        var token = await ProvisionTenantAAndSeedBAsync(portal, orchestratorClient);
        var bPortalBefore = await PortalSnapshotAsync(portal, TenantB);
        var bOrchestratorBefore = await OrchestratorSnapshotAsync(store, TenantB);
        PlaceReportScript(portal);

        var result = await ImportAsync(portal, store, token, bootstrap, package, PasswordBindings(bootstrap));

        Assert.True(result.Applied, result.Refusal);

        // Every Portal object, and its owner, is A's.
        using (var scope = portal.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PortalDbContext>();
            var folder = await db.Folders.IgnoreQueryFilters().SingleAsync(f => f.Name == $"{MarkerA}-folder");
            Assert.Equal(TenantA, (await db.Users.IgnoreQueryFilters().SingleAsync(u => u.Id == folder.OwnerId)).TenantId);
            Assert.Equal(TenantA, (await db.Groups.IgnoreQueryFilters().SingleAsync(g => g.Name == $"{MarkerA}-group")).TenantId);
            Assert.Equal(TenantA, (await db.PortalSharedConnections.IgnoreQueryFilters()
                .SingleAsync(c => c.Alias == AlphaConnection)).TenantId);
        }

        // Every Orchestrator object is A's, disabled, and bound to A's connection.
        var job = (await store.GetJobAsync(TenantA, $"{MarkerA}-load"))!;
        Assert.False(job.IsEnabled);
        Assert.NotNull(await store.GetScheduleAsync(TenantA, $"{MarkerA}-nightly"));
        Assert.Equal($"SHARED:{AlphaConnection}", (await store.GetNotificationAsync(TenantA, $"{MarkerA}-alert"))!.ConnectionName);

        // Activation naming B: B's request for A's job finds nothing and changes nothing.
        var refused = await EnableAsync(orchestratorClient, Caller(TenantB, "beta-admin"), job);
        Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
        Assert.False((await store.GetJobAsync(TenantA, job.Name))!.IsEnabled);

        // A's own administrator can.
        var enabled = await EnableAsync(orchestratorClient, Caller(TenantA, "alpha-admin"), job);
        Assert.Equal(HttpStatusCode.OK, enabled.StatusCode);
        Assert.True((await store.GetJobAsync(TenantA, job.Name))!.IsEnabled);

        Assert.Equal(bPortalBefore, await PortalSnapshotAsync(portal, TenantB));
        Assert.Equal(bOrchestratorBefore, await OrchestratorSnapshotAsync(store, TenantB));
    }

    [Fact]
    public async Task ABindingToBsConnectionRefusesWithNothingWrittenToEitherStore()
    {
        var (bootstrap, package) = await EnterpriseSourceAsync();
        // The Portal is declared first so it is disposed last: the federated Orchestrator runs jobs in
        // worker processes, which must stop before the Portal removes the directory they write to.
        using var portal = new SharedPortalFactory();
        _ = portal.CreateClient();
        using var orchestrator = new OrchestratorWebFactory(requireFederatedIdentity: true);
        using var orchestratorClient = orchestrator.CreateClient();
        var store = orchestrator.Services.GetRequiredService<SQLiteJobHistoryStore>();
        await SeedOrchestratorTenantAsync(store, TenantB, MarkerB);
        var token = await ProvisionTenantAAndSeedBAsync(portal, orchestratorClient);
        var portalBefore = await PortalSnapshotAsync(portal, TenantA) + "#" + await PortalSnapshotAsync(portal, TenantB);
        var orchestratorBefore = await OrchestratorSnapshotAsync(store, TenantA) + "#" + await OrchestratorSnapshotAsync(store, TenantB);

        // B's connection exists on this Portal; the binding names it exactly.
        var bindings = PasswordBindings(bootstrap);
        bindings[$"SHARED:{AlphaConnection}"] = $"SHARED:{BetaConnection}";
        var result = await ImportAsync(portal, store, token, bootstrap, package, bindings);

        Assert.False(result.Applied);
        Assert.Contains($"SHARED:{BetaConnection}", result.Refusal, StringComparison.Ordinal);
        Assert.DoesNotContain(TenantB, result.Refusal, StringComparison.Ordinal);
        Assert.Equal(portalBefore, await PortalSnapshotAsync(portal, TenantA) + "#" + await PortalSnapshotAsync(portal, TenantB));
        Assert.Equal(orchestratorBefore, await OrchestratorSnapshotAsync(store, TenantA) + "#" + await OrchestratorSnapshotAsync(store, TenantB));
    }

    private static Task<SharedPromotionImportResult> ImportAsync(
        SharedPortalFactory portal, SQLiteJobHistoryStore store, string token, string bootstrap,
        OrchestratorPromotionPackageService.Package package, Dictionary<string, string> bindings) =>
        SharedPromotionImporter.ImportAsync(
            new SharedPromotionImportRequest(package, bootstrap, bindings, TenantA),
            new EnginePortalConfigurationTarget(DependencyInjectionSetup.BuildServiceProvider(),
                () => PortalDataSource.WithAccessToken(Client(portal), token, SystemExecutionContext.Instance.Logger),
                new ImportSecrets()),
            new PortalTenantConnectionAliases(Client(portal), token),
            store, store, store);

    /// <summary>An Enterprise (single-tenant) deployment's Portal bootstrap and Orchestrator package.</summary>
    private async Task<(string Bootstrap, OrchestratorPromotionPackageService.Package Package)> EnterpriseSourceAsync()
    {
        var options = new DbContextOptionsBuilder<PortalDbContext>()
            .UseSqlite($"Data Source={Path.Combine(_root, "enterprise-portal.db")}").Options;
        await using var portalDb = new PortalDbContext(options);
        await portalDb.Database.MigrateAsync();
        await SeedPortalTenantAsync(portalDb, EnterpriseTenant, 101, 201, 301, MarkerA);
        var scope = new DatasetTenantScope(new PortalConfig());
        var bootstrap = (await new ConfigurationExportService(portalDb, scope,
            new PortalTenantCatalogScope(portalDb, scope)).GenerateAsync()).Script;

        var source = new SQLiteJobHistoryStore(Path.Combine(_root, "enterprise-orchestrator.db"));
        await source.InitializeAsync();
        await source.SaveJobAsync(new JobDefinition($"{MarkerA}-load", $"RUN SCRIPT 'pipelines/{MarkerA}.etlsql';",
            1, "HOUR", null, null, null, CreatedBy: "alpha-admin"));
        await source.SaveScheduleAsync(new ScheduleDefinition($"{MarkerA}-nightly", "0 2 * * *", "UTC"));
        await source.SaveNotificationAsync(new NotificationDefinition(
            $"{MarkerA}-alert", $"SHARED:{AlphaConnection}", "ops@example.test"));
        var package = await OrchestratorPromotionPackageService.ExportAsync(source, source, source);
        return (bootstrap, package);
    }

    /// <summary>
    /// Provisions A through the lifecycle saga, which also provisions it on the Orchestrator, then
    /// gives A an administrator and B an administrator, group, folder and connection.
    /// Returns A's administrator token.
    /// </summary>
    private static async Task<string> ProvisionTenantAAndSeedBAsync(SharedPortalFactory portal, HttpClient orchestrator)
    {
        using var scope = portal.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PortalDbContext>();
        var config = scope.ServiceProvider.GetRequiredService<PortalConfig>();
        var now = DateTimeOffset.UtcNow;
        var grant = PlatformAccessGrant.Issue(TenantA, "platform-operator", "change-sa08", "SA08 promotion", now.AddHours(1), now);
        var provisioned = await new SharedTenantLifecycleService(db, config, new OrchestratorLifecycle(orchestrator))
            .ApplyAsync(new SharedTenantLifecycleAuthority(
                SharedTenantLifecycleKind.Provision, TenantContext.FromPlatformGrant(grant, now),
                grant.OperatorPrincipal, grant.AuthorizationReference, grant.Reason, grant.ExpiresUtc,
                "release-1", 3, 2048, 4,
                IdentityAuthority: new SharedIdentityAuthorityDefinition(
                    "alpha.example.test", "example.test", "https://id.example.test/alpha", "alpha-client",
                    "SECRET:alpha-oidc")), execute: true, now);
        Assert.Equal("Completed", provisioned.Status);

        var adminRole = await db.Roles.SingleAsync(role => role.Name == "Admin");
        var aAdmin = User(TenantA, "alpha-admin");
        var bAdmin = User(TenantB, "beta-admin");
        db.Users.AddRange(aAdmin, bAdmin);
        await db.SaveChangesAsync();
        db.UserRoles.AddRange(
            new Microsoft.AspNetCore.Identity.IdentityUserRole<int> { UserId = aAdmin.Id, RoleId = adminRole.Id },
            new Microsoft.AspNetCore.Identity.IdentityUserRole<int> { UserId = bAdmin.Id, RoleId = adminRole.Id });
        db.Groups.Add(new ETL_SQL.Portal.Data.Group { TenantId = TenantB, Name = $"{MarkerB}-group" });
        db.PortalSharedConnections.Add(new PortalSharedConnection
        {
            TenantId = TenantB,
            Alias = BetaConnection,
            ConnectorType = "MSSQL",
            OptionsJson = "{}"
        });
        await db.SaveChangesAsync();
        db.Folders.Add(new Folder { TenantId = TenantB, Name = $"{MarkerB}-folder", Path = $"/{MarkerB}-folder", OwnerId = bAdmin.Id });
        await db.SaveChangesAsync();

        return new TokenService(config).GenerateJwt(aAdmin, ["Admin"],
            tenantContext: TenantContext.FromVerifiedCredential(TenantA));
    }

    /// <summary>Report content travels separately from configuration; the operator places it.</summary>
    private static void PlaceReportScript(SharedPortalFactory portal)
    {
        var path = Path.Combine(portal.TempDir, "scripts", TenantA, MarkerA, "report.rptsql");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, $"-- {MarkerA}\nSELECT 1 AS Value;");
    }

    private static Dictionary<string, string> PasswordBindings(string bootstrap) =>
        PasswordPlaceholder().Matches(bootstrap).Select(m => m.Groups[1].Value).Distinct()
            .ToDictionary(name => "SECRET:" + name, name => "SECRET:imported-" + name.ToLowerInvariant(),
                StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex(@"'\$\{(PORTAL_USER_[A-Z0-9_]+_PASSWORD)\}'")]
    private static partial Regex PasswordPlaceholder();

    private static async Task<HttpResponseMessage> EnableAsync(HttpClient client, OrchestratorCaller caller, JobDefinition job)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, $"/api/scheduled-jobs/{Uri.EscapeDataString(job.Name)}")
        {
            Content = JsonContent.Create(new { isEnabled = true })
        };
        request.Headers.IfMatch.Add(new System.Net.Http.Headers.EntityTagHeaderValue($"\"{job.Version}\""));
        return await SendAsAsync(client, caller, request);
    }

    private static OrchestratorCaller Caller(string tenant, string subject) =>
        new("user", subject, subject, ["Admin"], [], tenant, ["orchestrator.admin"], []);

    private static Task<HttpResponseMessage> SendAsAsync(HttpClient client, OrchestratorCaller caller, HttpRequestMessage request)
    {
        request.Headers.Add("X-Orchestrator-Key", OrchestratorKey);
        request.Headers.Add(OrchestratorIdentityAssertion.HeaderName,
            OrchestratorIdentityAssertion.Create(caller, OrchestratorWebFactory.IdentitySecret));
        return client.SendAsync(request);
    }

    /// <summary>The saga's Orchestrator half: the real lifecycle endpoint, called as platform automation.</summary>
    private sealed class OrchestratorLifecycle(HttpClient client) : ISharedTenantLifecycleOrchestratorClient
    {
        public async Task<HttpResponseMessage?> ApplySharedTenantLifecycleAsync(
            TenantContext platformTenant, SharedTenantLifecycleCommand command, CancellationToken cancellationToken = default)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/api/platform/shared-tenants/lifecycle")
            {
                Content = JsonContent.Create(new
                {
                    command.OperationId,
                    Kind = command.Kind.ToString(),
                    command.AuthorizationReference,
                    command.TargetRelease,
                    command.MaxConcurrentJobs,
                    command.MaxStorageMb,
                    command.MaxReportSessions
                })
            };
            return await SendAsAsync(client,
                new OrchestratorCaller("platform", "platform-operator", "Platform operator", ["PlatformLifecycle"], [],
                    platformTenant.Tenant.Value), request);
        }
    }

    private sealed class ImportSecrets : ISecretProvider
    {
        public string ProviderName => "test";

        public Task<SecretResolutionResult> ResolveAsync(string name, CancellationToken ct = default) =>
            Task.FromResult(new SecretResolutionResult(name, $"Imported@{name.Length}x9!", ProviderName));
    }

    private static HttpClient Client(SharedPortalFactory factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://shared.portal.test/")
        });

    private static PortalUser User(string tenant, string username) => new()
    {
        TenantId = tenant,
        UserName = username,
        NormalizedUserName = username.ToUpperInvariant(),
        Email = username + "@example.test",
        NormalizedEmail = (username + "@example.test").ToUpperInvariant(),
        SecurityStamp = Guid.NewGuid().ToString("N"),
        IsActive = true
    };

    private static async Task<string> PortalSnapshotAsync(SharedPortalFactory factory, string tenant)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PortalDbContext>();
        var users = await db.Users.IgnoreQueryFilters().Where(u => u.TenantId == tenant)
            .OrderBy(u => u.Id).Select(u => $"{u.Id}:{u.UserName}").ToListAsync();
        var groups = await db.Groups.IgnoreQueryFilters().Where(g => g.TenantId == tenant)
            .OrderBy(g => g.Id).Select(g => $"{g.Id}:{g.Name}").ToListAsync();
        var folders = await db.Folders.IgnoreQueryFilters().Where(f => f.TenantId == tenant)
            .OrderBy(f => f.Id).Select(f => $"{f.Id}:{f.Path}").ToListAsync();
        var reports = await db.Reports.IgnoreQueryFilters().Where(r => r.TenantId == tenant)
            .OrderBy(r => r.Id).Select(r => $"{r.Id}:{r.Name}").ToListAsync();
        var connections = await db.PortalSharedConnections.IgnoreQueryFilters().Where(c => c.TenantId == tenant)
            .OrderBy(c => c.Alias).Select(c => c.Alias).ToListAsync();
        return string.Join("|", users.Concat(groups).Concat(folders).Concat(reports).Concat(connections));
    }

    private static async Task<string> OrchestratorSnapshotAsync(SQLiteJobHistoryStore store, string tenant)
    {
        var jobs = (await store.GetAllJobsAsync()).Where(j => j.TenantId == tenant)
            .Select(j => $"job:{j.Name}:{j.Script}:{j.IsEnabled}:{j.Version}");
        var schedules = (await store.GetSchedulesAsync(int.MaxValue)).Where(s => s.TenantId == tenant)
            .Select(s => $"schedule:{s.Name}:{s.Version}");
        var notifications = (await store.GetNotificationsAsync(int.MaxValue)).Where(n => n.TenantId == tenant)
            .Select(n => $"notification:{n.Name}:{n.ConnectionName}:{n.Version}");
        return string.Join("|", jobs.Concat(schedules).Concat(notifications).Order(StringComparer.Ordinal));
    }
}
