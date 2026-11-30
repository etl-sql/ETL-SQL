using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core.Multitenancy;
using ETL_SQL.Core.Portability;
using ETL_SQL.Orchestrator.Storage;
using Microsoft.Data.Sqlite;

namespace ETL_SQL.App
{
    /// <summary>What restore did with one captured surface.</summary>
    internal enum SharedTenantSurfaceOutcome
    {
        /// <summary>The archive's rows or files were written into the tenant's empty partition.</summary>
        Restored,

        /// <summary>The target host's own rows were kept and the archive's were not applied.</summary>
        KeptTarget,
    }

    internal sealed record SharedTenantSurfaceRestore(
        string SurfaceId,
        SurfaceHost Host,
        string PhysicalName,
        SharedTenantSurfaceOutcome Outcome,
        long Items);

    internal sealed record SharedTenantRestoreResult(
        string BackupId,
        string TenantId,
        bool DryRun,
        IReadOnlyList<SharedTenantSurfaceRestore> Surfaces);

    /// <summary>
    /// Restores one SA10a tenant backup into the same tenant's empty partition on a Shared store
    /// (SA10b). The tenant must already be provisioned there, and its users must exist: users are not
    /// backed up. Every captured row keeps its primary key, so a key already used in the target
    /// refuses the restore.
    ///
    /// <para><b>Nothing partial.</b> The halves are verified and decrypted first. Then both stores are
    /// written inside one immediate transaction each, so no scheduler can claim a job meanwhile, and
    /// every check runs before either commits: the partition was empty, every row landed in the
    /// tenant's partition, every foreign key resolves, and none resolves to another tenant's row.
    /// Artifact files are staged beside their root and moved into place only after those checks.</para>
    ///
    /// <para><b>Restored work is inert.</b> Jobs arrive disabled, unleased and idle with an advanced
    /// fence token; Portal executions that were pending or running are cancelled; service-account
    /// security stamps are rotated so no token issued before the backup is accepted.</para>
    /// </summary>
    internal static class SharedTenantRestoreService
    {
        /// <summary>
        /// Surfaces the target host assigns when it provisions the tenant (SA06 §4: identity and
        /// scoped resources belong to the target). The target's rows are kept; the archive's are not
        /// applied, and these surfaces do not count against the empty-partition check.
        /// </summary>
        private static readonly HashSet<(SurfaceHost, string)> TargetOwned =
        [
            (SurfaceHost.Portal, "shared_tenant_resources"),
            (SurfaceHost.Portal, "shared_identity_authorities"),
        ];

