using System.Data.Common;
using ETL_SQL.Core.Governance;

namespace ETL_SQL.Orchestrator.Storage.Dispatch;

/// <summary>
/// Operator and administrator facade over durable dispatch hold reconciliation, attestation,
/// release, fencing, quarantine management, and schema verification.
/// Enforces tenant scoping and separate <c>dispatch.reconcile</c> / <c>dispatch.reconcile.attest</c>
/// permissions through <see cref="HoldOperations"/>.
/// </summary>
internal sealed class ColdCutoverOperatorService(
    DispatchAuthorityStore store,
    HoldOperations holds)
{
    public Task<DispatchOutcome<OpenHoldPage>> ListHoldsAsync(
        ExecutionIdentity? who,
        string? jobId = null,
        string? reason = null,
        TimeSpan? minAge = null,
        int limit = 100,
        CancellationToken ct = default) =>
        holds.ListAsync(who, jobId, reason, minAge, limit, ct);

    public Task<DispatchOutcome<HoldView>> GetHoldAsync(
        ExecutionIdentity? who, string holdId, CancellationToken ct = default) =>
        holds.ReadAsync(who, holdId, ct);

    public Task<DispatchOutcome<bool>> SettleHoldAsync(
        ExecutionIdentity? who,
        string holdId,
        HoldDisposition disposition,
        string reason,
        string operationId,
        CancellationToken ct = default) =>
        holds.SettleAsync(who, holdId, disposition, reason, operationId, ct);

    public Task<DispatchOutcome<bool>> AttestHoldAsync(
        ExecutionIdentity? who,
        string holdId,
        string producerId,
        RetirementPart part,
        string reason,
        string acknowledgement,
        string operationId,
        CancellationToken ct = default) =>
        holds.AttestAsync(who, holdId, producerId, part, reason, acknowledgement, operationId, ct);

    public Task<DispatchOutcome<long>> ReleaseHoldAsync(
        ExecutionIdentity? who,
        string jobId,
        IReadOnlyList<string> holdIds,
        string reason,
        string operationId,
        CancellationToken ct = default) =>
        holds.ReleaseAsync(who, jobId, holdIds, reason, operationId, ct);

    public Task<DispatchOutcome<NodeFenceReport>> FenceAsync(
        IReadOnlyList<(string NodeId, NodeAuthorityStore Authority)> nodes,
        string actor,
        string reason,
        CancellationToken ct = default) =>
        DispatchRecoveryTools.FenceAsync(store, nodes, actor, reason, ct);

    public Task<DispatchOutcome<RecoveryInterval>> ReadRecoveryIntervalAsync(CancellationToken ct = default) =>
        store.ReadRecoveryIntervalAsync(ct);

    public Task<DispatchOutcome<bool>> ReleaseQuarantineAsync(
        string scopeKind, string scopeId, string actor, string reason, CancellationToken ct = default) =>
        store.ReleaseQuarantineAsync(scopeKind, scopeId, actor, reason, ct);

    public Task<IReadOnlyList<string>> VerifySchemaAsync(
        DispatchStoreProvider provider, DbConnection connection, DbTransaction transaction, CancellationToken ct = default) =>
        DispatchSchema.ValidateAsync(provider, connection, transaction, ct);

    public Task<DispatchOutcome<bool>> OpenJobStartsAsync(
        ColdCutoverOptions options,
        string actor,
        string reason,
        string operationId,
        IReadOnlyList<NodeAuthorityStore> nodes,
        ISecurityEventOutbox enrolledOutbox,
        Func<CancellationToken, Task<bool>> hasLiveWorkers,
        CancellationToken ct = default) =>
        new ColdAuthorityTransitionService(store, options)
            .OpenJobStartsAsync(actor, reason, operationId, nodes, enrolledOutbox, hasLiveWorkers, ct);

    public Task<DispatchOutcome<IReadOnlyList<HeldCompletionDelivery>>> ListHeldDeliveriesAsync(
        string? consumerId = null, int limit = 100, CancellationToken ct = default) =>
        store.ListHeldCompletionDeliveriesAsync(consumerId, limit, ct);

    public Task<DispatchOutcome<bool>> SettleHeldDeliveryAsync(
        string consumerId,
        string completionId,
        HeldDeliveryResolution resolution,
        string actor,
        string reason,
        string operationId,
        CancellationToken ct = default) =>
        store.SettleHeldCompletionDeliveryAsync(consumerId, completionId, resolution, actor, reason, operationId, ct);

    public Task<DispatchOutcome<bool>> AttestCompletionSenderLostAsync(
        string consumerId,
        string completionId,
        string actor,
        string reason,
        string operationId,
        CancellationToken ct = default) =>
        store.AttestCompletionDeliverySenderLostAsync(consumerId, completionId, actor, reason, operationId, ct);

    public IReadOnlyList<ColdWorkerLivenessInspection> ListWorkerLivenessRecords(string runRoot) =>
        new ColdWorkerLivenessRegistry(runRoot).InspectAllRecords();

    /// <summary>
    /// Audited operator clear for an orphaned, foreign-host, foreign-container, or corrupt worker
    /// liveness record. Refuses to clear a confirmed live local worker process.
    /// </summary>
    public async Task<DispatchOutcome<bool>> ClearOrphanedWorkerLivenessRecordAsync(
        string runRoot,
        string attemptIdOrFileName,
        string actor,
        string reason,
        string operationId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(actor) || string.IsNullOrWhiteSpace(reason) || string.IsNullOrWhiteSpace(operationId))
            return new DispatchOutcome<bool>(DispatchOutcomeKind.Refused, false, DispatchCodes.AcknowledgementRequired, null);

        var registry = new ColdWorkerLivenessRegistry(runRoot);
        var entries = registry.InspectAllRecords();
        var match = entries.FirstOrDefault(e =>
            string.Equals(e.FileName, attemptIdOrFileName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(e.Record?.AttemptId, attemptIdOrFileName, StringComparison.OrdinalIgnoreCase));
        if (match is null)
            return new DispatchOutcome<bool>(DispatchOutcomeKind.Refused, false, DispatchCodes.NotFound, null);
        if (match.IsConfirmedLocalLive)
            return new DispatchOutcome<bool>(DispatchOutcomeKind.Refused, false, DispatchCodes.ProducersOutstanding, null);

        var audit = await store.RecordWorkerLivenessClearAsync(
            match.FileName, actor, reason, operationId,
            $"reason={match.Reason};host={match.Record?.HostIdentity ?? "none"};container={match.Record?.ContainerIdentity ?? "none"}",
            ct).ConfigureAwait(false);
        if (audit.Kind != DispatchOutcomeKind.Acknowledged)
            return audit;

        registry.RemoveRecordFileByOperator(match.FileName);
        return audit;
    }
}
