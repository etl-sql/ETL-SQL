using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Data;

namespace ETL_SQL.Orchestrator.Storage;

public partial class RelationalJobHistoryStore
{
    /// <summary>
    /// The empty-string sentinel for an object that never received a signed tenant — a Solo or
    /// otherwise host-fixed deployment. Empty is never a valid tenant id, so it cannot collide with a
    /// real tenant, and using it rather than NULL keeps unbound objects in a single uniqueness
    /// namespace instead of the "every NULL is distinct" behaviour a nullable key column would give.
    /// </summary>
    internal const string UnboundTenantSentinel = "";

    internal static string TenantKey(string? tenantId) =>
        string.IsNullOrWhiteSpace(tenantId) ? UnboundTenantSentinel : tenantId;

    internal static string? TenantOrNull(string? storedTenantId) =>
        string.IsNullOrWhiteSpace(storedTenantId) ? null : storedTenantId;

    private static string ObjectTable(OrchestratorObjectKind objectKind) => objectKind switch
    {
        OrchestratorObjectKind.Job => "jobs",
        OrchestratorObjectKind.Schedule => "schedules",
        OrchestratorObjectKind.Notification => "notifications",
        OrchestratorObjectKind.Bundle => "bundles",
        _ => throw new ArgumentOutOfRangeException(nameof(objectKind))
    };

    public async Task<string?> ResolveObjectIdAsync(
        string? tenantId,
        OrchestratorObjectKind objectKind,
        string objectName,
        CancellationToken cancellationToken = default) =>
        (await GetObjectOwnershipAsync(tenantId, objectKind, objectName, cancellationToken))?.ObjectId;

