using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace ETL_SQL.Orchestrator.Storage.Dispatch
{
    /// <summary>
    /// What the recovery sweeper may act on, read on the database clock. Each entry is only a candidate: the
    /// transition it is handed to re-reads its row under that row's lock and refuses when it no longer applies.
    /// </summary>
    internal sealed record RecoveryCandidates(
        IReadOnlyList<string> Jobs, IReadOnlyList<string> JoblessOccurrences, IReadOnlyList<string> OpenProducerSets);

    internal sealed partial class DispatchAuthorityStore
    {
        /// <summary>
        /// Record 42 §2.B recovery owner: jobs with a non-terminal attempt whose job lease has expired or been
        /// released, jobless occurrences with a non-terminal attempt whose occurrence lease has expired, and terminal
        /// attempts whose producer set is still open. Selected from the attempts, so a job or occurrence is found
        /// whether or not any schedule or client remains. At most <paramref name="limit"/> of each, oldest first.
        /// </summary>
        public async Task<DispatchOutcome<RecoveryCandidates>> ReadRecoveryCandidatesAsync(int limit, CancellationToken ct = default)
        {
            var bound = System.Math.Max(1, limit);
            return await RunAsync("READ", LockTarget.None, null, async tx =>
            {
                var jobs = await tx.QueryAsync($"""
                    SELECT a.job_id FROM dispatch_attempts a JOIN jobs j ON j.id = a.job_id
                     WHERE a.phase IN {AttemptPhases.NonTerminalSqlList}
                       AND (j.lease_owner IS NULL OR j.dd_lease_expires_us IS NULL OR j.dd_lease_expires_us <= @now)
                     GROUP BY a.job_id ORDER BY MIN(a.attempt_id) LIMIT @limit;
                    """, ("@now", tx.NowUs), ("@limit", bound)).ConfigureAwait(false);
                var occurrences = await tx.QueryAsync($"""
                    SELECT a.occurrence_id FROM dispatch_attempts a JOIN occurrences o ON o.occurrence_id = a.occurrence_id
                     WHERE a.phase IN {AttemptPhases.NonTerminalSqlList}
                       AND (o.job_id IS NULL OR o.job_id = '')
                       AND (o.lease_owner IS NULL OR o.lease_expires_us IS NULL OR o.lease_expires_us <= @now)
                     GROUP BY a.occurrence_id ORDER BY MIN(a.attempt_id) LIMIT @limit;
                    """, ("@now", tx.NowUs), ("@limit", bound)).ConfigureAwait(false);
                var openSets = await tx.QueryAsync($"""
                    SELECT attempt_id FROM dispatch_attempts
                     WHERE producer_set_closed = 0 AND phase NOT IN {AttemptPhases.NonTerminalSqlList}
                     ORDER BY attempt_id LIMIT @limit;
                    """, ("@limit", bound)).ConfigureAwait(false);
                return Decision<RecoveryCandidates>.Replay(new RecoveryCandidates(
                    jobs.Select(row => row.Str("job_id")!).ToList(),
                    occurrences.Select(row => row.Str("occurrence_id")!).ToList(),
                    openSets.Select(row => row.Str("attempt_id")!).ToList()));
            }, ct).ConfigureAwait(false);
        }
    }
}