        internal static async Task<SharedTenantRestoreResult> RestoreAsync(
            string dataArchive,
            string keysArchive,
            string targetTenant,
            SharedTenantBackupSources target,
            bool dryRun = false,
            ILogger? logger = null,
            CancellationToken cancellationToken = default)
        {
            logger ??= NullLogger.Instance;
            var tenant = TenantId.FromTrustedSource(targetTenant).Value;

            // Halves first: a tampered or mismatched pair is refused before the target is opened.
            var contents = await SharedTenantBackupService.ReadAsync(dataArchive, keysArchive, cancellationToken);
            if (!string.Equals(contents.TenantId, tenant, StringComparison.Ordinal))
                throw new InvalidDataException(
                    "Restore refused: this backup is of a different tenant. A tenant backup restores only into that same tenant's partition.");
            var surfaces = SharedTenantBackupService.CapturedSurfaces.ToList();
            var expected = surfaces.Select(s => s.SurfaceId).ToHashSet(StringComparer.Ordinal);
            if (!expected.SetEquals(contents.Surfaces.Keys))
                throw new InvalidDataException(
                    "Restore refused: the backup's surfaces differ from this release's backup inventory; restore it with the release that made it.");

            if (!File.Exists(target.PortalDatabase))
                throw new FileNotFoundException("The Shared Portal database was not found.", target.PortalDatabase);
            if (!File.Exists(target.OrchestratorDatabase))
                throw new FileNotFoundException("The Shared Orchestrator database was not found.", target.OrchestratorDatabase);

            await using var portal = await OpenWritableAsync(target.PortalDatabase, cancellationToken);
            await using var orchestrator = await OpenWritableAsync(target.OrchestratorDatabase, cancellationToken);
            // Immediate transactions take each store's write lock now: nothing else commits to
            // either store, including a scheduler claim on the tenant's jobs, until restore ends.
            await using var portalWrite = (SqliteTransaction)await portal.BeginTransactionAsync(cancellationToken);
            await using var orchestratorWrite = (SqliteTransaction)await orchestrator.BeginTransactionAsync(cancellationToken);
            await Pragma(portal, portalWrite, "PRAGMA defer_foreign_keys = ON;", cancellationToken);
            await Pragma(orchestrator, orchestratorWrite, "PRAGMA defer_foreign_keys = ON;", cancellationToken);

            var stores = new Dictionary<SurfaceHost, (SqliteConnection Connection, SqliteTransaction Transaction)>
            {
                [SurfaceHost.Portal] = (portal, portalWrite),
                [SurfaceHost.Orchestrator] = (orchestrator, orchestratorWrite),
            };

            await RequireSameCatalogAsync(contents, portal, portalWrite, cancellationToken);
            await FenceProvisionedTenantAsync(orchestrator, orchestratorWrite, tenant, cancellationToken);
            await RequireEmptyPartitionAsync(surfaces, stores, target, tenant, cancellationToken);

            var outcomes = new List<SharedTenantSurfaceRestore>();
            var now = DateTime.UtcNow;
            foreach (var surface in surfaces.Where(s => s.Host != SurfaceHost.Artifact))
            {
                var (connection, transaction) = stores[surface.Host];
                if (TargetOwned.Contains((surface.Host, surface.PhysicalName)))
                {
                    outcomes.Add(new(surface.SurfaceId, surface.Host, surface.PhysicalName, SharedTenantSurfaceOutcome.KeptTarget, 0));
                    continue;
                }
                var rows = ParseRows(contents.Surfaces[surface.SurfaceId], surface);
                if (rows.Count > 0 && surface.Host == SurfaceHost.Orchestrator && SharedTenantBackupService.IsCreatedOnFirstWrite(surface)
                    && !await SharedTenantBackupService.TableExistsAsync(connection, transaction, surface.PhysicalName, cancellationToken))
                    await RelationalTenantMeteringLedger.EnsureSchemaAsync(connection, transaction,
                        new SqliteOrchestratorDialect(connection.ConnectionString), cancellationToken);

                foreach (var row in rows)
                    Rebind(surface, row, now);
                await InsertRowsAsync(connection, transaction, surface, rows, cancellationToken);
                outcomes.Add(new(surface.SurfaceId, surface.Host, surface.PhysicalName, SharedTenantSurfaceOutcome.Restored, rows.Count));
            }

            foreach (var outcome in outcomes.Where(o => o.Outcome == SharedTenantSurfaceOutcome.Restored))
            {
                var surface = surfaces.Single(s => s.SurfaceId == outcome.SurfaceId);
                var (connection, transaction) = stores[surface.Host];
                await RequireRowsInPartitionAsync(connection, transaction, surface, tenant, outcome.Items, cancellationToken);
                await RequireReferencesResolveAsync(connection, transaction, surface, tenant, cancellationToken);
            }

            var staged = new List<(string Stage, string Area)>();
            var placed = new List<string>();
            try
            {
                foreach (var surface in surfaces.Where(s => s.Host == SurfaceHost.Artifact))
                {
                    var root = Path.GetFullPath(SharedTenantBackupService.ArtifactRoot(target, surface));
                    var files = await StageArtifactAreaAsync(contents.Surfaces[surface.SurfaceId], root, contents.BackupId, staged, tenant, cancellationToken);
                    outcomes.Add(new(surface.SurfaceId, surface.Host, surface.PhysicalName, SharedTenantSurfaceOutcome.Restored, files));
                }

                if (dryRun)
                {
                    await orchestratorWrite.RollbackAsync(cancellationToken);
                    await portalWrite.RollbackAsync(cancellationToken);
                    return new SharedTenantRestoreResult(contents.BackupId, tenant, DryRun: true, Order(outcomes, surfaces));
                }

                foreach (var (stage, area) in staged)
                {
                    if (Directory.Exists(area))
                        Directory.Delete(area); // checked empty above; a non-empty one throws here
                    Directory.Move(stage, area);
                    placed.Add(area);
                }
                // Orchestrator first: if the Portal commit then failed, what is left is disabled jobs
                // with no Portal rows pointing at them, never Portal rows pointing at missing jobs.
                await orchestratorWrite.CommitAsync(cancellationToken);
                await portalWrite.CommitAsync(cancellationToken);
                placed.Clear();
                return new SharedTenantRestoreResult(contents.BackupId, tenant, DryRun: false, Order(outcomes, surfaces));
            }
            finally
            {
                foreach (var area in placed)
                    TryDeleteDirectory(area, logger);
                foreach (var (stage, _) in staged)
                    TryDeleteDirectory(Path.GetDirectoryName(stage)!, logger);
            }
        }

