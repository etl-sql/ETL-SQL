using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using ETL_SQL.Core;
using ETL_SQL.Core.Common;

namespace ETL_SQL.Portal.Services;

/// <summary>
/// Durable state-machine phases persisted in a per-rotation journal so interrupted
/// dataset key rotations can be deterministically completed or reverted on restart.
/// </summary>
public enum DatasetRotationPhase
{
    Prepared,
    BackupCreated,
    CiphertextReplaced,
    MetadataCommitted
}

/// <summary>Summary of interrupted rotation journal reconciliation.</summary>
public sealed record DatasetRotationRecoveryResult(
    int RecoveredCompleted,
    int RecoveredReverted,
    int UnrecoveredFailures,
    IReadOnlyList<string> Diagnostics);

/// <summary>Thrown when a rotation or recovery is already active for the same tenant storage root.</summary>
public sealed class DatasetRotationInProgressException : InvalidOperationException
{
    public DatasetRotationInProgressException(string message) : base(message) { }
    public DatasetRotationInProgressException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>
/// Cross-process and in-process exclusive lease scoped to one tenant's rotation staging directory.
/// Fails closed immediately with <see cref="DatasetRotationInProgressException"/> when another
/// rotation or recovery holds the lease.
/// </summary>
internal sealed class DatasetAtRestRotationLock : IDisposable
{
    internal const string LockFileName = ".rotation.lock";
    private static readonly ConcurrentDictionary<string, byte> ActiveLocks = new(StringComparer.OrdinalIgnoreCase);

    private readonly string _key;
    private readonly FileStream _stream;
    private int _disposed;

    private DatasetAtRestRotationLock(string key, FileStream stream)
    {
        _key = key;
        _stream = stream;
    }

    internal static DatasetAtRestRotationLock Acquire(string tenantStorageRoot)
    {
        var stagingDir = DatasetAtRestRotationStaging.EnsureStagingDirectory(tenantStorageRoot);
        var lockPath = Path.GetFullPath(Path.Combine(stagingDir, LockFileName));
        if (DatasetAtRestRotationStaging.IsReparsePoint(lockPath))
            throw new IOException("Dataset rotation lock path must not be a link or reparse point.");

        if (!ActiveLocks.TryAdd(lockPath, 0))
        {
            throw new DatasetRotationInProgressException(
                "A dataset key rotation or recovery is already in progress for this tenant.");
        }

        try
        {
            var stream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            return new DatasetAtRestRotationLock(lockPath, stream);
        }
        catch (IOException ex)
        {
            ActiveLocks.TryRemove(lockPath, out _);
            throw new DatasetRotationInProgressException(
                "A dataset key rotation or recovery is already in progress for this tenant.", ex);
        }
        catch
        {
            ActiveLocks.TryRemove(lockPath, out _);
            throw;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try { _stream.Dispose(); } catch { }
        ActiveLocks.TryRemove(_key, out _);
    }
}

internal sealed record DatasetRotationJournalEntry(
    int SchemaVersion,
    string JournalId,
    string TenantId,
    int DatasetId,
    string DatasetName,
    string DatasetPath,
    string SourceVersion,
    string TargetVersion,
    DatasetRotationPhase Phase,
    string PlainPath,
    string StagedPath,
    string BackupPath,
    DateTime UpdatedUtc,
    bool HasOriginalIdentity = false,
    string? OriginalParquetFilePath = null,
    string? OriginalAtRestKeyVersion = null,
    DateTime? OriginalLastRefresh = null,
    long? OriginalVersion = null);

internal static class DatasetAtRestRotationStaging
{
    internal const string StagingDirectoryName = ".rotation-staging";
    internal const string JournalFilePrefix = "journal-";
    internal const string JournalFileExtension = ".json";
    internal const string PlainArtifactPrefix = ".rotate-plain-";
    internal const string StagedArtifactPrefix = ".rotate-";
    internal const string BackupArtifactPrefix = ".rotate-backup-";
    internal const string VerifyPlainPrefix = ".verify-plain-";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    internal static string GetStagingDirectory(string tenantStorageRoot) =>
        Path.Combine(Path.GetFullPath(tenantStorageRoot), StagingDirectoryName);

    internal static string EnsureStagingDirectory(string tenantStorageRoot)
    {
        var root = Path.GetFullPath(tenantStorageRoot);
        var staging = GetStagingDirectory(root);
        Directory.CreateDirectory(staging);

        if (!SafePath.TryResolveWithinRoot(root, staging, out var resolved))
        {
            throw new InvalidOperationException(
                "Dataset rotation staging directory resolved outside the tenant storage root.");
        }

        if (IsReparsePoint(resolved))
            throw new IOException("Dataset rotation staging directory must not be a link or reparse point.");

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                resolved,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return resolved;
    }

    internal static string GetJournalPath(string stagingDirectory, string token) =>
        Path.Combine(stagingDirectory, $"{JournalFilePrefix}{token}{JournalFileExtension}");

