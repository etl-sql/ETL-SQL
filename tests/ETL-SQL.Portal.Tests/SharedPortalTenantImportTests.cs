using ETL_SQL.App;
using ETL_SQL.App.Portability;
using ETL_SQL.Core.Common;
using ETL_SQL.Connectors.Portal;
using ETL_SQL.Core.Multitenancy;
using ETL_SQL.Core.Portability;
using ETL_SQL.Orchestrator.Storage;
using ETL_SQL.Portal.Data;
using ETL_SQL.Portal.Services;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static ETL_SQL.Tests.Portability.SharedTenantSeed;
using Target = ETL_SQL.Orchestrator.Storage.OrchestratorPromotionPackageService.ImportTarget;

namespace ETL_SQL.Portal.Tests;

/// <summary>
/// SA35 — the Portal half of a tenant import into a live Shared Portal. A Shared Portal refuses
/// password sign-in, so the importer signs in with a tenant administrator's access token
/// (<c>PortalDataSource.WithAccessToken</c>, <c>ETLSQL_PORTAL_IMPORT_TOKEN</c>). This reruns SA09's
/// round trip with the real engine target: tenant A's bundle lands in A′ on an in-process Shared
/// Portal and Orchestrator store that already serve B, and B is unchanged.
/// </summary>
[Trait("Category", "DeploymentProfile")]
public sealed class SharedPortalTenantImportTests : IDisposable
{
    private const string TenantA = "tenant-alpha";
    private const string TenantAPrime = "tenant-alpha-prime";
    private const string TenantB = "tenant-beta";
    private const string MarkerA = "alpha-portal-marker";
    private const string MarkerB = "beta-portal-marker";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"shared-portal-import-{Guid.NewGuid():N}");

    public SharedPortalTenantImportTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task ABundleImportsIntoATenantOnALiveSharedPortalWithThatTenantsToken()
    {
        var (bundle, keys) = await ComposeTenantABundleAsync();

        using var target = new SharedPortalFactory();
        _ = target.CreateClient();
        var aPrimeToken = await SeedTargetAsync(target);
        var bBefore = await PortalSnapshotAsync(target, TenantB);

        // Report content is copied separately from configuration (the export header says so); the
        // operator places it in the target tenant's script root before the bootstrap publishes it.
        var reportScript = Path.Combine(target.TempDir, "scripts", TenantAPrime, MarkerA, "report.rptsql");
        Directory.CreateDirectory(Path.GetDirectoryName(reportScript)!);
        await File.WriteAllTextAsync(reportScript, $"-- {MarkerA}\nSELECT 1 AS Value;");

        var store = new SQLiteJobHistoryStore(Path.Combine(_root, "store2-orchestrator.db"));
        await store.InitializeAsync();
        await SeedOrchestratorTenantAsync(store, TenantB, MarkerB);

        var preflight = await TenantPortabilityInspector.PreflightAsync(bundle, keys.OperatorPub, true);
        var bindings = preflight.RequiredBindings.ToDictionary(
            b => b.LogicalId,
            b => b.LogicalId.StartsWith("SECRET:", StringComparison.OrdinalIgnoreCase)
                ? "SECRET:imported-" + b.LogicalId["SECRET:".Length..].ToLowerInvariant()
                : b.LogicalId,
            StringComparer.Ordinal);

        var result = await TenantBundleImporter.ImportAsync(bundle,
            new TenantImportOptions(bindings, keys.OperatorPub, RequireSignature: true, keys.TenantPriv),
            PortalTarget(target, aPrimeToken),
            new OrchestratorPackageTarget(store, store, store,
                Target.For(TenantContext.FromHostConfiguration(TenantAPrime))));

        Assert.True(result.Applied, result.RefusalReason);

        // The Portal half landed in A′, the tenant the token was issued for.
        using (var scope = target.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PortalDbContext>();
            var folder = await db.Folders.IgnoreQueryFilters().SingleAsync(f => f.Name == $"{MarkerA}-folder");
            var owner = await db.Users.IgnoreQueryFilters().SingleAsync(u => u.Id == folder.OwnerId);
            Assert.Equal(TenantAPrime, owner.TenantId);
            Assert.Equal(TenantAPrime,
                (await db.Groups.IgnoreQueryFilters().SingleAsync(g => g.Name == $"{MarkerA}-group")).TenantId);
            Assert.False(await db.Users.IgnoreQueryFilters().AnyAsync(u => u.UserName!.Contains(MarkerA) && u.TenantId != TenantAPrime));
            Assert.False(await db.Groups.IgnoreQueryFilters().AnyAsync(g => g.Name.Contains(MarkerA) && g.TenantId != TenantAPrime));

            // The imported user's password is the resolved secret, never the reference text.
            var users = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Identity.UserManager<PortalUser>>();
            var imported = await db.Users.IgnoreQueryFilters().SingleAsync(u => u.UserName == $"{MarkerA}-user");
            var reference = bindings.Single(b => b.Key.StartsWith("SECRET:PORTAL_USER_", StringComparison.Ordinal)).Value;
            Assert.True(await users.CheckPasswordAsync(imported, ImportSecrets.ValueFor(reference["SECRET:".Length..])));
            Assert.False(await users.CheckPasswordAsync(imported, reference));
        }

        // The Orchestrator half landed in the same tenant, disabled.
        var job = (await store.GetJobAsync(TenantAPrime, $"{MarkerA}-load"))!;
        Assert.False(job.IsEnabled);

        // B is unchanged on both stores.
        Assert.Equal(bBefore, await PortalSnapshotAsync(target, TenantB));
        Assert.NotNull(await store.GetJobAsync(TenantB, $"{MarkerB}-load"));
    }

    private static EnginePortalConfigurationTarget PortalTarget(SharedPortalFactory factory, string token) =>
        new(DependencyInjectionSetup.BuildServiceProvider(),
            () => PortalDataSource.WithAccessToken(Client(factory), token, SystemExecutionContext.Instance.Logger),
            new ImportSecrets());

    /// <summary>The target host's secret store: each reference resolves to a policy-compliant password.</summary>
    private sealed class ImportSecrets : ETL_SQL.Core.Governance.ISecretProvider
    {
        public string ProviderName => "test";

        public static string ValueFor(string name) => $"Imported@{name.Length}x9!";

        public Task<ETL_SQL.Core.Governance.SecretResolutionResult> ResolveAsync(string name, CancellationToken ct = default) =>
            Task.FromResult(new ETL_SQL.Core.Governance.SecretResolutionResult(name, ValueFor(name), ProviderName));
    }

    private static HttpClient Client(SharedPortalFactory factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://shared.portal.test/")
        });

    private async Task<(string Bundle, (string TenantPub, string TenantPriv, string OperatorPub, string OperatorPriv) Keys)>
        ComposeTenantABundleAsync()
    {
        var keys = await KeysAsync(_root);
        var options = new DbContextOptionsBuilder<PortalDbContext>()
            .UseSqlite($"Data Source={Path.Combine(_root, "store1-portal.db")}").Options;
        await using var portalDb = new PortalDbContext(options);
        await portalDb.Database.MigrateAsync();
        await SeedPortalTenantAsync(portalDb, TenantA, 101, 201, 301, MarkerA);
        await SeedPortalTenantAsync(portalDb, TenantB, 102, 202, 302, MarkerB);

        var orchestrator = new SQLiteJobHistoryStore(Path.Combine(_root, "store1-orchestrator.db"));
        await orchestrator.InitializeAsync();
        await SeedOrchestratorTenantAsync(orchestrator, TenantA, MarkerA);
        await SeedOrchestratorTenantAsync(orchestrator, TenantB, MarkerB);

        var config = new PortalConfig { SharedTenancy = { Enabled = true } };
        var scope = new DatasetTenantScope(config, TenantContext.FromVerifiedCredential(TenantA));
        var export = await new ConfigurationExportService(portalDb, scope,
            new PortalTenantCatalogScope(portalDb, scope)).GenerateAsync();
        var package = await OrchestratorPromotionPackageService.ExportAsync(
            TenantContext.FromVerifiedCredential(TenantA), orchestrator, orchestrator, orchestrator);

        var bundle = Path.Combine(_root, "bundle");
        await TenantBundleComposer.ComposeAsync(new ExportedPortal(export, TenantA),
            new TenantBundleCompositionRequest(
                bundle, "shared-portal-import-1", DateTimeOffset.Parse("2026-11-30T12:00:00Z"),
                "0.24.0", "SaaS", TenantA, "consistency-shared-portal-import-1",
                ArtifactFiles: [],
                OrchestratorPackage: package,
                RecipientPublicKeyFile: keys.TenantPub,
                SigningPrivateKeyFile: keys.OperatorPriv));
        return (bundle, keys);
    }

    /// <summary>A′ has only its administrator; B has its own administrator, group and folder.</summary>
    private static async Task<string> SeedTargetAsync(SharedPortalFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PortalDbContext>();
        var adminRole = await db.Roles.SingleAsync(role => role.Name == "Admin");
        var aPrimeAdmin = User(TenantAPrime, "alpha-prime-admin");
        var bAdmin = User(TenantB, "beta-admin");
        db.Users.AddRange(aPrimeAdmin, bAdmin);
        await db.SaveChangesAsync();
        db.UserRoles.AddRange(
            new Microsoft.AspNetCore.Identity.IdentityUserRole<int> { UserId = aPrimeAdmin.Id, RoleId = adminRole.Id },
            new Microsoft.AspNetCore.Identity.IdentityUserRole<int> { UserId = bAdmin.Id, RoleId = adminRole.Id });
        var bGroup = new Group { TenantId = TenantB, Name = $"{MarkerB}-group" };
        db.Groups.Add(bGroup);
        await db.SaveChangesAsync();
        db.Folders.Add(new Folder { TenantId = TenantB, Name = $"{MarkerB}-folder", Path = $"/{MarkerB}-folder", OwnerId = bAdmin.Id });
        await db.SaveChangesAsync();

        var tokens = new TokenService(scope.ServiceProvider.GetRequiredService<PortalConfig>());
        return tokens.GenerateJwt(aPrimeAdmin, ["Admin"], tenantContext: TenantContext.FromVerifiedCredential(TenantAPrime));
    }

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
            .OrderBy(u => u.Id).Select(u => $"{u.Id}:{u.UserName}:{u.IsActive}").ToListAsync();
        var userIds = await db.Users.IgnoreQueryFilters().Where(u => u.TenantId == tenant).Select(u => u.Id).ToListAsync();
        var groups = await db.Groups.IgnoreQueryFilters().Where(g => g.TenantId == tenant)
            .OrderBy(g => g.Id).Select(g => $"{g.Id}:{g.Name}").ToListAsync();
        var folders = await db.Folders.IgnoreQueryFilters().Where(f => userIds.Contains(f.OwnerId))
            .OrderBy(f => f.Id).Select(f => $"{f.Id}:{f.Name}:{f.Path}").ToListAsync();
        var reports = await db.Reports.IgnoreQueryFilters().Where(r => r.TenantId == tenant)
            .OrderBy(r => r.Id).Select(r => $"{r.Id}:{r.Name}").ToListAsync();
        var connections = await db.PortalSharedConnections.IgnoreQueryFilters().Where(c => c.TenantId == tenant)
            .OrderBy(c => c.Alias).Select(c => c.Alias).ToListAsync();
        return string.Join("|", users.Concat(groups).Concat(folders).Concat(reports).Concat(connections));
    }

    private sealed class SharedPortalFactory : PortalWebFactory
    {
        protected override void CustomizeConfiguration(Dictionary<string, string?> settings) =>
            settings["Portal:SharedTenancy:Enabled"] = "true";

        protected override void CustomizePortalConfig(PortalConfig config) =>
            config.SharedTenancy.Enabled = true;

        protected override void CustomizeServices(IServiceCollection services)
        {
            services.RemoveAll<TenantContext>();
            services.AddScoped<TenantContext>(sp =>
                sp.GetRequiredService<RequestTenantContextAccessor>().RequireCurrent());
        }
    }
}
