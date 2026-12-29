using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Governance.WorkerProtocol;
using ETL_SQL.Orchestrator.Scheduling;

namespace ETL_SQL.Orchestrator.Storage.Dispatch
{
    internal sealed record ScriptBinding(string Sha256, long Length, string ExecutorKind);

    /// <summary>T1 Admit: a new occurrence and its first attempt (run-now, revision, resume, ad-hoc).</summary>
    internal sealed record AdmitRequest(
        string OperationId,
        string PrincipalKey,
        string TriggerKind,
        ScriptBinding Script,
        string? JobId = null,
        string? LeaseOwner = null,
        long? LeaseFence = null,
        long? ObservedAdmissionGeneration = null,
        string? TenantKey = null,
        string? AdhocKind = null,
        string? AdhocLabel = null,
        int JoblessMaxAttempts = 1,
        string? OccurrenceLeaseOwner = null,
        long OccurrenceLeaseUs = 0,
        string? ResumeOfAttemptId = null);

    internal sealed record AdmitResult(string OccurrenceId, string AttemptId, string AssignmentId, long HistoryId, long? OccurrenceSeq);

    /// <summary>T1-S: the scheduled occurrence claim by the job's lease holder.</summary>
    internal sealed record ScheduledClaimRequest(string JobId, string LeaseOwner, long LeaseFence, ScriptBinding Script, string PrincipalKey = "svc:scheduler");

    internal sealed record ExecutorProducer(string Kind, string NodeIncarnation, string? Handle);

    internal sealed record AuthorizationGrant(string AttemptId, string AssignmentId, string ProducerId);

    internal enum TerminalEvidenceClass
    {
        /// <summary>TTE-0: correlated pre-acceptance rejection.</summary>
        Tte0Rejected,

        /// <summary>TTE-1: correlated authenticated success result with a receipt.</summary>
        Tte1Success,

        /// <summary>TTE-2: static no-effect classification of the exact script.</summary>
        Tte2NoEffectFailure,

        /// <summary>TTE-4: every effect accounted in a trusted ledger, partial effects recorded.</summary>
        Tte4AccountedFailure,
    }

    internal sealed record TerminalRecord(string Phase, bool Changed, bool Conflict);

    internal enum HoldDisposition
    {
        MarkFailed,
        CompletedNoState,
        CompletedPerReceipt,

        /// <summary>The operator accepts that nobody can tell what the run did. It claims no result.</summary>
        EffectsUnknown,
    }

    internal enum RetirementPart
    {
        Local,
        Remote,
        Both,
    }

    /// <summary>An activity check reported with a T10-A attestation.</summary>
    internal sealed record ActivityCheck(string Source, bool ActivityObserved, bool EvidenceAvailable, string Detail);

    /// <summary>
    /// A complete activity assessment of one producer: who assessed it, when (database
    /// clock), and one check per source the producer's route requires. T10-A consumes the assessment, not
    /// an operator's free list of checks.
    /// </summary>
    internal sealed record ActivityAssessment(string ProducerId, string AssessorId, long AssessedAtUs, IReadOnlyList<ActivityCheck> Checks);

    /// <summary>Activity sources an assessment can cover.</summary>
    internal static class ActivitySources
    {
        /// <summary>The producer's own process or handle on its node.</summary>
        public const string ProducerHandle = "producer-handle";

        /// <summary>The job or occurrence lease under which the producer ran.</summary>
        public const string Lease = "lease";

        /// <summary>The sandbox admission (executor slot) the producer held.</summary>
        public const string SandboxAdmission = "sandbox-admission";

        /// <summary>The outbound gateway the producer's remote handoffs pass through.</summary>
        public const string Gateway = "gateway";

        /// <summary>The remote receiver of a handoff, queried directly.</summary>
        public const string RemoteReceiver = "remote-receiver";
    }

    /// <summary>
    /// Which sources an assessment must cover for a producer and retirement part, which assessors are
    /// trusted, and how old an assessment may be. Local retirement needs the
    /// producer handle, the lease and the sandbox admission; remote retirement needs the gateway and the
    /// remote receiver; producer kinds can require more.
    /// </summary>
    internal sealed class ActivityAssessmentPolicy
    {
        private static readonly string[] LocalSources = { ActivitySources.ProducerHandle, ActivitySources.Lease, ActivitySources.SandboxAdmission };
        private static readonly string[] RemoteSources = { ActivitySources.Gateway, ActivitySources.RemoteReceiver };

        private readonly HashSet<string> _trusted;
        private readonly IReadOnlyDictionary<string, string[]> _extraByKind;

        public ActivityAssessmentPolicy(IEnumerable<string> trustedAssessors, long maxAgeUs = 300_000_000,
            IReadOnlyDictionary<string, string[]>? extraSourcesByProducerKind = null)
        {
            _trusted = new HashSet<string>(trustedAssessors, StringComparer.Ordinal);
            MaxAgeUs = maxAgeUs;
            _extraByKind = extraSourcesByProducerKind ?? new Dictionary<string, string[]>();
        }

        /// <summary>Trusts no assessor: every T10-A refuses until wiring supplies trusted assessment sources.</summary>
        public static ActivityAssessmentPolicy FailClosed { get; } = new(Array.Empty<string>());

        public long MaxAgeUs { get; }

        public bool IsTrusted(string assessorId) => _trusted.Contains(assessorId);

        public IReadOnlyCollection<string> RequiredSources(string producerKind, RetirementPart part)
        {
            var required = new SortedSet<string>(StringComparer.Ordinal);
            if (part is RetirementPart.Local or RetirementPart.Both) required.UnionWith(LocalSources);
            if (part is RetirementPart.Remote or RetirementPart.Both) required.UnionWith(RemoteSources);
            if (_extraByKind.TryGetValue(producerKind, out var extra)) required.UnionWith(extra);
            return required;
        }
    }

    /// <summary>What a remote-handoff report did: the continuation now recorded, and whether it arrived late.</summary>
    internal sealed record HandoffRecord(string Continuation, bool Late);

    internal sealed partial class DispatchAuthorityStore
    {
        private const string ScheduledTrigger = "scheduled";
        private readonly Lock _policyGateLock = new();
        private readonly List<WeakReference<PolicyGate>> _policyGates = new();

        internal void RegisterPolicyGate(PolicyGate gate)
        {
            ArgumentNullException.ThrowIfNull(gate);
            lock (_policyGateLock)
            {
                for (var i = _policyGates.Count - 1; i >= 0; i--)
                {
                    if (!_policyGates[i].TryGetTarget(out var existing))
                        _policyGates.RemoveAt(i);
                    else if (ReferenceEquals(existing, gate))
                        return;
                }
                _policyGates.Add(new WeakReference<PolicyGate>(gate));
            }
        }

        private bool IsPolicyFencePending(string attemptId)
        {
            lock (_policyGateLock)
            {
                for (var i = _policyGates.Count - 1; i >= 0; i--)
                {
                    if (!_policyGates[i].TryGetTarget(out var gate))
                    {
                        _policyGates.RemoveAt(i);
                        continue;
                    }
                    if (gate.IsPendingFence(attemptId))
                        return true;
                }
                return false;
            }
        }

        // ---- T1 Admit ---------------------------------------------------------------------------------

        public Task<DispatchOutcome<AdmitResult>> AdmitAsync(AdmitRequest request, DispatchNode node, CancellationToken ct = default)
        {
            var target = request.JobId is null ? LockTarget.None : LockTarget.Job(request.JobId);
            return RunAsync("T1", target, new AuthorityRequirement(node, ActivationLevels.As1), tx => AdmitCoreAsync(tx, request), ct, r => r?.AttemptId);
        }

        /// <summary>The T1 Admit body: operation-ID replay, then the admission predicates and the inserts.</summary>
        private async Task<Decision<AdmitResult>> AdmitCoreAsync(DispatchTx tx, AdmitRequest request)
        {
            var opTarget = request.JobId ?? ("adhoc:" + request.AdhocKind);
            var requestHash = RequestHash(request);
            var recorded = await RecordedOperationAsync(tx, request.OperationId, "T1", opTarget, requestHash).ConfigureAwait(false);
            if (recorded is { Matches: false }) return Decision<AdmitResult>.Refuse(DispatchCodes.OperationIdReused);
            if (recorded is not null)
                return Decision<AdmitResult>.Replay(JsonSerializer.Deserialize<AdmitResult>(recorded.Result)!);

            AdmitResult result;
            if (request.JobId is not null)
            {
                var job = await ReadJobAsync(tx, request.JobId).ConfigureAwait(false);
                if (job is null) return Decision<AdmitResult>.Refuse(DispatchCodes.NotFound);
                // A request queued before a release, edit, disable or hold is stale whatever else holds.
                if (request.ObservedAdmissionGeneration is not { } observed || observed != job.LongOr("admission_generation", 0))
                    return Decision<AdmitResult>.Refuse(DispatchCodes.StaleGeneration);
                var refusal = await AdmissionRefusalAsync(tx, job, request.LeaseOwner, request.LeaseFence).ConfigureAwait(false);
                if (refusal is not null) return Decision<AdmitResult>.Refuse(refusal);

                result = await InsertOccurrenceAndAttemptAsync(tx, job, request.TriggerKind, request.PrincipalKey, request.Script,
                    coveredLinks: null, dueAtUs: null, request.LeaseOwner, request.LeaseFence, request.ResumeOfAttemptId).ConfigureAwait(false);
            }
            else
            {
                if (request.AdhocKind is null || request.TenantKey is null)
                    return Decision<AdmitResult>.Refuse(DispatchCodes.NotFound);
                var tenantRefusal = await TenantEligibilityRefusalAsync(tx, request.TenantKey).ConfigureAwait(false);
                if (tenantRefusal is not null) return Decision<AdmitResult>.Refuse(tenantRefusal);
                result = await InsertJoblessAsync(tx, request).ConfigureAwait(false);
            }

            await RecordOperationAsync(tx, request.OperationId, "T1", opTarget, requestHash, JsonSerializer.Serialize(result)).ConfigureAwait(false);
            return Decision<AdmitResult>.Accept(result);
        }

        /// <summary>
        /// Shared admission predicates for a job, evaluated after the lock. A disabled job is refused for every
        /// trigger, as the baseline lease claim refuses it.
        /// </summary>
        private static async Task<string?> AdmissionRefusalAsync(
            DispatchTx tx, Dictionary<string, object?> job, string? leaseOwner, long? leaseFence)
        {
            var jobId = job.Str("id")!;
            var ineligible = await JobEligibilityRefusalAsync(tx, job).ConfigureAwait(false);
            if (ineligible is not null) return ineligible;
            if (!LeaseHeld(job, leaseOwner, leaseFence, tx.NowUs, 0)) return DispatchCodes.LeaseNotHeld;
            if (await OpenHoldCountAsync(tx, jobId).ConfigureAwait(false) > 0) return DispatchCodes.Held;
            if (await NonTerminalAttemptCountAsync(tx, jobId).ConfigureAwait(false) > 0) return DispatchCodes.AttemptInProgress;
            if (job.Str("interval_pending_occurrence") is not null) return DispatchCodes.AttemptInProgress;
            if (await CountAsync(tx, "SELECT COUNT(*) FROM occurrences WHERE job_id = @j AND state = 'Open';", ("@j", jobId)).ConfigureAwait(false) > 0)
                return DispatchCodes.AttemptInProgress;
            // Record 42c R-3 / 42d: a settled attempt's remote continuation does not block the next
            // occurrence, but an executor that has not retired locally does.
            if (await ActiveProducerCountAsync(tx, jobId).ConfigureAwait(false) > 0) return DispatchCodes.ProducerActive;
            return null;
        }

        private static bool LeaseHeld(Dictionary<string, object?> job, string? owner, long? fence, long nowUs, long marginUs) =>
            owner is not null
            && fence is not null
            && string.Equals(job.Str("lease_owner"), owner, StringComparison.Ordinal)
            && job.Long("lease_fence_token") == fence
            && job.Long("dd_lease_expires_us") is { } expires
            && expires > nowUs + marginUs;

