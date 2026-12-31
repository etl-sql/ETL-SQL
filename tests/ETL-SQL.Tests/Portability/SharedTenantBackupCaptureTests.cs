using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using ETL_SQL.App;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Multitenancy;
using ETL_SQL.Core.Portability;
using ETL_SQL.Orchestrator.Storage;
using ETL_SQL.Portal.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace ETL_SQL.Tests.Portability;

/// <summary>
/// SA10a: one Shared tenant's backup capture. Tenants A and B share a Portal store, an Orchestrator
/// store and the artifact roots; A's capture holds every backed-up inventory surface, only A's rows
/// and files, and nothing usable without its keys half.
/// </summary>
public sealed class SharedTenantBackupCaptureTests : IDisposable
{
    private const string TenantA = "tenant-alpha";
    private const string TenantB = "tenant-beta";
    private const string MarkerA = "alpha-backup-marker";
    private const string MarkerB = "beta-backup-marker";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"etlsql_shared_backup_{Guid.NewGuid():N}");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task ACaptureHoldsEveryBackedUpSurfaceAndOnlyTenantAsRowsAndFiles()
    {
        var sources = await SharedStoresAsync();

        var backup = await SharedTenantBackupService.CaptureAsync(TenantA, sources, Path.Combine(_root, "out"));
        var contents = await SharedTenantBackupService.ReadAsync(backup.DataArchive, backup.KeysArchive);

        Assert.Equal(TenantA, contents.TenantId);
        var expected = SharedBackupSurfaceInventory.Surfaces
            .Where(s => s.BackupDisposition != SurfaceBackupDisposition.Excluded).Select(s => s.SurfaceId).Order().ToList();
        Assert.Equal(65, expected.Count);
        Assert.Equal(expected, contents.Surfaces.Keys.Order().ToList());
        Assert.Equal(56, backup.Surfaces.Count(s => s.Disposition == SurfaceBackupDisposition.Required));
        Assert.Equal(9, backup.Surfaces.Count(s => s.Disposition == SurfaceBackupDisposition.OptionalContent));

        // Every captured row that carries a tenant is A's; join-partitioned rows hang off A's parents.
        foreach (var (surfaceId, rows) in Rows(contents))
            Assert.All(rows.Where(r => r.ContainsKey("tenant_id")), row => Assert.Equal(TenantA, (string?)row["tenant_id"]));

        var items = backup.Surfaces.ToDictionary(s => s.PhysicalName + "@" + s.Host, s => s.Items);
        Assert.Equal(1, items["folders@Portal"]);
        Assert.Equal(1, items["folder_acls@Portal"]);
        Assert.Equal(1, items["report_acls@Portal"]);
        Assert.Equal(1, items["shared_connection_acls@Portal"]);
        Assert.Equal(1, items["jobs@Orchestrator"]);
        Assert.Equal(1, items["job_schedules@Orchestrator"]);
        Assert.Equal(1, items["job_notifications@Orchestrator"]);
        Assert.Equal(1, items["bundles@Orchestrator"]);
        Assert.Equal(1, items["bundle_values@Orchestrator"]);
        Assert.Equal(1, items["bundle_version_values@Orchestrator"]);
        Assert.Equal(4, items["orchestrator_object_acls@Orchestrator"]);
        Assert.Equal(2, items["scripts@Artifact"]);
        Assert.Equal(1, items["snapshots@Artifact"]);
        Assert.Equal(0, items["maps@Artifact"]);

        // No B row, file name or marker anywhere in A's plaintext, artifact zips opened.
        var plaintext = AllText(contents);
        Assert.Contains(MarkerA, plaintext);
        Assert.DoesNotContain(MarkerB, plaintext);
        Assert.DoesNotContain(TenantB, plaintext);
    }

    [Fact]
    public async Task TheDataHalfAloneHoldsNoTenantContentAndTheKeysHalfHoldsNoHostKey()
    {
        var sources = await SharedStoresAsync();
        var backup = await SharedTenantBackupService.CaptureAsync(TenantA, sources, Path.Combine(_root, "out"));

        Assert.DoesNotContain(MarkerA, ArchiveText(backup.DataArchive));
        var keys = ArchiveText(backup.KeysArchive);
        Assert.DoesNotContain(MarkerA, keys);
        Assert.DoesNotContain("host-jwt-secret", keys);
        using var keysZip = ZipFile.OpenRead(backup.KeysArchive);
        Assert.Equal([SharedTenantBackupService.KeyFileName], keysZip.Entries.Select(e => e.FullName));
    }

    [Fact]
    public async Task MismatchedOrAlteredHalvesAreRefusedBeforeAnythingIsDecrypted()
    {
        var sources = await SharedStoresAsync();
        var first = await SharedTenantBackupService.CaptureAsync(TenantA, sources, Path.Combine(_root, "one"));
        var second = await SharedTenantBackupService.CaptureAsync(TenantA, sources, Path.Combine(_root, "two"));
        var beta = await SharedTenantBackupService.CaptureAsync(TenantB, sources, Path.Combine(_root, "beta"));

        Assert.Contains("different backups", (await Assert.ThrowsAsync<InvalidDataException>(() =>
            SharedTenantBackupService.ReadAsync(first.DataArchive, second.KeysArchive))).Message);
        Assert.Contains("different backups", (await Assert.ThrowsAsync<InvalidDataException>(() =>
            SharedTenantBackupService.ReadAsync(first.DataArchive, beta.KeysArchive))).Message);

        var alteredBlob = CopyWith(first.DataArchive, "surfaces/orchestrator-jobs.bin", bytes => bytes[^20] ^= 0x01);
        Assert.Contains("altered", (await Assert.ThrowsAsync<InvalidDataException>(() =>
            SharedTenantBackupService.ReadAsync(alteredBlob, first.KeysArchive))).Message);

        var alteredManifest = CopyWith(first.DataArchive, SharedTenantBackupService.DataManifestName,
            bytes => Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(bytes).Replace("\"items\": 1", "\"items\": 2")));
        Assert.Contains("altered", (await Assert.ThrowsAsync<InvalidDataException>(() =>
            SharedTenantBackupService.ReadAsync(alteredManifest, first.KeysArchive))).Message);
    }

    [Fact]
    public async Task TheHostsMeteringLedgerIsNeverCaptured()
    {
        // The ledger records work this host ran (SA06 §4); it stays with the host even though A has
        // metered rows here.
        var sources = await SharedStoresAsync();

        var backup = await SharedTenantBackupService.CaptureAsync(TenantA, sources, Path.Combine(_root, "out"));
        var contents = await SharedTenantBackupService.ReadAsync(backup.DataArchive, backup.KeysArchive);

        Assert.DoesNotContain(backup.Surfaces, s => s.PhysicalName == "tenant_metering_ledger");
        Assert.DoesNotContain("orchestrator-tenantmeteringledger", contents.Surfaces.Keys);
        Assert.DoesNotContain("attempt-1", AllText(contents));
    }

    [Fact]
    public async Task AStoreMissingAnyOtherBackedUpTableIsRefusedWithNoArchiveLeft()
    {
        var sources = await SharedStoresAsync();
        await using (var connection = new SqliteConnection($"Data Source={sources.OrchestratorDatabase};Pooling=False"))
        {
            await connection.OpenAsync();
            await using var drop = connection.CreateCommand();
            drop.CommandText = "DROP TABLE bundle_files;";
            await drop.ExecuteNonQueryAsync();
        }

        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            SharedTenantBackupService.CaptureAsync(TenantA, sources, Path.Combine(_root, "out")));
        Assert.Contains("no bundle_files table", error.Message);
        Assert.Empty(Directory.GetFiles(Path.Combine(_root, "out")));
    }

    [SymlinkFact]
    public async Task ALinkInTheTenantsAreaIsRefused()
    {
        var sources = await SharedStoresAsync();
        Directory.CreateDirectory(sources.MapRoot);
        Directory.CreateSymbolicLink(Path.Combine(sources.MapRoot, TenantA), Path.Combine(sources.ScriptRoot, TenantB));

        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            SharedTenantBackupService.CaptureAsync(TenantA, sources, Path.Combine(_root, "out")));
        Assert.Contains("is a link", error.Message);
        Assert.Empty(Directory.GetFiles(Path.Combine(_root, "out")));
    }

    /// <summary>A Shared Portal store, Orchestrator store and artifact roots holding tenants A and B.</summary>
    private async Task<SharedTenantBackupSources> SharedStoresAsync()
    {
        Directory.CreateDirectory(_root);
        var sources = new SharedTenantBackupSources(
            Path.Combine(_root, "portal.db"), Path.Combine(_root, "orchestrator.db"),
            Path.Combine(_root, "Reports"), Path.Combine(_root, "data", "datasets"),
            Path.Combine(_root, "Snapshots"), Path.Combine(_root, "data", "maps"));

        var options = new DbContextOptionsBuilder<PortalDbContext>().UseSqlite($"Data Source={sources.PortalDatabase}").Options;
        await using (var db = new PortalDbContext(options))
        {
            await db.Database.MigrateAsync();
            await SeedPortalAsync(db, TenantA, 101, 201, 301, MarkerA);
            await SeedPortalAsync(db, TenantB, 102, 202, 302, MarkerB);
        }

        var store = new SQLiteJobHistoryStore(sources.OrchestratorDatabase);
        await store.InitializeAsync();
        await SeedOrchestratorAsync(store, TenantA, MarkerA);
        await SeedOrchestratorAsync(store, TenantB, MarkerB);
        var ledger = new RelationalTenantMeteringLedger(new SqliteOrchestratorDialect($"Data Source={sources.OrchestratorDatabase}"));
        foreach (var tenant in new[] { TenantA, TenantB })
            await ledger.AppendAsync(TenantContext.FromVerifiedCredential(tenant), new TenantMeteringEvent
            {
                SourceEventId = "attempt-1",
                Source = TenantMeteringSource.Scheduler,
                WorkloadClass = TenantWorkloadClass.Script,
                ConnectorClass = TenantConnectorClass.None,
                Status = TenantMeteringStatus.Succeeded,
                Rows = 7,
                DurationMilliseconds = 10,
                RecordedAtUtc = new DateTimeOffset(2026, 11, 30, 9, 0, 0, TimeSpan.Zero),
            });

        foreach (var (tenant, marker) in new[] { (TenantA, MarkerA), (TenantB, MarkerB) })
        {
            Write(Path.Combine(sources.ScriptRoot, tenant, marker, "report.rptsql"), $"-- {marker} report");
            Write(Path.Combine(sources.ScriptRoot, tenant, "pipelines", marker + ".etlsql"), $"-- {marker} job");
            Write(Path.Combine(sources.SnapshotRoot, tenant, marker + ".snapshot"), $"{marker} snapshot");
        }
        Write(Path.Combine(sources.ScriptRoot, "host-only.etlsql"), "-- host-jwt-secret");
        SqliteConnection.ClearAllPools();
        return sources;
    }

    private static async Task SeedPortalAsync(PortalDbContext db, string tenant, int userId, int groupId, int folderId, string marker)
    {
        await SharedTenantSeed.SeedPortalTenantAsync(db, tenant, userId, groupId, folderId, marker);
        var report = await db.Reports.IgnoreQueryFilters().SingleAsync(r => r.TenantId == tenant);
        var connection = await db.PortalSharedConnections.IgnoreQueryFilters().SingleAsync(c => c.TenantId == tenant);
        db.AddRange(
            new ReportAcl { ReportId = report.Id, GroupId = groupId, Permission = FolderPermission.Read },
            new SharedConnectionAcl { TenantId = tenant, SharedConnectionId = connection.Id, GroupId = groupId });
        await db.SaveChangesAsync();
    }

    private static async Task SeedOrchestratorAsync(SQLiteJobHistoryStore store, string tenant, string marker)
    {
        await SharedTenantSeed.SeedOrchestratorTenantAsync(store, tenant, marker);
        var job = (await store.GetAllJobsAsync()).Single(j => j.TenantId == tenant);
        var schedule = (await store.GetSchedulesAsync(int.MaxValue)).Single(s => s.TenantId == tenant);
        var notification = (await store.GetNotificationsAsync(int.MaxValue)).Single(n => n.TenantId == tenant);
        Assert.True(await store.AddJobScheduleAsync(job.Id, schedule.Id, null));
        Assert.True(await store.AddJobNotificationAsync(job.Id, notification.Id, NotificationTrigger.Failure));
        await store.PublishBundleAsync(TenantContext.FromVerifiedCredential(tenant), new BundlePublishRequest(
            "owned", "main.etlsql", [new BundlePublishFile("main.etlsql", "SELECT 1;", "h", 9, "application/etlsql")],
            [], "h", "MACHINE", null, $"{marker}-admin", null)
        { Values = [new BundlePublishValue("dw", $"{marker}-value")] }, BundlePublishAuthority.New("group:7"));
        var bundle = await store.GetObjectOwnershipAsync(tenant, OrchestratorObjectKind.Bundle, "owned");
        foreach (var (id, kind) in new[] { (job.Id.Value, OrchestratorObjectKind.Job), (schedule.Id.Value, OrchestratorObjectKind.Schedule),
                     (notification.Id.Value, OrchestratorObjectKind.Notification), (bundle!.ObjectId, OrchestratorObjectKind.Bundle) })
            await store.SaveObjectGrantAsync(new OrchestratorObjectGrant(id, kind, OrchestratorPrincipalKind.User,
                $"{marker}@example.test", OrchestratorObjectPermission.Read, $"{marker}-admin"));
    }

    private static IEnumerable<(string SurfaceId, List<JsonObject> Rows)> Rows(SharedTenantBackupContents contents) =>
        SharedBackupSurfaceInventory.Surfaces
            .Where(s => s.Host != SurfaceHost.Artifact && contents.Surfaces.ContainsKey(s.SurfaceId))
            .Select(s => (s.SurfaceId, Encoding.UTF8.GetString(contents.Surfaces[s.SurfaceId])
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => JsonNode.Parse(line)!.AsObject()).ToList()));

    private static string AllText(SharedTenantBackupContents contents)
    {
        var text = new StringBuilder();
        foreach (var surface in SharedBackupSurfaceInventory.Surfaces.Where(s => contents.Surfaces.ContainsKey(s.SurfaceId)))
        {
            var bytes = contents.Surfaces[surface.SurfaceId];
            if (surface.Host != SurfaceHost.Artifact)
            {
                text.AppendLine(Encoding.UTF8.GetString(bytes));
                continue;
            }
            using var zip = new ZipArchive(new MemoryStream(bytes));
            foreach (var entry in zip.Entries)
            {
                text.AppendLine(entry.FullName);
                using var reader = new StreamReader(entry.Open());
                text.AppendLine(reader.ReadToEnd());
            }
        }
        return text.ToString();
    }

    private static string ArchiveText(string archive)
    {
        using var zip = ZipFile.OpenRead(archive);
        var text = new StringBuilder();
        foreach (var entry in zip.Entries)
        {
            using var stream = entry.Open();
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            text.AppendLine(entry.FullName).AppendLine(Encoding.Latin1.GetString(buffer.ToArray()));
        }
        return text.ToString();
    }

    private string CopyWith(string archive, string entryName, Func<byte[], byte[]?> change)
    {
        var copy = Path.Combine(_root, $"altered-{Guid.NewGuid():N}.zip");
        File.Copy(archive, copy);
        using var zip = ZipFile.Open(copy, ZipArchiveMode.Update);
        var entry = zip.GetEntry(entryName)!;
        byte[] bytes;
        using (var stream = entry.Open())
        using (var buffer = new MemoryStream())
        {
            stream.CopyTo(buffer);
            bytes = buffer.ToArray();
        }
        bytes = change(bytes) ?? bytes;
        entry.Delete();
        using (var stream = zip.CreateEntry(entryName).Open())
            stream.Write(bytes);
        return copy;
    }

    private string CopyWith(string archive, string entryName, Action<byte[]> change) =>
        CopyWith(archive, entryName, bytes => { change(bytes); return bytes; });

    private static void Write(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }
}
