using ETL_SQL.Core.Governance;
using ETL_SQL.Orchestrator.Scheduling;

namespace ETL_SQL.Orchestrator.Storage.Dispatch;

internal sealed record PolicyChangeAction(
    string AttemptId,
    bool FenceDurable,
    DispatchOutcome<long> FirstFence,
    DispatchOutcome<long>? RetryFence,
    DispatchOutcome<bool> CancelOutcome);

internal sealed record ColdCutoverHealthSnapshot(
    bool Enabled,
    bool StartupBarrierComplete,
    int SchemaVersion,
    int ActiveWorkers,
    int PendingAudits,
    int OpenHolds,
    int ActiveQuarantines,
    bool CapacitySaturated);

/// <summary>
/// Encapsulates the inactive-by-default durable dispatch cutover runtime: enforces audited
/// activation (<c>AS-2</c>, unsuspended), explicit liveness evidence, and a lifetime-held
/// exclusive <see cref="AuditRecoveryOwnershipLease"/> before permitting launches or retention.
/// </summary>
internal sealed class ColdCutoverRuntime : IDisposable
{
    public const string StartupBarrierPendingCode = "STARTUP_BARRIER_PENDING";
    public const string DisabledCode = "DURABLE_DISPATCH_DISABLED";

    private readonly ColdCutoverOptions _options;
    private readonly DispatchAuthorityStore _store;
    private readonly ColdJobDispatcher _dispatcher;
    private readonly PolicyFenceCoordinator _policyCoordinator;
    private readonly bool _hasExplicitLivenessEvidence;
    private readonly Func<CancellationToken, Task<bool>> _liveWorkerProbe;
    private readonly Func<bool>? _isCapacitySaturated;
    private AuditRecoveryOwnershipLease? _ownershipLease;
    private int _startupBarrierComplete;

    internal ColdCutoverRuntime(
        ColdCutoverOptions options,
        DispatchAuthorityStore store,
        ColdJobDispatcher dispatcher,
        Func<CancellationToken, Task<bool>>? hasExternalLiveWorkers = null,
        Func<bool>? isCapacitySaturated = null,
        TimeProvider? clock = null,
        Action<PolicyFenceCoordinator.NonDurableFenceEvent>? onNonDurableFence = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        var pendingJournalPath = string.IsNullOrWhiteSpace(options.RunRoot)
            ? null
            : Path.Combine(options.RunRoot, "pending-policy-fences.json");
        _policyCoordinator = new PolicyFenceCoordinator(
            dispatcher.PolicyGate,
            store,
            clock ?? TimeProvider.System,
            logger: dispatcher.Logger,
            onSecurityEvent: onNonDurableFence,
            pendingJournalPath: pendingJournalPath);
        _hasExplicitLivenessEvidence = hasExternalLiveWorkers is not null;
        _liveWorkerProbe = ColdHostLiveWorkerProbe.Create(
            dispatcher,
            hasExternalLiveWorkers,
            string.IsNullOrWhiteSpace(options.RunRoot) ? null : new ColdWorkerLivenessRegistry(options.RunRoot),
            options.NodeId);
        _isCapacitySaturated = isCapacitySaturated;
    }

    internal bool IsEnabled => _options.Enabled;
    internal bool StartupBarrierComplete => Volatile.Read(ref _startupBarrierComplete) == 1;
    internal Func<CancellationToken, Task<bool>> LiveWorkerProbe => _liveWorkerProbe;

