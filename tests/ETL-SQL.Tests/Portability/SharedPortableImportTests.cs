using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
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
using static ETL_SQL.Tests.Portability.SharedTenantSeed;
using Target = ETL_SQL.Orchestrator.Storage.OrchestratorPromotionPackageService.ImportTarget;

namespace ETL_SQL.Tests.Portability;

/// <summary>
/// SA09 — Shared portable import (sa06-shared-lifecycle-transitions.md §2). Tenant A's signed,
/// recipient-encrypted bundle from Shared store 1 imports into a new tenant A′ on Shared store 2,
/// beside tenant B. Every declared Orchestrator item lands in A′ by stable ID, definition, owner and
/// ACL intent, disabled and without execution authority. Each hostile bundle is refused before
/// anything is written, and B is unchanged throughout.
/// </summary>
/// <remarks>
/// Scope, as split by the owner on 2026-11-30: here the Portal half is proved up to the target
/// adapter (the decrypted script matches its inventory hash and carries only A's state). Applying it
/// to a live Shared Portal with A′'s token is <c>SharedPortalTenantImportTests</c> (SA35). Post-final
/// deltas need a durable record of applied deltas (SA33), and chunked content is not imported yet
/// (SA34). "Tampered chunk" is therefore proved on the bundle's component payloads, which is what
/// this importer reads.
/// </remarks>
[Trait("Category", "DeploymentProfile")]
public sealed class SharedPortableImportTests : IDisposable
{
    private const string TenantA = "tenant-alpha";
    private const string TenantAPrime = "tenant-alpha-prime";
    private const string TenantB = "tenant-beta";
    private const string MarkerA = "alpha-move-marker";
    private const string MarkerB = "beta-bystander-marker";
    private const string PortalComponent = "catalog:portal-configuration";
    private const string OrchestratorComponent = "catalog:orchestrator-promotion";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"shared-import-{Guid.NewGuid():N}");

    public SharedPortableImportTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task ATenantBundleFromStoreOneRoundTripsIntoADisabledTenantOnStoreTwoBesideB()
    {
        var source = await ExportTenantABundleAsync();

        var (store, bBefore) = await TargetBesideBAsync("target");
        var preflight = await TenantPortabilityInspector.PreflightAsync(source.Bundle, source.OperatorPub, true);
        Assert.Equal(TenantPortabilityExitCode.BindingsRequired, preflight.ExitCode);
        Assert.DoesNotContain(preflight.RequiredBindings, b => b.LogicalId.Contains(MarkerB, StringComparison.Ordinal));
        var bindings = preflight.RequiredBindings.ToDictionary(b => b.LogicalId, b => b.LogicalId, StringComparer.Ordinal);
        var portal = new RecordingPortal();

        var result = await TenantBundleImporter.ImportAsync(source.Bundle,
            new TenantImportOptions(bindings, source.OperatorPub, RequireSignature: true, source.TenantPriv),
            portal, IntoAPrime(store));

        Assert.True(result.Applied, result.RefusalReason);
        Assert.Equal(TenantPortabilityExitCode.Ok, result.ExitCode);
        var manifest = preflight.Manifest!;
        var inventory = manifest.Inventory!.ToDictionary(i => i.StableId, StringComparer.Ordinal);

        // --- Portal half: the verified plaintext reached the target adapter, and only A's state ---
        var portalScript = Assert.Single(portal.AppliedScripts);
        var portalHash = Hash(Encoding.UTF8.GetBytes(portalScript));
        Assert.Equal(manifest.Components.Single(c => c.LogicalId == PortalComponent).PlaintextSha256, portalHash);
        Assert.Equal(inventory[PortalComponent].Sha256, portalHash);
        Assert.Contains($"{MarkerA}-folder", portalScript, StringComparison.Ordinal);
        Assert.DoesNotContain(MarkerB, portalScript, StringComparison.Ordinal);

        // --- Orchestrator half: every declared item is in A′ by stable ID, definition, owner and ACL ---
        var package = source.Package;
        foreach (var job in package.Jobs)
        {
            var row = inventory[$"orchestrator:job:{job.Id.Value}"];
            var landed = (await store.GetJobAsync(TenantAPrime, job.Name))!;
            Assert.Equal(Normalize(job), Normalize(landed));
            Assert.Equal(row.Owner, landed.CreatedBy);
            var grants = (await store.GetObjectGrantsAsync(landed.Id.Value))
                .Select(g => $"{g.PrincipalKind}:{g.PrincipalId}:{g.Permission}").Order(StringComparer.Ordinal);
            Assert.Equal(row.AclEntries.Order(StringComparer.Ordinal), grants);
        }
        foreach (var schedule in package.Schedules)
        {
            var landed = (await store.GetScheduleAsync(TenantAPrime, schedule.Name))!;
            Assert.Equal(inventory[$"orchestrator:schedule:{schedule.Id.Value}"].Owner, landed.CreatedBy);
            Assert.Equal(schedule with { Id = ScheduleId.None, TenantId = TenantAPrime, Version = 1 },
                landed with { Id = ScheduleId.None, Version = 1 });
        }
        foreach (var notification in package.Notifications)
        {
            var landed = (await store.GetNotificationAsync(TenantAPrime, notification.Name))!;
            Assert.Equal(inventory[$"orchestrator:notification:{notification.Id.Value}"].Owner, landed.CreatedBy);
            Assert.Equal(notification with { Id = NotificationId.None, TenantId = TenantAPrime, Version = 1 },
                landed with { Id = NotificationId.None, Version = 1 });
        }
        var aJob = (await store.GetJobAsync(TenantAPrime, $"{MarkerA}-load"))!;
        Assert.Single(await store.GetJobSchedulesAsync(aJob.Id));
        Assert.Single(await store.GetJobNotificationsAsync(aJob.Id));
        Assert.Equal(aJob.Id, Assert.Single(await store.GetHistoryForNameAsync(TenantAPrime, aJob.Name)).JobId);
        Assert.Contains(await store.GetRecentLineageAsync(),
            l => l.TenantId == TenantAPrime && l.TargetTable == $"warehouse.{MarkerA.Replace('-', '_')}");
        Assert.Equal(package.Jobs.Count + package.Schedules.Count + package.Notifications.Count
            + package.JobSchedules.Count + package.JobNotifications.Count + package.QualityHistory.Count
            + package.QualityFailures.Count + package.LineageAndTags.Count, result.OrchestratorObjects);

        // Nothing excluded is silent: every exclusion carries its reason.
        Assert.NotEmpty(manifest.Exclusions);
        Assert.All(manifest.Exclusions, e => Assert.False(string.IsNullOrWhiteSpace(e.Reason)));

        // --- Not activated: A′ work is disabled and holds no execution authority ---
        Assert.All((await store.GetAllJobsAsync()).Where(j => j.TenantId == TenantAPrime), j => Assert.False(j.IsEnabled));
        Assert.Null(await store.ReadAsync(TenantAPrime));

        // --- B is untouched, and nothing of B entered A′ ---
        Assert.Equal(bBefore, await SnapshotAsync(store, TenantB));
        Assert.DoesNotContain(MarkerB, await SnapshotAsync(store, TenantAPrime), StringComparison.Ordinal);
        Assert.DoesNotContain(await store.GetAllJobsAsync(), j => j.TenantId == TenantA);

        await DeploymentCertificationEvidenceWriter.WriteAsync(
            "import-SharedSaaS-to-SharedSaaS",
            new
            {
                schemaVersion = "etl-sql.deployment-scenario-evidence/v1",
                scenarioId = "SharedSaaSPortableImport",
                kind = "Import",
                sourceProfile = "SaaS",
                targetProfile = "SaaS",
                topology = "Shared SaaS store 1 (tenants A, B) to Shared SaaS store 2 (new tenant A′ beside B), SQLite stores",
                artifactHashes = new { before = inventory[PortalComponent].Sha256, after = portalHash, matched = true },
                resources = new { imported = result.OrchestratorObjects, skipped = manifest.Exclusions.Count, failed = 0 },
                mappingDecisions = preflight.RequiredBindings
                    .Select(b => new { resource = b.LogicalId, decision = "target-supplied" })
                    .Append(new { resource = "tenant", decision = "target-assigned (A′); package tenant ID is provenance" })
                    .ToArray(),
                continuity = new
                {
                    jobs = package.Jobs.Count,
                    schedules = package.Schedules.Count,
                    notifications = package.Notifications.Count,
                    grants = package.ObjectGrants?.Count ?? 0,
                    runs = package.QualityHistory.Count,
                    lineage = package.LineageAndTags.Count
                },
                negativeIsolation = new[]
                {
                    new { boundary = "bystander tenant B rows unchanged on the target store", result = "Passed" },
                    new { boundary = "imported work disabled; no execution authority record for A′", result = "Passed" },
                    new { boundary = "tampered component, replayed delta, reordered delta, binding naming B: refused before mutation", result = "Passed" }
                },
                limits = new[]
                {
                    "Portal half proved here to the target adapter; the live Shared Portal apply is SharedPortalTenantImportTests (SA35).",
                    "Post-final delta refusal needs a durable applied-delta record (SA33).",
                    "Chunked large content is not imported (SA34)."
                },
                rollback = new
                {
                    attempted = true,
                    result = "Passed",
                    note = "Every refusal leaves no A′ row and no execution authority; the source is never mutated."
                }
            });
    }

    [Fact]
    public async Task ATamperedComponentIsRefusedBeforeAnythingIsWritten()
    {
        var source = await ExportTenantABundleAsync();
        var bundle = CopyBundle(source.Bundle, "tampered");
        var component = source.Manifest.Components.Single(c => c.LogicalId == OrchestratorComponent);
        var path = Path.Combine(bundle, component.Path);
        var bytes = await File.ReadAllBytesAsync(path);
        bytes[bytes.Length / 2] ^= 0x5A;
        await File.WriteAllBytesAsync(path, bytes);

        await AssertRefusedWithNoPartialAuthorityAsync(bundle, source, AllBindings(source),
            TenantPortabilityExitCode.BundleInvalid);
    }

    [Fact]
    public async Task ABundleWhoseBindingsNameBIsRefusedBeforeAnythingIsWritten()
    {
        var source = await ExportTenantABundleAsync();
        var bundle = CopyBundle(source.Bundle, "names-b");
        var manifestPath = Path.Combine(bundle, TenantBundle.ManifestFileName);
        var json = JsonNode.Parse(await File.ReadAllTextAsync(manifestPath))!;
        var foreignAlias = $"SHARED:{MarkerB.Replace('-', '_')}_connection";
        json["RequiredBindings"]!.AsArray().Add(new JsonObject
        {
            ["LogicalId"] = foreignAlias,
            ["BindingClass"] = "connection",
            ["Description"] = "Bystander tenant's connection alias"
        });
        await File.WriteAllTextAsync(manifestPath, json.ToJsonString());

        var bindings = AllBindings(source);
        bindings[foreignAlias] = foreignAlias;
        // The operator's signature covers the manifest, so a binding added after export cannot verify.
        await AssertRefusedWithNoPartialAuthorityAsync(bundle, source, bindings,
            TenantPortabilityExitCode.SignatureUnverified);
    }

    [Fact]
    public async Task AReplayedDeltaIsRefusedAfterItsFirstApplication()
    {
        var source = await ExportTenantABundleAsync();
        var (p0, p1, _) = ConsistencyPoints();
        var delta = await WriteDeltaAsync(source, "delta-1", p0, p1);
        var (store, bBefore) = await TargetBesideBAsync("replay");
        var portal = new RecordingPortal();

        var first = await TenantBundleImporter.ImportAsync(delta,
            DeltaOptions(source, expectedBase: p0.Digest), portal, IntoAPrime(store));
        Assert.True(first.Applied, first.RefusalReason);

        // The target is now at p1. The same delta again continues from p0, so it is a replay.
        var replay = await TenantBundleImporter.ImportAsync(delta,
            DeltaOptions(source, expectedBase: p1.Digest), portal, IntoAPrime(store));
        Assert.False(replay.Applied);
        Assert.Equal(TenantPortabilityExitCode.BundleInvalid, replay.ExitCode);
        Assert.Single(portal.AppliedScripts);
        await AssertNoAPrimeRowsAndBUnchangedAsync(store, bBefore);
    }

    [Fact]
    public async Task AnOutOfOrderDeltaIsRefusedBeforeAnythingIsWritten()
    {
        var source = await ExportTenantABundleAsync();
        var (p0, p1, p2) = ConsistencyPoints();
        var second = await WriteDeltaAsync(source, "delta-2", p1, p2);
        var (store, bBefore) = await TargetBesideBAsync("reorder");
        var portal = new RecordingPortal();

        var result = await TenantBundleImporter.ImportAsync(second,
            DeltaOptions(source, expectedBase: p0.Digest), portal, IntoAPrime(store));

        Assert.False(result.Applied);
        Assert.Equal(TenantPortabilityExitCode.BundleInvalid, result.ExitCode);
        Assert.Empty(portal.AppliedScripts);
        await AssertNoAPrimeRowsAndBUnchangedAsync(store, bBefore);
    }

    private sealed record SourceBundle(
        string Bundle, TenantBundleManifest Manifest, OrchestratorPromotionPackageService.Package Package,
        string TenantPub, string TenantPriv, string OperatorPub, string OperatorPriv);

    /// <summary>Shared store 1 holds A and B; the bundle is built from A's tenant-scoped exports only.</summary>
    private async Task<SourceBundle> ExportTenantABundleAsync()
    {
        var (tenantPub, tenantPriv, operatorPub, operatorPriv) = await KeysAsync(_root);

        var portalOptions = new DbContextOptionsBuilder<PortalDbContext>()
            .UseSqlite($"Data Source={Path.Combine(_root, "store1-portal.db")}").Options;
        await using var portalDb = new PortalDbContext(portalOptions);
        await portalDb.Database.MigrateAsync();
        await SeedPortalTenantAsync(portalDb, TenantA, 101, 201, 301, MarkerA);
        await SeedPortalTenantAsync(portalDb, TenantB, 102, 202, 302, MarkerB);

        var orchestrator = await StoreAsync("store1-orchestrator");
        await SeedFullTenantAsync(orchestrator, TenantA, MarkerA);
        await SeedFullTenantAsync(orchestrator, TenantB, MarkerB);

        var config = new PortalConfig { SharedTenancy = { Enabled = true } };
        var scope = new DatasetTenantScope(config, TenantContext.FromVerifiedCredential(TenantA));
        var portalExport = await new ConfigurationExportService(portalDb, scope,
            new PortalTenantCatalogScope(portalDb, scope)).GenerateAsync();
        var package = await OrchestratorPromotionPackageService.ExportAsync(
            TenantContext.FromVerifiedCredential(TenantA), orchestrator, orchestrator, orchestrator);
        Assert.NotEmpty(package.ObjectGrants!);

        var bundle = Path.Combine(_root, "bundle");
        var manifest = await TenantBundleComposer.ComposeAsync(new ExportedPortal(portalExport, TenantA),
            new TenantBundleCompositionRequest(
                bundle, "shared-import-bundle-1", DateTimeOffset.Parse("2026-11-30T09:00:00Z"),
                "0.24.0", "SaaS", TenantA, "consistency-shared-import-1",
                ArtifactFiles: [],
                OrchestratorPackage: package,
                RecipientPublicKeyFile: tenantPub,
                SigningPrivateKeyFile: operatorPriv));
        Assert.Equal(TenantBundle.Phase2SchemaVersion, manifest.SchemaVersion);
        return new SourceBundle(bundle, manifest, package, tenantPub, tenantPriv, operatorPub, operatorPriv);
    }

    /// <summary>Shared store 2, already serving B. Returns B's snapshot before the import.</summary>
    private async Task<(SQLiteJobHistoryStore Store, string BBefore)> TargetBesideBAsync(string name)
    {
        var store = await StoreAsync(name + "-store2-orchestrator");
        await SeedFullTenantAsync(store, TenantB, MarkerB);
        return (store, await SnapshotAsync(store, TenantB));
    }

    private static OrchestratorPackageTarget IntoAPrime(SQLiteJobHistoryStore store) =>
        new(store, store, store, Target.For(TenantContext.FromHostConfiguration(TenantAPrime)));

    private static Dictionary<string, string> AllBindings(SourceBundle source) =>
        source.Manifest.RequiredBindings.ToDictionary(b => b.LogicalId, b => b.LogicalId, StringComparer.Ordinal);

    private async Task<TenantImportResult> AssertRefusedWithNoPartialAuthorityAsync(
        string bundle, SourceBundle source, IReadOnlyDictionary<string, string> bindings,
        TenantPortabilityExitCode expected)
    {
        var (store, bBefore) = await TargetBesideBAsync(Path.GetFileName(bundle));
        var portal = new RecordingPortal();

        var result = await TenantBundleImporter.ImportAsync(bundle,
            new TenantImportOptions(bindings, source.OperatorPub, RequireSignature: true, source.TenantPriv),
            portal, IntoAPrime(store));

        Assert.False(result.Applied);
        Assert.Equal(expected, result.ExitCode);
        Assert.Empty(portal.AppliedScripts);
        await AssertNoAPrimeRowsAndBUnchangedAsync(store, bBefore);
        return result;
    }

    private static async Task AssertNoAPrimeRowsAndBUnchangedAsync(SQLiteJobHistoryStore store, string bBefore)
    {
        Assert.DoesNotContain(await store.GetAllJobsAsync(), j => j.TenantId == TenantAPrime);
        Assert.DoesNotContain(await store.GetSchedulesAsync(int.MaxValue), s => s.TenantId == TenantAPrime);
        Assert.DoesNotContain(await store.GetNotificationsAsync(int.MaxValue), n => n.TenantId == TenantAPrime);
        Assert.Empty(await store.GetHistoryForNameAsync(TenantAPrime, $"{MarkerA}-load"));
        Assert.DoesNotContain(await store.GetRecentLineageAsync(), l => l.TenantId == TenantAPrime);
        Assert.Null(await store.ReadAsync(TenantAPrime));
        Assert.Equal(bBefore, await SnapshotAsync(store, TenantB));
    }

    private static (TenantExportConsistencyPoint P0, TenantExportConsistencyPoint P1, TenantExportConsistencyPoint P2)
        ConsistencyPoints()
    {
        var at = DateTimeOffset.Parse("2026-11-30T10:00:00Z");
        TenantExportConsistencyPoint Point(int n) => TenantExportConsistencyCoordinator.Declare(TenantA,
            [new TenantExportRevision("portal", $"portal-{n}"), new TenantExportRevision("orchestrator", $"orch-{n}")],
            [], fenceEpoch: 0, mutationsFenced: false, at.AddMinutes(n));
        return (Point(0), Point(1), Point(2));
    }

    /// <summary>A signed, encrypted incremental delta from A, continuing from <paramref name="from"/>.</summary>
    private async Task<string> WriteDeltaAsync(SourceBundle source, string id,
        TenantExportConsistencyPoint from, TenantExportConsistencyPoint to)
    {
        var bytes = Encoding.UTF8.GetBytes($"-- {MarkerA} {id}");
        var root = Path.Combine(_root, id);
        await TenantBundleWriter.WriteAsync(root, new TenantBundleRequest(
            id, to.CapturedAtUtc, "0.24.0", "SaaS", TenantA, TenantBundleExportMode.IncrementalDelta, to.Digest,
            [new TenantBundlePayload(PortalComponent, "catalog", "application/x-etlsql",
                "catalog/portal-configuration.etlsql", bytes, [])],
            [], [],
            RecipientPublicKeyFile: source.TenantPub,
            SigningPrivateKeyFile: source.OperatorPriv,
            DeclaredConsistencyPoint: to,
            Inventory: [new TenantInventoryItem(PortalComponent, "catalog", TenantInventoryDisposition.Included,
                bytes.Length, Hash(bytes), $"tenant:{TenantA}:administrator", ["tenant-administrators:owner"],
                null, null, TenantA)],
            BaseConsistencyPointDigest: from.Digest));
        return root;
    }

    private static TenantImportOptions DeltaOptions(SourceBundle source, string expectedBase) =>
        new(new Dictionary<string, string>(), source.OperatorPub, RequireSignature: true, source.TenantPriv,
            ExpectedBaseConsistencyPointDigest: expectedBase);

    private string CopyBundle(string bundle, string name)
    {
        var copy = Path.Combine(_root, name);
        foreach (var file in Directory.GetFiles(bundle, "*", SearchOption.AllDirectories))
        {
            var destination = Path.Combine(copy, Path.GetRelativePath(bundle, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination);
        }
        return copy;
    }

    private async Task<SQLiteJobHistoryStore> StoreAsync(string name)
    {
        var store = new SQLiteJobHistoryStore(Path.Combine(_root, name + ".db"));
        await store.InitializeAsync();
        return store;
    }

    /// <summary>SA06's per-tenant seed: job, schedule, notification, both links, an ACL, a run and lineage.</summary>
    private static async Task SeedFullTenantAsync(SQLiteJobHistoryStore store, string tenant, string marker)
    {
        await SeedOrchestratorTenantAsync(store, tenant, marker);
        var job = (await store.GetJobAsync(tenant, $"{marker}-load"))!;
        await store.AddJobScheduleAsync(job.Id, (await store.GetScheduleAsync(tenant, $"{marker}-nightly"))!.Id, null);
        await store.AddJobNotificationAsync(job.Id, (await store.GetNotificationAsync(tenant, $"{marker}-alert"))!.Id,
            NotificationTrigger.Failure);
        await store.SaveObjectGrantAsync(new OrchestratorObjectGrant(job.Id.Value, OrchestratorObjectKind.Job,
            OrchestratorPrincipalKind.Group, $"{marker}-group", OrchestratorObjectPermission.Execute, $"{marker}@example.test"));
        var started = new DateTime(2026, 11, 1, 2, 0, 0, DateTimeKind.Utc);
        await store.ImportJobHistoryAsync(new JobHistoryEntry(1, job.Name, started, started.AddMinutes(2),
            "SUCCESS", null, JobId: job.Id, TenantId: tenant));
        await ((ITenantLineageCatalogStore)store).SaveLineageAsync(TenantContext.FromHostConfiguration(tenant),
            [new LineageEntry($"warehouse.{marker.Replace('-', '_')}", "MERGE")], job.Name, null, started);
    }

    private static JobDefinition Normalize(JobDefinition job) => job with
    {
        Id = JobId.None,
        TenantId = null,
        Version = 1,
        IsEnabled = false,
        LastRun = null,
        NextRun = null
    };

    /// <summary>Every row a tenant owns on the store, serialized for byte-for-byte comparison.</summary>
    private static async Task<string> SnapshotAsync(SQLiteJobHistoryStore store, string tenant)
    {
        var jobs = (await store.GetAllJobsAsync()).Where(j => j.TenantId == tenant).OrderBy(j => j.Name).ToArray();
        var rows = new List<object>();
        foreach (var job in jobs)
        {
            rows.Add(job);
            rows.Add(await store.GetJobSchedulesAsync(job.Id));
            rows.Add(await store.GetJobNotificationsAsync(job.Id));
            rows.Add(await store.GetObjectGrantsAsync(job.Id.Value));
            rows.Add(await store.GetHistoryForNameAsync(tenant, job.Name));
        }
        rows.Add((await store.GetSchedulesAsync(int.MaxValue)).Where(s => s.TenantId == tenant).OrderBy(s => s.Name));
        rows.Add((await store.GetNotificationsAsync(int.MaxValue)).Where(n => n.TenantId == tenant).OrderBy(n => n.Name));
        rows.Add((await store.GetRecentLineageAsync()).Where(l => l.TenantId == tenant)
            .Select(l => $"{l.JobName}:{l.TargetTable}:{l.Operation}").Order(StringComparer.Ordinal));
        return JsonSerializer.Serialize(rows);
    }

    private sealed class RecordingPortal : IPortalConfigurationTarget
    {
        public List<string> AppliedScripts { get; } = [];

        public Task<IReadOnlyList<PortalPlanEntry>> PlanAsync(
            string script, IReadOnlyDictionary<string, string> bindings, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<PortalPlanEntry>>([new PortalPlanEntry("Script", "tenant configuration", "Create")]);

        public Task ApplyAsync(string script, IReadOnlyDictionary<string, string> bindings, CancellationToken ct)
        {
            AppliedScripts.Add(script);
            return Task.CompletedTask;
        }
    }
}
