using System.Text.Json;
using ETL_SQL.Core;
using ETL_SQL.Core.Common;
using ETL_SQL.Portal;
using ETL_SQL.Portal.Data;
using ETL_SQL.Portal.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace ETL_SQL.Portal.Tests;

public sealed class DatasetAtRestKeyVerificationServiceTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "dataset_key_verify_" + Guid.NewGuid().ToString("N")[..8]);

    private static readonly string KeyV1 = Convert.ToBase64String(Enumerable.Repeat((byte)51, 32).ToArray());
    private static readonly string KeyV2 = Convert.ToBase64String(Enumerable.Repeat((byte)62, 32).ToArray());

    public DatasetAtRestKeyVerificationServiceTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public async Task VerifyDatasetsAsync_DetectsVerifiedDriftUnstampedUnavailableAndMissing()
    {
        var dir = CreateDir("verify");
        var okPath = Path.Combine(dir, "ok.parquet");
        var driftPath = Path.Combine(dir, "drift.parquet");
        var unstampedPath = Path.Combine(dir, "unstamped.parquet");
        var unavailPath = Path.Combine(dir, "unavail.parquet");
        var missingPath = Path.Combine(dir, "missing.parquet");

        await WriteEncryptedAsync(okPath, KeyV2, "ok");
        await WriteEncryptedAsync(driftPath, KeyV1, "encrypted-with-v1-but-stamped-v2");
        await WriteEncryptedAsync(unstampedPath, KeyV1, "legacy");
        await WriteEncryptedAsync(unavailPath, KeyV1, "old");

        await using var db = OpenDb(Path.Combine(dir, "portal.db"));
        db.Datasets.AddRange(
            NewDataset("#ok", okPath, "v2"),
            NewDataset("#drift", driftPath, "v2"),
            NewDataset("#unstamped", unstampedPath, null),
            NewDataset("#unavail", unavailPath, "v0"),
            NewDataset("#missing", missingPath, "v2"));
        await db.SaveChangesAsync();

        var cfg = NewConfig(dir, KeyV2, "v2", KeyV1, "v1");
        var report = await new DatasetAtRestKeyVerificationService(
            db, cfg, NullLogger<DatasetAtRestKeyVerificationService>.Instance)
            .VerifyDatasetsAsync();

        Assert.Equal(5, report.TotalDatasets);
        Assert.Equal(1, report.VerifiedCount);
        Assert.Equal(1, report.UnstampedCount);
        Assert.Equal(3, report.FailedCount);
        Assert.Equal(DatasetKeyVerificationStatus.Verified, report.Items.Single(i => i.DatasetName == "#ok").Status);
        Assert.Equal(DatasetKeyVerificationStatus.DecryptFailed, report.Items.Single(i => i.DatasetName == "#drift").Status);
        Assert.Equal(DatasetKeyVerificationStatus.Unstamped, report.Items.Single(i => i.DatasetName == "#unstamped").Status);
        Assert.Equal(DatasetKeyVerificationStatus.KeyUnavailable, report.Items.Single(i => i.DatasetName == "#unavail").Status);
        Assert.Equal(DatasetKeyVerificationStatus.FileMissing, report.Items.Single(i => i.DatasetName == "#missing").Status);

        var staging = Path.Combine(dir, DatasetAtRestRotationStaging.StagingDirectoryName);
        Assert.Empty(Directory.EnumerateFiles(staging));

        var json = JsonSerializer.Serialize(report);
        Assert.DoesNotContain(KeyV1, json, StringComparison.Ordinal);
        Assert.DoesNotContain(KeyV2, json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CanRetireKeyVersionAsync_BlocksUntilCleanAndAllowsOnlyWhenSafe()
    {
        var dir = CreateDir("retire");
        var path = Path.Combine(dir, "sales.parquet");
        await WriteEncryptedAsync(path, KeyV1, "sales");

        await using var db = OpenDb(Path.Combine(dir, "portal.db"));
        var row = NewDataset("#sales", path, "v1");
        db.Datasets.Add(row);
        await db.SaveChangesAsync();

        var cfg = NewConfig(dir, KeyV2, "v2", KeyV1, "v1");
        var svc = new DatasetAtRestKeyVerificationService(
            db, cfg, NullLogger<DatasetAtRestKeyVerificationService>.Instance);

        // (a) Still stamped with v1 -> blocked.
        var blockedUsing = await svc.CanRetireKeyVersionAsync("v1");
        Assert.False(blockedUsing.SafeToRetire);
        Assert.Equal(1, blockedUsing.DatasetsUsingVersion);

        // (b) Unstamped dataset -> blocked.
        row.AtRestKeyVersion = null;
        await db.SaveChangesAsync();
        var blockedUnstamped = await svc.CanRetireKeyVersionAsync("v1");
        Assert.False(blockedUnstamped.SafeToRetire);
        Assert.Equal(1, blockedUnstamped.UnstampedDatasets);

        // Rotate/update to v2 with valid v2 ciphertext.
        await WriteEncryptedAsync(path, KeyV2, "sales");
        row.AtRestKeyVersion = "v2";
        await db.SaveChangesAsync();

        // (c) Pending journal referencing v1 -> blocked.
        var staging = DatasetAtRestRotationStaging.EnsureStagingDirectory(dir);
        var journalPath = DatasetAtRestRotationStaging.GetJournalPath(staging, "pending-v1");
        DatasetAtRestRotationStaging.WriteAtomic(journalPath, new DatasetRotationJournalEntry(
            SchemaVersion: 1,
            JournalId: "pending-v1",
            TenantId: "portal-host",
            DatasetId: row.Id,
            DatasetName: row.Name,
            DatasetPath: path,
            SourceVersion: "v1",
            TargetVersion: "v2",
            Phase: DatasetRotationPhase.BackupCreated,
            PlainPath: Path.Combine(staging, "p.tmp"),
            StagedPath: Path.Combine(staging, "s.tmp"),
            BackupPath: Path.Combine(staging, "b.tmp"),
            UpdatedUtc: DateTime.UtcNow));

        var blockedJournal = await svc.CanRetireKeyVersionAsync("v1");
        Assert.False(blockedJournal.SafeToRetire);
        Assert.Equal(1, blockedJournal.PendingJournalsReferencingVersion);

        // Remove journal -> still blocked until report snapshots and historical backups are cleared.
        File.Delete(journalPath);
        var blockedSnapshots = await svc.CanRetireKeyVersionAsync("v1");
        Assert.False(blockedSnapshots.SafeToRetire);
        Assert.Contains(blockedSnapshots.BlockingReasons,
            r => r.Contains("report snapshots", StringComparison.OrdinalIgnoreCase));

        // Explicit confirmation that snapshots and backups are cleared -> safe to retire v1.
        var allowed = await svc.CanRetireKeyVersionAsync("v1", reportSnapshotsAndBackupsCleared: true);
        Assert.True(allowed.SafeToRetire);
        Assert.Empty(allowed.BlockingReasons);

        var json = JsonSerializer.Serialize(allowed);
        Assert.DoesNotContain(KeyV1, json, StringComparison.Ordinal);
        Assert.DoesNotContain(KeyV2, json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InventoryLegacyUnstampedAsync_IsReadOnlyAndIdentifiesVerifiedVersion()
    {
        var dir = CreateDir("inventory");
        var legacyPath = Path.Combine(dir, "legacy.parquet");
        await WriteEncryptedAsync(legacyPath, KeyV1, "legacy-data");

        await using var db = OpenDb(Path.Combine(dir, "portal.db"));
        var row = NewDataset("#legacy", legacyPath, null, DatasetEncryptionMode.KeyFile);
        db.Datasets.Add(row);
        await db.SaveChangesAsync();

        var cfg = NewConfig(dir, KeyV2, "v2", KeyV1, "v1");
        var inventory = await new DatasetAtRestKeyVerificationService(
            db, cfg, NullLogger<DatasetAtRestKeyVerificationService>.Instance)
            .InventoryLegacyUnstampedAsync(["v2", "v1"]);

        var item = Assert.Single(inventory);
        Assert.Equal(row.Id, item.DatasetId);
        Assert.Equal("parquet", item.Format);
        Assert.Equal(DatasetEncryptionMode.KeyFile, item.EncryptionMode);
        Assert.Equal("v1", item.VerifiedSourceVersion);
        Assert.Equal("VerifiedCandidate", item.Status);

        // Inventory must never mutate DB stamps.
        Assert.Null((await db.Datasets.SingleAsync()).AtRestKeyVersion);

        var json = JsonSerializer.Serialize(inventory);
        Assert.DoesNotContain(KeyV1, json, StringComparison.Ordinal);
        Assert.DoesNotContain(KeyV2, json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MigrateUnstampedDatasetAsync_RequiresAuthorizationTenantMatchAndVerifiedDecryption()
    {
        var dir = CreateDir("migrate");
        var path = Path.Combine(dir, "legacy.parquet");
        await WriteEncryptedAsync(path, KeyV1, "legacy-payload");

        await using var db = OpenDb(Path.Combine(dir, "portal.db"));
        var row = NewDataset("#legacy", path, null, DatasetEncryptionMode.KeyFile, tenantId: "tenant-alpha");
        var otherTenantRow = NewDataset("#other", path, null, DatasetEncryptionMode.KeyFile, tenantId: "tenant-beta");
        db.Datasets.AddRange(row, otherTenantRow);
        await db.SaveChangesAsync();

        var cfg = NewConfig(dir, KeyV2, "v2", KeyV1, "v1");
        cfg.TenantId = "tenant-alpha";
        var svc = new DatasetAtRestKeyVerificationService(
            db, cfg, NullLogger<DatasetAtRestKeyVerificationService>.Instance);

        // Owner authorization required.
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            svc.MigrateUnstampedDatasetAsync(row.Id, "v1", ownerAuthorized: false));

        // Cross-tenant dataset ID refused.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            svc.MigrateUnstampedDatasetAsync(otherTenantRow.Id, "v1", ownerAuthorized: true));

        // Wrong candidate version MUST NOT stamp DB.
        var wrongKeyResult = await svc.MigrateUnstampedDatasetAsync(row.Id, "v2", ownerAuthorized: true);
        Assert.False(wrongKeyResult.Migrated);
        Assert.Null((await db.Datasets.SingleAsync(d => d.Id == row.Id)).AtRestKeyVersion);

        // Correct candidate version verifies decryption and stamps DB.
        var okResult = await svc.MigrateUnstampedDatasetAsync(row.Id, "v1", ownerAuthorized: true);
        Assert.True(okResult.Migrated);
        Assert.Equal("v1", (await db.Datasets.SingleAsync(d => d.Id == row.Id)).AtRestKeyVersion);

        var json = JsonSerializer.Serialize(okResult);
        Assert.DoesNotContain(KeyV1, json, StringComparison.Ordinal);
        Assert.DoesNotContain(KeyV2, json, StringComparison.Ordinal);
    }

    private string CreateDir(string name)
    {
        var dir = Path.Combine(_root, name);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static PortalDbContext OpenDb(string dbPath)
    {
        var options = new DbContextOptionsBuilder<PortalDbContext>()
            .UseSqlite($"Data Source={dbPath}")
            .Options;
        var db = new PortalDbContext(options);
        db.Database.EnsureCreated();
        return db;
    }

    private static Dataset NewDataset(
        string name,
        string path,
        string? version,
        DatasetEncryptionMode mode = DatasetEncryptionMode.Password,
        string tenantId = "portal-host") => new()
        {
            TenantId = tenantId,
            Name = name,
            FolderPath = "/",
            ParquetFilePath = path,
            AtRestKeyVersion = version,
            EncryptionMode = mode
        };

    private static PortalConfig NewConfig(
        string rootDir, string currentKey, string currentVersion, string previousKey, string previousVersion)
    {
        var cfg = new PortalConfig
        {
            DatasetRootPath = rootDir,
            Dataset = new DatasetConfig
            {
                AtRestKey = currentKey,
                AtRestKeyVersion = currentVersion
            }
        };
        cfg.Dataset.PreviousAtRestKeys[previousVersion] = previousKey;
        return cfg;
    }

    private async Task WriteEncryptedAsync(string path, string key, string payload)
    {
        var plain = Path.Combine(_root, Guid.NewGuid() + ".txt");
        File.WriteAllText(plain, payload);
        await PasswordOptions(key).EncryptFileAsync(plain, path);
        File.Delete(plain);
    }

    private static EncryptionOptions PasswordOptions(string key) =>
        EncryptionOptions.ForDatasetFile(new()
        {
            ["ENCRYPT"] = "PASSWORD",
            ["PASSWORD"] = key
        });
}
