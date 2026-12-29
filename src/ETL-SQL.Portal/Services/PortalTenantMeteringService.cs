using ETL_SQL.Core.Multitenancy;
using ETL_SQL.Core.Storage;
using ETL_SQL.Orchestrator.Scheduling;
using ETL_SQL.Portal.Data;
using Microsoft.EntityFrameworkCore;

namespace ETL_SQL.Portal.Services;

/// <summary>
/// Portal half of SA37. It replays the Portal's metering outbox (Gateway operations and storage
/// totals the ledger refused) and records each tenant's storage total once per UTC day. Every Portal
/// replica may run it: the daily total has one ledger identity per tenant and day, so the ledger
/// keeps one copy.
/// </summary>
public sealed class PortalTenantMeteringService(
    TenantMeteringDelivery delivery,
    MeteringOutboxOptions outboxOptions,
    TenantStorageUsageMeter storageMeter,
    IServiceScopeFactory scopeFactory,
    PortalConfig config,
    TimeProvider clock,
    ILogger<PortalTenantMeteringService> log) : BackgroundService
{
    private DateOnly? _lastStorageDay;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromSeconds(outboxOptions.PollIntervalSeconds);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunOnceAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                // A failed pass (the Portal database unreachable while listing Shared tenants, say)
                // must not leave this loop: the host's default StopHost behaviour would take the
                // whole Portal down over metering (SA30 health isolation). Nothing is lost by
                // waiting: the outbox and today's totals are retried on the next pass. Counted on the
                // metering failure counter so a pass that keeps failing is alarmable, not only logged;
                // per SA30 §2.1 it stays out of health and admission.
                TenantMeteringDelivery.RecordUpstreamFailure(TenantMeteringSource.Storage, "portal_pass", ex);
                log.LogError(ex, "Tenant metering pass failed; it is retried in {Interval}.", interval);
            }

            try
            {
                await Task.Delay(interval, clock, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    /// <summary>One pass: replay due outbox events, then take today's storage totals if not yet taken.</summary>
    internal async Task RunOnceAsync(CancellationToken ct)
    {
        // DrainOnceAsync logs and counts its own failures and never throws for a ledger outage.
        await delivery.DrainOnceAsync(ct);

        var now = clock.GetUtcNow();
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        if (_lastStorageDay == today)
            return;

        var tenants = await TenantsAsync(ct);
        var failed = 0;
        foreach (var tenant in tenants)
        {
            try
            {
                await storageMeter.RecordDailyTotalAsync(tenant, now, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // One tenant's unreadable storage must not stop the others; the day is retried below.
                failed++;
                TenantMeteringDelivery.RecordUpstreamFailure(TenantMeteringSource.Storage, "storage_total", ex);
                log.LogError(ex, "Could not total artifact storage for tenant {TenantId}; it is retried on the next pass.",
                    tenant.Tenant.Value);
            }
        }

        // A day with a failed tenant is retried next pass; tenants already recorded dedupe in the ledger.
        if (failed == 0)
            _lastStorageDay = today;
    }

    private async Task<IReadOnlyList<TenantContext>> TenantsAsync(CancellationToken ct)
    {
        if (!config.SharedTenancy.Enabled)
        {
            // A dedicated host bills its one configured tenant; an unconfigured single-tenant install has none.
            return string.IsNullOrWhiteSpace(config.TenantId)
                ? []
                : [TenantContext.FromHostConfiguration(config.TenantId)];
        }

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PortalDbContext>();
        var ids = await db.SharedTenantLifecycles.AsNoTracking()
            .Where(t => t.DeletedAtUtc == null)
            .Select(t => t.TenantId)
            .ToListAsync(ct);
        return [.. ids.Order(StringComparer.Ordinal).Select(TenantContext.FromVerifiedCredential)];
    }
}
