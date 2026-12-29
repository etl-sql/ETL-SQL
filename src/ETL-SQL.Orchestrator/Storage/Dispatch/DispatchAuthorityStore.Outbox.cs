using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace ETL_SQL.Orchestrator.Storage.Dispatch
{
    /// <summary>One published completion: the attempt that resolved its occurrence, and how it resolved.</summary>
    internal sealed record CompletionRecord(string CompletionId, string TenantKey, string? JobId, string OccurrenceId, string Status, long ResolvedAtUs);

    /// <summary>Operator view of one completion delivery currently held in Uncertain or Failed state.</summary>
    internal sealed record HeldCompletionDelivery(
        string ConsumerId,
        string CompletionId,
        string TenantKey,
        string? JobId,
        string OccurrenceId,
        string CompletionStatus,
        string DeliveryState,
        long ClaimedAtUs,
        long? CompletedAtUs);

    /// <summary>Audited operator disposition for a held completion delivery.</summary>
    internal enum HeldDeliveryResolution
    {
        ConfirmDelivered,
        ReleaseForRetry,
        Abandon
    }

    /// <summary>Completion statuses written to the outbox.</summary>
    internal static class CompletionStatuses
    {
        public const string Success = "SUCCESS";
        public const string Failure = "FAILURE";
        public const string Cancelled = "CANCELLED";
        public const string ReconciledFailed = "RECONCILED_FAILED";
        public const string ReconciledCompletedPerReceipt = "RECONCILED_COMPLETED_PER_RECEIPT";
    }

    internal sealed partial class DispatchAuthorityStore
    {
        /// <summary>Minimum time a completion stays in the outbox, even once every consumer has acknowledged it.</summary>
        internal const long CompletionRetentionUs = 7L * 24 * 3600 * 1_000_000;

        // ---- consumers ------------------------------------------------------------------------------

        /// <summary>
        /// Registers a completion consumer (for example the Portal poller). Every completion already committed is
        /// acknowledged for it in the same transaction, so it receives exactly the completions that commit after
        /// its registration, without comparing clocks: a resolution that read the clock earlier but commits later
        /// is still delivered. While it is registered, no completion it has not acknowledged is pruned.
        /// Registering an active consumer again changes nothing.
        /// </summary>
        public Task<DispatchOutcome<bool>> RegisterConsumerAsync(string consumerId, CancellationToken ct = default) =>
            RunAsync("OUTBOX-REGISTER", LockTarget.None, null, async tx =>
            {
                if (string.IsNullOrWhiteSpace(consumerId)) return Decision<bool>.Refuse(DispatchCodes.ConsumerInvalid);
                var row = await tx.SingleAsync("SELECT deregistered_at_us FROM completion_consumers WHERE consumer_id = @c;", ("@c", consumerId)).ConfigureAwait(false);
                if (row is not null)
                    return row.Long("deregistered_at_us") is null ? Decision<bool>.Accept(false) : Decision<bool>.Refuse(DispatchCodes.ConsumerDeregistered);
                await tx.ExecExactAsync(1,
                    "INSERT INTO completion_consumers (consumer_id, registered_at_us, deregistered_at_us) VALUES (@c, @now, NULL);",
                    ("@c", consumerId), ("@now", tx.NowUs)).ConfigureAwait(false);
                await tx.ExecAsync("""
                    INSERT INTO completion_acks (consumer_id, completion_id, acked_at_us)
                    SELECT @c, completion_id, @now FROM completion_outbox WHERE completion_id IS NOT NULL
                    ON CONFLICT (consumer_id, completion_id) DO NOTHING;
                    """, ("@c", consumerId), ("@now", tx.NowUs)).ConfigureAwait(false);
                return Decision<bool>.Accept(true);
            }, ct);

        /// <summary>
        /// Deregisters a consumer: an explicit, audited action. Its unacknowledged
        /// completions stop holding back pruning. A deregistered consumer ID is never reused.
        /// </summary>
        public Task<DispatchOutcome<bool>> DeregisterConsumerAsync(string consumerId, string actor, string reason, string opId, CancellationToken ct = default) =>
            RunAsync("OUTBOX-DEREGISTER", LockTarget.None, null, async tx =>
            {
                if (string.IsNullOrWhiteSpace(actor) || string.IsNullOrWhiteSpace(reason)) return Decision<bool>.Refuse(DispatchCodes.AcknowledgementRequired);
                var rows = await tx.ExecAsync(
                    "UPDATE completion_consumers SET deregistered_at_us = @now WHERE consumer_id = @c AND deregistered_at_us IS NULL;",
                    ("@now", tx.NowUs), ("@c", consumerId)).ConfigureAwait(false);
                if (rows == 0) return Decision<bool>.Refuse(DispatchCodes.ConsumerNotRegistered);
                await AppendDispositionAsync(tx, opId, "OUTBOX-DEREGISTER", null, null, null, actor, reason, null, "consumer=" + consumerId).ConfigureAwait(false);
                return Decision<bool>.Accept(true);
            }, ct);

        // ---- consumption ----------------------------------------------------------------------------

        /// <summary>
        /// The consumer's deliverable, unacknowledged completions, oldest first, excluding unverified
        /// statuses and entries durably held as uncertain/failed so they cannot starve later completions.
        /// Also returns the count of unverified skipped completions and durably held deliveries.
        /// </summary>
        internal Task<DispatchOutcome<(IReadOnlyList<CompletionRecord> Records, int SkippedUnverified, int HeldCount)>> ReadDeliverableUnacknowledgedAsync(
            string consumerId, int limit = 100, CancellationToken ct = default) =>
            RunAsync("OUTBOX-READ-DELIVERABLE", LockTarget.None, null, async tx =>
            {
                if (await CountAsync(tx, "SELECT COUNT(*) FROM completion_consumers WHERE consumer_id = @c AND deregistered_at_us IS NULL;",
                        ("@c", consumerId)).ConfigureAwait(false) == 0)
                    return Decision<(IReadOnlyList<CompletionRecord>, int, int)>.Refuse(DispatchCodes.ConsumerNotRegistered);

                var skipped = await CountAsync(tx, """
                    SELECT COUNT(*) FROM completion_outbox o
                     WHERE NOT EXISTS (SELECT 1 FROM completion_acks a WHERE a.consumer_id = @c AND a.completion_id = o.completion_id)
                       AND o.status NOT IN ('SUCCESS', 'FAILURE', 'CANCELLED', 'RECONCILED_FAILED', 'RECONCILED_COMPLETED_PER_RECEIPT');
                    """, ("@c", consumerId)).ConfigureAwait(false);

                var held = (int)await CountAsync(tx, """
                    SELECT COUNT(*) FROM completion_outbox o
                      JOIN notification_deliveries nd
                        ON nd.attempt_id = o.completion_id
                       AND nd.notification_id = 'completion-delivery'
                       AND nd.recipient = @c
                     WHERE NOT EXISTS (SELECT 1 FROM completion_acks a WHERE a.consumer_id = @c AND a.completion_id = o.completion_id)
                       AND nd.state IN ('Uncertain', 'Failed');
                    """, ("@c", consumerId)).ConfigureAwait(false);

                var rows = await tx.QueryAsync("""
                    SELECT o.completion_id, o.tenant_key, o.job_id, o.occurrence_id, o.status, o.resolved_at_us
                      FROM completion_outbox o
                     WHERE NOT EXISTS (SELECT 1 FROM completion_acks a WHERE a.consumer_id = @c AND a.completion_id = o.completion_id)
                       AND o.status IN ('SUCCESS', 'FAILURE', 'CANCELLED', 'RECONCILED_FAILED', 'RECONCILED_COMPLETED_PER_RECEIPT')
                       AND NOT EXISTS (
                           SELECT 1 FROM notification_deliveries nd
                            WHERE nd.attempt_id = o.completion_id
                              AND nd.notification_id = 'completion-delivery'
                              AND nd.recipient = @c
                              AND nd.state IN ('Sending', 'Uncertain', 'Failed'))
                     ORDER BY o.resolved_at_us, o.completion_id
                     LIMIT @limit;
                    """, ("@c", consumerId), ("@limit", limit)).ConfigureAwait(false);

                var list = new List<CompletionRecord>(rows.Count);
                foreach (var r in rows)
                    list.Add(new CompletionRecord(r.Str("completion_id")!, r.Str("tenant_key")!, r.Str("job_id"), r.Str("occurrence_id")!,
                        r.Str("status")!, r.LongOr("resolved_at_us", 0)));
                return Decision<(IReadOnlyList<CompletionRecord>, int, int)>.Replay((list, (int)skipped, held));
            }, ct);

        /// <summary>
        /// Lists unacknowledged completion deliveries held in Uncertain or Failed state.
        /// Active <c>Sending</c> claims are excluded across every store instance and process at the
        /// shared database boundary; operators recover a confirmed lost sender via
        /// <see cref="AttestCompletionDeliverySenderLostAsync"/> or the abandonment sweep.
        /// Uses separate SQL branches so PostgreSQL never sees an untyped NULL parameter (42P08).
        /// </summary>
        internal Task<DispatchOutcome<IReadOnlyList<HeldCompletionDelivery>>> ListHeldCompletionDeliveriesAsync(
            string? consumerId = null, int limit = 100, CancellationToken ct = default) =>
            RunAsync("OUTBOX-DELIVERY-LIST-HELD", LockTarget.None, null, async tx =>
            {
                var rows = consumerId is null
                    ? await tx.QueryAsync("""
                        SELECT nd.recipient, nd.attempt_id, o.tenant_key, o.job_id, o.occurrence_id,
                               o.status, nd.state, nd.claimed_at_us, nd.completed_at_us
                          FROM notification_deliveries nd
                          JOIN completion_outbox o ON o.completion_id = nd.attempt_id
                         WHERE nd.notification_id = 'completion-delivery'
                           AND nd.state IN ('Uncertain', 'Failed')
                           AND NOT EXISTS (
                               SELECT 1 FROM completion_acks a
                                WHERE a.consumer_id = nd.recipient AND a.completion_id = nd.attempt_id)
                         ORDER BY nd.claimed_at_us, nd.attempt_id
                         LIMIT @limit;
                        """, ("@limit", limit)).ConfigureAwait(false)
                    : await tx.QueryAsync("""
                        SELECT nd.recipient, nd.attempt_id, o.tenant_key, o.job_id, o.occurrence_id,
                               o.status, nd.state, nd.claimed_at_us, nd.completed_at_us
                          FROM notification_deliveries nd
                          JOIN completion_outbox o ON o.completion_id = nd.attempt_id
                         WHERE nd.notification_id = 'completion-delivery'
                           AND nd.state IN ('Uncertain', 'Failed')
                           AND nd.recipient = @c
                           AND NOT EXISTS (
                               SELECT 1 FROM completion_acks a
                                WHERE a.consumer_id = nd.recipient AND a.completion_id = nd.attempt_id)
                         ORDER BY nd.claimed_at_us, nd.attempt_id
                         LIMIT @limit;
                        """, ("@c", consumerId), ("@limit", limit)).ConfigureAwait(false);

                var list = new List<HeldCompletionDelivery>(rows.Count);
                foreach (var r in rows)
                {
                    list.Add(new HeldCompletionDelivery(
                        r.Str("recipient")!,
                        r.Str("attempt_id")!,
                        r.Str("tenant_key")!,
                        r.Str("job_id"),
                        r.Str("occurrence_id")!,
                        r.Str("status")!,
                        r.Str("state")!,
                        r.LongOr("claimed_at_us", 0),
                        r.Long("completed_at_us")));
                }
                return Decision<IReadOnlyList<HeldCompletionDelivery>>.Replay(list);
            }, ct);

        /// <summary>
        /// Audited operator attestation that a sender holding a <c>Sending</c> completion claim
        /// has been confirmed lost. Atomically transitions the claim to <c>Uncertain</c> (without
        /// allowing automatic replay) so it becomes visible for explicit settlement.
        /// </summary>
        internal Task<DispatchOutcome<bool>> AttestCompletionDeliverySenderLostAsync(
            string consumerId, string completionId, string actor, string reason, string operationId,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(actor) || string.IsNullOrWhiteSpace(reason) || string.IsNullOrWhiteSpace(operationId))
                return Task.FromResult(new DispatchOutcome<bool>(DispatchOutcomeKind.Refused, false, DispatchCodes.AcknowledgementRequired, null));
            if (string.IsNullOrWhiteSpace(consumerId) || string.IsNullOrWhiteSpace(completionId))
                return Task.FromResult(new DispatchOutcome<bool>(DispatchOutcomeKind.Refused, false, DispatchCodes.ConsumerInvalid, null));

            return RunAsync("OUTBOX-DELIVERY-ATTEST-LOST", LockTarget.None, null, async tx =>
            {
                var updated = await tx.ExecAsync("""
                    UPDATE notification_deliveries
                       SET state = 'Uncertain', completed_at_us = @now
                     WHERE attempt_id = @id AND notification_id = 'completion-delivery'
                       AND recipient = @c AND state = 'Sending';
                    """, ("@now", tx.NowUs), ("@id", completionId), ("@c", consumerId)).ConfigureAwait(false);
                if (updated == 0)
                    return Decision<bool>.Refuse(DispatchCodes.NotFound);

                await AppendDispositionAsync(
                    tx, operationId, "OUTBOX-DELIVERY-ATTEST-LOST", null, completionId, null, actor, reason,
                    null, $"consumer={consumerId};prior=Sending;next=Uncertain").ConfigureAwait(false);
                return Decision<bool>.Accept(true);
            }, ct);
        }

        /// <summary>
        /// Applies an audited operator disposition to one held completion delivery: confirms it as
        /// delivered, abandons it without resending, or deletes the held claim to authorize a retry.
        /// Refuses settlement while the delivery claim is in <c>Sending</c> state across every
        /// store instance and process at the shared database boundary.
        /// </summary>
        internal Task<DispatchOutcome<bool>> SettleHeldCompletionDeliveryAsync(
            string consumerId, string completionId, HeldDeliveryResolution resolution,
            string actor, string reason, string operationId, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(actor) || string.IsNullOrWhiteSpace(reason) || string.IsNullOrWhiteSpace(operationId))
                return Task.FromResult(new DispatchOutcome<bool>(DispatchOutcomeKind.Refused, false, DispatchCodes.AcknowledgementRequired, null));
            if (string.IsNullOrWhiteSpace(consumerId) || string.IsNullOrWhiteSpace(completionId))
                return Task.FromResult(new DispatchOutcome<bool>(DispatchOutcomeKind.Refused, false, DispatchCodes.ConsumerInvalid, null));

            return RunAsync("OUTBOX-DELIVERY-SETTLE", LockTarget.None, null, async tx =>
            {
                var held = await tx.SingleAsync("""
                    SELECT state FROM notification_deliveries
                     WHERE attempt_id = @id AND notification_id = 'completion-delivery'
                       AND recipient = @c AND state IN ('Sending', 'Uncertain', 'Failed');
                    """, ("@id", completionId), ("@c", consumerId)).ConfigureAwait(false);
                if (held is null)
                    return Decision<bool>.Refuse(DispatchCodes.NotFound);

                var priorState = held.Str("state");
                if (string.Equals(priorState, "Sending", StringComparison.Ordinal))
                    return Decision<bool>.Refuse(DispatchCodes.ProducersOutstanding);

                switch (resolution)
                {
                    case HeldDeliveryResolution.ConfirmDelivered:
                        await tx.ExecExactAsync(1, """
                            UPDATE notification_deliveries
                               SET state = 'Sent', completed_at_us = @now
                             WHERE attempt_id = @id AND notification_id = 'completion-delivery'
                               AND recipient = @c AND state IN ('Uncertain', 'Failed');
                            """, ("@now", tx.NowUs), ("@id", completionId), ("@c", consumerId)).ConfigureAwait(false);
                        await tx.ExecAsync("""
                            INSERT INTO completion_acks (consumer_id, completion_id, acked_at_us) VALUES (@c, @id, @now)
                            ON CONFLICT (consumer_id, completion_id) DO NOTHING;
                            """, ("@c", consumerId), ("@id", completionId), ("@now", tx.NowUs)).ConfigureAwait(false);
                        break;
                    case HeldDeliveryResolution.Abandon:
                        await tx.ExecExactAsync(1, """
                            UPDATE notification_deliveries
                               SET state = 'Abandoned', completed_at_us = @now
                             WHERE attempt_id = @id AND notification_id = 'completion-delivery'
                               AND recipient = @c AND state IN ('Uncertain', 'Failed');
                            """, ("@now", tx.NowUs), ("@id", completionId), ("@c", consumerId)).ConfigureAwait(false);
                        await tx.ExecAsync("""
                            INSERT INTO completion_acks (consumer_id, completion_id, acked_at_us) VALUES (@c, @id, @now)
                            ON CONFLICT (consumer_id, completion_id) DO NOTHING;
                            """, ("@c", consumerId), ("@id", completionId), ("@now", tx.NowUs)).ConfigureAwait(false);
                        break;
                    case HeldDeliveryResolution.ReleaseForRetry:
                        await tx.ExecExactAsync(1, """
                            DELETE FROM notification_deliveries
                             WHERE attempt_id = @id AND notification_id = 'completion-delivery'
                               AND recipient = @c AND state IN ('Uncertain', 'Failed');
                            """, ("@id", completionId), ("@c", consumerId)).ConfigureAwait(false);
                        break;
                    default:
                        return Decision<bool>.Refuse(DispatchCodes.WrongTarget);
                }

                await AppendDispositionAsync(
                    tx, operationId, "OUTBOX-DELIVERY-SETTLE", null, completionId, null, actor, reason,
                    null, $"consumer={consumerId};resolution={resolution};prior={priorState}").ConfigureAwait(false);
                return Decision<bool>.Accept(true);
            }, ct);
        }

        /// <summary>
        /// Durably claims delivery intent for one completion before invoking the downstream transport.
        /// Inserts state <c>Sending</c> so no store instance or process can list, settle, or resend
        /// the delivery while the claim is live, and a crash never causes an automatic resend.
        /// </summary>
        internal Task<DispatchOutcome<(bool Claimed, string State)>> ClaimCompletionDeliveryAsync(
            string consumerId, string completionId, CancellationToken ct = default) =>
            RunAsync("OUTBOX-DELIVERY-CLAIM", LockTarget.None, null, async tx =>
            {
                var inserted = await tx.ExecAsync("""
                    INSERT INTO notification_deliveries (attempt_id, notification_id, recipient, state, claimed_at_us, completed_at_us)
                    VALUES (@id, 'completion-delivery', @c, 'Sending', @now, NULL)
                    ON CONFLICT (attempt_id, notification_id, recipient) DO NOTHING;
                    """, ("@id", completionId), ("@c", consumerId), ("@now", tx.NowUs)).ConfigureAwait(false);
                if (inserted == 1)
                    return Decision<(bool, string)>.Accept((true, "Sending"));

                var existing = await tx.SingleAsync("""
                    SELECT state FROM notification_deliveries
                     WHERE attempt_id = @id AND notification_id = 'completion-delivery' AND recipient = @c;
                    """, ("@id", completionId), ("@c", consumerId)).ConfigureAwait(false);
                return Decision<(bool, string)>.Replay((false, existing?.Str("state") ?? "Uncertain"));
            }, ct);

        /// <summary>
        /// Records the terminal state (<c>Sent</c>, <c>Uncertain</c>, or <c>Failed</c>) of a claimed
        /// completion delivery, conditional on state still being <c>Sending</c> so a late sender
        /// cannot overwrite a delivery already moved to <c>Uncertain</c> or settled by an operator.
        /// </summary>
        internal Task<DispatchOutcome<bool>> MarkCompletionDeliveryStateAsync(
            string consumerId, string completionId, string state, CancellationToken ct = default) =>
            RunAsync("OUTBOX-DELIVERY-MARK", LockTarget.None, null, async tx =>
            {
                var updated = await tx.ExecAsync("""
                    UPDATE notification_deliveries
                       SET state = @state, completed_at_us = @now
                     WHERE attempt_id = @id AND notification_id = 'completion-delivery'
                       AND recipient = @c AND state = 'Sending';
                    """, ("@state", state), ("@now", tx.NowUs), ("@id", completionId), ("@c", consumerId)).ConfigureAwait(false);
                return Decision<bool>.Accept(updated == 1);
            }, ct);

        /// <summary>
        /// The consumer's unacknowledged completions, oldest first. Selection is
        /// by acknowledgement, never by a sequence cursor: a completion that commits late is still returned,
        /// because nothing advances past it.
        /// </summary>
        public Task<DispatchOutcome<IReadOnlyList<CompletionRecord>>> ReadUnacknowledgedAsync(string consumerId, int limit = 100, CancellationToken ct = default) =>
            RunAsync("OUTBOX-READ", LockTarget.None, null, async tx =>
            {
                if (await CountAsync(tx, "SELECT COUNT(*) FROM completion_consumers WHERE consumer_id = @c AND deregistered_at_us IS NULL;",
                        ("@c", consumerId)).ConfigureAwait(false) == 0)
                    return Decision<IReadOnlyList<CompletionRecord>>.Refuse(DispatchCodes.ConsumerNotRegistered);
                var rows = await tx.QueryAsync("""
                    SELECT o.completion_id, o.tenant_key, o.job_id, o.occurrence_id, o.status, o.resolved_at_us
                      FROM completion_outbox o
                     WHERE NOT EXISTS (SELECT 1 FROM completion_acks a WHERE a.consumer_id = @c AND a.completion_id = o.completion_id)
                     ORDER BY o.resolved_at_us, o.completion_id
                     LIMIT @limit;
                    """, ("@c", consumerId), ("@limit", limit)).ConfigureAwait(false);
                var list = new List<CompletionRecord>(rows.Count);
                foreach (var r in rows)
                    list.Add(new CompletionRecord(r.Str("completion_id")!, r.Str("tenant_key")!, r.Str("job_id"), r.Str("occurrence_id")!,
                        r.Str("status")!, r.LongOr("resolved_at_us", 0)));
                return Decision<IReadOnlyList<CompletionRecord>>.Replay(list);
            }, ct);

        /// <summary>
        /// Records that the consumer has committed its own handling of a completion. Call it only after the
        /// consumer's ledger commit. Acknowledging again is harmless; an unknown completion is refused.
        /// </summary>
        public Task<DispatchOutcome<bool>> AcknowledgeAsync(string consumerId, string completionId, CancellationToken ct = default) =>
            RunAsync("OUTBOX-ACK", LockTarget.None, null, async tx =>
            {
                if (await CountAsync(tx, "SELECT COUNT(*) FROM completion_consumers WHERE consumer_id = @c AND deregistered_at_us IS NULL;",
                        ("@c", consumerId)).ConfigureAwait(false) == 0)
                    return Decision<bool>.Refuse(DispatchCodes.ConsumerNotRegistered);
                if (await CountAsync(tx, "SELECT COUNT(*) FROM completion_outbox WHERE completion_id = @id;", ("@id", completionId)).ConfigureAwait(false) == 0)
                    return Decision<bool>.Refuse(DispatchCodes.NotFound);
                var rows = await tx.ExecAsync("""
                    INSERT INTO completion_acks (consumer_id, completion_id, acked_at_us) VALUES (@c, @id, @now)
                    ON CONFLICT (consumer_id, completion_id) DO NOTHING;
                    """, ("@c", consumerId), ("@id", completionId), ("@now", tx.NowUs)).ConfigureAwait(false);
                return Decision<bool>.Accept(rows == 1);
            }, ct);

        /// <summary>
        /// Deletes completions past their retention that every registered consumer has acknowledged (registration
        /// acknowledges what was already committed), then the acknowledgements of deleted completions.
        /// </summary>
        public Task<DispatchOutcome<int>> PruneCompletionsAsync(CancellationToken ct = default) =>
            RunAsync("OUTBOX-PRUNE", LockTarget.None, null, async tx =>
            {
                var deleted = await tx.ExecAsync("""
                    DELETE FROM completion_outbox
                     WHERE retain_until_us <= @now
                       AND NOT EXISTS (
                           SELECT 1 FROM completion_consumers c
                            WHERE c.deregistered_at_us IS NULL
                              AND NOT EXISTS (SELECT 1 FROM completion_acks a
                                               WHERE a.consumer_id = c.consumer_id AND a.completion_id = completion_outbox.completion_id));
                    """, ("@now", tx.NowUs)).ConfigureAwait(false);
                await tx.ExecAsync(
                    "DELETE FROM completion_acks WHERE NOT EXISTS (SELECT 1 FROM completion_outbox o WHERE o.completion_id = completion_acks.completion_id);").ConfigureAwait(false);
                return Decision<int>.Accept(deleted);
            }, ct);

        // ---- publication ----------------------------------------------------------------------------

        /// <summary>
        /// Writes the completion of a resolved occurrence in the resolution transaction.
        /// Keyed by the resolving attempt, so a repeated resolution cannot publish twice.
        /// </summary>
        private static Task PublishCompletionAsync(DispatchTx tx, string occurrenceId, string attemptId, string status) =>
            tx.ExecAsync("""
                INSERT INTO completion_outbox (completion_id, tenant_key, job_id, occurrence_id, status, resolved_at_us, retain_until_us)
                SELECT a.attempt_id, a.tenant_key, a.job_id, a.occurrence_id, @status, @now, @until
                  FROM dispatch_attempts a WHERE a.attempt_id = @a AND a.occurrence_id = @o
                ON CONFLICT (completion_id) DO NOTHING;
                """, ("@status", status), ("@now", tx.NowUs), ("@until", tx.NowUs + CompletionRetentionUs), ("@a", attemptId), ("@o", occurrenceId));

        /// <summary>
        /// Which resolutions publish (records 42 §2.A item 9, 42a §4). A held (AMBIGUOUS) occurrence publishes
        /// nothing until its disposition; a supersession by reconciliation publishes nothing.
        /// </summary>
        internal static string? CompletionStatusFor(string resolution) => resolution switch
        {
            AttemptPhases.Succeeded => CompletionStatuses.Success,
            AttemptPhases.Failed or AttemptPhases.Rejected => CompletionStatuses.Failure,
            "CLOSED_UNDELIVERED:CANCELLED" => CompletionStatuses.Cancelled,
            "SUPERSEDED_BY_RECONCILIATION" or "CLOSED_UNDELIVERED:SUPERSEDED_BY_RECONCILIATION" => null,
            _ when resolution.StartsWith("CLOSED_UNDELIVERED:", StringComparison.Ordinal) => CompletionStatuses.Failure,
            _ => null,
        };
    }
}