    internal static IReadOnlyList<string> ListJournalFiles(string tenantStorageRoot)
    {
        var staging = GetStagingDirectory(tenantStorageRoot);
        if (!Directory.Exists(staging))
            return [];

        if (!SafePath.TryResolveWithinRoot(Path.GetFullPath(tenantStorageRoot), staging, out var resolved))
            return [];

        if (IsReparsePoint(resolved))
            return [];

        return Directory.EnumerateFiles(resolved, $"{JournalFilePrefix}*{JournalFileExtension}")
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Resolves a candidate staging artifact path strictly inside <paramref name="stagingDirectory"/>,
    /// requiring a matching artifact filename prefix and rejecting symlinks/reparse points.
    /// </summary>
    internal static bool TryResolveStagingArtifact(
        string stagingDirectory,
        string? candidatePath,
        string expectedPrefix,
        out string resolved)
    {
        resolved = string.Empty;
        if (string.IsNullOrWhiteSpace(candidatePath))
            return false;

        var fullStaging = Path.TrimEndingDirectorySeparator(Path.GetFullPath(stagingDirectory));
        if (!SafePath.TryResolveWithinRoot(fullStaging, candidatePath, out var candidateResolved))
            return false;

        var parent = Path.GetDirectoryName(candidateResolved);
        if (string.IsNullOrEmpty(parent)
            || !string.Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(parent)),
                fullStaging,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            return false;
        }

        var fileName = Path.GetFileName(candidateResolved);
        if (!fileName.StartsWith(expectedPrefix, StringComparison.Ordinal))
            return false;

        // Avoid treating backup/plain artifacts as staged ciphertext.
        if (expectedPrefix == StagedArtifactPrefix
            && (fileName.StartsWith(PlainArtifactPrefix, StringComparison.Ordinal)
                || fileName.StartsWith(BackupArtifactPrefix, StringComparison.Ordinal)))
        {
            return false;
        }

        if (IsReparsePoint(candidateResolved))
            return false;

        resolved = candidateResolved;
        return true;
    }

    /// <summary>
    /// Removes orphaned decrypted plaintext temporary files (<c>.verify-plain-*.tmp</c> and
    /// <c>.rotate-plain-*.parquet</c>) strictly inside the tenant staging directory. Must be called
    /// only while holding <see cref="DatasetAtRestRotationLock"/>.
    /// </summary>
    internal static int CleanupOrphanedPlaintextFiles(string tenantStorageRoot) =>
        CleanupOrphanedPlaintextFiles(tenantStorageRoot, out _);

    internal static int CleanupOrphanedPlaintextFiles(string tenantStorageRoot, out int failed)
    {
        failed = 0;
        var root = Path.GetFullPath(tenantStorageRoot);
        var staging = GetStagingDirectory(root);
        if (!Directory.Exists(staging))
            return 0;

        if (!SafePath.TryResolveWithinRoot(root, staging, out var resolvedStaging)
            || IsReparsePoint(resolvedStaging))
        {
            return 0;
        }

        var removed = 0;
        foreach (var pattern in new[]
        {
            $"{VerifyPlainPrefix}*.tmp",
            $"{PlainArtifactPrefix}*.parquet",
            $"{JournalFilePrefix}*{JournalFileExtension}.tmp"
        })
        {
            foreach (var file in Directory.EnumerateFiles(resolvedStaging, pattern))
            {
                if (IsReparsePoint(file))
                    continue;
                if (TryDeleteFile(file))
                    removed++;
                else
                    failed++;
            }
        }

        return removed;
    }

    internal static void WriteAtomic(string journalPath, DatasetRotationJournalEntry entry)
    {
        var tmpPath = journalPath + ".tmp";
        var json = JsonSerializer.SerializeToUtf8Bytes(entry, JsonOptions);
        using (var stream = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(json);
            stream.Flush(flushToDisk: true);
        }
        File.Move(tmpPath, journalPath, overwrite: true);
    }

    internal static bool TryRead(string journalPath, out DatasetRotationJournalEntry? entry)
    {
        entry = null;
        try
        {
            var bytes = File.ReadAllBytes(journalPath);
            entry = JsonSerializer.Deserialize<DatasetRotationJournalEntry>(bytes, JsonOptions);
            return entry is not null
                && entry.SchemaVersion == 1
                && !string.IsNullOrWhiteSpace(entry.JournalId)
                && !string.IsNullOrWhiteSpace(entry.TenantId)
                && !string.IsNullOrWhiteSpace(entry.DatasetPath)
                && !string.IsNullOrWhiteSpace(entry.TargetVersion);
        }
        catch
        {
            entry = null;
            return false;
        }
    }

    internal static bool TryDeleteFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
                return true;
            }
            return false;
        }
        catch
        {
            // A subsequent recovery pass or maintenance sweep can remove abandoned files.
            return false;
        }
    }

    internal static bool IsReparsePoint(string path)
    {
        if (File.Exists(path) || Directory.Exists(path))
        {
            var attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
                return true;
        }
        var info = new FileInfo(path);
        return info.LinkTarget is not null;
    }

    internal static async Task<bool> TryVerifyDecryptableAsync(
        string encryptedPath,
        string key,
        string stagingDirectory,
        CancellationToken cancellationToken)
    {
        var verifyPlainPath = Path.Combine(stagingDirectory, $"{VerifyPlainPrefix}{Guid.NewGuid():N}.tmp");
        try
        {
            var options = new EncryptionOptions(new Dictionary<string, string>
            {
                ["ENCRYPT"] = "PASSWORD",
                ["PASSWORD"] = key
            });
            await options.DecryptFileAsync(encryptedPath, verifyPlainPath, cancellationToken);
            return File.Exists(verifyPlainPath);
        }
        catch
        {
            return false;
        }
        finally
        {
            TryDeleteFile(verifyPlainPath);
        }
    }
}
