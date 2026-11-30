using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core.Multitenancy;
using ETL_SQL.Core.Portability;
using Microsoft.Data.Sqlite;

namespace ETL_SQL.App
{
    /// <summary>What a Shared tenant backup captures from: the two stores and the four artifact roots.</summary>
    internal sealed record SharedTenantBackupSources(
        string PortalDatabase,
        string OrchestratorDatabase,
        string ScriptRoot,
        string DatasetRoot,
        string SnapshotRoot,
        string MapRoot)
    {
        /// <summary>The configured stores and roots, resolved the way <c>admin backup</c> resolves them.</summary>
        internal static SharedTenantBackupSources FromConfiguration(Microsoft.Extensions.Configuration.IConfiguration config, string baseDir) =>
            new(
                BackupRestoreService.Resolve(config["Portal:DatabasePath"] ?? "./portal.db", baseDir),
                BackupRestoreService.Resolve(
                    config["Portal:Orchestrator:DatabasePath"]
                    ?? config["Orchestrator:DatabasePath"]
                    ?? config["Orchestrator:HistoryDbPath"]
                    ?? "./etlsql.db", baseDir),
                BackupRestoreService.Resolve(config["Portal:ScriptRootPath"] ?? "./Reports", baseDir),
                BackupRestoreService.Resolve(config["Portal:DatasetRootPath"] ?? "./data/datasets", baseDir),
                BackupRestoreService.Resolve(config["Portal:SnapshotDirectory"] ?? "./Snapshots", baseDir),
                BackupRestoreService.Resolve(config["Portal:MapRootPath"] ?? "./data/maps", baseDir));
    }

    /// <summary>One captured inventory surface: what the restore must account for.</summary>
    internal sealed record SharedTenantSurfaceCapture(
        string SurfaceId,
        SurfaceHost Host,
        string PhysicalName,
        SurfaceBackupDisposition Disposition,
        long Items);

    internal sealed record SharedTenantBackupResult(
        string BackupId,
        string DataArchive,
        string KeysArchive,
        IReadOnlyList<SharedTenantSurfaceCapture> Surfaces);

    /// <summary>A verified, decrypted backup: each surface's plaintext, keyed by surface id.</summary>
    internal sealed record SharedTenantBackupContents(
        string BackupId,
        string TenantId,
        JsonObject Manifest,
        IReadOnlyDictionary<string, byte[]> Surfaces);

    /// <summary>
    /// Captures one Shared tenant's state into a split-custody pair (SA10a). Unlike a Managed Dedicated
    /// backup, which copies whole databases and the host's key ring, a Shared store holds other
    /// tenants and host-owned keys, so this capture reads only the inventory's backed-up surfaces,
    /// partitioned by their authoritative tenant column or root, and never captures a host key.
    ///
    /// <para><b>Format.</b> The data archive holds a plaintext manifest (surface ids, item counts and
    /// ciphertext hashes) and one encrypted blob per surface: database surfaces as JSON lines, one
    /// row per line; artifact surfaces as a zip of the tenant's area. Each blob is AES-256-GCM in
    /// 1 MiB frames under a key derived from a fresh per-backup key. That key, the plaintext hashes
    /// and the data manifest's hash are in the keys archive only, so neither half is useful alone
    /// and a mismatched or altered half is detected before anything is decrypted.</para>
    /// </summary>
    internal static class SharedTenantBackupService
    {
        internal const string Format = "etl-sql-shared-tenant-backup/1";
        internal const string DataManifestName = "shared-tenant-manifest.json";
        internal const string KeyFileName = "shared-tenant-key.json";
        private const int FrameBytes = 1 << 20;
        private static readonly byte[] BlobMagic = "ETLSTB01"u8.ToArray();
        private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

        /// <summary>
        /// A join-partitioned surface's tenant predicate: the surface's rows belong to the tenant
        /// whose parent rows own them. An inventory join surface missing here fails the capture, so
        /// a new one cannot be backed up without deciding its parent.
        /// </summary>
        private const string TenantReports = "report_id IN (SELECT id FROM reports WHERE tenant_id = $tenant)";

