using ETL_SQL.Core.Multitenancy;
using ETL_SQL.Core.Storage;
using ETL_SQL.Orchestrator.Scheduling;
using ETL_SQL.Portal.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace ETL_SQL.Portal.Tests;

/// <summary>SA37: the Portal records each tenant's storage total once per UTC day.</summary>
public sealed class PortalTenantMeteringServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"etlsql-portal-metering-{Guid.NewGuid():N}");
    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 12, 1, 23, 0, 0, TimeSpan.Zero));
    private readonly RecordingLedger _ledger = new();

    [Fact]
    public async Task ADedicatedHostRecordsItsTenantsStorageTotalOncePerDay()
    {
        var service = Service(tenantId: "tenant-solo", out var storage);
        await storage.ForTenant(TenantContext.FromHostConfiguration("tenant-solo"))
            .WriteAllBytesAsync(ArtifactArea.Scripts, "a.etlsql", new byte[64]);

        await service.RunOnceAsync(CancellationToken.None);
        await service.RunOnceAsync(CancellationToken.None);
        var first = Assert.Single(_ledger.Appended);
        Assert.Equal(("tenant-solo", "storage-total-20261201", 64L),
            (first.Tenant, first.Event.SourceEventId, first.Event.StorageBytes));

        _clock.Advance(TimeSpan.FromHours(2));
        await service.RunOnceAsync(CancellationToken.None);
        Assert.Equal(["storage-total-20261201", "storage-total-20261202"], _ledger.Appended.Select(a => a.Event.SourceEventId));
    }

    [Fact]
    public async Task AnUnconfiguredSingleTenantInstallRecordsNothing()
    {
        await Service(tenantId: null, out _).RunOnceAsync(CancellationToken.None);
        Assert.Empty(_ledger.Appended);
    }

    private PortalTenantMeteringService Service(string? tenantId, out TenantArtifactStorageFactory storage)
    {
        var roots = TenantStorageUsageMeter.BilledAreas.ToDictionary(
            area => area, area => Directory.CreateDirectory(Path.Combine(_root, area.ToString())).FullName);
        storage = new TenantArtifactStorageFactory(new FileSystemArtifactStorage(roots));
        var options = new MeteringOutboxOptions();
        var delivery = new TenantMeteringDelivery(_ledger, tenantId, NullLogger.Instance, outbox: null, options, _clock, jitter: null);
        return new PortalTenantMeteringService(
            delivery, options, new TenantStorageUsageMeter(storage, delivery),
            new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            new PortalConfig { TenantId = tenantId }, _clock, NullLogger<PortalTenantMeteringService>.Instance);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class RecordingLedger : ITenantMeteringLedger
    {
        public List<(string Tenant, TenantMeteringEvent Event)> Appended { get; } = [];

        public Task AppendAsync(TenantContext tenant, TenantMeteringEvent usage, CancellationToken cancellationToken = default)
        {
            Appended.Add((tenant.Tenant.Value, usage));
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<TenantMeteringRecord>> ListAsync(TenantContext tenant, DateTimeOffset? fromUtc = null,
            int limit = 1000, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
