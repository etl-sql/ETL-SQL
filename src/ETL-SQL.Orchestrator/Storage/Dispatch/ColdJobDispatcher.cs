using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Core.Governance;
using ETL_SQL.Core.Governance.WorkerProtocol;
using ETL_SQL.Core.Security;
using ETL_SQL.Orchestrator.Execution.WorkerProtocol;
using ETL_SQL.Orchestrator.Governance.CredentialAdmission;
using ETL_SQL.Orchestrator.Scheduling;

namespace ETL_SQL.Orchestrator.Storage.Dispatch
{
    /// <summary>What this host supplies to every cold run.</summary>
    internal sealed record ColdHost
    {
        /// <summary>The folder that holds one folder per attempt. The store must be opened with the same one.</summary>
        public required string RunRoot { get; init; }
        public required string NodeIncarnation { get; init; }
        public required string LeaseOwner { get; init; }
        public required long LeaseUs { get; init; }

        /// <summary>Selects and holds the worker for one run, which disposes it.</summary>
        public required Func<WorkerExecutableSelection> Executable { get; init; }

        /// <summary>The build the worker must be. Null accepts the selected one, for tests.</summary>
        public string? ExpectedBuild { get; init; } = ColdWorkerLauncher.ServiceBuild;
        public required PolicyGate Policies { get; init; }

        /// <summary>The policy, configuration layers and limits in force now.</summary>
        public required Func<WorkerIssuanceContext> Issuance { get; init; }

        /// <summary>The wait before a start that reached no worker is tried again, by how often it was tried.</summary>
        public Func<int, TimeSpan> RetryDelay { get; init; } = tried => TimeSpan.FromSeconds(Math.Min(30, 1 << Math.Min(tried, 5)));
        public Microsoft.Extensions.Logging.ILogger Logger { get; init; } = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
    }

    /// <summary>One start of a job: who asked for it, who submitted its revision if it was submitted, and its variables.</summary>
    internal sealed record ColdJobStart(
        string JobId, string PrincipalKey, ExecutionIdentity? Caller = null, ExecutionIdentity? Submitter = null,
        IReadOnlyDictionary<string, string>? Variables = null, string? OperationId = null);

    /// <summary>
    /// A script that belongs to no job. It runs as <paramref name="Caller"/>, which is never taken from the request itself.
    /// </summary>
    internal sealed record ColdAdHocStart(
        string Kind, string PrincipalKey, ExecutionIdentity Caller, string Script, string? Label = null,
        IReadOnlyDictionary<string, string>? Variables = null, TimeSpan? Limit = null, string? OperationId = null);

    /// <summary>How a start ended. <paramref name="Worker"/> is null when no worker was asked for.</summary>
    internal sealed record ColdJobResult(
        DispatchTriggerStatus Status, string? AttemptId, string? Code,
        ColdWorkerOutcome? Worker = null, DispatchOutcome<TerminalRecord>? Terminal = null);

