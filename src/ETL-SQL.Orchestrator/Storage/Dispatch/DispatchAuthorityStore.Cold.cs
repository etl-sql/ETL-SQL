using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Orchestrator.Scheduling;

namespace ETL_SQL.Orchestrator.Storage.Dispatch
{
    /// <summary>
    /// One cold launch of an attempt: the per-launch id, the lease it runs under, and the digest
    /// of the binding it will deliver. A replacement launcher is a new launch with a new id.
    /// </summary>
    internal sealed record ColdLaunch(
        string AttemptId, string AssignmentId, string LaunchId, string LeaseOwner, long LeaseFence, string BindingSha256,
        ColdStateBase? StateBase = null, PolicyGate.Registration? Policy = null, ColdAssignmentIdentity? Identity = null);

    /// <summary>Identity and revision from the parent snapshot used to prepare the assignment.</summary>
    internal sealed record ColdStateBase(string JobId, long Revision);

    /// <summary>
    /// Reservation timing, in microseconds: R the reservation lifetime, M the margin kept
    /// below the lease expiry, S and G the launcher's startup and gate timeouts.
    /// </summary>
    internal sealed record ColdTiming(long ReservationUs, long LeaseMarginUs, long StartupUs, long GateUs)
    {
        /// <summary>The record's defaults: R = 65 s, M = 35 s, S = G = 30 s.</summary>
        public static ColdTiming Default { get; } = new(65_000_000, 35_000_000, 30_000_000, 30_000_000);

        // Only evaluate effective durations here. The caller owns the provider budget and
        // lease settings. This result cannot enable dispatch or extend launcher deadlines.
        public static ColdTimingAssessment Assess(TimeSpan lease, TimeSpan commit, TimeSpan startup,
            TimeSpan gate, TimeSpan delivery)
        {
            if (lease <= TimeSpan.Zero || commit <= TimeSpan.Zero || startup <= TimeSpan.Zero ||
                gate <= TimeSpan.Zero || delivery <= TimeSpan.Zero)
                return new(null, "duration");

            // Round costs up and available time down to the store's microsecond precision.
            static long Cost(TimeSpan value) => (value.Ticks - 1) / TimeSpan.TicksPerMicrosecond + 1;
            var renewal = TimeSpan.FromSeconds(Math.Max(5, lease.TotalSeconds / 3));
            var budget = Cost(commit);
            var reservation = Cost(startup) + Cost(gate) + budget;
            var margin = Cost(delivery) + budget;
            if (reservation + margin > lease.Ticks / TimeSpan.TicksPerMicrosecond - Cost(renewal) - budget)
                return new(null, "F-1");
            if (renewal.Ticks / TimeSpan.TicksPerMicrosecond < 2 * budget)
                return new(null, "F-2");
            return new(new ColdTiming(reservation, margin, Cost(startup), Cost(gate)), null);
        }
    }

    internal sealed record ColdTimingAssessment(ColdTiming? Timing, string? FailedConstraint)
    {
        public string? Refusal => Timing is null ? "DD_TIMING_INFEASIBLE" : null;
    }

    /// <summary>A T2 reservation: what T3 must present, the launcher producer registered with it, and its expiry (DB time).</summary>
    internal sealed record ColdReservation(string ReservationId, string LaunchId, string ProducerId, long ExpiresAtUs);

