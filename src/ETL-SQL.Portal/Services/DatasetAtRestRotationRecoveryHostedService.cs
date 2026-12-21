using System.Collections.Concurrent;
using ETL_SQL.Core.Multitenancy;
using ETL_SQL.Core.Security;
using ETL_SQL.Portal.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ETL_SQL.Portal.Services;

/// <summary>
/// Reconciles interrupted dataset key rotations and sweeps orphaned decrypted staging files
/// at startup before the Portal serves dataset requests. In shared-tenancy mode, iterates
/// tenants through trusted startup scopes without requiring an HTTP credential. If another
/// Portal node currently holds a tenant's rotation lock, startup succeeds and retries the
/// deferred tenant in the background.
/// </summary>
public sealed class DatasetAtRestRotationRecoveryHostedService(
    IServiceScopeFactory scopeFactory,
    ILogger<DatasetAtRestRotationRecoveryHostedService> log) : IHostedService
{
    private readonly ConcurrentQueue<string?> _deferredTenants = new();
    private readonly ConcurrentDictionary<string, byte> _deferredKeys = new(StringComparer.Ordinal);
    private CancellationTokenSource? _retryCts;
    private Task? _retryTask;

    private void EnqueueDeferred(string? tenantId)
    {
        var key = tenantId ?? string.Empty;
        if (_deferredKeys.TryAdd(key, 0))
            _deferredTenants.Enqueue(tenantId);
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var config = scope.ServiceProvider.GetService<PortalConfig>();

        if (config is null || !config.SharedTenancy.Enabled)
        {
            await TryRecoverSingleAsync(scope.ServiceProvider, tenantId: null, cancellationToken);
        }
        else
        {
            var db = scope.ServiceProvider.GetRequiredService<PortalDbContext>();
            var tenantIds = await DiscoverSharedTenantsAsync(db, config, cancellationToken);
            foreach (var tenantId in tenantIds)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await TryRecoverSingleAsync(scope.ServiceProvider, tenantId, cancellationToken);
            }
        }

        if (!_deferredTenants.IsEmpty)
        {
            _retryCts = new CancellationTokenSource();
            _retryTask = RunDeferredRetriesAsync(_retryCts.Token);
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_retryCts is not null)
        {
            try
            {
                await _retryCts.CancelAsync();
                if (_retryTask is not null)
                    await _retryTask.WaitAsync(cancellationToken);
            }
            finally
            {
                _retryCts.Dispose();
                _retryCts = null;
            }
        }
    }

    private async Task TryRecoverSingleAsync(
        IServiceProvider services,
        string? tenantId,
        CancellationToken cancellationToken)
    {
        try
        {
            DatasetAtRestKeyRotationService rotation;
            if (tenantId is null)
            {
                rotation = services.GetRequiredService<DatasetAtRestKeyRotationService>();
            }
            else
            {
                var db = services.GetRequiredService<PortalDbContext>();
                var config = services.GetRequiredService<PortalConfig>();
                var logger = services.GetRequiredService<ILogger<DatasetAtRestKeyRotationService>>();
                var keyProvider = services.GetService<IKeyMaterialProvider>();
                var trustedScope = DatasetTenantScope.ForTrustedStartupTenant(config, tenantId);
                rotation = new DatasetAtRestKeyRotationService(db, config, logger, keyProvider, trustedScope);
            }

            var result = await rotation.RecoverInterruptedRotationsAsync(cancellationToken);
            if (result.UnrecoveredFailures > 0)
            {
                log.LogError(
                    "Dataset key rotation recovery left {Unrecovered} unrecovered item(s) (completed={Completed}, reverted={Reverted}); queueing tenant '{Tenant}' for retry.",
                    result.UnrecoveredFailures,
                    result.RecoveredCompleted,
                    result.RecoveredReverted,
                    tenantId ?? "<default>");
                EnqueueDeferred(tenantId);
            }
            else if (result.RecoveredCompleted > 0 || result.RecoveredReverted > 0 || result.Diagnostics.Count > 0)
            {
                log.LogInformation(
                    "Startup dataset key rotation recovery finished (completed={Completed}, reverted={Reverted}).",
                    result.RecoveredCompleted,
                    result.RecoveredReverted);
            }
        }
        catch (DatasetRotationInProgressException)
        {
            log.LogWarning(
                "Startup dataset key rotation recovery deferred because another node holds the rotation lock; will retry in background.");
            EnqueueDeferred(tenantId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Contain per-tenant recovery failures so remaining tenants still recover and the
            // Portal can start, while re-queueing the failed tenant for background retry.
            log.LogError(
                ex,
                "Dataset key rotation recovery failed for tenant '{Tenant}'; queueing for retry.",
                tenantId ?? "<default>");
            EnqueueDeferred(tenantId);
        }
    }

    private async Task RunDeferredRetriesAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                var count = _deferredTenants.Count;
                for (var i = 0; i < count; i++)
                {
                    if (!_deferredTenants.TryDequeue(out var tenantId))
                        break;
                    _deferredKeys.TryRemove(tenantId ?? string.Empty, out _);
                    try
                    {
                        using var scope = scopeFactory.CreateScope();
                        await TryRecoverSingleAsync(scope.ServiceProvider, tenantId, ct);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        log.LogError(
                            ex,
                            "Deferred dataset key rotation recovery failed for tenant '{Tenant}'; re-queueing for retry.",
                            tenantId ?? "<default>");
                        EnqueueDeferred(tenantId);
                    }
                }

                if (_deferredTenants.IsEmpty)
                    break;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Host is shutting down.
        }
    }

    private static async Task<IReadOnlyList<string>> DiscoverSharedTenantsAsync(
        PortalDbContext db,
        PortalConfig config,
        CancellationToken cancellationToken)
    {
        var tenants = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            var dbTenants = await db.Datasets
                .AsNoTracking()
                .Where(d => d.TenantId != null && d.TenantId != "")
                .Select(d => d.TenantId)
                .Distinct()
                .ToListAsync(cancellationToken);
            foreach (var raw in dbTenants)
            {
                if (TenantId.TryParse(raw, out var parsed))
                    tenants.Add(parsed.Value);
            }
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Fall through to storage directory scan below.
        }

        if (!string.IsNullOrWhiteSpace(config.DatasetRootPath) && Directory.Exists(config.DatasetRootPath))
        {
            try
            {
                foreach (var dir in Directory.EnumerateDirectories(config.DatasetRootPath))
                {
                    try
                    {
                        if (DatasetAtRestRotationStaging.IsReparsePoint(dir))
                            continue;
                        var name = Path.GetFileName(dir);
                        if (name.StartsWith('.'))
                            continue;
                        if (TenantId.TryParse(name, out var parsed))
                            tenants.Add(parsed.Value);
                    }
                    catch (Exception) when (!cancellationToken.IsCancellationRequested)
                    {
                        // Skip unreadable tenant directory entry without blocking other tenants.
                    }
                }
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                // Keep tenants discovered from the database if root enumeration fails.
            }
        }

        return tenants.OrderBy(t => t, StringComparer.Ordinal).ToArray();
    }
}