        private static readonly Dictionary<(SurfaceHost, string), string> JoinPredicates = new()
        {
            [(SurfaceHost.Portal, "folder_acls")] = "folder_id IN (SELECT id FROM folders WHERE tenant_id = $tenant)",
            [(SurfaceHost.Portal, "report_acls")] = "report_id IN (SELECT id FROM reports WHERE tenant_id = $tenant)",
            [(SurfaceHost.Portal, "dataset_acls")] = "dataset_id IN (SELECT id FROM datasets WHERE tenant_id = $tenant)",
            [(SurfaceHost.Portal, "dataset_user_acls")] = "dataset_id IN (SELECT id FROM datasets WHERE tenant_id = $tenant)",
            [(SurfaceHost.Portal, "studio_private_draft_revisions")] =
                "draft_id IN (SELECT id FROM studio_private_drafts WHERE tenant_id = $tenant)",
            [(SurfaceHost.Portal, "shared_connection_acls")] =
                "shared_connection_id IN (SELECT id FROM portal_shared_connections WHERE tenant_id = $tenant)",
            [(SurfaceHost.Portal, "alert_notifications")] = "alert_id IN (SELECT id FROM report_alerts WHERE tenant_id = $tenant)",
            [(SurfaceHost.Portal, "group_studio_capabilities")] = "group_id IN (SELECT id FROM groups WHERE tenant_id = $tenant)",
            [(SurfaceHost.Portal, "report_favorites")] = TenantReports,
            [(SurfaceHost.Portal, "report_job_links")] = TenantReports,
            [(SurfaceHost.Portal, "report_script_drafts")] = TenantReports,
            [(SurfaceHost.Portal, "report_snapshots")] = TenantReports,
            [(SurfaceHost.Portal, "saved_report_views")] = TenantReports,
            [(SurfaceHost.Portal, "subscriptions")] = TenantReports,
            [(SurfaceHost.Portal, "report_script_draft_decisions")] =
                "draft_id IN (SELECT id FROM report_script_drafts WHERE " + TenantReports + ")",
            [(SurfaceHost.Portal, "subscription_deliveries")] =
                "subscription_id IN (SELECT id FROM subscriptions WHERE " + TenantReports + ")",
            [(SurfaceHost.Orchestrator, "job_schedules")] = "job_id IN (SELECT id FROM jobs WHERE tenant_id = $tenant)",
            [(SurfaceHost.Orchestrator, "job_notifications")] = "job_id IN (SELECT id FROM jobs WHERE tenant_id = $tenant)",
            [(SurfaceHost.Orchestrator, "orchestrator_object_acls")] =
                "(object_kind = 'Job' AND object_id IN (SELECT id FROM jobs WHERE tenant_id = $tenant))"
                + " OR (object_kind = 'Schedule' AND object_id IN (SELECT id FROM schedules WHERE tenant_id = $tenant))"
                + " OR (object_kind = 'Notification' AND object_id IN (SELECT id FROM notifications WHERE tenant_id = $tenant))",
        };

        /// <summary>
        /// Tables whose store creates them on first write rather than at start-up
        /// (<c>RelationalTenantMeteringLedger</c>), so a store that has never written one simply has
        /// no rows. Any other missing table means a store older than this release, which is refused.
        /// </summary>
        private static readonly HashSet<(SurfaceHost, string)> CreatedOnFirstWrite =
        [
            (SurfaceHost.Orchestrator, "tenant_metering_ledger"),
        ];

        /// <summary>The surfaces a Shared tenant backup captures, in inventory order.</summary>
        internal static IEnumerable<SharedBackupSurface> CapturedSurfaces =>
            SharedBackupSurfaceInventory.Surfaces.Where(s => s.BackupDisposition != SurfaceBackupDisposition.Excluded);