    internal sealed partial class DispatchAuthorityStore
    {
        /// <summary>
        /// T2 reserve: under the job lock, with a live lease held by the launch and no
        /// hold, moves a Created attempt to Reserved, writes one Open reservation bound to the launch, and registers the
        /// launcher as a producer (kind <c>cold-launcher</c>), so a crash before T3 is tracked. A reservation grants no
        /// write authority. Its expiry is min(now + R, lease expiry − M); when that leaves less than S + G it refuses
        /// <see cref="DispatchCodes.LeaseMarginInsufficient"/> (F-3).
        /// </summary>
        public async Task<DispatchOutcome<ColdReservation>> ReserveColdAsync(
            ColdLaunch launch, string nodeIncarnation, ColdTiming? timing = null, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(launch);
            var t = timing ?? ColdTiming.Default;
            var lookup = await TargetOfAttemptAsync(launch.AttemptId, ct).ConfigureAwait(false);
            if (lookup.Kind != DispatchOutcomeKind.Replayed) return ForwardFailure<LockTarget, ColdReservation>(lookup);
            var target = lookup.Value;
            return await RunAsync("T2", target, null, async tx =>
            {
                var attempt = await ReadAttemptAsync(tx, launch.AttemptId).ConfigureAwait(false);
                if (attempt is null) return Decision<ColdReservation>.Refuse(DispatchCodes.NotFound);
                if (attempt.Long("policy_fenced_at_us") is not null) return Decision<ColdReservation>.Refuse(DispatchCodes.PolicyFenced);
                if (attempt.Str("phase") != AttemptPhases.Created) return Decision<ColdReservation>.Refuse(DispatchCodes.WrongPhase);
                if (!LaunchMatchesAttempt(attempt, launch)) return Decision<ColdReservation>.Refuse(DispatchCodes.ReservationInvalid);
                if (await CountAsync(tx, "SELECT COUNT(*) FROM dispatch_cancels WHERE attempt_id = @a;", ("@a", launch.AttemptId)).ConfigureAwait(false) > 0)
                    return Decision<ColdReservation>.Refuse(DispatchCodes.CancelRecorded);

                long leaseExpires;
                if (attempt.Str("job_id") is { } jobId)
                {
                    var job = await ReadJobAsync(tx, jobId).ConfigureAwait(false);
                    if (job is null) return Decision<ColdReservation>.Refuse(DispatchCodes.NotFound);
                    if (await OpenHoldCountAsync(tx, jobId).ConfigureAwait(false) > 0) return Decision<ColdReservation>.Refuse(DispatchCodes.Held);
                    if (!LeaseHeld(job, launch.LeaseOwner, launch.LeaseFence, tx.NowUs, 0)) return Decision<ColdReservation>.Refuse(DispatchCodes.LeaseNotHeld);
                    if (launch.StateBase is { } snapshot && snapshot.Revision != job.Long("state_revision"))
                        return Decision<ColdReservation>.Refuse(DispatchCodes.RevisionChanged);
                    leaseExpires = job.Long("dd_lease_expires_us")!.Value;
                }
                else
                {
                    var occ = await tx.SingleAsync("SELECT lease_owner, lease_expires_us FROM occurrences WHERE occurrence_id = @o;",
                        ("@o", attempt.Str("occurrence_id"))).ConfigureAwait(false);
                    if (occ is null || !string.Equals(occ.Str("lease_owner"), launch.LeaseOwner, StringComparison.Ordinal)
                        || occ.Long("lease_expires_us") is not { } expires || expires <= tx.NowUs)
                        return Decision<ColdReservation>.Refuse(DispatchCodes.LeaseNotHeld);
                    if (await CountAsync(tx, "SELECT COUNT(*) FROM holds WHERE occurrence_id = @o AND released_at_us IS NULL;",
                            ("@o", attempt.Str("occurrence_id"))).ConfigureAwait(false) > 0)
                        return Decision<ColdReservation>.Refuse(DispatchCodes.Held);
                    leaseExpires = expires;
                }

                var expiresAt = Math.Min(tx.NowUs + t.ReservationUs, leaseExpires - t.LeaseMarginUs);
                if (expiresAt < tx.NowUs + t.StartupUs + t.GateUs) return Decision<ColdReservation>.Refuse(DispatchCodes.LeaseMarginInsufficient);

                var reservationId = Guid.NewGuid().ToString("N");
                await tx.ExecExactAsync(1, """
                    INSERT INTO dispatch_reservations
                        (reservation_id, attempt_id, assignment_id, launch_id, lease_owner, lease_fence_token, binding_sha256, state, expires_at_us, created_at_us)
                    VALUES (@r, @a, @asg, @launch, @owner, @fence, @binding, 'Open', @expires, @now);
                    """,
                    ("@r", reservationId), ("@a", launch.AttemptId), ("@asg", launch.AssignmentId), ("@launch", launch.LaunchId),
                    ("@owner", launch.LeaseOwner), ("@fence", launch.LeaseFence), ("@binding", launch.BindingSha256),
                    ("@expires", expiresAt), ("@now", tx.NowUs)).ConfigureAwait(false);
                await tx.ExecExactAsync(1, """
                    UPDATE dispatch_attempts SET phase = 'Reserved', base_state_revision = @base, policy_generation = @generation, policy_hash = @hash,
                        spool_max_bytes = @bytes, spool_max_events = @events
                    WHERE attempt_id = @a AND phase = 'Created';
                    """, ("@a", launch.AttemptId), ("@base", launch.StateBase?.Revision),
                    ("@generation", launch.Policy?.Generation), ("@hash", launch.Policy?.View.PolicyHash),
                    ("@bytes", launch.Identity?.Capacity.MaxBytes),
                    ("@events", launch.Identity?.Capacity.MaxEvents)).ConfigureAwait(false);
                var producerId = await InsertProducerAsync(tx, launch.AttemptId, new ExecutorProducer(ColdLauncherKind, nodeIncarnation, launch.LaunchId))
                    .ConfigureAwait(false);
                return Decision<ColdReservation>.Accept(new ColdReservation(reservationId, launch.LaunchId, producerId, expiresAt));
            }, ct, r => launch.AttemptId).ConfigureAwait(false);
        }

