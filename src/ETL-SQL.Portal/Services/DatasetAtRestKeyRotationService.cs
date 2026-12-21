using ETL_SQL.Core;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Security;
using ETL_SQL.Portal.Data;
using Microsoft.EntityFrameworkCore;

namespace ETL_SQL.Portal.Services;

public sealed record DatasetKeyRotationResult(
    string TargetVersion,
    int Rotated,
    int AlreadyCurrent,
    IReadOnlyList<string> FailedDatasets);

public sealed class DatasetAtRestKeyRotationService
{
    private const int MaxAttempts = 5;

    private readonly PortalDbContext db;
    private readonly PortalConfig config;
    private readonly ILogger<DatasetAtRestKeyRotationService> log;
    private readonly IKeyMaterialProvider? keyProvider;
    private readonly DatasetTenantScope _tenantScope;
    private readonly HostDerivedDatasetKeyAuthority? _keyAuthority;
    private readonly Func<DatasetRotationPhase, CancellationToken, Task>? _onPhasePersisted;

    public DatasetAtRestKeyRotationService(
        PortalDbContext db,
        PortalConfig config,
        ILogger<DatasetAtRestKeyRotationService> log,
        IKeyMaterialProvider? keyProvider = null,
        DatasetTenantScope? tenantScope = null)
        : this(db, config, log, keyProvider, tenantScope, onPhasePersisted: null)
    {
    }

    internal DatasetAtRestKeyRotationService(
        PortalDbContext db,
        PortalConfig config,
        ILogger<DatasetAtRestKeyRotationService> log,
        IKeyMaterialProvider? keyProvider,
        DatasetTenantScope? tenantScope,
        Func<DatasetRotationPhase, CancellationToken, Task>? onPhasePersisted)
    {
        this.db = db;
        this.config = config;
        this.log = log;
        this.keyProvider = keyProvider;
        _tenantScope = tenantScope ?? new DatasetTenantScope(config);
        _keyAuthority = keyProvider is null
            ? null
            : new HostDerivedDatasetKeyAuthority(keyProvider, _tenantScope.TenantId);
        _onPhasePersisted = onPhasePersisted;
    }

    public async Task<DatasetKeyRotationResult> RotateAsync(CancellationToken cancellationToken = default)
    {
        var tenantRoot = _tenantScope.DatasetStorageRoot(config);
        using var rotationLock = DatasetAtRestRotationLock.Acquire(tenantRoot);

        await RecoverInterruptedRotationsInternalAsync(tenantRoot, cancellationToken);

        string targetKey;
        string targetVersion;
        if (_keyAuthority is null)
        {
            var validation = DatasetAtRestKeyValidator.Validate(config.Dataset);
            if (validation.Severity == DatasetAtRestKeyValidator.Severity.Fatal)
                throw new InvalidOperationException(validation.Message);
            targetKey = config.Dataset.AtRestKey
                ?? throw new InvalidOperationException("A portal at-rest key is required for rotation.");
            targetVersion = config.Dataset.AtRestKeyVersion;
        }
        else
        {
            using var target = await _keyAuthority.ResolveForWriteAsync(cancellationToken);
            targetKey = Convert.ToBase64String(target.Bytes.Span);
            targetVersion = target.Descriptor.Version;
        }

        var datasets = await _tenantScope.Query(db)
            .AsNoTracking()
            .Where(d => d.ParquetFilePath != "")
            .OrderBy(d => d.Id)
            .Select(d => new { d.Id, d.Name })
            .ToListAsync(cancellationToken);

        var rotated = 0;
        var alreadyCurrent = 0;
        var failures = new List<string>();

        foreach (var dataset in datasets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                switch (await RotateOneAsync(dataset.Id, targetKey, targetVersion, cancellationToken))
                {
                    case Outcome.Rotated: rotated++; break;
                    case Outcome.AlreadyCurrent: alreadyCurrent++; break;
                }
            }
            catch (Exception ex)
            {
                failures.Add(dataset.Name);
                log.LogError(
                    ex,
                    "Dataset key rotation failed for dataset {DatasetId} ({DatasetName}).",
                    dataset.Id,
                    dataset.Name);
            }
        }

