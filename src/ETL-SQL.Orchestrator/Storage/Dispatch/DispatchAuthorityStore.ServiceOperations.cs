using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Governance.WorkerProtocol;

namespace ETL_SQL.Orchestrator.Storage.Dispatch
{
    /// <summary>States of one claimed service operation.</summary>
    internal static class ServiceOperationStates
    {
        public const string Claimed = "Claimed";
        public const string Succeeded = "Succeeded";
        /// <summary>The operation's own authorizer said no; nothing was changed.</summary>
        public const string Denied = "Denied";
        public const string Failed = "Failed";
    }

    /// <summary>
    /// What a worker may say about an operation: which attempt it speaks for, an id, a name and the hash of the request.
    /// It carries no tenant, principal or job, because those are the parent's to derive.
    /// </summary>
    internal sealed record ServiceOperationRequest(string AttemptId, string AssignmentId, string OperationId, string Operation, string RequestSha256);

    /// <summary>On whose behalf an operation runs, read from the attempt's own admission record.</summary>
    internal sealed record ServiceOperationContext(
        string AttemptId, string AssignmentId, string OperationId, string TenantKey, string? JobId, string PrincipalKey);

    /// <summary>
    /// A claim. With <paramref name="Recorded"/> false the caller holds the only right to run the operation; with it true
    /// the operation already ran and <paramref name="State"/> and <paramref name="Result"/> are what was recorded.
    /// </summary>
    internal sealed record ServiceOperationClaim(ServiceOperationContext Context, bool Recorded, string State, string? Result)
    {
        /// <summary>Without the result.</summary>
        public override string ToString() => $"{Context.OperationId} {State}";
    }

    internal sealed partial class DispatchAuthorityStore
    {
        internal const int MaximumServiceResultLength = 64 * 1024;

        /// <summary>The most operations one attempt may claim, so a worker cannot grow the store without limit.</summary>
        public int MaximumServiceOperationsPerAttempt { get; init; } = 10_000;

