using System;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Orchestrator.Execution;

namespace ETL_SQL.Orchestrator.Storage.Dispatch
{
    internal sealed partial class DispatchAuthorityStore
    {
        /// <summary>
        /// The job's current admission generation: what a trigger observes before it admits. T1 refuses the admission if a
        /// reconciliation advanced it in between, so a stale observation never starts a run.
        /// </summary>
        public Task<DispatchOutcome<long>> ReadAdmissionGenerationAsync(string jobId, CancellationToken ct = default) =>
            RunAsync("READ-GENERATION", LockTarget.Job(jobId), null, async tx =>
            {
                var value = await tx.ScalarAsync("SELECT admission_generation FROM jobs WHERE id = @j;", ("@j", jobId)).ConfigureAwait(false);
                return value is null or DBNull
                    ? Decision<long>.Refuse(DispatchCodes.NotFound)
                    : Decision<long>.Replay(Convert.ToInt64(value, CultureInfo.InvariantCulture));
            }, ct);

        /// <summary>The job's stored script and the revision it belongs to: the only text a job start may run (never a caller's).</summary>
        public Task<DispatchOutcome<JobScript>> ReadJobScriptAsync(string jobId, CancellationToken ct = default) =>
            RunAsync("READ-JOB-SCRIPT", LockTarget.Job(jobId), null, async tx =>
            {
                var row = await tx.SingleAsync("SELECT script, version FROM jobs WHERE id = @j AND deleted_at_us IS NULL;", ("@j", jobId)).ConfigureAwait(false);
                return row?.Str("script") is { } script
                    ? Decision<JobScript>.Replay(new JobScript(script, row.Long("version")))
                    : Decision<JobScript>.Refuse(DispatchCodes.NotFound);
            }, ct);
    }

    /// <summary>How a dispatch-admitted job trigger ended.</summary>
    internal enum DispatchTriggerStatus
    {
        /// <summary>The run was admitted and executed; <see cref="DispatchTriggerResult.Run"/> says how it ended.</summary>
        Ran,

        /// <summary>Another owner holds the job's lease: a run is in progress, so the trigger coalesces with it.</summary>
        AlreadyRunning,

        /// <summary>The job cannot be started now (held, awaiting recovery, disabled, suspended, not due or not found); nothing ran.</summary>
        Refused,
    }

    /// <summary>A job's stored script with the job revision it was read at.</summary>
    internal sealed record JobScript(string Text, long? Version);

    internal sealed record DispatchTriggerResult(DispatchTriggerStatus Status, string? AttemptId, string? Code, HostedRunOutcome? Run);

