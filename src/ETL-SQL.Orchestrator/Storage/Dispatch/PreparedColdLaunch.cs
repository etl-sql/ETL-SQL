using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Core.Governance.WorkerProtocol;
using ETL_SQL.Orchestrator.Execution.WorkerProtocol;
using ETL_SQL.Orchestrator.Scheduling;

namespace ETL_SQL.Orchestrator.Storage.Dispatch;

internal sealed record ColdAssignmentIdentity(string OccurrenceId, int AttemptNumber, string? TenantId,
    string? JobId, long? JobRevision, string ScriptSha256, long ScriptLength, string SpoolPath, WorkerAuditCapacity Capacity);

/// <summary>
/// Dormant DD dispatcher component. One private assignment copy, one T2 reservation and one
/// launcher invocation. The caller owns producer retirement and recovery of unacknowledged commits.
/// </summary>
internal sealed class PreparedColdLaunch
{
    private readonly ColdWorkerLaunchRequest _request;
    private readonly DispatchAuthorityStore _store;
    private readonly DispatchNode _node;
    private readonly bool _effectFree;
    private int _used;
    private readonly object _signalLock = new();
    private CancellationTokenSource? _running;
    private Task? _signal;

    internal ColdLaunch Launch { get; }
    internal ColdDispatchPreflight? Preflight { get; private set; }
    internal ColdTimingAssessment? Assessment { get; private set; }
    internal DispatchOutcome<ColdReservation>? Reservation { get; private set; }
    internal DispatchOutcome<TerminalRecord>? MarginClosure { get; private set; }
    internal DispatchOutcome<TerminalRecord>? Terminal { get; private set; }
    internal DurableDeliveryGate? Gate { get; private set; }

    /// <summary>How the worker's service session ended, or <see cref="ServiceSessionEnd.None"/> when there was none.</summary>
    internal ServiceSessionEnd ServiceEnd { get; private set; }

    /// <param name="effectFree">The parent found that the script cannot have an effect, so its failure is settled.</param>
    /// <param name="script">The script itself. Needed when it includes others, because the attempt is bound to all of them.</param>
    internal PreparedColdLaunch(DispatchAuthorityStore store, DispatchNode node, ColdWorkerLaunchRequest request,
        string owner, long fence, PolicyGate.Registration registration, DateTimeOffset now,
        ServiceOperationRegistry? services = null, bool effectFree = false, ReadOnlyMemory<byte> script = default)
    {
        _effectFree = effectFree;
        _store = store;
        _node = node;
        var bytes = WorkerAssignmentWriter.Serialize(request.Assignment);
        var assignment = WorkerAssignmentReader.Read(bytes, now);
        if (!bytes.AsSpan().SequenceEqual(WorkerAssignmentWriter.Serialize(assignment)))
            throw new InvalidOperationException("The assignment did not round trip.");
        if (assignment.AdHoc != (assignment.JobId is null) || (!assignment.AdHoc && assignment.JobRevision is null))
            throw new InvalidOperationException("The assignment job identity is inconsistent.");
        var view = registration.View;
        if (!registration.CanProceed || registration.AttemptId != assignment.AttemptId.ToString("N")
            || (view.IsEnrolled
                ? assignment.PolicyView is null || !assignment.PolicyView.AsSpan().SequenceEqual(WorkerPolicyView.Serialize(view))
                : assignment.PolicyView is not null || assignment.PolicyStatus != WorkerProtocolConstants.PolicyStatusStandalone))
            throw new InvalidOperationException("The registered policy does not match the assignment.");
        _request = request with { Assignment = assignment, ServiceChannel = services is null ? null : ServeAsync };

        // An operation that may still be working, or a worker that broke the protocol, leaves the result unproven.
        async Task<bool> ServeAsync(Stream channel, CancellationToken stop)
        {
            var session = new ServiceOperationSession(store, node, services, assignment.AttemptId, assignment.AssignmentId, new ServiceSessionLimits());
            ServiceEnd = await session.RunAsync(channel, channel, stop).ConfigureAwait(false);
            return ServiceEnd is ServiceSessionEnd.WorkerClosed or ServiceSessionEnd.TooManyRefusals;
        }

        var bound = assignment.ScriptSha256;
        if (assignment.Includes.Count > 0)
        {
            if (WorkerExecutionBindings.Sha256(script.Span) != assignment.ScriptSha256)
                throw new InvalidOperationException("The script is not the one in the assignment.");
            bound = ArtifactBinding.ComposeDigest(script.Span, new ArtifactBinding(assignment.Includes));
        }
        var runDirectory = WorkerAssignmentReader.RunDirectoryOf(assignment.ScriptPath);
        if (!Path.IsPathFullyQualified(runDirectory) || Path.GetFileName(runDirectory) != registration.AttemptId)
            throw new InvalidOperationException("The run directory is not bound to the attempt.");
        var identity = new ColdAssignmentIdentity(assignment.Binding.OccurrenceId, assignment.AttemptNumber,
            assignment.TenantId, assignment.JobId, assignment.JobRevision, bound, assignment.ScriptLength,
            WorkerAuditSpoolLayout.PathOf(runDirectory), assignment.Audit);
        Launch = new ColdLaunch(registration.AttemptId, assignment.AssignmentId.ToString("N"), Guid.NewGuid().ToString("N"),
            owner, fence, WorkerExecutionBindings.Sha256(bytes),
            assignment.State is null ? null : new ColdStateBase(assignment.JobId!, assignment.State.BaseRevision),
            registration, identity);
    }