        /// <summary>
        /// T3 confirm: the final authorization of a cold delivery. Under the job lock and then
        /// the authority lock (AS-2), it consumes the launch's own Open, unexpired reservation and moves the attempt from
        /// Reserved to DeliveryPossible, after re-checking everything the attempt was admitted under (the T3-R1 checks,
        /// <see cref="FinalAuthorizationRefusalAsync"/>). Only an acknowledged outcome carries the grant: the first
        /// assignment byte follows only that acknowledgement.
        /// </summary>
        public async Task<DispatchOutcome<AuthorizationGrant>> ConfirmColdDeliveryAsync(
            ColdLaunch launch, string reservationId, DispatchNode node, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(launch);
            var lookup = await TargetOfAttemptAsync(launch.AttemptId, ct).ConfigureAwait(false);
            if (lookup.Kind != DispatchOutcomeKind.Replayed) return ForwardFailure<LockTarget, AuthorizationGrant>(lookup);
            var target = lookup.Value;
            return await RunAsync("T3", target, new AuthorityRequirement(node, ActivationLevels.As2), async tx =>
            {
                var attempt = await ReadAttemptAsync(tx, launch.AttemptId).ConfigureAwait(false);
                if (attempt is null) return Decision<AuthorizationGrant>.Refuse(DispatchCodes.NotFound);
                if (attempt.Long("policy_fenced_at_us") is not null) return Decision<AuthorizationGrant>.Refuse(DispatchCodes.PolicyFenced);
                if (attempt.Str("phase") != AttemptPhases.Reserved) return Decision<AuthorizationGrant>.Refuse(DispatchCodes.WrongPhase);
                if (!LaunchMatchesAttempt(attempt, launch) || launch.StateBase?.Revision != attempt.Long("base_state_revision")
                    || launch.Identity?.Capacity.MaxBytes != attempt.Long("spool_max_bytes")
                    || launch.Identity?.Capacity.MaxEvents != attempt.Long("spool_max_events")
                    || launch.Policy?.Generation != attempt.Long("policy_generation")
                    || !string.Equals(launch.Policy?.View.PolicyHash, attempt.Str("policy_hash"), StringComparison.Ordinal))
                    return Decision<AuthorizationGrant>.Refuse(DispatchCodes.ReservationInvalid);

                var reservation = await tx.SingleAsync("""
                    SELECT attempt_id, assignment_id, launch_id, lease_owner, lease_fence_token, binding_sha256, state, expires_at_us
                      FROM dispatch_reservations WHERE reservation_id = @r;
                    """, ("@r", reservationId)).ConfigureAwait(false);
                if (reservation is null
                    || reservation.Str("state") != "Open"
                    || reservation.Str("attempt_id") != launch.AttemptId
                    || reservation.Str("assignment_id") != launch.AssignmentId
                    || reservation.Str("launch_id") != launch.LaunchId
                    || reservation.Str("lease_owner") != launch.LeaseOwner
                    || reservation.Long("lease_fence_token") != launch.LeaseFence
                    || reservation.Str("binding_sha256") != launch.BindingSha256)
                    return Decision<AuthorizationGrant>.Refuse(DispatchCodes.ReservationInvalid);
                if (reservation.Long("expires_at_us") is not { } expires || expires <= tx.NowUs)
                    return Decision<AuthorizationGrant>.Refuse(DispatchCodes.ReservationExpired);

                var refusal = await FinalAuthorizationRefusalAsync(tx, attempt, attempt.Long("base_state_revision")).ConfigureAwait(false);
                if (refusal is not null) return Decision<AuthorizationGrant>.Refuse(refusal);

                await tx.ExecExactAsync(1,
                    "UPDATE dispatch_reservations SET state = 'Consumed', consumed_at_us = @now WHERE reservation_id = @r AND state = 'Open';",
                    ("@now", tx.NowUs), ("@r", reservationId)).ConfigureAwait(false);
                await tx.ExecExactAsync(1,
                    "UPDATE dispatch_attempts SET phase = 'DeliveryPossible', authorized_at_us = @now WHERE attempt_id = @a AND phase = 'Reserved';",
                    ("@now", tx.NowUs), ("@a", launch.AttemptId)).ConfigureAwait(false);
                var producerId = await tx.TextAsync(
                    "SELECT producer_id FROM producers WHERE attempt_id = @a AND producer_kind = @k AND handle = @launch;",
                    ("@a", launch.AttemptId), ("@k", ColdLauncherKind), ("@launch", launch.LaunchId)).ConfigureAwait(false);
                if (producerId is null) return Decision<AuthorizationGrant>.Refuse(DispatchCodes.ReservationInvalid);
                return Decision<AuthorizationGrant>.Accept(new AuthorizationGrant(launch.AttemptId, launch.AssignmentId, producerId));
            }, ct, g => g?.AttemptId ?? launch.AttemptId).ConfigureAwait(false);
        }