        internal static async Task<SharedTenantBackupResult> CaptureAsync(
            string tenantId,
            SharedTenantBackupSources sources,
            string outputDirectory,
            ILogger? logger = null,
            CancellationToken cancellationToken = default)
        {
            logger ??= NullLogger.Instance;
            var tenant = TenantId.FromTrustedSource(tenantId).Value;
            if (!File.Exists(sources.PortalDatabase))
                throw new FileNotFoundException("The Shared Portal database was not found.", sources.PortalDatabase);
            if (!File.Exists(sources.OrchestratorDatabase))
                throw new FileNotFoundException("The Shared Orchestrator database was not found.", sources.OrchestratorDatabase);

            Directory.CreateDirectory(outputDirectory);
            var backupId = Guid.NewGuid().ToString("N");
            var archiveId = $"{DateTime.Now:yyyyMMdd-HHmmss}-{backupId}";
            var dataZip = Path.Combine(outputDirectory, $"etl-sql-tenant-backup-{archiveId}.zip");
            var keysZip = Path.Combine(outputDirectory, $"etl-sql-tenant-keys-{archiveId}.zip");
            var staging = Path.Combine(await BackupRestoreService.SecureTempRootAsync(), $"etl-sql-tenant-backup-{backupId}");
            var dataStage = Path.Combine(staging, "data");
            var keysStage = Path.Combine(staging, "keys");
            var plainStage = Path.Combine(staging, "plain");
            Directory.CreateDirectory(staging);
            BackupRestoreService.RestrictToOwner(staging, isDirectory: true);
            Directory.CreateDirectory(Path.Combine(dataStage, "surfaces"));
            Directory.CreateDirectory(keysStage);
            Directory.CreateDirectory(plainStage);

            var masterKey = RandomNumberGenerator.GetBytes(32);
            try
            {
                var captures = new List<SharedTenantSurfaceCapture>();
                var dataSurfaces = new JsonArray();
                var keySurfaces = new JsonObject();

                // One read transaction per store, so each store's rows are one consistent snapshot.
                await using var portal = await OpenReadOnlyAsync(sources.PortalDatabase, cancellationToken);
                await using var orchestrator = await OpenReadOnlyAsync(sources.OrchestratorDatabase, cancellationToken);
                await using var portalRead = await portal.BeginTransactionAsync(cancellationToken);
                await using var orchestratorRead = await orchestrator.BeginTransactionAsync(cancellationToken);

                foreach (var surface in CapturedSurfaces)
                {
                    var plain = Path.Combine(plainStage, surface.SurfaceId);
                    var items = surface.Host switch
                    {
                        SurfaceHost.Portal => await WriteRowsAsync(portal, (SqliteTransaction)portalRead, surface, tenant, plain, cancellationToken),
                        SurfaceHost.Orchestrator => await WriteRowsAsync(orchestrator, (SqliteTransaction)orchestratorRead, surface, tenant, plain, cancellationToken),
                        SurfaceHost.Artifact => await WriteArtifactAreaAsync(ArtifactRoot(sources, surface), tenant, plain, cancellationToken),
                        _ => throw new InvalidOperationException($"Surface {surface.SurfaceId} has no known host.")
                    };

                    var blobName = $"surfaces/{surface.SurfaceId}.bin";
                    var blob = Path.Combine(dataStage, "surfaces", surface.SurfaceId + ".bin");
                    var plainHash = await Sha256Async(plain, cancellationToken);
                    var plainBytes = new FileInfo(plain).Length;
                    await EncryptAsync(plain, blob, masterKey, backupId, surface.SurfaceId, cancellationToken);
                    File.Delete(plain);

                    captures.Add(new SharedTenantSurfaceCapture(surface.SurfaceId, surface.Host, surface.PhysicalName,
                        surface.BackupDisposition, items));
                    dataSurfaces.Add(new JsonObject
                    {
                        ["surfaceId"] = surface.SurfaceId,
                        ["host"] = surface.Host.ToString(),
                        ["physicalName"] = surface.PhysicalName,
                        ["disposition"] = surface.BackupDisposition.ToString(),
                        ["restore"] = surface.RestoreDisposition.ToString(),
                        ["items"] = items,
                        ["blob"] = blobName,
                        ["blobSha256"] = await Sha256Async(blob, cancellationToken),
                    });
                    keySurfaces[surface.SurfaceId] = new JsonObject { ["sha256"] = plainHash, ["bytes"] = plainBytes };
                }

                var manifest = new JsonObject
                {
                    ["format"] = Format,
                    ["backupId"] = backupId,
                    ["tenantId"] = tenant,
                    ["createdUtc"] = DateTime.UtcNow.ToString("o"),
                    ["appVersion"] = BackupRestoreService.AppVersion(),
                    ["catalogMigration"] = await LastMigrationAsync(portal, (SqliteTransaction)portalRead, cancellationToken),
                    ["keysArchive"] = Path.GetFileName(keysZip),
                    ["surfaces"] = dataSurfaces,
                };
                var manifestPath = Path.Combine(dataStage, DataManifestName);
                await File.WriteAllTextAsync(manifestPath, manifest.ToJsonString(JsonOpts), cancellationToken);

                var keyPath = Path.Combine(keysStage, KeyFileName);
                await File.WriteAllTextAsync(keyPath, new JsonObject
                {
                    ["format"] = Format,
                    ["backupId"] = backupId,
                    ["tenantId"] = tenant,
                    ["dataManifestSha256"] = await Sha256Async(manifestPath, cancellationToken),
                    ["key"] = Convert.ToBase64String(masterKey),
                    ["surfaces"] = keySurfaces,
                }.ToJsonString(JsonOpts), cancellationToken);
                BackupRestoreService.RestrictToOwner(keyPath, isDirectory: false);

                if (File.Exists(dataZip)) File.Delete(dataZip);
                if (File.Exists(keysZip)) File.Delete(keysZip);
                ZipFile.CreateFromDirectory(dataStage, dataZip, CompressionLevel.Optimal, includeBaseDirectory: false);
                ZipFile.CreateFromDirectory(keysStage, keysZip, CompressionLevel.Optimal, includeBaseDirectory: false);
                BackupRestoreService.RestrictToOwner(dataZip, isDirectory: false);
                BackupRestoreService.RestrictToOwner(keysZip, isDirectory: false);
                return new SharedTenantBackupResult(backupId, dataZip, keysZip, captures);
            }
            catch
            {
                TryDelete(dataZip, logger);
                TryDelete(keysZip, logger);
                throw;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(masterKey);
                // Staging can hold one surface's plaintext if the capture stopped mid-surface, so a
                // failed cleanup is reported with its path rather than swallowed.
                try
                {
                    if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.Warning($"Tenant backup staging was not removed and may hold tenant plaintext; delete it: {staging} ({ex.Message})");
                }
            }
        }

