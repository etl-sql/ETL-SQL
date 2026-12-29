using ETL_SQL.Core.Observability;
using ETL_SQL.Portal.Data;

namespace ETL_SQL.Portal.Services;

/// <summary>Periodically removes dataset files that were replaced longer ago than the retention period.</summary>
public sealed class DatasetFileMaintenanceService(
    IServiceScopeFactory scopeFactory,
    PortalConfig config,
    TimeProvider clock,
    ILogger<DatasetFileMaintenanceService> log) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, clock);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
                await RunOnceAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
    }

    private async Task RunOnceAsync(CancellationToken ct)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        using var activity = BackgroundServiceObservability.StartRun("portal", "dataset-file-maintenance", "sweep");
        var status = "success";
        try
        {
            using var scope = scopeFactory.CreateScope();
            var removed = await DatasetFileVersions.SweepAsync(
                scope.ServiceProvider.GetRequiredService<PortalDbContext>(),
                config, clock.GetUtcNow().UtcDateTime, log, ct);
            BackgroundServiceObservability.SetRowsProcessed(activity, removed);
            if (removed > 0)
                log.LogInformation("Removed {Count} replaced dataset files.", removed);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            status = "failure";
            log.LogWarning(ex, "Removing replaced dataset files failed; it is tried again later.");
        }
        finally
        {
            BackgroundServiceObservability.CompleteRun(
                activity, "portal", "dataset-file-maintenance", "sweep", status, watch.ElapsedMilliseconds);
        }
    }
}