    /// <summary>
    /// Executes the exclusive startup audit-recovery barrier and retains root ownership until
    /// <see cref="Dispose"/> is called. Fails closed if durable dispatch is disabled, options are
    /// invalid, no audited AS-2 activation exists, no explicit liveness evidence was supplied,
    /// roots are owned elsewhere, or any live worker is reported.
    /// </summary>
    internal async Task<AuditSweep> RunStartupBarrierAsync(
        ISecurityEventOutbox enrolledOutbox,
        CancellationToken ct = default)
    {
        if (!_options.Enabled)
            throw new InvalidOperationException(DisabledCode);

        _options.ValidateWhenEnabled();
        DispatchTableBackupClassification.VerifyFrozenSchemaVersion();

        // A configuration setting alone must never open the barrier; require audited AS-2 activation.
        var activation = await _store.ReadActivationStateAsync(ct).ConfigureAwait(false);
        if (activation.Kind != DispatchOutcomeKind.Replayed
            || activation.Value.Level != ActivationLevels.As2
            || activation.Value.Suspended)
        {
            throw new InvalidOperationException("Durable dispatch requires an active audited AS-2 activation record.");
        }

        // Never treat missing evidence about workers from an earlier process as "no live workers".
        if (!_hasExplicitLivenessEvidence)
            throw new InvalidOperationException("Startup barrier requires explicit live-worker liveness evidence.");

        // Hold exclusive ownership of both roots for the full lifetime of this runtime.
        var lease = _ownershipLease ?? AuditRecoveryOwnershipLease.Acquire(_options.RunRoot!, _options.QuarantineRoot!);
        try
        {
            var sweep = await _store.RecoverAuditsUnderLeaseAsync(
                lease,
                _options.QuarantineRoot!,
                enrolledOutbox,
                startup: true,
                ct,
                hasLiveWorkers: _liveWorkerProbe).ConfigureAwait(false);

            _ownershipLease = lease;
            Interlocked.Exchange(ref _startupBarrierComplete, 1);
            return sweep;
        }
        catch
        {
            if (_ownershipLease is null)
                lease.Dispose();
            throw;
        }
    }

    internal Task<ColdJobResult> TriggerAsync(ColdJobStart start, CancellationToken ct = default)
    {
        if (!_options.Enabled)
            return Task.FromResult(new ColdJobResult(DispatchTriggerStatus.Refused, null, DisabledCode));
        if (!StartupBarrierComplete)
            return Task.FromResult(new ColdJobResult(DispatchTriggerStatus.Refused, null, StartupBarrierPendingCode));
        return _dispatcher.TriggerAsync(start, ct);
    }

    internal Task<ColdJobResult> RunScheduledAsync(string jobId, CancellationToken ct = default)
    {
        if (!_options.Enabled)
            return Task.FromResult(new ColdJobResult(DispatchTriggerStatus.Refused, null, DisabledCode));
        if (!StartupBarrierComplete)
            return Task.FromResult(new ColdJobResult(DispatchTriggerStatus.Refused, null, StartupBarrierPendingCode));
        return _dispatcher.RunScheduledAsync(jobId, ct);
    }

    internal Task<ColdJobResult> RunAdHocAsync(ColdAdHocStart start, CancellationToken ct = default)
    {
        if (!_options.Enabled)
            return Task.FromResult(new ColdJobResult(DispatchTriggerStatus.Refused, null, DisabledCode));
        if (!StartupBarrierComplete)
            return Task.FromResult(new ColdJobResult(DispatchTriggerStatus.Refused, null, StartupBarrierPendingCode));
        return _dispatcher.RunAdHocAsync(start, ct);
    }

    internal Task<DispatchOutcome<bool>> CancelAsync(
        string attemptId, string actor, string operationId, CancellationToken ct = default)
    {
        if (!_options.Enabled)
            return Task.FromResult(new DispatchOutcome<bool>(DispatchOutcomeKind.Refused, false, DisabledCode, null));
        return _dispatcher.CancelAsync(attemptId, actor, operationId, ct);
    }

