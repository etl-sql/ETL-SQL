using System;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Data;
using ETL_SQL.Orchestrator.Scheduling;
using Microsoft.Extensions.Logging;

namespace ETL_SQL.Orchestrator.Storage.Dispatch;

/// <summary>What one sweep did. <see cref="Swept"/> is false when another node held the maintenance lock.</summary>
internal sealed record SweepReport(
    bool Swept, int JobsRecovered, int OccurrencesRecovered, int AttemptsRecovered, int ProducerSetsClosed, int Faults,
    int NotificationClaimsAbandoned = 0);

/// <summary>
/// Record 42 §2.B recovery owner. It runs on every DD node, under the maintenance cluster lock, once per interval.
/// Each sweep, in order:
/// <list type="number">
/// <item>T8 for every job, and every jobless occurrence, that has a non-terminal attempt and whose lease has expired
/// on the database clock, whether or not any schedule or client remains. An unauthorized attempt closes undelivered
/// (retryable); an authorized one becomes AMBIGUOUS with a hold.</item>
/// <item>RET is re-evaluated for terminal attempts whose producer set is still open: T-PC closes the set only when
/// every producer is retired and its remote side settled or attested.</item>
/// <item>A notification delivery claimed more than <see cref="NotificationClaimAbandonedAfter"/> ago and never
/// recorded becomes Uncertain: its sender died while sending. It is never re-sent.</item>
/// </list>
/// It records no retirement of its own. R-b (incarnation proof) needs, per executor, proof that a dead
/// incarnation's children died with it or can be enumerated by its successor. Until that is
/// established, producers stay for R-a, R-c or an operator's T10-A. Each transition re-reads its row under its lock,
/// so a candidate that no longer applies is simply refused. Dormant: no service hosts it.
/// </summary>
internal sealed class DispatchRecoverySweeper(
    DispatchAuthorityStore store, IClusterLockStore locks, string nodeOwner, ILogger logger, int batchLimit = 100)
{
    /// <summary>The maintenance cluster lock, shared with the scheduler's history maintenance.</summary>
    public const string LockName = SchedulerService.MaintenanceLockName;

    /// <summary>The T8 reason the sweeper records.</summary>
    public const string RecoveryReason = "LEASE_EXPIRED_SWEPT";

    /// <summary>
    /// How long a delivery claim may stay open before it is taken as abandoned. Far longer than any transport
    /// timeout, so a send still in progress is not relabelled; the label never permits a re-send either way.
    /// </summary>
    public static readonly TimeSpan NotificationClaimAbandonedAfter = TimeSpan.FromHours(1);

    /// <summary>
    /// The sweeper's own lock owner, distinct from the scheduler's maintenance owner on the same node, so the sweeper
    /// can never release a lock that the history maintenance holds.
    /// </summary>
    private readonly string _owner = nodeOwner + "#dd-recovery-sweeper";

    /// <summary>Sweeps once every <paramref name="interval"/> until cancelled.</summary>
    public async Task RunAsync(TimeSpan interval, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await SweepOnceAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The next sweep repeats the work; every transition it drives is idempotent under its lock.
                logger.LogError(ex, "Dispatch recovery sweep failed; it runs again next interval.");
            }

            try
            {
                await Task.Delay(interval, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>One sweep, or nothing when another node holds the maintenance lock.</summary>
    public async Task<SweepReport> SweepOnceAsync(CancellationToken cancellationToken = default)
    {
        if (!await locks.TryAcquireLockAsync(LockName, _owner, TimeSpan.FromMinutes(2)).ConfigureAwait(false))
            return new(false, 0, 0, 0, 0, 0);

        try
        {
            var read = await store.ReadRecoveryCandidatesAsync(batchLimit, cancellationToken).ConfigureAwait(false);
            if (read.Kind != DispatchOutcomeKind.Replayed || read.Value is not { } candidates)
            {
                logger.LogWarning("Dispatch recovery sweep could not read its candidates ({Outcome}).", read.Kind);
                return new(true, 0, 0, 0, 0, 1);
            }

            int jobs = 0, occurrences = 0, attempts = 0, closed = 0, faults = 0;
            foreach (var jobId in candidates.Jobs)
            {
                var outcome = await store.RecoverJobAsync(jobId, RecoveryReason, cancellationToken).ConfigureAwait(false);
                if (outcome.Kind == DispatchOutcomeKind.Acknowledged) { jobs++; attempts += outcome.Value; }
                else if (IsFault(outcome.Kind)) faults++;
            }

            foreach (var occurrenceId in candidates.JoblessOccurrences)
            {
                var outcome = await store.RecoverOccurrenceAsync(occurrenceId, RecoveryReason, cancellationToken).ConfigureAwait(false);
                if (outcome.Kind == DispatchOutcomeKind.Acknowledged) { occurrences++; attempts += outcome.Value; }
                else if (IsFault(outcome.Kind)) faults++;
            }

            foreach (var attemptId in candidates.OpenProducerSets)
            {
                var outcome = await store.CloseProducerSetAsync(attemptId, cancellationToken).ConfigureAwait(false);
                if (outcome is { Kind: DispatchOutcomeKind.Acknowledged, Value: true }) closed++;
                else if (IsFault(outcome.Kind)) faults++;
            }

            var abandoned = 0;
            var marked = await store.MarkAbandonedNotificationClaimsAsync(
                (long)NotificationClaimAbandonedAfter.TotalMicroseconds, batchLimit, cancellationToken).ConfigureAwait(false);
            if (marked.Kind == DispatchOutcomeKind.Acknowledged) abandoned = marked.Value;
            else faults++;

            if (faults > 0)
                logger.LogWarning("Dispatch recovery sweep: {Faults} transitions had no settled outcome; the next sweep retries them.", faults);
            return new(true, jobs, occurrences, attempts, closed, faults, abandoned);
        }
        finally
        {
            await locks.ReleaseLockAsync(LockName, _owner).ConfigureAwait(false);
        }
    }

    /// <summary>A refusal is a settled answer (the row no longer qualifies); anything without a settled outcome is a fault.</summary>
    private static bool IsFault(DispatchOutcomeKind kind) =>
        kind is not (DispatchOutcomeKind.Acknowledged or DispatchOutcomeKind.Refused or DispatchOutcomeKind.Replayed);
}