        private async Task<AdmitResult> InsertOccurrenceAndAttemptAsync(
            DispatchTx tx, Dictionary<string, object?> job, string triggerKind, string principalKey, ScriptBinding script,
            string? coveredLinks, long? dueAtUs, string? leaseOwner, long? leaseFence, string? resumeOf)
        {
            var jobId = job.Str("id")!;
            await tx.ExecExactAsync(1, "UPDATE jobs SET occurrence_seq = occurrence_seq + 1 WHERE id = @j;", ("@j", jobId)).ConfigureAwait(false);
            var seq = Convert.ToInt64(await tx.ScalarAsync("SELECT occurrence_seq FROM jobs WHERE id = @j;", ("@j", jobId)).ConfigureAwait(false), CultureInfo.InvariantCulture);
            var occurrenceId = Guid.NewGuid().ToString("N");
            await tx.ExecExactAsync(1, """
                INSERT INTO occurrences
                    (occurrence_id, tenant_key, job_id, occurrence_seq, adhoc_kind, trigger_kind, principal_key, covered_links,
                     due_at_us, resume_of_attempt_id, max_attempts, state, admission_generation, created_at_us)
                VALUES (@o, @tenant, @j, @seq, NULL, @trigger, @principal, @links, @due, @resume, @max, 'Open', @generation, @now);
                """,
                ("@o", occurrenceId), ("@tenant", TenantKeyOf(job.Str("tenant_id"))), ("@j", jobId), ("@seq", seq),
                ("@trigger", triggerKind), ("@principal", principalKey), ("@links", coveredLinks), ("@due", dueAtUs),
                ("@resume", resumeOf), ("@max", (int)job.LongOr("max_retries", 0) + 1),
                ("@generation", job.LongOr("admission_generation", 0)), ("@now", tx.NowUs)).ConfigureAwait(false);
            var attempt = await InsertAttemptAsync(tx, occurrenceId, 1, TenantKeyOf(job.Str("tenant_id")), jobId, job.Long("version"),
                job.LongOr("admission_generation", 0), script, leaseOwner, leaseFence, historyLabel: null).ConfigureAwait(false);
            return new AdmitResult(occurrenceId, attempt.AttemptId, attempt.AssignmentId, attempt.HistoryId, seq);
        }

        private async Task<AdmitResult> InsertJoblessAsync(DispatchTx tx, AdmitRequest request)
        {
            var occurrenceId = Guid.NewGuid().ToString("N");
            await tx.ExecExactAsync(1, """
                INSERT INTO occurrences
                    (occurrence_id, tenant_key, job_id, occurrence_seq, adhoc_kind, trigger_kind, principal_key, covered_links,
                     due_at_us, resume_of_attempt_id, max_attempts, state, lease_owner, lease_expires_us, created_at_us)
                VALUES (@o, @tenant, NULL, NULL, @kind, @trigger, @principal, NULL, NULL, @resume, @max, 'Open', @owner, @expires, @now);
                """,
                ("@o", occurrenceId), ("@tenant", request.TenantKey), ("@kind", request.AdhocKind), ("@trigger", request.TriggerKind),
                ("@principal", request.PrincipalKey), ("@resume", request.ResumeOfAttemptId), ("@max", Math.Max(1, request.JoblessMaxAttempts)),
                ("@owner", request.OccurrenceLeaseOwner), ("@expires", tx.NowUs + request.OccurrenceLeaseUs), ("@now", tx.NowUs)).ConfigureAwait(false);
            var attempt = await InsertAttemptAsync(tx, occurrenceId, 1, request.TenantKey!, null, null, 0, request.Script,
                request.OccurrenceLeaseOwner, null, request.AdhocLabel ?? request.AdhocKind).ConfigureAwait(false);
            return new AdmitResult(occurrenceId, attempt.AttemptId, attempt.AssignmentId, attempt.HistoryId, null);
        }

        /// <summary>
        /// Creates an attempt bound to the job revision, the admission generation and the activation it was
        /// admitted under; final authorization re-checks all three against the live rows.
        /// Only a final authorizing transition creates attempts, so the authority context is always present.
        /// </summary>
        private async Task<(string AttemptId, string AssignmentId, long HistoryId)> InsertAttemptAsync(
            DispatchTx tx, string occurrenceId, int attemptSeq, string tenantKey, string? jobId, long? revision, long admissionGeneration,
            ScriptBinding script, string? leaseOwner, long? leaseFence, string? historyLabel)
        {
            var authority = tx.Authority ?? throw new InvalidOperationException("Attempts are created only by final authorizing transitions.");
            // The history row and its companion are created together with matching tickets (both 0),
            // so the row is protected from its first moment.
            object? historyId;
            if (jobId is not null)
            {
                historyId = await tx.ScalarAsync(_provider.InsertReturningId(
                    "INSERT INTO job_history (job_id, tenant_id, job_name, start_time, status, dd_version) " +
                    "SELECT id, tenant_id, name, @start, 'RUNNING', 0 FROM jobs WHERE id = @j", "id"),
                    ("@start", Iso(tx.NowUs)), ("@j", jobId)).ConfigureAwait(false);
            }
            else
            {
                historyId = await tx.ScalarAsync(_provider.InsertReturningId(
                    "INSERT INTO job_history (job_id, tenant_id, job_name, start_time, status, dd_version) " +
                    "VALUES ('', @tenant, @label, @start, 'RUNNING', 0)", "id"),
                    ("@tenant", tenantKey == "~unscoped" ? string.Empty : tenantKey), ("@label", historyLabel ?? "adhoc"),
                    ("@start", Iso(tx.NowUs))).ConfigureAwait(false);
            }

            if (historyId is null) throw new InvalidOperationException("History row was not created.");
            var history = Convert.ToInt64(historyId, CultureInfo.InvariantCulture);
            var attemptId = Guid.NewGuid().ToString("N");
            var assignmentId = Guid.NewGuid().ToString("N");
            await tx.ExecExactAsync(1, """
                INSERT INTO dispatch_attempts
                    (attempt_id, occurrence_id, attempt_seq, tenant_key, job_id, history_id, assignment_id, job_revision,
                     script_sha256, script_length, executor_kind, lease_owner, lease_fence_token, phase, created_at_us, history_version,
                     admission_generation, activation_generation, activation_id, spool_path, spool_node_id)
                VALUES (@a, @o, @seq, @tenant, @j, @h, @asg, @rev, @sha, @len, @exec, @owner, @fence, 'Created', @now, 0,
                        @admission, @activation_generation, @activation_id, @spool, @spoolNode);
                """,
                ("@a", attemptId), ("@o", occurrenceId), ("@seq", attemptSeq), ("@tenant", tenantKey), ("@j", jobId), ("@h", history),
                ("@asg", assignmentId), ("@rev", revision), ("@sha", script.Sha256), ("@len", script.Length), ("@exec", script.ExecutorKind),
                ("@spool", script.ExecutorKind == "cold" ? ColdSpoolPath(attemptId) : null),
                ("@spoolNode", script.ExecutorKind == "cold" ? _coldNodeId : null),
                ("@owner", leaseOwner), ("@fence", leaseFence), ("@now", tx.NowUs), ("@admission", admissionGeneration),
                ("@activation_generation", authority.Generation), ("@activation_id", authority.ActivationId)).ConfigureAwait(false);
            return (attemptId, assignmentId, history);
        }

        // ---- T1-S scheduled claim -----------------------------------------------------------------------

        /// <summary>
        /// T1-S: re-reads the due state under the job lock, claims exactly one
        /// occurrence covering every due cron link (or the interval generation), and advances the
        /// schedule in the same transaction.
        /// </summary>
        public Task<DispatchOutcome<AdmitResult>> ClaimScheduledAsync(ScheduledClaimRequest request, DispatchNode node, CancellationToken ct = default) =>
            RunAsync("T1-S", LockTarget.Job(request.JobId), new AuthorityRequirement(node, ActivationLevels.As1), async tx =>
            {
                var job = await ReadJobAsync(tx, request.JobId).ConfigureAwait(false);
                if (job is null) return Decision<AdmitResult>.Refuse(DispatchCodes.NotFound);
                var refusal = await AdmissionRefusalAsync(tx, job, request.LeaseOwner, request.LeaseFence).ConfigureAwait(false);
                if (refusal is not null) return Decision<AdmitResult>.Refuse(refusal);

                var links = await tx.QueryAsync("""
                    SELECT js.schedule_id, js.next_run, s.cron, s.time_zone, s.is_enabled
                      FROM job_schedules js JOIN schedules s ON s.id = js.schedule_id
                     WHERE js.job_id = @j
                     ORDER BY js.schedule_id;
                    """, ("@j", request.JobId)).ConfigureAwait(false);

                if (links.Count > 0)
                {
                    var due = links
                        .Where(l => l.LongOr("is_enabled", 0) != 0)
                        .Select(l => (Link: l, DueUs: ParseMicros(l.Str("next_run"))))
                        .Where(l => l.DueUs is null || l.DueUs <= tx.NowUs)
                        .ToList();
                    if (due.Count == 0) return Decision<AdmitResult>.Refuse(DispatchCodes.NotDue);

                    var covered = JsonSerializer.Serialize(due.Select(d => new { schedule_id = d.Link.Str("schedule_id"), due_us = d.DueUs }));
                    var dueAt = due.Min(d => d.DueUs ?? tx.NowUs);
                    var result = await InsertOccurrenceAndAttemptAsync(tx, job, ScheduledTrigger, request.PrincipalKey, request.Script,
                        covered, dueAt, request.LeaseOwner, request.LeaseFence, null).ConfigureAwait(false);
                    foreach (var (link, _) in due)
                    {
                        var next = _schedule.NextCronUs(link.Str("schedule_id")!, link.Str("cron") ?? string.Empty, link.Str("time_zone") ?? "UTC", tx.NowUs);
                        var previous = link.Str("next_run");
                        // Compare-and-set on the value read under the lock (a bare "@p IS NULL" cannot be
                        // typed by PostgreSQL, so the NULL case has its own statement).
                        var predicate = previous is null ? "next_run IS NULL" : "next_run = @previous";
                        await tx.ExecExactAsync(1,
                            "UPDATE job_schedules SET next_run = @next, last_run = @now " +
                            "WHERE job_id = @j AND schedule_id = @s AND " + predicate + ";",
                            ("@next", next is null ? null : Iso(next.Value)), ("@now", Iso(tx.NowUs)), ("@j", request.JobId),
                            ("@s", link.Str("schedule_id")), ("@previous", previous ?? string.Empty)).ConfigureAwait(false);
                    }

                    return Decision<AdmitResult>.Accept(result);
                }

                var nextRun = ParseMicros(job.Str("next_run"));
                if (nextRun is not null && nextRun > tx.NowUs) return Decision<AdmitResult>.Refuse(DispatchCodes.NotDue);
                var intervalResult = await InsertOccurrenceAndAttemptAsync(tx, job, ScheduledTrigger, request.PrincipalKey, request.Script,
                    null, nextRun ?? tx.NowUs, request.LeaseOwner, request.LeaseFence, null).ConfigureAwait(false);
                // The interval generation is consumed: no next_run until this occurrence resolves.
                await tx.ExecExactAsync(1,
                    "UPDATE jobs SET next_run = NULL, interval_pending_occurrence = @o WHERE id = @j AND interval_pending_occurrence IS NULL;",
                    ("@o", intervalResult.OccurrenceId), ("@j", request.JobId)).ConfigureAwait(false);
                return Decision<AdmitResult>.Accept(intervalResult);
            }, ct, r => r?.AttemptId);

        // ---- T1 Retry ---------------------------------------------------------------------------------

