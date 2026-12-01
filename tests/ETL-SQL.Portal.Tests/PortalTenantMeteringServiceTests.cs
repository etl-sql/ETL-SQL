using System.Diagnostics.Metrics;
using ETL_SQL.Core.Multitenancy;
using ETL_SQL.Core.Storage;
using ETL_SQL.Orchestrator.Scheduling;
using ETL_SQL.Portal.Data;
using ETL_SQL.Portal.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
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

    /// <summary>
    /// A Shared Portal reads its tenants from the Portal database. When that read fails, the pass is
    /// logged and retried; it must not escape the background loop, where the host's default
    /// <c>StopHost</c> behaviour would take the whole Portal down over a metering pass (SA30 health
    /// isolation). Found by the SA37 second-agent review.
    /// </summary>
    [Fact]
    public async Task ASharedPortalSurvivesATransientTenantReadFailureAndRecordsOnTheNextPass()
    {
        var databasePath = Path.Combine(Directory.CreateDirectory(_root).FullName, "portal.db");
        var dbOptions = new DbContextOptionsBuilder<PortalDbContext>().UseSqlite($"Data Source={databasePath}").Options;
        await using (var db = new PortalDbContext(dbOptions))
        {
            await db.Database.EnsureCreatedAsync();
            db.SharedTenantLifecycles.Add(new SharedTenantLifecycle
            {
                TenantId = "tenant-shared",
                State = "Active",
                MaxConcurrentJobs = 1,
                MaxStorageMb = 1,
                MaxReportSessions = 1,
            });
            await db.SaveChangesAsync();
        }

        // The first pass finds the database unavailable; the next one finds it back.
        var reads = 0;
        var services = new ServiceCollection();
        services.AddScoped(_ => Interlocked.Increment(ref reads) == 1
            ? throw new InvalidOperationException("The Portal database is unavailable.")
            : new PortalDbContext(dbOptions));
        var config = new PortalConfig { SharedTenancy = new SharedTenancyConfig { Enabled = true } };
        var service = Service(tenantId: null, out var storage, services.BuildServiceProvider(), config,
            new MeteringOutboxOptions { PollIntervalSeconds = 1 });
        await storage.ForTenant(TenantContext.FromVerifiedCredential("tenant-shared"))
            .WriteAllBytesAsync(ArtifactArea.Scripts, "a.etlsql", new byte[32]);

        // The failed pass is counted where operators already watch metering, not only logged.
        var failedPasses = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name == "etlsql.orchestrator.metering.append_failed") l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag is { Key: "stage", Value: "portal_pass" }) Interlocked.Add(ref failedPasses, (int)value);
            }
        });
        listener.Start();

        await service.StartAsync(CancellationToken.None);
        try
        {
            // Whichever comes first: the next pass records the total, or the loop ends (it faulted).
            await Task.WhenAny(_ledger.FirstAppend.Task, service.ExecuteTask!).WaitAsync(TimeSpan.FromSeconds(20));

            Assert.False(service.ExecuteTask!.IsFaulted, service.ExecuteTask.Exception?.ToString());
            var recorded = Assert.Single(_ledger.Appended);
            Assert.Equal(("tenant-shared", "storage-total-20261201", 32L),
                (recorded.Tenant, recorded.Event.SourceEventId, recorded.Event.StorageBytes));
            Assert.True(reads >= 2, $"The tenant list was read {reads} time(s).");
            Assert.Equal(1, Volatile.Read(ref failedPasses));
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
            SqliteConnection.ClearAllPools();
        }
    }

    private PortalTenantMeteringService Service(string? tenantId, out TenantArtifactStorageFactory storage,
        IServiceProvider? services = null, PortalConfig? config = null, MeteringOutboxOptions? options = null)
    {
        var roots = TenantStorageUsageMeter.BilledAreas.ToDictionary(
            area => area, area => Directory.CreateDirectory(Path.Combine(_root, area.ToString())).FullName);
        storage = new TenantArtifactStorageFactory(new FileSystemArtifactStorage(roots));
        options ??= new MeteringOutboxOptions();
        var delivery = new TenantMeteringDelivery(_ledger, tenantId, NullLogger.Instance, outbox: null, options, _clock, jitter: null);
        return new PortalTenantMeteringService(
            delivery, options, new TenantStorageUsageMeter(storage, delivery),
            (services ?? new ServiceCollection().BuildServiceProvider()).GetRequiredService<IServiceScopeFactory>(),
            config ?? new PortalConfig { TenantId = tenantId }, _clock, NullLogger<PortalTenantMeteringService>.Instance);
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

        public TaskCompletionSource FirstAppend { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task AppendAsync(TenantContext tenant, TenantMeteringEvent usage, CancellationToken cancellationToken = default)
        {
            Appended.Add((tenant.Tenant.Value, usage));
            FirstAppend.TrySetResult();
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<TenantMeteringRecord>> ListAsync(TenantContext tenant, DateTimeOffset? fromUtc = null,
            int limit = 1000, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
