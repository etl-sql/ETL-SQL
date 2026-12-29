using System.Data.Common;
using Microsoft.Extensions.Logging;

namespace ETL_SQL.Orchestrator.Storage.Dispatch;

/// <summary>Timing health only. No authority is granted by a successful check.</summary>
internal sealed record ColdDispatchPreflight(ColdTimingAssessment Assessment, TimeSpan CommitAllowance)
{
    internal bool Healthy => Assessment.Timing is not null;

    internal static async Task<ColdDispatchPreflight> CheckAsync(DispatchStoreProvider provider,
        TimeSpan lease, TimeSpan startup, TimeSpan gate, TimeSpan delivery, ILogger logger, CancellationToken ct)
    {
        var allowance = TimeSpan.Zero;
        try
        {
            await using var connection = await provider.OpenAsync(ct).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = provider.Kind switch
            {
                DispatchProviderKind.Sqlite => "PRAGMA busy_timeout;",
                DispatchProviderKind.Postgres => "SELECT setting::bigint FROM pg_settings WHERE name = 'lock_timeout' AND unit = 'ms';",
                _ => throw new InvalidOperationException("Unsupported dispatch store.")
            };
            if (command.CommandTimeout > 0 && await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is long wait)
                allowance = Estimate(command.CommandTimeout, wait);
        }
        catch (Exception ex) when (ex is DispatchStoreSelfCheckException or DbException or InvalidOperationException or TimeoutException
            or ArgumentException or OverflowException or FormatException or IOException)
        {
            // Provider errors may contain private connection details.
            allowance = TimeSpan.Zero;
        }

        ct.ThrowIfCancellationRequested();
        var assessment = allowance > TimeSpan.Zero
            ? ColdTiming.Assess(lease, allowance, startup, gate, delivery)
            : new ColdTimingAssessment(null, "provider");
        if (assessment.Refusal is { } reason)
            logger.LogWarning("{Reason} constraint {Constraint}, lease {Lease}, commit {Commit}, startup {Startup}, gate {Gate}, delivery {Delivery}",
                reason, assessment.FailedConstraint, lease, allowance, startup, gate, delivery);
        return new(assessment, allowance);
    }

    // Scheduling estimate only. With no separate lock timer the command timeout still applies.
    internal static TimeSpan Estimate(int commandSeconds, long lockMilliseconds)
    {
        if (commandSeconds <= 0 || lockMilliseconds < 0 ||
            lockMilliseconds > (TimeSpan.MaxValue.Ticks - commandSeconds * TimeSpan.TicksPerSecond) / TimeSpan.TicksPerMillisecond)
            return TimeSpan.Zero;
        return TimeSpan.FromTicks(commandSeconds * TimeSpan.TicksPerSecond + lockMilliseconds * TimeSpan.TicksPerMillisecond);
    }
}