    /// <summary>
    /// Starts a job, or a script that belongs to none, in a cold worker. It holds the job's lease, admits the stored script, decides whom the run runs as, stages
    /// the run's folder, issues the assignment and launches it once. <see cref="HostedServiceOperations"/> answers the
    /// worker for that identity. Afterwards it accounts for the worker and removes the script and the identity from the disk.
    /// A start that is refused after admission leaves a closed attempt that says why.
    /// <para>
    /// A start that reached no worker is tried again while the job's attempts last, and the store decides whether it may be.
    /// If the host stopped in between, the next due start continues an interrupted due one. An interrupted manual start is
    /// closed by the next manual start, because its variables are not kept.
    /// </para>
    /// <para>
    /// Whether the caller may start this job is the endpoint's check, as for <see cref="DispatchJobTrigger"/>. Dormant:
    /// nothing calls it until activation.
    /// </para>
    /// </summary>
    internal sealed class ColdJobDispatcher(
        DispatchAuthorityStore store, DispatchNode node, HostedAdmission admission, HostedServices services, ColdHost host)
    {
        /// <summary>The executor kind a cold run's script is bound to.</summary>
        public const string ExecutorKind = "cold";

        private const string AdHocTrigger = "adhoc";

        /// <summary>The worker could not be selected, or the run's folder or policy could not be prepared.</summary>
        public const string NotPreparedReason = HostedProcessRun.NotPreparedReason;

        // A job without a limit of its own has none, as everywhere else. This is the longest that a timer takes.
        private static readonly TimeSpan NoLimit = TimeSpan.FromDays(24);

        private readonly ConcurrentDictionary<string, PreparedColdLaunch> _live = new(StringComparer.Ordinal);

        /// <summary>True while this dispatcher instance tracks any active cold-worker launch.</summary>
        internal bool HasLiveWorkers => !_live.IsEmpty;

        /// <summary>Number of active cold-worker launches currently tracked by this dispatcher.</summary>
        internal int LiveWorkerCount => _live.Count;

        /// <summary>Test seam: runs after the stored script is read and before admission, to edit the job in between.</summary>
        internal Func<Task>? AfterScriptRead { get; init; }

        public Task<ColdJobResult> TriggerAsync(ColdJobStart start, CancellationToken ct = default) =>
            StartAsync(start, due: false, async (fence, binding) =>
            {
                var generation = await store.ReadAdmissionGenerationAsync(start.JobId, ct).ConfigureAwait(false);
                if (generation is not { Kind: DispatchOutcomeKind.Replayed, Value: var observed })
                    return new(DispatchOutcomeKind.Refused, null, generation.Code, null);
                return await store.AdmitAsync(new AdmitRequest(start.OperationId ?? Guid.NewGuid().ToString("N"), start.PrincipalKey,
                    DispatchJobTrigger.TriggerKind, binding, start.JobId, host.LeaseOwner, fence, observed), node, ct).ConfigureAwait(false);
            }, ct);

        /// <summary>Runs the job's due occurrence, if it has one, as <see cref="DispatchJobTrigger.RunScheduledAsync"/> does.</summary>
        public Task<ColdJobResult> RunScheduledAsync(string jobId, CancellationToken ct = default) =>
            StartAsync(new ColdJobStart(jobId, "svc:scheduler"), due: true, (fence, binding) =>
                store.ClaimScheduledAsync(new ScheduledClaimRequest(jobId, host.LeaseOwner, fence, binding), node, ct), ct);

        /// <summary>
        /// Runs a script that belongs to no job, at most once: nothing says that it may be tried again. A failure that may have
        /// had an effect holds only this run. The same operation ID never runs twice.
        /// </summary>
        public async Task<ColdJobResult> RunAdHocAsync(ColdAdHocStart start, CancellationToken ct = default)
        {
            var bytes = Encoding.UTF8.GetBytes(start.Script);
            var captured = admission.Capture(bytes, ExecutorKind);
            var tenantKey = DispatchAuthorityStore.TenantKeyOf(start.Caller.TenantId);
            var admitted = await store.AdmitAsync(new AdmitRequest(start.OperationId ?? Guid.NewGuid().ToString("N"), start.PrincipalKey,
                AdHocTrigger, captured.Binding, TenantKey: tenantKey, AdhocKind: start.Kind, AdhocLabel: start.Label,
                OccurrenceLeaseOwner: host.LeaseOwner, OccurrenceLeaseUs: host.LeaseUs), node, ct).ConfigureAwait(false);
            if (admitted is not { Kind: DispatchOutcomeKind.Acknowledged, Value: { } attempt })
                return new(admitted.Kind == DispatchOutcomeKind.Replayed ? DispatchTriggerStatus.AlreadyRunning : DispatchTriggerStatus.Refused,
                    admitted.Value?.AttemptId, admitted.Code);

            var lease = HeldJobLease.OfOccurrence(store, attempt.OccurrenceId, tenantKey, host.LeaseOwner, host.LeaseUs, ct);
            await using (lease.ConfigureAwait(false))
            {
                lease.KeepRenewed();
                if (!CanCarry(captured.Supported, bytes, null))
                    return await RefuseAsync(attempt.AttemptId, HostedAdmission.UnsupportedRouteReason, retryable: false).ConfigureAwait(false);
                var result = await LaunchAsync(new Run(null, null, start.Variables, start.Limit, start.Script, bytes, captured.Includes,
                    attempt, 1, null, start.Caller, host.Issuance()), lease).ConfigureAwait(false);
                return await lease.StopAsync().ConfigureAwait(false) is { } lost ? result with { Code = lost } : result;
            }
        }

        /// <summary>Cancels an attempt. Its worker is stopped when it runs here, and only after the decision is recorded.</summary>
        public Task<DispatchOutcome<bool>> CancelAsync(string attemptId, string actor, string operationId, CancellationToken ct = default) =>
            _live.TryGetValue(attemptId, out var launch)
                ? launch.CancelAsync(actor, operationId, ct) : store.CancelAsync(attemptId, actor, operationId, ct);

        internal PolicyGate PolicyGate => host.Policies;
        internal Microsoft.Extensions.Logging.ILogger Logger => host.Logger;

        private async Task<ColdJobResult> StartAsync(
            ColdJobStart start, bool due, Func<long, ScriptBinding, Task<DispatchOutcome<AdmitResult>>> admit, CancellationToken ct)
        {
            var (lease, unclaimed, code) = await HeldJobLease.ClaimAsync(store, start.JobId, host.LeaseOwner, host.LeaseUs, ct).ConfigureAwait(false);
            if (lease is null)
                return new(unclaimed, null, code);

            await using (lease.ConfigureAwait(false))
            {
                lease.KeepRenewed();
                var left = await store.TakeInterruptedStartAsync(start.JobId, host.LeaseOwner, lease.Fence, due, ct).ConfigureAwait(false);
                if (left.Kind is not (DispatchOutcomeKind.Acknowledged or DispatchOutcomeKind.Replayed))
                    return new(DispatchTriggerStatus.Refused, null, left.Code);

                var (occurrence, tried) = (left.Value?.OccurrenceId, left.Value?.Attempts ?? 0);
                ColdJobResult? last = null;
                while (true)
                {
                    var (result, attempt) = await AttemptAsync(start, lease, tried + 1, binding => occurrence is null
                        ? admit(lease.Fence, binding)
                        : store.AdmitRetryAsync(occurrence, host.LeaseOwner, lease.Fence, binding, node, ct), ct).ConfigureAwait(false);
                    // A retry that the store does not admit leaves the answer of the attempt before it.
                    if (attempt is null) return last ?? result;
                    last = result;
                    (occurrence, tried) = (attempt.OccurrenceId, tried + 1);
                    if (result.Status != DispatchTriggerStatus.Refused || result.Code == DispatchCodes.StoreError) break;
                    await Task.Delay(host.RetryDelay(tried), lease.Running).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    if (lease.Running.IsCancellationRequested) break;
                }
                return await lease.StopAsync().ConfigureAwait(false) is { } lost ? last with { Code = lost } : last;
            }
        }

        private async Task<(ColdJobResult Result, AdmitResult? Attempt)> AttemptAsync(
            ColdJobStart start, HeldJobLease lease, int number, Func<ScriptBinding, Task<DispatchOutcome<AdmitResult>>> admit, CancellationToken ct)
        {
            static (ColdJobResult, AdmitResult?) NotAdmitted(string? code) => (new(DispatchTriggerStatus.Refused, null, code), null);

            var stored = await store.ReadJobScriptAsync(start.JobId, ct).ConfigureAwait(false);
            if (stored is not { Kind: DispatchOutcomeKind.Replayed, Value: { } script }) return NotAdmitted(stored.Code);
            var job = await services.Store.GetJobByIdAsync(JobId.From(start.JobId)).ConfigureAwait(false);
            if (job is null) return NotAdmitted(DispatchCodes.NotFound);
            if (AfterScriptRead is { } afterRead)
                await afterRead().ConfigureAwait(false);

            var bytes = Encoding.UTF8.GetBytes(script.Text);
            var captured = admission.Capture(bytes, ExecutorKind);
            var admitted = await admit(captured.Binding).ConfigureAwait(false);
            if (admitted is not { Kind: DispatchOutcomeKind.Acknowledged, Value: { } attempt }) return NotAdmitted(admitted.Code);

            // The state belongs to the job as it was admitted. Any later change of either refuses the reservation.
            var state = await services.Store.ReadJobStateSnapshotAsync(JobId.From(start.JobId), ct).ConfigureAwait(false);
            var current = await store.ReadJobScriptAsync(start.JobId, ct).ConfigureAwait(false);
            if (current.Kind is DispatchOutcomeKind.RolledBack or DispatchOutcomeKind.Unknown)
                return (new(DispatchTriggerStatus.Refused, attempt.AttemptId, current.Code ?? DispatchCodes.StoreError), attempt);
            if (current is not { Kind: DispatchOutcomeKind.Replayed, Value: { } now } || now.Version != script.Version)
                return (await RefuseAsync(attempt.AttemptId, DispatchCodes.RevisionChanged, retryable: true).ConfigureAwait(false), attempt);
            if (!CanCarry(captured.Supported, bytes, job))
                return (await RefuseAsync(attempt.AttemptId, HostedAdmission.UnsupportedRouteReason, retryable: false).ConfigureAwait(false), attempt);

            var context = host.Issuance();
            var whom = HostedJobIdentity.Decide(job, start.Caller, start.Submitter, context.ParentConfiguration, DateTimeOffset.UtcNow);
            if (whom.Identity is null)
                return (await RefuseAsync(attempt.AttemptId, whom.Reason!, retryable: false).ConfigureAwait(false), attempt);

            return (await LaunchAsync(new Run(job, script.Version, start.Variables,
                SchedulerService.ReadJobTimeoutSeconds(job.Options) is { } seconds ? TimeSpan.FromSeconds(seconds) : null,
                script.Text, bytes, captured.Includes, attempt, number, state, whom.Identity, context), lease).ConfigureAwait(false), attempt);
        }

        // An empty script is permitted only for an authorized report job.
        private static bool CanCarry(bool supported, byte[] script, JobDefinition? job) =>
            supported && (script.Length > 0 || (job is not null && job.JobType == JobTargetKind.Report));

        // A script without a job has no job, revision or state.
        private sealed record Run(
            JobDefinition? Job, long? Revision, IReadOnlyDictionary<string, string>? Variables, TimeSpan? Limit, string Text, byte[] Bytes,
            ArtifactBinding Includes, AdmitResult Attempt, int Number, WorkerJobState? State, ExecutionIdentity Identity, WorkerIssuanceContext Context);

        private async Task<ColdJobResult> LaunchAsync(Run run, HeldJobLease lease)
        {
            var attemptId = run.Attempt.AttemptId;
            var directory = Path.Combine(host.RunRoot, attemptId);
            var effectFree = admission.IsEffectFree(run.Text);
            PolicyGate.Registration? registration = null;
            WorkerExecutableSelection? executable = null;
            PreparedColdLaunch? launch = null;
            var stopped = true;
            try
            {
                try
                {
                    executable = host.Executable();
                    registration = host.Policies.Register(attemptId);
                    launch = Prepare(run, directory, executable, registration, lease.Fence, effectFree);
                }
                catch (WorkerAssignmentRefusedException refused)
                {
                    return await RefuseAsync(attemptId, refused.Reason, retryable: false).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is WorkerExecutableRefusedException or InvalidOperationException or IOException
                                               or UnauthorizedAccessException or WorkerProtocolException)
                {
                    // Type only: a message can hold a path or a value.
                    Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(host.Logger,
                        "Attempt {AttemptId} could not be prepared ({Error}).", attemptId, ex.GetType().Name);
                    return await RefuseAsync(attemptId, NotPreparedReason, retryable: true).ConfigureAwait(false);
                }

                _live[attemptId] = launch;
                var outcome = await launch.RunCheckedAsync(host.NodeIncarnation, TimeSpan.FromMicroseconds(host.LeaseUs), host.Logger, lease.Running).ConfigureAwait(false);
                if (outcome is null)
                    return await NotLaunchedAsync(attemptId, launch).ConfigureAwait(false);
                stopped = outcome.ProcessExited || outcome.Observation == ColdWorkerObservation.NotLaunched;
                await AccountAsync(attemptId, launch.Reservation!.Value!.ProducerId, outcome, effectFree).ConfigureAwait(false);
                var delivered = outcome.Observation is not (ColdWorkerObservation.NotLaunched or ColdWorkerObservation.NotDelivered);
                return new(delivered ? DispatchTriggerStatus.Ran : DispatchTriggerStatus.Refused, attemptId, outcome.Reason, outcome, launch.Terminal);
            }
            finally
            {
                _live.TryRemove(attemptId, out _);
                executable?.Dispose();
                if (registration is not null) host.Policies.Retire(registration);
                if (stopped) RemoveInputs(directory);
            }
        }

        private PreparedColdLaunch Prepare(
            Run run, string directory, WorkerExecutableSelection executable, PolicyGate.Registration registration, long fence, bool effectFree)
        {
            var (job, identity) = (run.Job, run.Identity);
            var protector = new OsLocalStoreProtector();
            Directory.CreateDirectory(directory);
            // Before anything is written into it.
            protector.ProtectDirectory(directory, LocalVaultProtectionScope.CurrentUser, serviceIdentity: null);
            var scriptPath = Path.Combine(directory, ScriptFile);
            File.WriteAllBytes(scriptPath, run.Bytes);
            var key = ProcessCallerIdentityEnvelope.CreateRunKey();
            var envelopePath = Path.Combine(directory, IdentityFile);
            var envelope = Encoding.UTF8.GetBytes(ProcessCallerIdentityEnvelope.Create(
                identity, job?.Name, ProcessCallerIdentityEnvelope.ComputeScriptHash(run.Bytes), key));
            File.WriteAllBytes(envelopePath, envelope);
            protector.ProtectFile(envelopePath, LocalVaultProtectionScope.CurrentUser, serviceIdentity: null);

            var now = DateTimeOffset.UtcNow;
            var assignment = WorkerAssignmentFactory.Create(new WorkerRoute
            {
                Scope = string.IsNullOrWhiteSpace(identity.TenantId) ? WorkerRouteScope.Unscoped : WorkerRouteScope.ForTenant(identity.TenantId),
                Identity = identity,
                AdHoc = job is null,
                JobKind = job?.JobType == JobTargetKind.Report ? WorkerJobKind.Report : WorkerJobKind.Script,
                JobName = job?.Name,
                JobId = job?.Id.Value,
                JobRevision = run.Revision,
                State = run.State,
                AttemptNumber = run.Number,
                AttemptId = Guid.ParseExact(run.Attempt.AttemptId, "N"),
                AssignmentId = Guid.ParseExact(run.Attempt.AssignmentId, "N"),
                OccurrenceId = run.Attempt.OccurrenceId,
                ScriptPath = scriptPath,
                ScriptBytes = run.Bytes,
                EnvelopePath = envelopePath,
                IdentityKey = key,
                EnvelopeBytes = envelope,
                Variables = run.Variables,
                Includes = run.Includes
            }, run.Context, now);
            var livenessRegistry = new ColdWorkerLivenessRegistry(host.RunRoot);
            return new PreparedColdLaunch(store, node, new ColdWorkerLaunchRequest
            {
                Executable = executable,
                Assignment = assignment,
                ExpectedBuild = host.ExpectedBuild ?? executable.Build,
                ResultTimeout = run.Limit is { } limit && limit < NoLimit ? limit : NoLimit,
                OnProcessStartedBeforeAssignment = proc =>
                    livenessRegistry.RecordBeforeLaunch(ColdWorkerLivenessRecord.FromProcess(
                        run.Attempt.AttemptId, host.NodeIncarnation, directory, proc, executable.LaunchFileName)),
                OnProcessCompleted = retired =>
                {
                    if (retired)
                        livenessRegistry.RemoveAfterRetirement(run.Attempt.AttemptId);
                }
            }, host.LeaseOwner, fence, registration, now,
                HostedServiceOperations.For(services, identity, new ServedRun(job?.Name, scriptPath), run.Attempt.AttemptId), effectFree, run.Bytes);
        }

        // No worker was asked for. An uncertain reservation is already settled, or stays for recovery.
        private async Task<ColdJobResult> NotLaunchedAsync(string attemptId, PreparedColdLaunch launch)
        {
            if (launch.Assessment?.Refusal is { } timing)
                return await RefuseAsync(attemptId, timing, retryable: false).ConfigureAwait(false);
            var reservation = launch.Reservation!;
            if (reservation.Kind == DispatchOutcomeKind.Refused && launch.MarginClosure is null)
                return await RefuseAsync(attemptId, reservation.Code ?? DispatchCodes.ReservationInvalid,
                    retryable: reservation.Code == DispatchCodes.RevisionChanged).ConfigureAwait(false);
            return new(DispatchTriggerStatus.Refused, attemptId, reservation.Code, Terminal: launch.MarginClosure ?? launch.Terminal);
        }

        // Nothing was launched, so nothing can still be working on the attempt.
        private async Task<ColdJobResult> RefuseAsync(string attemptId, string reason, bool retryable)
        {
            var closed = await store.CloseUndeliveredAsync(attemptId, reason, retryable, CancellationToken.None).ConfigureAwait(false);
            await store.CloseProducerSetAsync(attemptId, CancellationToken.None).ConfigureAwait(false);
            return new(DispatchTriggerStatus.Refused, attemptId, reason, Terminal: closed);
        }

        /// <summary>
        /// Retires the worker only when its exit was seen and nothing still holds its diagnostics, or when it never started.
        /// Otherwise it stays a live producer for recovery. The worker keeps no register, so what it started elsewhere is
        /// unknown, unless it never took the script or the script cannot have an effect. Never marks accounting complete
        /// or closes the producer set unless the remote-handoff write is acknowledged.
        /// </summary>
        internal Task AccountAsync(string attemptId, string producerId, ColdWorkerOutcome outcome, bool effectFree) =>
            AccountCoreAsync(store, attemptId, producerId, outcome, effectFree);

        internal static async Task AccountCoreAsync(
            DispatchAuthorityStore store, string attemptId, string producerId, ColdWorkerOutcome outcome, bool effectFree)
        {
            var started = outcome.Observation != ColdWorkerObservation.NotLaunched;
            if (started && !(outcome.ProcessExited && outcome.DiagnosticsEnded))
                return;
            await HostedRecordedRun.RetryOnceAsync(() => store.RetireProducerLocalAsync(producerId, "R-a",
                started ? "cold worker exited and its channels closed" : "no cold worker was started", CancellationToken.None)).ConfigureAwait(false);
            var ran = outcome.Observation is not (ColdWorkerObservation.NotLaunched or ColdWorkerObservation.NotDelivered or ColdWorkerObservation.Rejected);
            if (ran && !effectFree)
            {
                var handoff = await HostedRecordedRun.RetryOnceAsync(() =>
                    store.RecordRemoteHandoffAsync(producerId, RemoteContinuation.Unknown, CancellationToken.None)).ConfigureAwait(false);
                if (handoff.Kind is not (DispatchOutcomeKind.Acknowledged or DispatchOutcomeKind.Replayed))
                    return;
            }
            await HostedRecordedRun.RetryOnceAsync(() => store.CompleteHandoffAccountingAsync(producerId, string.Create(CultureInfo.InvariantCulture,
                $"cold worker: {(ran && !effectFree ? "no register; remote continuation unknown" : "no work that could continue elsewhere")}"),
                CancellationToken.None)).ConfigureAwait(false);
            await HostedRecordedRun.RetryOnceAsync(() => store.CloseProducerSetAsync(attemptId, CancellationToken.None)).ConfigureAwait(false);
        }

        private const string ScriptFile = "job.etlsql";
        private const string IdentityFile = "caller.tok";

        // The audit stays until it is imported, and the sweep then removes the folder.
        private void RemoveInputs(string directory)
        {
            foreach (var name in new[] { ScriptFile, IdentityFile })
            {
                try
                {
                    if (Directory.Exists(directory)) File.Delete(Path.Combine(directory, name));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(host.Logger,
                        "An input of a finished run could not be removed ({Error}).", ex.GetType().Name);
                }
            }
        }
    }

