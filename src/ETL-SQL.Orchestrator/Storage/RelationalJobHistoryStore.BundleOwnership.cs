using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Data;

namespace ETL_SQL.Orchestrator.Storage;

public partial class RelationalJobHistoryStore
{
    /// <summary>
    /// Gives every bundle without an owner record one that names no owner. Such bundles come from an
    /// earlier version, or from a server that still runs one and shares this database, so this runs
    /// before each lookup and not only when the database is upgraded.
    /// </summary>
    private static async Task EnsureBundleRecordsAsync(
        DbConnection connection, DbTransaction? transaction, CancellationToken cancellationToken = default)
    {
        var missing = new List<(string Tenant, string Name)>();
        using (var find = connection.CreateCommand())
        {
            find.Transaction = transaction;
            find.CommandText = @"
                SELECT DISTINCT bv.tenant_id, bv.bundle_name
                FROM bundle_versions bv
                WHERE NOT EXISTS (
                    SELECT 1 FROM bundles b
                    WHERE b.tenant_id = bv.tenant_id AND b.name = bv.bundle_name COLLATE NOCASE);";
            using var reader = await find.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                missing.Add((reader.GetString(0), reader.GetString(1)));
        }

        foreach (var (tenant, name) in missing)
            await AddBundleRecordAsync(connection, transaction, tenant, name, owner: null, cancellationToken);
    }

    /// <returns>False when the tenant already has a bundle of that name.</returns>
    private static async Task<bool> AddBundleRecordAsync(
        DbConnection connection, DbTransaction? transaction, string tenantId, string name, string? owner,
        CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = @"
            INSERT INTO bundles (id, tenant_id, name, created_by)
            VALUES (@id, @tenant, @name, @owner)
            ON CONFLICT DO NOTHING;";
        command.AddParam("@id", Guid.NewGuid().ToString("N"));
        command.AddParam("@tenant", tenantId);
        command.AddParam("@name", name);
        command.AddParam("@owner", (object?)owner ?? DBNull.Value);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    /// <summary>
    /// Creates the bundle's record for a first publish, and refuses when the bundle isn't the one the
    /// caller's rights were checked for.
    /// </summary>
    private static async Task ClaimBundleAsync(
        DbConnection connection, DbTransaction transaction, string tenantId, string name, BundlePublishAuthority authority)
    {
        await EnsureBundleRecordsAsync(connection, transaction);
        var created = await AddBundleRecordAsync(
            connection, transaction, tenantId, name, authority.Owner, CancellationToken.None);
        if (!authority.IsChecked) return;

        var existing = created ? null : (await FindObjectAsync(
            connection, transaction, tenantId, OrchestratorObjectKind.Bundle, name, CancellationToken.None))?.ObjectId;
        if (!string.Equals(existing, authority.BundleId, StringComparison.Ordinal))
            throw new BundleOwnershipChangedException(name);
    }

    /// <summary>
    /// Moves the owner and grants along with a bundle's versions. A bundle the target tenant already
    /// has keeps its own.
    /// </summary>
    private static async Task MoveBundleRecordAsync(
        DbConnection connection, DbTransaction transaction, string sourceTenant, string name, string targetTenant,
        CancellationToken cancellationToken)
    {
        var source = await FindObjectAsync(
            connection, transaction, sourceTenant, OrchestratorObjectKind.Bundle, name, cancellationToken);
        if (source is null) return;

        // Versions under another spelling of the name can stay behind, and they still need an owner.
        if (await HasVersionsAsync())
        {
            await AddBundleRecordAsync(connection, transaction, targetTenant, name, source.Owner, cancellationToken);
            return;
        }

        var target = await FindObjectAsync(
            connection, transaction, targetTenant, OrchestratorObjectKind.Bundle, name, cancellationToken);
        if (target is null)
        {
            await ExecuteAsync("UPDATE bundles SET tenant_id = @target WHERE id = @id;", withTarget: true);
            return;
        }
        await ExecuteAsync("DELETE FROM orchestrator_object_acls WHERE object_id = @id;");
        await ExecuteAsync("DELETE FROM bundles WHERE id = @id;");

        async Task<bool> HasVersionsAsync()
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText =
                "SELECT 1 FROM bundle_versions WHERE tenant_id = @source AND bundle_name = @name COLLATE NOCASE LIMIT 1;";
            command.AddParam("@source", sourceTenant);
            command.AddParam("@name", name);
            return await command.ExecuteScalarAsync(cancellationToken) is not (null or DBNull);
        }

        async Task ExecuteAsync(string sql, bool withTarget = false)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            command.AddParam("@id", source.ObjectId);
            if (withTarget) command.AddParam("@target", targetTenant);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }
}