    /// <summary>
    /// Applies a policy change to running attempts through <see cref="PolicyFenceCoordinator"/>
    /// (fencing in-memory immediately, retrying non-durable fences with security events, and
    /// persisting pending fences across restarts), then requests cancellation/termination for
    /// every affected attempt. No-op when durable dispatch is disabled.
    /// </summary>
    internal async Task<IReadOnlyList<PolicyChangeAction>> ApplyPolicyChangeAsync(
        EffectiveEnterprisePolicy parent,
        PolicyChange change,
        string actor,
        string operationIdPrefix,
        CancellationToken ct = default)
    {
        if (!_options.Enabled)
            return Array.Empty<PolicyChangeAction>();

        var fenced = await _policyCoordinator.ApplyAsync(parent, change, ct).ConfigureAwait(false);
        var actions = new List<PolicyChangeAction>(fenced.Count);
        foreach (var item in fenced)
        {
            var cancel = await _dispatcher.CancelAsync(
                item.AttemptId, actor, $"{operationIdPrefix}:{item.AttemptId}", ct).ConfigureAwait(false);
            actions.Add(new PolicyChangeAction(item.AttemptId, item.Durable, item.First, item.Retry, cancel));
        }
        return actions;
    }

    /// <summary>
    /// Runs dispatch-aware retention pruning only after the startup barrier has passed.
    /// </summary>
    internal async Task<DispatchOutcome<int>> RunRetentionCycleAsync(
        TimeSpan? retention = null,
        int limit = 500,
        CancellationToken ct = default)
    {
        if (!_options.Enabled)
            return new DispatchOutcome<int>(DispatchOutcomeKind.Refused, 0, DisabledCode, null);
        if (!StartupBarrierComplete)
            return new DispatchOutcome<int>(DispatchOutcomeKind.Refused, 0, StartupBarrierPendingCode, null);

        var window = retention ?? _options.RetentionWindow;
        var fullRuns = await _store.PruneRunsAsync(window, limit, ct).ConfigureAwait(false);
        if (fullRuns.Kind != DispatchOutcomeKind.Acknowledged)
            return fullRuns;

        var historyOnly = await _store.PruneOrdinaryHistoryAsync(window, limit, ct).ConfigureAwait(false);
        if (historyOnly.Kind != DispatchOutcomeKind.Acknowledged)
            return new DispatchOutcome<int>(historyOnly.Kind, fullRuns.Value + historyOnly.Value, historyOnly.Code, historyOnly.Error);

        return new DispatchOutcome<int>(DispatchOutcomeKind.Acknowledged, fullRuns.Value + historyOnly.Value, null, null);
    }

    internal async Task<ColdCutoverHealthSnapshot> GetHealthSnapshotAsync(CancellationToken ct = default)
    {
        if (!_options.Enabled)
        {
            return new ColdCutoverHealthSnapshot(
                Enabled: false,
                StartupBarrierComplete: false,
                SchemaVersion: DispatchSchema.SchemaVersion,
                ActiveWorkers: 0,
                PendingAudits: 0,
                OpenHolds: 0,
                ActiveQuarantines: 0,
                CapacitySaturated: false);
        }

        var pending = await _store.PendingAuditsAsync(ct: ct).ConfigureAwait(false);
        var holds = await _store.ReadHoldMetricsAsync(ct).ConfigureAwait(false);
        var quarantines = await _store.ReadRestoreInventoryAsync(ct: ct).ConfigureAwait(false);

        return new ColdCutoverHealthSnapshot(
            Enabled: true,
            StartupBarrierComplete: StartupBarrierComplete,
            SchemaVersion: DispatchSchema.SchemaVersion,
            ActiveWorkers: _dispatcher.LiveWorkerCount,
            PendingAudits: pending.Value?.Count ?? -1,
            OpenHolds: holds.Value?.Open ?? -1,
            ActiveQuarantines: quarantines.Value?.Quarantines.Count ?? -1,
            CapacitySaturated: _isCapacitySaturated?.Invoke() ?? false);
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref _startupBarrierComplete, 0);
        _policyCoordinator.DisposeAsync().AsTask().GetAwaiter().GetResult();
        var lease = Interlocked.Exchange(ref _ownershipLease, null);
        lease?.Dispose();
    }
}