        /// <summary>
        /// T4 for one launch: closes only the reservation bound to this launch, and the
        /// attempt only when none of its reservations was consumed and it is still Created or Reserved; once delivery was
        /// possible it holds instead (as T4 does). A launch that holds no reservation changes nothing, so a losing
        /// launcher never terminalizes the winner. The launcher producer is retired separately, on R-a evidence.
        /// </summary>
        public async Task<DispatchOutcome<TerminalRecord>> CloseColdLaunchAsync(
            string attemptId, string launchId, string reason, bool retryable, CancellationToken ct = default)
        {
            var lookup = await TargetOfAttemptAsync(attemptId, ct).ConfigureAwait(false);
            if (lookup.Kind != DispatchOutcomeKind.Replayed) return ForwardFailure<LockTarget, TerminalRecord>(lookup);
            var target = lookup.Value;
            return await RunAsync("T4", target, null, async tx =>
            {
                var own = await tx.SingleAsync("SELECT state FROM dispatch_reservations WHERE attempt_id = @a AND launch_id = @l;",
                    ("@a", attemptId), ("@l", launchId)).ConfigureAwait(false);
                if (own is null) return Decision<TerminalRecord>.Refuse(DispatchCodes.WrongTarget);
                var retainRetry = retryable && own.Str("state") == "Open"
                    && await CanRetryColdLaunchAsync(tx, attemptId).ConfigureAwait(false);
                if (own.Str("state") == "Open")
                    await tx.ExecExactAsync(1, """
                        UPDATE dispatch_reservations SET state = 'Closed', closed_at_us = @now, close_reason = @r
                         WHERE attempt_id = @a AND launch_id = @l AND state = 'Open';
                        """, ("@now", tx.NowUs), ("@r", reason), ("@a", attemptId), ("@l", launchId)).ConfigureAwait(false);
                return Decision<TerminalRecord>.Accept(await CloseOrHoldAsync(tx, attemptId, reason, retainRetry).ConfigureAwait(false));
            }, ct).ConfigureAwait(false);
        }

