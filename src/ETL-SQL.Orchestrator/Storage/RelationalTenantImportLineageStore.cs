using ETL_SQL.Core.Portability;

namespace ETL_SQL.Orchestrator.Storage;

/// <summary>
/// SA33: the target's durable record of applied tenant bundles, in
/// <c>tenant_portability_applied_points</c>. The primary key on (tenant, sequence) makes a claim a
/// compare-and-swap: two imports racing for the same tenant cannot both take the next slot.
/// </summary>
public partial class RelationalJobHistoryStore
{
    public async Task<TenantAppliedPoint?> ReadHeadAsync(string targetTenant, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(targetTenant);
        await EnsureInitializedAsync().ConfigureAwait(false);
        await using var connection = _dialect.CreateConnection();
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = @"
            SELECT sequence, bundle_id, source_tenant, export_mode, base_digest, consistency_digest,
                   is_final, state, recorded_at_utc
              FROM tenant_portability_applied_points
             WHERE tenant_id = @tenant
             ORDER BY sequence DESC
             LIMIT 1;";
        command.AddParam("@tenant", targetTenant);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return null;
        return new TenantAppliedPoint(
            targetTenant,
            reader.GetInt64(0),
            reader.GetString(1),
            reader.GetString(2),
            Enum.Parse<TenantBundleExportMode>(reader.GetString(3), ignoreCase: false),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.GetString(5),
            reader.GetInt32(6) != 0,
            Enum.Parse<TenantAppliedPointState>(reader.GetString(7), ignoreCase: false),
            ParseDateTimeOffset(reader.GetValue(8)));
    }

    public async Task<bool> ContainsAsync(string targetTenant, string consistencyDigest, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(targetTenant);
        ArgumentException.ThrowIfNullOrWhiteSpace(consistencyDigest);
        await EnsureInitializedAsync().ConfigureAwait(false);
        await using var connection = _dialect.CreateConnection();
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = @"
            SELECT COUNT(*) FROM tenant_portability_applied_points
             WHERE tenant_id = @tenant AND LOWER(consistency_digest) = LOWER(@digest);";
        command.AddParam("@tenant", targetTenant);
        command.AddParam("@digest", consistencyDigest);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) > 0;
    }

    public async Task<bool> TryReserveAsync(TenantAppliedPoint next, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(next);
        if (next.State != TenantAppliedPointState.Applying)
            throw new ArgumentException("A lineage claim starts in the Applying state.", nameof(next));
        await EnsureInitializedAsync().ConfigureAwait(false);
        await using var connection = _dialect.CreateConnection();
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        // Either constraint refuses: the sequence (a concurrent import won) or the digest (a replay).
        command.CommandText = @"
            INSERT INTO tenant_portability_applied_points
                (tenant_id, sequence, bundle_id, source_tenant, export_mode, base_digest,
                 consistency_digest, is_final, state, recorded_at_utc)
            VALUES (@tenant, @sequence, @bundle, @source, @mode, @base, @digest, @final, @state, @now)
            ON CONFLICT DO NOTHING;";
        command.AddParam("@tenant", next.TargetTenant);
        command.AddParam("@sequence", next.Sequence);
        command.AddParam("@bundle", next.BundleId);
        command.AddParam("@source", next.SourceTenant);
        command.AddParam("@mode", next.ExportMode.ToString());
        command.AddParam("@base", (object?)next.BaseDigest ?? DBNull.Value);
        command.AddParam("@digest", next.ConsistencyDigest);
        command.AddParam("@final", next.IsFinal ? 1 : 0);
        command.AddParam("@state", next.State.ToString());
        command.AddParam("@now", next.RecordedAtUtc.ToString("O"));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    public Task MarkAppliedAsync(string targetTenant, long sequence, CancellationToken cancellationToken = default) =>
        ExecuteLineageAsync(@"
            UPDATE tenant_portability_applied_points SET state = 'Applied'
             WHERE tenant_id = @tenant AND sequence = @sequence AND state = 'Applying';",
            targetTenant, sequence, cancellationToken);

    public Task ReleaseAsync(string targetTenant, long sequence, CancellationToken cancellationToken = default) =>
        ExecuteLineageAsync(@"
            DELETE FROM tenant_portability_applied_points
             WHERE tenant_id = @tenant AND sequence = @sequence AND state = 'Applying';",
            targetTenant, sequence, cancellationToken);

    private async Task ExecuteLineageAsync(string sql, string targetTenant, long sequence, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(targetTenant);
        await EnsureInitializedAsync().ConfigureAwait(false);
        await using var connection = _dialect.CreateConnection();
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.AddParam("@tenant", targetTenant);
        command.AddParam("@sequence", sequence);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