        /// <summary>
        /// Claims one service operation for a running attempt. In one
        /// transaction under the job lock it checks that the attempt is live and then records the claim, so a cancel,
        /// a policy fence or a lost lease that commits first wins. Only an acknowledged claim permits the operation.
        /// <list type="bullet">
        /// <item>The tenant, job and principal come from the admission record. The request cannot name any.</item>
        /// <item>An id names one request. The same id with another name or hash is refused.</item>
        /// <item>A finished operation replays its recorded outcome. One whose result was not kept is refused instead.</item>
        /// <item>A claim without an outcome may have had its effect. It is refused and never runs again.</item>
        /// </list>
        /// Rights are checked before the replay lookup, so an attempt that lost them learns nothing more.
        /// </summary>
        public async Task<DispatchOutcome<ServiceOperationClaim>> ClaimServiceOperationAsync(
            ServiceOperationRequest request, DispatchNode node, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(request);
            if (!WorkerServiceConstants.IsName(request.OperationId) || !WorkerServiceConstants.IsName(request.Operation) || !IsSha256(request.RequestSha256))
                return new(DispatchOutcomeKind.Refused, null, DispatchCodes.ServiceRequestInvalid, null);
            var lookup = await TargetOfAttemptAsync(request.AttemptId, ct).ConfigureAwait(false);
            if (lookup.Kind != DispatchOutcomeKind.Replayed) return ForwardFailure<LockTarget, ServiceOperationClaim>(lookup);
            var target = lookup.Value;
            return await RunAsync("T-SO", target, new AuthorityRequirement(node, ActivationLevels.As1), async tx =>
            {
                var attempt = await ReadAttemptAsync(tx, request.AttemptId).ConfigureAwait(false);
                if (attempt is null) return Decision<ServiceOperationClaim>.Refuse(DispatchCodes.NotFound);
                if (!string.Equals(attempt.Str("assignment_id"), request.AssignmentId, StringComparison.Ordinal))
                    return Decision<ServiceOperationClaim>.Refuse(DispatchCodes.WrongTarget);
                if (await ServiceRightsRefusalAsync(tx, attempt).ConfigureAwait(false) is { } refusal)
                    return Decision<ServiceOperationClaim>.Refuse(refusal);

                var principal = await tx.TextAsync("SELECT principal_key FROM occurrences WHERE occurrence_id = @o;",
                    ("@o", attempt.Str("occurrence_id"))).ConfigureAwait(false);
                if (string.IsNullOrEmpty(principal)) return Decision<ServiceOperationClaim>.Refuse(DispatchCodes.NotFound);
                var context = new ServiceOperationContext(request.AttemptId, request.AssignmentId, request.OperationId,
                    attempt.Str("tenant_key")!, attempt.Str("job_id"), principal);

                var recorded = await tx.SingleAsync("""
                    SELECT operation, request_sha256, state, result FROM dispatch_service_operations
                     WHERE attempt_id = @a AND operation_id = @op;
                    """, ("@a", request.AttemptId), ("@op", request.OperationId)).ConfigureAwait(false);
                if (recorded is not null)
                {
                    if (!string.Equals(recorded.Str("operation"), request.Operation, StringComparison.Ordinal)
                        || !string.Equals(recorded.Str("request_sha256"), request.RequestSha256, StringComparison.Ordinal))
                        return Decision<ServiceOperationClaim>.Refuse(DispatchCodes.OperationIdReused);
                    var state = recorded.Str("state")!;
                    if (state == ServiceOperationStates.Claimed)
                        return Decision<ServiceOperationClaim>.Refuse(DispatchCodes.ServiceOperationUnresolved);
                    var result = recorded.Str("result");
                    return state == ServiceOperationStates.Succeeded && result is null
                        ? Decision<ServiceOperationClaim>.Refuse(DispatchCodes.ServiceResultNotKept)
                        : Decision<ServiceOperationClaim>.Replay(new ServiceOperationClaim(context, true, state, result));
                }

                if (await CountAsync(tx, "SELECT COUNT(*) FROM dispatch_service_operations WHERE attempt_id = @a;",
                        ("@a", request.AttemptId)).ConfigureAwait(false) >= MaximumServiceOperationsPerAttempt)
                    return Decision<ServiceOperationClaim>.Refuse(DispatchCodes.ServiceOperationLimit);
                await tx.ExecExactAsync(1, """
                    INSERT INTO dispatch_service_operations (attempt_id, operation_id, operation, request_sha256, state, claimed_at_us)
                    VALUES (@a, @op, @name, @sha, 'Claimed', @now);
                    """, ("@a", request.AttemptId), ("@op", request.OperationId), ("@name", request.Operation),
                    ("@sha", request.RequestSha256), ("@now", tx.NowUs)).ConfigureAwait(false);
                return Decision<ServiceOperationClaim>.Accept(
                    new ServiceOperationClaim(context, false, ServiceOperationStates.Claimed, null));
            }, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Records how a claimed operation ended, once. It is evidence of something that already happened, so it needs no
        /// activation and no live attempt. <paramref name="result"/> is stored as given: pass null for a result that must
        /// not be kept, such as a resolved secret. A repeat of the same outcome replays; a different one changes nothing.
        /// </summary>
        public async Task<DispatchOutcome<bool>> CompleteServiceOperationAsync(
            string attemptId, string operationId, string state, string? result, CancellationToken ct = default)
        {
            if (state is not (ServiceOperationStates.Succeeded or ServiceOperationStates.Denied or ServiceOperationStates.Failed)
                || result?.Length > MaximumServiceResultLength)
                return new(DispatchOutcomeKind.Refused, false, DispatchCodes.ServiceRequestInvalid, null);
            var lookup = await TargetOfAttemptAsync(attemptId, ct).ConfigureAwait(false);
            if (lookup.Kind != DispatchOutcomeKind.Replayed) return ForwardFailure<LockTarget, bool>(lookup);
            var target = lookup.Value;
            return await RunAsync("T-SO-R", target, null, async tx =>
            {
                var row = await tx.SingleAsync(
                    "SELECT state, result FROM dispatch_service_operations WHERE attempt_id = @a AND operation_id = @op;",
                    ("@a", attemptId), ("@op", operationId)).ConfigureAwait(false);
                if (row is null) return Decision<bool>.Refuse(DispatchCodes.NotFound);
                if (row.Str("state") != ServiceOperationStates.Claimed)
                    return row.Str("state") == state && string.Equals(row.Str("result"), result, StringComparison.Ordinal)
                        ? Decision<bool>.Replay(true)
                        : Decision<bool>.Refuse(DispatchCodes.ConflictingEvidence);
                await tx.ExecExactAsync(1, """
                    UPDATE dispatch_service_operations SET state = @s, result = @r, completed_at_us = @now
                     WHERE attempt_id = @a AND operation_id = @op AND state = 'Claimed';
                    """, ("@s", state), ("@r", result), ("@now", tx.NowUs), ("@a", attemptId), ("@op", operationId)).ConfigureAwait(false);
                return Decision<bool>.Accept(true);
            }, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Records that a worker asked for an operation it was not given. A refused claim rolls back, so this is the only
        /// trace of it. <paramref name="operation"/> and <paramref name="code"/> must already be checked names.
        /// </summary>
        public async Task<DispatchOutcome<bool>> RecordServiceRefusalAsync(
            string attemptId, string operation, string code, CancellationToken ct = default)
        {
            if (!WorkerServiceConstants.IsName(operation) || !WorkerServiceConstants.IsName(code))
                return new(DispatchOutcomeKind.Refused, false, DispatchCodes.ServiceRequestInvalid, null);
            var lookup = await TargetOfAttemptAsync(attemptId, ct).ConfigureAwait(false);
            if (lookup.Kind != DispatchOutcomeKind.Replayed) return ForwardFailure<LockTarget, bool>(lookup);
            var target = lookup.Value;
            return await RunAsync("T-SO-X", target, null, async tx =>
            {
                await tx.ExecExactAsync(1, """
                    INSERT INTO dispatch_evidence (evidence_id, attempt_id, kind, detail, recorded_at_us)
                    VALUES (@e, @a, 'SERVICE_OPERATION_REFUSED', @d, @now);
                    """, ("@e", Guid.NewGuid().ToString("N")), ("@a", attemptId), ("@d", operation + ":" + code), ("@now", tx.NowUs)).ConfigureAwait(false);
                return Decision<bool>.Accept(true);
            }, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Why a running attempt may not act now, or null. Unlike final authorization this ignores a job that was merely
        /// disabled or edited: those govern the next run, not the one already delivered.
        /// </summary>
        private static async Task<string?> ServiceRightsRefusalAsync(DispatchTx tx, System.Collections.Generic.Dictionary<string, object?> attempt)
        {
            var attemptId = attempt.Str("attempt_id")!;
            if (attempt.Str("phase") != AttemptPhases.DeliveryPossible) return DispatchCodes.WrongPhase;
            if (attempt.LongOr("producer_set_closed", 0) != 0) return DispatchCodes.ProducerSetClosed;
            if (attempt.Long("policy_fenced_at_us") is not null) return DispatchCodes.PolicyFenced;
            if (await CountAsync(tx, "SELECT COUNT(*) FROM dispatch_cancels WHERE attempt_id = @a;", ("@a", attemptId)).ConfigureAwait(false) > 0)
                return DispatchCodes.CancelRecorded;
            var authority = tx.Authority!;
            if (attempt.LongOr("activation_generation", -1) != authority.Generation
                || !string.Equals(attempt.Str("activation_id"), authority.ActivationId, StringComparison.Ordinal))
                return DispatchCodes.ActivationChanged;

            if (attempt.Str("job_id") is { } jobId)
            {
                var job = await ReadJobAsync(tx, jobId).ConfigureAwait(false);
                if (job is null) return DispatchCodes.NotFound;
                if (job.Long("deleted_at_us") is not null) return DispatchCodes.JobDeleted;
                if (await QuarantinedAsync(tx, QuarantineScopes.Job, jobId).ConfigureAwait(false)) return DispatchCodes.AuthorityRecovery;
                if (await OpenHoldCountAsync(tx, jobId).ConfigureAwait(false) > 0) return DispatchCodes.Held;
                if (!LeaseHeld(job, attempt.Str("lease_owner"), attempt.Long("lease_fence_token"), tx.NowUs, 0)) return DispatchCodes.LeaseNotHeld;
            }
            else
            {
                var occurrenceId = attempt.Str("occurrence_id")!;
                var occurrence = await tx.SingleAsync("SELECT lease_owner, lease_expires_us FROM occurrences WHERE occurrence_id = @o;",
                    ("@o", occurrenceId)).ConfigureAwait(false);
                if (occurrence is null
                    || !string.Equals(occurrence.Str("lease_owner"), attempt.Str("lease_owner"), StringComparison.Ordinal)
                    || !LeaseLive(occurrence.Str("lease_owner"), occurrence.Long("lease_expires_us"), tx.NowUs))
                    return DispatchCodes.LeaseNotHeld;
                if (await QuarantinedAsync(tx, QuarantineScopes.Occurrence, occurrenceId).ConfigureAwait(false)) return DispatchCodes.AuthorityRecovery;
            }

            return await TenantEligibilityRefusalAsync(tx, attempt.Str("tenant_key")).ConfigureAwait(false);
        }

        private static bool IsSha256(string? value) =>
            value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    }
}