        /// <summary>
        /// Verifies a data and keys pair belong together and are unaltered, then decrypts every
        /// surface. Nothing is decrypted until the halves' binding and every blob hash check out.
        /// </summary>
        internal static async Task<SharedTenantBackupContents> ReadAsync(
            string dataArchive,
            string keysArchive,
            CancellationToken cancellationToken = default)
        {
            using var data = ZipFile.OpenRead(dataArchive);
            using var keys = ZipFile.OpenRead(keysArchive);
            var manifestBytes = await ReadEntryAsync(data, DataManifestName, cancellationToken);
            var manifest = JsonNode.Parse(manifestBytes)?.AsObject()
                ?? throw new InvalidDataException("The tenant backup manifest is unreadable.");
            var key = JsonNode.Parse(await ReadEntryAsync(keys, KeyFileName, cancellationToken))?.AsObject()
                ?? throw new InvalidDataException("The tenant backup key file is unreadable.");

            if ((string?)manifest["format"] != Format || (string?)key["format"] != Format)
                throw new InvalidDataException($"Not a {Format} archive pair.");
            var backupId = (string?)manifest["backupId"] ?? throw new InvalidDataException("The manifest has no backup id.");
            if (!string.Equals(backupId, (string?)key["backupId"], StringComparison.Ordinal))
                throw new InvalidDataException("The data and keys archives come from different backups.");
            if (!string.Equals(Convert.ToHexString(SHA256.HashData(manifestBytes)).ToLowerInvariant(),
                    (string?)key["dataManifestSha256"], StringComparison.Ordinal))
                throw new InvalidDataException("The data archive's manifest does not match the keys archive: it was altered.");
            var tenant = (string?)manifest["tenantId"] ?? throw new InvalidDataException("The manifest names no tenant.");
            if (!string.Equals(tenant, (string?)key["tenantId"], StringComparison.Ordinal))
                throw new InvalidDataException("The data and keys archives name different tenants.");

            var masterKey = Convert.FromBase64String((string?)key["key"] ?? throw new InvalidDataException("The keys archive has no key."));
            var keySurfaces = key["surfaces"]?.AsObject() ?? throw new InvalidDataException("The keys archive lists no surfaces.");
            var entries = manifest["surfaces"]?.AsArray() ?? throw new InvalidDataException("The manifest lists no surfaces.");
            var blobs = new Dictionary<string, (byte[] Blob, string PlainHash)>(StringComparer.Ordinal);
            try
            {
                foreach (var entry in entries.Select(e => e!.AsObject()))
                {
                    var surfaceId = (string?)entry["surfaceId"] ?? throw new InvalidDataException("A manifest surface has no id.");
                    var blob = await ReadEntryAsync(data, (string?)entry["blob"] ?? "", cancellationToken);
                    if (!string.Equals(Convert.ToHexString(SHA256.HashData(blob)).ToLowerInvariant(), (string?)entry["blobSha256"], StringComparison.Ordinal))
                        throw new InvalidDataException($"Surface {surfaceId}'s data was altered.");
                    blobs[surfaceId] = (blob, (string?)keySurfaces[surfaceId]?["sha256"]
                        ?? throw new InvalidDataException($"The keys archive does not cover surface {surfaceId}."));
                }
                if (keySurfaces.Count != blobs.Count)
                    throw new InvalidDataException("The keys archive covers surfaces the data archive does not hold.");

                var surfaces = new Dictionary<string, byte[]>(StringComparer.Ordinal);
                foreach (var (surfaceId, (blob, plainHash)) in blobs)
                {
                    var plain = Decrypt(blob, masterKey, backupId, surfaceId);
                    if (!string.Equals(Convert.ToHexString(SHA256.HashData(plain)).ToLowerInvariant(), plainHash, StringComparison.Ordinal))
                        throw new InvalidDataException($"Surface {surfaceId} does not match its recorded hash.");
                    surfaces[surfaceId] = plain;
                }
                return new SharedTenantBackupContents(backupId, tenant, manifest, surfaces);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(masterKey);
            }
        }