        /// <summary>
        /// T1 Retry: a new attempt of an open occurrence, only when the occurrence has at
        /// least one earlier attempt and every earlier attempt is ClosedUndelivered with a retryable reason,
        /// attempts remain, the job's admission generation is still the occurrence's, and every earlier
        /// producer is fully retired, locally and remotely, with its handoff accounting complete or
        /// attested (OBS-02). An occurrence without any attempt
        /// is never a retry: new work enters through T1 or T1-S.
        /// </summary>
        public async Task<DispatchOutcome<AdmitResult>> AdmitRetryAsync(
            string occurrenceId, string? leaseOwner, long? leaseFence, ScriptBinding script, DispatchNode node, CancellationToken ct = default)
        {
            var occurrence = await ReadOccurrenceTargetAsync(occurrenceId, ct).ConfigureAwait(false);
            if (occurrence.Kind != DispatchOutcomeKind.Replayed) return ForwardFailure<LockTarget, AdmitResult>(occurrence);
            return await RunAsync("T1-R", occurrence.Value, new AuthorityRequirement(node, ActivationLevels.As1), async tx =>
            {
                var occ = await tx.SingleAsync("SELECT * FROM occurrences WHERE occurrence_id = @o;", ("@o", occurrenceId)).ConfigureAwait(false);
                if (occ is null || occ.Str("state") != "Open") return Decision<AdmitResult>.Refuse(DispatchCodes.RetryNotPermitted);
                var attempts = await tx.QueryAsync("SELECT attempt_id, phase, retryable FROM dispatch_attempts WHERE occurrence_id = @o;", ("@o", occurrenceId)).ConfigureAwait(false);
                if (attempts.Count == 0
                    || attempts.Any(a => a.Str("phase") != AttemptPhases.ClosedUndelivered || a.LongOr("retryable", 0) == 0))
                    return Decision<AdmitResult>.Refuse(DispatchCodes.RetryNotPermitted);
                if (attempts.Count >= occ.LongOr("max_attempts", 1)) return Decision<AdmitResult>.Refuse(DispatchCodes.RetryNotPermitted);
                var outstanding = await CountAsync(tx, """
                    SELECT COUNT(*) FROM producers p JOIN dispatch_attempts a ON a.attempt_id = p.attempt_id
                     WHERE a.occurrence_id = @o
                       AND (p.local_state <> 'Retired' OR (p.remote_continuation = 'Unknown' AND p.remote_attested = 0));
                    """, ("@o", occurrenceId)).ConfigureAwait(false);
                if (outstanding > 0) return Decision<AdmitResult>.Refuse(DispatchCodes.ProducersOutstanding);
                // OBS-02: retired is not enough. A producer registered before T3 (T-PR) may have handed work off, so
                // its handoff accounting must be complete or attested before any retry, as T-PC requires for closure.
                var unaccounted = await CountAsync(tx, """
                    SELECT COUNT(*) FROM producers p JOIN dispatch_attempts a ON a.attempt_id = p.attempt_id
                     WHERE a.occurrence_id = @o AND p.handoff_accounting = 'Open';
                    """, ("@o", occurrenceId)).ConfigureAwait(false);
                if (unaccounted > 0) return Decision<AdmitResult>.Refuse(DispatchCodes.HandoffAccountingIncomplete);

                var jobId = occ.Str("job_id");
                long? revision = null;
                long generation = 0;
                string? tenant = occ.Str("tenant_key");
                if (jobId is not null)
                {
                    var job = await ReadJobAsync(tx, jobId).ConfigureAwait(false);
                    if (job is null) return Decision<AdmitResult>.Refuse(DispatchCodes.NotFound);
                    var ineligible = await JobEligibilityRefusalAsync(tx, job).ConfigureAwait(false);
                    if (ineligible is not null) return Decision<AdmitResult>.Refuse(ineligible);
                    generation = job.LongOr("admission_generation", 0);
                    if (generation != occ.LongOr("admission_generation", 0)) return Decision<AdmitResult>.Refuse(DispatchCodes.StaleGeneration);
                    if (!LeaseHeld(job, leaseOwner, leaseFence, tx.NowUs, 0)) return Decision<AdmitResult>.Refuse(DispatchCodes.LeaseNotHeld);
                    if (await OpenHoldCountAsync(tx, jobId).ConfigureAwait(false) > 0) return Decision<AdmitResult>.Refuse(DispatchCodes.Held);
                    if (await NonTerminalAttemptCountAsync(tx, jobId).ConfigureAwait(false) > 0) return Decision<AdmitResult>.Refuse(DispatchCodes.AttemptInProgress);
                    revision = job.Long("version");
                }
                else
                {
                    if (occ.Long("lease_expires_us") is not { } expires || expires <= tx.NowUs
                        || !string.Equals(occ.Str("lease_owner"), leaseOwner, StringComparison.Ordinal))
                        return Decision<AdmitResult>.Refuse(DispatchCodes.LeaseNotHeld);
                    if (await QuarantinedAsync(tx, QuarantineScopes.Occurrence, occurrenceId).ConfigureAwait(false))
                        return Decision<AdmitResult>.Refuse(DispatchCodes.AuthorityRecovery);
                    var tenantRefusal = await TenantEligibilityRefusalAsync(tx, tenant).ConfigureAwait(false);
                    if (tenantRefusal is not null) return Decision<AdmitResult>.Refuse(tenantRefusal);
                }

                var attempt = await InsertAttemptAsync(tx, occurrenceId, attempts.Count + 1, tenant!, jobId, revision, generation, script,
                    leaseOwner, jobId is null ? null : leaseFence, occ.Str("adhoc_kind")).ConfigureAwait(false);
                return Decision<AdmitResult>.Accept(new AdmitResult(occurrenceId, attempt.AttemptId, attempt.AssignmentId, attempt.HistoryId, occ.Long("occurrence_seq")));
            }, ct, r => r?.AttemptId).ConfigureAwait(false);
        }

        private Task<DispatchOutcome<LockTarget>> ReadOccurrenceTargetAsync(string occurrenceId, CancellationToken ct) =>
            RunAsync("READ", LockTarget.None, null, async tx =>
            {
                var row = await tx.SingleAsync("SELECT job_id FROM occurrences WHERE occurrence_id = @o;", ("@o", occurrenceId)).ConfigureAwait(false);
                if (row is null) return Decision<LockTarget>.Refuse(DispatchCodes.NotFound);
                var jobId = row.Str("job_id");
                return Decision<LockTarget>.Replay(string.IsNullOrEmpty(jobId) ? LockTarget.Occurrence(occurrenceId) : LockTarget.Job(jobId));
            }, ct);

        // ---- T3-R1 --------------------------------------------------------------------------------------

        // Both delivery paths recheck admission under the authority lock. Only a cold reservation pins job state.
        private async Task<string?> FinalAuthorizationRefusalAsync(DispatchTx tx, Dictionary<string, object?> attempt, long? expectedStateRevision)
        {
            var authority = tx.Authority!;
            var attemptId = attempt.Str("attempt_id")!;
            if (attempt.LongOr("producer_set_closed", 0) != 0) return DispatchCodes.ProducerSetClosed;
            if (await CountAsync(tx, "SELECT COUNT(*) FROM dispatch_cancels WHERE attempt_id = @a;", ("@a", attemptId)).ConfigureAwait(false) > 0)
                return DispatchCodes.CancelRecorded;
            if (attempt.LongOr("activation_generation", -1) != authority.Generation
                || !string.Equals(attempt.Str("activation_id"), authority.ActivationId, StringComparison.Ordinal))
                return DispatchCodes.ActivationChanged;

            if (attempt.Str("job_id") is { } jobId)
            {
                var job = await ReadJobAsync(tx, jobId).ConfigureAwait(false);
                if (job is null) return DispatchCodes.NotFound;
                var ineligible = await JobEligibilityRefusalAsync(tx, job).ConfigureAwait(false);
                if (ineligible is not null) return ineligible;
                if (job.LongOr("admission_generation", 0) != attempt.LongOr("admission_generation", -1)) return DispatchCodes.StaleGeneration;
                if (job.Long("version") != attempt.Long("job_revision")) return DispatchCodes.RevisionChanged;
                if (expectedStateRevision is { } basis && basis != job.Long("state_revision"))
                    return DispatchCodes.RevisionChanged;
                if (await OpenHoldCountAsync(tx, jobId).ConfigureAwait(false) > 0) return DispatchCodes.Held;
                if (await NonTerminalAttemptCountAsync(tx, jobId, attemptId).ConfigureAwait(false) > 0) return DispatchCodes.AttemptInProgress;
                if (!LeaseHeld(job, attempt.Str("lease_owner"), attempt.Long("lease_fence_token"), tx.NowUs, LeaseMarginUs)) return DispatchCodes.LeaseNotHeld;
                return null;
            }

            var occ = await tx.SingleAsync("SELECT lease_owner, lease_expires_us FROM occurrences WHERE occurrence_id = @o;",
                ("@o", attempt.Str("occurrence_id"))).ConfigureAwait(false);
            if (occ is null || !string.Equals(occ.Str("lease_owner"), attempt.Str("lease_owner"), StringComparison.Ordinal)
                || occ.Long("lease_expires_us") is not { } expires || expires <= tx.NowUs + LeaseMarginUs)
                return DispatchCodes.LeaseNotHeld;
            if (await CountAsync(tx, "SELECT COUNT(*) FROM holds WHERE occurrence_id = @o AND released_at_us IS NULL;",
                    ("@o", attempt.Str("occurrence_id"))).ConfigureAwait(false) > 0)
                return DispatchCodes.Held;
            if (await QuarantinedAsync(tx, QuarantineScopes.Occurrence, attempt.Str("occurrence_id")!).ConfigureAwait(false)) return DispatchCodes.AuthorityRecovery;
            return await TenantEligibilityRefusalAsync(tx, attempt.Str("tenant_key")).ConfigureAwait(false);
        }

        /// <summary>
        /// T3-R1: the single-use AUTH for every hosted executor other than cold DD. Under the
        /// job lock and then the authority lock, with the clock read after both, it re-checks everything the
        /// attempt was admitted under: baseline eligibility (deleted, enabled, tenant
        /// lifecycle and portability), the admission generation, the job revision, the activation, holds,
        /// other attempts and the lease. It registers the executor as a producer in the same transaction
        ///. Only an acknowledged outcome carries the grant; every other outcome has none.
        /// </summary>
        public async Task<DispatchOutcome<AuthorizationGrant>> AuthorizeR1Async(
            string attemptId, ExecutorProducer executor, DispatchNode node, CancellationToken ct = default)
        {
            var lookup = await TargetOfAttemptAsync(attemptId, ct).ConfigureAwait(false);
            if (lookup.Kind != DispatchOutcomeKind.Replayed) return ForwardFailure<LockTarget, AuthorizationGrant>(lookup);
            var target = lookup.Value;
            return await RunAsync("T3-R1", target, new AuthorityRequirement(node, ActivationLevels.As1), async tx =>
            {
                var attempt = await ReadAttemptAsync(tx, attemptId).ConfigureAwait(false);
                if (attempt is null) return Decision<AuthorizationGrant>.Refuse(DispatchCodes.NotFound);
                if (attempt.Long("policy_fenced_at_us") is not null) return Decision<AuthorizationGrant>.Refuse(DispatchCodes.PolicyFenced);
                if (attempt.Str("phase") != AttemptPhases.Created) return Decision<AuthorizationGrant>.Refuse(DispatchCodes.WrongPhase);
                var refusal = await FinalAuthorizationRefusalAsync(tx, attempt, expectedStateRevision: null).ConfigureAwait(false);
                if (refusal is not null) return Decision<AuthorizationGrant>.Refuse(refusal);

                await tx.ExecExactAsync(1,
                    "UPDATE dispatch_attempts SET phase = 'DeliveryPossible', authorized_at_us = @now WHERE attempt_id = @a AND phase = 'Created';",
                    ("@now", tx.NowUs), ("@a", attemptId)).ConfigureAwait(false);
                var producerId = await InsertProducerAsync(tx, attemptId, executor).ConfigureAwait(false);
                return Decision<AuthorizationGrant>.Accept(new AuthorizationGrant(attemptId, attempt.Str("assignment_id")!, producerId));
            }, ct, g => g?.AttemptId ?? attemptId).ConfigureAwait(false);
        }

        private static async Task<string> InsertProducerAsync(DispatchTx tx, string attemptId, ExecutorProducer producer)
        {
            var producerId = Guid.NewGuid().ToString("N");
            await tx.ExecExactAsync(1, """
                INSERT INTO producers
                    (producer_id, attempt_id, producer_kind, node_incarnation, handle, local_state, remote_continuation, remote_attested, registered_at_us)
                VALUES (@p, @a, @kind, @node, @handle, 'Active', 'None', 0, @now);
                """,
                ("@p", producerId), ("@a", attemptId), ("@kind", producer.Kind), ("@node", producer.NodeIncarnation),
                ("@handle", producer.Handle), ("@now", tx.NowUs)).ConfigureAwait(false);
            return producerId;
        }

