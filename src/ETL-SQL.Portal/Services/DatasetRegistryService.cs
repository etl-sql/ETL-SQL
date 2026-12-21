using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Core.Data;
using ETL_SQL.Portal.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ETL_SQL.Portal.Services
{
    public class DatasetRegistryService : IDatasetRegistry
    {
        private readonly PortalDbContext _db;
        private readonly ILogger<DatasetRegistryService> _log;
        private readonly PortalConfig _config;
        private readonly DatasetPermissionService _permissions;
        private readonly DatasetTenantScope _tenantScope;

        public DatasetRegistryService(
            PortalDbContext db,
            ILogger<DatasetRegistryService> log,
            PortalConfig config,
            DatasetPermissionService permissions,
            DatasetTenantScope? tenantScope = null)
        {
            _db = db;
            _log = log;
            _config = config;
            _permissions = permissions;
            _tenantScope = tenantScope ?? new DatasetTenantScope(config);
        }

        public async Task<int> RegisterOrUpdate(DatasetMetadata metadata)
        {
            var existing = await _tenantScope.Query(_db)
                .FirstOrDefaultAsync(d => d.Name == metadata.Name);
            // This context may have loaded the row long ago; only its current state counts here.
            if (existing != null)
                await _db.Entry(existing).ReloadAsync();
            if (existing != null && _db.Entry(existing).State == EntityState.Detached)
                existing = null;

            EnsureUnchanged(metadata, existing);
            var isNew = existing == null;
            var previousPath = existing?.ParquetFilePath ?? "";

            if (existing == null)
            {
                existing = new Dataset
                {
                    TenantId = _tenantScope.TenantId,
                    Name = metadata.Name,
                    FolderPath = metadata.FolderPath
                };
                _db.Datasets.Add(existing);
                _log.LogInformation("Registering new dataset: {FolderPath}/{Name}", metadata.FolderPath, metadata.Name);
            }
            else
            {
                _log.LogInformation("Updating dataset: {FolderPath}/{Name}", metadata.FolderPath, metadata.Name);
                existing.Version = checked(existing.Version + 1);
            }

            existing.ParquetFilePath = ResolveDatasetPathOrThrow(metadata.ParquetFilePath);
            var portalKeyConfigured = _config.KeyManagement.Enabled
                || !string.IsNullOrWhiteSpace(_config.Dataset.AtRestKey);
            var hasCacheFile = !string.IsNullOrWhiteSpace(metadata.ParquetFilePath);
            if (hasCacheFile)
            {
                existing.AtRestKeyVersion = metadata.AtRestKeyVersion
                    ?? (portalKeyConfigured ? _config.Dataset.AtRestKeyVersion : null);
            }
            existing.OwningReportId = metadata.OwningReportId;
            existing.CreatedBy = metadata.CreatedBy;
            // Link to a folder for PUBLIC access checks: from the owning report when there is one,
            // otherwise (e.g. a published dataset) resolve the target folder by its logical Path.
            existing.FolderId = metadata.OwningReportId is int rid
                ? await _db.Reports.Where(r => r.TenantId == _tenantScope.TenantId && r.Id == rid)
                    .Select(r => (int?)r.FolderId).FirstOrDefaultAsync()
                : await _db.Folders.Where(f => f.TenantId == _tenantScope.TenantId
                        && f.Path == metadata.FolderPath)
                    .Select(f => (int?)f.Id).FirstOrDefaultAsync();
            existing.SourceQuery = metadata.SourceQuery;
            existing.AccessLevel = metadata.AccessLevel;
            // The stored mode describes the cache at rest: with a portal key configured the file
            // is always portal-managed (MachineBound), matching the rotation normalization —
            // the statement's transport ENCRYPT clause must not overwrite it.
            existing.EncryptionMode = portalKeyConfigured && hasCacheFile
                ? ETL_SQL.Core.DatasetEncryptionMode.MachineBound
                : metadata.EncryptionMode;
            existing.LastRefresh = metadata.LastRefresh;
            existing.Ttl = metadata.Ttl;
            existing.RefreshInterval = metadata.RefreshInterval;
            existing.RowCount = metadata.RowCount;
            existing.ColumnSchema = metadata.ColumnSchema;
            existing.FolderPath = metadata.FolderPath;   // mutable display metadata — a moved dataset updates its folder
            existing.UpdatedAt = DateTime.UtcNow;

            if (!isNew)
            {
                // A key rotation changes these without a new version, so they are always written
                // together, including a value that looks unchanged from here.
                var entry = _db.Entry(existing);
                entry.Property(d => d.ParquetFilePath).IsModified = true;
                entry.Property(d => d.AtRestKeyVersion).IsModified = true;
                entry.Property(d => d.EncryptionMode).IsModified = true;
            }

            await SaveRegistrationAsync(existing, isNew);
            metadata.Id = existing.Id;
            metadata.Version = existing.Version;

            if (ResolveDatasetPathOrNull(previousPath) is { Length: > 0 } replaced
                && !replaced.Equals(existing.ParquetFilePath, StringComparison.OrdinalIgnoreCase))
                DatasetFileVersions.Supersede(replaced, _log);

            await EnsureAuthorGrantsAsync(existing);
            return existing.Id;
        }

        /// <summary>Refuses a write that began before the dataset's current state was stored.</summary>
        private static void EnsureUnchanged(DatasetMetadata metadata, Dataset? current)
        {
            var replacedSinceRead = metadata.Id != 0 && current?.Id != metadata.Id;
            var changedSinceRead = metadata.Version is long version && current?.Version != version;
            // Allocating a row for a new dataset must not blank one that already holds data.
            var alreadyHoldsData = metadata.Id == 0
                && string.IsNullOrWhiteSpace(metadata.ParquetFilePath)
                && !string.IsNullOrWhiteSpace(current?.ParquetFilePath);
            if (replacedSinceRead || changedSinceRead || alreadyHoldsData)
                throw new DatasetChangedException(metadata.Name);
        }

        private async Task SaveRegistrationAsync(Dataset dataset, bool isNew)
        {
            try
            {
                await _db.SaveChangesAsync();
            }
            catch (Exception ex)
            {
                // Left tracked, the failed change would be sent again by the next save on this context.
                _db.Entry(dataset).State = EntityState.Detached;
                if (ex is DbUpdateConcurrencyException
                    || (isNew && ex is DbUpdateException && await Exists(dataset.Name)))
                    throw new DatasetChangedException(dataset.Name, ex);
                throw;
            }
        }

        /// <summary>
        /// Gives the dataset's creator — and the creator of the report that owns it — an explicit
        /// Owner grant.
        ///
        /// This is what lets permission resolution stop treating <c>CreatedBy</c> as standing
        /// permission. An author needs to reach the dataset they just made, and a group-scoped ACL
        /// cannot express that, so the grant is recorded as a row that deprovisioning can delete
        /// rather than as an identity comparison that nothing can revoke.
        /// </summary>
        private async Task EnsureAuthorGrantsAsync(Dataset dataset)
        {
            var authorIds = new List<int>(2);
            if (dataset.CreatedBy is int creator) authorIds.Add(creator);
            if (dataset.OwningReportId is int reportId)
            {
                var reportAuthor = await _db.Reports
                    .Where(r => r.TenantId == _tenantScope.TenantId && r.Id == reportId)
                    .Select(r => r.CreatedBy)
                    .FirstOrDefaultAsync();
                if (reportAuthor is int author) authorIds.Add(author);
            }

            if (authorIds.Count == 0) return;

            var distinct = authorIds.Distinct().ToList();
            // A grant for a user that no longer exists would violate the foreign key, and an author
            // whose account was deleted has nothing to be granted anyway.
            var live = await _db.Users
                .Where(u => u.TenantId == _tenantScope.TenantId && distinct.Contains(u.Id))
                .Select(u => u.Id)
                .ToListAsync();
            var already = await _db.DatasetUserAcls
                .Where(a => a.DatasetId == dataset.Id && live.Contains(a.UserId))
                .Select(a => a.UserId)
                .ToListAsync();

            var missing = live.Except(already).ToList();
            if (missing.Count == 0) return;

            foreach (var userId in missing)
            {
                _db.DatasetUserAcls.Add(new DatasetUserAcl
                {
                    DatasetId = dataset.Id,
                    UserId = userId,
                    Permission = DatasetPermission.Owner
                });
            }

            await _db.SaveChangesAsync();
        }

        public async Task<DatasetMetadata?> Lookup(string name, string callerPermissions = "")
        {
            // Not tracked: the path and key version must be the stored ones, not an earlier copy.
            var d = await _tenantScope.Query(_db)
                .AsNoTracking()
                .Include(x => x.OwningReport)
                .Include(x => x.Acls)
                .Include(x => x.UserAcls)
                .FirstOrDefaultAsync(x => x.Name == name);

            if (d == null) return null;
            if (!await CanReadAsync(d, CallerContext.Parse(callerPermissions))) return null;

            return MapIfSafe(d);
        }

        public async Task<bool> Exists(string name)
        {
            return await _tenantScope.Query(_db).AnyAsync(x => x.Name == name);
        }

        public async Task<bool> CanEditAsync(string name, string callerPermissions)
        {
            var d = await _tenantScope.Query(_db)
                .Include(x => x.OwningReport)
                .Include(x => x.Acls)
                .Include(x => x.UserAcls)
                .FirstOrDefaultAsync(x => x.Name == name);

            if (d == null) return false;
            return await CanWriteAsync(d, CallerContext.Parse(callerPermissions));
        }

        public async Task<bool> CanRefreshAsync(string name, string callerPermissions)
        {
            var d = await _tenantScope.Query(_db)
                .Include(x => x.OwningReport)
                .Include(x => x.Acls)
                .Include(x => x.UserAcls)
                .FirstOrDefaultAsync(x => x.Name == name);

            if (d == null) return false;
            var caller = CallerContext.Parse(callerPermissions);
            var permission = await _permissions.GetEffectivePermissionAsync(
                d,
                caller.UserId,
                caller.IsAdmin);
            return DatasetPermissionService.CanRefresh(permission);
        }

        public async Task SetStale(string name)
        {
            // One column, so a refresh that finishes at the same moment cannot be undone or refused.
            var marked = await _tenantScope.Query(_db)
                .Where(x => x.Name == name)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.LastRefresh, (DateTime?)null));
            if (marked == 0) return;

            await ReloadTrackedAsync(_db, x => x.Name == name && x.TenantId == _tenantScope.TenantId);
            _log.LogInformation("Dataset marked as stale: {Name}", name);
        }

        public async Task<IEnumerable<DatasetMetadata>> ListAll(string callerPermissions)
        {
            var caller = CallerContext.Parse(callerPermissions);
            var list = await _tenantScope.Query(_db)
                .AsNoTracking()
                .Include(d => d.OwningReport)
                .Include(d => d.Acls)
                .Include(d => d.UserAcls)
                .ToListAsync();

            var permissions = await _permissions.GetEffectivePermissionsAsync(
                list, caller.UserId, caller.IsAdmin);

            return list
                .Where(d => permissions[d.Id] is not null)
                .Select(MapIfSafe)
                .Where(m => m is not null)!;
        }

        public async Task Delete(string name)
        {
            var d = await _tenantScope.Query(_db)
                .FirstOrDefaultAsync(x => x.Name == name);
            if (d != null)
            {
                // A caller that prepared a version check keeps it; otherwise use the current row.
                if (_db.Entry(d).State == EntityState.Unchanged)
                    await _db.Entry(d).ReloadAsync();
                if (_db.Entry(d).State == EntityState.Detached)
                    return;

                var managedPath = ResolveDatasetPathOrNull(await _tenantScope.Query(_db)
                    .Where(x => x.Id == d.Id).Select(x => x.ParquetFilePath).FirstOrDefaultAsync() ?? "");
                _db.Datasets.Remove(d);
                await _db.SaveChangesAsync();
                await DatasetFileVersions.DeleteAllAsync(_db, _tenantScope.DatasetStorageRoot(_config), d.Id, _log);

                if (!string.IsNullOrWhiteSpace(managedPath))
                {
                    try
                    {
                        if (File.Exists(managedPath))
                            File.Delete(managedPath);
                    }
                    catch (Exception ex)
                    {
                        _log.LogWarning(
                            ex,
                            "Dataset '{Name}' was removed from the catalog but its managed file could not be deleted: {Path}",
                            name,
                            managedPath);
                    }
                }

                _log.LogInformation("Dataset deleted: {Name}", name);
            }
        }

        public async Task DeleteUnfinishedAsync(int datasetId, string name)
        {
            var removed = await _tenantScope.Query(_db)
                .Where(x => x.Id == datasetId && x.Name == name && x.ParquetFilePath == "")
                .ExecuteDeleteAsync();
            if (removed == 0) return;

            foreach (var entry in _db.ChangeTracker.Entries<Dataset>().Where(e => e.Entity.Id == datasetId).ToList())
                entry.State = EntityState.Detached;
            await DatasetFileVersions.DeleteAllAsync(_db, _tenantScope.DatasetStorageRoot(_config), datasetId, _log);
            _log.LogInformation("Unfinished dataset removed: {Name}", name);
        }

        /// <summary>Brings tracked copies up to date after a statement that bypassed the change tracker.</summary>
        internal static async Task ReloadTrackedAsync(
            PortalDbContext db, Func<Dataset, bool> matches, CancellationToken ct = default)
        {
            foreach (var entry in db.ChangeTracker.Entries<Dataset>().ToList())
                if (entry.State == EntityState.Unchanged && matches(entry.Entity))
                    await entry.ReloadAsync(ct);
        }

        public async Task RegisterRefreshJobAsync(
            int reportId,
            string orchestratorJobName,
            string refreshInterval)
        {
            if (TryParsePortalRefreshJobName(orchestratorJobName, reportId, out var orchestratorAlias))
            {
                var link = await _db.ReportJobLinks.FirstOrDefaultAsync(j =>
                    j.ReportId == reportId
                    && j.OrchestratorAlias == orchestratorAlias
                    && j.JobName == orchestratorJobName);
                if (link is null)
                {
                    link = new ReportJobLink
                    {
                        ReportId = reportId,
                        OrchestratorAlias = orchestratorAlias,
                        JobName = orchestratorJobName
                    };
                    _db.ReportJobLinks.Add(link);
                }
                else
                {
                    link.UpdatedAt = DateTime.UtcNow;
                }
            }
            else
            {
                throw new InvalidOperationException(
                    "Report refresh jobs must use normalized portal-refresh:<orchestratorAlias>:<reportId> names.");
            }

            await _db.SaveChangesAsync();
        }

        private static bool TryParsePortalRefreshJobName(
            string jobName,
            int reportId,
            out string orchestratorAlias)
        {
            orchestratorAlias = "";
            const string prefix = "portal-refresh:";
            if (!jobName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return false;

            var remainder = jobName[prefix.Length..];
            var separator = remainder.LastIndexOf(':');
            if (separator <= 0 || separator == remainder.Length - 1)
                return false;
            if (!int.TryParse(remainder[(separator + 1)..], out var parsedReportId) || parsedReportId != reportId)
                return false;

            orchestratorAlias = remainder[..separator];
            return !string.IsNullOrWhiteSpace(orchestratorAlias);
        }

        public async Task<DatasetPublishTarget?> AuthorizePublishAsync(
            string targetFolderPath,
            string callerPermissions)
        {
            if (string.IsNullOrWhiteSpace(targetFolderPath))
                return null;

            var folder = await _db.Folders
                .FirstOrDefaultAsync(f => f.Path == targetFolderPath);
            if (folder == null)
                return null;

            var caller = CallerContext.Parse(callerPermissions);
            if (!caller.IsAdmin)
            {
                if (caller.UserId is null)
                    return null;

                var groupIds = await _permissions.GetUserGroupIdsAsync(caller.UserId.Value);
                var permission = await _db.FolderAcls
                    .Where(a => a.FolderId == folder.Id && groupIds.Contains(a.GroupId))
                    .Select(a => (FolderPermission?)a.Permission)
                    .MaxAsync();
                if (!permission.AtLeast(FolderPermission.Manage))
                    return null;
            }

            return new DatasetPublishTarget(
                folder.Id,
                folder.Path,
                caller.UserId ?? folder.OwnerId);
        }

        public async Task AuditPublishAsync(
            int? userId,
            string datasetName,
            string targetFolderPath,
            bool succeeded,
            string? failureReason = null)
        {
            _db.AuditLogs.Add(new AuditLog
            {
                TenantId = _tenantScope.TenantId,
                UserId = userId,
                Action = succeeded ? "PUBLISH_DATASET" : "PUBLISH_DATASET_FAILED",
                ResourceType = "Dataset",
                ResourceId = datasetName,
                Detail = succeeded
                    ? $"Published to {targetFolderPath}"
                    : $"Target {targetFolderPath}: {failureReason ?? "publish failed"}",
                Timestamp = DateTime.UtcNow
            });
            await _db.SaveChangesAsync();
        }

        public string BuildDatasetFilePath(int datasetId, string name)
        {
            // Suffix with the stable Id so moving/renaming a dataset never rewrites its file.
            var rootPath = _tenantScope.DatasetStorageRoot(_config);
            Directory.CreateDirectory(rootPath);
            return Path.Combine(rootPath, $"{DatasetFileVersions.SafeName(name)}_{datasetId}.parquet");
        }

        public string NewDatasetFilePath(int datasetId, string name)
        {
            var rootPath = _tenantScope.DatasetStorageRoot(_config);
            Directory.CreateDirectory(rootPath);
            return DatasetFileVersions.NewPath(rootPath, name, datasetId);
        }

        private string ResolveDatasetPathOrThrow(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return string.Empty;

            if (!_tenantScope.TryResolveDatasetPath(_config, path, out var resolved))
                throw new InvalidOperationException(
                    "Dataset file path must be within the server-derived tenant DatasetRootPath.");

            return resolved;
        }

        private DatasetMetadata? MapIfSafe(Dataset d)
        {
            var resolved = ResolveDatasetPathOrNull(d.ParquetFilePath);
            if (resolved is null)
            {
                _log.LogWarning(
                    "Ignoring dataset '{FolderPath}/{Name}' because its file path is outside DatasetRootPath.",
                    d.FolderPath, d.Name);
                return null;
            }

            return Map(d, resolved);
        }

        private string? ResolveDatasetPathOrNull(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return string.Empty;

            return _tenantScope.TryResolveDatasetPath(_config, path, out var resolved)
                ? resolved
                : null;
        }

        private async Task<bool> CanReadAsync(Dataset dataset, CallerContext caller)
        {
            return await _permissions.GetEffectivePermissionAsync(
                dataset,
                caller.UserId,
                caller.IsAdmin) is not null;
        }

        private async Task<bool> CanWriteAsync(Dataset dataset, CallerContext caller)
        {
            var permission = await _permissions.GetEffectivePermissionAsync(
                dataset,
                caller.UserId,
                caller.IsAdmin);
            return DatasetPermissionService.CanEdit(permission);
        }

        private sealed record CallerContext(bool IsAdmin, int? UserId)
        {
            public static CallerContext Parse(string? value)
            {
                if (string.IsNullOrWhiteSpace(value))
                    return new CallerContext(false, null);

                var trimmed = value.Trim();
                if (trimmed.Equals("Admin", StringComparison.OrdinalIgnoreCase)
                    || trimmed.Equals("IsAdmin=true", StringComparison.OrdinalIgnoreCase))
                    return new CallerContext(true, null);

                var isAdmin = false;
                int? parsedUserId = null;
                foreach (var part in trimmed.Split(new[] { ';', ',', '|' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (part.Equals("Admin", StringComparison.OrdinalIgnoreCase)
                        || part.Equals("IsAdmin=true", StringComparison.OrdinalIgnoreCase))
                    {
                        isAdmin = true;
                        continue;
                    }

                    var split = part.Split(new[] { '=', ':' }, 2, StringSplitOptions.TrimEntries);
                    if (split.Length == 2
                        && split[0].Equals("UserId", StringComparison.OrdinalIgnoreCase)
                        && int.TryParse(split[1], out var userId))
                    {
                        parsedUserId = userId;
                    }
                }

                return new CallerContext(isAdmin, parsedUserId);
            }
        }

        private DatasetMetadata Map(Dataset d, string parquetFilePath)
        {
            return new DatasetMetadata
            {
                Id = d.Id,
                Name = d.Name,
                FolderPath = d.FolderPath,
                FolderId = d.FolderId,
                CreatedBy = d.CreatedBy,
                ParquetFilePath = parquetFilePath,
                AtRestKeyVersion = d.AtRestKeyVersion
                    ?? (_config.KeyManagement.Enabled ? null : _config.Dataset.AtRestKeyVersion),
                OwningReportId = d.OwningReportId,
                SourceQuery = d.SourceQuery,
                AccessLevel = d.AccessLevel,
                EncryptionMode = d.EncryptionMode,
                LastRefresh = d.LastRefresh,
                Ttl = d.Ttl,
                RefreshInterval = d.RefreshInterval,
                RowCount = d.RowCount,
                ColumnSchema = d.ColumnSchema,
                CreatedAt = d.CreatedAt,
                UpdatedAt = d.UpdatedAt,
                Version = d.Version
            };
        }

    }
}