        internal static string ArtifactRoot(SharedTenantBackupSources sources, SharedBackupSurface surface) =>
            surface.PhysicalName switch
            {
                "scripts" => sources.ScriptRoot,
                "datasets" => sources.DatasetRoot,
                "snapshots" => sources.SnapshotRoot,
                "maps" => sources.MapRoot,
                _ => throw new InvalidOperationException(
                    $"Artifact surface {surface.SurfaceId} has no configured root; add it before backing it up.")
            };

        private static async Task<SqliteConnection> OpenReadOnlyAsync(string path, CancellationToken cancellationToken)
        {
            var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
            }.ToString());
            await connection.OpenAsync(cancellationToken);
            return connection;
        }

        /// <summary>
        /// The SQL predicate selecting one tenant's rows of a database surface, bound to
        /// <c>$tenant</c>. Capture and restore both partition by it.
        /// </summary>
        internal static string TenantPredicate(SharedBackupSurface surface) => surface.PartitionMode switch
        {
            SurfacePartitionMode.DirectTenantColumn => $"[{surface.AuthoritativeRoot}] = $tenant",
            SurfacePartitionMode.TenantRootJoin when JoinPredicates.TryGetValue((surface.Host, surface.PhysicalName), out var join) => join,
            _ => throw new InvalidOperationException(
                $"Surface {surface.SurfaceId} ({surface.PartitionMode}) has no tenant partition rule; it cannot be backed up.")
        };

        internal static bool IsCreatedOnFirstWrite(SharedBackupSurface surface) =>
            CreatedOnFirstWrite.Contains((surface.Host, surface.PhysicalName));

        /// <summary>The tenant's rows of one table, one JSON object per line. Returns the row count.</summary>
        private static async Task<long> WriteRowsAsync(
            SqliteConnection connection,
            SqliteTransaction transaction,
            SharedBackupSurface surface,
            string tenant,
            string destination,
            CancellationToken cancellationToken)
        {
            var predicate = TenantPredicate(surface);
            if (!await TableExistsAsync(connection, transaction, surface.PhysicalName, cancellationToken))
            {
                if (CreatedOnFirstWrite.Contains((surface.Host, surface.PhysicalName)))
                {
                    await File.WriteAllBytesAsync(destination, [], cancellationToken);
                    return 0;
                }
                throw new InvalidDataException(
                    $"The {surface.Host} store has no {surface.PhysicalName} table; upgrade the store before backing up a tenant.");
            }

            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = $"SELECT * FROM [{surface.PhysicalName}] WHERE {predicate} ORDER BY rowid;";
            command.Parameters.AddWithValue("$tenant", tenant);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            await using var output = new StreamWriter(destination, append: false, new UTF8Encoding(false));
            long rows = 0;
            while (await reader.ReadAsync(cancellationToken))
            {
                var row = new JsonObject();
                for (var i = 0; i < reader.FieldCount; i++)
                {
                    row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i) switch
                    {
                        byte[] bytes => new JsonObject { ["base64"] = Convert.ToBase64String(bytes) },
                        long number => JsonValue.Create(number),
                        double number => JsonValue.Create(number),
                        var other => JsonValue.Create(Convert.ToString(other, System.Globalization.CultureInfo.InvariantCulture))
                    };
                }
                await output.WriteLineAsync(row.ToJsonString());
                rows++;
            }
            return rows;
        }

        /// <summary>
        /// The tenant's area of one artifact root, <c>&lt;root&gt;/&lt;tenant&gt;</c>, zipped. Links are
        /// refused: one could point at another tenant's area. Returns the file count.
        /// </summary>
        private static async Task<long> WriteArtifactAreaAsync(
            string root,
            string tenant,
            string destination,
            CancellationToken cancellationToken)
        {
            var area = Path.Combine(Path.GetFullPath(root), tenant);
            await using var stream = new FileStream(destination, FileMode.Create, FileAccess.Write);
            using var zip = new ZipArchive(stream, ZipArchiveMode.Create);
            if (!Directory.Exists(area))
                return 0;
            RefuseLink(area);

            long files = 0;
            foreach (var path in Directory.EnumerateFileSystemEntries(area, "*", SearchOption.AllDirectories)
                         .Order(StringComparer.Ordinal))
            {
                cancellationToken.ThrowIfCancellationRequested();
                RefuseLink(path);
                if (Directory.Exists(path))
                    continue;
                var entry = zip.CreateEntry(Path.GetRelativePath(area, path).Replace('\\', '/'), CompressionLevel.Optimal);
                await using var source = File.OpenRead(path);
                await using var target = entry.Open();
                await source.CopyToAsync(target, cancellationToken);
                files++;
            }
            return files;
        }

        private static void RefuseLink(string path)
        {
            if (new FileInfo(path).Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException($"Tenant backup refused: {path} is a link, which could reach outside the tenant's area.");
        }

        internal static async Task<bool> TableExistsAsync(
            SqliteConnection connection, SqliteTransaction transaction, string table, CancellationToken cancellationToken)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = $name;";
            command.Parameters.AddWithValue("$name", table);
            return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken)) > 0;
        }

        internal static async Task<string?> LastMigrationAsync(
            SqliteConnection connection, SqliteTransaction transaction, CancellationToken cancellationToken)
        {
            if (!await TableExistsAsync(connection, transaction, "__EFMigrationsHistory", cancellationToken))
                return null;
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SELECT MigrationId FROM __EFMigrationsHistory ORDER BY MigrationId DESC LIMIT 1;";
            return await command.ExecuteScalarAsync(cancellationToken) as string;
        }

        // ── Blob encryption ─────────────────────────────────────────────────────────────────────
        // magic(8) then frames: flags(1) length(4) ciphertext(length) tag(16). Each surface has its
        // own key (HKDF of the backup key over backup and surface id), so the frame index alone is
        // a unique nonce. The associated data binds backup, surface, frame index and the final flag,
        // so frames cannot be moved between surfaces, reordered, or dropped from the end.

        private static byte[] SurfaceKey(byte[] masterKey, string backupId, string surfaceId) =>
            HKDF.DeriveKey(HashAlgorithmName.SHA256, masterKey, 32,
                info: Encoding.UTF8.GetBytes($"{Format}|{backupId}|{surfaceId}"));

        private static byte[] FrameNonce(long index)
        {
            var nonce = new byte[12];
            BinaryPrimitives.WriteInt64BigEndian(nonce.AsSpan(4), index);
            return nonce;
        }

        private static byte[] FrameAad(string backupId, string surfaceId, long index, bool final) =>
            Encoding.UTF8.GetBytes($"{backupId}|{surfaceId}|{index}|{(final ? 1 : 0)}");

        private static async Task EncryptAsync(
            string plainPath, string blobPath, byte[] masterKey, string backupId, string surfaceId, CancellationToken cancellationToken)
        {
            var key = SurfaceKey(masterKey, backupId, surfaceId);
            try
            {
                using var gcm = new AesGcm(key, 16);
                await using var input = File.OpenRead(plainPath);
                await using var output = new FileStream(blobPath, FileMode.Create, FileAccess.Write);
                await output.WriteAsync(BlobMagic, cancellationToken);
                var buffer = new byte[FrameBytes];
                var next = new byte[FrameBytes];
                var length = await input.ReadAtLeastAsync(buffer, FrameBytes, throwOnEndOfStream: false, cancellationToken);
                long index = 0;
                while (true)
                {
                    var nextLength = length == FrameBytes
                        ? await input.ReadAtLeastAsync(next, FrameBytes, throwOnEndOfStream: false, cancellationToken)
                        : 0;
                    var final = nextLength == 0;
                    var cipher = new byte[length];
                    var tag = new byte[16];
                    gcm.Encrypt(FrameNonce(index), buffer.AsSpan(0, length), cipher, tag, FrameAad(backupId, surfaceId, index, final));
                    var header = new byte[5];
                    header[0] = (byte)(final ? 1 : 0);
                    BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(1), length);
                    await output.WriteAsync(header, cancellationToken);
                    await output.WriteAsync(cipher, cancellationToken);
                    await output.WriteAsync(tag, cancellationToken);
                    if (final)
                        break;
                    (buffer, next) = (next, buffer);
                    length = nextLength;
                    index++;
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
            }
        }

        private static byte[] Decrypt(byte[] blob, byte[] masterKey, string backupId, string surfaceId)
        {
            if (blob.Length < BlobMagic.Length || !blob.AsSpan(0, BlobMagic.Length).SequenceEqual(BlobMagic))
                throw new InvalidDataException($"Surface {surfaceId}'s blob is not a tenant backup blob.");
            var key = SurfaceKey(masterKey, backupId, surfaceId);
            try
            {
                using var gcm = new AesGcm(key, 16);
                using var plain = new MemoryStream();
                var offset = BlobMagic.Length;
                for (long index = 0; ; index++)
                {
                    if (offset + 5 > blob.Length)
                        throw new InvalidDataException($"Surface {surfaceId}'s blob is truncated.");
                    var final = blob[offset] == 1;
                    var length = BinaryPrimitives.ReadInt32BigEndian(blob.AsSpan(offset + 1, 4));
                    offset += 5;
                    if (length < 0 || length > FrameBytes || offset + length + 16 > blob.Length)
                        throw new InvalidDataException($"Surface {surfaceId}'s blob is truncated.");
                    var frame = new byte[length];
                    try
                    {
                        gcm.Decrypt(FrameNonce(index), blob.AsSpan(offset, length), blob.AsSpan(offset + length, 16), frame,
                            FrameAad(backupId, surfaceId, index, final));
                    }
                    catch (AuthenticationTagMismatchException)
                    {
                        throw new InvalidDataException($"Surface {surfaceId} cannot be decrypted with this keys archive.");
                    }
                    plain.Write(frame);
                    offset += length + 16;
                    if (final)
                        break;
                }
                if (offset != blob.Length)
                    throw new InvalidDataException($"Surface {surfaceId}'s blob has data after its final frame.");
                return plain.ToArray();
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
            }
        }

        private static async Task<byte[]> ReadEntryAsync(ZipArchive archive, string name, CancellationToken cancellationToken)
        {
            var entry = archive.GetEntry(name) ?? throw new InvalidDataException($"The archive has no {name}.");
            await using var stream = entry.Open();
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, cancellationToken);
            return buffer.ToArray();
        }

        private static async Task<string> Sha256Async(string path, CancellationToken cancellationToken)
        {
            await using var stream = File.OpenRead(path);
            return Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken)).ToLowerInvariant();
        }

        private static void TryDelete(string path, ILogger logger)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.Warning($"An incomplete tenant backup archive was not removed; delete it: {path} ({ex.Message})");
            }
        }
    }
}