    /// <summary>A start that ended before it reached a worker, and how often it was tried.</summary>
    internal sealed record InterruptedStart(string? OccurrenceId, int Attempts)
    {
        public static readonly InterruptedStart None = new(null, 0);
    }

    internal sealed partial class DispatchAuthorityStore
    {
        /// <summary>
        /// Finds what an earlier start of the job left open after every one of its attempts closed undelivered. A due start
        /// gets a due one back, to continue it. A manual start closes a manual one and gets nothing. Any other combination is
        /// left alone, and admission then refuses the new start. Only the holder of the job's lease may ask.
        /// </summary>
        internal Task<DispatchOutcome<InterruptedStart>> TakeInterruptedStartAsync(
            string jobId, string leaseOwner, long leaseFence, bool due, CancellationToken ct = default) =>
            RunAsync("T1-LEFT", LockTarget.Job(jobId), null, async tx =>
            {
                if (await ReadJobAsync(tx, jobId).ConfigureAwait(false) is not { } job) return Decision<InterruptedStart>.Refuse(DispatchCodes.NotFound);
                if (!LeaseHeld(job, leaseOwner, leaseFence, tx.NowUs, 0)) return Decision<InterruptedStart>.Refuse(DispatchCodes.LeaseNotHeld);
                var open = await tx.SingleAsync("SELECT occurrence_id, trigger_kind FROM occurrences WHERE job_id = @j AND state = 'Open';", ("@j", jobId)).ConfigureAwait(false);
                if (open is null || (open.Str("trigger_kind") == ScheduledTrigger) != due) return Decision<InterruptedStart>.Replay(InterruptedStart.None);
                var occurrenceId = open.Str("occurrence_id")!;
                var attempts = await tx.QueryAsync("SELECT attempt_id, phase FROM dispatch_attempts WHERE occurrence_id = @o ORDER BY attempt_seq;", ("@o", occurrenceId)).ConfigureAwait(false);
                if (attempts.Count == 0 || attempts.Any(a => a.Str("phase") != AttemptPhases.ClosedUndelivered)) return Decision<InterruptedStart>.Replay(InterruptedStart.None);
                if (due) return Decision<InterruptedStart>.Replay(new InterruptedStart(occurrenceId, attempts.Count));
                await ResolveOccurrenceAsync(tx, occurrenceId, "CLOSED_UNDELIVERED:REPLACED_BY_NEW_START", attempts[^1].Str("attempt_id")).ConfigureAwait(false);
                return Decision<InterruptedStart>.Accept(InterruptedStart.None);
            }, ct);
    }
}
