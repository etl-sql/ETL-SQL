using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Governance.WorkerProtocol;
using ETL_SQL.Orchestrator.Storage.Dispatch;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch
{
    /// <summary>
    /// durable dispatch C3: T7 commits a success's job-state delta in its own transaction, under the job
    /// lock, against the base revision the parent recorded at dispatch. Receipts come first, so replays return the recorded
    /// outcome, refusals included; a moved revision, a lost or taken-over lease, a held job, or a missing or unexpected delta
    /// is a STATE_CONFLICT receipt and a hold; a cancel recorded first closes the attempt CANCELLED and commits nothing.
    /// Every case runs on both providers.
    /// </summary>
    public abstract partial class DispatchAuthorityConformanceTests
    {
        private static WorkerJobStateDelta Delta(long baseRevision, params (string Key, string? Value)[] changes)
        {
            var list = new List<KeyValuePair<string, string?>>();
            foreach (var (key, value) in changes) list.Add(new(key, value));
            return WorkerJobStateDelta.TryCreate(baseRevision, list)!;
        }

        /// <summary>An authorized attempt; with a base, as the cold dispatcher records it with the snapshot (cutover).</summary>
        private static async Task<(string Job, string Attempt)> StatefulAttemptAsync(DispatchTestEnvironment env, string name, bool withBase = true)
        {
            var job = await env.CreateJobAsync(name);
            var fence = await env.LeaseAsync(job);
            var admit = await env.AdmitAsync(job, fence);
            var grant = await env.AuthorizeAsync(admit.AttemptId);
            if (withBase)
            {
                await env.ExecAsync("UPDATE dispatch_attempts SET base_state_revision = (SELECT state_revision FROM jobs WHERE id = @j) WHERE attempt_id = @a;",
                    ("@j", job), ("@a", grant.AttemptId));
            }
            return (job, grant.AttemptId);
        }

        private static Task<long> RevisionOfAsync(DispatchTestEnvironment env, string job) =>
            env.CountAsync("SELECT state_revision FROM jobs WHERE id = @j;", ("@j", job));

        private static Task<string?> StateOfAsync(DispatchTestEnvironment env, string job, string key) =>
            env.TextAsync("SELECT state_value FROM job_state WHERE job_id = @j AND state_key = @k;", ("@j", job), ("@k", key));

        private static Task<string?> DispositionOfAsync(DispatchTestEnvironment env, string attempt) =>
            env.TextAsync("SELECT disposition FROM dispatch_receipts WHERE attempt_id = @a;", ("@a", attempt));

        private static Task<long> OpenHoldsOfAsync(DispatchTestEnvironment env, string job) =>
            env.CountAsync("SELECT COUNT(*) FROM holds WHERE job_id = @j AND released_at_us IS NULL;", ("@j", job));

        private static async Task AssertStateConflictAsync(DispatchTestEnvironment env, string job, string attempt, DispatchOutcome<TerminalRecord> outcome)
        {
            Ack(outcome);
            Assert.Equal(AttemptPhases.Ambiguous, outcome.Value!.Phase);
            Assert.Equal("STATE_CONFLICT", await DispositionOfAsync(env, attempt));
            Assert.Null(await env.TextAsync("SELECT state_revision FROM dispatch_receipts WHERE attempt_id = @a;", ("@a", attempt)));
            Assert.Equal(1, await OpenHoldsOfAsync(env, job));
            Assert.Equal(1, await env.CountAsync("SELECT COUNT(*) FROM dispatch_evidence WHERE attempt_id = @a AND kind = 'STATE_CONFLICT';", ("@a", attempt)));
        }

        [Fact]
        public async Task C3_ASuccessCommitsItsDeltaAtomicallyAndAdvancesTheRevisionOnce()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("c3-commit");
            await env.Legacy.SetJobStateAsync(JobId.From(job), "gone", "old");
            var fence = await env.LeaseAsync(job);
            var grant = await env.AuthorizeAsync((await env.AdmitAsync(job, fence)).AttemptId);
            await env.ExecAsync("UPDATE dispatch_attempts SET base_state_revision = 1 WHERE attempt_id = @a;", ("@a", grant.AttemptId));

            var outcome = await env.Store.RecordTerminalWithStateAsync(grant.AttemptId, TerminalEvidenceClass.Tte1Success, "r1",
                Delta(1, ("a", "1"), ("b", "2"), ("gone", null)));

            Ack(outcome);
            Assert.Equal(AttemptPhases.Succeeded, outcome.Value!.Phase);
            Assert.Equal("1", await StateOfAsync(env, job, "a"));
            Assert.Equal("2", await StateOfAsync(env, job, "b"));
            Assert.Null(await StateOfAsync(env, job, "gone"));
            Assert.Equal(2, await RevisionOfAsync(env, job));
            Assert.Equal(AttemptPhases.Succeeded, await DispositionOfAsync(env, grant.AttemptId));
            Assert.Equal(2, await env.CountAsync("SELECT state_revision FROM dispatch_receipts WHERE attempt_id = @a;", ("@a", grant.AttemptId)));
            Assert.Equal(0, await OpenHoldsOfAsync(env, job));
        }

        [Fact]
        public async Task C3_AReplayReturnsTheRecordedOutcomeAndAppliesNothingAgain()
        {
            await using var env = await NewEnvironmentAsync();
            var (job, attempt) = await StatefulAttemptAsync(env, "c3-replay");
            Ack(await env.Store.RecordTerminalWithStateAsync(attempt, TerminalEvidenceClass.Tte1Success, "r1", Delta(0, ("a", "1"))));

            var same = await env.Store.RecordTerminalWithStateAsync(attempt, TerminalEvidenceClass.Tte1Success, "r1", Delta(0, ("a", "1")));
            Assert.Equal(DispatchOutcomeKind.Replayed, same.Kind);
            var changed = await env.Store.RecordTerminalWithStateAsync(attempt, TerminalEvidenceClass.Tte1Success, "r2", Delta(0, ("a", "other")));
            Ack(changed);
            Assert.True(changed.Value!.Conflict);

            Assert.Equal(1, await RevisionOfAsync(env, job));
            Assert.Equal("1", await StateOfAsync(env, job, "a"));
        }

        [Fact]
        public async Task C3_ARevisionThatMovedSinceDispatchIsAStateConflictAndAHold()
        {
            await using var env = await NewEnvironmentAsync();
            var (job, attempt) = await StatefulAttemptAsync(env, "c3-moved");
            await env.Legacy.SetJobStateAsync(JobId.From(job), "admin", "wrote during the run");

            var outcome = await env.Store.RecordTerminalWithStateAsync(attempt, TerminalEvidenceClass.Tte1Success, "r1", Delta(0, ("a", "1")));

            await AssertStateConflictAsync(env, job, attempt, outcome);
            Assert.Null(await StateOfAsync(env, job, "a"));
            Assert.Equal(1, await RevisionOfAsync(env, job));
            // The refusal is the recorded outcome: replaying the same result never turns it into a commit.
            var replay = await env.Store.RecordTerminalWithStateAsync(attempt, TerminalEvidenceClass.Tte1Success, "r1", Delta(0, ("a", "1")));
            Assert.Equal(DispatchOutcomeKind.Replayed, replay.Kind);
            Assert.Equal(AttemptPhases.Ambiguous, replay.Value!.Phase);
            Assert.Null(await StateOfAsync(env, job, "a"));
        }

        [Fact]
        public async Task C3_ACancelRecordedBeforeTheCommitWinsAndCommitsNothing()
        {
            await using var env = await NewEnvironmentAsync();
            var (job, attempt) = await StatefulAttemptAsync(env, "c3-cancel");
            Ack(await env.Store.CancelAsync(attempt, "user:alice", "op-cancel"));

            var outcome = await env.Store.RecordTerminalWithStateAsync(attempt, TerminalEvidenceClass.Tte1Success, "r1", Delta(0, ("a", "1")));

            Ack(outcome);
            Assert.Equal(AttemptPhases.Failed, outcome.Value!.Phase);
            Assert.Equal("CANCELLED", await DispositionOfAsync(env, attempt));
            Assert.Equal("CANCELLED", await env.TextAsync("SELECT terminal_reason FROM dispatch_attempts WHERE attempt_id = @a;", ("@a", attempt)));
            Assert.Equal("CANCELLED", await env.TextAsync(
                "SELECT h.status FROM job_history h JOIN dispatch_attempts a ON a.history_id = h.id WHERE a.attempt_id = @a;", ("@a", attempt)));
            Assert.Null(await StateOfAsync(env, job, "a"));
            Assert.Equal(0, await RevisionOfAsync(env, job));
            Assert.Equal(0, await OpenHoldsOfAsync(env, job));
        }

        [Theory]
        [InlineData("UPDATE jobs SET dd_lease_expires_us = 1 WHERE id = @j;")]
        [InlineData("UPDATE jobs SET lease_owner = 'owner-b' WHERE id = @j;")]
        [InlineData("UPDATE jobs SET lease_fence_token = lease_fence_token + 1 WHERE id = @j;")]
        [InlineData("UPDATE jobs SET lease_owner = NULL, dd_lease_expires_us = NULL WHERE id = @j;")]
        public async Task C3_AnAttemptWithoutItsExactLiveLeaseIsAStateConflict(string loseLease)
        {
            await using var env = await NewEnvironmentAsync();
            var (job, attempt) = await StatefulAttemptAsync(env, "c3-lease");
            await env.ExecAsync(loseLease, ("@j", job));

            var outcome = await env.Store.RecordTerminalWithStateAsync(attempt, TerminalEvidenceClass.Tte1Success, "r1", Delta(0, ("a", "1")));

            await AssertStateConflictAsync(env, job, attempt, outcome);
            Assert.Null(await StateOfAsync(env, job, "a"));
            Assert.Equal(0, await RevisionOfAsync(env, job));
        }

        [Fact]
        public async Task C3_AHeldJobIsAStateConflict()
        {
            await using var env = await NewEnvironmentAsync();
            var (job, attempt) = await StatefulAttemptAsync(env, "c3-held");
            await env.ExecAsync("""
                INSERT INTO holds (hold_id, tenant_key, job_id, occurrence_id, attempt_id, reason_code, created_at_us)
                VALUES ('h-planted', '-', @j, 'o-planted', 'a-planted', 'PLANTED', 1);
                """, ("@j", job));

            var outcome = await env.Store.RecordTerminalWithStateAsync(attempt, TerminalEvidenceClass.Tte1Success, "r1", Delta(0, ("a", "1")));

            Ack(outcome);
            Assert.Equal("STATE_CONFLICT", await DispositionOfAsync(env, attempt));
            Assert.Null(await StateOfAsync(env, job, "a"));
        }

        [Fact]
        public async Task C3_AMissingOrUnexpectedOrInconsistentDeltaIsAStateConflict()
        {
            await using var env = await NewEnvironmentAsync();

            var (missingJob, missing) = await StatefulAttemptAsync(env, "c3-missing");
            await AssertStateConflictAsync(env, missingJob, missing,
                await env.Store.RecordTerminalAsync(missing, TerminalEvidenceClass.Tte1Success, "r1"));

            var (unexpectedJob, unexpected) = await StatefulAttemptAsync(env, "c3-unexpected", withBase: false);
            await AssertStateConflictAsync(env, unexpectedJob, unexpected,
                await env.Store.RecordTerminalWithStateAsync(unexpected, TerminalEvidenceClass.Tte1Success, "r1", Delta(0, ("a", "1"))));
            Assert.Null(await StateOfAsync(env, unexpectedJob, "a"));

            var (otherBaseJob, otherBase) = await StatefulAttemptAsync(env, "c3-other-base");
            await AssertStateConflictAsync(env, otherBaseJob, otherBase,
                await env.Store.RecordTerminalWithStateAsync(otherBase, TerminalEvidenceClass.Tte1Success, "r1", Delta(5, ("a", "1"))));
            Assert.Null(await StateOfAsync(env, otherBaseJob, "a"));
        }

        [Fact]
        public async Task C3_AFailureNeverCommitsAndNeedsNoDelta()
        {
            await using var env = await NewEnvironmentAsync();
            var (job, attempt) = await StatefulAttemptAsync(env, "c3-failure");

            var outcome = await env.Store.RecordTerminalAsync(attempt, TerminalEvidenceClass.Tte2NoEffectFailure, "r1");

            Ack(outcome);
            Assert.Equal(AttemptPhases.Failed, outcome.Value!.Phase);
            Assert.Equal(0, await RevisionOfAsync(env, job));
            Assert.Equal(0, await OpenHoldsOfAsync(env, job));
            Assert.Null(await env.TextAsync("SELECT state_revision FROM dispatch_receipts WHERE attempt_id = @a;", ("@a", attempt)));
        }

        [Fact]
        public async Task C3_AnEmptyDeltaSucceedsWithoutAdvancingTheRevision()
        {
            await using var env = await NewEnvironmentAsync();
            var (job, attempt) = await StatefulAttemptAsync(env, "c3-empty");

            Ack(await env.Store.RecordTerminalWithStateAsync(attempt, TerminalEvidenceClass.Tte1Success, "r1", Delta(0)));

            Assert.Equal(0, await RevisionOfAsync(env, job));
            Assert.Equal(0, await env.CountAsync("SELECT state_revision FROM dispatch_receipts WHERE attempt_id = @a;", ("@a", attempt)));
            Assert.Equal(AttemptPhases.Succeeded, await DispositionOfAsync(env, attempt));
        }

        [Fact]
        public async Task C3_ACancelAfterTheReceiptIsTooLateAndTheRecordedOutcomeStands()
        {
            await using var env = await NewEnvironmentAsync();
            var (job, attempt) = await StatefulAttemptAsync(env, "c3-too-late");
            Ack(await env.Store.RecordTerminalWithStateAsync(attempt, TerminalEvidenceClass.Tte1Success, "r1", Delta(0, ("a", "1"))));

            var late = await env.Store.CancelAsync(attempt, "user:alice", "op-late");
            Ack(late);
            Assert.False(late.Value);
            Ack(await env.Store.CancelAsync(attempt, "user:alice", "op-late"));
            Ack(await env.Store.CancelAsync(attempt, "user:bob", "op-later"));

            Assert.Equal(2, await env.CountAsync("SELECT COUNT(*) FROM dispatch_evidence WHERE attempt_id = @a AND kind = 'CANCEL_TOO_LATE';", ("@a", attempt)));
            Assert.Equal(0, await env.CountAsync("SELECT COUNT(*) FROM dispatch_cancels WHERE attempt_id = @a;", ("@a", attempt)));
            Assert.Equal(AttemptPhases.Succeeded, await DispositionOfAsync(env, attempt));
            Assert.Equal("1", await StateOfAsync(env, job, "a"));
            Assert.Equal(1, await RevisionOfAsync(env, job));
        }

        [Fact]
        public async Task C3_AnAttemptWithoutASnapshotIsRecordedAsBefore()
        {
            await using var env = await NewEnvironmentAsync();
            var (job, attempt) = await StatefulAttemptAsync(env, "c3-stateless", withBase: false);

            Ack(await env.Store.RecordTerminalAsync(attempt, TerminalEvidenceClass.Tte1Success, "r1"));

            Assert.Equal(AttemptPhases.Succeeded, await DispositionOfAsync(env, attempt));
            Assert.Null(await env.TextAsync("SELECT state_revision FROM dispatch_receipts WHERE attempt_id = @a;", ("@a", attempt)));
            Assert.Equal(0, await RevisionOfAsync(env, job));
            Assert.Equal(0, await OpenHoldsOfAsync(env, job));
        }
    }
}
