using System.Threading;
using System.Threading.Tasks;

namespace ETL_SQL.Orchestrator.Storage.Dispatch
{
    /// <summary>What the store knows of one remote attempt, read under its lock.</summary>
    internal sealed record RemoteAttemptState(
        string AttemptId, string OccurrenceId, string TenantKey, string? AdhocKind, string? OccurrenceLeaseOwner, string Phase,
        ScriptBinding Script, string? ProducerKind, string? ProducerHandle, string? ProducerIncarnation);

    internal sealed partial class DispatchAuthorityStore
    {
        /// <summary>
        /// Renews a jobless occurrence's lease for its owner, within its tenant. It is refused once the lease has
        /// expired on the database clock: recovery (T8) may already have run, so an expired owner never gets it back.
        /// </summary>
        public async Task<DispatchOutcome<bool>> RenewOccurrenceLeaseAsync(
            string occurrenceId, string tenantKey, string owner, long durationUs, CancellationToken ct = default)
        {
            return await RunAsync("OCC-LEASE-RENEW", LockTarget.Occurrence(occurrenceId), null, async tx =>
            {
                var rows = await tx.ExecAsync("""
                    UPDATE occurrences SET lease_expires_us = @until
                     WHERE occurrence_id = @o AND tenant_key = @t AND (job_id IS NULL OR job_id = '')
                       AND lease_owner = @owner AND lease_expires_us > @now;
                    """, ("@until", tx.NowUs + durationUs), ("@o", occurrenceId), ("@t", tenantKey), ("@owner", owner), ("@now", tx.NowUs)).ConfigureAwait(false);
                return rows == 1 ? Decision<bool>.Accept(true) : Decision<bool>.Refuse(DispatchCodes.LeaseNotHeld);
            }, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Reads a jobless attempt with its occurrence and, when one is named, one of its producers. Used by the
        /// remote admission service to check that a caller is the attempt's lease owner and that a report names the
        /// invocation the grant was bound to.
        /// </summary>
        public async Task<DispatchOutcome<RemoteAttemptState>> ReadRemoteAttemptAsync(
            string attemptId, string? producerId, CancellationToken ct = default)
        {
            return await RunAsync("READ", LockTarget.None, null, async tx =>
            {
                var row = await tx.SingleAsync("""
                    SELECT a.attempt_id, a.occurrence_id, a.tenant_key, a.phase, a.script_sha256, a.script_length, a.executor_kind, o.adhoc_kind, o.lease_owner, o.job_id
                      FROM dispatch_attempts a JOIN occurrences o ON o.occurrence_id = a.occurrence_id
                     WHERE a.attempt_id = @a;
                    """, ("@a", attemptId)).ConfigureAwait(false);
                if (row is null || !string.IsNullOrEmpty(row.Str("job_id"))) return Decision<RemoteAttemptState>.Refuse(DispatchCodes.NotFound);
                string? kind = null, handle = null, incarnation = null;
                if (producerId is not null)
                {
                    var producer = await tx.SingleAsync("SELECT producer_kind, handle, node_incarnation FROM producers WHERE producer_id = @p AND attempt_id = @a;",
                        ("@p", producerId), ("@a", attemptId)).ConfigureAwait(false);
                    if (producer is null) return Decision<RemoteAttemptState>.Refuse(DispatchCodes.NotFound);
                    kind = producer.Str("producer_kind");
                    handle = producer.Str("handle");
                    incarnation = producer.Str("node_incarnation");
                }
                return Decision<RemoteAttemptState>.Replay(new RemoteAttemptState(
                    row.Str("attempt_id")!, row.Str("occurrence_id")!, row.Str("tenant_key")!, row.Str("adhoc_kind"), row.Str("lease_owner"),
                    row.Str("phase")!, new ScriptBinding(row.Str("script_sha256")!, row.LongOr("script_length", 0), row.Str("executor_kind")!),
                    kind, handle, incarnation));
            }, ct).ConfigureAwait(false);
        }
    }
}
