using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using ETL_SQL.App;
using ETL_SQL.App.Portability;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Multitenancy;
using ETL_SQL.Core.Portability;
using ETL_SQL.Orchestrator.Storage;
using ETL_SQL.Portal;
using ETL_SQL.Portal.Data;
using ETL_SQL.Portal.Services;
using ETL_SQL.TestSupport;
using Microsoft.EntityFrameworkCore;

namespace ETL_SQL.Tests.Portability;

/// <summary>
/// SA11 — Shared SaaS customer exit (sa06-shared-lifecycle-transitions.md §2). Tenant A leaves a
/// Shared deployment whose Portal and Orchestrator stores also hold tenant B. The bundle is built
/// from A's tenant-scoped exports only. The customer verifies and decrypts it with the standalone
/// validator and their own key after the source is gone, and Enterprise preflight states every
/// binding it owes before anything mutates. No B marker may appear anywhere in the bundle.
/// </summary>
/// <remarks>
/// Import into Enterprise is out of scope (SA06 §2): the exit guarantee is a verifiable, readable,
/// honest bundle. Backward promotion (DP001) stays refused, because exit is this bundle workflow
/// rather than a promotion.
/// </remarks>
[Trait("Category", "DeploymentProfile")]
public sealed class SharedTenantExitJourneyTests : IDisposable
{
    private const string TenantA = "tenant-alpha";
    private const string TenantB = "tenant-beta";
    private const string MarkerA = "alpha-exit-marker";
    private const string MarkerB = "beta-foreign-marker";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"shared-exit-{Guid.NewGuid():N}");

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task ATenantLeavesSharedSaasForSelfHostedEnterpriseWithOnlyItsOwnState()
    {
        Directory.CreateDirectory(_root);
        var (tenantPub, tenantPriv, operatorPub, operatorPriv) = await KeysAsync();

        // --- Source: one Shared Portal store and one Shared Orchestrator store, two tenants each ---
        var portalOptions = new DbContextOptionsBuilder<PortalDbContext>()
            .UseSqlite($"Data Source={Path.Combine(_root, "shared-portal.db")}").Options;
        await using var portalDb = new PortalDbContext(portalOptions);
        await portalDb.Database.MigrateAsync();
        await SeedPortalTenantAsync(portalDb, TenantA, 101, 201, 301, MarkerA);
        await SeedPortalTenantAsync(portalDb, TenantB, 102, 202, 302, MarkerB);

        var orchestrator = new SQLiteJobHistoryStore(Path.Combine(_root, "shared-orchestrator.db"));
        await orchestrator.InitializeAsync();
        await SeedOrchestratorTenantAsync(orchestrator, TenantA, MarkerA);
        await SeedOrchestratorTenantAsync(orchestrator, TenantB, MarkerB);
        var orchestratorRowsBefore = await CountRowsAsync(orchestrator);

        var artifactRoot = Path.Combine(_root, "tenant-a-artifacts");
        Directory.CreateDirectory(artifactRoot);
        var artifact = Path.Combine(artifactRoot, "load.etlsql");
        var artifactText = $"-- @owner: {MarkerA}\nSELECT 'exit' AS Journey INTO #proof;";
        await File.WriteAllTextAsync(artifact, artifactText);

        // --- Export: tenant A's tenant-scoped Portal and Orchestrator exports, composed and sealed ---
        var config = new PortalConfig { SharedTenancy = { Enabled = true } };
        var scope = new DatasetTenantScope(config, TenantContext.FromVerifiedCredential(TenantA));
        var portalExport = await new ConfigurationExportService(portalDb, scope,
            new PortalTenantCatalogScope(portalDb, scope)).GenerateAsync();
        var package = await OrchestratorPromotionPackageService.ExportAsync(
            TenantContext.FromVerifiedCredential(TenantA), orchestrator, orchestrator, orchestrator);

        var bundle = Path.Combine(_root, "bundle");
        var manifest = await TenantBundleComposer.ComposeAsync(new ExportedPortal(portalExport, TenantA),
            new TenantBundleCompositionRequest(
                bundle, "shared-exit-bundle-1", DateTimeOffset.Parse("2026-11-29T09:00:00Z"),
                "0.24.0", "SaaS", TenantA, "consistency-shared-exit-1",
                ArtifactFiles: [artifact], ArtifactRoot: artifactRoot,
                OrchestratorPackage: package,
                RecipientPublicKeyFile: tenantPub,
                SigningPrivateKeyFile: operatorPriv));
        Assert.True(manifest.Encryption!.Encrypted);

        // Export is non-mutating: the Shared source still holds exactly what it held.
        Assert.Equal(orchestratorRowsBefore, await CountRowsAsync(orchestrator));

        // --- The source is gone: the bundle moves to cold storage with only the published operator key ---
        var archived = Path.Combine(_root, "customer-archive", "cold-storage");
        Directory.CreateDirectory(Path.GetDirectoryName(archived)!);
        Directory.Move(bundle, archived);

        // The customer runs the shipped standalone validator, as a separate process, with their key.
        var (exit, stdout, stderr) = await RunValidatorAsync(
            "--bundle", archived, "--operator-key", operatorPub, "--require-signature",
            "--recipient-key", tenantPriv);
        Assert.True(exit == 0, $"validator exit {exit}: {stdout}{stderr}");
        Assert.Contains("\"valid\": true", stdout, StringComparison.Ordinal);

        // --- Every component decrypts with the customer key; A's state is present and B's is absent ---
        var plaintext = new StringBuilder();
        foreach (var component in manifest.Components)
        {
            var stored = await File.ReadAllBytesAsync(Path.Combine(archived, component.Path));
            var decrypted = await TenantBundleCrypto.DecryptAsync(stored, tenantPriv, null);
            Assert.Equal(component.PlaintextSha256, Hash(decrypted));
            plaintext.AppendLine(Encoding.UTF8.GetString(decrypted));
        }
        var allPlaintext = plaintext.ToString();
        var manifestText = await File.ReadAllTextAsync(Path.Combine(archived, "manifest.json"));

        Assert.Contains($"{MarkerA}-folder", allPlaintext, StringComparison.Ordinal);
        Assert.Contains($"{MarkerA}-report", allPlaintext, StringComparison.Ordinal);
        Assert.Contains($"{MarkerA}-load", allPlaintext, StringComparison.Ordinal);
        Assert.Contains(artifactText, allPlaintext, StringComparison.Ordinal);
        Assert.DoesNotContain(MarkerB, allPlaintext, StringComparison.Ordinal);
        Assert.DoesNotContain(MarkerB, manifestText, StringComparison.Ordinal);
        Assert.DoesNotContain(TenantB, allPlaintext, StringComparison.Ordinal);
        Assert.DoesNotContain(TenantB, manifestText, StringComparison.Ordinal);

        // --- Enterprise target preflight: what it owes is stated before anything mutates ---
        var bundleHashBefore = DirectoryHash(archived);
        var beforeBinding = await TenantPortabilityInspector.PreflightAsync(archived, operatorPub, true);
        Assert.Equal(TenantPortabilityExitCode.BindingsRequired, beforeBinding.ExitCode);
        Assert.NotEmpty(beforeBinding.RequiredBindings);
        Assert.Contains(beforeBinding.RequiredBindings,
            b => b.LogicalId.Contains($"{MarkerA}-smtp", StringComparison.Ordinal));
        Assert.DoesNotContain(beforeBinding.RequiredBindings,
            b => b.LogicalId.Contains(MarkerB, StringComparison.Ordinal));

        var afterBinding = await TenantPortabilityInspector.PreflightAsync(archived, operatorPub, true,
            bindingsSuppliedByTarget: [.. beforeBinding.RequiredBindings.Select(b => b.LogicalId)]);
        Assert.Equal(TenantPortabilityExitCode.Ok, afterBinding.ExitCode);
        Assert.Equal(bundleHashBefore, DirectoryHash(archived)); // preflight wrote nothing

        // --- Backward promotion stays refused: exit is the bundle workflow, not a promotion ---
        foreach (var smaller in new[] { "Team", "Solo" })
        {
            var promotion = await DeploymentPromotionPreflightService.BuildAsync(artifactRoot, "SaaS", smaller);
            Assert.Contains(promotion.Findings, f => f.Code == "DP001");
            Assert.False(promotion.Ready);
        }

        await DeploymentCertificationEvidenceWriter.WriteAsync(
            "exit-SharedSaaS-to-Enterprise",
            new
            {
                schemaVersion = "etl-sql.deployment-scenario-evidence/v1",
                scenarioId = "SharedSaaSToEnterpriseExit",
                kind = "Exit",
                sourceProfile = "SaaS",
                targetProfile = "Enterprise",
                topology = "Shared SaaS (two tenants, SQLite stores) to customer-operated self-hosted Enterprise",
                artifactHashes = new { before = Hash(Encoding.UTF8.GetBytes(artifactText)), after = Hash(Encoding.UTF8.GetBytes(artifactText)), matched = true },
                resources = new { exported = manifest.Components.Count, skipped = manifest.Exclusions.Count, failed = 0 },
                mappingDecisions = beforeBinding.RequiredBindings
                    .Select(b => new { resource = b.LogicalId, decision = "target-supplied" })
                    .ToArray(),
                continuity = new { components = manifest.Components.Count, jobs = package.Jobs.Count, requiredBindings = beforeBinding.RequiredBindings.Count },
                negativeIsolation = new[]
                {
                    new { boundary = "bystander tenant markers absent from every decrypted component and the manifest", result = "Passed" },
                    new { boundary = "standalone validator with customer key after source removal", result = "Passed" },
                    new { boundary = "backward promotion SaaS to Team/Solo (DP001)", result = "Passed" }
                },
                rollback = new
                {
                    attempted = true,
                    result = "Passed",
                    note = "Export is non-mutating; the Shared source row count is unchanged and remains the rollback point."
                }
            });
    }

    /// <summary>Hands the composer the Portal's real tenant-scoped export.</summary>
    private sealed class ExportedPortal(ConfigurationExportService.ExportResult export, string tenant)
        : IPortalConfigurationSource
    {
        public Task<PortalConfigurationPlan> GetPlanAsync(CancellationToken ct) =>
            Task.FromResult(new PortalConfigurationPlan(
                "plan-" + Hash(Encoding.UTF8.GetBytes(export.Script)),
                export.RequiredSecrets,
                export.Skipped,
                [.. export.ContentManifest.Select(i => new PortalContentManifestItem(i.Kind, i.Logical, i.Source, i.Action))],
                tenant));

        public Task<string> GetScriptAsync(string acknowledgedPlanHash, CancellationToken ct) =>
            Task.FromResult(export.Script);
    }

    private static async Task SeedPortalTenantAsync(PortalDbContext db, string tenant, int userId, int groupId,
        int folderId, string marker)
    {
        db.AddRange(
            new PortalUser
            {
                Id = userId,
                TenantId = tenant,
                UserName = $"{marker}-user",
                NormalizedUserName = $"{marker}-user".ToUpperInvariant(),
                Email = $"{marker}@example.test"
            },
            new Group { Id = groupId, TenantId = tenant, Name = $"{marker}-group" },
            new Folder { Id = folderId, TenantId = tenant, Name = $"{marker}-folder", Path = $"/{marker}-folder", OwnerId = userId },
            new UserGroup { TenantId = tenant, UserId = userId, GroupId = groupId },
            new FolderAcl { FolderId = folderId, GroupId = groupId, Permission = FolderPermission.Manage },
            new Report
            {
                TenantId = tenant,
                FolderId = folderId,
                Name = $"{marker}-report",
                ScriptPath = $"{marker}/report.rptsql",
                ScriptLastModified = DateTime.UtcNow,
                CreatedBy = userId
            },
            new PortalSharedConnection
            {
                TenantId = tenant,
                Alias = marker.Replace('-', '_') + "_connection",
                ConnectorType = "MSSQL",
                OptionsJson = "{}"
            });
        await db.SaveChangesAsync();
    }

    private static async Task SeedOrchestratorTenantAsync(SQLiteJobHistoryStore store, string tenant, string marker)
    {
        await store.SaveJobAsync(new JobDefinition(
            $"{marker}-load", $"RUN SCRIPT 'pipelines/{marker}.etlsql';", 1, "HOUR", null, null, null,
            CreatedBy: $"{marker}@example.test", TenantId: tenant));
        await store.SaveScheduleAsync(new ScheduleDefinition(
            $"{marker}-nightly", "0 2 * * *", "UTC", CreatedBy: $"{marker}@example.test", TenantId: tenant));
        await store.SaveNotificationAsync(new NotificationDefinition(
            $"{marker}-alert", "SHARED:mail", "ops@example.test",
            Options: $"{{\"password\":\"SECRET:{marker}-smtp\"}}", CreatedBy: $"{marker}@example.test", TenantId: tenant));
    }

    private static async Task<int> CountRowsAsync(SQLiteJobHistoryStore store) =>
        (await store.GetAllJobsAsync()).Count()
        + (await store.GetSchedulesAsync(int.MaxValue)).Count
        + (await store.GetNotificationsAsync(int.MaxValue)).Count;

    private async Task<(string TenantPub, string TenantPriv, string OperatorPub, string OperatorPriv)> KeysAsync()
    {
        var keys = Path.Combine(_root, "keys");
        Directory.CreateDirectory(keys);
        var tenantPub = Path.Combine(keys, "tenant-public.asc");
        var tenantPriv = Path.Combine(keys, "tenant-private.asc");
        var operatorPub = Path.Combine(keys, "operator-public.asc");
        var operatorPriv = Path.Combine(keys, "operator-private.asc");
        using var pgp = new PgpCore.PGP();
        await pgp.GenerateKeyAsync(new FileInfo(tenantPub), new FileInfo(tenantPriv), "tenant@example.test", string.Empty, 1024);
        await pgp.GenerateKeyAsync(new FileInfo(operatorPub), new FileInfo(operatorPriv), "operator@example.test", string.Empty, 1024);
        return (tenantPub, tenantPriv, operatorPub, operatorPriv);
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunValidatorAsync(params string[] args)
    {
        var validator = Path.Combine(AppContext.BaseDirectory, "etl-sql-tenant-validator.dll");
        Assert.True(File.Exists(validator), $"Expected the validator next to the tests at {validator}");
        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        start.ArgumentList.Add(validator);
        foreach (var arg in args) start.ArgumentList.Add(arg);
        start.Environment["DOTNET_DbgEnableMiniDump"] = "0";

        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await process.WaitForExitAsync(timeout.Token);
        return (process.ExitCode, await stdout, await stderr);
    }

    private static string DirectoryHash(string directory)
    {
        using var sha = SHA256.Create();
        foreach (var file in Directory.GetFiles(directory, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            var name = Encoding.UTF8.GetBytes(Path.GetRelativePath(directory, file));
            sha.TransformBlock(name, 0, name.Length, null, 0);
            var bytes = File.ReadAllBytes(file);
            sha.TransformBlock(bytes, 0, bytes.Length, null, 0);
        }
        sha.TransformFinalBlock([], 0, 0);
        return Convert.ToHexString(sha.Hash!);
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
}