        /// <summary>Producer handoff accounting states.</summary>
        private static class HandoffAccounting
        {
            public const string Open = "Open";
            public const string Complete = "Complete";
            public const string Attested = "Attested";
        }

        // ---- T4 / T5 / T6 -----------------------------------------------------------------------------

        /// <summary>
        /// T4: closes an unauthorized attempt as conclusively undelivered. When authorization already
        /// won, it records T6 instead (an unresolved attempt and a hold).
        /// </summary>
        public async Task<DispatchOutcome<TerminalRecord>> CloseUndeliveredAsync(string attemptId, string reason, bool retryable, CancellationToken ct = default)
        {
            var lookup = await TargetOfAttemptAsync(attemptId, ct).ConfigureAwait(false);
            if (lookup.Kind != DispatchOutcomeKind.Replayed) return ForwardFailure<LockTarget, TerminalRecord>(lookup);
            var target = lookup.Value;
            return await RunAsync("T4", target, null, async tx =>
                Decision<TerminalRecord>.Accept(await CloseOrHoldAsync(tx, attemptId, reason, retryable).ConfigureAwait(false)), ct).ConfigureAwait(false);
        }

        private async Task<TerminalRecord> CloseOrHoldAsync(DispatchTx tx, string attemptId, string reason, bool retryable)
        {
            var attempt = await ReadAttemptAsync(tx, attemptId).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Attempt vanished under its lock.");
            var phase = attempt.Str("phase");
            if (AttemptPhases.IsTerminal(phase)) return new TerminalRecord(phase!, false, false);
            if (phase == AttemptPhases.DeliveryPossible) return await HoldAsync(tx, attempt, reason).ConfigureAwait(false);

            await tx.ExecAsync(
                "UPDATE dispatch_reservations SET state = 'Closed', closed_at_us = @now, close_reason = @r WHERE attempt_id = @a AND state = 'Open';",
                ("@now", tx.NowUs), ("@r", reason), ("@a", attemptId)).ConfigureAwait(false);
            await tx.ExecExactAsync(1, """
                UPDATE dispatch_attempts
                   SET phase = 'ClosedUndelivered', close_reason = @r, retryable = @retry, terminal_status = 'ClosedUndelivered',
                       terminal_reason = @r, terminal_at_us = @now
                 WHERE attempt_id = @a AND phase IN ('Created','Reserved');
                """,
                ("@r", reason), ("@retry", retryable ? 1 : 0), ("@now", tx.NowUs), ("@a", attemptId)).ConfigureAwait(false);
            await WriteHistoryAsync(tx, attemptId, "FAILURE", "DD_CLOSED_UNDELIVERED:" + reason, setEnd: true).ConfigureAwait(false);

            var occurrenceId = attempt.Str("occurrence_id")!;
            var max = Convert.ToInt64(await tx.ScalarAsync("SELECT max_attempts FROM occurrences WHERE occurrence_id = @o;", ("@o", occurrenceId)).ConfigureAwait(false), CultureInfo.InvariantCulture);
            var count = await CountAsync(tx, "SELECT COUNT(*) FROM dispatch_attempts WHERE occurrence_id = @o;", ("@o", occurrenceId)).ConfigureAwait(false);
            // A retryable closure keeps the occurrence (and an interval job's pending pointer) open for
            // its retry; anything else resolves it.
            if (!retryable || count >= max) await ResolveOccurrenceAsync(tx, occurrenceId, "CLOSED_UNDELIVERED:" + reason, attemptId).ConfigureAwait(false);
            return new TerminalRecord(AttemptPhases.ClosedUndelivered, true, false);
        }

        private async Task<TerminalRecord> HoldAsync(DispatchTx tx, Dictionary<string, object?> attempt, string reason)
        {
            var attemptId = attempt.Str("attempt_id")!;
            await tx.ExecExactAsync(1, """
                UPDATE dispatch_attempts
                   SET phase = 'Ambiguous', terminal_status = 'Ambiguous', terminal_reason = @r, terminal_at_us = @now
                 WHERE attempt_id = @a AND phase = 'DeliveryPossible';
                """, ("@r", reason), ("@now", tx.NowUs), ("@a", attemptId)).ConfigureAwait(false);
            await tx.ExecExactAsync(1, """
                INSERT INTO holds (hold_id, tenant_key, job_id, occurrence_id, attempt_id, reason_code, created_at_us)
                VALUES (@h, @tenant, @j, @o, @a, @r, @now);
                """,
                ("@h", Guid.NewGuid().ToString("N")), ("@tenant", attempt.Str("tenant_key")), ("@j", attempt.Str("job_id")),
                ("@o", attempt.Str("occurrence_id")), ("@a", attemptId), ("@r", reason), ("@now", tx.NowUs)).ConfigureAwait(false);
            if (attempt.Str("job_id") is { } jobId)
                await tx.ExecExactAsync(1, "UPDATE jobs SET admission_generation = admission_generation + 1 WHERE id = @j;", ("@j", jobId)).ConfigureAwait(false);
            await WriteHistoryAsync(tx, attemptId, "AMBIGUOUS", "DD_UNRESOLVED:" + reason, setEnd: true).ConfigureAwait(false);
            await ResolveOccurrenceAsync(tx, attempt.Str("occurrence_id")!, "AMBIGUOUS:" + reason, attemptId).ConfigureAwait(false);
            return new TerminalRecord(AttemptPhases.Ambiguous, true, false);
        }

