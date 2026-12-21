using System.Text.Json;
using System.Text.Json.Serialization;
using ETL_SQL.Core;
using ETL_SQL.Core.Common;
using ETL_SQL.Portal;
using ETL_SQL.Portal.Data;
using ETL_SQL.Portal.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace ETL_SQL.Portal.Tests;

public sealed class DatasetAtRestKeyRotationRecoveryTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "dataset_key_recovery_" + Guid.NewGuid().ToString("N")[..8]);

    private static readonly string KeyV1 = Convert.ToBase64String(Enumerable.Repeat((byte)11, 32).ToArray());
    private static readonly string KeyV2 = Convert.ToBase64String(Enumerable.Repeat((byte)22, 32).ToArray());

    private static readonly JsonSerializerOptions JournalJsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public DatasetAtRestKeyRotationRecoveryTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public async Task NormalRotation_UsesProtectedStagingAndLeavesNoArtifactsBehind()
    {
        var liveDir = CreateDir("normal");
        var dataPath = Path.Combine(liveDir, "orders.parquet");
        await WriteEncryptedAsync(dataPath, KeyV1, "orders-v1");
        var dbPath = Path.Combine(liveDir, "portal.db");
        await using var db = OpenDb(dbPath);
        SeedDataset(db, dataPath, "v1");

        var config = NewConfig(liveDir, KeyV2, "v2", KeyV1, "v1");
        var phases = new List<DatasetRotationPhase>();
        var svc = new DatasetAtRestKeyRotationService(
            db, config, NullLogger<DatasetAtRestKeyRotationService>.Instance,
            keyProvider: null, tenantScope: null,
            onPhasePersisted: (phase, _) =>
            {
                phases.Add(phase);
                return Task.CompletedTask;
            });

        var result = await svc.RotateAsync();

        Assert.Equal(1, result.Rotated);
        Assert.Equal(
            [
                DatasetRotationPhase.Prepared,
                DatasetRotationPhase.BackupCreated,
                DatasetRotationPhase.CiphertextReplaced,
                DatasetRotationPhase.MetadataCommitted
            ],
            phases);
        var rotated = await db.Datasets.SingleAsync();
        Assert.Equal("orders-v1", await ReadEncryptedAsync(rotated.ParquetFilePath, KeyV2));
        Assert.Equal("v2", rotated.AtRestKeyVersion);

        // DI-1 keeps the superseded previous file with a retention marker until cleanup;
        // no leftover temp/plaintext files appear alongside the dataset or in staging.
        Assert.NotEqual(Path.GetFullPath(dataPath), Path.GetFullPath(rotated.ParquetFilePath));
        Assert.True(File.Exists(dataPath + DatasetFileVersions.MarkerSuffix));
        Assert.Equal(2, Directory.EnumerateFiles(liveDir, "*.parquet").Count());
        var staging = Path.Combine(liveDir, DatasetAtRestRotationStaging.StagingDirectoryName);
        Assert.Empty(NonLockFiles(staging));
    }

    [Theory]
    [InlineData(DatasetRotationPhase.Prepared)]
    [InlineData(DatasetRotationPhase.BackupCreated)]
    public async Task Recover_CrashBeforeReplace_RevertsAndCleansStaging(DatasetRotationPhase targetPhase)
    {
        var (snapDir, snapDbPath, snapDataPath) = await CaptureCrashSnapshotAsync(targetPhase);

        // Leave a synthetic plaintext file to confirm recovery removes abandoned plaintext.
        var staging = Path.Combine(snapDir, DatasetAtRestRotationStaging.StagingDirectoryName);
        var journalFile = Assert.Single(Directory.EnumerateFiles(staging, "journal-*.json"));
        var entry = JsonSerializer.Deserialize<DatasetRotationJournalEntry>(
            File.ReadAllText(journalFile), JournalJsonOptions)!;
        await File.WriteAllTextAsync(entry.PlainPath, "plaintext-leftover");

        await using var recoveryDb = OpenDb(snapDbPath);
        var config = NewConfig(snapDir, KeyV2, "v2", KeyV1, "v1");
        var recovery = await new DatasetAtRestKeyRotationService(
            recoveryDb, config, NullLogger<DatasetAtRestKeyRotationService>.Instance)
            .RecoverInterruptedRotationsAsync();

        Assert.Equal(0, recovery.RecoveredCompleted);
        Assert.Equal(1, recovery.RecoveredReverted);
        Assert.Equal(0, recovery.UnrecoveredFailures);
        Assert.Equal("snapshot-payload", await ReadEncryptedAsync(snapDataPath, KeyV1));
        Assert.Equal("v1", (await recoveryDb.Datasets.SingleAsync()).AtRestKeyVersion);
        Assert.False(File.Exists(entry.PlainPath));
        Assert.Empty(NonLockFiles(staging));
    }

    [Fact]
    public async Task Recover_CrashAfterCiphertextReplacedBeforeMetadataCommit_CompletesForward()
    {
        var (snapDir, snapDbPath, _) = await CaptureCrashSnapshotAsync(DatasetRotationPhase.CiphertextReplaced);
        var staging = Path.Combine(snapDir, DatasetAtRestRotationStaging.StagingDirectoryName);
        var jf = Assert.Single(Directory.EnumerateFiles(staging, "journal-*.json"));
        Assert.True(DatasetAtRestRotationStaging.TryRead(jf, out var entry));

        await using var recoveryDb = OpenDb(snapDbPath);
        Assert.Equal("v1", (await recoveryDb.Datasets.SingleAsync()).AtRestKeyVersion);
        Assert.Equal("snapshot-payload", await ReadEncryptedAsync(entry!.DatasetPath, KeyV2));

        var config = NewConfig(snapDir, KeyV2, "v2", KeyV1, "v1");
        var recovery = await new DatasetAtRestKeyRotationService(
            recoveryDb, config, NullLogger<DatasetAtRestKeyRotationService>.Instance)
            .RecoverInterruptedRotationsAsync();

        Assert.Equal(1, recovery.RecoveredCompleted);
        Assert.Equal(0, recovery.RecoveredReverted);
        Assert.Equal(0, recovery.UnrecoveredFailures);
        var recovered = await recoveryDb.Datasets.SingleAsync();
        Assert.Equal("v2", recovered.AtRestKeyVersion);
        Assert.Equal("snapshot-payload", await ReadEncryptedAsync(recovered.ParquetFilePath, KeyV2));

        Assert.Empty(NonLockFiles(staging));
    }

    [Fact]
    public async Task Recover_CrashAfterCiphertextReplacedWithCorruptedCiphertext_RevertsFromBackup()
    {
        var (snapDir, snapDbPath, _) = await CaptureCrashSnapshotAsync(DatasetRotationPhase.CiphertextReplaced);
        var staging = Path.Combine(snapDir, DatasetAtRestRotationStaging.StagingDirectoryName);
        var jf = Assert.Single(Directory.EnumerateFiles(staging, "journal-*.json"));
        Assert.True(DatasetAtRestRotationStaging.TryRead(jf, out var entry));
        await File.WriteAllBytesAsync(entry!.DatasetPath, [0xDE, 0xAD, 0xBE, 0xEF]);

        await using var recoveryDb = OpenDb(snapDbPath);
        var config = NewConfig(snapDir, KeyV2, "v2", KeyV1, "v1");
        var recovery = await new DatasetAtRestKeyRotationService(
            recoveryDb, config, NullLogger<DatasetAtRestKeyRotationService>.Instance)
            .RecoverInterruptedRotationsAsync();

        Assert.Equal(0, recovery.RecoveredCompleted);
        Assert.Equal(1, recovery.RecoveredReverted);
        Assert.Equal(0, recovery.UnrecoveredFailures);
        var recovered = await recoveryDb.Datasets.SingleAsync();
        Assert.Equal("v1", recovered.AtRestKeyVersion);
        Assert.Equal("snapshot-payload", await ReadEncryptedAsync(entry.DatasetPath, KeyV1));

        Assert.Empty(NonLockFiles(staging));
    }

    [Fact]
    public async Task Recover_CrashAfterMetadataCommitted_CleansUpBackupAndJournal()
    {
        var (snapDir, snapDbPath, _) = await CaptureCrashSnapshotAsync(DatasetRotationPhase.MetadataCommitted);

        await using var recoveryDb = OpenDb(snapDbPath);
        Assert.Equal("v2", (await recoveryDb.Datasets.SingleAsync()).AtRestKeyVersion);

        var config = NewConfig(snapDir, KeyV2, "v2", KeyV1, "v1");
        var recovery = await new DatasetAtRestKeyRotationService(
            recoveryDb, config, NullLogger<DatasetAtRestKeyRotationService>.Instance)
            .RecoverInterruptedRotationsAsync();

        Assert.Equal(1, recovery.RecoveredCompleted);
        Assert.Equal(0, recovery.RecoveredReverted);
        Assert.Equal(0, recovery.UnrecoveredFailures);
        var recovered = await recoveryDb.Datasets.SingleAsync();
        Assert.Equal("v2", recovered.AtRestKeyVersion);
        Assert.Equal("snapshot-payload", await ReadEncryptedAsync(recovered.ParquetFilePath, KeyV2));

        var staging = Path.Combine(snapDir, DatasetAtRestRotationStaging.StagingDirectoryName);
        Assert.Empty(NonLockFiles(staging));
    }

    [Fact]
    public async Task S2_1_CrashBetweenReplaceAndJournalUpdate_RollsForwardConsistently()
    {
        var (snapDir, snapDbPath, _) = await CaptureCrashSnapshotAsync(DatasetRotationPhase.CiphertextReplaced);
        var staging = Path.Combine(snapDir, DatasetAtRestRotationStaging.StagingDirectoryName);
        var jf = Assert.Single(Directory.EnumerateFiles(staging, "journal-*.json"));
        Assert.True(DatasetAtRestRotationStaging.TryRead(jf, out var entry));
        DatasetAtRestRotationStaging.WriteAtomic(jf, entry! with { Phase = DatasetRotationPhase.BackupCreated });

        await using var db = OpenDb(snapDbPath);
        var recovery = await new DatasetAtRestKeyRotationService(
            db, NewConfig(snapDir, KeyV2, "v2", KeyV1, "v1"),
            NullLogger<DatasetAtRestKeyRotationService>.Instance)
            .RecoverInterruptedRotationsAsync();

        Assert.Equal(1, recovery.RecoveredCompleted);
        Assert.Equal(0, recovery.UnrecoveredFailures);
        var recovered = await db.Datasets.SingleAsync();
        Assert.Equal("v2", recovered.AtRestKeyVersion);
        Assert.Equal("snapshot-payload", await ReadEncryptedAsync(recovered.ParquetFilePath, KeyV2));
        Assert.Empty(NonLockFiles(staging));
    }

    [Fact]
    public async Task S2_2_JournalWriteFailureAfterMetadataCommit_DoesNotRevertLiveFile()
    {
        var dir = CreateDir("s2-2");
        var data = Path.Combine(dir, "data.parquet");
        await WriteEncryptedAsync(data, KeyV1, "payload-s2-2");
        await using var db = OpenDb(Path.Combine(dir, "portal.db"));
        SeedDataset(db, data, "v1");

        FileStream? block = null;
        var staging = Path.Combine(dir, DatasetAtRestRotationStaging.StagingDirectoryName);
        try
        {
            var result = await new DatasetAtRestKeyRotationService(
                db, NewConfig(dir, KeyV2, "v2", KeyV1, "v1"),
                NullLogger<DatasetAtRestKeyRotationService>.Instance,
                keyProvider: null, tenantScope: null,
                onPhasePersisted: (p, _) =>
                {
                    if (p == DatasetRotationPhase.CiphertextReplaced)
                    {
                        block = new FileStream(
                            Directory.EnumerateFiles(staging, "journal-*.json").Single() + ".tmp",
                            FileMode.Create, FileAccess.Write, FileShare.None);
                    }
                    return Task.CompletedTask;
                }).RotateAsync();

            Assert.Equal(1, result.Rotated);
            Assert.Empty(result.FailedDatasets);
        }
        finally
        {
            block?.Dispose();
        }

        Assert.NotNull(block);
        db.ChangeTracker.Clear();
        var rotated = await db.Datasets.SingleAsync();
        Assert.Equal("v2", rotated.AtRestKeyVersion);
        Assert.Equal("payload-s2-2", await ReadEncryptedAsync(rotated.ParquetFilePath, KeyV2));
        // Backup and journal are preserved until subsequent verified recovery.
        Assert.NotEmpty(Directory.EnumerateFiles(staging, "journal-*.json"));

        var recovery = await new DatasetAtRestKeyRotationService(
            db, NewConfig(dir, KeyV2, "v2", KeyV1, "v1"),
            NullLogger<DatasetAtRestKeyRotationService>.Instance)
            .RecoverInterruptedRotationsAsync();
        Assert.Equal(1, recovery.RecoveredCompleted);
        Assert.Equal(0, recovery.UnrecoveredFailures);
        Assert.Empty(NonLockFiles(staging));
    }

    [Fact]
    public async Task S2_3_FailedRestoreAfterReplace_RetainsBackupAndJournalAndRecovers()
    {
        if (!OperatingSystem.IsWindows())
            return; // POSIX rename succeeds over open read handles; Windows file-share locking exercises failed restore.

        var dir = CreateDir("s2-3");
        var data = Path.Combine(dir, "data.parquet");
        await WriteEncryptedAsync(data, KeyV1, "payload-s2-3");
        await using var db = OpenDb(Path.Combine(dir, "portal.db"));
        SeedDataset(db, data, "v1");

        FileStream? reader = null;
        try
        {
            var result = await new DatasetAtRestKeyRotationService(
                db, NewConfig(dir, KeyV2, "v2", KeyV1, "v1"),
                NullLogger<DatasetAtRestKeyRotationService>.Instance,
                keyProvider: null, tenantScope: null,
                onPhasePersisted: (p, _) =>
                {
                    if (p != DatasetRotationPhase.CiphertextReplaced)
                        return Task.CompletedTask;
                    reader = new FileStream(data, FileMode.Open, FileAccess.Read, FileShare.Read);
                    throw new IOException("synthetic failure after replace");
                }).RotateAsync();
            Assert.Equal(["#snap"], result.FailedDatasets);
        }
        finally
        {
            reader?.Dispose();
        }

        var staging = Path.Combine(dir, DatasetAtRestRotationStaging.StagingDirectoryName);
        Assert.NotEmpty(Directory.EnumerateFiles(staging, "journal-*.json"));
        Assert.NotEmpty(Directory.EnumerateFiles(staging, ".rotate-backup-*.parquet"));

        var recovery = await new DatasetAtRestKeyRotationService(
            db, NewConfig(dir, KeyV2, "v2", KeyV1, "v1"),
            NullLogger<DatasetAtRestKeyRotationService>.Instance)
            .RecoverInterruptedRotationsAsync();
        Assert.Equal(0, recovery.UnrecoveredFailures);
        db.ChangeTracker.Clear();
        var row = await db.Datasets.SingleAsync();
        var stamp = row.AtRestKeyVersion;
        Assert.Equal("payload-s2-3", await ReadEncryptedAsync(row.ParquetFilePath, stamp == "v2" ? KeyV2 : KeyV1));
        Assert.Empty(NonLockFiles(staging));
    }

    [Fact]
    public async Task S2_4_OrphanedVerifyPlaintextWithoutJournal_IsRemoved()
    {
        var dir = CreateDir("s2-4");
        var staging = DatasetAtRestRotationStaging.EnsureStagingDirectory(dir);
        var verifyLeftover = Path.Combine(staging, $".verify-plain-{Guid.NewGuid():N}.tmp");
        var rotatePlainLeftover = Path.Combine(staging, $".rotate-plain-{Guid.NewGuid():N}.parquet");
        await File.WriteAllTextAsync(verifyLeftover, "SYNTH_VERIFY_MARKER");
        await File.WriteAllTextAsync(rotatePlainLeftover, "SYNTH_PLAIN_MARKER");

        await using var db = OpenDb(Path.Combine(dir, "portal.db"));
        var recovery = await new DatasetAtRestKeyRotationService(
            db, NewConfig(dir, KeyV2, "v2", KeyV1, "v1"),
            NullLogger<DatasetAtRestKeyRotationService>.Instance)
            .RecoverInterruptedRotationsAsync();

        Assert.Equal(0, recovery.UnrecoveredFailures);
        Assert.False(File.Exists(verifyLeftover));
        Assert.False(File.Exists(rotatePlainLeftover));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task S2_5_JournalNamingALiveDatasetAsPlaintext_DeletesNothing(bool otherTenant)
    {
        var dir = CreateDir($"s2-5-{otherTenant}");
        var data = Path.Combine(dir, "live.parquet");
        await WriteEncryptedAsync(data, KeyV1, "payload-s2-5");
        await using var db = OpenDb(Path.Combine(dir, "portal.db"));
        SeedDataset(db, data, "v1");

        var staging = DatasetAtRestRotationStaging.EnsureStagingDirectory(dir);
        var cfg = NewConfig(dir, KeyV2, "v2", KeyV1, "v1");
        DatasetAtRestRotationStaging.WriteAtomic(
            DatasetAtRestRotationStaging.GetJournalPath(staging, "evil"),
            new DatasetRotationJournalEntry(
                1, "evil",
                otherTenant ? "tenant-other" : new DatasetTenantScope(cfg).TenantId,
                1, "#snap",
                Path.Combine(dir, "other.parquet"), "v1", "v2",
                DatasetRotationPhase.MetadataCommitted,
                data,
                Path.Combine(staging, ".rotate-evil.parquet"),
                Path.Combine(staging, ".rotate-backup-evil.parquet"),
                DateTime.UtcNow));

        var recovery = await new DatasetAtRestKeyRotationService(
            db, cfg, NullLogger<DatasetAtRestKeyRotationService>.Instance)
            .RecoverInterruptedRotationsAsync();

        Assert.Equal(1, recovery.UnrecoveredFailures);
        Assert.True(File.Exists(data));
    }

    [Fact]
    public async Task S2_6_StartupRecoveryHostedService_RecoversPendingJournal()
    {
        var (snapDir, snapDbPath, snapDataPath) = await CaptureCrashSnapshotAsync(DatasetRotationPhase.CiphertextReplaced);
        await using var db = OpenDb(snapDbPath);
        var cfg = NewConfig(snapDir, KeyV2, "v2", KeyV1, "v1");

        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        services.AddSingleton(cfg);
        services.AddSingleton(db);
        services.AddLogging();
        services.AddScoped<DatasetAtRestKeyRotationService>();
        using var provider = services.BuildServiceProvider();

        var hosted = new DatasetAtRestRotationRecoveryHostedService(
            provider.GetRequiredService<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(),
            NullLogger<DatasetAtRestRotationRecoveryHostedService>.Instance);
        await hosted.StartAsync(CancellationToken.None);

        db.ChangeTracker.Clear();
        var recovered = await db.Datasets.SingleAsync();
        Assert.Equal("v2", recovered.AtRestKeyVersion);
        Assert.Equal("snapshot-payload", await ReadEncryptedAsync(recovered.ParquetFilePath, KeyV2));
    }

    [Fact]
    public async Task S2_11_StaleJournalWithNewerDatabaseStamp_DoesNotOverwriteLiveData()
    {
        var (snapDir, snapDbPath, snapDataPath) = await CaptureCrashSnapshotAsync(DatasetRotationPhase.CiphertextReplaced);
        var keyV3 = Convert.ToBase64String(Enumerable.Repeat((byte)33, 32).ToArray());
        File.Delete(snapDataPath);
        await WriteEncryptedAsync(snapDataPath, keyV3, "newer-v3-payload");

        await using var db = OpenDb(snapDbPath);
        (await db.Datasets.SingleAsync()).AtRestKeyVersion = "v3";
        await db.SaveChangesAsync();

        var cfg = NewConfig(snapDir, keyV3, "v3", KeyV1, "v1");
        cfg.Dataset.PreviousAtRestKeys["v2"] = KeyV2;
        var recovery = await new DatasetAtRestKeyRotationService(
            db, cfg, NullLogger<DatasetAtRestKeyRotationService>.Instance)
            .RecoverInterruptedRotationsAsync();

        Assert.Equal(1, recovery.UnrecoveredFailures);
        Assert.Equal(0, recovery.RecoveredReverted);
        Assert.Equal("newer-v3-payload", await ReadEncryptedAsync(snapDataPath, keyV3));
    }

    [Fact]
    public async Task S2_7_ConcurrentRotation_AndSecondProcessLock_FailClosed()
    {
        var dir = CreateDir("s2-7");
        var data = Path.Combine(dir, "data.parquet");
        var dbPath = Path.Combine(dir, "portal.db");
        await WriteEncryptedAsync(data, KeyV1, "payload-s2-7");
        await using var db = OpenDb(dbPath);
        SeedDataset(db, data, "v1");
        var cfg = NewConfig(dir, KeyV2, "v2", KeyV1, "v1");

        var rivalRejected = false;
        var first = await new DatasetAtRestKeyRotationService(
            db, cfg, NullLogger<DatasetAtRestKeyRotationService>.Instance,
            keyProvider: null, tenantScope: null,
            onPhasePersisted: async (p, _) =>
            {
                if (p != DatasetRotationPhase.BackupCreated || rivalRejected)
                    return;
                await using var db2 = OpenDb(dbPath);
                await Assert.ThrowsAsync<DatasetRotationInProgressException>(
                    () => new DatasetAtRestKeyRotationService(
                        db2, cfg, NullLogger<DatasetAtRestKeyRotationService>.Instance)
                        .RotateAsync());
                rivalRejected = true;
            }).RotateAsync();

        Assert.True(rivalRejected);
        Assert.Equal(1, first.Rotated);
        Assert.Empty(first.FailedDatasets);
        var rotated = await db.Datasets.SingleAsync();
        Assert.Equal("v2", rotated.AtRestKeyVersion);
        Assert.Equal("payload-s2-7", await ReadEncryptedAsync(rotated.ParquetFilePath, KeyV2));

        // Real second OS process holding the lock blocks recovery fail-closed.
        var lockFile = Path.Combine(
            DatasetAtRestRotationStaging.EnsureStagingDirectory(dir),
            DatasetAtRestRotationLock.LockFileName);
        var escaped = lockFile.Replace("'", "''", StringComparison.Ordinal);
        using var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
            OperatingSystem.IsWindows() ? "powershell" : "sh",
            OperatingSystem.IsWindows()
                ? ["-NoProfile", "-Command", $"$f=[IO.File]::Open('{escaped}','OpenOrCreate','ReadWrite','None'); [Console]::Out.WriteLine('held'); [Console]::Out.Flush(); Start-Sleep 30"]
                : ["-c", $"exec 9>'{escaped}'; flock -n 9 || exit 2; echo held; sleep 30"])
        {
            RedirectStandardOutput = true,
            UseShellExecute = false
        })!;
        try
        {
            Assert.Equal("held", proc.StandardOutput.ReadLine());
            await Assert.ThrowsAsync<DatasetRotationInProgressException>(
                () => new DatasetAtRestKeyRotationService(
                    db, cfg, NullLogger<DatasetAtRestKeyRotationService>.Instance)
                    .RecoverInterruptedRotationsAsync());
        }
        finally
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            proc.WaitForExit();
        }
    }

    private static IEnumerable<string> NonLockFiles(string stagingDir) =>
        Directory.EnumerateFiles(stagingDir)
            .Where(p => !string.Equals(
                Path.GetFileName(p),
                DatasetAtRestRotationLock.LockFileName,
                StringComparison.OrdinalIgnoreCase));

    [Fact]
    public async Task Recover_RefusesCrossTenantOrOutOfRootTamperedJournal()
    {
        var tenantDir = CreateDir("tenant-alpha");
        var outsideFile = Path.Combine(_root, "outside-secret.parquet");
        await File.WriteAllTextAsync(outsideFile, "untouched");
        var staging = DatasetAtRestRotationStaging.EnsureStagingDirectory(tenantDir);

        var badTenantJournal = new DatasetRotationJournalEntry(
            SchemaVersion: 1,
            JournalId: "bad-tenant",
            TenantId: "tenant-beta",
            DatasetId: 1,
            DatasetName: "#other",
            DatasetPath: Path.Combine(tenantDir, "a.parquet"),
            SourceVersion: "v1",
            TargetVersion: "v2",
            Phase: DatasetRotationPhase.Prepared,
            PlainPath: outsideFile,
            StagedPath: Path.Combine(staging, "s.parquet"),
            BackupPath: Path.Combine(staging, "b.parquet"),
            UpdatedUtc: DateTime.UtcNow);
        DatasetAtRestRotationStaging.WriteAtomic(
            DatasetAtRestRotationStaging.GetJournalPath(staging, "bad-tenant"),
            badTenantJournal);

        var escapeJournal = badTenantJournal with
        {
            JournalId = "escape",
            TenantId = "tenant-alpha",
            DatasetPath = outsideFile,
            PlainPath = outsideFile
        };
        DatasetAtRestRotationStaging.WriteAtomic(
            DatasetAtRestRotationStaging.GetJournalPath(staging, "escape"),
            escapeJournal);

        await using var db = OpenDb(Path.Combine(tenantDir, "portal.db"));
        var config = NewConfig(tenantDir, KeyV2, "v2", KeyV1, "v1");
        config.TenantId = "tenant-alpha";

        var recovery = await new DatasetAtRestKeyRotationService(
            db, config, NullLogger<DatasetAtRestKeyRotationService>.Instance)
            .RecoverInterruptedRotationsAsync();

        Assert.Equal(2, recovery.UnrecoveredFailures);
        Assert.Equal(0, recovery.RecoveredCompleted);
        Assert.Equal(0, recovery.RecoveredReverted);
        Assert.Equal("untouched", await File.ReadAllTextAsync(outsideFile));
    }

    [Fact]
    public async Task BackupRestoreWithRetainedHistoricalKey_RemainsDecryptableAfterRotation()
    {
        var liveDir = CreateDir("backup-restore");
        var dataPath = Path.Combine(liveDir, "ledger.parquet");
        var historicalBackup = Path.Combine(liveDir, "ledger-v1-backup.bak");
        await WriteEncryptedAsync(dataPath, KeyV1, "ledger-payload");
        File.Copy(dataPath, historicalBackup);

        await using var db = OpenDb(Path.Combine(liveDir, "portal.db"));
        SeedDataset(db, dataPath, "v1");

        var config = NewConfig(liveDir, KeyV2, "v2", KeyV1, "v1");
        var result = await new DatasetAtRestKeyRotationService(
            db, config, NullLogger<DatasetAtRestKeyRotationService>.Instance)
            .RotateAsync();

        Assert.Equal(1, result.Rotated);
        var rotated = await db.Datasets.SingleAsync();
        Assert.Equal("ledger-payload", await ReadEncryptedAsync(rotated.ParquetFilePath, KeyV2));

        // Restore historical backup and verify retained historical key still decrypts it.
        File.Copy(historicalBackup, dataPath, overwrite: true);
        Assert.Equal("ledger-payload", await ReadEncryptedAsync(dataPath, KeyV1));
    }

    private sealed class FlakyScopeFactory(
        Microsoft.Extensions.DependencyInjection.IServiceScopeFactory inner,
        int failOnCall) : Microsoft.Extensions.DependencyInjection.IServiceScopeFactory
    {
        private int _calls;

        public Microsoft.Extensions.DependencyInjection.IServiceScope CreateScope() =>
            Interlocked.Increment(ref _calls) == failOnCall
                ? throw new IOException("transient scope creation failure")
                : inner.CreateScope();
    }

    [Fact]
    public async Task SharedStartup_ContainsOneTenantStagingError_AndRecoversOtherTenant()
    {
        var sharedRoot = CreateDir("shared-fault-root");
        var dbPath = Path.Combine(CreateDir("shared-fault-db"), "portal.db");
        await using (OpenDb(dbPath)) { }

        var cfg = NewConfig(sharedRoot, KeyV2, "v2", KeyV1, "v1");
        cfg.SharedTenancy.Enabled = true;

        var tenantARoot = Directory.CreateDirectory(
            DatasetTenantScope.ForTrustedStartupTenant(cfg, "tenant-a").DatasetStorageRoot(cfg)!).FullName;
        var tenantBRoot = Directory.CreateDirectory(
            DatasetTenantScope.ForTrustedStartupTenant(cfg, "tenant-b").DatasetStorageRoot(cfg)!).FullName;

        // Corrupt tenant-a's staging path by placing a regular file where a directory is expected.
        await File.WriteAllTextAsync(Path.Combine(tenantARoot, DatasetAtRestRotationStaging.StagingDirectoryName), "not-a-dir");

        // Place an orphaned plaintext artifact under tenant-b.
        var bStaging = DatasetAtRestRotationStaging.EnsureStagingDirectory(tenantBRoot);
        var bOrphan = Path.Combine(bStaging, DatasetAtRestRotationStaging.PlainArtifactPrefix + "b1.parquet");
        await File.WriteAllTextAsync(bOrphan, "SYNTH_ORPHAN_TENANT_B");

        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        services.AddSingleton(cfg);
        services.AddLogging();
        services.AddScoped(_ => OpenDb(dbPath));
        services.AddScoped(sp => new DatasetAtRestKeyRotationService(
            sp.GetRequiredService<PortalDbContext>(), cfg,
            NullLogger<DatasetAtRestKeyRotationService>.Instance));
        await using var sp = services.BuildServiceProvider();

        var hosted = new DatasetAtRestRotationRecoveryHostedService(
            sp.GetRequiredService<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(),
            NullLogger<DatasetAtRestRotationRecoveryHostedService>.Instance);
        await hosted.StartAsync(CancellationToken.None);
        await hosted.StopAsync(CancellationToken.None);

        Assert.False(File.Exists(bOrphan));
        Assert.True(File.Exists(Path.Combine(tenantARoot, DatasetAtRestRotationStaging.StagingDirectoryName)));
    }

    [Fact]
    public async Task DeferredRecovery_SurvivesTransientRetryError_AndCleansUpAfterLockReleased()
    {
        var dir = CreateDir("deferred-flaky-retry");
        var dbPath = Path.Combine(dir, "portal.db");
        await using (OpenDb(dbPath)) { }

        var staging = DatasetAtRestRotationStaging.EnsureStagingDirectory(dir);
        var orphan = Path.Combine(staging, DatasetAtRestRotationStaging.PlainArtifactPrefix + "retry.parquet");
        await File.WriteAllTextAsync(orphan, "SYNTH_ORPHAN_RETRY");

        var lockPath = Path.Combine(staging, DatasetAtRestRotationLock.LockFileName);
        var held = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

        var cfg = NewConfig(dir, KeyV2, "v2", KeyV1, "v1");
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        services.AddSingleton(cfg);
        services.AddLogging();
        services.AddScoped(_ => OpenDb(dbPath));
        services.AddScoped(sp => new DatasetAtRestKeyRotationService(
            sp.GetRequiredService<PortalDbContext>(), cfg,
            NullLogger<DatasetAtRestKeyRotationService>.Instance));
        await using var sp = services.BuildServiceProvider();

        var inner = sp.GetRequiredService<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>();
        var hosted = new DatasetAtRestRotationRecoveryHostedService(
            new FlakyScopeFactory(inner, failOnCall: 2),
            NullLogger<DatasetAtRestRotationRecoveryHostedService>.Instance);

        await hosted.StartAsync(CancellationToken.None);
        Assert.True(File.Exists(orphan));
        held.Dispose();

        for (var i = 0; i < 100 && File.Exists(orphan); i++)
            await Task.Delay(100);

        var stillExists = File.Exists(orphan);
        await hosted.StopAsync(CancellationToken.None);
        Assert.False(stillExists);
    }

    [Fact]
    public async Task DeferredRecovery_RetriesAfterInnerRecoveryFault_AndCleansOrphan()
    {
        var dir = CreateDir("deferred-inner-fault");
        var dbPath = Path.Combine(dir, "portal.db");
        await using (OpenDb(dbPath)) { }

        var staging = DatasetAtRestRotationStaging.EnsureStagingDirectory(dir);
        var orphan = Path.Combine(staging, DatasetAtRestRotationStaging.PlainArtifactPrefix + "inner.parquet");
        await File.WriteAllTextAsync(orphan, "SYNTH_ORPHAN_INNER");

        var lockPath = Path.Combine(staging, DatasetAtRestRotationLock.LockFileName);
        var held = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

        var cfg = NewConfig(dir, KeyV2, "v2", KeyV1, "v1");
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        services.AddSingleton(cfg);
        services.AddLogging();
        services.AddScoped(_ => OpenDb(dbPath));
        services.AddScoped(sp => new DatasetAtRestKeyRotationService(
            sp.GetRequiredService<PortalDbContext>(), cfg,
            NullLogger<DatasetAtRestKeyRotationService>.Instance));
        await using var sp = services.BuildServiceProvider();

        var hosted = new DatasetAtRestRotationRecoveryHostedService(
            sp.GetRequiredService<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(),
            NullLogger<DatasetAtRestRotationRecoveryHostedService>.Instance);

        await hosted.StartAsync(CancellationToken.None);
        Assert.True(File.Exists(orphan));
        held.Dispose();

        // Simulate a passing error inside recovery itself after the lock releases.
        var aside = staging + "-aside";
        Directory.Move(staging, aside);
        await File.WriteAllTextAsync(staging, "unavailable");
        await Task.Delay(3500);
        File.Delete(staging);
        Directory.Move(aside, staging);

        for (var i = 0; i < 150 && File.Exists(orphan); i++)
            await Task.Delay(100);

        var stillExists = File.Exists(orphan);
        await hosted.StopAsync(CancellationToken.None);
        Assert.False(stillExists);
    }

    [Fact]
    public async Task StartupRecoveryFault_IsQueuedForRetry_AndCleansOrphanWhenCleared()
    {
        var dir = CreateDir("startup-fault-retry");
        var dbPath = Path.Combine(dir, "portal.db");
        await using (OpenDb(dbPath)) { }

        var staging = DatasetAtRestRotationStaging.EnsureStagingDirectory(dir);
        var orphan = Path.Combine(staging, DatasetAtRestRotationStaging.PlainArtifactPrefix + "startup.parquet");
        await File.WriteAllTextAsync(orphan, "SYNTH_ORPHAN_STARTUP");

        // Corrupt staging at startup, then restore after StartAsync returns.
        var aside = staging + "-aside";
        Directory.Move(staging, aside);
        await File.WriteAllTextAsync(staging, "unavailable");

        var cfg = NewConfig(dir, KeyV2, "v2", KeyV1, "v1");
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        services.AddSingleton(cfg);
        services.AddLogging();
        services.AddScoped(_ => OpenDb(dbPath));
        services.AddScoped(sp => new DatasetAtRestKeyRotationService(
            sp.GetRequiredService<PortalDbContext>(), cfg,
            NullLogger<DatasetAtRestKeyRotationService>.Instance));
        await using var sp = services.BuildServiceProvider();

        var hosted = new DatasetAtRestRotationRecoveryHostedService(
            sp.GetRequiredService<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(),
            NullLogger<DatasetAtRestRotationRecoveryHostedService>.Instance);

        await hosted.StartAsync(CancellationToken.None);
        File.Delete(staging);
        Directory.Move(aside, staging);

        for (var i = 0; i < 150 && File.Exists(orphan); i++)
            await Task.Delay(100);

        var stillExists = File.Exists(orphan);
        await hosted.StopAsync(CancellationToken.None);
        Assert.False(stillExists);
    }

    [Fact]
    public async Task StartupLockedPlaintextOrphan_IsQueuedForRetry_AndDeletedWhenReleased()
    {
        var dir = CreateDir("startup-locked-plain");
        var dbPath = Path.Combine(dir, "portal.db");
        await using (OpenDb(dbPath)) { }

        var staging = DatasetAtRestRotationStaging.EnsureStagingDirectory(dir);
        var orphan = Path.Combine(staging, DatasetAtRestRotationStaging.PlainArtifactPrefix + "locked.parquet");
        await File.WriteAllTextAsync(orphan, "SYNTH_ORPHAN_LOCKED");

        // Hold the plaintext orphan open with no delete sharing so startup sweep fails cleanly without throwing.
        var held = new FileStream(orphan, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);

        var cfg = NewConfig(dir, KeyV2, "v2", KeyV1, "v1");
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        services.AddSingleton(cfg);
        services.AddLogging();
        services.AddScoped(_ => OpenDb(dbPath));
        services.AddScoped(sp => new DatasetAtRestKeyRotationService(
            sp.GetRequiredService<PortalDbContext>(), cfg,
            NullLogger<DatasetAtRestKeyRotationService>.Instance));
        await using var sp = services.BuildServiceProvider();

        var hosted = new DatasetAtRestRotationRecoveryHostedService(
            sp.GetRequiredService<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(),
            NullLogger<DatasetAtRestRotationRecoveryHostedService>.Instance);

        await hosted.StartAsync(CancellationToken.None);
        Assert.True(File.Exists(orphan));
        held.Dispose();

        for (var i = 0; i < 150 && File.Exists(orphan); i++)
            await Task.Delay(100);

        var stillExists = File.Exists(orphan);
        await hosted.StopAsync(CancellationToken.None);
        Assert.False(stillExists);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rotate_AbortsWithoutOverwriting_WhenDatasetRefreshedConcurrently(bool concurrentRefresh)
    {
        var dir = CreateDir("concurrent-refresh-" + concurrentRefresh);
        var dataPath = Path.Combine(dir, "data.parquet");
        var dbPath = Path.Combine(dir, "portal.db");
        await WriteEncryptedAsync(dataPath, KeyV1, "old-data");

        await using var db = OpenDb(dbPath);
        SeedDataset(db, dataPath, "v1");
        var cfg = NewConfig(dir, KeyV2, "v2", KeyV1, "v1");

        var svc = new DatasetAtRestKeyRotationService(
            db, cfg, NullLogger<DatasetAtRestKeyRotationService>.Instance,
            keyProvider: null, tenantScope: null,
            onPhasePersisted: async (phase, _) =>
            {
                if (!concurrentRefresh || phase != DatasetRotationPhase.BackupCreated)
                    return;
                File.Delete(dataPath);
                await WriteEncryptedAsync(dataPath, KeyV2, "new-data");
                await using var db2 = OpenDb(dbPath);
                var row = await db2.Datasets.SingleAsync();
                row.AtRestKeyVersion = "v2";
                await db2.SaveChangesAsync();
            });

        var result = await svc.RotateAsync();
        db.ChangeTracker.Clear();
        var current = await db.Datasets.SingleAsync();
        var content = await ReadEncryptedAsync(current.ParquetFilePath, KeyV2);

        if (concurrentRefresh)
        {
            Assert.Equal(0, result.Rotated);
            Assert.Empty(result.FailedDatasets);
            Assert.Equal("new-data", content);
            Assert.Empty(NonLockFiles(Path.Combine(dir, DatasetAtRestRotationStaging.StagingDirectoryName)));
        }
        else
        {
            Assert.Equal(1, result.Rotated);
            Assert.Empty(result.FailedDatasets);
            Assert.Equal("old-data", content);
        }
    }

    [Fact]
    public async Task Recover_ConcurrentSameKeyRefresh_DoesNotOverwriteLiveDataset()
    {
        var (snapDir, snapDbPath, _) = await CaptureCrashSnapshotAsync(DatasetRotationPhase.CiphertextReplaced);
        var refreshedPath = DatasetFileVersions.NewPath(snapDir, "#snap", 1);
        await WriteEncryptedAsync(refreshedPath, KeyV1, "refreshed-same-key-payload");

        await using var db = OpenDb(snapDbPath);
        var row = await db.Datasets.SingleAsync();
        row.ParquetFilePath = refreshedPath;
        row.LastRefresh = DateTime.UtcNow.AddMinutes(1);
        row.Version += 1;
        await db.SaveChangesAsync();

        var recovery = await new DatasetAtRestKeyRotationService(
            db, NewConfig(snapDir, KeyV2, "v2", KeyV1, "v1"),
            NullLogger<DatasetAtRestKeyRotationService>.Instance)
            .RecoverInterruptedRotationsAsync();

        Assert.Equal(0, recovery.RecoveredCompleted);
        Assert.Equal(1, recovery.UnrecoveredFailures);
        db.ChangeTracker.Clear();
        var current = await db.Datasets.SingleAsync();
        Assert.Equal("v1", current.AtRestKeyVersion);
        Assert.Equal(Path.GetFullPath(refreshedPath), Path.GetFullPath(current.ParquetFilePath));
        Assert.Equal("refreshed-same-key-payload", await ReadEncryptedAsync(current.ParquetFilePath, KeyV1));
    }

    [Fact]
    public async Task Recover_UnstampedDatasetCrashAfterCiphertextReplaced_CompletesForward()
    {
        var dir = CreateDir("unstamped-recovery");
        var originalPath = Path.Combine(dir, "legacy.parquet");
        var newPath = DatasetFileVersions.NewPath(dir, "#snap", 1);
        await WriteEncryptedAsync(originalPath, KeyV1, "unstamped-payload");
        await WriteEncryptedAsync(newPath, KeyV2, "unstamped-payload");

        await using var db = OpenDb(Path.Combine(dir, "portal.db"));
        SeedDataset(db, originalPath, version: null);
        var seeded = await db.Datasets.SingleAsync();

        var cfg = NewConfig(dir, KeyV2, "v2", KeyV1, "v1");
        var staging = DatasetAtRestRotationStaging.EnsureStagingDirectory(dir);
        var token = Guid.NewGuid().ToString("N");
        var journalPath = DatasetAtRestRotationStaging.GetJournalPath(staging, token);
        DatasetAtRestRotationStaging.WriteAtomic(
            journalPath,
            new DatasetRotationJournalEntry(
                SchemaVersion: 1,
                JournalId: token,
                TenantId: new DatasetTenantScope(cfg).TenantId,
                DatasetId: seeded.Id,
                DatasetName: seeded.Name,
                DatasetPath: newPath,
                SourceVersion: "v1",
                TargetVersion: "v2",
                Phase: DatasetRotationPhase.CiphertextReplaced,
                PlainPath: Path.Combine(staging, $"{DatasetAtRestRotationStaging.PlainArtifactPrefix}{token}.parquet"),
                StagedPath: Path.Combine(staging, $"{DatasetAtRestRotationStaging.StagedArtifactPrefix}{token}.parquet"),
                BackupPath: Path.Combine(staging, $"{DatasetAtRestRotationStaging.BackupArtifactPrefix}{token}.parquet"),
                UpdatedUtc: DateTime.UtcNow,
                HasOriginalIdentity: true,
                OriginalParquetFilePath: seeded.ParquetFilePath,
                OriginalAtRestKeyVersion: null,
                OriginalLastRefresh: seeded.LastRefresh,
                OriginalVersion: seeded.Version));

        var recovery = await new DatasetAtRestKeyRotationService(
            db, cfg, NullLogger<DatasetAtRestKeyRotationService>.Instance)
            .RecoverInterruptedRotationsAsync();

        Assert.Equal(1, recovery.RecoveredCompleted);
        Assert.Equal(0, recovery.RecoveredReverted);
        Assert.Equal(0, recovery.UnrecoveredFailures);
        db.ChangeTracker.Clear();
        var recovered = await db.Datasets.SingleAsync();
        Assert.Equal("v2", recovered.AtRestKeyVersion);
        Assert.Equal(Path.GetFullPath(newPath), Path.GetFullPath(recovered.ParquetFilePath));
        Assert.Equal("unstamped-payload", await ReadEncryptedAsync(recovered.ParquetFilePath, KeyV2));
        Assert.Empty(NonLockFiles(staging));
    }

    private async Task<(string SnapDir, string SnapDbPath, string SnapDataPath)> CaptureCrashSnapshotAsync(
        DatasetRotationPhase capturePhase)
    {
        var liveDir = CreateDir($"live-{capturePhase}-{Guid.NewGuid():N}"[..24]);
        var snapDir = CreateDir($"snap-{capturePhase}-{Guid.NewGuid():N}"[..24]);
        var dataPath = Path.Combine(liveDir, "data.parquet");
        var dbPath = Path.Combine(liveDir, "portal.db");
        await WriteEncryptedAsync(dataPath, KeyV1, "snapshot-payload");

        await using var db = OpenDb(dbPath);
        SeedDataset(db, dataPath, "v1");
        var config = NewConfig(liveDir, KeyV2, "v2", KeyV1, "v1");

        var svc = new DatasetAtRestKeyRotationService(
            db, config, NullLogger<DatasetAtRestKeyRotationService>.Instance,
            keyProvider: null, tenantScope: null,
            onPhasePersisted: (phase, _) =>
            {
                if (phase != capturePhase)
                    return Task.CompletedTask;

                // Flush SQLite connection pool to copy consistent DB snapshot.
                CopyDirectory(liveDir, snapDir);
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                File.Copy(dbPath, Path.Combine(snapDir, "portal.db"), overwrite: true);
                if (File.Exists(dbPath + "-wal"))
                    File.Copy(dbPath + "-wal", Path.Combine(snapDir, "portal.db-wal"), overwrite: true);
                if (File.Exists(dbPath + "-shm"))
                    File.Copy(dbPath + "-shm", Path.Combine(snapDir, "portal.db-shm"), overwrite: true);

                // Rewrite journal paths to point into snapDir so recovery operates solely on the snapshot.
                var snapStaging = Path.Combine(snapDir, DatasetAtRestRotationStaging.StagingDirectoryName);
                foreach (var jf in Directory.EnumerateFiles(snapStaging, "journal-*.json"))
                {
                    var e = JsonSerializer.Deserialize<DatasetRotationJournalEntry>(
                        File.ReadAllText(jf), JournalJsonOptions)!;
                    var rewritten = e with
                    {
                        DatasetPath = e.DatasetPath.Replace(liveDir, snapDir, StringComparison.OrdinalIgnoreCase),
                        PlainPath = e.PlainPath.Replace(liveDir, snapDir, StringComparison.OrdinalIgnoreCase),
                        StagedPath = e.StagedPath.Replace(liveDir, snapDir, StringComparison.OrdinalIgnoreCase),
                        BackupPath = e.BackupPath.Replace(liveDir, snapDir, StringComparison.OrdinalIgnoreCase),
                        OriginalParquetFilePath = e.OriginalParquetFilePath?.Replace(liveDir, snapDir, StringComparison.OrdinalIgnoreCase)
                    };
                    DatasetAtRestRotationStaging.WriteAtomic(jf, rewritten);
                }

                // Update dataset path in the snapshot DB to point into snapDir (preserving versioned filename).
                using var sdb = OpenDb(Path.Combine(snapDir, "portal.db"));
                var row = sdb.Datasets.Single();
                row.ParquetFilePath = row.ParquetFilePath.Replace(liveDir, snapDir, StringComparison.OrdinalIgnoreCase);
                sdb.SaveChanges();

                return Task.CompletedTask;
            });

        var res = await svc.RotateAsync();
        Assert.Equal(1, res.Rotated);

        return (snapDir, Path.Combine(snapDir, "portal.db"), Path.Combine(snapDir, "data.parquet"));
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

    private static void SeedDataset(PortalDbContext db, string path, string? version)
    {
        db.Datasets.Add(new Dataset
        {
            Name = "#snap",
            FolderPath = "/",
            ParquetFilePath = path,
            AtRestKeyVersion = version,
            EncryptionMode = DatasetEncryptionMode.Password
        });
        db.SaveChanges();
    }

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

    private static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(source))
        {
            var fileName = Path.GetFileName(file);
            var dest = Path.Combine(target, fileName);
            if (fileName.StartsWith("portal.db", StringComparison.OrdinalIgnoreCase)
                || string.Equals(fileName, DatasetAtRestRotationLock.LockFileName, StringComparison.OrdinalIgnoreCase))
                continue;
            File.Copy(file, dest, overwrite: true);
        }
        foreach (var dir in Directory.EnumerateDirectories(source))
            CopyDirectory(dir, Path.Combine(target, Path.GetFileName(dir)));
    }

    private async Task WriteEncryptedAsync(string path, string key, string payload)
    {
        var plain = Path.Combine(_root, Guid.NewGuid() + ".txt");
        File.WriteAllText(plain, payload);
        await PasswordOptions(key).EncryptFileAsync(plain, path);
        File.Delete(plain);
    }

    private async Task<string> ReadEncryptedAsync(string path, string key)
    {
        var plain = Path.Combine(_root, Guid.NewGuid() + ".txt");
        try
        {
            await PasswordOptions(key).DecryptFileAsync(path, plain);
            return File.ReadAllText(plain);
        }
        finally
        {
            try { File.Delete(plain); } catch { }
        }
    }

    private static EncryptionOptions PasswordOptions(string key) =>
        new(new Dictionary<string, string>
        {
            ["ENCRYPT"] = "PASSWORD",
            ["PASSWORD"] = key
        });
}
