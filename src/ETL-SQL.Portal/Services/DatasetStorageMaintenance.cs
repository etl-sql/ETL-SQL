using System.Text.RegularExpressions;
using ETL_SQL.Core.Data;
using ETL_SQL.Portal.Data;
using Microsoft.EntityFrameworkCore;

namespace ETL_SQL.Portal.Services;

public static class DatasetStorageMaintenance
{
    public const string ClusterLockName = "portal-dataset-storage-reconciliation";
    private static readonly TimeSpan ClusterLockTtl = TimeSpan.FromMinutes(10);

    private static readonly Regex ManagedFileName =
        new(@"^.+_\d+\.parquet$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static async Task ReconcileAsync(
        PortalDbContext db,
        PortalConfig config,
        ILogger logger,
        bool deepOrphanScan = false,
        int pageSize = 1_000,
        IClusterLockStore? clusterLockStore = null,
        string? clusterLockOwner = null)
    {
        if (pageSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(pageSize), "Page size must be positive.");

        if (clusterLockStore is not null)
        {
            var owner = string.IsNullOrWhiteSpace(clusterLockOwner)
                ? $"{Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid():N}"
                : clusterLockOwner;
            if (!await clusterLockStore.TryAcquireLockAsync(ClusterLockName, owner, ClusterLockTtl))
            {
                logger.LogInformation(
                    "Dataset storage reconciliation skipped because another Portal node owns cluster lock {LockName}.",
                    ClusterLockName);
                return;
            }
        }

        var root = Path.GetFullPath(config.DatasetRootPath);
        Directory.CreateDirectory(root);

        foreach (var path in Directory.EnumerateFiles(root, ".*", SearchOption.AllDirectories)
                     .Where(p => Path.GetFileName(p).Contains(".tmp-", StringComparison.OrdinalIgnoreCase)
                              || Path.GetFileName(p).Contains(".bak-", StringComparison.OrdinalIgnoreCase)
                              || Path.GetFileName(p).StartsWith(".rotate-", StringComparison.OrdinalIgnoreCase)))
        {
            TryDelete(path, logger, "abandoned dataset staging file");
        }

        var referenced = deepOrphanScan
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : null;
        var orphanRows = new List<(int Id, string Path)>();
        var lastId = 0;
        var removedRows = 0;

        while (true)
        {
            var datasets = await db.Datasets
                .AsNoTracking()
                .Where(d => d.Id > lastId)
                .OrderBy(d => d.Id)
                .Select(d => new { d.Id, d.TenantId, d.ParquetFilePath })
                .Take(pageSize)
                .ToListAsync();
            if (datasets.Count == 0)
                break;

            foreach (var dataset in datasets)
            {
                lastId = dataset.Id;

                if (string.IsNullOrWhiteSpace(dataset.ParquetFilePath))
                {
                    orphanRows.Add((dataset.Id, dataset.ParquetFilePath));
                    continue;
                }

                if (!DatasetTenantScope.TryResolveDatasetPath(
                        config, dataset.TenantId, dataset.ParquetFilePath, out var resolved))
                    continue;

                if (File.Exists(resolved))
                    referenced?.Add(resolved);
                else
                    orphanRows.Add((dataset.Id, dataset.ParquetFilePath));
            }

            // Only while the row still names the missing file: another node may have refreshed it since.
            foreach (var (id, path) in orphanRows)
                removedRows += await db.Datasets
                    .Where(d => d.Id == id && d.ParquetFilePath == path)
                    .ExecuteDeleteAsync();
            orphanRows.Clear();
        }

        if (removedRows > 0)
        {
            logger.LogWarning(
                "Removed {Count} dataset catalog rows whose managed cache file was missing.",
                removedRows);
        }

        if (!deepOrphanScan || referenced is null)
            return;

        foreach (var path in Directory.EnumerateFiles(root, "*.parquet", SearchOption.AllDirectories))
        {
            var fullPath = Path.GetFullPath(path);
            // Versioned files may belong to a running write; DatasetFileVersions retires those by age.
            if (ManagedFileName.IsMatch(Path.GetFileName(fullPath))
                && !DatasetFileVersions.IsVersionedName(fullPath)
                && !referenced.Contains(fullPath))
                TryDelete(fullPath, logger, "orphaned managed dataset file");
        }
    }

    private static void TryDelete(string path, ILogger logger, string description)
    {
        try
        {
            File.Delete(path);
            logger.LogInformation("Removed {Description}: {Path}", description, path);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not remove {Description}: {Path}", description, path);
        }
    }
}