    // Operator cancellation is attempt-scoped. Only an acknowledged T5 may signal a live worker.
    internal async Task<DispatchOutcome<bool>> CancelAsync(string actor, string operationId, CancellationToken ct)
    {
        var decision = await _store.CancelAsync(Launch.AttemptId, actor, operationId, ct).ConfigureAwait(false);
        if (decision.Kind is DispatchOutcomeKind.Unknown or DispatchOutcomeKind.RolledBack)
            decision = await _store.CancelAsync(Launch.AttemptId, actor, operationId, ct).ConfigureAwait(false);
        if (decision is { Kind: DispatchOutcomeKind.Acknowledged, Value: true })
        {
            Task? signal;
            lock (_signalLock)
                signal = _signal ??= _running?.CancelAsync();
            if (signal is not null) await signal.ConfigureAwait(false);
        }
        return decision;
    }

    // The run token is for host lifetime. Operator requests go through CancelAsync.
    internal async Task<ColdWorkerOutcome?> RunCheckedAsync(string nodeIncarnation, TimeSpan leaseDuration,
        Microsoft.Extensions.Logging.ILogger logger, CancellationToken ct)
    {
        TakeLaunch();
        Preflight = await ColdDispatchPreflight.CheckAsync(_store.Provider, leaseDuration, _request.StartupTimeout,
            _request.GateTimeout, _request.DeliveryTimeout, logger, ct).ConfigureAwait(false);
        return await RunAssessedAsync(nodeIncarnation, Preflight.Assessment, ct).ConfigureAwait(false);
    }

    private void TakeLaunch()
    {
        if (Interlocked.Exchange(ref _used, 1) != 0)
            throw new InvalidOperationException("This launch has already been used.");
    }

    // Test seam for deterministic boundary values independent of the database configuration.
    internal async Task<ColdWorkerOutcome?> RunWithTestAllowanceAsync(string nodeIncarnation, TimeSpan leaseDuration,
        TimeSpan commitAllowance, CancellationToken ct)
    {
        TakeLaunch();
        var assessment = ColdTiming.Assess(leaseDuration, commitAllowance,
            _request.StartupTimeout, _request.GateTimeout, _request.DeliveryTimeout);
        return await RunAssessedAsync(nodeIncarnation, assessment, ct).ConfigureAwait(false);
    }

