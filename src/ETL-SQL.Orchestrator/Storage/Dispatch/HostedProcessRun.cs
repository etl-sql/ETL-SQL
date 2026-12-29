using System;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Orchestrator.Execution;

namespace ETL_SQL.Orchestrator.Storage.Dispatch;

/// <summary>How a hosted one-shot run ended. Each store outcome is null when its step was not reached.</summary>
internal sealed record HostedProcessOutcome(
    HostedAdmissionResult<ScriptExecutionResult>? Admission,
    ScriptExecutionResult? NotDelivered = null,
    DispatchOutcome<TerminalRecord>? Undelivered = null,
    DispatchOutcome<bool>? LocalRetirement = null,
    DispatchOutcome<HandoffRecord>? RemoteHandoff = null,
    DispatchOutcome<bool>? Accounting = null,
    DispatchOutcome<TerminalRecord>? Terminal = null,
    DispatchOutcome<bool>? ProducerSetClosure = null);

/// <summary>
/// An executor whose script runs outside this process with no register: a one-shot child or a sandbox. It is
/// prepared before AUTH and run only inside the grant.
/// </summary>
internal interface IHostedChildExecutor
{
    /// <summary>The producer kind recorded for the run.</summary>
    string ProducerKind { get; }

    /// <summary>
    /// Whether the script's run verifies each included script against the admitted manifest. An
    /// executor that does not is refused any include before AUTH.
    /// </summary>
    bool EnforcesIncludeManifest { get; }

    /// <summary>Before AUTH: the waits and checks that precede T3-R1. Null with a refusal when the run cannot start.</summary>
    Task<(IHostedChildRun? Prepared, ScriptExecutionResult? Refusal)> PrepareAsync(
        HostedRunRequest request, string sessionId, CancellationToken cancellationToken);
}

/// <summary>A prepared run. Disposal releases whatever preparation took and the run did not hand over.</summary>
internal interface IHostedChildRun : IAsyncDisposable
{
    /// <summary>
    /// Inside the grant only: stages the text and runs it once, with no fallback and no resume. An executor that
    /// enforces the include manifest hands <paramref name="includes"/> to the run.
    /// </summary>
    Task<ScriptExecutionResult> RunAsync(
        string scriptText, ArtifactBinding includes, ProcessRunObservation observation, CancellationToken cancellationToken);
}

/// <summary>The one-shot child process: never the warm runner, never a fallback to it.</summary>
internal sealed class OneShotChildExecutor(ProcessJobExecutor executor) : IHostedChildExecutor
{
    public string ProducerKind => HostedProcessRun.OneShotProducerKind;

    /// <summary>The child receives the manifest on stdin and attaches it before any script text runs.</summary>
    public bool EnforcesIncludeManifest => true;

    public async Task<(IHostedChildRun? Prepared, ScriptExecutionResult? Refusal)> PrepareAsync(
        HostedRunRequest request, string sessionId, CancellationToken cancellationToken)
    {
        var (prepared, refusal) = await executor.PrepareOneShotAsync(request.Identity, sessionId, request.JobName, cancellationToken)
            .ConfigureAwait(false);
        return prepared is null ? (null, refusal) : (new Run(executor, prepared, request, sessionId), null);
    }