        private static List<SharedTenantSurfaceRestore> Order(
            List<SharedTenantSurfaceRestore> outcomes, List<SharedBackupSurface> surfaces) =>
            [.. surfaces.Select(s => outcomes.Single(o => o.SurfaceId == s.SurfaceId))];

        private static async Task<SqliteConnection> OpenWritableAsync(string path, CancellationToken cancellationToken)
        {
            var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = false,
                ForeignKeys = true,
            }.ToString());
            await connection.OpenAsync(cancellationToken);
            return connection;
        }

        private static async Task Pragma(SqliteConnection connection, SqliteTransaction transaction, string sql, CancellationToken cancellationToken)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        /// <summary>Rows keep their columns by name, so the target must be the release that made the backup.</summary>
        private static async Task RequireSameCatalogAsync(
            SharedTenantBackupContents contents, SqliteConnection portal, SqliteTransaction transaction, CancellationToken cancellationToken)
        {
            var archived = (string?)contents.Manifest["catalogMigration"];
            var current = await SharedTenantBackupService.LastMigrationAsync(portal, transaction, cancellationToken);
            if (!string.Equals(archived, current, StringComparison.Ordinal))
                throw new InvalidDataException(
                    $"Restore refused: the backup was taken at Portal schema '{archived ?? "none"}' and the target is at '{current ?? "none"}'. "
                    + "Restore into a store at the same release, then upgrade it.");
        }

        /// <summary>
        /// The tenant must be provisioned and active on this Shared store, with no lifecycle operation
        /// in flight. Restore advances its fence epoch, so a scheduler holding an earlier epoch for the
        /// tenant cannot act on what is restored.
        /// </summary>
        private static async Task FenceProvisionedTenantAsync(
            SqliteConnection orchestrator, SqliteTransaction transaction, string tenant, CancellationToken cancellationToken)
        {
            if (!await SharedTenantBackupService.TableExistsAsync(orchestrator, transaction, "shared_tenant_control_planes", cancellationToken))
                throw new InvalidDataException("Restore refused: the target Orchestrator store is not a Shared store.");
            await using var command = orchestrator.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = @"
                UPDATE shared_tenant_control_planes
                   SET fence_epoch = fence_epoch + 1, version = version + 1, updated_at_utc = $now
                 WHERE tenant_id = $tenant AND state = 'Active';";
            command.Parameters.AddWithValue("$tenant", tenant);
            command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
                throw new InvalidDataException(
                    "Restore refused: the tenant is not provisioned and active on this Shared store, or a lifecycle operation holds it. "
                    + "Provision the tenant first.");
        }

        private static async Task RequireEmptyPartitionAsync(
            List<SharedBackupSurface> surfaces,
            Dictionary<SurfaceHost, (SqliteConnection Connection, SqliteTransaction Transaction)> stores,
            SharedTenantBackupSources target,
            string tenant,
            CancellationToken cancellationToken)
        {
            var occupied = new List<string>();
            foreach (var surface in surfaces)
            {
                if (TargetOwned.Contains((surface.Host, surface.PhysicalName)))
                    continue;
                if (surface.Host == SurfaceHost.Artifact)
                {
                    var area = Path.Combine(Path.GetFullPath(SharedTenantBackupService.ArtifactRoot(target, surface)), tenant);
                    if (Directory.Exists(area) && Directory.EnumerateFileSystemEntries(area).Any())
                        occupied.Add(surface.SurfaceId);
                    continue;
                }

                var (connection, transaction) = stores[surface.Host];
                if (!await SharedTenantBackupService.TableExistsAsync(connection, transaction, surface.PhysicalName, cancellationToken))
                {
                    if (SharedTenantBackupService.IsCreatedOnFirstWrite(surface))
                        continue;
                    throw new InvalidDataException(
                        $"Restore refused: the target {surface.Host} store has no {surface.PhysicalName} table; it is not at this release.");
                }
                if (await CountInPartitionAsync(connection, transaction, surface, tenant, cancellationToken) > 0)
                    occupied.Add(surface.SurfaceId);
            }
            if (occupied.Count > 0)
                throw new InvalidDataException(
                    $"Restore refused: the tenant's partition is not empty ({string.Join(", ", occupied)}). "
                    + "Restore only into a freshly provisioned tenant.");
        }

        private static async Task<long> CountInPartitionAsync(
            SqliteConnection connection, SqliteTransaction transaction, SharedBackupSurface surface, string tenant, CancellationToken cancellationToken)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = $"SELECT COUNT(*) FROM [{surface.PhysicalName}] WHERE {SharedTenantBackupService.TenantPredicate(surface)};";
            command.Parameters.AddWithValue("$tenant", tenant);
            return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
        }

        private static List<JsonObject> ParseRows(byte[] plaintext, SharedBackupSurface surface)
        {
            var rows = new List<JsonObject>();
            foreach (var line in Encoding.UTF8.GetString(plaintext).Split('\n', StringSplitOptions.RemoveEmptyEntries))
                rows.Add(JsonNode.Parse(line)?.AsObject()
                    ?? throw new InvalidDataException($"Surface {surface.SurfaceId} holds an unreadable row."));
            return rows;
        }

        /// <summary>
        /// Resets the host-owned state a captured row carries, so nothing restored can act before
        /// an administrator enables it on the target.
        /// </summary>
        private static void Rebind(SharedBackupSurface surface, JsonObject row, DateTime now)
        {
            switch (surface.Host, surface.PhysicalName)
            {
                case (SurfaceHost.Orchestrator, "jobs"):
                    row["is_enabled"] = 0L;
                    row["lease_owner"] = null;
                    row["lease_expires_at"] = null;
                    row["run_state"] = "Idle";
                    row["lease_fence_token"] = (row["lease_fence_token"]?.GetValue<long>() ?? 0L) + 1L;
                    break;
                case (SurfaceHost.Portal, "portal_execution_jobs")
                    when (string?)row["status"] is "Pending" or "Running":
                    row["status"] = "Cancelled";
                    row["completed_at"] = now.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture);
                    row["error"] = "Cancelled by tenant restore.";
                    break;
                case (SurfaceHost.Portal, "service_accounts"):
                    row["security_stamp"] = Guid.NewGuid().ToString("N");
                    break;
            }
        }

        private static async Task InsertRowsAsync(
            SqliteConnection connection, SqliteTransaction transaction, SharedBackupSurface surface,
            List<JsonObject> rows, CancellationToken cancellationToken)
        {
            if (rows.Count == 0)
                return;
            var columns = await ColumnsAsync(connection, transaction, surface.PhysicalName, cancellationToken);
            foreach (var row in rows)
            {
                var unknown = row.Select(p => p.Key).FirstOrDefault(name => !columns.Contains(name));
                if (unknown is not null)
                    throw new InvalidDataException(
                        $"Restore refused: the backup's {surface.PhysicalName} has a column '{unknown}' the target does not; restore into the release that made it.");

                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                var names = row.Select(p => p.Key).ToList();
                command.CommandText = $"INSERT INTO [{surface.PhysicalName}] ({string.Join(", ", names.Select(n => $"[{n}]"))}) "
                                      + $"VALUES ({string.Join(", ", names.Select((_, i) => $"$p{i}"))});";
                for (var i = 0; i < names.Count; i++)
                    command.Parameters.AddWithValue($"$p{i}", ToDbValue(row[names[i]]));
                try
                {
                    await command.ExecuteNonQueryAsync(cancellationToken);
                }
                catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
                {
                    throw new InvalidDataException(
                        $"Restore refused: a {surface.PhysicalName} row collides with a row already in the target ({ex.Message.TrimEnd('.')}). "
                        + "Restore keeps every row's key, so it needs a store where those keys are unused. Nothing was written.", ex);
                }
            }
        }

        private static async Task<HashSet<string>> ColumnsAsync(
            SqliteConnection connection, SqliteTransaction transaction, string table, CancellationToken cancellationToken)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = $"SELECT name FROM pragma_table_info('{table.Replace("'", "''")}');";
            var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                columns.Add(reader.GetString(0));
            return columns;
        }

        private static object ToDbValue(JsonNode? node) => node switch
        {
            null => DBNull.Value,
            JsonObject binary when binary["base64"] is JsonValue encoded => Convert.FromBase64String(encoded.GetValue<string>()),
            JsonValue value when value.GetValueKind() == JsonValueKind.String => value.GetValue<string>(),
            JsonValue value when value.GetValueKind() == JsonValueKind.Number =>
                value.TryGetValue<long>(out var integer) ? integer : value.GetValue<double>(),
            _ => throw new InvalidDataException($"The backup holds a value restore cannot write: {node.ToJsonString()}"),
        };

        /// <summary>
        /// The partition was empty, so after the inserts it must hold exactly the restored rows. A
        /// row that names another tenant, or hangs off another tenant's parent, falls outside it.
        /// </summary>
        private static async Task RequireRowsInPartitionAsync(
            SqliteConnection connection, SqliteTransaction transaction, SharedBackupSurface surface, string tenant,
            long restored, CancellationToken cancellationToken)
        {
            if (restored == 0)
                return;
            var inPartition = await CountInPartitionAsync(connection, transaction, surface, tenant, cancellationToken);
            if (inPartition != restored)
                throw new InvalidDataException(
                    $"Restore refused: {restored - inPartition} restored {surface.PhysicalName} row(s) fall outside the tenant's partition. Nothing was written.");
        }

        /// <summary>
        /// Every foreign key of a restored row must resolve, and never to another tenant's row. Users
        /// are not backed up, so a missing user is named for the operator to create first.
        /// </summary>
        private static async Task RequireReferencesResolveAsync(
            SqliteConnection connection, SqliteTransaction transaction, SharedBackupSurface surface, string tenant,
            CancellationToken cancellationToken)
        {
            var predicate = SharedTenantBackupService.TenantPredicate(surface);
            foreach (var key in await ForeignKeysAsync(connection, transaction, surface.PhysicalName, cancellationToken))
            {
                var parentColumns = key.To.All(c => c is not null)
                    ? key.To.Select(c => c!).ToList()
                    : await PrimaryKeyAsync(connection, transaction, key.Parent, cancellationToken);
                var parentHasTenant = (await ColumnsAsync(connection, transaction, key.Parent, cancellationToken)).Contains("tenant_id");
                var notNull = string.Join(" AND ", key.From.Select(c => $"c.[{c}] IS NOT NULL"));
                var join = string.Join(" AND ", key.From.Select((c, i) => $"p.[{parentColumns[i]}] = c.[{c}]"));

                await using var missing = connection.CreateCommand();
                missing.Transaction = transaction;
                missing.CommandText = $@"
                    SELECT DISTINCT {string.Join(" || ',' || ", key.From.Select(c => $"c.[{c}]"))},
                           EXISTS (SELECT 1 FROM [{key.Parent}] AS p WHERE {join}) AS present
                      FROM [{surface.PhysicalName}] AS c
                     WHERE ({predicate}) AND {notNull}
                       AND NOT EXISTS (SELECT 1 FROM [{key.Parent}] AS p WHERE {join}{(parentHasTenant ? " AND p.[tenant_id] = $tenant" : "")})
                     LIMIT 20;";
                missing.Parameters.AddWithValue("$tenant", tenant);
                var absent = new List<string>();
                var foreign = 0;
                await using (var reader = await missing.ExecuteReaderAsync(cancellationToken))
                {
                    while (await reader.ReadAsync(cancellationToken))
                    {
                        if (reader.GetInt64(1) == 0)
                            absent.Add(Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture) ?? "");
                        else
                            foreign++;
                    }
                }
                // Never name another tenant's row: say only that one was referenced.
                if (foreign > 0)
                    throw new InvalidDataException(
                        $"Restore refused: restored {surface.PhysicalName} rows refer to {key.Parent} rows of another tenant. Nothing was written.");
                if (absent.Count > 0)
                    throw new InvalidDataException(key.Parent == "asp_net_users"
                        ? $"Restore refused: restored {surface.PhysicalName} rows refer to users missing from the target (user id {string.Join(", ", absent)}). "
                          + "Users are not backed up; create them in the tenant with the same ids first. Nothing was written."
                        : $"Restore refused: restored {surface.PhysicalName} rows refer to {key.Parent} rows missing from the target ({string.Join(", ", absent)}). Nothing was written.");
            }
        }

        private sealed record ForeignKey(string Parent, List<string> From, List<string?> To);

        private static async Task<List<ForeignKey>> ForeignKeysAsync(
            SqliteConnection connection, SqliteTransaction transaction, string table, CancellationToken cancellationToken)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = $"SELECT id, \"table\", \"from\", \"to\" FROM pragma_foreign_key_list('{table.Replace("'", "''")}') ORDER BY id, seq;";
            var keys = new Dictionary<long, ForeignKey>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var id = reader.GetInt64(0);
                if (!keys.TryGetValue(id, out var key))
                    keys[id] = key = new ForeignKey(reader.GetString(1), [], []);
                key.From.Add(reader.GetString(2));
                key.To.Add(reader.IsDBNull(3) ? null : reader.GetString(3));
            }
            return [.. keys.Values];
        }

        private static async Task<List<string>> PrimaryKeyAsync(
            SqliteConnection connection, SqliteTransaction transaction, string table, CancellationToken cancellationToken)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = $"SELECT name FROM pragma_table_info('{table.Replace("'", "''")}') WHERE pk > 0 ORDER BY pk;";
            var columns = new List<string>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                columns.Add(reader.GetString(0));
            return columns;
        }

        /// <summary>
        /// Extracts one artifact area into a staging directory beside its root (the same volume, so
        /// the final move is a rename). Entries that would land outside the area are refused.
        /// </summary>
        private static async Task<long> StageArtifactAreaAsync(
            byte[] zipBytes, string root, string backupId, List<(string Stage, string Area)> staged, string tenant,
            CancellationToken cancellationToken)
        {
            using var zip = new ZipArchive(new MemoryStream(zipBytes), ZipArchiveMode.Read);
            if (zip.Entries.Count == 0)
                return 0;

            var stageRoot = Path.Combine(root, $".etl-sql-restore-{backupId}");
            var stage = Path.Combine(stageRoot, tenant);
            Directory.CreateDirectory(stage);
            BackupRestoreService.RestrictToOwner(stageRoot, isDirectory: true);
            staged.Add((stage, Path.Combine(root, tenant)));
            var stagePrefix = Path.GetFullPath(stage) + Path.DirectorySeparatorChar;
            long files = 0;
            foreach (var entry in zip.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var destination = Path.GetFullPath(Path.Combine(stage, entry.FullName));
                if (!destination.StartsWith(stagePrefix, StringComparison.Ordinal) || string.IsNullOrEmpty(entry.Name))
                    throw new InvalidDataException($"Restore refused: the backup holds a file path outside the tenant's area ({entry.FullName}).");
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                await using var source = entry.Open();
                await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write);
                await source.CopyToAsync(output, cancellationToken);
                files++;
            }
            return files;
        }

        private static void TryDeleteDirectory(string path, ILogger logger)
        {
            try
            {
                if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.Warning($"A tenant restore directory was not removed and may hold tenant files; delete it: {path} ({ex.Message})");
            }
        }
    }
}