    private async Task<ColdWorkerOutcome?> RunAssessedAsync(string nodeIncarnation, ColdTimingAssessment assessment, CancellationToken ct)
    {
        Assessment = assessment;
        if (Assessment.Timing is not { } timing) return null;

        Reservation = await _store.ReserveColdAsync(Launch, nodeIncarnation, timing, ct).ConfigureAwait(false);
        if (Reservation is { Kind: DispatchOutcomeKind.Refused, Code: DispatchCodes.LeaseMarginInsufficient })
        {
            WorkerGateCapacity.Shared.RecordSaturation();
            MarginClosure = await SettleAsync(() => _store.CloseInsufficientMarginAsync(Launch, CancellationToken.None)).ConfigureAwait(false);
        }
        if (Reservation.Kind == DispatchOutcomeKind.Unknown)
            Terminal = await SettleAsync(() => _store.CloseUnconfirmedReservationAsync(Launch, CancellationToken.None)).ConfigureAwait(false);
        if (Reservation.Kind != DispatchOutcomeKind.Acknowledged) return null;
        Gate = new DurableDeliveryGate(_store, Launch, Reservation.Value!.ReservationId, _node);
        using var running = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lock (_signalLock) _running = running;
        ColdWorkerOutcome outcome;
        try
        {
            outcome = await ColdWorkerLauncher.RunAsync(_request, Gate, running.Token).ConfigureAwait(false);
        }
        finally
        {
            Task? signal;
            lock (_signalLock)
            {
                _running = null;
                signal = _signal;
            }
            // The requester observes callback errors. They cannot suppress durable disposition.
            if (signal is not null) await signal.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
        // Caller cancellation ends the launch. It must not suppress the durable disposition.
        Terminal = await SettleAsync(() => RecordObservationAsync(outcome, CancellationToken.None)).ConfigureAwait(false);
        return outcome;
    }

    // Retry only the idempotent disposition once, never reservation, authorization or execution.
    // A second uncertain outcome stays visible for recovery.
    private static async Task<DispatchOutcome<TerminalRecord>> SettleAsync(Func<Task<DispatchOutcome<TerminalRecord>>> write)
    {
        var first = await write().ConfigureAwait(false);
        return first.Kind is DispatchOutcomeKind.Unknown or DispatchOutcomeKind.RolledBack
            ? await write().ConfigureAwait(false)
            : first;
    }

    private Task<DispatchOutcome<TerminalRecord>> RecordObservationAsync(ColdWorkerOutcome outcome, CancellationToken ct)
    {
        var id = Launch.AttemptId;
        if (outcome.Observation is ColdWorkerObservation.NotLaunched or ColdWorkerObservation.NotDelivered)
        {
            // The gate may have committed even when no byte was sent. The locked reservation decides.
            var reason = outcome.Reason switch
            {
                ColdWorkerReasons.DeliveryGateSaturated => ColdWorkerReasons.DeliveryGateSaturated,
                ColdWorkerReasons.Cancelled => ColdWorkerReasons.Cancelled,
                ColdWorkerReasons.DeliveryGateTimeout or ColdWorkerReasons.DeliveryRefused => "CONFIRMATION_UNACKNOWLEDGED",
                _ => "LAUNCH_ENDED_BEFORE_DELIVERY"
            };
            // A timeout can precede the gate's answer. Only a locked open reservation can retain a retry.
            var retryable = !outcome.Cancelled && Launch.Policy is { CanProceed: true } && outcome.Reason switch
            {
                ColdWorkerReasons.DeliveryGateSaturated or ColdWorkerReasons.DeliveryGateTimeout => true,
                ColdWorkerReasons.DeliveryRefused => Gate?.Outcome is
                { Kind: DispatchOutcomeKind.RolledBack or DispatchOutcomeKind.Unknown }
                    or { Code: DispatchCodes.ReservationExpired or DispatchCodes.RevisionChanged },
                _ => false
            };
            return _store.CloseColdLaunchAsync(id, Launch.LaunchId, reason, retryable, ct);
        }

        if (Gate?.Outcome?.Kind != DispatchOutcomeKind.Acknowledged)
            return _store.RecordUnresolvedAsync(id, "DELIVERY_UNCERTAIN", ct);

        return outcome switch
        {
            { Observation: ColdWorkerObservation.Rejected, RejectionSha256: { } rejection } =>
                _store.RecordTerminalAsync(id, TerminalEvidenceClass.Tte0Rejected, rejection, ct),
            { Observation: ColdWorkerObservation.Completed, ResultExitCode: 0, ResultSha256: { } digest } =>
                _store.RecordTerminalWithStateAsync(id, TerminalEvidenceClass.Tte1Success, digest, outcome.ResultState, ct),
            { Observation: ColdWorkerObservation.Completed, ResultSha256: { } failure } when _effectFree =>
                _store.RecordTerminalAsync(id, TerminalEvidenceClass.Tte2NoEffectFailure, failure, ct),
            // Nothing proves that a failed run had no effect, or that its operations are accounted for.
            { Observation: ColdWorkerObservation.Completed } => _store.RecordUnresolvedAsync(id, "FAILED_OUTCOME_UNSETTLED", ct),
            { Observation: ColdWorkerObservation.AcceptedNoResult } => _store.RecordUnresolvedAsync(id, "RESULT_LOST", ct),
            _ => _store.RecordUnresolvedAsync(id, "DELIVERY_UNCERTAIN", ct)
        };
    }
}
