using System;
using System.Threading;
using System.Threading.Tasks;

namespace ETL_SQL.Orchestrator.Storage.Dispatch
{
    /// <summary>States of one notification delivery.</summary>
    internal static class NotificationDeliveryStates
    {
        public const string Claimed = "Claimed";
        public const string Sent = "Sent";
        public const string Uncertain = "Uncertain";
    }

    internal sealed partial class DispatchAuthorityStore
    {
        /// <summary>
        /// The causal-delivery claim: a final authorizing transition, so it
        /// checks activation, suspension, authority generation and store identity like any other. One delivery is
        /// keyed by <c>(attempt, notification, recipient)</c> and is claimed at most once: an existing row in any
        /// state (Claimed, Sent or Uncertain) refuses the claim, so nothing is ever re-sent automatically. Only a
        /// terminal attempt has a completion to notify about.
        /// </summary>
        public async Task<DispatchOutcome<bool>> ClaimNotificationDeliveryAsync(
            string attemptId, string notificationId, string recipient, DispatchNode node, CancellationToken ct = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(notificationId);
            ArgumentException.ThrowIfNullOrWhiteSpace(recipient);
            var lookup = await TargetOfAttemptAsync(attemptId, ct).ConfigureAwait(false);
            if (lookup.Kind != DispatchOutcomeKind.Replayed) return ForwardFailure<LockTarget, bool>(lookup);
            var target = lookup.Value;
            return await RunAsync("T-ND", target, new AuthorityRequirement(node, ActivationLevels.As1), async tx =>
            {
                var attempt = await ReadAttemptAsync(tx, attemptId).ConfigureAwait(false);
                if (attempt is null) return Decision<bool>.Refuse(DispatchCodes.NotFound);
                if (!AttemptPhases.IsTerminal(attempt.Str("phase"))) return Decision<bool>.Refuse(DispatchCodes.AttemptNotTerminal);
                if (await CountAsync(tx, """
                        SELECT COUNT(*) FROM notification_deliveries
                         WHERE attempt_id = @a AND notification_id = @n AND recipient = @r;
                        """, ("@a", attemptId), ("@n", notificationId), ("@r", recipient)).ConfigureAwait(false) > 0)
                    return Decision<bool>.Refuse(DispatchCodes.DeliveryAlreadyClaimed);
                await tx.ExecExactAsync(1, """
                    INSERT INTO notification_deliveries (attempt_id, notification_id, recipient, state, claimed_at_us)
                    VALUES (@a, @n, @r, 'Claimed', @now);
                    """, ("@a", attemptId), ("@n", notificationId), ("@r", recipient), ("@now", tx.NowUs)).ConfigureAwait(false);
                return Decision<bool>.Accept(true);
            }, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Records how a claimed delivery ended: Sent when the transport confirmed it, otherwise Uncertain. A repeat
        /// of the recorded result is accepted without change; a different result for a delivery already recorded is
        /// conflicting evidence and changes nothing. Recording never authorizes anything, so it needs no activation.
        /// </summary>
        public async Task<DispatchOutcome<bool>> RecordNotificationDeliveryAsync(
            string attemptId, string notificationId, string recipient, bool sent, CancellationToken ct = default)
        {
            var lookup = await TargetOfAttemptAsync(attemptId, ct).ConfigureAwait(false);
            if (lookup.Kind != DispatchOutcomeKind.Replayed) return ForwardFailure<LockTarget, bool>(lookup);
            var target = lookup.Value;
            var outcome = sent ? NotificationDeliveryStates.Sent : NotificationDeliveryStates.Uncertain;
            return await RunAsync("T-ND-R", target, null, async tx =>
            {
                var row = await tx.SingleAsync("""
                    SELECT state FROM notification_deliveries WHERE attempt_id = @a AND notification_id = @n AND recipient = @r;
                    """, ("@a", attemptId), ("@n", notificationId), ("@r", recipient)).ConfigureAwait(false);
                if (row is null) return Decision<bool>.Refuse(DispatchCodes.NotFound);
                var state = row.Str("state");
                if (state == outcome) return Decision<bool>.Accept(false);
                if (state != NotificationDeliveryStates.Claimed) return Decision<bool>.Refuse(DispatchCodes.ConflictingEvidence);
                // Conditional on Claimed: if the abandonment sweep marked it Uncertain first, this result is late.
                var updated = await tx.ExecAsync("""
                    UPDATE notification_deliveries SET state = @s, completed_at_us = @now
                     WHERE attempt_id = @a AND notification_id = @n AND recipient = @r AND state = 'Claimed';
                    """, ("@s", outcome), ("@now", tx.NowUs), ("@a", attemptId), ("@n", notificationId), ("@r", recipient)).ConfigureAwait(false);
                return updated == 1 ? Decision<bool>.Accept(true) : Decision<bool>.Refuse(DispatchCodes.ConflictingEvidence);
            }, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// A claim still open after <paramref name="abandonedAfterUs"/> on the database clock is taken to be from a
        /// process that died while sending: it becomes Uncertain. It was never re-sendable, so this
        /// changes what an operator sees, not what can run. Returns how many claims it marked, at most <paramref name="limit"/>.
        /// </summary>
        public async Task<DispatchOutcome<int>> MarkAbandonedNotificationClaimsAsync(
            long abandonedAfterUs, int limit, CancellationToken ct = default)
        {
            return await RunAsync("T-ND-X", LockTarget.None, null, async tx =>
            {
                var stale = await tx.QueryAsync("""
                    SELECT attempt_id, notification_id, recipient FROM notification_deliveries
                     WHERE state IN ('Claimed', 'Sending') AND claimed_at_us <= @cutoff
                     ORDER BY claimed_at_us LIMIT @limit;
                    """, ("@cutoff", tx.NowUs - abandonedAfterUs), ("@limit", Math.Max(1, limit))).ConfigureAwait(false);
                var marked = 0;
                foreach (var row in stale)
                {
                    marked += await tx.ExecAsync("""
                        UPDATE notification_deliveries SET state = 'Uncertain', completed_at_us = @now
                         WHERE attempt_id = @a AND notification_id = @n AND recipient = @r AND state IN ('Claimed', 'Sending');
                        """, ("@now", tx.NowUs), ("@a", row.Str("attempt_id")), ("@n", row.Str("notification_id")),
                        ("@r", row.Str("recipient"))).ConfigureAwait(false);
                }
                return Decision<int>.Accept(marked);
            }, ct).ConfigureAwait(false);
        }
    }
}