    /// <summary>
    /// Job starts under dispatch authority: a job runs only
    /// through its own admission and AUTH, never through the legacy scheduler, and never while dispatch is suspended.
    /// A manual trigger (<see cref="TriggerAsync"/>) observes the admission generation and admits (T1); a scheduled
    /// start (<see cref="RunScheduledAsync"/>) claims the due occurrence and advances the schedule (T1-S). Both are final
    /// authorizing at AS-1, and both first claim the job's fenced lease (T9), then run the admitted script through
    /// <see cref="HostedRecordedRun"/>, which authorizes (T3-R1) and settles it. The script is the job's stored one, read
    /// while the lease is held, as the legacy scheduler reads it; a caller never supplies the text. Whether the caller may
    /// trigger this job in its tenant is the endpoint's check before it calls here, as it is for the legacy trigger. The lease is renewed while the run lasts; if it cannot be renewed the run is cancelled, because recovery may
    /// already hold the attempt. The lease is released when the run returns. Dormant: no endpoint calls it until
    /// activation routes TRIGGER JOB here.
    /// </summary>
    internal sealed class DispatchJobTrigger(
        DispatchAuthorityStore store, DispatchNode node, HostedAdmission admission, HostedRecordedRun run, string leaseOwner, long leaseUs)
    {
        public const string TriggerKind = "run-now";

        /// <summary>Test seam: runs after the stored script is read and before admission, to edit the job in between.</summary>
        internal Func<Task>? AfterScriptRead { get; init; }

        public Task<DispatchTriggerResult> TriggerAsync(
            string jobId, string principalKey, HostedRunRequest request, Func<ScriptExecutorAdapter> createExecutor,
            string? operationId = null, CancellationToken cancellationToken = default) =>
            StartAsync(jobId, request, createExecutor, async (fence, binding, ct) =>
            {
                var generation = await store.ReadAdmissionGenerationAsync(jobId, ct).ConfigureAwait(false);
                if (generation is not { Kind: DispatchOutcomeKind.Replayed, Value: var observed })
                    return new(DispatchOutcomeKind.Refused, null, generation.Code, null);
                return await store.AdmitAsync(new AdmitRequest(
                    operationId ?? Guid.NewGuid().ToString("N"), principalKey, TriggerKind, binding, jobId, leaseOwner, fence, observed),
                    node, ct).ConfigureAwait(false);
            }, cancellationToken);

        /// <summary>
        /// Runs the job's due occurrence, if it has one: T1-S claims one occurrence covering every due schedule link and
        /// advances the schedule in the same transaction, so a peer never claims it again. Refused <c>NOT_DUE</c> otherwise.
        /// </summary>
        public Task<DispatchTriggerResult> RunScheduledAsync(
            string jobId, HostedRunRequest request, Func<ScriptExecutorAdapter> createExecutor,
            CancellationToken cancellationToken = default) =>
            StartAsync(jobId, request, createExecutor, (fence, binding, ct) =>
                store.ClaimScheduledAsync(new ScheduledClaimRequest(jobId, leaseOwner, fence, binding), node, ct), cancellationToken);

        private async Task<DispatchTriggerResult> StartAsync(
            string jobId, HostedRunRequest request, Func<ScriptExecutorAdapter> createExecutor,
            Func<long, ScriptBinding, CancellationToken, Task<DispatchOutcome<AdmitResult>>> admit, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(createExecutor);
            var (lease, unclaimed, code) = await HeldJobLease.ClaimAsync(store, jobId, leaseOwner, leaseUs, cancellationToken).ConfigureAwait(false);
            if (lease is null)
                return new(unclaimed, null, code, null);

            await using (lease.ConfigureAwait(false))
            {
                var stored = await store.ReadJobScriptAsync(jobId, cancellationToken).ConfigureAwait(false);
                if (stored is not { Kind: DispatchOutcomeKind.Replayed, Value: { } job })
                    return new(DispatchTriggerStatus.Refused, null, stored.Code, null);
                if (AfterScriptRead is { } afterRead)
                    await afterRead().ConfigureAwait(false);
                var bytes = Encoding.UTF8.GetBytes(job.Text);
                var binding = admission.BindingOf(bytes, HostedRecordedRun.ExecutorKind);
                var admitted = await admit(lease.Fence, binding, cancellationToken).ConfigureAwait(false);
                if (admitted is not { Kind: DispatchOutcomeKind.Acknowledged, Value: { } attempt })
                    return new(DispatchTriggerStatus.Refused, null, admitted.Code, null);

                // T1 recorded the job's revision at admission. If it is still the one the script was read at, the bound text
                // is that revision's, and T3-R1 refuses any later change before AUTH. If the job was edited in between, the
                // admitted attempt is closed undelivered: the text read belongs to an earlier revision.
                var current = await store.ReadJobScriptAsync(jobId, cancellationToken).ConfigureAwait(false);
                if (current.Kind is DispatchOutcomeKind.RolledBack or DispatchOutcomeKind.Unknown)
                    return new(DispatchTriggerStatus.Refused, attempt.AttemptId, current.Code ?? DispatchCodes.StoreError, null);
                if (current is not { Kind: DispatchOutcomeKind.Replayed, Value: { } now } || now.Version != job.Version)
                {
                    await store.CloseUndeliveredAsync(attempt.AttemptId, DispatchCodes.RevisionChanged, retryable: true, CancellationToken.None)
                        .ConfigureAwait(false);
                    return new(DispatchTriggerStatus.Refused, attempt.AttemptId, DispatchCodes.RevisionChanged, null);
                }

                lease.KeepRenewed();
                var outcome = await run.RunAsync(attempt.AttemptId, binding, bytes, createExecutor, request, lease.Running).ConfigureAwait(false);
                return new(DispatchTriggerStatus.Ran, attempt.AttemptId, await lease.StopAsync().ConfigureAwait(false), outcome);
            }
        }
    }
}
