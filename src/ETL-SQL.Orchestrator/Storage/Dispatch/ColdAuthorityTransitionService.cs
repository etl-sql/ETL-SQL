using ETL_SQL.Core.Governance;

namespace ETL_SQL.Orchestrator.Storage.Dispatch;

internal sealed record AuthorityTransitionResult(
    bool Completed,
    bool ResumedFromIntermediate,
    bool RemainedSuspended,
    string FinalLevel,
    long FinalGeneration,
    AuditSweep StartupSweep);

/// <summary>
/// Executes a single audited authority transition sequence (<c>AS-0 -&gt; suspended AS-1 -&gt; suspended AS-2</c>)
/// with exclusive dispatch root ownership, fail-closed live-worker verification, durable
/// suspension across every intermediate and final state, proof re-verification across every node,
/// unsettled-work refusal, startup audit barrier verification, and idempotent interruption
/// recovery. Opening job starts is strictly a separate audited action via <see cref="OpenJobStartsAsync"/>.
/// </summary>
internal sealed class ColdAuthorityTransitionService(
    DispatchAuthorityStore store,
    ColdCutoverOptions options)
{
    internal async Task<AuthorityTransitionResult> TransitionToAs2Async(
        string actor,
        string reason,
        IReadOnlyList<NodeAuthorityStore> nodes,
        ISecurityEventOutbox enrolledOutbox,
        Func<CancellationToken, Task<bool>> hasLiveWorkers,
        Func<CancellationToken, Task>? onIntermediateAs1Suspended = null,
        CancellationToken ct = default,
        Func<string, CancellationToken, Task>? onTransitionCheckpoint = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        ArgumentNullException.ThrowIfNull(nodes);
        ArgumentNullException.ThrowIfNull(enrolledOutbox);
        if (hasLiveWorkers is null)
            throw new InvalidOperationException("Authority transition requires a live-worker probe.");
        if (nodes.Count == 0)
            throw new ArgumentException("At least one node authority store is required.", nameof(nodes));

        options.ValidateWhenEnabled();
        DispatchTableBackupClassification.VerifyFrozenSchemaVersion();
        var tableProblems = DispatchTableBackupClassification.ValidateCompleteness();
        if (tableProblems.Count > 0)
            throw new InvalidOperationException("Dispatch backup table classification is incomplete: " + string.Join("; ", tableProblems));

        // 1. Refuse immediately if any live worker is present before touching authority state.
        if (await hasLiveWorkers(ct).ConfigureAwait(false))
            throw new InvalidOperationException("Authority transition refused while a worker process is running.");

        // 2. Suspend new job starts immediately before inspecting or changing activation level.
        var initialSuspend = await store.SuspendAsync($"AUTHORITY_TRANSITION_BEGIN: {reason}", ct).ConfigureAwait(false);
        if (initialSuspend.Kind != DispatchOutcomeKind.Acknowledged)
            throw new InvalidOperationException($"Failed to suspend dispatch before transition ({initialSuspend.Code}).");
        if (onTransitionCheckpoint is not null)
            await onTransitionCheckpoint("after-initial-suspend", ct).ConfigureAwait(false);

        var state = await store.ReadActivationStateAsync(ct).ConfigureAwait(false);
        if (state.Kind != DispatchOutcomeKind.Replayed)
            throw new InvalidOperationException($"Failed to read activation state ({state.Code}).");

        var currentRank = ActivationLevels.Rank(state.Value.Level);
        var as1Rank = ActivationLevels.Rank(ActivationLevels.As1)!.Value;
        var as2Rank = ActivationLevels.Rank(ActivationLevels.As2)!.Value;
        var resumedFromIntermediate = currentRank == as1Rank;

        // 3. Enter AS-1 while atomically keeping starts suspended in the same transaction.
        if (currentRank is null || currentRank < as1Rank)
        {
            var as1 = await store.ActivateAsync(
                ActivationLevels.As1, actor, $"{reason} [stage=AS-1]", nodes, ct, keepSuspended: true).ConfigureAwait(false);
            if (as1.Kind != DispatchOutcomeKind.Acknowledged)
                throw new InvalidOperationException($"Failed to transition to AS-1 ({as1.Code}).");
        }
        else if (currentRank == as1Rank && !state.Value.Suspended)
        {
            var rehold = await store.SuspendAsync($"AUTHORITY_TRANSITION_AS1_RESUME: {reason}", ct).ConfigureAwait(false);
            if (rehold.Kind != DispatchOutcomeKind.Acknowledged)
                throw new InvalidOperationException($"Failed to suspend dispatch while resuming AS-1 ({rehold.Code}).");
        }

        if (onIntermediateAs1Suspended is not null)
            await onIntermediateAs1Suspended(ct).ConfigureAwait(false);
        if (onTransitionCheckpoint is not null)
            await onTransitionCheckpoint("after-as1-activate", ct).ConfigureAwait(false);

        // 4. Verify intermediate invariants under exclusive ownership: starts suspended,
        //    recorded node activation proofs match the store, no unsettled attempts/holds remain,
        //    zero live workers, and clean startup audit barrier sweep.
        await VerifyNodeProofsAsync(nodes, ct).ConfigureAwait(false);

        var midState = await store.ReadActivationStateAsync(ct).ConfigureAwait(false);
        if (midState.Kind != DispatchOutcomeKind.Replayed || !midState.Value.Suspended)
            throw new InvalidOperationException("Intermediate AS-1 invariant failed: dispatch must remain suspended.");

        var unsettled = await store.CountUnsettledTransitionWorkAsync(ct).ConfigureAwait(false);
        if (unsettled.Kind != DispatchOutcomeKind.Replayed || unsettled.Value > 0)
            throw new InvalidOperationException($"Intermediate AS-1 invariant failed: {unsettled.Value} unsettled attempt(s) or hold(s) remain.");

        if (await hasLiveWorkers(ct).ConfigureAwait(false))
            throw new InvalidOperationException("Intermediate AS-1 invariant failed: a live worker was detected.");

        var sweep = await store.RecoverAuditsAsync(
            options.QuarantineRoot!, enrolledOutbox, startup: true, ct, hasLiveWorkers).ConfigureAwait(false);
        if (sweep.Faults > 0)
            throw new InvalidOperationException($"Intermediate AS-1 audit barrier reported {sweep.Faults} fault(s); staying at suspended AS-1.");
        if (onTransitionCheckpoint is not null)
            await onTransitionCheckpoint("after-as1-barrier", ct).ConfigureAwait(false);

        // 5. Advance to AS-2 while atomically keeping starts suspended. Opening starts is ALWAYS
        //    a separate audited operator action (OpenJobStartsAsync).
        if (currentRank is null || currentRank < as2Rank)
        {
            var as2 = await store.ActivateAsync(
                ActivationLevels.As2, actor, $"{reason} [stage=AS-2]", nodes, ct, keepSuspended: true).ConfigureAwait(false);
            if (as2.Kind != DispatchOutcomeKind.Acknowledged)
                throw new InvalidOperationException($"Failed to transition to AS-2 ({as2.Code}).");
        }
        else if (!state.Value.Suspended)
        {
            var finalSuspend = await store.SuspendAsync($"AUTHORITY_TRANSITION_COMPLETE_SUSPENDED: {reason}", ct).ConfigureAwait(false);
            if (finalSuspend.Kind != DispatchOutcomeKind.Acknowledged)
                throw new InvalidOperationException($"Failed to keep dispatch suspended after transition ({finalSuspend.Code}).");
        }

        await VerifyNodeProofsAsync(nodes, ct).ConfigureAwait(false);
        if (onTransitionCheckpoint is not null)
            await onTransitionCheckpoint("after-as2-activate", ct).ConfigureAwait(false);

        var finalState = await store.ReadActivationStateAsync(ct).ConfigureAwait(false);
        if (finalState.Kind != DispatchOutcomeKind.Replayed || !finalState.Value.Suspended)
            throw new InvalidOperationException("Final transition invariant failed: dispatch must remain suspended.");

        return new AuthorityTransitionResult(
            Completed: true,
            ResumedFromIntermediate: resumedFromIntermediate,
            RemainedSuspended: finalState.Value.Suspended,
            FinalLevel: finalState.Value.Level,
            FinalGeneration: finalState.Value.Generation,
            StartupSweep: sweep);
    }

    /// <summary>
    /// Separate audited operator action that opens job starts after a completed transition to
    /// suspended <c>AS-2</c>, verifying live-worker absence, audit barrier cleanliness, zero
    /// unsettled work, and matching node proofs before clearing suspension.
    /// </summary>
    internal async Task<DispatchOutcome<bool>> OpenJobStartsAsync(
        string actor,
        string reason,
        string operationId,
        IReadOnlyList<NodeAuthorityStore> nodes,
        ISecurityEventOutbox enrolledOutbox,
        Func<CancellationToken, Task<bool>> hasLiveWorkers,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
        ArgumentNullException.ThrowIfNull(nodes);
        ArgumentNullException.ThrowIfNull(enrolledOutbox);
        if (hasLiveWorkers is null)
            throw new InvalidOperationException("Opening job starts requires a live-worker probe.");

        if (await hasLiveWorkers(ct).ConfigureAwait(false))
            throw new InvalidOperationException("Cannot open job starts while a worker process is running.");

        var sweep = await store.RecoverAuditsAsync(
            options.QuarantineRoot!, enrolledOutbox, startup: true, ct, hasLiveWorkers).ConfigureAwait(false);
        if (sweep.Faults > 0)
            throw new InvalidOperationException($"Cannot open job starts: audit barrier reported {sweep.Faults} fault(s).");

        return await store.OpenJobStartsAsync(actor, reason, operationId, nodes, ct).ConfigureAwait(false);
    }

    private async Task VerifyNodeProofsAsync(IReadOnlyList<NodeAuthorityStore> nodes, CancellationToken ct)
    {
        var full = await store.ReadFullActivationRecordAsync(ct).ConfigureAwait(false);
        if (full.Kind != DispatchOutcomeKind.Replayed
            || string.IsNullOrWhiteSpace(full.Value.ActivationId)
            || full.Value.Generation <= 0
            || string.IsNullOrWhiteSpace(full.Value.StoreIdentity))
        {
            throw new InvalidOperationException("Activation proof verification failed: store record is incomplete.");
        }

        foreach (var node in nodes)
        {
            var read = node.ReadActivation();
            if (read.State != NodeFileState.Valid || read.Value is null
                || !string.Equals(read.Value.ActivationId, full.Value.ActivationId, StringComparison.Ordinal)
                || read.Value.Generation != full.Value.Generation
                || !string.Equals(read.Value.StoreIdentity, full.Value.StoreIdentity, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Activation proof verification failed for node directory '{node.Directory}' (state={read.State}).");
            }
        }
    }
}