        // T2 acknowledgement was lost. No worker started. T4 can close only an unclaimed attempt
        // or this launcher's own reservation. A competing T2 must be left intact.
        internal async Task<DispatchOutcome<TerminalRecord>> CloseUnconfirmedReservationAsync(ColdLaunch launch, CancellationToken ct)
        {
            var id = launch.AttemptId;
            var lookup = await TargetOfAttemptAsync(id, ct).ConfigureAwait(false);
            if (lookup.Kind != DispatchOutcomeKind.Replayed) return ForwardFailure<LockTarget, TerminalRecord>(lookup);
            var target = lookup.Value;
            return await RunAsync("T4", target, null, async tx =>
            {
                var attempt = await ReadAttemptAsync(tx, id).ConfigureAwait(false);
                if (attempt is null || !LaunchIdentityMatches(attempt, launch))
                    return Decision<TerminalRecord>.Refuse(DispatchCodes.ReservationInvalid);
                var reservation = await tx.SingleAsync(
                    "SELECT launch_id, state FROM dispatch_reservations WHERE attempt_id = @a;", ("@a", id)).ConfigureAwait(false);
                if (reservation is not null && reservation.Str("launch_id") != launch.LaunchId)
                    return Decision<TerminalRecord>.Refuse(DispatchCodes.WrongTarget);
                if (attempt.Str("phase") == AttemptPhases.ClosedUndelivered)
                    return Decision<TerminalRecord>.Replay(new TerminalRecord(AttemptPhases.ClosedUndelivered, false, false));
                if (reservation is null ? attempt.Str("phase") != AttemptPhases.Created
                    : attempt.Str("phase") != AttemptPhases.Reserved || reservation.Str("state") != "Open")
                    return Decision<TerminalRecord>.Refuse(DispatchCodes.WrongPhase);
                var retry = launch.Policy?.CanProceed != false && await CanRetryColdLaunchAsync(tx, id).ConfigureAwait(false);
                return Decision<TerminalRecord>.Accept(await CloseOrHoldAsync(tx, id,
                    "RESERVATION_UNCONFIRMED", retry).ConfigureAwait(false));
            }, ct).ConfigureAwait(false);
        }

        // A fence or hold may have arrived while the launcher stopped waiting for confirmation.
        // This only keeps the occurrence open. Retry admission still checks retirement and eligibility.
        private async Task<bool> CanRetryColdLaunchAsync(DispatchTx tx, string attemptId)
        {
            var attempt = await ReadAttemptAsync(tx, attemptId).ConfigureAwait(false);
            if (attempt is null || attempt.Str("phase") is not (AttemptPhases.Created or AttemptPhases.Reserved)
                || attempt.Long("policy_fenced_at_us") is not null)
                return false;
            if (attempt.Str("job_id") is { } jobId)
            {
                var job = await ReadJobAsync(tx, jobId).ConfigureAwait(false);
                return job is not null && LeaseHeld(job, attempt.Str("lease_owner"), attempt.Long("lease_fence_token"), tx.NowUs, 0)
                    && job.Long("admission_generation") == attempt.Long("admission_generation")
                    && await OpenHoldCountAsync(tx, jobId).ConfigureAwait(false) == 0
                    && await JobEligibilityRefusalAsync(tx, job).ConfigureAwait(false) is null;
            }

            var occurrenceId = attempt.Str("occurrence_id")!;
            var occurrence = await tx.SingleAsync("SELECT lease_owner, lease_expires_us FROM occurrences WHERE occurrence_id = @o;",
                ("@o", occurrenceId)).ConfigureAwait(false);
            return occurrence is not null && occurrence.Str("lease_owner") == attempt.Str("lease_owner")
                && occurrence.Long("lease_expires_us") > tx.NowUs
                && await CountAsync(tx, "SELECT COUNT(*) FROM holds WHERE occurrence_id = @o AND released_at_us IS NULL;",
                    ("@o", occurrenceId)).ConfigureAwait(false) == 0
                && !await QuarantinedAsync(tx, QuarantineScopes.Occurrence, occurrenceId).ConfigureAwait(false)
                && await TenantEligibilityRefusalAsync(tx, attempt.Str("tenant_key")).ConfigureAwait(false) is null;
        }

        private const string ColdLauncherKind = "cold-launcher";

