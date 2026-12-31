using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Data;

namespace ETL_SQL.Orchestrator.Storage;

public partial class RelationalJobHistoryStore : IBundleValueStore
{
    public async Task<IReadOnlyList<BundleValue>> GetBundleValuesAsync(
        string? tenantId, string bundleName, int version, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync();
        using var connection = _dialect.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        using var command = connection.CreateCommand();
        command.CommandText = @"
            SELECT v.id, u.name, v.content
            FROM bundle_version_values u
            JOIN bundle_values v ON v.id = u.value_id AND v.tenant_id = u.tenant_id
            WHERE u.tenant_id = @tenant AND u.bundle_name = @bundle COLLATE NOCASE AND u.version = @version
            ORDER BY u.name;";
        command.AddParam("@tenant", TenantKey(tenantId));
        command.AddParam("@bundle", bundleName);
        command.AddParam("@version", version);
        var values = new List<BundleValue>();
        using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            values.Add(new BundleValue(reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        return values;
    }

    private static async Task AddBundleValuesAsync(
        DbConnection connection, DbTransaction transaction, string tenantId, BundlePublishRequest request, int version)
    {
        foreach (var value in request.Values)
        {
            var id = value.StoredId;
            if (id is null || !await IsUsedByBundleAsync(id))
            {
                id = Guid.NewGuid().ToString("N");
                using var add = Command(
                    "INSERT INTO bundle_values (id, tenant_id, content, modified_at) VALUES (@id, @tenant, @content, @now);");
                add.AddParam("@id", id);
                add.AddParam("@content", value.Content);
                add.AddParam("@now", DateTime.UtcNow.ToString("O"));
                await add.ExecuteNonQueryAsync();
            }

            using var use = Command(@"
                INSERT INTO bundle_version_values (tenant_id, bundle_name, version, name, value_id)
                VALUES (@tenant, @bundle, @version, @name, @id);");
            use.AddParam("@bundle", request.BundleName);
            use.AddParam("@version", version);
            use.AddParam("@name", value.Name);
            use.AddParam("@id", id);
            await use.ExecuteNonQueryAsync();
        }

        // The id comes from an earlier read, so the value can be gone, and it must never be another bundle's.
        async Task<bool> IsUsedByBundleAsync(string id)
        {
            using var find = Command(@"
                SELECT 1 FROM bundle_version_values
                WHERE tenant_id = @tenant AND bundle_name = @bundle COLLATE NOCASE AND value_id = @id LIMIT 1;");
            find.AddParam("@bundle", request.BundleName);
            find.AddParam("@id", id);
            return await find.ExecuteScalarAsync() is not (null or DBNull);
        }

        DbCommand Command(string sql)
        {
            var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            command.AddParam("@tenant", tenantId);
            return command;
        }
    }

    /// <summary>Deletes what no version uses any more. Runs after the old versions are deleted.</summary>
    private static async Task DeleteUnusedBundleValuesAsync(DbConnection connection, DbTransaction transaction, string tenantId)
    {
        foreach (var sql in new[]
        {
            @"DELETE FROM bundle_version_values
              WHERE tenant_id = @tenant AND NOT EXISTS (
                  SELECT 1 FROM bundle_versions v
                  WHERE v.tenant_id = bundle_version_values.tenant_id
                    AND v.bundle_name = bundle_version_values.bundle_name
                    AND v.version = bundle_version_values.version);",
            @"DELETE FROM bundle_values
              WHERE tenant_id = @tenant AND NOT EXISTS (
                  SELECT 1 FROM bundle_version_values u WHERE u.value_id = bundle_values.id);"
        })
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            command.AddParam("@tenant", tenantId);
            await command.ExecuteNonQueryAsync();
        }
    }

    private static async Task MoveBundleValuesAsync(
        DbConnection connection, DbTransaction transaction, string sourceTenant, string bundleName, string targetTenant,
        CancellationToken cancellationToken)
    {
        foreach (var sql in new[]
        {
            @"UPDATE bundle_values SET tenant_id = @target
              WHERE tenant_id = @source AND id IN (
                  SELECT value_id FROM bundle_version_values WHERE tenant_id = @source AND bundle_name = @bundle);",
            @"UPDATE bundle_version_values SET tenant_id = @target
              WHERE tenant_id = @source AND bundle_name = @bundle;"
        })
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            command.AddParam("@target", targetTenant);
            command.AddParam("@source", sourceTenant);
            command.AddParam("@bundle", bundleName);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }
}
