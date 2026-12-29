using System.Text.RegularExpressions;
using ETL_SQL.Portal.Data;
using Microsoft.EntityFrameworkCore;

namespace ETL_SQL.Portal.Services;

/// <summary>
/// Names and retires the files behind a dataset. Every write creates a file whose name was never used
/// before, and the catalog row names the current one, so the single row update is what publishes new
/// data together with its key version. A file is never changed in place and never reused.
///
/// A replaced file stays for a while: a reader may have looked up its path just before the switch, and
/// an online backup copies the database first and the files after it. A ".superseded" marker beside the
/// file starts that clock. Removal depends only on what the catalog names at that moment, so files
/// left by a stopped process are removed the same way.
/// </summary>
public static class DatasetFileVersions
{
    public const string MarkerSuffix = ".superseded";
    private static readonly TimeSpan MinimumRetention = TimeSpan.FromMinutes(5);

    private static readonly Regex VersionedName = new(
        @"^.+_[0-9a-f]{32}_(?<id>\d+)\.parquet$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static string SafeName(string name) =>
        Regex.Replace(name.TrimStart('&', '#'), @"[^\w\-]", "_", RegexOptions.None).ToLowerInvariant();

    public static string NewPath(string directory, string name, int datasetId) =>
        Path.Combine(directory, $"{SafeName(name)}_{Guid.NewGuid():N}_{datasetId}.parquet");

    public static bool IsVersionedName(string path) => VersionedName.IsMatch(Path.GetFileName(path));

    /// <summary>Starts the retention clock of a file the catalog no longer names.</summary>
    public static void Supersede(string path, ILogger log)
    {
        try
        {
            if (!File.Exists(path)) return;
            using var _ = new FileStream(path + MarkerSuffix, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        }
        catch (IOException) when (File.Exists(path + MarkerSuffix))
        {
            // Already marked: the earlier clock stands.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.LogWarning(ex, "Could not mark the replaced dataset file {Path} for removal.", path);
        }
    }

    /// <summary>
    /// Removes every version of a deleted dataset, so its data does not outlive it. The id in a file
    /// name can belong to another dataset in a restored catalog, so a file that is still named stays.
    /// </summary>
    public static async Task DeleteAllAsync(PortalDbContext db, string directory, int datasetId, ILogger log)
    {
        if (!Directory.Exists(directory)) return;
        foreach (var path in Directory.EnumerateFiles(directory, $"*_{datasetId}.parquet").ToList())
            if (IsVersionedName(path) && !await IsNamedAsync(db, Path.GetFileName(path)))
                Remove(path, log);
    }

    private static Task<bool> IsNamedAsync(PortalDbContext db, string fileName, CancellationToken ct = default) =>
        db.Datasets.AsNoTracking().AnyAsync(d => d.ParquetFilePath.EndsWith(fileName), ct);

    /// <summary>
    /// Removes replaced files whose retention has passed. Any number of Portal nodes may run it at
    /// once: the catalog is read again just before each removal.
    /// </summary>
    public static async Task<int> SweepAsync(
        PortalDbContext db, PortalConfig config, DateTime utcNow, ILogger log, CancellationToken ct = default)
    {
        var root = Path.GetFullPath(config.DatasetRootPath);
        if (!Directory.Exists(root)) return 0;

        var retention = TimeSpan.FromMinutes(config.Dataset.SupersededFileRetentionMinutes);
        if (retention < MinimumRetention) retention = MinimumRetention;

        // List the files before reading the catalog: a file created after the listing is not judged.
        var files = Directory.EnumerateFiles(root, "*.parquet", SearchOption.AllDirectories)
            .Where(path => IsVersionedName(path) || File.Exists(path + MarkerSuffix))
            .ToList();
        var current = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in await db.Datasets.AsNoTracking().Select(d => d.ParquetFilePath).ToListAsync(ct))
            current.Add(FileName(path));

        var removed = 0;
        foreach (var path in files)
        {
            ct.ThrowIfCancellationRequested();
            var marker = path + MarkerSuffix;
            var name = Path.GetFileName(path);
            if (current.Contains(name))
            {
                TryDelete(marker, log);
                continue;
            }
            if (!File.Exists(marker))
            {
                // Left by a stopped process, or a write that has not reached the catalog yet.
                Supersede(path, log);
                continue;
            }
            if (utcNow - File.GetLastWriteTimeUtc(marker) < retention) continue;
            if (await IsNamedAsync(db, name, ct)) continue;
            if (Remove(path, log)) removed++;
        }

        foreach (var marker in Directory.EnumerateFiles(root, "*.parquet" + MarkerSuffix, SearchOption.AllDirectories).ToList())
            if (!File.Exists(marker[..^MarkerSuffix.Length]))
                TryDelete(marker, log);
        return removed;
    }

    private static string FileName(string path) => path[(path.LastIndexOfAny(['/', '\\']) + 1)..];

    private static bool Remove(string path, ILogger log)
    {
        if (!TryDelete(path, log)) return false;
        TryDelete(path + MarkerSuffix, log);
        return true;
    }

    private static bool TryDelete(string path, ILogger log)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.LogWarning(ex, "Could not remove the replaced dataset file {Path}; it is tried again later.", path);
            return false;
        }
    }
}
