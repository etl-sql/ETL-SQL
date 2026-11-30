using System.IO.Compression;
using System.Security.Cryptography;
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
/// SA10b: an SA10a backup of tenant A restored into A's empty, freshly provisioned partition on a
/// second Shared store that already serves tenant B. Every refusal leaves the target byte-for-byte
/// unchanged.
/// </summary>
public sealed class SharedTenantRestoreTests : IDisposable
{
    private const string TenantA = "tenant-alpha";
    private const string TenantB = "tenant-beta";
    private const string MarkerA = "alpha-restore-marker";
    private const string MarkerB = "beta-restore-marker";
    private const int UserA = 101;

    /// <summary>Columns restore rewrites on purpose, so they are not compared with the source.</summary>
    private static readonly Dictionary<string, string[]> Rebound = new()
    {
        ["orchestrator-jobs"] = ["is_enabled", "lease_owner", "lease_expires_at", "run_state", "lease_fence_token"],
        ["portal-serviceaccounts"] = ["security_stamp"],
        ["portal-portalexecutionjobs"] = ["status", "completed_at", "error"],
    };

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"etlsql_shared_restore_{Guid.NewGuid():N}");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task ABackupRestoresIntoItsEmptyPartitionBesideBWithWorkDisabled()
    {
        var source = await SourceAsync();
        var backup = await SharedTenantBackupService.CaptureAsync(TenantA, source, Path.Combine(_root, "backup"));
        var target = await TargetAsync();
        var before = await TenantStateAsync(target, TenantB);
        var fenceBefore = await FenceEpochAsync(target);

        var result = await SharedTenantRestoreService.RestoreAsync(backup.DataArchive, backup.KeysArchive, TenantA, target);

        // Every captured surface is accounted for: restored, or kept as the target assigned it.
        Assert.Equal(61, result.Surfaces.Count);
        Assert.Equal(["portal-sharedidentityauthorities", "portal-sharedtenantresources"],
            result.Surfaces.Where(s => s.Outcome == SharedTenantSurfaceOutcome.KeptTarget).Select(s => s.SurfaceId).Order());

        // Re-capturing A from the target gives back the source's rows and files, apart from the
        // host-owned columns restore resets and the surfaces the target owns.
        var original = await SharedTenantBackupService.ReadAsync(backup.DataArchive, backup.KeysArchive);
        var again = await SharedTenantBackupService.CaptureAsync(TenantA, target, Path.Combine(_root, "again"));
        var restored = await SharedTenantBackupService.ReadAsync(again.DataArchive, again.KeysArchive);
        foreach (var surface in SharedTenantBackupService.CapturedSurfaces)
        {
            if (result.Surfaces.Single(s => s.SurfaceId == surface.SurfaceId).Outcome == SharedTenantSurfaceOutcome.KeptTarget)
                continue;
            if (surface.Host == SurfaceHost.Artifact)
                Assert.Equal(Files(original.Surfaces[surface.SurfaceId]), Files(restored.Surfaces[surface.SurfaceId]));
            else
                Assert.Equal(Comparable(surface.SurfaceId, original.Surfaces[surface.SurfaceId]),
                    Comparable(surface.SurfaceId, restored.Surfaces[surface.SurfaceId]));
        }
        Assert.Contains(MarkerA, Encoding.UTF8.GetString(restored.Surfaces["orchestrator-jobs"]));

        // The target's own provisioning rows for A are still the target's.
        Assert.Contains("target-scoped-storage", Encoding.UTF8.GetString(restored.Surfaces["portal-sharedtenantresources"]));

        // Restored work is inert, and the tenant's fence moved.
        var job = Rows(restored, "orchestrator-jobs").Single();
        Assert.Equal(0, (long)job["is_enabled"]!);
        Assert.Null(job["lease_owner"]);
        Assert.Equal("Idle", (string?)job["run_state"]);
        Assert.Equal((long)Rows(original, "orchestrator-jobs").Single()["lease_fence_token"]! + 1, (long)job["lease_fence_token"]!);
        Assert.Equal(fenceBefore + 1, await FenceEpochAsync(target));
        var execution = Rows(restored, "portal-portalexecutionjobs").Single();
        Assert.Equal("Pending", (string?)Rows(original, "portal-portalexecutionjobs").Single()["status"]);
        Assert.Equal("Cancelled", (string?)execution["status"]);

        // The source host's metering ledger stays with it: A has none on the target.
        Assert.Equal(0, await LedgerRowsAsync(target, TenantA));
        Assert.Equal(1, await LedgerRowsAsync(target, TenantB));

        // B is untouched: its own capture is unchanged.
        Assert.Equal(before, await TenantStateAsync(target, TenantB));

        // Once an administrator enables it, the restored job runs and records its run.
        var store = new SQLiteJobHistoryStore(target.OrchestratorDatabase);
        await store.InitializeAsync();
        var jobId = (await store.GetAllJobsAsync()).Single(j => j.TenantId == TenantA).Id;
        await ExecuteAsync(target.OrchestratorDatabase, $"UPDATE jobs SET is_enabled = 1 WHERE id = '{jobId.Value}';");
        var token = await store.AcquireJobLeaseAsync(jobId, "restored-node", TimeSpan.FromMinutes(5));
        Assert.NotNull(token);
        Assert.True(await store.LogJobStartAsync(jobId) > 0);
        Assert.True(await store.TryUpdateJobLastRunFencedAsync(jobId, DateTime.UtcNow, null, token!.Value));
    }

    [Fact]
    public async Task ADryRunChecksEverythingAndWritesNothing()
    {
        var (backup, target) = await BackupAndTargetAsync();
        var before = Snapshot(target);

        var result = await SharedTenantRestoreService.RestoreAsync(backup.DataArchive, backup.KeysArchive, TenantA, target, dryRun: true);

        Assert.True(result.DryRun);
        Assert.Equal(61, result.Surfaces.Count);
        Assert.Equal(before, Snapshot(target));
    }

    [Fact]
    public async Task ARestoreIntoANonEmptyPartitionIsRefusedAndWritesNothing()
    {
        var (backup, target) = await BackupAndTargetAsync();
        await SharedTenantRestoreService.RestoreAsync(backup.DataArchive, backup.KeysArchive, TenantA, target);
        var before = Snapshot(target);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            SharedTenantRestoreService.RestoreAsync(backup.DataArchive, backup.KeysArchive, TenantA, target));

        Assert.Contains("not empty", error.Message);
        Assert.Equal(before, Snapshot(target));
    }

    [Fact]
    public async Task AnArchiveOfARestoredIntoBIsRefusedAndWritesNothing()
    {
        var (backup, target) = await BackupAndTargetAsync();
        var before = Snapshot(target);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            SharedTenantRestoreService.RestoreAsync(backup.DataArchive, backup.KeysArchive, TenantB, target));

        Assert.Contains("different tenant", error.Message);
        Assert.DoesNotContain(TenantA, error.Message);
        Assert.Equal(before, Snapshot(target));
    }

    [Fact]
    public async Task TamperedAndMismatchedHalvesAreRefusedAndWriteNothing()
    {
        var (backup, target) = await BackupAndTargetAsync();
        var other = await SharedTenantBackupService.CaptureAsync(TenantA, await SourceAsync("source-2"), Path.Combine(_root, "other"));
        var tampered = CopyWith(backup.DataArchive, "surfaces/portal-reports.bin", bytes => bytes[^20] ^= 0x01);
        var before = Snapshot(target);

        Assert.Contains("altered", (await Assert.ThrowsAsync<InvalidDataException>(() =>
            SharedTenantRestoreService.RestoreAsync(tampered, backup.KeysArchive, TenantA, target))).Message);
        Assert.Contains("different backups", (await Assert.ThrowsAsync<InvalidDataException>(() =>
            SharedTenantRestoreService.RestoreAsync(backup.DataArchive, other.KeysArchive, TenantA, target))).Message);
        Assert.Equal(before, Snapshot(target));
    }

    [Fact]
    public async Task AMissingUserIsNamedAndNothingIsWritten()
    {
        var (backup, target) = await BackupAndTargetAsync(withUserA: false);
        var before = Snapshot(target);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            SharedTenantRestoreService.RestoreAsync(backup.DataArchive, backup.KeysArchive, TenantA, target));

        Assert.Contains("users missing from the target", error.Message);
        Assert.Contains(UserA.ToString(), error.Message);
        Assert.Equal(before, Snapshot(target));
    }

    [Fact]
    public async Task AUserIdHeldByAnotherTenantIsRefusedWithoutNamingItAndWritesNothing()
    {
        var (backup, target) = await BackupAndTargetAsync(withUserA: false, userAOwnedByB: true);
        var before = Snapshot(target);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            SharedTenantRestoreService.RestoreAsync(backup.DataArchive, backup.KeysArchive, TenantA, target));

        Assert.Contains("another tenant", error.Message);
        Assert.DoesNotContain(TenantB, error.Message);
        Assert.DoesNotContain(MarkerB, error.Message);
        Assert.Equal(before, Snapshot(target));
    }

    [Fact]
    public async Task AKeyAlreadyUsedInTheTargetIsRefusedAndWritesNothing()
    {
        // B's rows were created first on this store, so B's report holds the id A's report had.
        var (backup, target) = await BackupAndTargetAsync(disjointIds: false);
        var before = Snapshot(target);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            SharedTenantRestoreService.RestoreAsync(backup.DataArchive, backup.KeysArchive, TenantA, target));

        Assert.Contains("collides with a row already in the target", error.Message);
        Assert.Equal(before, Snapshot(target));
    }

    [Fact]
    public async Task ATenantNotProvisionedOnTheTargetIsRefusedAndWritesNothing()
    {
        var (backup, target) = await BackupAndTargetAsync(provisionA: false);
        var before = Snapshot(target);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            SharedTenantRestoreService.RestoreAsync(backup.DataArchive, backup.KeysArchive, TenantA, target));

        Assert.Contains("not provisioned", error.Message);
        Assert.Equal(before, Snapshot(target));
    }

    [Fact]
    public async Task ATargetAtAnotherPortalSchemaIsRefusedAndWritesNothing()
    {
        var (backup, target) = await BackupAndTargetAsync();
        await ExecuteAsync(target.PortalDatabase,
            "INSERT INTO __EFMigrationsHistory (MigrationId, ProductVersion) VALUES ('99990101000000_Later', '10.0.0');");
        var before = Snapshot(target);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            SharedTenantRestoreService.RestoreAsync(backup.DataArchive, backup.KeysArchive, TenantA, target));

        Assert.Contains("same release", error.Message);
        Assert.Equal(before, Snapshot(target));
    }

    // ── Fixture ─────────────────────────────────────────────────────────────────────────────────

    private async Task<(SharedTenantBackupResult Backup, SharedTenantBackupSources Target)> BackupAndTargetAsync(
        bool withUserA = true, bool userAOwnedByB = false, bool disjointIds = true, bool provisionA = true)
    {
        var backup = await SharedTenantBackupService.CaptureAsync(TenantA, await SourceAsync(), Path.Combine(_root, "backup"));
        return (backup, await TargetAsync(withUserA, userAOwnedByB, disjointIds, provisionA));
    }

    /// <summary>The source Shared store: A and B, each with a job, report, ACLs, metering and files.</summary>
    private async Task<SharedTenantBackupSources> SourceAsync(string name = "source")
    {
        var sources = Sources(name);
        await using (var db = Portal(sources))
        {
            await db.Database.MigrateAsync();
            // B first, so A's generated ids sit above the ids B takes on the target.
            await SeedPortalAsync(db, TenantB, 102, 202, 302, MarkerB);
            await SeedPortalAsync(db, TenantA, UserA, 201, 301, MarkerA);
        }
        var store = new SQLiteJobHistoryStore(sources.OrchestratorDatabase);
        await store.InitializeAsync();
        foreach (var (tenant, marker) in new[] { (TenantB, MarkerB), (TenantA, MarkerA) })
        {
            await SeedOrchestratorAsync(store, tenant, marker);
            await MeterAsync(sources, tenant);
            WriteFiles(sources, tenant, marker);
        }
        SqliteConnection.ClearAllPools();
        return sources;
    }

    /// <summary>
    /// The target Shared store, serving B, with A provisioned (control plane and the Portal rows the
    /// lifecycle saga writes) and A's user created. B's generated ids stay below A's unless
    /// <paramref name="disjointIds"/> is false, when B has a second report holding A's report id.
    /// </summary>
    private async Task<SharedTenantBackupSources> TargetAsync(
        bool withUserA = true, bool userAOwnedByB = false, bool disjointIds = true, bool provisionA = true)
    {
        var target = Sources("target");
        await using (var db = Portal(target))
        {
            await db.Database.MigrateAsync();
            await SeedPortalAsync(db, TenantB, 102, 202, 302, MarkerB);
            if (!disjointIds)
                db.Reports.Add(new Report
                {
                    TenantId = TenantB,
                    FolderId = 302,
                    Name = $"{MarkerB}-second",
                    ScriptPath = $"{MarkerB}/second.rptsql",
                    ScriptLastModified = DateTime.UtcNow,
                    CreatedBy = 102,
                });
            if (withUserA || userAOwnedByB)
                db.Users.Add(new PortalUser
                {
                    Id = UserA,
                    TenantId = userAOwnedByB ? TenantB : TenantA,
                    UserName = userAOwnedByB ? $"{MarkerB}-second" : $"{MarkerA}-user",
                    NormalizedUserName = (userAOwnedByB ? $"{MarkerB}-second" : $"{MarkerA}-user").ToUpperInvariant(),
                });
            if (provisionA)
                db.SharedTenantResources.Add(new SharedTenantResource
                {
                    TenantId = TenantA,
                    Kind = "storage",
                    LogicalId = "root",
                    ScopedId = "target-scoped-storage",
                    CreatedAtUtc = DateTime.UtcNow,
                    UpdatedAtUtc = DateTime.UtcNow,
                });
            await db.SaveChangesAsync();
        }

        var store = new SQLiteJobHistoryStore(target.OrchestratorDatabase);
        await store.InitializeAsync();
        await SeedOrchestratorAsync(store, TenantB, MarkerB);
        await MeterAsync(target, TenantB);
        WriteFiles(target, TenantB, MarkerB);
        foreach (var tenant in provisionA ? new[] { TenantA, TenantB } : [TenantB])
            await store.ApplySharedTenantLifecycleAsync(TenantContext.FromVerifiedCredential(tenant),
                new SharedTenantLifecycleCommand($"provision-{tenant}", SharedTenantLifecycleKind.Provision, "operator",
                    $"authorization-{tenant}", "v0.24.0", 2, 256, 2, DateTimeOffset.UtcNow));
        SqliteConnection.ClearAllPools();
        return target;
    }

    private SharedTenantBackupSources Sources(string name)
    {
        var root = Path.Combine(_root, name);
        Directory.CreateDirectory(root);
        return new SharedTenantBackupSources(
            Path.Combine(root, "portal.db"), Path.Combine(root, "orchestrator.db"),
            Path.Combine(root, "Reports"), Path.Combine(root, "data", "datasets"),
            Path.Combine(root, "Snapshots"), Path.Combine(root, "data", "maps"));
    }

    private static PortalDbContext Portal(SharedTenantBackupSources sources) =>
        new(new DbContextOptionsBuilder<PortalDbContext>().UseSqlite($"Data Source={sources.PortalDatabase}").Options);

    private static async Task SeedPortalAsync(PortalDbContext db, string tenant, int userId, int groupId, int folderId, string marker)
    {
        await SharedTenantSeed.SeedPortalTenantAsync(db, tenant, userId, groupId, folderId, marker);
        var report = await db.Reports.IgnoreQueryFilters().SingleAsync(r => r.TenantId == tenant);
        var connection = await db.PortalSharedConnections.IgnoreQueryFilters().SingleAsync(c => c.TenantId == tenant);
        db.AddRange(
            new ReportAcl { ReportId = report.Id, GroupId = groupId, Permission = FolderPermission.Read },
            new SharedConnectionAcl { TenantId = tenant, SharedConnectionId = connection.Id, GroupId = groupId },
            new PortalExecutionJob { Id = $"{marker}-execution", TenantId = tenant, ReportId = report.Id, UserId = userId, Status = "Pending" });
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
        await store.SaveObjectGrantAsync(new OrchestratorObjectGrant(job.Id.Value, OrchestratorObjectKind.Job,
            OrchestratorPrincipalKind.User, $"{marker}@example.test", OrchestratorObjectPermission.Read, $"{marker}-admin"));
        // A lease held at backup time: restore must not carry it over.
        Assert.NotNull(await store.AcquireJobLeaseAsync(job.Id, $"{marker}-node", TimeSpan.FromHours(1)));
    }

    private static Task MeterAsync(SharedTenantBackupSources sources, string tenant) =>
        new RelationalTenantMeteringLedger(new SqliteOrchestratorDialect($"Data Source={sources.OrchestratorDatabase}"))
            .AppendAsync(TenantContext.FromVerifiedCredential(tenant), new TenantMeteringEvent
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

    private static void WriteFiles(SharedTenantBackupSources sources, string tenant, string marker)
    {
        Write(Path.Combine(sources.ScriptRoot, tenant, marker, "report.rptsql"), $"-- {marker} report");
        Write(Path.Combine(sources.ScriptRoot, tenant, "pipelines", marker + ".etlsql"), $"-- {marker} job");
        Write(Path.Combine(sources.SnapshotRoot, tenant, marker + ".snapshot"), $"{marker} snapshot");
    }

    private static void Write(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    // ── Evidence ────────────────────────────────────────────────────────────────────────────────

    /// <summary>Every row of both stores and every file under the artifact roots, hashed.</summary>
    private static string Snapshot(SharedTenantBackupSources target)
    {
        SqliteConnection.ClearAllPools();
        var text = new StringBuilder();
        foreach (var database in new[] { target.PortalDatabase, target.OrchestratorDatabase })
        {
            using var connection = new SqliteConnection($"Data Source={database};Mode=ReadOnly;Pooling=False");
            connection.Open();
            var tables = new List<string>();
            using (var list = connection.CreateCommand())
            {
                list.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' ORDER BY name;";
                using var reader = list.ExecuteReader();
                while (reader.Read()) tables.Add(reader.GetString(0));
            }
            foreach (var table in tables)
            {
                using var select = connection.CreateCommand();
                select.CommandText = $"SELECT * FROM [{table}];";
                using var reader = select.ExecuteReader();
                var rows = new List<string>();
                while (reader.Read())
                    rows.Add(string.Join("|", Enumerable.Range(0, reader.FieldCount)
                        .Select(i => reader.IsDBNull(i) ? "null" : Convert.ToString(reader.GetValue(i)))));
                rows.Sort(StringComparer.Ordinal);
                text.AppendLine(table).AppendLine(string.Join("\n", rows));
            }
        }
        foreach (var root in new[] { target.ScriptRoot, target.DatasetRoot, target.SnapshotRoot, target.MapRoot })
        {
            if (!Directory.Exists(root)) continue;
            foreach (var entry in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
                text.AppendLine(Path.GetRelativePath(root, entry)).AppendLine(File.Exists(entry) ? File.ReadAllText(entry) : "<dir>");
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    /// <summary>One tenant's backed-up state, read through its own capture.</summary>
    private async Task<Dictionary<string, string>> TenantStateAsync(SharedTenantBackupSources target, string tenant)
    {
        var backup = await SharedTenantBackupService.CaptureAsync(tenant, target, Path.Combine(_root, $"state-{Guid.NewGuid():N}"));
        var contents = await SharedTenantBackupService.ReadAsync(backup.DataArchive, backup.KeysArchive);
        return SharedTenantBackupService.CapturedSurfaces.ToDictionary(s => s.SurfaceId, s => s.Host == SurfaceHost.Artifact
            ? string.Join("\n", Files(contents.Surfaces[s.SurfaceId]))
            : string.Join("\n", Comparable("", contents.Surfaces[s.SurfaceId])));
    }

    private static async Task<long> FenceEpochAsync(SharedTenantBackupSources target)
    {
        await using var connection = new SqliteConnection($"Data Source={target.OrchestratorDatabase};Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT fence_epoch FROM shared_tenant_control_planes WHERE tenant_id = '{TenantA}';";
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static async Task<long> LedgerRowsAsync(SharedTenantBackupSources target, string tenant)
    {
        await using var connection = new SqliteConnection($"Data Source={target.OrchestratorDatabase};Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM tenant_metering_ledger WHERE tenant_id = $tenant;";
        command.Parameters.AddWithValue("$tenant", tenant);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static async Task ExecuteAsync(string database, string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={database};Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static List<JsonObject> Rows(SharedTenantBackupContents contents, string surfaceId) =>
        Encoding.UTF8.GetString(contents.Surfaces[surfaceId]).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonNode.Parse(line)!.AsObject()).ToList();

    private static List<string> Comparable(string surfaceId, byte[] plaintext)
    {
        var rows = Encoding.UTF8.GetString(plaintext).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonNode.Parse(line)!.AsObject()).ToList();
        foreach (var row in rows)
            foreach (var column in Rebound.GetValueOrDefault(surfaceId, []))
                row.Remove(column);
        return [.. rows.Select(r => r.ToJsonString()).Order(StringComparer.Ordinal)];
    }

    private static List<string> Files(byte[] zipBytes)
    {
        using var zip = new ZipArchive(new MemoryStream(zipBytes));
        return [.. zip.Entries.Select(e =>
        {
            using var reader = new StreamReader(e.Open());
            return e.FullName + "=" + reader.ReadToEnd();
        }).Order(StringComparer.Ordinal)];
    }

    private string CopyWith(string archive, string entryName, Action<byte[]> change)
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
        change(bytes);
        entry.Delete();
        using (var stream = zip.CreateEntry(entryName).Open())
            stream.Write(bytes);
        return copy;
    }
}