        /// <summary>
        /// Dispatcher T4 following a definite F-3 refusal. Another launcher may have won T2
        /// since the refusal. Never close a reservation or hold its owner on this path.
        /// </summary>
        internal async Task<DispatchOutcome<TerminalRecord>> CloseInsufficientMarginAsync(
            ColdLaunch launch, CancellationToken ct)
        {
            var lookup = await TargetOfAttemptAsync(launch.AttemptId, ct).ConfigureAwait(false);
            if (lookup.Kind != DispatchOutcomeKind.Replayed) return ForwardFailure<LockTarget, TerminalRecord>(lookup);
            var target = lookup.Value;
            return await RunAsync("T4", target, null, async tx =>
            {
                var attempt = await ReadAttemptAsync(tx, launch.AttemptId).ConfigureAwait(false);
                if (attempt is null) return Decision<TerminalRecord>.Refuse(DispatchCodes.NotFound);
                var replay = attempt.Str("phase") == AttemptPhases.ClosedUndelivered
                    && attempt.Str("close_reason") == DispatchCodes.LeaseMarginInsufficient;
                if (!replay && attempt.Str("phase") != AttemptPhases.Created)
                    return Decision<TerminalRecord>.Refuse(DispatchCodes.WrongPhase);
                if (!LaunchIdentityMatches(attempt, launch))
                    return Decision<TerminalRecord>.Refuse(DispatchCodes.ReservationInvalid);
                if (await CountAsync(tx, "SELECT COUNT(*) FROM dispatch_reservations WHERE attempt_id = @a;",
                    ("@a", launch.AttemptId)).ConfigureAwait(false) != 0)
                    return Decision<TerminalRecord>.Refuse(DispatchCodes.WrongTarget);
                if (replay)
                    return Decision<TerminalRecord>.Replay(new TerminalRecord(AttemptPhases.ClosedUndelivered, false, false));
                var retry = launch.Policy?.CanProceed != false && await CanRetryColdLaunchAsync(tx, launch.AttemptId).ConfigureAwait(false);
                return Decision<TerminalRecord>.Accept(await CloseOrHoldAsync(tx, launch.AttemptId,
                    DispatchCodes.LeaseMarginInsufficient, retry).ConfigureAwait(false));
            }, ct).ConfigureAwait(false);
        }

        private bool LaunchMatchesAttempt(Dictionary<string, object?> attempt, ColdLaunch launch) =>
            launch.Policy?.CanProceed != false && LaunchIdentityMatches(attempt, launch);

        private bool LaunchIdentityMatches(Dictionary<string, object?> attempt, ColdLaunch launch) =>
            string.Equals(attempt.Str("assignment_id"), launch.AssignmentId, StringComparison.Ordinal)
            && launch.Identity?.SpoolPath == attempt.Str("spool_path")
            && _coldNodeId == attempt.Str("spool_node_id")
            && (_coldRunRoot is null || launch.Identity is not null)
            && string.Equals(attempt.Str("lease_owner"), launch.LeaseOwner, StringComparison.Ordinal)
            // A run without a job holds its occurrence's lease, which has no number: both say so.
            && (attempt.Str("job_id") is null ? launch.LeaseFence == 0 && attempt.Long("lease_fence_token") is null
                : attempt.Long("lease_fence_token") == launch.LeaseFence)
            && !string.IsNullOrWhiteSpace(launch.LaunchId)
            && (launch.StateBase is null || (launch.StateBase.Revision >= 0 &&
                attempt.Str("job_id") is { } jobId && string.Equals(jobId, launch.StateBase.JobId, StringComparison.Ordinal)))
            && (launch.Policy is null || (launch.Policy.Generation > 0 && launch.Policy.AttemptId == launch.AttemptId
                && launch.Policy.View.IsWorkerView && (!launch.Policy.View.IsAvailable ||
                    (launch.Policy.View.PolicyHash is { Length: 64 } hash && hash.All(char.IsAsciiHexDigitLower)))))
            && (launch.Identity is not { } identity || (launch.Policy is not null
                && identity.SpoolPath is not null && identity.SpoolPath == ColdSpoolPath(launch.AttemptId)
                && identity.Capacity.IsValid
                && identity.OccurrenceId == attempt.Str("occurrence_id")
                && identity.AttemptNumber == attempt.Long("attempt_seq")
                && TenantKeyOf(identity.TenantId) == attempt.Str("tenant_key")
                && identity.JobId == attempt.Str("job_id")
                && identity.JobRevision == attempt.Long("job_revision")
                && identity.ScriptSha256 == attempt.Str("script_sha256")
                && identity.ScriptLength == attempt.Long("script_length")))
            && launch.BindingSha256 is { Length: 64 };
    }
}
