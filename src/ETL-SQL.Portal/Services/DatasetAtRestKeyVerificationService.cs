using ETL_SQL.Core;
using ETL_SQL.Core.Security;
using ETL_SQL.Portal.Data;
using Microsoft.EntityFrameworkCore;

namespace ETL_SQL.Portal.Services;

public enum DatasetKeyVerificationStatus
{
    Verified,
    Unstamped,
    DecryptFailed,
    KeyUnavailable,
    FileMissing,
    PathOutsideTenantRoot
}

/// <summary>Non-secret verification status for a single managed dataset artifact.</summary>
public sealed record DatasetKeyVerificationItem(
    int DatasetId,
    string DatasetName,
    string TenantId,
    string Format,
    DatasetEncryptionMode EncryptionMode,
    string? StampedKeyVersion,
    DatasetKeyVerificationStatus Status,
    string? Diagnostic);

/// <summary>Aggregate stamp-vs-decryptability report for a single tenant partition.</summary>
public sealed record DatasetKeyVerificationReport(
    string TenantId,
    int TotalDatasets,
    int VerifiedCount,
    int UnstampedCount,
    int FailedCount,
    int PendingRotationJournals,
    IReadOnlyList<DatasetKeyVerificationItem> Items);

/// <summary>Precondition check determining whether a historical key version can be retired safely.</summary>
public sealed record DatasetKeyRetirementCheckResult(
    string TenantId,
    string KeyVersion,
    bool SafeToRetire,
    int DatasetsUsingVersion,
    int UnstampedDatasets,
    int PendingJournalsReferencingVersion,
    int VerificationFailures,
    IReadOnlyList<string> BlockingReasons);

/// <summary>Read-only inventory entry for a legacy unstamped dataset artifact.</summary>
public sealed record LegacyUnstampedDatasetInventoryItem(
    int DatasetId,
    string DatasetName,
    string TenantId,
    string Format,
    DatasetEncryptionMode EncryptionMode,
    string? VerifiedSourceVersion,
    string Status);

/// <summary>Outcome of an owner-authorized unstamped dataset migration attempt.</summary>
public sealed record LegacyDatasetMigrationResult(
    int DatasetId,
    string DatasetName,
    string TenantId,
    string StampedVersion,
    bool Migrated,
    string Diagnostic);

/// <summary>
/// Provides stamp-vs-decryptability verification, key-retirement gating, read-only legacy
/// unstamped inventory, and owner-authorized verified-decryption migration for managed datasets.
/// No method emits key material or decrypted plaintext in diagnostics or return DTOs.
/// </summary>
public sealed class DatasetAtRestKeyVerificationService
{
    private readonly PortalDbContext _db;
    private readonly PortalConfig _config;
    private readonly ILogger<DatasetAtRestKeyVerificationService> _log;
    private readonly DatasetTenantScope _tenantScope;
    private readonly HostDerivedDatasetKeyAuthority? _keyAuthority;

    public DatasetAtRestKeyVerificationService(
        PortalDbContext db,
        PortalConfig config,
        ILogger<DatasetAtRestKeyVerificationService> log,
        IKeyMaterialProvider? keyProvider = null,
        DatasetTenantScope? tenantScope = null)
    {
        _db = db;
        _config = config;
        _log = log;
        _tenantScope = tenantScope ?? new DatasetTenantScope(config);
        _keyAuthority = keyProvider is null
            ? null
            : new HostDerivedDatasetKeyAuthority(keyProvider, _tenantScope.TenantId);
    }

    private string KeyScope => _tenantScope.TenantId;

