using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Governance;

namespace ETL_SQL.Orchestrator.Storage.Dispatch
{
    /// <summary>What this host sees of a producer that has not been retired.</summary>
    internal enum ProducerSighting
    {
        /// <summary>Nothing can be said, for example because its node does not answer.</summary>
        Unknown,

        /// <summary>It runs, or the service that started it does.</summary>
        Running,

        /// <summary>It is known to have ended.</summary>
        Gone
    }

    /// <summary>A producer of a held attempt, and what is still open about it.</summary>
    internal sealed record HoldProducer(
        string ProducerId, string Kind, string NodeIncarnation, string? Handle, bool LocalRetired, string RemoteContinuation, bool RemoteSettled);

    internal sealed record HoldView(HoldDetail Hold, IReadOnlyList<HoldProducer> Producers);

    /// <summary>
    /// What an operator may do about held jobs: look at the holds of the operator's own tenant, record how a held run ended,
    /// vouch that a worker is gone, and release the job. None of these starts a run. Vouching needs a permission of its
    /// own. It is refused against any sign of activity that this host finds, and what the host could not check is
    /// recorded with it. Each change keeps the operator's verified name and reason in the store and is also a security event,
    /// which does not repeat the reason. Dormant: no endpoint or command calls it until activation.
    /// </summary>
    internal sealed class HoldOperations(
        DispatchAuthorityStore store, Func<ExecutionIdentity, string, bool> isPermitted,
        Func<HoldProducer, CancellationToken, Task<ProducerSighting>> sight)
    {
        public const string ReconcilePermission = "dispatch.reconcile";
        public const string AttestPermission = "dispatch.reconcile.attest";

        /// <summary>The operator has no verified name, or not the permission.</summary>
        public const string NotPermitted = "NOT_PERMITTED";

        private const string Assessor = "dispatch-host";

        /// <summary>The store must be opened with this policy: it trusts only the assessment that this class makes.</summary>
        public static ActivityAssessmentPolicy Policy { get; } = new([Assessor]);

        public async Task<DispatchOutcome<OpenHoldPage>> ListAsync(
            ExecutionIdentity? who, string? jobId = null, string? reason = null, TimeSpan? minAge = null, int limit = 100, CancellationToken ct = default) =>
            Allowed(who, ReconcilePermission, "HOLDS")
                ? await store.ListOpenHoldsAsync(new HoldFilter(who!.TenantId, jobId, reason, minAge, limit), ct).ConfigureAwait(false)
                : Refuse<OpenHoldPage>(NotPermitted);

        public async Task<DispatchOutcome<HoldView>> ReadAsync(ExecutionIdentity? who, string holdId, CancellationToken ct = default) =>
            Allowed(who, ReconcilePermission, Target(holdId))
                ? await ViewAsync(who!, holdId, ct).ConfigureAwait(false) : Refuse<HoldView>(NotPermitted);

        /// <summary>Records how the held run ended. The job stays held.</summary>
        public async Task<DispatchOutcome<bool>> SettleAsync(
            ExecutionIdentity? who, string holdId, HoldDisposition disposition, string reason, string operationId, CancellationToken ct = default)
        {
            if (!Allowed(who, ReconcilePermission, Target(holdId))) return Refuse<bool>(NotPermitted);
            var view = await ViewAsync(who!, holdId, ct).ConfigureAwait(false);
            if (view.Kind != DispatchOutcomeKind.Replayed || view.Value is not { } held) return Forward<HoldView, bool>(view);
            return Report(who!, Target(holdId), "HOLD_SETTLED: " + disposition, held.Hold.Kind == HoldKind.Legacy
                ? await store.RecordLegacyDispositionAsync(holdId, disposition, who!.RealUser, reason, operationId, ct).ConfigureAwait(false)
                : await store.RecordDispositionAsync(holdId, disposition, who!.RealUser, reason, operationId, ct).ConfigureAwait(false));
        }

        /// <summary>The operator vouches that one producer of the held attempt is gone, or that its work elsewhere has ended.</summary>
        public async Task<DispatchOutcome<bool>> AttestAsync(
            ExecutionIdentity? who, string holdId, string producerId, RetirementPart part, string reason, string acknowledgement,
            string operationId, CancellationToken ct = default)
        {
            if (!Allowed(who, AttestPermission, Target(holdId))) return Refuse<bool>(NotPermitted);
            var view = await ViewAsync(who!, holdId, ct).ConfigureAwait(false);
            if (view.Kind != DispatchOutcomeKind.Replayed || view.Value is not { } held) return Forward<HoldView, bool>(view);
            if (held.Producers.SingleOrDefault(p => p.ProducerId == producerId) is not { } producer) return Refuse<bool>(DispatchCodes.NotFound);

            var sighting = producer.LocalRetired ? ProducerSighting.Gone : await sight(producer, ct).ConfigureAwait(false);
            var assessed = await store.AssessProducerAsync(producerId, Assessor, sighting, ct).ConfigureAwait(false);
            if (assessed.Kind != DispatchOutcomeKind.Replayed || assessed.Value is not { } assessment) return Forward<ActivityAssessment, bool>(assessed);
            var outcome = Report(who!, Target(holdId), $"PRODUCER_RETIREMENT_ATTESTED: {part}", await store.AttestRetirementAsync(
                producerId, part, who!.RealUser, reason, acknowledgement, assessment, operationId, ct).ConfigureAwait(false));
            // Refused while another producer is open. The recovery sweep tries again.
            if (outcome.Kind is DispatchOutcomeKind.Acknowledged or DispatchOutcomeKind.Replayed)
                await store.CloseProducerSetAsync(held.Hold.AttemptId!, ct).ConfigureAwait(false);
            return outcome;
        }

        /// <summary>Lets the job be started again. Returns its new admission generation. Every open hold of the job must be listed and settled.</summary>
        public async Task<DispatchOutcome<long>> ReleaseAsync(
            ExecutionIdentity? who, string jobId, IReadOnlyList<string> holdIds, string reason, string operationId, CancellationToken ct = default)
        {
            if (!Allowed(who, ReconcilePermission, "JOB:" + jobId)) return Refuse<long>(NotPermitted);
            var kinds = new HashSet<HoldKind>();
            foreach (var holdId in holdIds)
            {
                var view = await ViewAsync(who!, holdId, ct).ConfigureAwait(false);
                if (view.Kind != DispatchOutcomeKind.Replayed) return Forward<HoldView, long>(view);
                if (view.Value is not { } held || held.Hold.JobId != jobId) return Refuse<long>(view.Code ?? DispatchCodes.NotFound);
                kinds.Add(held.Hold.Kind);
            }
            // The two kinds have separate transitions. Release the earlier history's holds first.
            if (kinds.Count > 1) return Refuse<long>(DispatchCodes.OtherHoldsOpen);
            if (kinds.Contains(HoldKind.Dispatch) || kinds.Count == 0)
                return Report(who!, "JOB:" + jobId, "HOLDS_RELEASED",
                    await store.ReleaseAsync(jobId, holdIds, who!.RealUser, reason, operationId, ct).ConfigureAwait(false));
            var legacy = await store.ReleaseLegacyAsync(jobId, holdIds, who!.RealUser, reason, operationId, ct).ConfigureAwait(false);
            return Report(who, "JOB:" + jobId, "HOLDS_RELEASED",
                new DispatchOutcome<long>(legacy.Kind, legacy.Value?.Generation ?? 0, legacy.Code, legacy.Error, legacy.ReconciliationAttemptId));
        }

        private async Task<DispatchOutcome<HoldView>> ViewAsync(ExecutionIdentity who, string holdId, CancellationToken ct)
        {
            var detail = await store.ReadHoldDetailAsync(who.TenantId, holdId, ct).ConfigureAwait(false);
            if (detail.Kind != DispatchOutcomeKind.Replayed || detail.Value is not { } hold) return Forward<HoldDetail, HoldView>(detail);
            if (hold.AttemptId is null) return new(detail.Kind, new HoldView(hold, []), null, null);
            var producers = await store.ReadProducersAsync(hold.AttemptId, ct).ConfigureAwait(false);
            return producers.Kind == DispatchOutcomeKind.Replayed && producers.Value is { } rows
                ? new(detail.Kind, new HoldView(hold, rows), null, null)
                : Forward<IReadOnlyList<HoldProducer>, HoldView>(producers);
        }

        private bool Allowed(ExecutionIdentity? who, string permission, string target)
        {
            if (who is not null && !string.IsNullOrWhiteSpace(who.RealUser) && isPermitted(who, permission)) return true;
            Emit(who, target, SecurityEventDecision.Denied, $"{NotPermitted}: {permission}");
            return false;
        }

        // An uncertain commit may have changed something, so it is reported. A refusal or a repeat has not.
        private static DispatchOutcome<T> Report<T>(ExecutionIdentity who, string target, string what, DispatchOutcome<T> outcome)
        {
            if (outcome.Kind is DispatchOutcomeKind.Acknowledged) Emit(who, target, SecurityEventDecision.Allowed, what);
            else if (!outcome.IsDefinite) Emit(who, target, SecurityEventDecision.Warning, what + " (outcome unknown)");
            return outcome;
        }

        private static void Emit(ExecutionIdentity? who, string target, SecurityEventDecision decision, string reason)
        {
            var name = string.IsNullOrWhiteSpace(who?.RealUser) ? "unknown" : who.RealUser;
            SecurityEventRuntime.Emit(SecurityEventContract.Create(
                decision == SecurityEventDecision.Allowed ? SecurityEventSeverity.Information : SecurityEventSeverity.Warning,
                decision == SecurityEventDecision.Denied ? SecurityEventType.OperationDenied : SecurityEventType.OverrideAttempt,
                name, string.IsNullOrWhiteSpace(who?.EffectiveUser) ? name : who.EffectiveUser, target, decision, reason) with
            {
                HostName = Environment.MachineName,
                TenantId = who?.TenantId
            });
        }

        private static string Target(string holdId) => "HOLD:" + holdId;

        private static DispatchOutcome<T> Refuse<T>(string? code) => new(DispatchOutcomeKind.Refused, default, code, null);

        private static DispatchOutcome<TOut> Forward<TIn, TOut>(DispatchOutcome<TIn> outcome) =>
            new(outcome.Kind, default, outcome.Code, outcome.Error, outcome.ReconciliationAttemptId);
    }

