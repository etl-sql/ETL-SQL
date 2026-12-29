using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Multitenancy;

namespace ETL_SQL.Core.Storage;

/// <summary>
/// Meters artifact storage as one daily total of bytes stored per tenant (SA37, owner decision
/// 2026-12-01). Per-read and per-write events would flood the metering outbox during an outage;
/// storage is billed by how much a tenant keeps, not how often it is touched.
/// </summary>
public sealed class TenantStorageUsageMeter(ITenantArtifactStorageFactory storage, ITenantMeteringSink sink)
{
    /// <summary>
    /// The areas that hold tenant content. <see cref="ArtifactArea.Keys"/> is platform key material,
    /// not tenant content, so it is never billed.
    /// </summary>
    public static readonly IReadOnlyList<ArtifactArea> BilledAreas =
        [ArtifactArea.Scripts, ArtifactArea.Snapshots, ArtifactArea.Datasets, ArtifactArea.Maps];

    /// <summary>The ledger identity of one tenant's total for one UTC day; a replay of it is a no-op.</summary>
    public static string SnapshotEventId(DateTimeOffset nowUtc) => $"storage-total-{nowUtc.UtcDateTime:yyyyMMdd}";

    /// <summary>Sums every artifact the tenant holds in the billed areas and records the total.</summary>
    public async Task<long> RecordDailyTotalAsync(TenantContext tenant, DateTimeOffset nowUtc, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        var view = storage.ForTenant(tenant);
        var started = DateTimeOffset.UtcNow;
        long total = 0;
        foreach (var area in BilledAreas)
        {
            await foreach (var artifact in view.EnumerateAsync(area, prefix: null, recursive: true, ct).ConfigureAwait(false))
                total += artifact.Length;
        }

        await sink.RecordAsync(tenant, new TenantMeteringEvent
        {
            SourceEventId = SnapshotEventId(nowUtc),
            Source = TenantMeteringSource.Storage,
            WorkloadClass = TenantWorkloadClass.Storage,
            ConnectorClass = TenantConnectorClass.ObjectStorage,
            Status = TenantMeteringStatus.Sampled,
            StorageBytes = total,
            ConcurrencyUnits = 0,
            DurationMilliseconds = (long)(DateTimeOffset.UtcNow - started).TotalMilliseconds,
            RecordedAtUtc = nowUtc
        }).ConfigureAwait(false);
        return total;
    }
}