        return new DatasetKeyRotationResult(targetVersion, rotated, alreadyCurrent, failures);
    }

    private enum Outcome { Rotated, AlreadyCurrent, Deleted }

    /// <summary>
    /// Reconciles any durable rotation journals left in the tenant-scoped staging directory
    /// after an interrupted rotation and always sweeps orphaned decrypted temporary files.
    /// Acquires the per-tenant cross-process rotation lock.
    /// </summary>
    public async Task<DatasetRotationRecoveryResult> RecoverInterruptedRotationsAsync(
        CancellationToken cancellationToken = default)
    {
        var tenantRoot = _tenantScope.DatasetStorageRoot(config);
        if (string.IsNullOrWhiteSpace(tenantRoot) || !Directory.Exists(tenantRoot))
            return new DatasetRotationRecoveryResult(0, 0, 0, []);

        using var rotationLock = DatasetAtRestRotationLock.Acquire(tenantRoot);
        return await RecoverInterruptedRotationsInternalAsync(tenantRoot, cancellationToken);
    }

    private async Task<DatasetRotationRecoveryResult> RecoverInterruptedRotationsInternalAsync(
        string tenantRoot,
        CancellationToken cancellationToken)
    {
        // Always sweep orphaned decrypted temp files strictly inside the staging directory,
        // even when no journal files remain after a crash. Report files that could not be removed
        // as unrecovered so the hosted recovery loop retries until they are gone (S2-13/S2-15).
        var removedPlain = DatasetAtRestRotationStaging.CleanupOrphanedPlaintextFiles(tenantRoot, out var failedPlain);

        var journalPaths = DatasetAtRestRotationStaging.ListJournalFiles(tenantRoot);
        if (journalPaths.Count == 0)
        {
            var sweepDiagnostics = new List<string>();
            if (removedPlain > 0)
                sweepDiagnostics.Add($"Removed {removedPlain} orphaned plaintext staging file(s).");
            if (failedPlain > 0)
                sweepDiagnostics.Add($"Failed to remove {failedPlain} orphaned plaintext staging file(s); will retry.");
            return new DatasetRotationRecoveryResult(0, 0, failedPlain, sweepDiagnostics);
        }

        var stagingDir = DatasetAtRestRotationStaging.EnsureStagingDirectory(tenantRoot);
        var completed = 0;
        var reverted = 0;
        var unrecovered = failedPlain;
        var diagnostics = new List<string>();
        if (removedPlain > 0)
            diagnostics.Add($"Removed {removedPlain} orphaned plaintext staging file(s).");
        if (failedPlain > 0)
            diagnostics.Add($"Failed to remove {failedPlain} orphaned plaintext staging file(s); will retry.");

        foreach (var journalPath in journalPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!DatasetAtRestRotationStaging.TryRead(journalPath, out var entry) || entry is null)
            {
                unrecovered++;
                diagnostics.Add($"Unreadable rotation journal retained: {Path.GetFileName(journalPath)}.");
                continue;
            }

            // Validate tenant ownership BEFORE deleting any file referenced by the journal.
            if (!string.Equals(entry.TenantId, KeyScope, StringComparison.Ordinal))
            {
                unrecovered++;
                diagnostics.Add(
                    $"Rotation journal '{entry.JournalId}' tenant mismatch; retained without modification.");
                continue;
            }

            // Validate that dataset is inside the tenant root (and NOT inside staging) and that
            // every journaled artifact is strictly inside staging with its expected prefix.
            var datasetSafe = IsPathWithinRoot(tenantRoot, entry.DatasetPath, out var resolvedDataset)
                && !IsPathWithinRoot(stagingDir, resolvedDataset, out _)
                && !DatasetAtRestRotationStaging.IsReparsePoint(resolvedDataset);

            var plainSafe = DatasetAtRestRotationStaging.TryResolveStagingArtifact(
                stagingDir, entry.PlainPath, DatasetAtRestRotationStaging.PlainArtifactPrefix, out var resolvedPlain);
            var stagedSafe = DatasetAtRestRotationStaging.TryResolveStagingArtifact(
                stagingDir, entry.StagedPath, DatasetAtRestRotationStaging.StagedArtifactPrefix, out var resolvedStaged);
            var backupSafe = DatasetAtRestRotationStaging.TryResolveStagingArtifact(
                stagingDir, entry.BackupPath, DatasetAtRestRotationStaging.BackupArtifactPrefix, out var resolvedBackup);

            if (!datasetSafe || !plainSafe || !stagedSafe || !backupSafe
                || PathsEqual(resolvedPlain, resolvedDataset)
                || PathsEqual(resolvedStaged, resolvedDataset)
                || PathsEqual(resolvedBackup, resolvedDataset))
            {
                unrecovered++;
                diagnostics.Add(
                    $"Rotation journal '{entry.JournalId}' references an invalid or out-of-scope path; retained without modification.");
                continue;
            }

            // Safe to remove the validated staging plaintext artifact only after tenant/path checks pass.
            DatasetAtRestRotationStaging.TryDeleteFile(resolvedPlain);

            var dataset = await _tenantScope.Query(db)
                .FirstOrDefaultAsync(d => d.Id == entry.DatasetId, cancellationToken);

            var sourceKey = await TryResolveKeyAsync(entry.SourceVersion, cancellationToken);
            var targetKey = await TryResolveKeyAsync(entry.TargetVersion, cancellationToken);

            try
            {
                // Truth-table recovery: decide from database stamp and actual decryptability,
                // never from the journal phase alone. Never delete backup/journal until the live
                // file is verified decryptable with the stamped key.
                if (dataset is not null
                    && string.Equals(dataset.AtRestKeyVersion, entry.TargetVersion, StringComparison.OrdinalIgnoreCase))
                {
                    var liveVerified = targetKey is not null
                        && File.Exists(resolvedDataset)
                        && await DatasetAtRestRotationStaging.TryVerifyDecryptableAsync(
                            resolvedDataset, targetKey, stagingDir, cancellationToken);

                    if (!liveVerified
                        && targetKey is not null
                        && File.Exists(resolvedStaged)
                        && await DatasetAtRestRotationStaging.TryVerifyDecryptableAsync(
                            resolvedStaged, targetKey, stagingDir, cancellationToken))
                    {
                        File.Move(resolvedStaged, resolvedDataset, overwrite: true);
                        liveVerified = await DatasetAtRestRotationStaging.TryVerifyDecryptableAsync(
                            resolvedDataset, targetKey, stagingDir, cancellationToken);
                    }

                    if (liveVerified)
                    {
                        DatasetAtRestRotationStaging.TryDeleteFile(resolvedStaged);
                        DatasetAtRestRotationStaging.TryDeleteFile(resolvedBackup);
                        DatasetAtRestRotationStaging.TryDeleteFile(resolvedPlain);
                        DatasetAtRestRotationStaging.TryDeleteFile(journalPath);
                        completed++;
                        diagnostics.Add(
                            $"Completed interrupted rotation '{entry.JournalId}' (stamp and live file verified at {entry.TargetVersion}).");
                    }
                    else
                    {
                        unrecovered++;
                        diagnostics.Add(
                            $"Interrupted rotation '{entry.JournalId}' has stamp {entry.TargetVersion} but live file could not be verified; backup and journal retained.");
                    }
                    continue;
                }

                // Pre-DB-commit: DB stamp does not equal TargetVersion.
                var liveOpensWithSource = sourceKey is not null
                    && File.Exists(resolvedDataset)
                    && await DatasetAtRestRotationStaging.TryVerifyDecryptableAsync(
                        resolvedDataset, sourceKey, stagingDir, cancellationToken);

                var liveOpensWithTarget = !liveOpensWithSource
                    && targetKey is not null
                    && File.Exists(resolvedDataset)
                    && await DatasetAtRestRotationStaging.TryVerifyDecryptableAsync(
                        resolvedDataset, targetKey, stagingDir, cancellationToken);

                if (liveOpensWithSource)
                {
                    DatasetAtRestRotationStaging.TryDeleteFile(resolvedStaged);
                    DatasetAtRestRotationStaging.TryDeleteFile(resolvedBackup);
                    DatasetAtRestRotationStaging.TryDeleteFile(resolvedPlain);
                    DatasetAtRestRotationStaging.TryDeleteFile(journalPath);
                    reverted++;
                    diagnostics.Add(
                        $"Reverted interrupted rotation '{entry.JournalId}' (live file verified at {entry.SourceVersion}).");
                }
                else if (liveOpensWithTarget && dataset is not null)
                {
                    if (!entry.HasOriginalIdentity)
                    {
                        unrecovered++;
                        diagnostics.Add(
                            $"Interrupted rotation '{entry.JournalId}' lacks original row identity; refusing to switch live dataset.");
                        continue;
                    }

                    var expected = new Dataset
                    {
                        Id = entry.DatasetId,
                        ParquetFilePath = entry.OriginalParquetFilePath ?? string.Empty,
                        AtRestKeyVersion = entry.OriginalAtRestKeyVersion,
                        LastRefresh = entry.OriginalLastRefresh,
                        Version = entry.OriginalVersion ?? 0
                    };

                    if (!await SwitchAsync(expected, resolvedDataset, entry.TargetVersion, cancellationToken))
                    {
                        unrecovered++;
                        diagnostics.Add(
                            $"Interrupted rotation '{entry.JournalId}' did not match current dataset row identity; live data preserved.");
                        continue;
                    }

                    if (await DatasetAtRestRotationStaging.TryVerifyDecryptableAsync(
                            resolvedDataset, targetKey!, stagingDir, cancellationToken))
                    {
                        DatasetAtRestRotationStaging.TryDeleteFile(resolvedStaged);
                        DatasetAtRestRotationStaging.TryDeleteFile(resolvedBackup);
                        DatasetAtRestRotationStaging.TryDeleteFile(resolvedPlain);
                        DatasetAtRestRotationStaging.TryDeleteFile(journalPath);
                        completed++;
                        diagnostics.Add(
                            $"Completed interrupted rotation '{entry.JournalId}' by stamping verified target version {entry.TargetVersion}.");
                    }
                    else
                    {
                        unrecovered++;
                        diagnostics.Add(
                            $"Interrupted rotation '{entry.JournalId}' stamped {entry.TargetVersion} but post-stamp verification failed; backup and journal retained.");
                    }
                }
                else if (dataset is not null
                    && string.Equals(dataset.AtRestKeyVersion, entry.SourceVersion, StringComparison.OrdinalIgnoreCase)
                    && sourceKey is not null
                    && File.Exists(resolvedBackup)
                    && await DatasetAtRestRotationStaging.TryVerifyDecryptableAsync(
                        resolvedBackup, sourceKey, stagingDir, cancellationToken))
                {
                    File.Move(resolvedBackup, resolvedDataset, overwrite: true);
                    if (await DatasetAtRestRotationStaging.TryVerifyDecryptableAsync(
                            resolvedDataset, sourceKey, stagingDir, cancellationToken))
                    {
                        DatasetAtRestRotationStaging.TryDeleteFile(resolvedStaged);
                        DatasetAtRestRotationStaging.TryDeleteFile(resolvedPlain);
                        DatasetAtRestRotationStaging.TryDeleteFile(journalPath);
                        reverted++;
                        diagnostics.Add(
                            $"Reverted interrupted rotation '{entry.JournalId}' from verified backup ({entry.SourceVersion}).");
                    }
                    else
                    {
                        unrecovered++;
                        diagnostics.Add(
                            $"Interrupted rotation '{entry.JournalId}' restored backup but verification failed; journal retained.");
                    }
                }
                else
                {
                    unrecovered++;
                    diagnostics.Add(
                        $"Interrupted rotation '{entry.JournalId}' cannot be verified or reverted safely (stamp='{dataset?.AtRestKeyVersion ?? "<missing>"}', source='{entry.SourceVersion}', target='{entry.TargetVersion}'); backup and journal retained.");
                }
            }
            catch (Exception ex)
            {
                if (dataset is not null)
                    db.Entry(dataset).State = EntityState.Unchanged;
                unrecovered++;
                log.LogError(ex, "Failed to recover rotation journal {JournalId}.", entry.JournalId);
                diagnostics.Add($"Recovery failed for rotation journal '{entry.JournalId}'; backup and journal retained.");
            }
        }

        return new DatasetRotationRecoveryResult(completed, reverted, unrecovered, diagnostics);
    }

    private string ResolveSourceVersion(string? storedVersion) =>
        storedVersion
        ?? (_keyAuthority is null ? config.Dataset.AtRestKeyVersion : null)
        ?? throw new InvalidOperationException(
            "An unstamped dataset cannot be rotated with a provider-backed key.");

    private async Task<string?> TryResolveKeyAsync(string version, CancellationToken cancellationToken)
    {
        try
        {
            return await ResolveKeyAsync(version, cancellationToken);
        }
        catch
        {
            return null;
        }
    }

    private async Task<string> ResolveKeyAsync(string version, CancellationToken cancellationToken)
    {
        if (_keyAuthority is not null)
        {
            using var lease = await _keyAuthority.ResolveForReadAsync(version, cancellationToken);
            return Convert.ToBase64String(lease.Bytes.Span);
        }
        if (version.Equals(config.Dataset.AtRestKeyVersion, StringComparison.OrdinalIgnoreCase))
            return config.Dataset.AtRestKey!;
        if (config.Dataset.PreviousAtRestKeys.TryGetValue(version, out var key))
            return key;
        throw new InvalidOperationException($"No at-rest key is configured for dataset key version '{version}'.");
    }

    private string KeyScope => _tenantScope.TenantId;

    /// <summary>
    /// Writes the dataset under the target key to a brand-new immutable versioned file (using Stage 2's
    /// staging directory and decryptability verification), then points the catalog row at it with a
    /// single 5-field conditional update (DI-1). A concurrent refresh, edit, or deletion always wins;
    /// the replaced file is never overwritten in place and no backup is ever restored over newer data.
    /// </summary>
    private async Task<Outcome> RotateOneAsync(
        int datasetId, string targetKey, string targetVersion, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var dataset = await _tenantScope.Query(db).AsNoTracking()
                .FirstOrDefaultAsync(d => d.Id == datasetId, cancellationToken);
            if (dataset is null || string.IsNullOrEmpty(dataset.ParquetFilePath))
                return Outcome.Deleted;

            var sourceVersion = ResolveSourceVersion(dataset.AtRestKeyVersion);
            if (sourceVersion.Equals(targetVersion, StringComparison.OrdinalIgnoreCase))
            {
                if (dataset.AtRestKeyVersion is not null)
                    return Outcome.AlreadyCurrent;
                if (await SwitchAsync(dataset, dataset.ParquetFilePath, targetVersion, cancellationToken))
                    return Outcome.AlreadyCurrent;
                continue;
            }

            var sourceKey = await ResolveKeyAsync(sourceVersion, cancellationToken);
            var tenantRoot = _tenantScope.DatasetStorageRoot(config);
            var stagingDir = DatasetAtRestRotationStaging.EnsureStagingDirectory(tenantRoot);
            var token = Guid.NewGuid().ToString("N");
            var plainPath = Path.Combine(stagingDir, $"{DatasetAtRestRotationStaging.PlainArtifactPrefix}{token}.parquet");
            var stagedPath = Path.Combine(stagingDir, $"{DatasetAtRestRotationStaging.StagedArtifactPrefix}{token}.parquet");
            var backupPath = Path.Combine(stagingDir, $"{DatasetAtRestRotationStaging.BackupArtifactPrefix}{token}.parquet");
            var journalPath = DatasetAtRestRotationStaging.GetJournalPath(stagingDir, token);

            DatasetRotationJournalEntry MakeEntry(string datasetPath, DatasetRotationPhase phase) => new(
                SchemaVersion: 1,
                JournalId: token,
                TenantId: KeyScope,
                DatasetId: dataset.Id,
                DatasetName: dataset.Name,
                DatasetPath: datasetPath,
                SourceVersion: sourceVersion,
                TargetVersion: targetVersion,
                Phase: phase,
                PlainPath: plainPath,
                StagedPath: stagedPath,
                BackupPath: backupPath,
                UpdatedUtc: DateTime.UtcNow,
                HasOriginalIdentity: true,
                OriginalParquetFilePath: dataset.ParquetFilePath,
                OriginalAtRestKeyVersion: dataset.AtRestKeyVersion,
                OriginalLastRefresh: dataset.LastRefresh,
                OriginalVersion: dataset.Version);

            var ciphertextReplaced = false;
            string newPath;
            try
            {
                if (!_tenantScope.TryResolveDatasetPath(config, dataset.ParquetFilePath, out var currentPath)
                    || !File.Exists(currentPath))
                {
                    throw new InvalidOperationException("The managed dataset file is missing or outside DatasetRootPath.");
                }

                DatasetAtRestRotationStaging.WriteAtomic(journalPath, MakeEntry(currentPath, DatasetRotationPhase.Prepared));
                if (_onPhasePersisted is not null)
                    await _onPhasePersisted(DatasetRotationPhase.Prepared, cancellationToken);

                newPath = await ReencryptAsync(
                    dataset, currentPath, sourceKey, targetKey, stagingDir, plainPath, stagedPath, backupPath,
                    journalPath, MakeEntry, () => ciphertextReplaced = true, cancellationToken);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                DatasetAtRestRotationStaging.TryDeleteFile(plainPath);
                DatasetAtRestRotationStaging.TryDeleteFile(stagedPath);
                if (!ciphertextReplaced)
                {
                    DatasetAtRestRotationStaging.TryDeleteFile(backupPath);
                    DatasetAtRestRotationStaging.TryDeleteFile(journalPath);
                }
                // The file may be gone because the dataset was replaced or deleted while it was read (DI-1).
                if (await Unchanged(dataset).AnyAsync(cancellationToken)) throw;
                continue;
            }

            // Switch the path and key version together only if the row is unchanged since read.
            // If another write won the CAS, delete our unused new file and retry; the live file
            // was never touched.
            if (await SwitchAsync(dataset, newPath, targetVersion, cancellationToken))
            {
                var committedJournalWritten = false;
                try
                {
                    DatasetAtRestRotationStaging.WriteAtomic(journalPath, MakeEntry(newPath, DatasetRotationPhase.MetadataCommitted));
                    committedJournalWritten = true;
                    if (_onPhasePersisted is not null)
                        await _onPhasePersisted(DatasetRotationPhase.MetadataCommitted, cancellationToken);
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    // DB commit already succeeded (DI-1); never revert the live dataset or delete
                    // the journal before verified recovery has run (S2-2).
                    log.LogWarning(ex,
                        "Dataset {DatasetName} rotated to {TargetVersion} but failed to persist MetadataCommitted journal; recovery will reconcile.",
                        dataset.Name, targetVersion);
                }
                finally
                {
                    if (committedJournalWritten)
                    {
                        DatasetAtRestRotationStaging.TryDeleteFile(backupPath);
                        DatasetAtRestRotationStaging.TryDeleteFile(journalPath);
                    }
                }

                if (_tenantScope.TryResolveDatasetPath(config, dataset.ParquetFilePath, out var replaced))
                    DatasetFileVersions.Supersede(replaced, log);
                return Outcome.Rotated;
            }

            DatasetAtRestRotationStaging.TryDeleteFile(newPath);
            DatasetAtRestRotationStaging.TryDeleteFile(backupPath);
            DatasetAtRestRotationStaging.TryDeleteFile(journalPath);
        }

        throw new InvalidOperationException(
            "The dataset kept changing while its key was rotated. Its data is intact; run the rotation again.");
    }

    /// <summary>The row exactly as it was read, so one statement both checks it and changes it.</summary>
    private IQueryable<Dataset> Unchanged(Dataset read) =>
        _tenantScope.Query(db).Where(d => d.Id == read.Id
            && d.ParquetFilePath == read.ParquetFilePath
            && d.AtRestKeyVersion == read.AtRestKeyVersion
            && d.LastRefresh == read.LastRefresh
            && d.Version == read.Version);

    private async Task<bool> SwitchAsync(
        Dataset read, string path, string targetVersion, CancellationToken cancellationToken)
    {
        // Keep Version unchanged: the data is identical, so rotation must not refuse a concurrent edit.
        var switched = await Unchanged(read).ExecuteUpdateAsync(set => set
            .SetProperty(d => d.ParquetFilePath, path)
            .SetProperty(d => d.AtRestKeyVersion, targetVersion)
            .SetProperty(d => d.EncryptionMode, DatasetEncryptionMode.MachineBound)
            .SetProperty(d => d.UpdatedAt, DateTime.UtcNow), cancellationToken) == 1;
        if (switched)
            await DatasetRegistryService.ReloadTrackedAsync(db, d => d.Id == read.Id, cancellationToken);
        return switched;
    }

    private async Task<string> ReencryptAsync(
        Dataset dataset,
        string path,
        string sourceKey,
        string targetKey,
        string stagingDir,
        string plainPath,
        string stagedPath,
        string backupPath,
        string journalPath,
        Func<string, DatasetRotationPhase, DatasetRotationJournalEntry> makeEntry,
        Action markCiphertextReplaced,
        CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(path)!;
        try
        {
            await Password(sourceKey).DecryptFileAsync(path, plainPath, cancellationToken);
            await Password(targetKey).EncryptFileAsync(plainPath, stagedPath, cancellationToken);
            DatasetAtRestRotationStaging.TryDeleteFile(plainPath);

            if (!File.Exists(stagedPath) || new FileInfo(stagedPath).Length == 0)
                throw new InvalidDataException("Rotation did not produce a valid encrypted file.");

            if (!await DatasetAtRestRotationStaging.TryVerifyDecryptableAsync(
                    stagedPath, targetKey, stagingDir, cancellationToken))
            {
                throw new InvalidDataException("Rotation output failed target-key decryptability verification.");
            }

            File.Copy(path, backupPath, overwrite: true);
            DatasetAtRestRotationStaging.WriteAtomic(journalPath, makeEntry(path, DatasetRotationPhase.BackupCreated));
            if (_onPhasePersisted is not null)
                await _onPhasePersisted(DatasetRotationPhase.BackupCreated, cancellationToken);

            var newPath = DatasetFileVersions.NewPath(directory, dataset.Name, dataset.Id);
            File.Move(stagedPath, newPath, overwrite: false);
            DatasetAtRestRotationStaging.WriteAtomic(journalPath, makeEntry(newPath, DatasetRotationPhase.CiphertextReplaced));
            markCiphertextReplaced();
            if (_onPhasePersisted is not null)
                await _onPhasePersisted(DatasetRotationPhase.CiphertextReplaced, cancellationToken);
            return newPath;
        }
        finally
        {
            DatasetAtRestRotationStaging.TryDeleteFile(plainPath);
            DatasetAtRestRotationStaging.TryDeleteFile(stagedPath);
        }
    }

    private static EncryptionOptions Password(string key) =>
        new(new Dictionary<string, string> { ["ENCRYPT"] = "PASSWORD", ["PASSWORD"] = key });

    private static bool IsPathWithinRoot(string root, string candidate, out string resolved)
    {
        resolved = string.Empty;
        if (string.IsNullOrWhiteSpace(candidate))
            return false;
        return SafePath.TryResolveWithinRoot(Path.GetFullPath(root), candidate, out resolved);
    }

    private static bool PathsEqual(string a, string b) =>
        string.Equals(
            Path.GetFullPath(a),
            Path.GetFullPath(b),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
