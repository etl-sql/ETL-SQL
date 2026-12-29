using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Core.Governance;
using ETL_SQL.Orchestrator.Execution;

namespace ETL_SQL.Orchestrator.Storage.Dispatch;

/// <summary>What the run is for: identity and inputs that are not part of the bound script.</summary>
internal sealed record HostedRunRequest(
    string? JobName,
    ExecutionIdentity? Identity,
    IReadOnlyDictionary<string, string>? VariableOverrides);

/// <summary>
/// How a hosted in-process run ended. <paramref name="Ambiguity"/> is the the design contract assessment of the sealed
/// register (<see cref="EffectAmbiguity.Absent"/> when nothing ran or the executor faulted). Each store outcome is
/// null when its step was not reached.
/// </summary>
internal sealed record HostedRunOutcome(
    HostedAdmissionResult<ScriptExecutionResult> Admission,
    EffectAmbiguity Ambiguity,
    DispatchOutcome<bool>? LocalRetirement = null,
    DispatchOutcome<HandoffRecord>? RemoteHandoff = null,
    DispatchOutcome<bool>? Accounting = null,
    DispatchOutcome<TerminalRecord>? Terminal = null,
    DispatchOutcome<bool>? ProducerSetClosure = null);

/// <summary>
/// durable dispatch c4 V-PATH: the one dormant path by which a hosted attempt runs a script in process. In order:
/// <list type="number">
/// <item>The executor is selected before AUTH: an in-process run on this node, named as the attempt's producer.</item>
/// <item><see cref="HostedAdmission"/> checks the binding and the routes and takes the single-use T3-R1 AUTH.</item>
/// <item>Only inside the authorized delegate are the executor and the attempt's register created, and the exact
/// admitted bytes run through <see cref="ScriptExecutorAdapter"/>'s recorded run.</item>
/// <item>The outcome is accounted from the register sealed in this process, never from run output: local
/// retirement (R-a), remote continuation (R-1), handoff accounting, then the E-5 terminal and the producer-set
/// closure (T-PC).</item>
/// </list>
/// An outcome the register cannot settle is AMBIGUOUS with a hold (E-5, the design contract X-1): it is never retried or
/// resumed here. An executor fault after AUTH, which leaves no register, is FAILED without a hold when the static
/// classification finds the script effect-free. A register that came back settles an effect-free
/// script on its own: it records no effect, so its failure is already an accounted failure. Dormant: it lives inside the durable dispatch dormancy perimeter and no product path calls it.
/// <para>
/// The register's entry capacity is a fixed bound of this host (<paramref name="registerCapacity"/>), never a value
/// from the assignment: the register lives in this process, so a per-job value would let job input set the host's
/// memory. A run past it is not settled (E-5): it is held under <see cref="OverflowReason"/> for manual recovery.
/// </para>
/// </summary>
internal sealed class HostedRecordedRun(
    DispatchAuthorityStore store, HostedAdmission admission, string nodeIncarnation,
    int registerCapacity = EffectRegister.DefaultCapacity)
{
    /// <summary>The producer kind of an in-process run.</summary>
    public const string InProcessProducerKind = "in-process";

    /// <summary>The executor kind an in-process run's binding is composed for.</summary>
    public const string ExecutorKind = "r1-in-process";

    /// <summary>The T6 reason when the sealed register does not settle the outcome (E-5).</summary>
    public const string UnsettledReason = "DD_EFFECTS_UNSETTLED";

    /// <summary>
    /// The T6 reason when the run began more sends than the register holds, so the register cannot account for
    /// them all. It is distinct so an operator recovering the hold knows the run was not lost but too large to record.
    /// </summary>
    public const string OverflowReason = "DD_EFFECTS_OVERFLOWED";

    /// <summary>The T6 reason when the executor faulted after AUTH, so no sealed register came back.</summary>
    public const string ExecutorFaultReason = "DD_EXECUTOR_FAULT";

    private const EffectAmbiguity Unaccountable =
        EffectAmbiguity.Absent | EffectAmbiguity.NotSealed | EffectAmbiguity.Overflowed | EffectAmbiguity.BegunAfterSeal;

    public async Task<HostedRunOutcome> RunAsync(
        string attemptId,
        ScriptBinding binding,
        ReadOnlyMemory<byte> script,
        Func<ScriptExecutorAdapter> createExecutor,
        HostedRunRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(createExecutor);
        ArgumentNullException.ThrowIfNull(request);

        var executor = new ExecutorProducer(InProcessProducerKind, nodeIncarnation, null);
        var scriptText = Encoding.UTF8.GetString(script.Span);
        var effectFree = admission.IsEffectFree(scriptText);
        string? producerId = null;
        HostedAdmissionResult<ScriptExecutionResult> admitted;
        try
        {
            admitted = await admission.RunAsync(attemptId, binding, script, executor, async (grant, ct) =>
            {
                producerId = grant.ProducerId;
                var register = new EffectRegister(registerCapacity);
                var adapter = createExecutor();
                await using (adapter.ConfigureAwait(false))
                {
                    return await adapter.ExecuteRecordedAsync(scriptText, grant.AttemptId, register, ct,
                        request.JobName, queueWaitMs: 0, request.Identity, request.VariableOverrides).ConfigureAwait(false);
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception) when (producerId is not null)
        {
            // The executor faulted after AUTH, so no sealed register came back and nothing settles the outcome
            //: hold the attempt before the fault propagates, unless the script cannot have had an
            // effect (TTE-2).
            if (effectFree)
                await store.RecordTerminalAsync(attemptId, TerminalEvidenceClass.Tte2NoEffectFailure,
                    NoEffectHash(attemptId), CancellationToken.None).ConfigureAwait(false);
            else
                await store.RecordUnresolvedAsync(attemptId, ExecutorFaultReason, CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        if (admitted.Status != HostedAdmissionStatus.Ran || producerId is null)
            return new(admitted, EffectAmbiguity.Absent);

        // The run is over: account for it even if the caller has given up waiting.
        var result = admitted.Value!;
        return await AccountAsync(store, admitted, attemptId, producerId, result.Success, result.EffectSummary,
            "in-process recorded run returned; session disposed; register sealed", "in-process register sealed").ConfigureAwait(false);
    }

    /// <summary>
    /// Accounts for a run whose executor returned, from the register it sealed (never from run output): local
    /// retirement (R-a) with <paramref name="retirementEvidence"/>, remote continuation and handoff accounting when the
    /// register can account for them, then the E-5 terminal (or a hold) and the producer-set closure. Shared by the
    /// in-process run and the remote admission report, so both settle an outcome by the same rule.
    /// </summary>
    internal static async Task<HostedRunOutcome> AccountAsync(
        DispatchAuthorityStore store, HostedAdmissionResult<ScriptExecutionResult> admitted, string attemptId, string producerId,
        bool success, EffectRegisterSummary? summary, string retirementEvidence, string accountingSource)
    {
        var ambiguity = EffectRegisterSummary.Assess(summary);

        var retirement = await RetryOnceAsync(() =>
            store.RetireProducerLocalAsync(producerId, "R-a", retirementEvidence, CancellationToken.None)).ConfigureAwait(false);

        DispatchOutcome<HandoffRecord>? handoff = null;
        DispatchOutcome<bool>? accounting = null;
        var handoffOk = true;
        if ((ambiguity & Unaccountable) == 0)
        {
            if (summary!.HandoffsAcknowledged > 0 || summary.RemoteContinuationOpen > 0)
            {
                handoff = await RetryOnceAsync(() => store.RecordRemoteHandoffAsync(producerId,
                    summary.RemoteContinuationOpen > 0 ? RemoteContinuation.Unknown : RemoteContinuation.No,
                    CancellationToken.None)).ConfigureAwait(false);
                handoffOk = handoff.Kind is DispatchOutcomeKind.Acknowledged or DispatchOutcomeKind.Replayed;
            }
            if (handoffOk)
            {
                accounting = await RetryOnceAsync(() => store.CompleteHandoffAccountingAsync(producerId,
                    string.Create(CultureInfo.InvariantCulture,
                        $"{accountingSource}: {summary.HandoffsAcknowledged} handoffs, {summary.RemoteContinuationOpen} with remote continuation unknown"),
                    CancellationToken.None)).ConfigureAwait(false);
            }
        }

        var terminal = ambiguity == EffectAmbiguity.None
            ? await RetryOnceAsync(() => store.RecordTerminalAsync(attemptId,
                success ? TerminalEvidenceClass.Tte1Success : TerminalEvidenceClass.Tte4AccountedFailure,
                ResultHash(attemptId, success, summary!), CancellationToken.None)).ConfigureAwait(false)
            : await RetryOnceAsync(() => store.RecordUnresolvedAsync(attemptId,
                (ambiguity & EffectAmbiguity.Overflowed) != 0 ? OverflowReason : UnsettledReason,
                CancellationToken.None)).ConfigureAwait(false);

        var closure = handoffOk
            ? await RetryOnceAsync(() => store.CloseProducerSetAsync(attemptId, CancellationToken.None)).ConfigureAwait(false)
            : null;
        return new(admitted, ambiguity, retirement, handoff, accounting, terminal, closure);
    }

    // Retry an idempotent post-execution write at most once on transient rollback or unknown outcome.
    // A second failure remains visible for recovery and never claims acknowledgement.
    internal static async Task<DispatchOutcome<T>> RetryOnceAsync<T>(Func<Task<DispatchOutcome<T>>> write)
    {
        var first = await write().ConfigureAwait(false);
        return first.Kind is DispatchOutcomeKind.Unknown or DispatchOutcomeKind.RolledBack
            ? await write().ConfigureAwait(false)
            : first;
    }

    private static string NoEffectHash(string attemptId) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(attemptId + "|failed|tte-2")));

    private static string ResultHash(string attemptId, bool success, EffectRegisterSummary summary) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture,
            $"{attemptId}|{success}|{summary.Begun}|{summary.Completed}|{summary.Uncertain}|{summary.RolledBack}|{summary.RemoteContinuationOpen}|{summary.HandoffsAcknowledged}"))));
}