    internal sealed partial class DispatchAuthorityStore
    {
        /// <summary>The producers of one attempt, in the order they were registered.</summary>
        internal Task<DispatchOutcome<IReadOnlyList<HoldProducer>>> ReadProducersAsync(string attemptId, CancellationToken ct = default) =>
            RunAsync("READ", LockTarget.None, null, async tx =>
            {
                var rows = await tx.QueryAsync("SELECT * FROM producers WHERE attempt_id = @a ORDER BY registered_at_us, producer_id;", ("@a", attemptId)).ConfigureAwait(false);
                return Decision<IReadOnlyList<HoldProducer>>.Replay(rows.Select(row => new HoldProducer(
                    row.Str("producer_id")!, row.Str("producer_kind")!, row.Str("node_incarnation")!, row.Str("handle"), row.Str("local_state") == "Retired",
                    row.Str("remote_continuation")!, RemoteSettled(row))).ToList());
            }, ct);

        /// <summary>
        /// Checks every source that an attestation may rest on. The lease and the producer's own record come from this store,
        /// and <paramref name="sighting"/> from the host. Nothing here can ask a sandbox, a gateway or a remote receiver,
        /// so those checks say that there is no evidence.
        /// </summary>
        internal Task<DispatchOutcome<ActivityAssessment>> AssessProducerAsync(
            string producerId, string assessor, ProducerSighting sighting, CancellationToken ct = default) =>
            UpdateProducerAsync("ASSESS", producerId, async (tx, producer) =>
            {
                var attempt = await ReadAttemptAsync(tx, producer.Str("attempt_id")!).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("Attempt vanished under its lock.");
                bool leased;
                if (attempt.Str("job_id") is { } jobId)
                    leased = await ReadJobAsync(tx, jobId).ConfigureAwait(false) is { } job
                        && LeaseHeld(job, attempt.Str("lease_owner"), attempt.Long("lease_fence_token"), tx.NowUs, 0);
                else
                    leased = await tx.SingleAsync("SELECT lease_expires_us FROM occurrences WHERE occurrence_id = @o;", ("@o", attempt.Str("occurrence_id"))).ConfigureAwait(false)
                        is { } occurrence && occurrence.Long("lease_expires_us") > tx.NowUs;
                var sandbox = producer.Str("producer_kind") == HostedProcessRun.SandboxProducerKind;
                var settled = RemoteSettled(producer);
                ActivityCheck Elsewhere(string source) => new(source, false, settled, settled ? "the producer handed nothing on" : "not asked");
                return Decision<ActivityAssessment>.Replay(new ActivityAssessment(producerId, assessor, tx.NowUs,
                [
                    new(ActivitySources.ProducerHandle, sighting == ProducerSighting.Running, sighting != ProducerSighting.Unknown, sighting.ToString()),
                    new(ActivitySources.Lease, leased, true, leased ? "still held for the attempt" : "not held for the attempt"),
                    new(ActivitySources.SandboxAdmission, false, !sandbox, sandbox ? "not asked" : "not a sandbox"),
                    Elsewhere(ActivitySources.Gateway),
                    Elsewhere(ActivitySources.RemoteReceiver)
                ]));
            }, ct);

        private static bool RemoteSettled(Dictionary<string, object?> producer) =>
            producer.LongOr("remote_attested", 0) != 0
            || (producer.Str("remote_continuation") != RemoteContinuation.Unknown && producer.Str("handoff_accounting") != HandoffAccounting.Open);
    }
}