    /// <summary>
    /// Verifies that every managed dataset in the tenant partition has a key version stamp
    /// that matches actual decryptability with that version's key.
    /// </summary>
    public async Task<DatasetKeyVerificationReport> VerifyDatasetsAsync(
        CancellationToken cancellationToken = default)
    {
        var tenantRoot = _tenantScope.DatasetStorageRoot(_config);
        var stagingDir = DatasetAtRestRotationStaging.EnsureStagingDirectory(tenantRoot);
        var pendingJournals = DatasetAtRestRotationStaging.ListJournalFiles(tenantRoot).Count;

        var datasets = await _tenantScope.Query(_db)
            .AsNoTracking()
            .Where(d => d.ParquetFilePath != "")
            .OrderBy(d => d.Id)
            .ToListAsync(cancellationToken);

        var items = new List<DatasetKeyVerificationItem>(datasets.Count);
        var verified = 0;
        var unstamped = 0;
        var failed = 0;

        foreach (var dataset in datasets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var format = GetFormat(dataset.ParquetFilePath);

            if (!_tenantScope.TryResolveDatasetPath(_config, dataset.ParquetFilePath, out var resolvedPath))
            {
                failed++;
                items.Add(new DatasetKeyVerificationItem(
                    dataset.Id, dataset.Name, KeyScope, format, dataset.EncryptionMode,
                    dataset.AtRestKeyVersion, DatasetKeyVerificationStatus.PathOutsideTenantRoot,
                    "Dataset path resolved outside the tenant storage root."));
                continue;
            }

            if (!File.Exists(resolvedPath))
            {
                failed++;
                items.Add(new DatasetKeyVerificationItem(
                    dataset.Id, dataset.Name, KeyScope, format, dataset.EncryptionMode,
                    dataset.AtRestKeyVersion, DatasetKeyVerificationStatus.FileMissing,
                    "Dataset file is missing."));
                continue;
            }

            if (string.IsNullOrWhiteSpace(dataset.AtRestKeyVersion))
            {
                unstamped++;
                items.Add(new DatasetKeyVerificationItem(
                    dataset.Id, dataset.Name, KeyScope, format, dataset.EncryptionMode,
                    null, DatasetKeyVerificationStatus.Unstamped,
                    "Dataset has no stamped key version."));
                continue;
            }

            string? key;
            try
            {
                key = await ResolveKeyAsync(dataset.AtRestKeyVersion, cancellationToken);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Key version {Version} unavailable for dataset {DatasetId}.",
                    dataset.AtRestKeyVersion, dataset.Id);
                failed++;
                items.Add(new DatasetKeyVerificationItem(
                    dataset.Id, dataset.Name, KeyScope, format, dataset.EncryptionMode,
                    dataset.AtRestKeyVersion, DatasetKeyVerificationStatus.KeyUnavailable,
                    $"Key version '{dataset.AtRestKeyVersion}' is unavailable."));
                continue;
            }

            var decryptable = await DatasetAtRestRotationStaging.TryVerifyDecryptableAsync(
                resolvedPath, key, stagingDir, cancellationToken);
            if (decryptable)
            {
                verified++;
                items.Add(new DatasetKeyVerificationItem(
                    dataset.Id, dataset.Name, KeyScope, format, dataset.EncryptionMode,
                    dataset.AtRestKeyVersion, DatasetKeyVerificationStatus.Verified,
                    null));
            }
            else
            {
                failed++;
                items.Add(new DatasetKeyVerificationItem(
                    dataset.Id, dataset.Name, KeyScope, format, dataset.EncryptionMode,
                    dataset.AtRestKeyVersion, DatasetKeyVerificationStatus.DecryptFailed,
                    $"Dataset failed decryptability verification with stamped version '{dataset.AtRestKeyVersion}'."));
            }
        }