        /// <summary>T6: an authorized attempt ended without trusted terminal evidence. AMBIGUOUS and a hold.</summary>
        public async Task<DispatchOutcome<TerminalRecord>> RecordUnresolvedAsync(string attemptId, string reason, CancellationToken ct = default)
        {
            var lookup = await TargetOfAttemptAsync(attemptId, ct).ConfigureAwait(false);
            if (lookup.Kind != DispatchOutcomeKind.Replayed) return ForwardFailure<LockTarget, TerminalRecord>(lookup);
            var target = lookup.Value;
            return await RunAsync("T6", target, null, async tx =>
            {
                var attempt = await ReadAttemptAsync(tx, attemptId).ConfigureAwait(false);
                if (attempt is null) return Decision<TerminalRecord>.Refuse(DispatchCodes.NotFound);
                var phase = attempt.Str("phase");
                if (AttemptPhases.IsTerminal(phase)) return Decision<TerminalRecord>.Accept(new TerminalRecord(phase!, false, false));
                if (phase != AttemptPhases.DeliveryPossible) return Decision<TerminalRecord>.Refuse(DispatchCodes.WrongPhase);
                return Decision<TerminalRecord>.Accept(await HoldAsync(tx, attempt, reason).ConfigureAwait(false));
            }, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// T5: before authorization the attempt closes as cancelled; after
        /// it, the cancel request is recorded and only its acknowledged commit permits the signal.
        /// </summary>
        public async Task<DispatchOutcome<bool>> CancelAsync(string attemptId, string actor, string opId, CancellationToken ct = default)
        {
            var lookup = await TargetOfAttemptAsync(attemptId, ct).ConfigureAwait(false);
            if (lookup.Kind != DispatchOutcomeKind.Replayed) return ForwardFailure<LockTarget, bool>(lookup);
            var target = lookup.Value;
            return await RunAsync("T5", target, null, async tx =>
            {
                var attempt = await ReadAttemptAsync(tx, attemptId).ConfigureAwait(false);
                if (attempt is null) return Decision<bool>.Refuse(DispatchCodes.NotFound);
                var phase = attempt.Str("phase");
                if (AttemptPhases.IsTerminal(phase))
                {
                    // Too late (durable dispatch, the design contract): the recorded outcome stands. Once per cancel operation.
                    var detail = "op:" + opId;
                    if (await tx.ScalarAsync("SELECT 1 FROM dispatch_receipts WHERE attempt_id = @a;", ("@a", attemptId)).ConfigureAwait(false) is not null
                        && await tx.ScalarAsync("SELECT 1 FROM dispatch_evidence WHERE attempt_id = @a AND kind = 'CANCEL_TOO_LATE' AND detail = @d;",
                            ("@a", attemptId), ("@d", detail)).ConfigureAwait(false) is null)
                    {
                        await tx.ExecExactAsync(1,
                            "INSERT INTO dispatch_evidence (evidence_id, attempt_id, kind, detail, recorded_at_us) VALUES (@e, @a, 'CANCEL_TOO_LATE', @d, @now);",
                            ("@e", Guid.NewGuid().ToString("N")), ("@a", attemptId), ("@d", detail), ("@now", tx.NowUs)).ConfigureAwait(false);
                    }
                    return Decision<bool>.Accept(false);
                }
                if (phase is AttemptPhases.Created or AttemptPhases.Reserved)
                {
                    await CloseOrHoldAsync(tx, attemptId, "CANCELLED", retryable: false).ConfigureAwait(false);
                    return Decision<bool>.Accept(false);
                }

                await tx.ExecAsync("""
                    INSERT INTO dispatch_cancels (attempt_id, requested_by, op_id, requested_at_us)
                    VALUES (@a, @actor, @op, @now) ON CONFLICT (attempt_id) DO NOTHING;
                    """, ("@a", attemptId), ("@actor", actor), ("@op", opId), ("@now", tx.NowUs)).ConfigureAwait(false);
                return Decision<bool>.Accept(true);
            }, ct).ConfigureAwait(false);
        }

        // ---- T7 ---------------------------------------------------------------------------------------

        /// <summary>
        /// T7: a terminal outcome backed by trusted terminal evidence. Terminal states are absorbing: a
        /// repeat with the same result hash returns the recorded outcome, a different one is audited.
        /// The run reported no job-state delta; see <see cref="RecordTerminalWithStateAsync"/>.
        /// </summary>
        public Task<DispatchOutcome<TerminalRecord>> RecordTerminalAsync(
            string attemptId, TerminalEvidenceClass evidence, string resultSha256, CancellationToken ct = default) =>
            RecordTerminalWithStateAsync(attemptId, evidence, resultSha256, null, ct);

        public async Task<DispatchOutcome<long>> FencePolicyAsync(string attemptId, CancellationToken ct = default)
        {
            var lookup = await TargetOfAttemptAsync(attemptId, ct).ConfigureAwait(false);
            if (lookup.Kind != DispatchOutcomeKind.Replayed) return ForwardFailure<LockTarget, long>(lookup);
            var target = lookup.Value;
            return await RunAsync("PolicyFence", target, null, async tx =>
            {
                var attempt = await ReadAttemptAsync(tx, attemptId).ConfigureAwait(false);
                if (attempt is null) return Decision<long>.Refuse(DispatchCodes.NotFound);
                if (attempt.Long("policy_fenced_at_us") is long prior) return Decision<long>.Replay(prior);
                if (attempt.Str("phase") is not (AttemptPhases.Created or AttemptPhases.Reserved or AttemptPhases.DeliveryPossible))
                    return Decision<long>.Refuse(DispatchCodes.WrongPhase);
                await tx.ExecExactAsync(1, """
                    UPDATE dispatch_attempts SET policy_fenced_at_us = @now
                    WHERE attempt_id = @a AND policy_fenced_at_us IS NULL;
                    """, ("@now", tx.NowUs), ("@a", attemptId)).ConfigureAwait(false);
                return Decision<long>.Accept(tx.NowUs);
            }, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// T7 with the run's job-state delta (durable dispatch C3; the design contract), in the same transaction under the job lock.
        /// The receipt is looked up first, so a replay returns the recorded outcome, refusals included. For an attempt
        /// dispatched with a state snapshot (<c>base_state_revision</c> recorded), a success commits its delta only when
        /// the attempt holds the exact live lease it was dispatched under, the job has no open hold, no cancel is
        /// recorded, and the job's revision is still the recorded base; the revision then advances once and the receipt
        /// records it. A recorded cancel closes the attempt CANCELLED with no state committed. Anything else, including a
        /// missing or unexpected delta, is a STATE_CONFLICT receipt and a hold. An attempt with no snapshot and no delta is
        /// recorded exactly as before.
        /// </summary>
        public async Task<DispatchOutcome<TerminalRecord>> RecordTerminalWithStateAsync(
            string attemptId, TerminalEvidenceClass evidence, string resultSha256, WorkerJobStateDelta? state, CancellationToken ct = default)
        {
            var lookup = await TargetOfAttemptAsync(attemptId, ct).ConfigureAwait(false);
            if (lookup.Kind != DispatchOutcomeKind.Replayed) return ForwardFailure<LockTarget, TerminalRecord>(lookup);
            var target = lookup.Value;
            return await RunAsync("T7", target, null, async tx =>
            {
                var attempt = await ReadAttemptAsync(tx, attemptId).ConfigureAwait(false);
                if (attempt is null) return Decision<TerminalRecord>.Refuse(DispatchCodes.NotFound);
                var phase = attempt.Str("phase");
                if (AttemptPhases.IsTerminal(phase))
                {
                    var receipt = await tx.TextAsync("SELECT result_sha256 FROM dispatch_receipts WHERE attempt_id = @a;", ("@a", attemptId)).ConfigureAwait(false);
                    if (string.Equals(receipt, resultSha256, StringComparison.Ordinal))
                        return Decision<TerminalRecord>.Replay(new TerminalRecord(phase!, false, false));
                    await tx.ExecExactAsync(1,
                        "INSERT INTO dispatch_evidence (evidence_id, attempt_id, kind, detail, recorded_at_us) VALUES (@e, @a, 'CONFLICTING_TERMINAL', @d, @now);",
                        ("@e", Guid.NewGuid().ToString("N")), ("@a", attemptId),
                        ("@d", string.Create(CultureInfo.InvariantCulture, $"{evidence}:{resultSha256}")), ("@now", tx.NowUs)).ConfigureAwait(false);
                    return Decision<TerminalRecord>.Accept(new TerminalRecord(phase!, false, true));
                }

                if (phase != AttemptPhases.DeliveryPossible) return Decision<TerminalRecord>.Refuse(DispatchCodes.WrongPhase);
                if (evidence == TerminalEvidenceClass.Tte1Success
                    && (attempt.Long("policy_fenced_at_us") is not null || IsPolicyFencePending(attemptId)))
                {
                    if (attempt.Long("policy_fenced_at_us") is null)
                    {
                        await tx.ExecExactAsync(1, """
                            UPDATE dispatch_attempts SET policy_fenced_at_us = @now
                            WHERE attempt_id = @a AND policy_fenced_at_us IS NULL;
                            """, ("@now", tx.NowUs), ("@a", attemptId)).ConfigureAwait(false);
                    }
                    var held = await HoldAsync(tx, attempt, DispatchCodes.PolicyFencedAfterEffects).ConfigureAwait(false);
                    await tx.ExecExactAsync(1, """
                        INSERT INTO dispatch_receipts (attempt_id, evidence_class, result_sha256, disposition, recorded_at_us)
                        VALUES (@a, @class, @sha, @reason, @now);
                        """, ("@a", attemptId), ("@class", evidence.ToString()), ("@sha", resultSha256),
                        ("@reason", DispatchCodes.PolicyFencedAfterEffects), ("@now", tx.NowUs)).ConfigureAwait(false);
                    return Decision<TerminalRecord>.Accept(held);
                }
                var baseRevision = attempt.Long("base_state_revision");
                long? committedRevision = null;
                if (baseRevision is not null || state is not null)
                {
                    var commit = await CommitStateAsync(tx, attempt, evidence, baseRevision, state).ConfigureAwait(false);
                    if (commit.Refusal is { } refusal)
                    {
                        var refused = refusal == StateRefusal.Cancelled
                            ? await CloseCancelledAsync(tx, attempt).ConfigureAwait(false)
                            : await HoldAsync(tx, attempt, "STATE_CONFLICT:" + commit.Detail).ConfigureAwait(false);
                        await tx.ExecExactAsync(1, """
                            INSERT INTO dispatch_receipts (attempt_id, evidence_class, result_sha256, disposition, recorded_at_us)
                            VALUES (@a, @class, @sha, @disposition, @now);
                            """, ("@a", attemptId), ("@class", evidence.ToString()), ("@sha", resultSha256),
                            ("@disposition", refusal == StateRefusal.Cancelled ? "CANCELLED" : "STATE_CONFLICT"), ("@now", tx.NowUs)).ConfigureAwait(false);
                        await tx.ExecExactAsync(1,
                            "INSERT INTO dispatch_evidence (evidence_id, attempt_id, kind, detail, recorded_at_us) VALUES (@e, @a, @kind, @d, @now);",
                            ("@e", Guid.NewGuid().ToString("N")), ("@a", attemptId),
                            ("@kind", refusal == StateRefusal.Cancelled ? "STATE_NOT_COMMITTED_CANCELLED" : "STATE_CONFLICT"),
                            ("@d", commit.Detail), ("@now", tx.NowUs)).ConfigureAwait(false);
                        return Decision<TerminalRecord>.Accept(refused);
                    }
                    committedRevision = commit.Revision;
                }

                var (newPhase, status, message) = evidence switch
                {
                    TerminalEvidenceClass.Tte1Success => (AttemptPhases.Succeeded, "SUCCESS", (string?)null),
                    TerminalEvidenceClass.Tte0Rejected => (AttemptPhases.Rejected, "FAILURE", "DD_REJECTED"),
                    TerminalEvidenceClass.Tte2NoEffectFailure => (AttemptPhases.Failed, "FAILURE", "DD_FAILED_NO_EFFECT"),
                    TerminalEvidenceClass.Tte4AccountedFailure => (AttemptPhases.Failed, "FAILURE", "DD_FAILED_PARTIAL_EFFECTS"),
                    _ => throw new ArgumentOutOfRangeException(nameof(evidence)),
                };
                await tx.ExecExactAsync(1, """
                    UPDATE dispatch_attempts SET phase = @phase, terminal_status = @phase, terminal_reason = @class, terminal_at_us = @now
                     WHERE attempt_id = @a AND phase = 'DeliveryPossible';
                    """, ("@phase", newPhase), ("@class", evidence.ToString()), ("@now", tx.NowUs), ("@a", attemptId)).ConfigureAwait(false);
                await tx.ExecExactAsync(1, """
                    INSERT INTO dispatch_receipts (attempt_id, evidence_class, result_sha256, disposition, recorded_at_us, state_revision)
                    VALUES (@a, @class, @sha, @phase, @now, @revision);
                    """, ("@a", attemptId), ("@class", evidence.ToString()), ("@sha", resultSha256), ("@phase", newPhase), ("@now", tx.NowUs),
                    ("@revision", committedRevision)).ConfigureAwait(false);
                await WriteHistoryAsync(tx, attemptId, status, message, setEnd: true).ConfigureAwait(false);
                await ResolveOccurrenceAsync(tx, attempt.Str("occurrence_id")!, newPhase, attemptId).ConfigureAwait(false);
                return Decision<TerminalRecord>.Accept(new TerminalRecord(newPhase, true, false));
            }, ct).ConfigureAwait(false);
        }

        private enum StateRefusal { Conflict, Cancelled }

        private readonly record struct StateCommit(long? Revision, StateRefusal? Refusal, string Detail)
        {
            public static StateCommit Committed(long? revision) => new(revision, null, "");
            public static StateCommit Conflict(string detail) => new(null, StateRefusal.Conflict, detail);
            public static StateCommit Cancelled() => new(null, StateRefusal.Cancelled, "cancel recorded before commit");
        }

        /// <summary>
        /// The state half of T7. Only a success commits; a failure never commits a delta and needs
        /// none. Every check compares against what the parent recorded at dispatch, never against the worker's report.
        /// </summary>
        private static async Task<StateCommit> CommitStateAsync(
            DispatchTx tx, Dictionary<string, object?> attempt, TerminalEvidenceClass evidence, long? baseRevision, WorkerJobStateDelta? state)
        {
            if (baseRevision is null) return StateCommit.Conflict("state reported for an attempt dispatched without a snapshot");
            if (evidence != TerminalEvidenceClass.Tte1Success) return StateCommit.Committed(null);
            if (state is null) return StateCommit.Conflict("no state reported for an attempt dispatched with a snapshot");
            if (state.BaseRevision != baseRevision) return StateCommit.Conflict("reported base revision differs from the recorded base");

            var jobId = attempt.Str("job_id");
            var job = jobId is null ? null : await ReadJobAsync(tx, jobId).ConfigureAwait(false);
            if (job is null) return StateCommit.Conflict("job not found");
            if (!string.Equals(job.Str("lease_owner"), attempt.Str("lease_owner"), StringComparison.Ordinal)
                || job.Long("lease_fence_token") != attempt.Long("lease_fence_token")
                || !LeaseLive(job.Str("lease_owner"), job.Long("dd_lease_expires_us"), tx.NowUs))
                return StateCommit.Conflict("the attempt no longer holds the exact live lease it was dispatched under");
            if (await OpenHoldCountAsync(tx, jobId!).ConfigureAwait(false) > 0) return StateCommit.Conflict("job held");
            if (await tx.ScalarAsync("SELECT 1 FROM dispatch_cancels WHERE attempt_id = @a;", ("@a", attempt.Str("attempt_id"))).ConfigureAwait(false) is not null)
                return StateCommit.Cancelled();
            var current = Convert.ToInt64(await tx.ScalarAsync("SELECT state_revision FROM jobs WHERE id = @j;", ("@j", jobId)).ConfigureAwait(false),
                CultureInfo.InvariantCulture);
            if (current != baseRevision)
                return StateCommit.Conflict(string.Create(CultureInfo.InvariantCulture, $"job state revision {current} is not the recorded base {baseRevision}"));
            if (state.IsEmpty) return StateCommit.Committed(current);

            var updatedAt = Iso(tx.NowUs);
            foreach (var (key, value) in state.Set.Select(e => (e.Key, (object?)e.Value)).Concat(state.Remove.Select(k => (k, (object?)null))))
            {
                await tx.ExecExactAsync(1, """
                    INSERT INTO job_state (job_id, state_key, state_value, updated_at) VALUES (@j, @k, @v, @at)
                    ON CONFLICT (job_id, state_key) DO UPDATE SET state_value = EXCLUDED.state_value, updated_at = EXCLUDED.updated_at;
                    """, ("@j", jobId), ("@k", key), ("@v", value), ("@at", updatedAt)).ConfigureAwait(false);
            }
            await tx.ExecExactAsync(1, "UPDATE jobs SET state_revision = state_revision + 1 WHERE id = @j AND state_revision = @base;",
                ("@j", jobId), ("@base", baseRevision)).ConfigureAwait(false);
            return StateCommit.Committed(current + 1);
        }

        /// <summary>A success whose cancel was recorded first: closed CANCELLED, no state committed, no hold.</summary>
        private async Task<TerminalRecord> CloseCancelledAsync(DispatchTx tx, Dictionary<string, object?> attempt)
        {
            var attemptId = attempt.Str("attempt_id")!;
            await tx.ExecExactAsync(1, """
                UPDATE dispatch_attempts SET phase = 'Failed', terminal_status = 'Failed', terminal_reason = 'CANCELLED', terminal_at_us = @now
                 WHERE attempt_id = @a AND phase = 'DeliveryPossible';
                """, ("@now", tx.NowUs), ("@a", attemptId)).ConfigureAwait(false);
            await WriteHistoryAsync(tx, attemptId, "CANCELLED", "DD_CANCELLED_STATE_NOT_COMMITTED", setEnd: true).ConfigureAwait(false);
            await ResolveOccurrenceAsync(tx, attempt.Str("occurrence_id")!, AttemptPhases.Failed, attemptId).ConfigureAwait(false);
            return new TerminalRecord(AttemptPhases.Failed, true, false);
        }

        // ---- T8 / T9 / leases -------------------------------------------------------------------------

        /// <summary>
        /// T8: recovery of a job whose lease has expired or been released, by durable phase. Unauthorized
        /// attempts close as undelivered (retryable); authorized ones become AMBIGUOUS with a hold.
        /// </summary>
        public Task<DispatchOutcome<int>> RecoverJobAsync(string jobId, string reason = "LEASE_LOST", CancellationToken ct = default) =>
            RunAsync("T8", LockTarget.Job(jobId), null, async tx =>
            {
                var job = await ReadJobAsync(tx, jobId).ConfigureAwait(false);
                if (job is null) return Decision<int>.Refuse(DispatchCodes.NotFound);
                if (LeaseLive(job.Str("lease_owner"), job.Long("dd_lease_expires_us"), tx.NowUs))
                    return Decision<int>.Refuse(DispatchCodes.LeaseHeld);
                var attempts = await tx.QueryAsync(
                    $"SELECT attempt_id FROM dispatch_attempts WHERE job_id = @j AND phase IN {AttemptPhases.NonTerminalSqlList} ORDER BY attempt_id;",
                    ("@j", jobId)).ConfigureAwait(false);
                foreach (var attempt in attempts)
                    await CloseOrHoldAsync(tx, attempt.Str("attempt_id")!, reason, retryable: true).ConfigureAwait(false);
                return Decision<int>.Accept(attempts.Count);
            }, ct);

        /// <summary>
        /// T8 for a jobless occurrence whose occurrence lease has expired. A saved job's occurrence is refused:
        /// it is governed by the job lock and the job lease, and only <see cref="RecoverJobAsync"/> recovers it
        ///.
        /// </summary>
        public Task<DispatchOutcome<int>> RecoverOccurrenceAsync(string occurrenceId, string reason = "LEASE_LOST", CancellationToken ct = default) =>
            RunAsync("T8", LockTarget.Occurrence(occurrenceId), null, async tx =>
            {
                var occ = await tx.SingleAsync("SELECT job_id, lease_owner, lease_expires_us FROM occurrences WHERE occurrence_id = @o;", ("@o", occurrenceId)).ConfigureAwait(false);
                if (occ is null) return Decision<int>.Refuse(DispatchCodes.NotFound);
                if (!string.IsNullOrEmpty(occ.Str("job_id"))) return Decision<int>.Refuse(DispatchCodes.WrongTarget);
                if (LeaseLive(occ.Str("lease_owner"), occ.Long("lease_expires_us"), tx.NowUs)) return Decision<int>.Refuse(DispatchCodes.LeaseHeld);
                var attempts = await tx.QueryAsync(
                    $"SELECT attempt_id FROM dispatch_attempts WHERE occurrence_id = @o AND phase IN {AttemptPhases.NonTerminalSqlList} ORDER BY attempt_id;",
                    ("@o", occurrenceId)).ConfigureAwait(false);
                foreach (var attempt in attempts)
                    await CloseOrHoldAsync(tx, attempt.Str("attempt_id")!, reason, retryable: true).ConfigureAwait(false);
                return Decision<int>.Accept(attempts.Count);
            }, ct);

        /// <summary>
        /// T9: lease claim. The baseline predicates (enabled, tenant lifecycle Active, no portability fence,
        /// the design contract dispatch rule) plus no open hold and no non-terminal attempt. The fence always
        /// advances; expiry is on the database clock.
        /// </summary>
        public Task<DispatchOutcome<long>> ClaimJobLeaseAsync(string jobId, string owner, long durationUs, CancellationToken ct = default) =>
            RunAsync("T9", LockTarget.Job(jobId), null, async tx =>
            {
                var job = await ReadJobAsync(tx, jobId).ConfigureAwait(false);
                if (job is null) return Decision<long>.Refuse(DispatchCodes.NotFound);
                var ineligible = await JobEligibilityRefusalAsync(tx, job).ConfigureAwait(false);
                if (ineligible is not null) return Decision<long>.Refuse(ineligible);
                var currentOwner = job.Str("lease_owner");
                if (!string.Equals(currentOwner, owner, StringComparison.Ordinal)
                    && LeaseLive(currentOwner, job.Long("dd_lease_expires_us"), tx.NowUs))
                    return Decision<long>.Refuse(DispatchCodes.LeaseHeld);
                if (await OpenHoldCountAsync(tx, jobId).ConfigureAwait(false) > 0) return Decision<long>.Refuse(DispatchCodes.Held);
                if (await NonTerminalAttemptCountAsync(tx, jobId).ConfigureAwait(false) > 0) return Decision<long>.Refuse(DispatchCodes.RecoveryRequired);
                var fence = job.LongOr("lease_fence_token", 0) + 1;
                var until = tx.NowUs + durationUs;
                await tx.ExecExactAsync(1, """
                    UPDATE jobs SET lease_owner = @owner, lease_fence_token = @fence, dd_lease_expires_us = @until, lease_expires_at = @iso
                     WHERE id = @j AND lease_fence_token = @previous;
                    """,
                    ("@owner", owner), ("@fence", fence), ("@until", until), ("@iso", Iso(until)), ("@j", jobId),
                    ("@previous", fence - 1)).ConfigureAwait(false);
                return Decision<long>.Accept(fence);
            }, ct);

        /// <summary>Fenced lease renewal: must affect exactly one row.</summary>
        public Task<DispatchOutcome<bool>> RenewJobLeaseAsync(string jobId, string owner, long fence, long durationUs, CancellationToken ct = default) =>
            RunAsync("LEASE-RENEW", LockTarget.Job(jobId), null, async tx =>
            {
                var until = tx.NowUs + durationUs;
                var rows = await tx.ExecAsync("""
                    UPDATE jobs SET dd_lease_expires_us = @until, lease_expires_at = @iso
                     WHERE id = @j AND lease_owner = @owner AND lease_fence_token = @fence AND dd_lease_expires_us > @now;
                    """,
                    ("@until", until), ("@iso", Iso(until)), ("@j", jobId), ("@owner", owner), ("@fence", fence), ("@now", tx.NowUs)).ConfigureAwait(false);
                return rows == 1 ? Decision<bool>.Accept(true) : Decision<bool>.Refuse(DispatchCodes.LeaseNotHeld);
            }, ct);

        /// <summary>Fenced lease release: must affect exactly one row.</summary>
        public Task<DispatchOutcome<bool>> ReleaseJobLeaseAsync(string jobId, string owner, long fence, CancellationToken ct = default) =>
            RunAsync("LEASE-RELEASE", LockTarget.Job(jobId), null, async tx =>
            {
                var rows = await tx.ExecAsync("""
                    UPDATE jobs SET lease_owner = NULL, dd_lease_expires_us = NULL, lease_expires_at = NULL
                     WHERE id = @j AND lease_owner = @owner AND lease_fence_token = @fence;
                    """, ("@j", jobId), ("@owner", owner), ("@fence", fence)).ConfigureAwait(false);
                return rows == 1 ? Decision<bool>.Accept(true) : Decision<bool>.Refuse(DispatchCodes.LeaseNotHeld);
            }, ct);

        // ---- producers: T-PR, retirement, T-PC --------------------------------------------------------

        /// <summary>
        /// T-PR: registers a producer under the lock before any handoff. Refused once the
        /// producer set is closed (P-I2) and for an attempt that can no longer produce: a terminal attempt
        /// is not eligible. An unknown outcome must not be followed by a handoff
        ///; the caller repeats the request with the same operation ID, which replays the recorded
        /// producer ID instead of registering a second producer.
        /// </summary>
        public async Task<DispatchOutcome<string>> RegisterProducerAsync(
            string attemptId, ExecutorProducer producer, string opId, CancellationToken ct = default)
        {
            var lookup = await TargetOfAttemptAsync(attemptId, ct).ConfigureAwait(false);
            if (lookup.Kind != DispatchOutcomeKind.Replayed) return ForwardFailure<LockTarget, string>(lookup);
            var target = lookup.Value;
            return await RunAsync("T-PR", target, null, async tx =>
            {
                var requestHash = RequestHash(attemptId, producer.Kind, producer.NodeIncarnation, producer.Handle);
                var recorded = await RecordedOperationAsync(tx, opId, "T-PR", attemptId, requestHash).ConfigureAwait(false);
                if (recorded is { Matches: false }) return Decision<string>.Refuse(DispatchCodes.OperationIdReused);
                if (recorded is not null) return Decision<string>.Replay(recorded.Result);
                var attempt = await ReadAttemptAsync(tx, attemptId).ConfigureAwait(false);
                if (attempt is null) return Decision<string>.Refuse(DispatchCodes.NotFound);
                if (attempt.LongOr("producer_set_closed", 0) != 0) return Decision<string>.Refuse(DispatchCodes.ProducerSetClosed);
                if (AttemptPhases.IsTerminal(attempt.Str("phase"))) return Decision<string>.Refuse(DispatchCodes.WrongPhase);
                var producerId = await InsertProducerAsync(tx, attemptId, producer).ConfigureAwait(false);
                await RecordOperationAsync(tx, opId, "T-PR", attemptId, requestHash, producerId).ConfigureAwait(false);
                return Decision<string>.Accept(producerId);
            }, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Local retirement by positive local evidence (R-a). Incarnation proof (R-b, the design contract) is refused for
        /// every producer: it holds only when the executor's children are bound to its process (U-B2), and no executor
        /// binds them yet. One-shot children are started without a job object or process group, sandbox containers
        /// outlive the Orchestrator, remote executors run on another host, and an in-process run can start a tool or
        /// browser process of its own. A producer whose executor is gone is retired by T10-A instead.
        /// </summary>
        public Task<DispatchOutcome<bool>> RetireProducerLocalAsync(string producerId, string evidenceKind, string evidence, CancellationToken ct = default) =>
            UpdateProducerAsync("RETIRE-LOCAL", producerId, async (tx, producer) =>
            {
                if (evidenceKind == "R-b") return Decision<bool>.Refuse(DispatchCodes.ChildBindingUnproven);
                if (evidenceKind != "R-a") return Decision<bool>.Refuse(DispatchCodes.AcknowledgementRequired);
                if (producer.Str("local_state") == "Retired") return Decision<bool>.Accept(false);
                await tx.ExecExactAsync(1, """
                    UPDATE producers SET local_state = 'Retired', local_retired_by = @kind, local_retired_at_us = @now, evidence = @evidence
                     WHERE producer_id = @p AND local_state = 'Active';
                    """, ("@kind", evidenceKind), ("@now", tx.NowUs), ("@evidence", evidence), ("@p", producerId)).ConfigureAwait(false);
                return Decision<bool>.Accept(true);
            }, ct);

        /// <summary>
        /// Records a remote handoff by the producer. The state only rises
        /// (None &lt; No &lt; Unknown): a later proven-ended operation never clears an earlier unknown one.
        /// <para>
        /// Evidence that arrives after the producer declared its accounting complete, after an attestation,
        /// or after the producer set closed is late. It is never dropped and never
        /// silently rewrites a closed decision: it is kept as a <c>LATE_REMOTE_HANDOFF</c> evidence row, an
        /// unknown continuation clears any attestation, and when the set is already closed the attempt is held
        /// again and the job's admission generation advances, so eligibility returns only through a new
        /// reconciliation.
        /// </para>
        /// </summary>
        public Task<DispatchOutcome<HandoffRecord>> RecordRemoteHandoffAsync(string producerId, string continuation, CancellationToken ct = default) =>
            UpdateProducerAsync("REMOTE-HANDOFF", producerId, async (tx, producer) =>
            {
                if (continuation is not (RemoteContinuation.No or RemoteContinuation.Unknown))
                    return Decision<HandoffRecord>.Refuse(DispatchCodes.AcknowledgementRequired);
                var attemptId = producer.Str("attempt_id")!;
                var attempt = await ReadAttemptAsync(tx, attemptId).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("Attempt vanished under its lock.");
                var closed = attempt.LongOr("producer_set_closed", 0) != 0;
                var late = closed || producer.Str("handoff_accounting") != HandoffAccounting.Open;

                var current = producer.Str("remote_continuation");
                var recorded = current!;
                if (RemoteContinuation.Rank(continuation) > RemoteContinuation.Rank(current))
                {
                    await tx.ExecExactAsync(1, "UPDATE producers SET remote_continuation = @c WHERE producer_id = @p AND remote_continuation = @current;",
                        ("@c", continuation), ("@p", producerId), ("@current", current)).ConfigureAwait(false);
                    recorded = continuation;
                }

                if (!late) return Decision<HandoffRecord>.Accept(new HandoffRecord(recorded, false));

                await tx.ExecExactAsync(1,
                    "INSERT INTO dispatch_evidence (evidence_id, attempt_id, kind, detail, recorded_at_us) VALUES (@e, @a, 'LATE_REMOTE_HANDOFF', @d, @now);",
                    ("@e", Guid.NewGuid().ToString("N")), ("@a", attemptId),
                    ("@d", string.Create(CultureInfo.InvariantCulture, $"producer={producerId};continuation={continuation};set_closed={closed}")),
                    ("@now", tx.NowUs)).ConfigureAwait(false);
                if (continuation == RemoteContinuation.Unknown)
                    await tx.ExecAsync("UPDATE producers SET remote_attested = 0 WHERE producer_id = @p;", ("@p", producerId)).ConfigureAwait(false);
                if (closed && continuation == RemoteContinuation.Unknown
                    && await CountAsync(tx, "SELECT COUNT(*) FROM holds WHERE attempt_id = @a AND released_at_us IS NULL;", ("@a", attemptId)).ConfigureAwait(false) == 0)
                {
                    await tx.ExecExactAsync(1, """
                        INSERT INTO holds (hold_id, tenant_key, job_id, occurrence_id, attempt_id, reason_code, created_at_us)
                        VALUES (@h, @tenant, @j, @o, @a, 'LATE_REMOTE_HANDOFF', @now);
                        """,
                        ("@h", Guid.NewGuid().ToString("N")), ("@tenant", attempt.Str("tenant_key")), ("@j", attempt.Str("job_id")),
                        ("@o", attempt.Str("occurrence_id")), ("@a", attemptId), ("@now", tx.NowUs)).ConfigureAwait(false);
                    if (attempt.Str("job_id") is { } jobId)
                        await tx.ExecExactAsync(1, "UPDATE jobs SET admission_generation = admission_generation + 1 WHERE id = @j;", ("@j", jobId)).ConfigureAwait(false);
                }

                return Decision<HandoffRecord>.Accept(new HandoffRecord(recorded, true));
            }, ct);

        /// <summary>
        /// The producer's positive statement that its handoff accounting is complete: every remote handoff it
        /// made has been reported. Until then, "no handoffs recorded" cannot be told
        /// apart from "accounting not yet arrived", and T-PC refuses. Idempotent.
        /// </summary>
        public Task<DispatchOutcome<bool>> CompleteHandoffAccountingAsync(string producerId, string evidence, CancellationToken ct = default) =>
            UpdateProducerAsync("ACCOUNTING-COMPLETE", producerId, async (tx, producer) =>
            {
                if (string.IsNullOrWhiteSpace(evidence)) return Decision<bool>.Refuse(DispatchCodes.AcknowledgementRequired);
                if (producer.Str("handoff_accounting") != HandoffAccounting.Open) return Decision<bool>.Accept(false);
                await tx.ExecExactAsync(1,
                    "UPDATE producers SET handoff_accounting = 'Complete', accounting_evidence = @e WHERE producer_id = @p AND handoff_accounting = 'Open';",
                    ("@e", evidence), ("@p", producerId)).ConfigureAwait(false);
                return Decision<bool>.Accept(true);
            }, ct);

        private async Task<DispatchOutcome<T>> UpdateProducerAsync<T>(
            string transition, string producerId, Func<DispatchTx, Dictionary<string, object?>, Task<Decision<T>>> body, CancellationToken ct)
        {
            var attemptLookup = await AttemptOfProducerAsync(producerId, ct).ConfigureAwait(false);
            if (attemptLookup.Kind != DispatchOutcomeKind.Replayed) return ForwardFailure<string, T>(attemptLookup);
            var lookup = await TargetOfAttemptAsync(attemptLookup.Value!, ct).ConfigureAwait(false);
            if (lookup.Kind != DispatchOutcomeKind.Replayed) return ForwardFailure<LockTarget, T>(lookup);
            var target = lookup.Value;
            return await RunAsync(transition, target, null, async tx =>
            {
                var producer = await tx.SingleAsync("SELECT * FROM producers WHERE producer_id = @p;", ("@p", producerId)).ConfigureAwait(false);
                return producer is null ? Decision<T>.Refuse(DispatchCodes.NotFound) : await body(tx, producer).ConfigureAwait(false);
            }, ct).ConfigureAwait(false);
        }

        private Task<DispatchOutcome<string>> AttemptOfProducerAsync(string producerId, CancellationToken ct) =>
            RunAsync("READ", LockTarget.None, null, async tx =>
            {
                var value = await tx.ScalarAsync("SELECT attempt_id FROM producers WHERE producer_id = @p;", ("@p", producerId)).ConfigureAwait(false);
                return value is null ? Decision<string>.Refuse(DispatchCodes.NotFound) : Decision<string>.Replay(Convert.ToString(value, CultureInfo.InvariantCulture)!);
            }, ct);

        /// <summary>
        /// T-PC: closes the producer set of a terminal attempt when every producer is
        /// retired locally and remotely (remote continuation None or No, or attested by T10-A), and every
        /// producer has given positive evidence that its handoff accounting is complete or an operator
        /// attested it. Repeating a closure after an unknown outcome is idempotent.
        /// </summary>
        public async Task<DispatchOutcome<bool>> CloseProducerSetAsync(string attemptId, CancellationToken ct = default)
        {
            var lookup = await TargetOfAttemptAsync(attemptId, ct).ConfigureAwait(false);
            if (lookup.Kind != DispatchOutcomeKind.Replayed) return ForwardFailure<LockTarget, bool>(lookup);
            var target = lookup.Value;
            return await RunAsync("T-PC", target, null, async tx =>
            {
                var attempt = await ReadAttemptAsync(tx, attemptId).ConfigureAwait(false);
                if (attempt is null) return Decision<bool>.Refuse(DispatchCodes.NotFound);
                if (attempt.LongOr("producer_set_closed", 0) != 0) return Decision<bool>.Accept(false);
                if (!AttemptPhases.IsTerminal(attempt.Str("phase"))) return Decision<bool>.Refuse(DispatchCodes.AttemptNotTerminal);
                var outstanding = await CountAsync(tx, """
                    SELECT COUNT(*) FROM producers
                     WHERE attempt_id = @a
                       AND (local_state <> 'Retired' OR (remote_continuation = 'Unknown' AND remote_attested = 0));
                    """, ("@a", attemptId)).ConfigureAwait(false);
                if (outstanding > 0) return Decision<bool>.Refuse(DispatchCodes.ProducersOutstanding);
                var unaccounted = await CountAsync(tx, "SELECT COUNT(*) FROM producers WHERE attempt_id = @a AND handoff_accounting = 'Open';",
                    ("@a", attemptId)).ConfigureAwait(false);
                if (unaccounted > 0) return Decision<bool>.Refuse(DispatchCodes.HandoffAccountingIncomplete);
                await tx.ExecExactAsync(1,
                    "UPDATE dispatch_attempts SET producer_set_closed = 1, producer_set_closed_at_us = @now WHERE attempt_id = @a AND producer_set_closed = 0;",
                    ("@now", tx.NowUs), ("@a", attemptId)).ConfigureAwait(false);
                return Decision<bool>.Accept(true);
            }, ct).ConfigureAwait(false);
        }

        // ---- T10-A / T10-D / T10-R --------------------------------------------------------------------

        /// <summary>
        /// T10-A: an operator attests retirement of one producer, per part, with an
        /// explicit acknowledgement. It consumes a trusted, current and complete activity assessment of that
        /// producer: from an assessor the policy trusts, no older than the policy allows
        /// on the database clock, and with a check for every source the producer's route requires. A nonempty
        /// list is not enough. Refused while the attempt is non-terminal or any check observed activity. A
        /// check without evidence is recorded as absence of evidence, never as proof. An attestation of the
        /// remote part also stands in for the producer's own handoff accounting. Available at AS-0: it never
        /// authorizes execution.
        /// </summary>
        public Task<DispatchOutcome<bool>> AttestRetirementAsync(
            string producerId, RetirementPart part, string actor, string reason, string acknowledgement,
            ActivityAssessment assessment, string opId, CancellationToken ct = default) =>
            UpdateProducerAsync("T10-A", producerId, async (tx, producer) =>
            {
                var requestHash = RequestHash(producerId, part.ToString(), actor, reason, acknowledgement, assessment.AssessorId,
                    assessment.AssessedAtUs, assessment.Checks);
                var recorded = await RecordedOperationAsync(tx, opId, "T10-A", producerId, requestHash).ConfigureAwait(false);
                if (recorded is { Matches: false }) return Decision<bool>.Refuse(DispatchCodes.OperationIdReused);
                if (recorded is not null) return Decision<bool>.Replay(true);
                if (string.IsNullOrWhiteSpace(actor) || string.IsNullOrWhiteSpace(reason) || string.IsNullOrWhiteSpace(acknowledgement))
                    return Decision<bool>.Refuse(DispatchCodes.AcknowledgementRequired);
                // R-5: the attestation must rest on activity checks that were actually run; an empty set is
                // not evidence of anything. Absence of evidence is allowed but must be stated per check.
                if (assessment.Checks.Count == 0) return Decision<bool>.Refuse(DispatchCodes.ActivityCheckRequired);
                if (!string.Equals(assessment.ProducerId, producerId, StringComparison.Ordinal)
                    || !ActivityPolicy.IsTrusted(assessment.AssessorId)
                    || assessment.AssessedAtUs > tx.NowUs
                    || tx.NowUs - assessment.AssessedAtUs > ActivityPolicy.MaxAgeUs)
                    return Decision<bool>.Refuse(DispatchCodes.AssessmentUntrusted);
                var covered = new HashSet<string>(assessment.Checks.Select(c => c.Source), StringComparer.Ordinal);
                if (!ActivityPolicy.RequiredSources(producer.Str("producer_kind") ?? string.Empty, part).All(covered.Contains))
                    return Decision<bool>.Refuse(DispatchCodes.AssessmentInsufficient);
                var attempt = await ReadAttemptAsync(tx, producer.Str("attempt_id")!).ConfigureAwait(false);
                if (attempt is null || !AttemptPhases.IsTerminal(attempt.Str("phase"))) return Decision<bool>.Refuse(DispatchCodes.AttemptNotTerminal);
                if (assessment.Checks.Any(a => a.ActivityObserved)) return Decision<bool>.Refuse(DispatchCodes.ActivityObserved);

                if (part is RetirementPart.Local or RetirementPart.Both)
                {
                    await tx.ExecAsync("""
                        UPDATE producers SET local_state = 'Retired', local_retired_by = 'T10-A', local_retired_at_us = @now
                         WHERE producer_id = @p AND local_state = 'Active';
                        """, ("@now", tx.NowUs), ("@p", producerId)).ConfigureAwait(false);
                }

                if (part is RetirementPart.Remote or RetirementPart.Both)
                {
                    await tx.ExecExactAsync(1, "UPDATE producers SET remote_attested = 1 WHERE producer_id = @p;", ("@p", producerId)).ConfigureAwait(false);
                    await tx.ExecAsync("UPDATE producers SET handoff_accounting = @attested WHERE producer_id = @p AND handoff_accounting = 'Open';",
                        ("@attested", HandoffAccounting.Attested), ("@p", producerId)).ConfigureAwait(false);
                }

                var details = string.Create(CultureInfo.InvariantCulture, $"assessor={assessment.AssessorId};assessed_at_us={assessment.AssessedAtUs};")
                    + string.Join(";", assessment.Checks.Select(a =>
                        string.Create(CultureInfo.InvariantCulture, $"{a.Source}={(a.EvidenceAvailable ? "no-activity" : "absence-of-evidence")}:{a.Detail}")));
                await AppendDispositionAsync(tx, opId, "T10-A:" + part, null, producer.Str("attempt_id"), producerId, actor, reason, acknowledgement, details).ConfigureAwait(false);
                await RecordOperationAsync(tx, opId, "T10-A", producerId, requestHash, "true").ConfigureAwait(false);
                return Decision<bool>.Accept(true);
            }, ct);

        /// <summary>
        /// T10-D: records the operator's effect disposition and preserves the original evidence. It never
        /// changes eligibility and never establishes retirement.
        /// </summary>
        public async Task<DispatchOutcome<bool>> RecordDispositionAsync(
            string holdId, HoldDisposition disposition, string actor, string reason, string opId, CancellationToken ct = default)
        {
            var hold = await ReadHoldTargetAsync(holdId, ct).ConfigureAwait(false);
            if (hold.Kind != DispatchOutcomeKind.Replayed) return ForwardFailure<LockTarget, bool>(hold);
            return await RunAsync("T10-D", hold.Value, null, async tx =>
            {
                var requestHash = RequestHash(holdId, disposition.ToString(), actor, reason);
                var recorded = await RecordedOperationAsync(tx, opId, "T10-D", holdId, requestHash).ConfigureAwait(false);
                if (recorded is { Matches: false }) return Decision<bool>.Refuse(DispatchCodes.OperationIdReused);
                if (recorded is not null) return Decision<bool>.Replay(true);
                if (string.IsNullOrWhiteSpace(actor) || string.IsNullOrWhiteSpace(reason)) return Decision<bool>.Refuse(DispatchCodes.AcknowledgementRequired);
                var row = await tx.SingleAsync("SELECT * FROM holds WHERE hold_id = @h;", ("@h", holdId)).ConfigureAwait(false);
                if (row is null || row.Long("released_at_us") is not null) return Decision<bool>.Refuse(DispatchCodes.HoldNotOpen);
                var attemptId = row.Str("attempt_id")!;
                if (disposition == HoldDisposition.CompletedPerReceipt
                    && await CountAsync(tx, "SELECT COUNT(*) FROM dispatch_receipts WHERE attempt_id = @a;", ("@a", attemptId)).ConfigureAwait(false) == 0)
                    return Decision<bool>.Refuse(DispatchCodes.ReceiptRequired);

                await tx.ExecExactAsync(1,
                    "UPDATE holds SET disposition = @d, disposition_op_id = @op, disposed_at_us = @now WHERE hold_id = @h AND released_at_us IS NULL;",
                    ("@d", disposition.ToString()), ("@op", opId), ("@now", tx.NowUs), ("@h", holdId)).ConfigureAwait(false);
                await tx.ExecAsync(
                    "UPDATE dispatch_attempts SET original_status = COALESCE(original_status, terminal_status) WHERE attempt_id = @a;",
                    ("@a", attemptId)).ConfigureAwait(false);
                var display = disposition switch
                {
                    HoldDisposition.MarkFailed => "RECONCILED_FAILED",
                    HoldDisposition.CompletedNoState => "RECONCILED_COMPLETED_NO_STATE",
                    HoldDisposition.CompletedPerReceipt => "RECONCILED_COMPLETED_PER_RECEIPT",
                    HoldDisposition.EffectsUnknown => "RECONCILED_EFFECTS_UNKNOWN",
                    _ => throw new ArgumentOutOfRangeException(nameof(disposition)),
                };
                await WriteHistoryAsync(tx, attemptId, display, null, setEnd: false).ConfigureAwait(false);
                // A reconciled outcome publishes its disposition, except one without a verified output.
                var published = disposition switch
                {
                    HoldDisposition.MarkFailed => CompletionStatuses.ReconciledFailed,
                    HoldDisposition.CompletedPerReceipt => CompletionStatuses.ReconciledCompletedPerReceipt,
                    _ => null,
                };
                if (published is not null)
                    await PublishCompletionAsync(tx, row.Str("occurrence_id")!, attemptId, published).ConfigureAwait(false);
                await AppendDispositionAsync(tx, opId, "T10-D:" + disposition, holdId, attemptId, null, actor, reason, null, null).ConfigureAwait(false);
                await RecordOperationAsync(tx, opId, "T10-D", holdId, requestHash, "true").ConfigureAwait(false);
                return Decision<bool>.Accept(true);
            }, ct).ConfigureAwait(false);
        }

        private Task<DispatchOutcome<LockTarget>> ReadHoldTargetAsync(string holdId, CancellationToken ct) =>
            RunAsync("READ", LockTarget.None, null, async tx =>
            {
                var row = await tx.SingleAsync("SELECT job_id, occurrence_id FROM holds WHERE hold_id = @h;", ("@h", holdId)).ConfigureAwait(false);
                if (row is null) return Decision<LockTarget>.Refuse(DispatchCodes.NotFound);
                var jobId = row.Str("job_id");
                return Decision<LockTarget>.Replay(string.IsNullOrEmpty(jobId) ? LockTarget.Occurrence(row.Str("occurrence_id")!) : LockTarget.Job(jobId));
            }, ct);

        /// <summary>
        /// T10-R: releases eligibility, and nothing else.
        /// Requires every listed hold to be open and disposed, every held attempt's producer set to be closed
        /// with no producer outstanding (both re-read under the lock, the design contract R-4), and no other open hold
        /// on the job. It bumps the admission generation, advances the schedule of record without catch-up
        /// (keeping a manual-only schedule), and supersedes not-started occurrences. It creates no occurrence
        /// and runs nothing: a run-now after release enters through ordinary admission (T1) with the returned
        /// generation. Returns the new admission generation; a replay returns the recorded one.
        /// </summary>
        public Task<DispatchOutcome<long>> ReleaseAsync(
            string jobId, IReadOnlyList<string> holdIds, string actor, string reason, string opId, CancellationToken ct = default) =>
            RunAsync("T10-R", LockTarget.Job(jobId), null, async tx =>
            {
                var requestHash = RequestHash(jobId, holdIds, actor, reason);
                var recorded = await RecordedOperationAsync(tx, opId, "T10-R", jobId, requestHash).ConfigureAwait(false);
                if (recorded is { Matches: false }) return Decision<long>.Refuse(DispatchCodes.OperationIdReused);
                if (recorded is not null) return Decision<long>.Replay(long.Parse(recorded.Result, CultureInfo.InvariantCulture));
                if (string.IsNullOrWhiteSpace(actor) || string.IsNullOrWhiteSpace(reason) || holdIds.Count == 0)
                    return Decision<long>.Refuse(DispatchCodes.AcknowledgementRequired);
                var job = await ReadJobAsync(tx, jobId).ConfigureAwait(false);
                if (job is null) return Decision<long>.Refuse(DispatchCodes.NotFound);

                foreach (var holdId in holdIds)
                {
                    var hold = await tx.SingleAsync("SELECT * FROM holds WHERE hold_id = @h AND job_id = @j;", ("@h", holdId), ("@j", jobId)).ConfigureAwait(false);
                    if (hold is null || hold.Long("released_at_us") is not null) return Decision<long>.Refuse(DispatchCodes.HoldNotOpen);
                    if (hold.Str("disposition") is null) return Decision<long>.Refuse(DispatchCodes.HoldNotDisposed);
                    var heldAttempt = hold.Str("attempt_id");
                    var closed = Convert.ToInt64(await tx.ScalarAsync("SELECT producer_set_closed FROM dispatch_attempts WHERE attempt_id = @a;",
                        ("@a", heldAttempt)).ConfigureAwait(false) ?? 0L, CultureInfo.InvariantCulture);
                    if (closed == 0) return Decision<long>.Refuse(DispatchCodes.ProducersOutstanding);
                    // Late evidence can reopen a closed set's accounting: closure alone is not enough.
                    if (await CountAsync(tx, """
                            SELECT COUNT(*) FROM producers
                             WHERE attempt_id = @a AND (local_state <> 'Retired' OR (remote_continuation = 'Unknown' AND remote_attested = 0));
                            """, ("@a", heldAttempt)).ConfigureAwait(false) > 0)
                        return Decision<long>.Refuse(DispatchCodes.ProducersOutstanding);
                }

                if (await OpenHoldCountAsync(tx, jobId).ConfigureAwait(false) != holdIds.Distinct(StringComparer.Ordinal).Count())
                    return Decision<long>.Refuse(DispatchCodes.OtherHoldsOpen);

                foreach (var holdId in holdIds.Distinct(StringComparer.Ordinal))
                {
                    await tx.ExecExactAsync(1,
                        "UPDATE holds SET released_at_us = @now, release_op_id = @op WHERE hold_id = @h AND released_at_us IS NULL;",
                        ("@now", tx.NowUs), ("@op", opId), ("@h", holdId)).ConfigureAwait(false);
                    await AppendDispositionAsync(tx, opId, "T10-R", holdId, null, null, actor, reason, null, null).ConfigureAwait(false);
                    var heldOccurrence = await tx.TextAsync("SELECT occurrence_id FROM holds WHERE hold_id = @h;", ("@h", holdId)).ConfigureAwait(false);
                    if (heldOccurrence is not null) await StartKeyRetentionAsync(tx, heldOccurrence).ConfigureAwait(false);
                }

                var generation = await RestoreEligibilityAsync(tx, jobId).ConfigureAwait(false);
                await RecordOperationAsync(tx, opId, "T10-R", jobId, requestHash, generation.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false);
                return Decision<long>.Accept(generation);
            }, ct);

        /// <summary>
        /// The eligibility half of a release, once a job has no open hold of either kind: bumps the admission
        /// generation, supersedes not-started occurrences, and advances the schedule of record without catch-up
        /// (keeping a manual-only schedule). Creates no occurrence and runs nothing. Returns the new generation.
        /// </summary>
        private async Task<long> RestoreEligibilityAsync(DispatchTx tx, string jobId)
        {
            await tx.ExecExactAsync(1, "UPDATE jobs SET admission_generation = admission_generation + 1 WHERE id = @j;", ("@j", jobId)).ConfigureAwait(false);

            // Supersede occurrences that never started (no authorized attempt).
            var open = await tx.QueryAsync("SELECT occurrence_id FROM occurrences WHERE job_id = @j AND state = 'Open';", ("@j", jobId)).ConfigureAwait(false);
            foreach (var occ in open)
            {
                var occurrenceId = occ.Str("occurrence_id")!;
                var created = await tx.QueryAsync("SELECT attempt_id FROM dispatch_attempts WHERE occurrence_id = @o AND phase IN ('Created','Reserved');", ("@o", occurrenceId)).ConfigureAwait(false);
                foreach (var attempt in created)
                    await CloseOrHoldAsync(tx, attempt.Str("attempt_id")!, "SUPERSEDED_BY_RECONCILIATION", retryable: false).ConfigureAwait(false);
                await ResolveOccurrenceAsync(tx, occurrenceId, "SUPERSEDED_BY_RECONCILIATION", null).ConfigureAwait(false);
            }

            // Advance the schedule of record to the next future instant; no catch-up (O-40b-1).
            var links = await tx.QueryAsync("""
                SELECT js.schedule_id, s.cron, s.time_zone FROM job_schedules js JOIN schedules s ON s.id = js.schedule_id WHERE js.job_id = @j;
                """, ("@j", jobId)).ConfigureAwait(false);
            foreach (var link in links)
            {
                var next = _schedule.NextCronUs(link.Str("schedule_id")!, link.Str("cron") ?? string.Empty, link.Str("time_zone") ?? "UTC", tx.NowUs);
                await tx.ExecExactAsync(1, "UPDATE job_schedules SET next_run = @next WHERE job_id = @j AND schedule_id = @s;",
                    ("@next", next is null ? null : Iso(next.Value)), ("@j", jobId), ("@s", link.Str("schedule_id"))).ConfigureAwait(false);
            }

            if (links.Count == 0)
            {
                var fresh = await ReadJobAsync(tx, jobId).ConfigureAwait(false);
                await tx.ExecExactAsync(1, "UPDATE jobs SET next_run = @next, interval_pending_occurrence = NULL WHERE id = @j;",
                    ("@next", NextIntervalRunIso(fresh!, tx.NowUs)), ("@j", jobId)).ConfigureAwait(false);
            }

            var generation = Convert.ToInt64(await tx.ScalarAsync("SELECT admission_generation FROM jobs WHERE id = @j;", ("@j", jobId)).ConfigureAwait(false),
                CultureInfo.InvariantCulture);
            return generation;
        }
    }
}
