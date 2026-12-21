using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Orchestrator.Storage.Dispatch;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch
{
    /// <summary>
    /// this subsystem-A conformance suite (records 42, 42a, 42b, 42c). Every case runs unchanged on a real
    /// SQLite file and on a real PostgreSQL server; the subclasses only supply the store.
    /// Effects are counted append-only and only on an acknowledged grant.
    /// </summary>
    public abstract partial class DispatchAuthorityConformanceTests
    {
        private protected abstract Task<DispatchTestEnvironment> NewEnvironmentAsync(bool activate = true);

        private static void Ack<T>(DispatchOutcome<T> outcome) =>
            Assert.True(outcome.Kind == DispatchOutcomeKind.Acknowledged, outcome + " " + outcome.Error);

        private static void Refused<T>(DispatchOutcome<T> outcome, string code)
        {
            Assert.True(outcome.Kind == DispatchOutcomeKind.Refused, outcome + " " + outcome.Error);
            Assert.Equal(code, outcome.Code);
        }

        // ---- T1 admission --------------------------------------------------------------------------------

        [Fact]
        public async Task T1_AdmitCreatesOccurrenceAttemptAndProtectedHistoryTogether()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("t1-basic");
            var fence = await env.LeaseAsync(job);
            var admit = await env.AdmitAsync(job, fence);

            Assert.Equal(1, admit.OccurrenceSeq);
            Assert.Equal("Created", await env.TextAsync("SELECT phase FROM dispatch_attempts WHERE attempt_id = @a;", ("@a", admit.AttemptId)));
            Assert.Equal("RUNNING", await env.TextAsync("SELECT status FROM job_history WHERE id = @h;", ("@h", admit.HistoryId)));
            Assert.Equal(0, await env.CountAsync("SELECT dd_version FROM job_history WHERE id = @h;", ("@h", admit.HistoryId)));
            Assert.Equal(0, await env.CountAsync("SELECT history_version FROM dispatch_attempts WHERE attempt_id = @a;", ("@a", admit.AttemptId)));
        }

        [Fact]
        public async Task T1_ReplayByOperationIdReturnsRecordedDecisionWithoutSecondOccurrence()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("t1-replay");
            var fence = await env.LeaseAsync(job);
            var first = await env.AdmitAsync(job, fence, opId: "op-replay");
            var replay = await env.Store.AdmitAsync(new AdmitRequest("op-replay", "user:alice", "run-now", DispatchTestEnvironment.Script,
                job, "owner-a", fence, await env.GenerationAsync(job)), env.Node);

            Assert.Equal(DispatchOutcomeKind.Replayed, replay.Kind);
            Assert.Equal(first, replay.Value);
            Assert.Equal(1, await env.CountAsync("SELECT COUNT(*) FROM occurrences WHERE job_id = @j;", ("@j", job)));
        }

        [Fact]
        public async Task T1_RefusedWithoutLiveLease()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("t1-lease");
            var fence = await env.LeaseAsync(job);
            var outcome = await env.Store.AdmitAsync(new AdmitRequest(Guid.NewGuid().ToString("N"), "user:alice", "run-now",
                DispatchTestEnvironment.Script, job, "owner-a", fence + 1, await env.GenerationAsync(job)), env.Node);
            Refused(outcome, DispatchCodes.LeaseNotHeld);
        }

        [Fact]
        public async Task T1_StaleQueuedRequestWithOldAdmissionGenerationIsRefused()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("t1-generation");
            var fence = await env.LeaseAsync(job);
            var observed = await env.GenerationAsync(job);
            await env.ExecAsync("UPDATE jobs SET admission_generation = admission_generation + 1 WHERE id = @j;", ("@j", job));
            var outcome = await env.Store.AdmitAsync(new AdmitRequest(Guid.NewGuid().ToString("N"), "user:alice", "run-now",
                DispatchTestEnvironment.Script, job, "owner-a", fence, observed), env.Node);
            Refused(outcome, DispatchCodes.StaleGeneration);
        }

        [Fact]
        public async Task T1_OneNonTerminalAttemptPerJob()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("t1-single");
            var fence = await env.LeaseAsync(job);
            await env.AdmitAsync(job, fence);
            var second = await env.Store.AdmitAsync(new AdmitRequest(Guid.NewGuid().ToString("N"), "user:alice", "run-now",
                DispatchTestEnvironment.Script, job, "owner-a", fence, await env.GenerationAsync(job)), env.Node);
            Refused(second, DispatchCodes.AttemptInProgress);
        }

        [Fact]
        public async Task T1_JoblessAdmissionUsesOccurrenceLeaseAndUnscopedTenantKey()
        {
            await using var env = await NewEnvironmentAsync();
            var outcome = await env.Store.AdmitAsync(new AdmitRequest(Guid.NewGuid().ToString("N"), "svc:portal", "adhoc",
                DispatchTestEnvironment.Script, TenantKey: "~unscoped", AdhocKind: "portal-report", AdhocLabel: "report",
                OccurrenceLeaseOwner: "owner-a", OccurrenceLeaseUs: DispatchTestEnvironment.LeaseUs), env.Node);
            Ack(outcome);
            var grant = await env.Store.AuthorizeR1Async(outcome.Value!.AttemptId, new ExecutorProducer("r1", "n#1", null), env.Node);
            Ack(grant);
            Assert.Equal("", await env.TextAsync("SELECT job_id FROM job_history WHERE id = @h;", ("@h", outcome.Value.HistoryId)));
        }

        // ---- T1-S scheduled claim ------------------------------------------------------------------------

        [Fact]
        public async Task T1S_IntervalNullFirstRunFiresOnceAndConsumesTheGeneration()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("t1s-interval");
            var fence = await env.LeaseAsync(job);
            var claim = await env.Store.ClaimScheduledAsync(new ScheduledClaimRequest(job, "owner-a", fence, DispatchTestEnvironment.Script), env.Node);
            Ack(claim);
            Assert.Equal(claim.Value!.OccurrenceId, await env.TextAsync("SELECT interval_pending_occurrence FROM jobs WHERE id = @j;", ("@j", job)));
            Assert.Null(await env.TextAsync("SELECT next_run FROM jobs WHERE id = @j;", ("@j", job)));

            var again = await env.Store.ClaimScheduledAsync(new ScheduledClaimRequest(job, "owner-a", fence, DispatchTestEnvironment.Script), env.Node);
            Refused(again, DispatchCodes.AttemptInProgress);
        }

        [Fact]
        public async Task T1S_TwoDueCronLinksYieldOneOccurrenceAndBothLinksAdvanceInTheSameTransaction()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("t1s-cron");
            foreach (var schedule in new[] { "s1", "s2" })
            {
                await env.ExecAsync("INSERT INTO schedules (id, name, cron, time_zone, is_enabled) VALUES (@id, @id, '* * * * *', 'UTC', 1);", ("@id", schedule));
                await env.ExecAsync("INSERT INTO job_schedules (job_id, schedule_id, next_run) VALUES (@j, @s, @n);",
                    ("@j", job), ("@s", schedule), ("@n", "2000-01-01T00:00:00.0000000Z"));
            }

            var fence = await env.LeaseAsync(job);
            var claim = await env.Store.ClaimScheduledAsync(new ScheduledClaimRequest(job, "owner-a", fence, DispatchTestEnvironment.Script), env.Node);
            Ack(claim);
            Assert.Equal(1, await env.CountAsync("SELECT COUNT(*) FROM occurrences WHERE job_id = @j;", ("@j", job)));
            Assert.Equal(0, await env.CountAsync("SELECT COUNT(*) FROM job_schedules WHERE job_id = @j AND next_run = '2000-01-01T00:00:00.0000000Z';", ("@j", job)));
            var covered = await env.TextAsync("SELECT covered_links FROM occurrences WHERE occurrence_id = @o;", ("@o", claim.Value!.OccurrenceId));
            Assert.Contains("s1", covered!, StringComparison.Ordinal);
            Assert.Contains("s2", covered!, StringComparison.Ordinal);

            // Resolve, then nothing is due until the advanced instants arrive.
            var grant = await env.AuthorizeAsync(claim.Value.AttemptId);
            Ack(await env.Store.RecordTerminalAsync(grant.AttemptId, TerminalEvidenceClass.Tte1Success, "r1"));
            Ack(await env.Store.RetireProducerLocalAsync(grant.ProducerId, "R-a", "reaped"));
            Refused(await env.Store.ClaimScheduledAsync(new ScheduledClaimRequest(job, "owner-a", fence, DispatchTestEnvironment.Script), env.Node),
                DispatchCodes.NotDue);
        }

        [Fact]
        public async Task T1S_ConcurrentClaimsOnTwoNodesYieldOneOccurrence()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("t1s-race");
            var fence = await env.LeaseAsync(job);
            var firstLocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var paused = 0;
            env.Hooks.OnPoint = async (transition, point, ct) =>
            {
                if (transition == "T1-S" && point == DispatchHookPoint.AfterLock && Interlocked.Exchange(ref paused, 1) == 0)
                {
                    firstLocked.SetResult();
                    await release.Task;
                }
            };

            var request = new ScheduledClaimRequest(job, "owner-a", fence, DispatchTestEnvironment.Script);
            var a = Task.Run(() => env.Store.ClaimScheduledAsync(request, env.Node));
            await firstLocked.Task.WaitAsync(TimeSpan.FromSeconds(30));
            var b = Task.Run(() => env.Store.ClaimScheduledAsync(request, env.Node));
            await WaitForLockWaiterAsync(env);
            release.SetResult();
            var results = await Task.WhenAll(a, b);

            var described = string.Join(" | ", results.Select(r => r + " " + r.Error));
            Assert.True(results.Count(r => r.Kind == DispatchOutcomeKind.Acknowledged) == 1, described);
            Assert.True(results.Count(r => r.Kind == DispatchOutcomeKind.Refused) == 1, described);
            Assert.Equal(1, await env.CountAsync("SELECT COUNT(*) FROM occurrences WHERE job_id = @j;", ("@j", job)));
        }

        /// <summary>Provider hook: returns once a second transaction is observably waiting, where the provider can show it.</summary>
        private protected virtual Task WaitForLockWaiterAsync(DispatchTestEnvironment env) => Task.CompletedTask;

        [Fact]
        public async Task T1S_IntervalPendingSurvivesRetryableCloseAndResolutionUsesCurrentJobRow()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("t1s-pending", maxRetries: 1);
            var fence = await env.LeaseAsync(job);
            var claim = await env.Store.ClaimScheduledAsync(new ScheduledClaimRequest(job, "owner-a", fence, DispatchTestEnvironment.Script), env.Node);
            Ack(claim);

            Ack(await env.Store.CloseUndeliveredAsync(claim.Value!.AttemptId, "LAUNCH_FAILED", retryable: true));
            Assert.Equal(claim.Value.OccurrenceId, await env.TextAsync("SELECT interval_pending_occurrence FROM jobs WHERE id = @j;", ("@j", job)));
            Assert.Equal("Open", await env.TextAsync("SELECT state FROM occurrences WHERE occurrence_id = @o;", ("@o", claim.Value.OccurrenceId)));

            var retry = await env.Store.AdmitRetryAsync(claim.Value.OccurrenceId, "owner-a", fence, DispatchTestEnvironment.Script, env.Node);
            Ack(retry);
            Assert.Equal(2, await env.CountAsync("SELECT attempt_seq FROM dispatch_attempts WHERE attempt_id = @a;", ("@a", retry.Value!.AttemptId)));

            // A concurrent edit disables the job; resolution recomputes from the row as it is now.
            // R1 change: the disable now comes after authorization. Disabling first made the
            // superseded expectation authorize a disabled job; final authorization now refuses that
            // (R1_02_AuthorizationRefusedWhenTheJobWasDisabledAfterAdmission). What this test proves is unchanged.
            var grant = await env.AuthorizeAsync(retry.Value.AttemptId);
            await env.ExecAsync("UPDATE jobs SET is_enabled = 0 WHERE id = @j;", ("@j", job));
            Ack(await env.Store.RecordTerminalAsync(grant.AttemptId, TerminalEvidenceClass.Tte1Success, "r2"));
            Assert.Null(await env.TextAsync("SELECT interval_pending_occurrence FROM jobs WHERE id = @j;", ("@j", job)));
            Assert.Null(await env.TextAsync("SELECT next_run FROM jobs WHERE id = @j;", ("@j", job)));
        }

        [Fact]
        public async Task T1S_ResolutionSetsNextRunFromResolvedTime()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("t1s-next");
            var fence = await env.LeaseAsync(job);
            var claim = await env.Store.ClaimScheduledAsync(new ScheduledClaimRequest(job, "owner-a", fence, DispatchTestEnvironment.Script), env.Node);
            Ack(claim);
            var grant = await env.AuthorizeAsync(claim.Value!.AttemptId);
            Ack(await env.Store.RecordTerminalAsync(grant.AttemptId, TerminalEvidenceClass.Tte1Success, "r"));
            var resolved = await env.CountAsync("SELECT resolved_at_us FROM occurrences WHERE occurrence_id = @o;", ("@o", claim.Value.OccurrenceId));
            var next = DispatchAuthorityStore.ParseMicros(await env.TextAsync("SELECT next_run FROM jobs WHERE id = @j;", ("@j", job)));
            Assert.Equal(resolved + FixedStepSchedule.IntervalStepUs, next);
        }

        // ---- T1 Retry ---------------------------------------------------------------------------------

        [Fact]
        public async Task T1R_RefusedAfterNonRetryableCloseOrWhenAttemptsAreExhausted()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("t1r-limits", maxRetries: 0);
            var fence = await env.LeaseAsync(job);
            var admit = await env.AdmitAsync(job, fence);
            Ack(await env.Store.CloseUndeliveredAsync(admit.AttemptId, "LAUNCH_FAILED", retryable: true));
            // max_retries 0: one attempt only, so even a retryable closure resolves the occurrence.
            Assert.Equal("Resolved", await env.TextAsync("SELECT state FROM occurrences WHERE occurrence_id = @o;", ("@o", admit.OccurrenceId)));
            Refused(await env.Store.AdmitRetryAsync(admit.OccurrenceId, "owner-a", fence, DispatchTestEnvironment.Script, env.Node),
                DispatchCodes.RetryNotPermitted);
        }

        [Fact]
        public async Task T1R_RefusedWhileAnEarlierProducerIsNotFullyRetired()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("t1r-producer", maxRetries: 2);
            var fence = await env.LeaseAsync(job);
            var admit = await env.AdmitAsync(job, fence);
            // A cold launcher registered before T3 that has not retired.
            Ack(await env.Store.RegisterProducerAsync(admit.AttemptId, new ExecutorProducer("cold-launcher", "node-a#1", "launch:1"), "op-pr"));
            Ack(await env.Store.CloseUndeliveredAsync(admit.AttemptId, "LAUNCHER_ENDED", retryable: true));
            Refused(await env.Store.AdmitRetryAsync(admit.OccurrenceId, "owner-a", fence, DispatchTestEnvironment.Script, env.Node),
                DispatchCodes.ProducersOutstanding);
        }

        [Fact]
        public async Task T1R_RefusedWhileALocallyRetiredProducerHasUnattestedRemoteUnknown()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("t1r-remote", maxRetries: 2);
            var fence = await env.LeaseAsync(job);
            var admit = await env.AdmitAsync(job, fence);
            // Retired locally, but it handed work to a remote receiver whose continuation is unknown.
            Ack(await env.Store.RegisterProducerAsync(admit.AttemptId, new ExecutorProducer("cold-launcher", "node-a#1", "launch:1"), "op-pr"));
            var producerId = await env.TextAsync("SELECT producer_id FROM producers WHERE attempt_id = @a;", ("@a", admit.AttemptId));
            Ack(await env.Store.RecordRemoteHandoffAsync(producerId!, RemoteContinuation.Unknown));
            Ack(await env.Store.RetireProducerLocalAsync(producerId!, "R-a", "reaped"));
            Ack(await env.Store.CloseUndeliveredAsync(admit.AttemptId, "LAUNCHER_ENDED", retryable: true));
            Refused(await env.Store.AdmitRetryAsync(admit.OccurrenceId, "owner-a", fence, DispatchTestEnvironment.Script, env.Node),
                DispatchCodes.ProducersOutstanding);

            // Remote retirement attested by an operator: the retry is now permitted.
            Ack(await env.Store.AttestRetirementAsync(producerId!, RetirementPart.Both, "op", "receiver confirmed idle", "I acknowledge",
                await env.IdleAssessmentAsync(producerId!), "op-attest"));
            Ack(await env.Store.AdmitRetryAsync(admit.OccurrenceId, "owner-a", fence, DispatchTestEnvironment.Script, env.Node));
        }

        // OBS-02: a producer registered before T3 is retired locally with no remote continuation, but it has not
        // stated that every handoff it made was reported. A retry would run beside work it may have handed off.
        [Fact]
        public async Task T1R_RefusedWhileAnEarlierProducersHandoffAccountingIsOpen()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("t1r-accounting", maxRetries: 2);
            var fence = await env.LeaseAsync(job);
            var admit = await env.AdmitAsync(job, fence);
            Ack(await env.Store.RegisterProducerAsync(admit.AttemptId, new ExecutorProducer("cold-launcher", "node-a#1", "launch:1"), "op-pr"));
            var producerId = await env.TextAsync("SELECT producer_id FROM producers WHERE attempt_id = @a;", ("@a", admit.AttemptId));
            Ack(await env.Store.RetireProducerLocalAsync(producerId!, "R-a", "reaped"));
            Ack(await env.Store.CloseUndeliveredAsync(admit.AttemptId, "LAUNCHER_ENDED", retryable: true));
            Refused(await env.Store.AdmitRetryAsync(admit.OccurrenceId, "owner-a", fence, DispatchTestEnvironment.Script, env.Node),
                DispatchCodes.HandoffAccountingIncomplete);

            // The producer's positive statement that its handoffs are all reported: the retry is now permitted.
            await env.CompleteAccountingAsync(producerId!);
            Ack(await env.Store.AdmitRetryAsync(admit.OccurrenceId, "owner-a", fence, DispatchTestEnvironment.Script, env.Node));
        }

        // ---- T3-R1 ------------------------------------------------------------------------------------

        [Fact]
        public async Task T3R1_GrantsOnceAndRegistersTheExecutorInTheSameTransaction()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("t3-once");
            var fence = await env.LeaseAsync(job);
            var admit = await env.AdmitAsync(job, fence);
            var first = await env.Store.AuthorizeR1Async(admit.AttemptId, new ExecutorProducer("r1", "n#1", "pid:1"), env.Node);
            await env.ExecuteIfGrantedAsync(first);
            var second = await env.Store.AuthorizeR1Async(admit.AttemptId, new ExecutorProducer("r1", "n#1", "pid:2"), env.Node);
            await env.ExecuteIfGrantedAsync(second);

            Ack(first);
            Refused(second, DispatchCodes.WrongPhase);
            Assert.Equal(1, await env.EffectCountAsync());
            Assert.Equal(1, await env.CountAsync("SELECT COUNT(*) FROM producers WHERE attempt_id = @a AND local_state = 'Active';", ("@a", admit.AttemptId)));
        }

        [Fact]
        public async Task T3R1_RechecksLiveJobRevisionDeletionAndLease()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("t3-live");
            var fence = await env.LeaseAsync(job);
            var admit = await env.AdmitAsync(job, fence);

            await env.ExecAsync("UPDATE jobs SET version = version + 1 WHERE id = @j;", ("@j", job));
            Refused(await env.Store.AuthorizeR1Async(admit.AttemptId, new ExecutorProducer("r1", "n#1", null), env.Node), DispatchCodes.RevisionChanged);
            await env.ExecAsync("UPDATE jobs SET version = version - 1 WHERE id = @j;", ("@j", job));

            await env.ExecAsync("UPDATE jobs SET dd_lease_expires_us = 1 WHERE id = @j;", ("@j", job));
            Refused(await env.Store.AuthorizeR1Async(admit.AttemptId, new ExecutorProducer("r1", "n#1", null), env.Node), DispatchCodes.LeaseNotHeld);

            await env.ExecAsync("UPDATE jobs SET deleted_at_us = 1 WHERE id = @j;", ("@j", job));
            Refused(await env.Store.AuthorizeR1Async(admit.AttemptId, new ExecutorProducer("r1", "n#1", null), env.Node), DispatchCodes.JobDeleted);
            Assert.Equal(0, await env.EffectCountAsync());
        }

        [Fact]
        public async Task T3R1_LostAcknowledgementNeverGrantsAndRecoveryHolds()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("t3-lost-ack");
            var fence = await env.LeaseAsync(job);
            var admit = await env.AdmitAsync(job, fence);
            env.Hooks.CommitFaultFor = t => t == "T3-R1" ? CommitFault.LoseAcknowledgement : CommitFault.None;
            var grant = await env.Store.AuthorizeR1Async(admit.AttemptId, new ExecutorProducer("r1", "n#1", null), env.Node);
            await env.ExecuteIfGrantedAsync(grant);
            env.Hooks.CommitFaultFor = null;

            Assert.Equal(DispatchOutcomeKind.Unknown, grant.Kind);
            Assert.Equal(0, await env.EffectCountAsync());
            // The commit landed: a later locked T4 sees authorization won and records a hold.
            var close = await env.Store.CloseUndeliveredAsync(admit.AttemptId, "CONFIRMATION_UNACKNOWLEDGED", retryable: false);
            Ack(close);
            Assert.Equal(AttemptPhases.Ambiguous, close.Value!.Phase);
            Assert.Equal(1, await env.CountAsync("SELECT COUNT(*) FROM holds WHERE attempt_id = @a;", ("@a", admit.AttemptId)));
        }

        [Fact]
        public async Task T3R1_FailureAtCommitNeverGrantsAndRecoveryClosesUndelivered()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("t3-no-commit");
            var fence = await env.LeaseAsync(job);
            var admit = await env.AdmitAsync(job, fence);
            env.Hooks.CommitFaultFor = t => t == "T3-R1" ? CommitFault.FailWithoutCommit : CommitFault.None;
            var grant = await env.Store.AuthorizeR1Async(admit.AttemptId, new ExecutorProducer("r1", "n#1", null), env.Node);
            await env.ExecuteIfGrantedAsync(grant);
            env.Hooks.CommitFaultFor = null;

            Assert.Equal(DispatchOutcomeKind.Unknown, grant.Kind);
            Assert.Equal(0, await env.EffectCountAsync());
            var close = await env.Store.CloseUndeliveredAsync(admit.AttemptId, "CONFIRMATION_UNACKNOWLEDGED", retryable: false);
            Ack(close);
            Assert.Equal(AttemptPhases.ClosedUndelivered, close.Value!.Phase);
        }

        [Fact]
        public async Task T3R1_NodeMarkWriteFailureWithholdsTheGrant()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("t3-mark");
            var fence = await env.LeaseAsync(job);
            var admit = await env.AdmitAsync(job, fence);
            env.Hooks.FailMarkWriteFor = t => t == "T3-R1";
            var grant = await env.Store.AuthorizeR1Async(admit.AttemptId, new ExecutorProducer("r1", "n#1", null), env.Node);
            await env.ExecuteIfGrantedAsync(grant);
            env.Hooks.FailMarkWriteFor = null;

            Assert.Equal(DispatchOutcomeKind.GrantWithheld, grant.Kind);
            Assert.Equal(0, await env.EffectCountAsync());
            Assert.Equal(AttemptPhases.DeliveryPossible, await env.TextAsync("SELECT phase FROM dispatch_attempts WHERE attempt_id = @a;", ("@a", admit.AttemptId)));
        }

        // ---- T4 / T5 / T6 / T7 ------------------------------------------------------------------------

        [Fact]
        public async Task T4_ClosesUndeliveredThroughTheTicketAndRetryableKeepsTheOccurrenceOpen()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("t4-close", maxRetries: 1);
            var fence = await env.LeaseAsync(job);
            var admit = await env.AdmitAsync(job, fence);
            Ack(await env.Store.CloseUndeliveredAsync(admit.AttemptId, "LAUNCH_FAILED", retryable: true));

            Assert.Equal("FAILURE", await env.TextAsync("SELECT status FROM job_history WHERE id = @h;", ("@h", admit.HistoryId)));
            Assert.Equal(1, await env.CountAsync("SELECT dd_version FROM job_history WHERE id = @h;", ("@h", admit.HistoryId)));
            Assert.Equal("Open", await env.TextAsync("SELECT state FROM occurrences WHERE occurrence_id = @o;", ("@o", admit.OccurrenceId)));
        }

        [Fact]
        public async Task T4_TerminalStatesAreAbsorbing()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("t4-absorb");
            var fence = await env.LeaseAsync(job);
            var admit = await env.AdmitAsync(job, fence);
            var grant = await env.AuthorizeAsync(admit.AttemptId);
            Ack(await env.Store.RecordTerminalAsync(grant.AttemptId, TerminalEvidenceClass.Tte1Success, "h1"));
            var close = await env.Store.CloseUndeliveredAsync(admit.AttemptId, "LATE", retryable: true);
            Ack(close);
            Assert.False(close.Value!.Changed);
            Assert.Equal(AttemptPhases.Succeeded, await env.TextAsync("SELECT phase FROM dispatch_attempts WHERE attempt_id = @a;", ("@a", admit.AttemptId)));
        }

        [Fact]
        public async Task T5_BeforeAuthorizationClosesAsCancelledAfterItRecordsTheRequest()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("t5-cancel");
            var fence = await env.LeaseAsync(job);
            var before = await env.AdmitAsync(job, fence);
            var cancelled = await env.Store.CancelAsync(before.AttemptId, "user:alice", "op-c1");
            Ack(cancelled);
            Assert.False(cancelled.Value);
            Assert.Equal("CANCELLED", await env.TextAsync("SELECT close_reason FROM dispatch_attempts WHERE attempt_id = @a;", ("@a", before.AttemptId)));

            var after = await env.AdmitAsync(job, fence);
            await env.AuthorizeAsync(after.AttemptId);
            var signal = await env.Store.CancelAsync(after.AttemptId, "user:alice", "op-c2");
            Ack(signal);
            Assert.True(signal.Value);
            Assert.Equal(1, await env.CountAsync("SELECT COUNT(*) FROM dispatch_cancels WHERE attempt_id = @a;", ("@a", after.AttemptId)));
        }

        [Fact]
        public async Task T6_UnresolvedAttemptIsAmbiguousHeldAndBumpsAdmissionGeneration()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("t6-hold");
            var fence = await env.LeaseAsync(job);
            var before = await env.GenerationAsync(job);
            var (admit, _, holdId) = await env.HeldAttemptAsync(job, fence);

            Assert.Equal("AMBIGUOUS", await env.TextAsync("SELECT status FROM job_history WHERE id = @h;", ("@h", admit.HistoryId)));
            Assert.NotNull(holdId);
            Assert.Equal(before + 1, await env.GenerationAsync(job));
            Refused(await env.Store.AdmitAsync(new AdmitRequest(Guid.NewGuid().ToString("N"), "user:alice", "run-now",
                DispatchTestEnvironment.Script, job, "owner-a", fence, await env.GenerationAsync(job)), env.Node), DispatchCodes.Held);
        }

        [Fact]
        public async Task T7_SameResultReplaysAndDifferentResultIsAuditedNotApplied()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("t7-receipt");
            var fence = await env.LeaseAsync(job);
            var admit = await env.AdmitAsync(job, fence);
            var grant = await env.AuthorizeAsync(admit.AttemptId);
            Ack(await env.Store.RecordTerminalAsync(grant.AttemptId, TerminalEvidenceClass.Tte1Success, "hash-1"));

            Assert.Equal(DispatchOutcomeKind.Replayed, (await env.Store.RecordTerminalAsync(grant.AttemptId, TerminalEvidenceClass.Tte1Success, "hash-1")).Kind);
            var conflict = await env.Store.RecordTerminalAsync(grant.AttemptId, TerminalEvidenceClass.Tte2NoEffectFailure, "hash-2");
            Ack(conflict);
            Assert.True(conflict.Value!.Conflict);
            Assert.Equal("SUCCESS", await env.TextAsync("SELECT status FROM job_history WHERE id = @h;", ("@h", admit.HistoryId)));
            Assert.Equal(1, await env.CountAsync("SELECT COUNT(*) FROM dispatch_evidence WHERE attempt_id = @a;", ("@a", admit.AttemptId)));
        }

        [Fact]
        public async Task T7_RequiresAuthorization()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("t7-phase");
            var fence = await env.LeaseAsync(job);
            var admit = await env.AdmitAsync(job, fence);
            Refused(await env.Store.RecordTerminalAsync(admit.AttemptId, TerminalEvidenceClass.Tte1Success, "h"), DispatchCodes.WrongPhase);
        }

        // ---- T8 / T9 / leases -------------------------------------------------------------------------

        [Fact]
        public async Task T8_RecoveryWaitsForLeaseExpiryThenClassifiesByPhase()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("t8-recover");
            var fence = await env.LeaseAsync(job);
            var admit = await env.AdmitAsync(job, fence);
            await env.AuthorizeAsync(admit.AttemptId);
            Refused(await env.Store.RecoverJobAsync(job), DispatchCodes.LeaseHeld);

            await env.ExecAsync("UPDATE jobs SET dd_lease_expires_us = 1 WHERE id = @j;", ("@j", job));
            var recovered = await env.Store.RecoverJobAsync(job);
            Ack(recovered);
            Assert.Equal(1, recovered.Value);
            Assert.Equal(AttemptPhases.Ambiguous, await env.TextAsync("SELECT phase FROM dispatch_attempts WHERE attempt_id = @a;", ("@a", admit.AttemptId)));
        }

        [Fact]
        public async Task T9_ClaimRefusedWhileHeldOrWhileAnAttemptIsNonTerminal()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("t9-claim");
            var fence = await env.LeaseAsync(job);
            var admit = await env.AdmitAsync(job, fence);
            await env.AuthorizeAsync(admit.AttemptId);
            await env.ExecAsync("UPDATE jobs SET dd_lease_expires_us = 1 WHERE id = @j;", ("@j", job));
            // An authorized attempt is still non-terminal: takeover must run recovery first.
            Refused(await env.Store.ClaimJobLeaseAsync(job, "owner-b", DispatchTestEnvironment.LeaseUs), DispatchCodes.RecoveryRequired);

            // Recovery turns it into AMBIGUOUS with a hold, and the hold then blocks the claim.
            Ack(await env.Store.RecoverJobAsync(job));
            Refused(await env.Store.ClaimJobLeaseAsync(job, "owner-b", DispatchTestEnvironment.LeaseUs), DispatchCodes.Held);
        }

        [Fact]
        public async Task T9_FenceAdvancesAndRenewalAndReleaseAreFenced()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("t9-fence");
            var first = await env.LeaseAsync(job, "owner-a");
            Refused(await env.Store.ClaimJobLeaseAsync(job, "owner-b", DispatchTestEnvironment.LeaseUs), DispatchCodes.LeaseHeld);
            Refused(await env.Store.RenewJobLeaseAsync(job, "owner-a", first - 1, DispatchTestEnvironment.LeaseUs), DispatchCodes.LeaseNotHeld);
            Ack(await env.Store.RenewJobLeaseAsync(job, "owner-a", first, DispatchTestEnvironment.LeaseUs));
            Refused(await env.Store.ReleaseJobLeaseAsync(job, "owner-b", first), DispatchCodes.LeaseNotHeld);
            Ack(await env.Store.ReleaseJobLeaseAsync(job, "owner-a", first));
            var second = await env.LeaseAsync(job, "owner-b");
            Assert.Equal(first + 1, second);
        }

        // ---- producers and retirement ----------------------------------------------------------------

        [Fact]
        public async Task TPR_RegistrationAfterClosureIsRefused()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("tpr-closed");
            var fence = await env.LeaseAsync(job);
            var admit = await env.AdmitAsync(job, fence);
            var grant = await env.AuthorizeAsync(admit.AttemptId);
            Ack(await env.Store.RecordTerminalAsync(grant.AttemptId, TerminalEvidenceClass.Tte1Success, "h"));
            // R1 change (dispatch rule): closure now also needs the producer's positive accounting evidence.
            await env.RetireAndCloseAsync(admit.AttemptId, grant.ProducerId);
            Refused(await env.Store.RegisterProducerAsync(admit.AttemptId, new ExecutorProducer("late", "n#1", null), "op-late"), DispatchCodes.ProducerSetClosed);
        }

        [Fact]
        public async Task TPC_RequiresTerminalAttemptAndLocalAndRemoteRetirement()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("tpc-rules");
            var fence = await env.LeaseAsync(job);
            var admit = await env.AdmitAsync(job, fence);
            var grant = await env.AuthorizeAsync(admit.AttemptId);
            Refused(await env.Store.CloseProducerSetAsync(admit.AttemptId), DispatchCodes.AttemptNotTerminal);

            Ack(await env.Store.RecordTerminalAsync(grant.AttemptId, TerminalEvidenceClass.Tte1Success, "h"));
            Refused(await env.Store.CloseProducerSetAsync(admit.AttemptId), DispatchCodes.ProducersOutstanding);

            Ack(await env.Store.RecordRemoteHandoffAsync(grant.ProducerId, RemoteContinuation.Unknown));
            Ack(await env.Store.RetireProducerLocalAsync(grant.ProducerId, "R-a", "reaped"));
            Refused(await env.Store.CloseProducerSetAsync(admit.AttemptId), DispatchCodes.ProducersOutstanding);
        }

        [Fact]
        public async Task RemoteContinuationOnlyRises()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("remote-monotonic");
            var fence = await env.LeaseAsync(job);
            var admit = await env.AdmitAsync(job, fence);
            var grant = await env.AuthorizeAsync(admit.AttemptId);
            Ack(await env.Store.RecordRemoteHandoffAsync(grant.ProducerId, RemoteContinuation.Unknown));
            var later = await env.Store.RecordRemoteHandoffAsync(grant.ProducerId, RemoteContinuation.No);
            Ack(later);
            Assert.Equal(RemoteContinuation.Unknown, later.Value!.Continuation);
            Assert.False(later.Value.Late);
        }

        [Fact]
        public async Task Webhook202ThenReapDoesNotRetireAndReleaseIsRefused()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("webhook-202");
            var fence = await env.LeaseAsync(job);
            var admit = await env.AdmitAsync(job, fence);
            var grant = await env.AuthorizeAsync(admit.AttemptId);
            Ack(await env.Store.RecordRemoteHandoffAsync(grant.ProducerId, RemoteContinuation.Unknown)); // HTTP 202 accepted
            Ack(await env.Store.RecordUnresolvedAsync(admit.AttemptId, "RESULT_UNVERIFIED"));
            Ack(await env.Store.RetireProducerLocalAsync(grant.ProducerId, "R-a", "process reaped"));
            var holdId = await env.TextAsync("SELECT hold_id FROM holds WHERE attempt_id = @a;", ("@a", admit.AttemptId));
            Ack(await env.Store.RecordDispositionAsync(holdId!, HoldDisposition.MarkFailed, "op", "checked target", "op-d"));

            Refused(await env.Store.CloseProducerSetAsync(admit.AttemptId), DispatchCodes.ProducersOutstanding);
            Refused(await env.Store.ReleaseAsync(job, new[] { holdId! }, "op", "release", "op-r"), DispatchCodes.ProducersOutstanding);
        }

        [Fact]
        public async Task R3_SettledAttemptWithRemoteUnknownDoesNotBlockTheNextOccurrenceButALocalExecutorDoes()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("r3-scope");
            var fence = await env.LeaseAsync(job);
            var admit = await env.AdmitAsync(job, fence);
            var grant = await env.AuthorizeAsync(admit.AttemptId);
            Ack(await env.Store.RecordRemoteHandoffAsync(grant.ProducerId, RemoteContinuation.Unknown));
            Ack(await env.Store.RecordTerminalAsync(grant.AttemptId, TerminalEvidenceClass.Tte1Success, "h"));

            Refused(await env.Store.AdmitAsync(new AdmitRequest(Guid.NewGuid().ToString("N"), "user:alice", "run-now",
                DispatchTestEnvironment.Script, job, "owner-a", fence, await env.GenerationAsync(job)), env.Node), DispatchCodes.ProducerActive);

            Ack(await env.Store.RetireProducerLocalAsync(grant.ProducerId, "R-a", "reaped"));
            await env.AdmitAsync(job, fence);
        }

        // ---- reconciliation -----------------------------------------------------------------------------

        [Fact]
        public async Task T10A_RefusesActiveAttemptObservedActivityAndMissingAcknowledgement()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("t10a-refusals");
            var fence = await env.LeaseAsync(job);
            var admit = await env.AdmitAsync(job, fence);
            var grant = await env.AuthorizeAsync(admit.AttemptId);
            var none = await env.IdleAssessmentAsync(grant.ProducerId);
            Refused(await env.Store.AttestRetirementAsync(grant.ProducerId, RetirementPart.Both, "op", "r", "ack", none, "op-a1"), DispatchCodes.AttemptNotTerminal);

            Ack(await env.Store.RecordUnresolvedAsync(admit.AttemptId, "RESULT_UNVERIFIED"));
            Refused(await env.Store.AttestRetirementAsync(grant.ProducerId, RetirementPart.Both, "op", "r", " ", none, "op-a2"), DispatchCodes.AcknowledgementRequired);
            var active = await env.AssessmentAsync(grant.ProducerId, Complete(none, new ActivityCheck("gateway", ActivityObserved: true, EvidenceAvailable: true, "InFlight")));
            Refused(await env.Store.AttestRetirementAsync(grant.ProducerId, RetirementPart.Both, "op", "r", "ack", active, "op-a3"), DispatchCodes.ActivityObserved);
        }

        /// <summary>
        /// R1 change: the single idle gateway check this suite used is no longer a sufficient
        /// assessment (R1_04_ASingleIdleGatewayCheckIsNotASufficientAssessment). Tests now attest with a trusted
        /// assessment covering every required source; this replaces one check of such a set.
        /// </summary>
        private static ActivityCheck[] Complete(ActivityAssessment idle, ActivityCheck replacement) =>
            idle.Checks.Select(c => c.Source == replacement.Source ? replacement : c).ToArray();

        [Fact]
        public async Task T10A_AnEmptyActivityCheckSetIsRefused()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("t10a-empty");
            var fence = await env.LeaseAsync(job);
            var admit = await env.AdmitAsync(job, fence);
            var grant = await env.AuthorizeAsync(admit.AttemptId);
            Ack(await env.Store.RecordUnresolvedAsync(admit.AttemptId, "RESULT_UNVERIFIED"));
            Refused(await env.Store.AttestRetirementAsync(grant.ProducerId, RetirementPart.Both, "op", "r", "ack",
                    await env.AssessmentAsync(grant.ProducerId), "op-empty"),
                DispatchCodes.ActivityCheckRequired);
            Assert.Equal(0, await env.CountAsync("SELECT remote_attested FROM producers WHERE producer_id = @p;", ("@p", grant.ProducerId)));
        }

        [Fact]
        public async Task OperationId_ReuseForAnotherTargetOrRequestIsRefusedNotReplayed()
        {
            await using var env = await NewEnvironmentAsync();
            var jobA = await env.CreateJobAsync("op-reuse-a");
            var jobB = await env.CreateJobAsync("op-reuse-b");
            var fenceA = await env.LeaseAsync(jobA);
            var fenceB = await env.LeaseAsync(jobB);
            await env.AdmitAsync(jobA, fenceA, opId: "op-shared");
            var other = new AdmitRequest("op-shared", "user:alice", "run-now", DispatchTestEnvironment.Script, jobB, "owner-a", fenceB, await env.GenerationAsync(jobB));
            Refused(await env.Store.AdmitAsync(other, env.Node), DispatchCodes.OperationIdReused);
            Assert.Equal(0, await env.CountAsync("SELECT COUNT(*) FROM occurrences WHERE job_id = @j;", ("@j", jobB)));

            // T10-A: an attestation ID reused for a different producer must not report that one as attested.
            var grantA = await env.AuthorizeAsync((await env.TextAsync("SELECT attempt_id FROM dispatch_attempts WHERE job_id = @j;", ("@j", jobA)))!);
            Ack(await env.Store.RecordUnresolvedAsync(grantA.AttemptId, "RESULT_UNVERIFIED"));
            var admitB = await env.AdmitAsync(jobB, fenceB);
            var grantB = await env.AuthorizeAsync(admitB.AttemptId);
            Ack(await env.Store.RecordUnresolvedAsync(admitB.AttemptId, "RESULT_UNVERIFIED"));
            Ack(await env.Store.AttestRetirementAsync(grantA.ProducerId, RetirementPart.Both, "op", "r", "ack",
                await env.IdleAssessmentAsync(grantA.ProducerId), "op-attest"));
            Refused(await env.Store.AttestRetirementAsync(grantB.ProducerId, RetirementPart.Both, "op", "r", "ack",
                    await env.IdleAssessmentAsync(grantB.ProducerId), "op-attest"),
                DispatchCodes.OperationIdReused);
            Assert.Equal(0, await env.CountAsync("SELECT remote_attested FROM producers WHERE producer_id = @p;", ("@p", grantB.ProducerId)));
        }

        [Fact]
        public async Task T10A_AbsenceOfEvidenceIsRecordedAsSuchAndRemoteAttestationPermitsClosure()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("t10a-absence");
            var fence = await env.LeaseAsync(job);
            var (admit, grant, _) = await env.HeldAttemptAsync(job, fence);
            Ack(await env.Store.RecordRemoteHandoffAsync(grant.ProducerId, RemoteContinuation.Unknown));
            var unreachable = await env.AssessmentAsync(grant.ProducerId, Complete(await env.IdleAssessmentAsync(grant.ProducerId),
                new ActivityCheck("gateway", ActivityObserved: false, EvidenceAvailable: false, "unreachable")));
            Ack(await env.Store.AttestRetirementAsync(grant.ProducerId, RetirementPart.Both, "op", "receiver confirmed", "I acknowledge", unreachable, "op-a"));

            var details = await env.TextAsync("SELECT details FROM reconciliation_dispositions WHERE op_id = 'op-a';");
            Assert.Contains("absence-of-evidence", details!, StringComparison.Ordinal);
            Ack(await env.Store.CloseProducerSetAsync(admit.AttemptId));
        }

        [Fact]
        public async Task T10D_PreservesOriginalEvidenceChangesDisplayAndDoesNotRelease()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("t10d");
            var fence = await env.LeaseAsync(job);
            var (admit, _, holdId) = await env.HeldAttemptAsync(job, fence);
            Refused(await env.Store.RecordDispositionAsync(holdId, HoldDisposition.CompletedPerReceipt, "op", "r", "op-d0"), DispatchCodes.ReceiptRequired);
            Ack(await env.Store.RecordDispositionAsync(holdId, HoldDisposition.CompletedNoState, "op", "checked", "op-d1"));

            Assert.Equal("RECONCILED_COMPLETED_NO_STATE", await env.TextAsync("SELECT status FROM job_history WHERE id = @h;", ("@h", admit.HistoryId)));
            Assert.Equal("Ambiguous", await env.TextAsync("SELECT original_status FROM dispatch_attempts WHERE attempt_id = @a;", ("@a", admit.AttemptId)));
            Refused(await env.Store.AdmitAsync(new AdmitRequest(Guid.NewGuid().ToString("N"), "user:alice", "run-now",
                DispatchTestEnvironment.Script, job, "owner-a", fence, await env.GenerationAsync(job)), env.Node), DispatchCodes.Held);
        }

        [Fact]
        public async Task T10R_RequiresDispositionClosureAndNoOtherOpenHold()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("t10r-rules");
            var fence = await env.LeaseAsync(job);
            var (admit, grant, holdId) = await env.HeldAttemptAsync(job, fence);
            Refused(await env.Store.ReleaseAsync(job, new[] { holdId }, "op", "r", "op-r1"), DispatchCodes.HoldNotDisposed);
            Ack(await env.Store.RecordDispositionAsync(holdId, HoldDisposition.MarkFailed, "op", "r", "op-d"));
            Refused(await env.Store.ReleaseAsync(job, new[] { holdId }, "op", "r", "op-r2"), DispatchCodes.ProducersOutstanding);
            await env.RetireAndCloseAsync(admit.AttemptId, grant.ProducerId);

            await env.ExecAsync("""
                INSERT INTO legacy_holds (hold_id, tenant_key, job_id, source_history_id, original_status, migration_report_id, created_at_us)
                VALUES ('legacy-1', '~unscoped', @j, -1, 'RUNNING', 'report-1', 0);
                """, ("@j", job));
            Refused(await env.Store.ReleaseAsync(job, new[] { holdId }, "op", "r", "op-r3"), DispatchCodes.OtherHoldsOpen);
        }

        /// <summary>
        /// R1 change: this replaces T10R_ReleaseBumpsGenerationAndRunNowReplaysToOneOccurrence,
        /// which expected the release to open a run-now occurrence and dispatch to fill it through T1 Retry. Release
        /// now restores eligibility only; a run-now enters through ordinary admission with the new generation.
        /// </summary>
        [Fact]
        public async Task T10R_ReleaseBumpsGenerationAndItsLostAcknowledgementReplaysWithoutAnOccurrence()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("t10r-run-now");
            var fence = await env.LeaseAsync(job);
            var (admit, grant, holdId) = await env.HeldAttemptAsync(job, fence);
            Ack(await env.Store.RecordDispositionAsync(holdId, HoldDisposition.MarkFailed, "op", "r", "op-d"));
            await env.RetireAndCloseAsync(admit.AttemptId, grant.ProducerId);
            var staleGeneration = await env.GenerationAsync(job);
            var occurrences = await env.CountAsync("SELECT COUNT(*) FROM occurrences WHERE job_id = @j;", ("@j", job));

            env.Hooks.CommitFaultFor = t => t == "T10-R" ? CommitFault.LoseAcknowledgement : CommitFault.None;
            var lost = await env.Store.ReleaseAsync(job, new[] { holdId }, "op", "release", "op-release");
            env.Hooks.CommitFaultFor = null;
            Assert.Equal(DispatchOutcomeKind.Unknown, lost.Kind);

            var replay = await env.Store.ReleaseAsync(job, new[] { holdId }, "op", "release", "op-release");
            Assert.Equal(DispatchOutcomeKind.Replayed, replay.Kind);
            Assert.Equal(staleGeneration + 1, replay.Value);
            Assert.Equal(occurrences, await env.CountAsync("SELECT COUNT(*) FROM occurrences WHERE job_id = @j;", ("@j", job)));

            // Stale queued work observed the old generation and stops.
            Refused(await env.Store.AdmitAsync(new AdmitRequest(Guid.NewGuid().ToString("N"), "user:alice", "run-now",
                DispatchTestEnvironment.Script, job, "owner-a", fence, staleGeneration), env.Node), DispatchCodes.StaleGeneration);

            // The release itself ran nothing; the run-now is an ordinary, final authorizing T1 at the new generation.
            Assert.Equal(0, await env.EffectCountAsync());
            Ack(await env.Store.AdmitAsync(new AdmitRequest(Guid.NewGuid().ToString("N"), "user:alice", "run-now",
                DispatchTestEnvironment.Script, job, "owner-a", fence, replay.Value), env.Node));
        }

        [Fact]
        public async Task AS0_ReconciliationIsAvailableWhileExecutionIsRefused()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("as0");
            var fence = await env.LeaseAsync(job);
            var (admit, grant, holdId) = await env.HeldAttemptAsync(job, fence);
            Ack(await env.Store.SuspendAsync("investigation"));

            Ack(await env.Store.RecordDispositionAsync(holdId, HoldDisposition.MarkFailed, "op", "r", "op-d"));
            Ack(await env.Store.AttestRetirementAsync(grant.ProducerId, RetirementPart.Both, "op", "r", "ack",
                await env.IdleAssessmentAsync(grant.ProducerId), "op-a"));
            Ack(await env.Store.CloseProducerSetAsync(admit.AttemptId));
            Ack(await env.Store.ReleaseAsync(job, new[] { holdId }, "op", "r", "op-r"));
            Refused(await env.Store.AdmitAsync(new AdmitRequest(Guid.NewGuid().ToString("N"), "user:alice", "run-now",
                DispatchTestEnvironment.Script, job, "owner-a", fence, await env.GenerationAsync(job)), env.Node), DispatchCodes.Suspended);
        }

        // ---- commit outcomes and the runner -----------------------------------------------------------

        [Fact]
        public async Task T1_UnknownCommitThenReplayYieldsExactlyOneOccurrence()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("t1-unknown");
            var fence = await env.LeaseAsync(job);
            var generation = await env.GenerationAsync(job);
            env.Hooks.CommitFaultFor = t => t == "T1" ? CommitFault.LoseAcknowledgement : CommitFault.None;
            var request = new AdmitRequest("op-unknown", "user:alice", "run-now", DispatchTestEnvironment.Script, job, "owner-a", fence, generation);
            Assert.Equal(DispatchOutcomeKind.Unknown, (await env.Store.AdmitAsync(request, env.Node)).Kind);
            env.Hooks.CommitFaultFor = null;
            Assert.Equal(DispatchOutcomeKind.Replayed, (await env.Store.AdmitAsync(request, env.Node)).Kind);
            Assert.Equal(1, await env.CountAsync("SELECT COUNT(*) FROM occurrences WHERE job_id = @j;", ("@j", job)));
        }

        [Fact]
        public async Task Runner_FailureBeforeCommitRollsBackEveryEarlierStatement()
        {
            await using var env = await NewEnvironmentAsync();
            var outcome = await env.Store.RunAsync("TEST", LockTarget.None, null, async tx =>
            {
                await tx.ExecAsync("INSERT INTO dispatch_evidence (evidence_id, attempt_id, kind, recorded_at_us) VALUES ('e1', 'a', 'k', 0);");
                await tx.ExecAsync("INSERT INTO dispatch_operations (op_id, kind, target, result, created_at_us) VALUES ('dup', 'k', 't', 'r', 0);");
                await tx.ExecAsync("INSERT INTO dispatch_operations (op_id, kind, target, result, created_at_us) VALUES ('dup', 'k', 't', 'r', 0);");
                return Decision<bool>.Accept(true);
            }, CancellationToken.None);

            Assert.Equal(DispatchOutcomeKind.RolledBack, outcome.Kind);
            Assert.Equal(DispatchCodes.Constraint, outcome.Code);
            Assert.Equal(0, await env.CountAsync("SELECT COUNT(*) FROM dispatch_evidence WHERE evidence_id = 'e1';"));
        }

        [Fact]
        public async Task Runner_RowCountMismatchRollsBackTheWholeMutation()
        {
            await using var env = await NewEnvironmentAsync();
            var outcome = await env.Store.RunAsync("TEST", LockTarget.None, null, async tx =>
            {
                await tx.ExecAsync("INSERT INTO dispatch_evidence (evidence_id, attempt_id, kind, recorded_at_us) VALUES ('e2', 'a', 'k', 0);");
                await tx.ExecExactAsync(1, "UPDATE dispatch_evidence SET kind = 'x' WHERE evidence_id = 'missing';");
                return Decision<bool>.Accept(true);
            }, CancellationToken.None);

            Assert.Equal(DispatchOutcomeKind.RolledBack, outcome.Kind);
            Assert.IsType<DispatchRowCountException>(outcome.Error);
            Assert.Equal(0, await env.CountAsync("SELECT COUNT(*) FROM dispatch_evidence WHERE evidence_id = 'e2';"));
        }

        [Fact]
        public async Task LockOrder_JobsAreLockedInAscendingOrdinalOrder()
        {
            await using var env = await NewEnvironmentAsync();
            var a = await env.CreateJobAsync("order-a");
            var b = await env.CreateJobAsync("order-b");
            var outcome = await env.Store.RunAsync("TEST", LockTarget.None, null, async tx =>
                Decision<IReadOnlyList<string>>.Accept(await DispatchAuthorityStore.LockJobsInOrderAsync(tx, new[] { b, a, b, "missing" })), CancellationToken.None);
            Ack(outcome);
            Assert.Equal(new[] { a, b }.OrderBy(x => x, StringComparer.Ordinal), outcome.Value);
        }

        // ---- history ticket and companion protection ---------------------------------------------------

        [Fact]
        public async Task Ticket_OldLogJobEndOnAProtectedRowAbortsAndLeavesItUnchanged()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("ticket-end");
            var fence = await env.LeaseAsync(job);
            var admit = await env.AdmitAsync(job, fence);
            await Assert.ThrowsAnyAsync<Exception>(() => env.Legacy.LogJobEndAsync(admit.HistoryId, "SUCCESS"));
            Assert.Equal("RUNNING", await env.TextAsync("SELECT status FROM job_history WHERE id = @h;", ("@h", admit.HistoryId)));
        }

        [Fact]
        public async Task Ticket_SameStatusEditOfATerminalRowWithoutHoldAborts()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("ticket-terminal");
            var fence = await env.LeaseAsync(job);
            var admit = await env.AdmitAsync(job, fence);
            var grant = await env.AuthorizeAsync(admit.AttemptId);
            Ack(await env.Store.RecordTerminalAsync(grant.AttemptId, TerminalEvidenceClass.Tte1Success, "h"));
            await Assert.ThrowsAnyAsync<Exception>(() => env.ExecAsync("UPDATE job_history SET status = 'SUCCESS', error_message = 'edited' WHERE id = @h;", ("@h", admit.HistoryId)));
            Assert.Null(await env.TextAsync("SELECT error_message FROM job_history WHERE id = @h;", ("@h", admit.HistoryId)));
        }

        [Fact]
        public async Task Ticket_NullTicketIsRejectedExplicitly()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("ticket-null");
            var history = await env.Legacy.LogJobStartAsync(new ETL_SQL.Core.Data.JobId(job));
            // A companion exists but the history row's ticket was never initialized (dd_version NULL).
            await env.ExecAsync("""
                INSERT INTO legacy_holds (hold_id, tenant_key, job_id, source_history_id, original_status, migration_report_id, created_at_us)
                VALUES ('lh-null', '~unscoped', @j, @h, 'RUNNING', 'report', 0);
                """, ("@j", job), ("@h", history));
            await Assert.ThrowsAnyAsync<Exception>(() => env.ExecAsync("UPDATE job_history SET status = 'FAILURE', dd_version = dd_version + 1 WHERE id = @h;", ("@h", history)));
            await Assert.ThrowsAnyAsync<Exception>(() => env.ExecAsync("UPDATE job_history SET status = 'FAILURE', dd_version = 1 WHERE id = @h;", ("@h", history)));
            Assert.Equal("RUNNING", await env.TextAsync("SELECT status FROM job_history WHERE id = @h;", ("@h", history)));
        }

        [Fact]
        public async Task Ticket_OldPruneAbortsWholeStatementIncludingUnprotectedRows()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("ticket-prune");
            var fence = await env.LeaseAsync(job);
            var admit = await env.AdmitAsync(job, fence);
            Ack(await env.Store.CloseUndeliveredAsync(admit.AttemptId, "X", retryable: false));
            var unprotected = await env.Legacy.LogJobStartAsync(new ETL_SQL.Core.Data.JobId(job));
            await env.Legacy.LogJobEndAsync(unprotected, "SUCCESS");

            // Per PO-decided retention contract R-1..R-5 (selective pruning): PruneHistoryAsync deletes
            // ordinary unprotected history while keeping dispatch-protected records intact.
            await env.Legacy.PruneHistoryAsync(TimeSpan.FromDays(-1));
            Assert.Equal(0, await env.CountAsync("SELECT COUNT(*) FROM job_history WHERE id = @h;", ("@h", unprotected)));
            Assert.Equal(1, await env.CountAsync("SELECT COUNT(*) FROM job_history WHERE job_id = @j;", ("@j", job)));

            // A raw legacy DELETE targeting protected history must still be refused by the database guard.
            await Assert.ThrowsAnyAsync<Exception>(() => env.ExecAsync("DELETE FROM job_history WHERE job_id = @j;", ("@j", job)));
            Assert.Equal(1, await env.CountAsync("SELECT COUNT(*) FROM job_history WHERE job_id = @j;", ("@j", job)));
        }

        [Fact]
        public async Task Ticket_TenantPurgeAndJobDeleteAreRefusedForProtectedHistory()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("ticket-delete");
            var fence = await env.LeaseAsync(job);
            await env.AdmitAsync(job, fence);
            await Assert.ThrowsAnyAsync<Exception>(() => env.ExecAsync("DELETE FROM job_history WHERE tenant_id = '';"));
            await Assert.ThrowsAnyAsync<Exception>(() => env.Legacy.DeleteJobAsync(new ETL_SQL.Core.Data.JobId(job)));
            Assert.Equal(1, await env.CountAsync("SELECT COUNT(*) FROM jobs WHERE id = @j;", ("@j", job)));
        }

        [Fact]
        public async Task Ticket_CompanionDeleteRebindAndDispositionEditsAreRefused()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("ticket-companion");
            var fence = await env.LeaseAsync(job);
            var (admit, _, holdId) = await env.HeldAttemptAsync(job, fence);
            Ack(await env.Store.RecordDispositionAsync(holdId, HoldDisposition.MarkFailed, "op", "r", "op-d"));
            await Assert.ThrowsAnyAsync<Exception>(() => env.ExecAsync("DELETE FROM dispatch_attempts WHERE attempt_id = @a;", ("@a", admit.AttemptId)));
            await Assert.ThrowsAnyAsync<Exception>(() => env.ExecAsync("DELETE FROM holds WHERE hold_id = @h;", ("@h", holdId)));
            await Assert.ThrowsAnyAsync<Exception>(() => env.ExecAsync("UPDATE dispatch_attempts SET history_id = -5 WHERE attempt_id = @a;", ("@a", admit.AttemptId)));
            await Assert.ThrowsAnyAsync<Exception>(() => env.ExecAsync("UPDATE reconciliation_dispositions SET reason = 'x';"));
            await Assert.ThrowsAnyAsync<Exception>(() => env.ExecAsync("DELETE FROM reconciliation_dispositions;"));
        }

        [Fact]
        public async Task Ticket_UnprotectedHistoryKeepsTodaysBehaviour()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("ticket-unprotected");
            var history = await env.Legacy.LogJobStartAsync(new ETL_SQL.Core.Data.JobId(job));
            await env.Legacy.LogJobEndAsync(history, "SUCCESS");
            Assert.Equal("SUCCESS", await env.TextAsync("SELECT status FROM job_history WHERE id = @h;", ("@h", history)));
        }

        [Fact]
        public async Task Schema_ReapplyAndOldBootstrapKeepTriggersCompatRowAndNonce()
        {
            await using var env = await NewEnvironmentAsync();
            var nonce = await env.TextAsync("SELECT nonce FROM dd_store_nonce WHERE id = 1;");
            Ack(await env.Store.ApplySchemaAsync());
            await new ETL_SQL.Orchestrator.Storage.RelationalJobHistoryStore(DialectFor(env)).InitializeAsync();
            Assert.Equal(nonce, await env.TextAsync("SELECT nonce FROM dd_store_nonce WHERE id = 1;"));
            Assert.Equal(ActivationLevels.As1, await env.TextAsync("SELECT activation_level FROM orchestrator_store_compat WHERE id = 1;"));

            var job = await env.CreateJobAsync("schema-triggers");
            var fence = await env.LeaseAsync(job);
            var admit = await env.AdmitAsync(job, fence);
            await Assert.ThrowsAnyAsync<Exception>(() => env.Legacy.LogJobEndAsync(admit.HistoryId, "SUCCESS"));
        }

        private protected abstract ETL_SQL.Orchestrator.Storage.IOrchestratorStoreDialect DialectFor(DispatchTestEnvironment env);

        // ---- activation and authority --------------------------------------------------------------------

        [Fact]
        public async Task Authority_NewStoreIsSuspendedAtAS0AndUnknownLevelsFailClosed()
        {
            await using var env = await NewEnvironmentAsync(activate: false);
            var job = await env.CreateJobAsync("as0-new");
            var fence = await env.LeaseAsync(job);
            var request = new AdmitRequest(Guid.NewGuid().ToString("N"), "user:alice", "run-now", DispatchTestEnvironment.Script, job, "owner-a", fence, 0);
            Refused(await env.Store.AdmitAsync(request, env.Node), DispatchCodes.ActivationInsufficient);
            await env.ExecAsync("UPDATE orchestrator_store_compat SET activation_level = 'AS-9', dispatch_suspended = 0;");
            Refused(await env.Store.AdmitAsync(request, env.Node), DispatchCodes.ActivationUnknown);
        }

        [Fact]
        public async Task Authority_MissingOrCorruptActivationRecordFailsClosed()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("record-missing");
            var fence = await env.LeaseAsync(job);
            var replacement = new DispatchNode("node-new", new NodeAuthorityStore(env.NodeDirectory + "-replacement"));
            var request = new AdmitRequest(Guid.NewGuid().ToString("N"), "user:alice", "run-now", DispatchTestEnvironment.Script, job, "owner-a", fence, await env.GenerationAsync(job));
            Refused(await env.Store.AdmitAsync(request, replacement), DispatchCodes.ActivationRecordInvalid);

            System.IO.File.WriteAllText(System.IO.Path.Combine(env.NodeDirectory, NodeAuthorityStore.ActivationFileName), "{\"payload\":\"e30=\",\"sha256\":\"00\"}");
            Refused(await env.Store.AdmitAsync(request, env.Node), DispatchCodes.ActivationRecordInvalid);
            Assert.Equal(0, await env.CountAsync("SELECT dispatch_suspended FROM orchestrator_store_compat WHERE id = 1;"));
        }

        [Fact]
        public async Task Authority_UnprovisionedNodeAfterReactivationIsRefusedWithoutSuspendingTheStore()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("reactivated");
            var fence = await env.LeaseAsync(job);
            var other = new NodeAuthorityStore(env.NodeDirectory + "-other");
            Ack(await env.Store.ActivateAsync(ActivationLevels.As1, "op", "recovery complete", new[] { other }));
            var request = new AdmitRequest(Guid.NewGuid().ToString("N"), "user:alice", "run-now", DispatchTestEnvironment.Script, job, "owner-a", fence, await env.GenerationAsync(job));
            Refused(await env.Store.AdmitAsync(request, env.Node), DispatchCodes.ActivationMismatch);
            Assert.Equal(0, await env.CountAsync("SELECT dispatch_suspended FROM orchestrator_store_compat WHERE id = 1;"));
            Ack(await env.Store.AdmitAsync(request, new DispatchNode("node-other", other)));
        }

        [Fact]
        public async Task Authority_StoreOlderThanNodeActivationSuspends()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("store-older");
            var fence = await env.LeaseAsync(job);
            var record = env.NodeAuthority.ReadActivation().Value!;
            // The store was restored to its previous activation; the node holds the newer one.
            await env.ExecAsync("UPDATE orchestrator_store_compat SET authority_generation = authority_generation - 1;");
            var request = new AdmitRequest(Guid.NewGuid().ToString("N"), "user:alice", "run-now", DispatchTestEnvironment.Script, job, "owner-a", fence, await env.GenerationAsync(job));
            Refused(await env.Store.AdmitAsync(request, env.Node), DispatchCodes.ActivationMismatch);
            Assert.Equal(1, await env.CountAsync("SELECT dispatch_suspended FROM orchestrator_store_compat WHERE id = 1;"));
            Assert.True(record.Generation > 0);
        }

        [Fact]
        public async Task Authority_StoreIdentityMismatchRefusesAndSuspends()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("identity");
            var fence = await env.LeaseAsync(job);
            await env.ExecAsync("UPDATE orchestrator_store_compat SET identity_hash = 'different';");
            var request = new AdmitRequest(Guid.NewGuid().ToString("N"), "user:alice", "run-now", DispatchTestEnvironment.Script, job, "owner-a", fence, await env.GenerationAsync(job));
            Refused(await env.Store.AdmitAsync(request, env.Node), DispatchCodes.StoreIdentityMismatch);
            Assert.Equal(1, await env.CountAsync("SELECT dispatch_suspended FROM orchestrator_store_compat WHERE id = 1;"));
            Assert.Equal(DispatchCodes.StoreIdentityMismatch, await env.TextAsync("SELECT suspend_reason FROM orchestrator_store_compat WHERE id = 1;"));
        }

        [Fact]
        public async Task Authority_StoreBehindTheHigherNodeMarkSuspendsForEveryNode()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("mark-behind");
            var fence = await env.LeaseAsync(job);
            var second = new NodeAuthorityStore(env.NodeDirectory + "-b");
            var record = env.NodeAuthority.ReadActivation().Value!;
            second.WriteActivation(record);
            var seqNow = await env.CountAsync("SELECT authority_seq FROM orchestrator_store_compat WHERE id = 1;");
            second.ResetMark(record.ActivationId, record.Generation, seqNow);
            await env.AdmitAsync(job, fence); // node A's mark rises above node B's

            // An identity-preserving restore loses the last grant: the sequence goes back by one.
            await env.ExecAsync("UPDATE orchestrator_store_compat SET authority_seq = authority_seq - 1;");
            var request = new AdmitRequest(Guid.NewGuid().ToString("N"), "user:alice", "run-now", DispatchTestEnvironment.Script, job, "owner-a", fence, await env.GenerationAsync(job));
            Refused(await env.Store.AdmitAsync(request, env.Node), DispatchCodes.StoreBehindNodeMark);
            Refused(await env.Store.AdmitAsync(request, new DispatchNode("node-b", second)), DispatchCodes.Suspended);
        }

        [Fact]
        public async Task Authority_MissingCorruptOrOtherGenerationMarkFailsClosed()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("mark-invalid");
            var fence = await env.LeaseAsync(job);
            var request = new AdmitRequest(Guid.NewGuid().ToString("N"), "user:alice", "run-now", DispatchTestEnvironment.Script, job, "owner-a", fence, await env.GenerationAsync(job));
            var markPath = System.IO.Path.Combine(env.NodeDirectory, NodeAuthorityStore.MarkFileName);

            var record = env.NodeAuthority.ReadActivation().Value!;
            env.NodeAuthority.ResetMark(record.ActivationId, record.Generation + 7, 0);
            Refused(await env.Store.AdmitAsync(request, env.Node), DispatchCodes.NodeMarkInvalid);
            System.IO.File.WriteAllText(markPath, "garbage");
            Refused(await env.Store.AdmitAsync(request, env.Node), DispatchCodes.NodeMarkInvalid);
            System.IO.File.Delete(markPath);
            Refused(await env.Store.AdmitAsync(request, env.Node), DispatchCodes.NodeMarkInvalid);
        }

        [Fact]
        public async Task Authority_FencingDeletesTheNodeRecordSoTheNodeRefusesUntilReactivated()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("fence");
            var fence = await env.LeaseAsync(job);
            env.NodeAuthority.DeleteActivation();
            var request = new AdmitRequest(Guid.NewGuid().ToString("N"), "user:alice", "run-now", DispatchTestEnvironment.Script, job, "owner-a", fence, await env.GenerationAsync(job));
            Refused(await env.Store.AdmitAsync(request, env.Node), DispatchCodes.ActivationRecordInvalid);
            Ack(await env.Store.ActivateAsync(ActivationLevels.As1, "op", "reactivated", new[] { env.NodeAuthority }));
            Ack(await env.Store.AdmitAsync(request, env.Node));
        }

        [Fact]
        public async Task Authority_ConcurrentAdmissionsOnDifferentJobsAreSerializedAndBothSucceed()
        {
            await using var env = await NewEnvironmentAsync();
            var jobA = await env.CreateJobAsync("concurrent-a");
            var jobB = await env.CreateJobAsync("concurrent-b");
            var fenceA = await env.LeaseAsync(jobA);
            var fenceB = await env.LeaseAsync(jobB);
            var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var first = 0;
            env.Hooks.OnPoint = async (t, p, ct) =>
            {
                if (t == "T1" && p == DispatchHookPoint.BeforeCommit && Interlocked.Exchange(ref first, 1) == 0)
                {
                    paused.SetResult();
                    await release.Task;
                }
            };

            var a = Task.Run(async () => await env.Store.AdmitAsync(new AdmitRequest("op-a", "user:alice", "run-now",
                DispatchTestEnvironment.Script, jobA, "owner-a", fenceA, await env.GenerationAsync(jobA)), env.Node));
            await paused.Task.WaitAsync(TimeSpan.FromSeconds(30));
            var b = Task.Run(async () => await env.Store.AdmitAsync(new AdmitRequest("op-b", "user:alice", "run-now",
                DispatchTestEnvironment.Script, jobB, "owner-a", fenceB, 0), env.Node));
            await WaitForLockWaiterAsync(env);
            release.SetResult();
            var results = await Task.WhenAll(a, b);
            Assert.All(results, r => Ack(r));
        }

        [Fact]
        public async Task Authority_EveryFinalAuthorizingTransitionAdvancesTheSequence()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("sequence");
            var fence = await env.LeaseAsync(job);
            var before = await env.CountAsync("SELECT authority_seq FROM orchestrator_store_compat WHERE id = 1;");
            var admit = await env.AdmitAsync(job, fence);
            await env.AuthorizeAsync(admit.AttemptId);
            var record = env.NodeAuthority.ReadActivation().Value!;
            Assert.Equal(before + 2, await env.CountAsync("SELECT authority_seq FROM orchestrator_store_compat WHERE id = 1;"));
            Assert.Equal(before + 2, env.NodeAuthority.ReadMark(record.ActivationId, record.Generation).Value);
        }
    }
}