    public async Task<OrchestratorObjectOwnership?> GetObjectOwnershipAsync(
        string? tenantId,
        OrchestratorObjectKind objectKind,
        string objectName,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(objectName)) return null;
        await EnsureInitializedAsync();
        using var connection = _dialect.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        if (objectKind == OrchestratorObjectKind.Bundle)
            await EnsureBundleRecordsAsync(connection, null, cancellationToken);
        return await FindObjectAsync(connection, null, TenantKey(tenantId), objectKind, objectName, cancellationToken);
    }

    private static async Task<OrchestratorObjectOwnership?> FindObjectAsync(
        System.Data.Common.DbConnection connection,
        System.Data.Common.DbTransaction? transaction,
        string tenantKey,
        OrchestratorObjectKind objectKind,
        string objectName,
        CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        // The tenant is part of the lookup, not a filter applied afterwards: a name alone does not
        // identify an object once two tenants may each own one.
        command.CommandText = $@"
            SELECT id, name, created_by, tenant_id FROM {ObjectTable(objectKind)}
            WHERE tenant_id = @tenant AND name = @name COLLATE NOCASE
            LIMIT 1;";
        command.AddParam("@tenant", tenantKey);
        command.AddParam("@name", objectName);
        using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var owner = reader.IsDBNull(2) ? null : reader.GetString(2);
        return new OrchestratorObjectOwnership(
            reader.GetString(0), objectKind, reader.GetString(1),
            string.IsNullOrWhiteSpace(owner) ? null : owner, TenantOrNull(reader.GetString(3)));
    }

    public async Task<IReadOnlyList<OrchestratorObjectGrant>> GetObjectGrantsAsync(
        string objectId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(objectId)) return [];
        await EnsureInitializedAsync();
        using var connection = _dialect.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        using var command = connection.CreateCommand();
        command.CommandText = @"
            SELECT object_id, object_kind, principal_kind, principal_id, permission, granted_by, version
            FROM orchestrator_object_acls
            WHERE object_id = @objectId
            ORDER BY principal_kind, principal_id;";
        command.AddParam("@objectId", objectId);

        var grants = new List<OrchestratorObjectGrant>();
        using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            grants.Add(ReadGrant(reader));
        }
        return grants;
    }

    public async Task<IReadOnlyDictionary<string, IReadOnlyList<OrchestratorObjectGrant>>> GetObjectGrantsAsync(
        IReadOnlyCollection<string> objectIds,
        CancellationToken cancellationToken = default)
    {
        var ids = objectIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToList();
        var byObject = new Dictionary<string, List<OrchestratorObjectGrant>>(StringComparer.Ordinal);
        if (ids.Count == 0) return new Dictionary<string, IReadOnlyList<OrchestratorObjectGrant>>();
        await EnsureInitializedAsync();
        using var connection = _dialect.CreateConnection();
        await connection.OpenAsync(cancellationToken);

        // Chunked so a large page stays under the provider's parameter limit.
        const int chunkSize = 500;
        for (var start = 0; start < ids.Count; start += chunkSize)
        {
            using var command = connection.CreateCommand();
            var names = new List<string>();
            for (var i = start; i < Math.Min(start + chunkSize, ids.Count); i++)
            {
                var name = "@id" + (i - start).ToString(System.Globalization.CultureInfo.InvariantCulture);
                names.Add(name);
                command.AddParam(name, ids[i]);
            }
            command.CommandText = $@"
                SELECT object_id, object_kind, principal_kind, principal_id, permission, granted_by, version
                FROM orchestrator_object_acls
                WHERE object_id IN ({string.Join(", ", names)})
                ORDER BY object_id, principal_kind, principal_id;";

            using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var grant = ReadGrant(reader);
                if (!byObject.TryGetValue(grant.ObjectId, out var grants))
                    byObject[grant.ObjectId] = grants = [];
                grants.Add(grant);
            }
        }
        return byObject.ToDictionary(
            pair => pair.Key, pair => (IReadOnlyList<OrchestratorObjectGrant>)pair.Value, StringComparer.Ordinal);
    }

    private static OrchestratorObjectGrant ReadGrant(System.Data.Common.DbDataReader reader) => new(
        reader.GetString(0),
        Enum.Parse<OrchestratorObjectKind>(reader.GetString(1), ignoreCase: true),
        Enum.Parse<OrchestratorPrincipalKind>(reader.GetString(2), ignoreCase: true),
        reader.GetString(3),
        Enum.Parse<OrchestratorObjectPermission>(reader.GetString(4), ignoreCase: true),
        reader.GetString(5),
        reader.GetInt64(6));

    public async Task SaveObjectGrantAsync(
        OrchestratorObjectGrant grant,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(grant);
        if (string.IsNullOrWhiteSpace(grant.ObjectId))
            throw new ArgumentException("A grant requires a resolved object id.", nameof(grant));
        await EnsureInitializedAsync();
        using var connection = _dialect.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        using var command = connection.CreateCommand();
        command.CommandText = @"
            INSERT INTO orchestrator_object_acls
                (object_id, object_kind, principal_kind, principal_id, permission, granted_by, version)
            VALUES (@objectId, @kind, @principalKind, @principalId, @permission, @grantedBy, 1)
            ON CONFLICT(object_id, principal_kind, principal_id) DO UPDATE SET
                permission = excluded.permission,
                granted_by = excluded.granted_by,
                version = orchestrator_object_acls.version + 1;";
        command.AddParam("@objectId", grant.ObjectId);
        command.AddParam("@kind", grant.ObjectKind.ToString());
        command.AddParam("@principalKind", grant.PrincipalKind.ToString());
        command.AddParam("@principalId", grant.PrincipalId);
        command.AddParam("@permission", grant.Permission.ToString());
        command.AddParam("@grantedBy", grant.GrantedBy);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<bool> DeleteObjectGrantAsync(
        string objectId,
        OrchestratorPrincipalKind principalKind,
        string principalId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(objectId)) return false;
        await EnsureInitializedAsync();
        using var connection = _dialect.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        using var command = connection.CreateCommand();
        command.CommandText = @"
            DELETE FROM orchestrator_object_acls
            WHERE object_id = @objectId
              AND principal_kind = @principalKind AND principal_id = @principalId;";
        command.AddParam("@objectId", objectId);
        command.AddParam("@principalKind", principalKind.ToString());
        command.AddParam("@principalId", principalId);
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    public async Task DeleteObjectGrantsAsync(
        string objectId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(objectId)) return;
        await EnsureInitializedAsync();
        using var connection = _dialect.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM orchestrator_object_acls WHERE object_id = @objectId;";
        command.AddParam("@objectId", objectId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<OrchestratorObjectOwnership>> GetUnownedObjectsAsync(
        string? tenantId,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync();
        using var connection = _dialect.CreateConnection();
        await connection.OpenAsync(cancellationToken);

        var unowned = new List<OrchestratorObjectOwnership>();
        await EnsureBundleRecordsAsync(connection, null, cancellationToken);
        foreach (var objectKind in Enum.GetValues<OrchestratorObjectKind>())
        {
            using var command = connection.CreateCommand();
            // Empty and NULL are both "no owner": a column added by migration arrives NULL, while a
            // definition saved with a blank attribution writes an empty string. Treating only one of
            // them as unowned would leave a class of objects that no adoption pass ever reaches.
            command.CommandText = $@"
                SELECT id, name, tenant_id FROM {ObjectTable(objectKind)}
                WHERE tenant_id = @tenant AND (created_by IS NULL OR TRIM(created_by) = '')
                ORDER BY name;";
            command.AddParam("@tenant", TenantKey(tenantId));

            using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                unowned.Add(new OrchestratorObjectOwnership(
                    reader.GetString(0), objectKind, reader.GetString(1), null, TenantOrNull(reader.GetString(2))));
            }
        }
        return unowned;
    }

    public async Task<bool> SetObjectOwnerAsync(
        string objectId,
        OrchestratorObjectKind objectKind,
        string ownerPrincipalKey,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(objectId)) return false;
        if (string.IsNullOrWhiteSpace(ownerPrincipalKey))
            throw new ArgumentException("An owner requires a principal key.", nameof(ownerPrincipalKey));
        if (objectKind != OrchestratorObjectKind.Bundle
            && ownerPrincipalKey.StartsWith("group:", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Only a bundle can be owned by a group.", nameof(ownerPrincipalKey));
        await EnsureInitializedAsync();
        using var connection = _dialect.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        using var command = connection.CreateCommand();
        // Addressed by id, so this cannot reach another tenant's object of the same name — the caller
        // resolved the id within its own tenant. Version is deliberately left alone: it is the
        // definition's optimistic-concurrency token, and reassigning an owner does not invalidate an
        // edit that someone is part-way through composing.
        var clearApproval = objectKind == OrchestratorObjectKind.Job ? ", tool_approved_version = NULL" : "";
        command.CommandText = $"UPDATE {ObjectTable(objectKind)} SET created_by = @owner{clearApproval} WHERE id = @id;";
        command.AddParam("@owner", ownerPrincipalKey);
        command.AddParam("@id", objectId);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }
}