        return new DatasetKeyVerificationReport(
            KeyScope, datasets.Count, verified, unstamped, failed, pendingJournals, items);
    }

    /// <summary>
    /// Checks whether a historical key version may be retired safely. Fails closed if any dataset
    /// still uses the version, any unstamped dataset exists, any verification failure occurred,
    /// any pending rotation journal exists or references the version, or saved report snapshots
    /// and retained historical backups have not been confirmed clear of the version.
    /// </summary>
    public Task<DatasetKeyRetirementCheckResult> CanRetireKeyVersionAsync(
        string keyVersion,
        CancellationToken cancellationToken = default) =>
        CanRetireKeyVersionAsync(keyVersion, reportSnapshotsAndBackupsCleared: false, cancellationToken);

    /// <summary>
    /// Checks whether a historical key version may be retired safely, requiring explicit
    /// confirmation that saved report snapshots and retained historical backups no longer
    /// depend on <paramref name="keyVersion"/>.
    /// </summary>
    public async Task<DatasetKeyRetirementCheckResult> CanRetireKeyVersionAsync(
        string keyVersion,
        bool reportSnapshotsAndBackupsCleared,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(keyVersion))
            throw new ArgumentException("A key version is required.", nameof(keyVersion));

        var version = keyVersion.Trim();
        var report = await VerifyDatasetsAsync(cancellationToken);

        var usingVersion = report.Items.Count(item =>
            string.Equals(item.StampedKeyVersion, version, StringComparison.OrdinalIgnoreCase));

        var tenantRoot = _tenantScope.DatasetStorageRoot(_config);
        var journalPaths = DatasetAtRestRotationStaging.ListJournalFiles(tenantRoot);
        var journalsReferencing = 0;
        foreach (var journalPath in journalPaths)
        {
            if (!DatasetAtRestRotationStaging.TryRead(journalPath, out var entry) || entry is null)
            {
                journalsReferencing++;
                continue;
            }

            if (string.Equals(entry.SourceVersion, version, StringComparison.OrdinalIgnoreCase)
                || string.Equals(entry.TargetVersion, version, StringComparison.OrdinalIgnoreCase))
            {
                journalsReferencing++;
            }
        }

        var reasons = new List<string>();
        if (usingVersion > 0)
            reasons.Add($"{usingVersion} dataset(s) are still stamped with key version '{version}'.");
        if (report.UnstampedCount > 0)
            reasons.Add($"{report.UnstampedCount} unstamped dataset(s) remain unverified.");
        if (report.FailedCount > 0)
            reasons.Add($"{report.FailedCount} dataset(s) failed key verification.");
        if (report.PendingRotationJournals > 0)
            reasons.Add($"{report.PendingRotationJournals} pending rotation journal(s) must be reconciled first.");
        if (journalsReferencing > 0)
            reasons.Add($"{journalsReferencing} pending rotation journal(s) reference key version '{version}' or are unreadable.");
        if (!reportSnapshotsAndBackupsCleared)
            reasons.Add($"Saved report snapshots and retained historical backups have not been verified clear of key version '{version}'.");

        return new DatasetKeyRetirementCheckResult(
            KeyScope,
            version,
            SafeToRetire: reasons.Count == 0,
            DatasetsUsingVersion: usingVersion,
            UnstampedDatasets: report.UnstampedCount,
            PendingJournalsReferencingVersion: journalsReferencing,
            VerificationFailures: report.FailedCount,
            BlockingReasons: reasons);
    }

    /// <summary>
    /// Produces a read-only inventory of unstamped datasets in the tenant partition, probing
    /// candidate key versions without mutating database metadata or ciphertext.
    /// </summary>
    public async Task<IReadOnlyList<LegacyUnstampedDatasetInventoryItem>> InventoryLegacyUnstampedAsync(
        IReadOnlyCollection<string> candidateVersions,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidateVersions);

        var tenantRoot = _tenantScope.DatasetStorageRoot(_config);
        var stagingDir = DatasetAtRestRotationStaging.EnsureStagingDirectory(tenantRoot);

        var unstamped = await _tenantScope.Query(_db)
            .AsNoTracking()
            .Where(d => d.ParquetFilePath != "" && d.AtRestKeyVersion == null)
            .OrderBy(d => d.Id)
            .ToListAsync(cancellationToken);

        var results = new List<LegacyUnstampedDatasetInventoryItem>(unstamped.Count);
        foreach (var dataset in unstamped)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var format = GetFormat(dataset.ParquetFilePath);

            if (!_tenantScope.TryResolveDatasetPath(_config, dataset.ParquetFilePath, out var resolvedPath)
                || !File.Exists(resolvedPath))
            {
                results.Add(new LegacyUnstampedDatasetInventoryItem(
                    dataset.Id, dataset.Name, KeyScope, format, dataset.EncryptionMode,
                    VerifiedSourceVersion: null, Status: "FileMissingOrOutOfRoot"));
                continue;
            }

            string? matchedVersion = null;
            foreach (var rawCandidate in candidateVersions)
            {
                if (string.IsNullOrWhiteSpace(rawCandidate))
                    continue;
                var candidate = rawCandidate.Trim();
                string key;
                try
                {
                    key = await ResolveKeyAsync(candidate, cancellationToken);
                }
                catch
                {
                    continue;
                }

                if (await DatasetAtRestRotationStaging.TryVerifyDecryptableAsync(
                        resolvedPath, key, stagingDir, cancellationToken))
                {
                    matchedVersion = candidate;
                    break;
                }
            }

            results.Add(new LegacyUnstampedDatasetInventoryItem(
                dataset.Id, dataset.Name, KeyScope, format, dataset.EncryptionMode,
                VerifiedSourceVersion: matchedVersion,
                Status: matchedVersion is null ? "Unverified" : "VerifiedCandidate"));
        }

        return results;
    }

    /// <summary>
    /// Stamps a legacy unstamped dataset only with explicit owner authorization and only after
    /// decryption with the intended candidate key version succeeds.
    /// </summary>
    public async Task<LegacyDatasetMigrationResult> MigrateUnstampedDatasetAsync(
        int datasetId,
        string candidateVersion,
        bool ownerAuthorized,
        CancellationToken cancellationToken = default)
    {
        if (!ownerAuthorized)
            throw new UnauthorizedAccessException("Legacy dataset migration requires explicit owner authorization.");
        if (string.IsNullOrWhiteSpace(candidateVersion))
            throw new ArgumentException("A candidate key version is required.", nameof(candidateVersion));

        var version = candidateVersion.Trim();
        var dataset = await _tenantScope.Query(_db)
            .FirstOrDefaultAsync(d => d.Id == datasetId, cancellationToken);
        if (dataset is null)
        {
            throw new InvalidOperationException(
                $"Dataset {datasetId} was not found in tenant scope '{KeyScope}'.");
        }

        if (!string.IsNullOrWhiteSpace(dataset.AtRestKeyVersion))
        {
            return new LegacyDatasetMigrationResult(
                dataset.Id, dataset.Name, KeyScope, dataset.AtRestKeyVersion,
                Migrated: false, Diagnostic: "Dataset is already stamped.");
        }

        if (!_tenantScope.TryResolveDatasetPath(_config, dataset.ParquetFilePath, out var resolvedPath)
            || !File.Exists(resolvedPath))
        {
            return new LegacyDatasetMigrationResult(
                dataset.Id, dataset.Name, KeyScope, version,
                Migrated: false, Diagnostic: "Dataset file is missing or outside the tenant storage root.");
        }

        var key = await ResolveKeyAsync(version, cancellationToken);
        var tenantRoot = _tenantScope.DatasetStorageRoot(_config);
        var stagingDir = DatasetAtRestRotationStaging.EnsureStagingDirectory(tenantRoot);

        var decryptable = await DatasetAtRestRotationStaging.TryVerifyDecryptableAsync(
            resolvedPath, key, stagingDir, cancellationToken);
        if (!decryptable)
        {
            return new LegacyDatasetMigrationResult(
                dataset.Id, dataset.Name, KeyScope, version,
                Migrated: false,
                Diagnostic: $"Decryption verification failed for candidate version '{version}'; dataset left unstamped.");
        }

        dataset.AtRestKeyVersion = version;
        dataset.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(cancellationToken);

        return new LegacyDatasetMigrationResult(
            dataset.Id, dataset.Name, KeyScope, version,
            Migrated: true,
            Diagnostic: $"Verified decryption and stamped dataset with version '{version}'.");
    }

    private async Task<string> ResolveKeyAsync(string version, CancellationToken cancellationToken)
    {
        if (_keyAuthority is not null)
        {
            using var lease = await _keyAuthority.ResolveForReadAsync(version, cancellationToken);
            return Convert.ToBase64String(lease.Bytes.Span);
        }

        if (version.Equals(_config.Dataset.AtRestKeyVersion, StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(_config.Dataset.AtRestKey))
        {
            return _config.Dataset.AtRestKey;
        }

        if (_config.Dataset.PreviousAtRestKeys.TryGetValue(version, out var key)
            && !string.IsNullOrWhiteSpace(key))
        {
            return key;
        }

        throw new InvalidOperationException($"No at-rest key is configured for dataset key version '{version}'.");
    }

    private static string GetFormat(string path)
    {
        var ext = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
        return string.IsNullOrWhiteSpace(ext) ? "unknown" : ext;
    }
}
