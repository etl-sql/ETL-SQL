using System;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Orchestrator.Execution.WorkerProtocol;

namespace ETL_SQL.Orchestrator.Storage.Dispatch
{
    /// <summary>
    /// The per-launch, single-use delivery gate of a cold DD launch.
    /// The dispatcher creates one for exactly one <see cref="ColdWorkerLauncher.RunAsync"/> call, after T2. Its
    /// <see cref="TryEnterDeliveryPossibleAsync"/> checks that the launcher's binding is this launch's own attempt and
    /// assignment, takes its single use, runs T3 with the launcher's token, and returns true only on T3's commit
    /// acknowledgement. Any other outcome, including an unknown commit, is false: no byte is written and the launch ends
    /// with no fallback; recovery decides the attempt later. A replacement launcher gets a new gate and a
    /// new reservation, so it cannot inherit this grant.
    /// </summary>
    internal sealed class DurableDeliveryGate : IWorkerDeliveryGate
    {
        private readonly DispatchAuthorityStore _store;
        private readonly ColdLaunch _launch;
        private readonly string _reservationId;
        private readonly DispatchNode _node;
        private int _used;

        public DurableDeliveryGate(DispatchAuthorityStore store, ColdLaunch launch, string reservationId, DispatchNode node)
        {
            ArgumentNullException.ThrowIfNull(store);
            ArgumentNullException.ThrowIfNull(launch);
            ArgumentException.ThrowIfNullOrWhiteSpace(reservationId);
            ArgumentNullException.ThrowIfNull(node);
            _store = store;
            _launch = launch;
            _reservationId = reservationId;
            _node = node;
        }

        /// <summary>The T3 outcome of this gate's single use, for the dispatcher's recovery decision; null before it ran.</summary>
        public DispatchOutcome<AuthorizationGrant>? Outcome { get; private set; }

        public async Task<bool> TryEnterDeliveryPossibleAsync(WorkerAttemptBinding binding, CancellationToken cancellationToken)
        {
            if (!Guid.TryParseExact(_launch.AttemptId, "N", out var attemptId) || binding.AttemptId != attemptId
                || !Guid.TryParseExact(_launch.AssignmentId, "N", out var assignmentId) || binding.AssignmentId != assignmentId)
                return false;
            // Single use: a second call on this gate never reaches the store and never returns true.
            if (Interlocked.Exchange(ref _used, 1) != 0) return false;

            var outcome = await _store.ConfirmColdDeliveryAsync(_launch, _reservationId, _node, cancellationToken).ConfigureAwait(false);
            Outcome = outcome;
            return outcome.Kind == DispatchOutcomeKind.Acknowledged;
        }
    }
}
