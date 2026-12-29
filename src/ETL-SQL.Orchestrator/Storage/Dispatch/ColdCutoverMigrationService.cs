using ETL_SQL.Core.Governance;

namespace ETL_SQL.Orchestrator.Storage.Dispatch;

internal sealed record MigrationPreflightReport(
    bool Ready,
    int SchemaVersion,
    int ClassifiedTableCount,
    int VerifiedNodeCount,
    bool LiveWorkersDetected,
    IReadOnlyList<string> Problems);

/// <summary>
/// Explicit, operator-invoked migration sequence (<c>M-0</c> preflight through <c>M-5</c>
/// legacy credential retirement) over the durable dispatch cutover services.
/// Never runs automatically and never activates dispatch from configuration alone.
/// </summary>
internal sealed class ColdCutoverMigrationService(
    DispatchAuthorityStore store,
    ColdCutoverOptions options)
{
    /// <summary>
    /// <c>M-0</c> read-only preflight: verifies frozen schema version 2, complete 20-table backup
    /// surface classification, readable node authority stores, and zero live workers.
    /// </summary>
    internal async Task<MigrationPreflightReport> PreflightM0Async(
        IReadOnlyList<NodeAuthorityStore> nodes,
        Func<CancellationToken, Task<bool>> hasLiveWorkers,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        if (hasLiveWorkers is null)
            throw new InvalidOperationException("M-0 preflight requires a live-worker probe.");

        var problems = new List<string>();
        try
        {
            DispatchTableBackupClassification.VerifyFrozenSchemaVersion();
        }
        catch (Exception ex)
        {
            problems.Add(ex.Message);
        }

        var tableProblems = DispatchTableBackupClassification.ValidateCompleteness();
        problems.AddRange(tableProblems);

        var tables = DispatchTableBackupClassification.ExtractSchemaTables();
        var verifiedNodes = 0;
        if (nodes.Count == 0)
        {
            problems.Add("At least one node authority store is required for M-0 preflight.");
        }
        else
        {
            foreach (var node in nodes)
            {
                try
                {
                    _ = node.ReadActivation();
                    verifiedNodes++;
                }
                catch (Exception ex)
                {
                    problems.Add($"Node authority proof unreadable: {ex.Message}");
                }
            }
        }

        var live = await hasLiveWorkers(ct).ConfigureAwait(false);
        if (live)
            problems.Add("A live worker process was detected; drain or retire before transitioning.");

        return new MigrationPreflightReport(
            Ready: problems.Count == 0,
            SchemaVersion: DispatchSchema.SchemaVersion,
            ClassifiedTableCount: tables.Count,
            VerifiedNodeCount: verifiedNodes,
            LiveWorkersDetected: live,
            Problems: problems);
    }

    /// <summary>
    /// <c>M-1..M-3</c>: runs the single audited <c>AS-0 -&gt; suspended AS-1 -&gt; suspended AS-2</c>
    /// authority transition with new job starts suspended throughout.
    /// </summary>
    internal Task<AuthorityTransitionResult> BeginTransitionM1ToM3Async(
        string actor,
        string reason,
        IReadOnlyList<NodeAuthorityStore> nodes,
        ISecurityEventOutbox enrolledOutbox,
        Func<CancellationToken, Task<bool>> hasLiveWorkers,
        CancellationToken ct = default) =>
        new ColdAuthorityTransitionService(store, options)
            .TransitionToAs2Async(actor, reason, nodes, enrolledOutbox, hasLiveWorkers, ct: ct);

    /// <summary>
    /// <c>M-4</c>: separate audited operator action that opens job starts after a verified
    /// transition to suspended <c>AS-2</c>.
    /// </summary>
    internal Task<DispatchOutcome<bool>> OpenStartsM4Async(
        string actor,
        string reason,
        string operationId,
        IReadOnlyList<NodeAuthorityStore> nodes,
        ISecurityEventOutbox enrolledOutbox,
        Func<CancellationToken, Task<bool>> hasLiveWorkers,
        CancellationToken ct = default) =>
        new ColdAuthorityTransitionService(store, options)
            .OpenJobStartsAsync(actor, reason, operationId, nodes, enrolledOutbox, hasLiveWorkers, ct);

    /// <summary>
    /// <c>M-5</c>: retires legacy runner credentials only after <c>AS-2</c> is active and
    /// unsuspended, recording an audited disposition.
    /// </summary>
    internal async Task<DispatchOutcome<bool>> RetireLegacyCredentialsM5Async(
        string actor,
        string reason,
        string operationId,
        Func<CancellationToken, Task> retireCredentials,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(actor) || string.IsNullOrWhiteSpace(reason) || string.IsNullOrWhiteSpace(operationId))
            return new DispatchOutcome<bool>(DispatchOutcomeKind.Refused, false, DispatchCodes.AcknowledgementRequired, null);
        ArgumentNullException.ThrowIfNull(retireCredentials);

        var state = await store.ReadActivationStateAsync(ct).ConfigureAwait(false);
        if (state.Kind != DispatchOutcomeKind.Replayed
            || state.Value.Level != ActivationLevels.As2
            || state.Value.Suspended)
        {
            return new DispatchOutcome<bool>(DispatchOutcomeKind.Refused, false, DispatchCodes.WrongTarget, null);
        }

        await retireCredentials(ct).ConfigureAwait(false);
        return await store.RecordWorkerLivenessClearAsync(
            "migration-m5-legacy-credentials",
            actor,
            reason,
            operationId,
            "stage=M-5;action=retire-legacy-credentials",
            ct).ConfigureAwait(false);
    }
}