    private sealed class Run(ProcessJobExecutor executor, PreparedProcessRun prepared, HostedRunRequest request, string sessionId)
        : IHostedChildRun
    {
        public Task<ScriptExecutionResult> RunAsync(
            string scriptText, ArtifactBinding includes, ProcessRunObservation observation, CancellationToken cancellationToken) =>
            executor.RunPreparedOneShotAsync(prepared, scriptText, includes, sessionId, request.JobName, request.Identity,
                request.VariableOverrides, observation, cancellationToken);

        public ValueTask DisposeAsync()
        {
            prepared.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>
/// A sandbox. The run is confirmed ended only when the coordinator returns an outcome, which it does only after
/// the provider proved the sandbox destroyed and detached.
/// </summary>
internal sealed class SandboxChildExecutor(SandboxScheduledJobExecutor executor, JobDefinition job) : IHostedChildExecutor
{
    public string ProducerKind => HostedProcessRun.SandboxProducerKind;

    /// <summary>
    /// Not yet: the sandbox resolves an included script inside its own workspace, where the host's bound names do not
    /// apply, and nothing there checks the manifest. Includes stay refused.
    /// </summary>
    public bool EnforcesIncludeManifest => false;

    public async Task<(IHostedChildRun? Prepared, ScriptExecutionResult? Refusal)> PrepareAsync(
        HostedRunRequest request, string sessionId, CancellationToken cancellationToken)
    {
        var prepared = await executor.PrepareAsync(job, cancellationToken).ConfigureAwait(false);
        return (new Run(executor, prepared, request, sessionId), null);
    }

    private sealed class Run(SandboxScheduledJobExecutor executor, PreparedSandboxRun prepared, HostedRunRequest request, string sessionId)
        : IHostedChildRun
    {
        public async Task<ScriptExecutionResult> RunAsync(
            string scriptText, ArtifactBinding includes, ProcessRunObservation observation, CancellationToken cancellationToken)
        {
            // Admission refused every include for this executor, so the manifest is empty and nothing is handed on.
            observation.ChildStarted = true;
            var (result, outcome) = await executor.RunPreparedAsync(prepared, scriptText, sessionId, sessionId,
                request.VariableOverrides, request.Identity, cancellationToken).ConfigureAwait(false);
            observation.ChildExited = true;
            observation.EnvelopeRead = outcome.EnvelopeRead;
            return result;
        }

        public ValueTask DisposeAsync() => prepared.DisposeAsync();
    }
}

/// <summary>
/// durable dispatch c4 executor restructuring for executors outside this process. In order:
/// <list type="number">
/// <item>Before AUTH the executor is selected and prepared: for a one-shot child the tenant check and the worker
/// memory reservation, for a sandbox the tenant, the policy and the sandbox admission; these are the waits that
/// precede T3-R1. A run that cannot be prepared is closed undelivered.</item>
/// <item><see cref="HostedAdmission"/> checks the binding and the routes and takes the single-use AUTH.</item>
/// <item>Record 46a B-3: a one-shot child receives the manifest admission binds on stdin and verifies every included
/// script against it before that script runs. A sandbox does not enforce the manifest, so for it a script that
/// includes another is refused before AUTH.</item>
/// <item>Only inside the authorized delegate is the admitted text staged and the child started. There is no
/// fallback and no resume after AUTH.</item>
/// <item>The child has no register, so the outcome is classified by the design contract TTE: success reported in the child's
/// own envelope is TTE-1; a failure of an effect-free script is TTE-2; anything else, including exit 0 without an
/// envelope, is AMBIGUOUS with a hold (PO-42-1). The child is retired by reaping (R-a) only when its exit was
/// confirmed; its remote continuation is unknown.</item>
/// </list>
/// Dormant: it lives inside the durable dispatch dormancy perimeter and no product path calls it.
/// </summary>
internal sealed class HostedProcessRun(DispatchAuthorityStore store, HostedAdmission admission, string nodeIncarnation)
{
    /// <summary>The producer kind of a one-shot child process.</summary>
    public const string OneShotProducerKind = "one-shot";

    /// <summary>The producer kind of a sandbox.</summary>
    public const string SandboxProducerKind = "sandbox";

    /// <summary>The T4 reason when the executor could not be prepared before AUTH.</summary>
    public const string NotPreparedReason = "DD_EXECUTOR_NOT_PREPARED";

    /// <summary>The T6 reason when the child's outcome is not settled by any TTE class.</summary>
    public const string UnsettledReason = "DD_OUTCOME_UNSETTLED";

    public async Task<HostedProcessOutcome> RunAsync(
        string attemptId,
        ScriptBinding binding,
        ReadOnlyMemory<byte> script,
        IHostedChildExecutor executor,
        HostedRunRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(executor);
        ArgumentNullException.ThrowIfNull(request);

        var scriptText = Encoding.UTF8.GetString(script.Span);
        var effectFree = admission.IsEffectFree(scriptText);
        var sessionId = "dd-" + attemptId;

        var (prepared, refusal) = await executor.PrepareAsync(request, sessionId, cancellationToken).ConfigureAwait(false);
        if (prepared is null)
        {
            // Nothing was authorized, staged or started.
            var closed = await store.CloseUndeliveredAsync(attemptId, NotPreparedReason, retryable: false, CancellationToken.None)
                .ConfigureAwait(false);
            return new(null, refusal, closed);
        }

        await using (prepared.ConfigureAwait(false))
        {
            var observation = new ProcessRunObservation();
            string? producerId = null;
            HostedAdmissionResult<ScriptExecutionResult> admitted;
            try
            {
                admitted = await admission.RunAsync(attemptId, binding, script,
                    new ExecutorProducer(executor.ProducerKind, nodeIncarnation, null), (grant, includes, ct) =>
                    {
                        producerId = grant.ProducerId;
                        return prepared.RunAsync(scriptText, includes, observation, ct);
                    }, executor.EnforcesIncludeManifest, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception) when (producerId is not null)
            {
                // A fault after AUTH: the child may have started. Only an effect-free script settles it (TTE-2).
                if (effectFree)
                    await store.RecordTerminalAsync(attemptId, TerminalEvidenceClass.Tte2NoEffectFailure,
                        Hash(attemptId, "failed|tte-2"), CancellationToken.None).ConfigureAwait(false);
                else
                    await store.RecordUnresolvedAsync(attemptId, HostedRecordedRun.ExecutorFaultReason, CancellationToken.None)
                        .ConfigureAwait(false);
                throw;
            }

            if (admitted.Status != HostedAdmissionStatus.Ran || producerId is null)
                return new(admitted);

            // The run is over: account for it even if the caller has given up waiting.
            var result = admitted.Value!;
            DispatchOutcome<bool>? retirement = null;
            DispatchOutcome<HandoffRecord>? handoff = null;
            DispatchOutcome<bool>? accounting = null;
            var handoffOk = false;
            if (observation.ChildExited)
            {
                retirement = await HostedRecordedRun.RetryOnceAsync(() => store.RetireProducerLocalAsync(producerId, "R-a",
                    executor.ProducerKind + " ended and was confirmed stopped", CancellationToken.None)).ConfigureAwait(false);
                // The child kept no register, so whatever it handed to a remote system is not known.
                handoff = await HostedRecordedRun.RetryOnceAsync(() =>
                    store.RecordRemoteHandoffAsync(producerId, RemoteContinuation.Unknown, CancellationToken.None)).ConfigureAwait(false);
                handoffOk = handoff.Kind is DispatchOutcomeKind.Acknowledged or DispatchOutcomeKind.Replayed;
                if (handoffOk)
                {
                    accounting = await HostedRecordedRun.RetryOnceAsync(() => store.CompleteHandoffAccountingAsync(producerId,
                        executor.ProducerKind + ": no register; remote continuation unknown", CancellationToken.None)).ConfigureAwait(false);
                }
            }

            var terminal = Classify(result, observation, effectFree) switch
            {
                TerminalEvidenceClass.Tte1Success => await HostedRecordedRun.RetryOnceAsync(() =>
                    store.RecordTerminalAsync(attemptId, TerminalEvidenceClass.Tte1Success,
                        Hash(attemptId, "succeeded|tte-1"), CancellationToken.None)).ConfigureAwait(false),
                TerminalEvidenceClass.Tte2NoEffectFailure => await HostedRecordedRun.RetryOnceAsync(() =>
                    store.RecordTerminalAsync(attemptId, TerminalEvidenceClass.Tte2NoEffectFailure,
                        Hash(attemptId, "failed|tte-2"), CancellationToken.None)).ConfigureAwait(false),
                _ => await HostedRecordedRun.RetryOnceAsync(() =>
                    store.RecordUnresolvedAsync(attemptId, UnsettledReason, CancellationToken.None)).ConfigureAwait(false),
            };

            // A child whose exit is not confirmed or whose handoff record failed stays open for recovery.
            var closure = observation.ChildExited && handoffOk
                ? await HostedRecordedRun.RetryOnceAsync(() => store.CloseProducerSetAsync(attemptId, CancellationToken.None)).ConfigureAwait(false)
                : null;
            return new(admitted, null, null, retirement, handoff, accounting, terminal, closure);
        }
    }

    /// <summary>
    /// Record 42 TTE for a child without a register. Null means no class applies: AMBIGUOUS with a hold.
    /// </summary>
    internal static TerminalEvidenceClass? Classify(ScriptExecutionResult result, ProcessRunObservation observation, bool effectFree)
    {
        if (result.Success && !result.IsAmbiguous && observation.EnvelopeRead && observation.ChildExited)
            return TerminalEvidenceClass.Tte1Success;
        if (!result.Success && effectFree)
            return TerminalEvidenceClass.Tte2NoEffectFailure;
        return null;
    }

    private static string Hash(string attemptId, string outcome) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(attemptId + "|" + outcome)));
}
