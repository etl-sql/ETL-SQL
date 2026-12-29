using System;
using System.Data.Common;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Orchestrator.Storage;
using ETL_SQL.Orchestrator.Storage.Dispatch;
using Microsoft.Data.Sqlite;
using Npgsql;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch
{
    /// <summary>
    /// this subsystem-A-R1 regression tests. One or more per independent-review blocker dispatch rule..07
    /// and per additional acceptance condition. Each was first committed alone (f957e89d0) and run against the
    /// failed candidate's unchanged production code, where it failed (evidence run pre-01). The corrections
    /// changed only the calls the API change required: release has no run-now argument, registration takes
    /// an operation ID, closure needs the producer's accounting evidence, T10-A takes a full assessment, and
    /// the new refusal codes are named constants. No assertion was weakened.
    /// </summary>
    public abstract partial class DispatchAuthorityConformanceTests
    {
        // ---- dispatch rule release and retry admission ------------------------------------------------------

        [Fact]
        public async Task R1_01_ReleaseOpensNoOccurrence()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("r1-01-release");
            var fence = await env.LeaseAsync(job);
            var (admit, grant, holdId) = await env.HeldAttemptAsync(job, fence);
            Ack(await env.Store.RecordDispositionAsync(holdId, HoldDisposition.MarkFailed, "op", "r", "op-d"));
            await env.RetireAndCloseAsync(admit.AttemptId, grant.ProducerId);
            var before = await env.CountAsync("SELECT COUNT(*) FROM occurrences WHERE job_id = @j;", ("@j", job));

            Ack(await env.Store.ReleaseAsync(job, new[] { holdId }, "op", "release", "op-release"));

            // Release restores eligibility only; a run-now enters through ordinary admission.
            Assert.Equal(before, await env.CountAsync("SELECT COUNT(*) FROM occurrences WHERE job_id = @j;", ("@j", job)));
            await env.AdmitAsync(job, fence);
        }

        [Fact]
        public async Task R1_01_ReleaseLostAcknowledgementAndReplayAtAS0OpenNoOccurrence()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("r1-01-as0");
            var fence = await env.LeaseAsync(job);
            var (admit, grant, holdId) = await env.HeldAttemptAsync(job, fence);
            Ack(await env.Store.SuspendAsync("investigation"));
            Ack(await env.Store.RecordDispositionAsync(holdId, HoldDisposition.MarkFailed, "op", "r", "op-d"));
            await env.RetireAndCloseAsync(admit.AttemptId, grant.ProducerId);
            var before = await env.CountAsync("SELECT COUNT(*) FROM occurrences;");

            env.Hooks.CommitFaultFor = t => t == "T10-R" ? CommitFault.LoseAcknowledgement : CommitFault.None;
            var lost = await env.Store.ReleaseAsync(job, new[] { holdId }, "op", "release", "op-release");
            env.Hooks.CommitFaultFor = null;
            Assert.Equal(DispatchOutcomeKind.Unknown, lost.Kind);
            var replay = await env.Store.ReleaseAsync(job, new[] { holdId }, "op", "release", "op-release");
            Assert.Equal(DispatchOutcomeKind.Replayed, replay.Kind);

            Assert.Equal(before, await env.CountAsync("SELECT COUNT(*) FROM occurrences;"));
            Assert.Equal(0, await env.EffectCountAsync());
        }

        [Fact]
        public async Task R1_01_RetryRequiresAnActualEligiblePredecessor()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("r1-01-empty", maxRetries: 2);
            var fence = await env.LeaseAsync(job);
            // An open occurrence with no attempt at all (as the superseded release run-now produced).
            await env.ExecAsync("""
                INSERT INTO occurrences (occurrence_id, tenant_key, job_id, occurrence_seq, trigger_kind, principal_key, max_attempts, state, created_at_us)
                VALUES ('occ-empty', '~unscoped', @j, 99, 'run-now', 'user:alice', 3, 'Open', 0);
                """, ("@j", job));

            Refused(await env.Store.AdmitRetryAsync("occ-empty", "owner-a", fence, DispatchTestEnvironment.Script, env.Node),
                DispatchCodes.RetryNotPermitted);
            Assert.Equal(0, await env.CountAsync("SELECT COUNT(*) FROM dispatch_attempts WHERE occurrence_id = 'occ-empty';"));
        }

        // ---- dispatch rule final authorization eligibility ---------------------------------------------------

        [Fact]
        public async Task R1_02_AuthorizationRefusedWhenTheJobWasDisabledAfterAdmission()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("r1-02-disabled");
            var fence = await env.LeaseAsync(job);
            var admit = await env.AdmitAsync(job, fence);
            await env.ExecAsync("UPDATE jobs SET is_enabled = 0 WHERE id = @j;", ("@j", job));

            var grant = await env.Store.AuthorizeR1Async(admit.AttemptId, new ExecutorProducer("r1", "n#1", null), env.Node);
            await env.ExecuteIfGrantedAsync(grant);
            Refused(grant, DispatchCodes.JobDisabled);
            Assert.Null(grant.Value);
            Assert.Equal(0, await env.EffectCountAsync());
        }

        [Fact]
        public async Task R1_02_AuthorizationRefusedWhenTheAdmissionGenerationMovedAfterAdmission()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("r1-02-generation");
            var fence = await env.LeaseAsync(job);
            var admit = await env.AdmitAsync(job, fence);
            // An edit, disable/enable or release bumped the generation the attempt was admitted under.
            await env.ExecAsync("UPDATE jobs SET admission_generation = admission_generation + 1 WHERE id = @j;", ("@j", job));

            var grant = await env.Store.AuthorizeR1Async(admit.AttemptId, new ExecutorProducer("r1", "n#1", null), env.Node);
            await env.ExecuteIfGrantedAsync(grant);
            Refused(grant, DispatchCodes.StaleGeneration);
            Assert.Equal(0, await env.EffectCountAsync());
        }

        [Fact]
        public async Task R1_02_AuthorizationRefusedAfterReactivationBetweenAdmissionAndAuthorization()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("r1-02-reactivated");
            var fence = await env.LeaseAsync(job);
            var admit = await env.AdmitAsync(job, fence);
            Ack(await env.Store.ActivateAsync(ActivationLevels.As1, "op", "reactivated", new[] { env.NodeAuthority }));

            var grant = await env.Store.AuthorizeR1Async(admit.AttemptId, new ExecutorProducer("r1", "n#1", null), env.Node);
            await env.ExecuteIfGrantedAsync(grant);
            Refused(grant, DispatchCodes.ActivationChanged);
            Assert.Equal(0, await env.EffectCountAsync());
        }

        [Fact]
        public async Task R1_02_LeaseThatExpiresWhileWaitingForTheAuthorityLockIsRefused()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("r1-02-compat-wait");
            var fence = await env.LeaseAsync(job);
            var admit = await env.AdmitAsync(job, fence);
            var now = await env.NowUsAsync();
            // Valid (with the 5 s margin) for 1.5 s from now; the authority lock is held until it is not.
            var expires = now + env.Store.LeaseMarginUs + 1_500_000;
            await env.ExecAsync("UPDATE jobs SET dd_lease_expires_us = @e WHERE id = @j;", ("@e", expires), ("@j", job));

            await using var holder = await env.Provider.OpenAsync(CancellationToken.None);
            await using var holdTx = await env.Provider.BeginAsync(holder, CancellationToken.None);
            using (var hold = holder.CreateCommand())
            {
                hold.Transaction = holdTx;
                hold.CommandText = "UPDATE orchestrator_store_compat SET updated_at_us = updated_at_us WHERE id = 1;";
                await hold.ExecuteNonQueryAsync();
            }

            var authorize = Task.Run(() => env.Store.AuthorizeR1Async(admit.AttemptId, new ExecutorProducer("r1", "n#1", null), env.Node));
            await WaitForLockWaiterAsync(env);
            // Hold the authority lock until, on the database clock, the lease no longer has its margin.
            while (await env.NowUsAsync() + env.Store.LeaseMarginUs < expires) await Task.Yield();
            await holdTx.CommitAsync();
            var grant = await authorize.WaitAsync(TimeSpan.FromSeconds(30));
            await env.ExecuteIfGrantedAsync(grant);

            Refused(grant, DispatchCodes.LeaseNotHeld);
            Assert.Equal(0, await env.EffectCountAsync());
        }

        // ---- dispatch rule locking and durable uniqueness -----------------------------------------------------

        [Fact]
        public async Task R1_03_OccurrenceRecoveryOfASavedJobOccurrenceIsRefused()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("r1-03-occ-recovery");
            var fence = await env.LeaseAsync(job);
            var admit = await env.AdmitAsync(job, fence);
            await env.AuthorizeAsync(admit.AttemptId);

            Refused(await env.Store.RecoverOccurrenceAsync(admit.OccurrenceId), DispatchCodes.WrongTarget);
            Assert.Equal(AttemptPhases.DeliveryPossible, await env.TextAsync("SELECT phase FROM dispatch_attempts WHERE attempt_id = @a;", ("@a", admit.AttemptId)));
        }

        [Fact]
        public async Task R1_03_ConcurrentOccurrenceRecoveryCannotOverrideTheJobLeaseDuringAuthorization()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("r1-03-race");
            var fence = await env.LeaseAsync(job);
            var admit = await env.AdmitAsync(job, fence);
            var locked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var paused = 0;
            env.Hooks.OnPoint = async (t, p, ct) =>
            {
                if (t == "T3-R1" && p == DispatchHookPoint.AfterLock && Interlocked.Exchange(ref paused, 1) == 0)
                {
                    locked.SetResult();
                    await release.Task;
                }
            };

            var authorize = Task.Run(() => env.Store.AuthorizeR1Async(admit.AttemptId, new ExecutorProducer("r1", "n#1", null), env.Node));
            await locked.Task.WaitAsync(TimeSpan.FromSeconds(30));
            var recover = Task.Run(() => env.Store.RecoverOccurrenceAsync(admit.OccurrenceId));
            // PostgreSQL: the occurrence lock does not wait on the job lock, so recovery runs to completion
            // while authorization holds the job. SQLite: BEGIN IMMEDIATE makes it wait for authorization.
            if (env.Provider.Kind == DispatchProviderKind.Postgres) await recover.WaitAsync(TimeSpan.FromSeconds(30));
            release.SetResult();
            var grant = await authorize.WaitAsync(TimeSpan.FromSeconds(30));
            var recovered = await recover.WaitAsync(TimeSpan.FromSeconds(30));
            await env.ExecuteIfGrantedAsync(grant);

            Ack(grant);
            Assert.Equal(DispatchOutcomeKind.Refused, recovered.Kind);
            Assert.Equal(AttemptPhases.DeliveryPossible, await env.TextAsync("SELECT phase FROM dispatch_attempts WHERE attempt_id = @a;", ("@a", admit.AttemptId)));
            Assert.Equal(1, await env.EffectCountAsync());
        }

        [Fact]
        public async Task R1_03_DatabaseRejectsASecondNonTerminalAttemptForAJob()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("r1-03-unique-job");
            var fence = await env.LeaseAsync(job);
            await env.AdmitAsync(job, fence);

            // The application predicates are bypassed: only the database stands in the way.
            await Assert.ThrowsAnyAsync<Exception>(() => env.ExecAsync("""
                INSERT INTO dispatch_attempts (attempt_id, occurrence_id, attempt_seq, tenant_key, job_id, history_id, assignment_id,
                    script_sha256, script_length, executor_kind, phase, created_at_us)
                VALUES ('raw-second', 'occ-raw', 1, '~unscoped', @j, -901, 'asg-raw', 'x', 1, 'k', 'Created', 0);
                """, ("@j", job)));
            Assert.Equal(1, await env.CountAsync("SELECT COUNT(*) FROM dispatch_attempts WHERE job_id = @j;", ("@j", job)));
        }

        [Fact]
        public async Task R1_03_DatabaseRejectsASecondNonTerminalAttemptForAJoblessOccurrence()
        {
            await using var env = await NewEnvironmentAsync();
            var admitted = await env.Store.AdmitAsync(new AdmitRequest(Guid.NewGuid().ToString("N"), "svc:portal", "adhoc", DispatchTestEnvironment.Script,
                TenantKey: "tenant-a", AdhocKind: "portal-report", JoblessMaxAttempts: 3, OccurrenceLeaseOwner: "owner-a",
                OccurrenceLeaseUs: DispatchTestEnvironment.LeaseUs), env.Node);
            Ack(admitted);

            await Assert.ThrowsAnyAsync<Exception>(() => env.ExecAsync("""
                INSERT INTO dispatch_attempts (attempt_id, occurrence_id, attempt_seq, tenant_key, job_id, history_id, assignment_id,
                    script_sha256, script_length, executor_kind, phase, created_at_us)
                VALUES ('raw-second', @o, 2, 'tenant-a', NULL, -902, 'asg-raw', 'x', 1, 'k', 'DeliveryPossible', 0);
                """, ("@o", admitted.Value!.OccurrenceId)));
            Assert.Equal(1, await env.CountAsync("SELECT COUNT(*) FROM dispatch_attempts WHERE occurrence_id = @o;", ("@o", admitted.Value!.OccurrenceId)));
        }

        // ---- dispatch rule producer evidence and closure -------------------------------------------------------

        [Fact]
        public async Task R1_04_RegistrationIsRefusedForATerminalAttempt()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("r1-04-tpr-terminal");
            var fence = await env.LeaseAsync(job);
            var admit = await env.AdmitAsync(job, fence);
            var grant = await env.AuthorizeAsync(admit.AttemptId);
            Ack(await env.Store.RecordTerminalAsync(grant.AttemptId, TerminalEvidenceClass.Tte1Success, "h"));

            Refused(await env.Store.RegisterProducerAsync(admit.AttemptId, new ExecutorProducer("late", "n#1", null), "op-late"), DispatchCodes.WrongPhase);
            Assert.Equal(1, await env.CountAsync("SELECT COUNT(*) FROM producers WHERE attempt_id = @a;", ("@a", admit.AttemptId)));
        }

        [Fact]
        public async Task R1_04_ClosureNeedsPositiveEvidenceThatHandoffAccountingIsComplete()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("r1-04-tpc-accounting");
            var fence = await env.LeaseAsync(job);
            var admit = await env.AdmitAsync(job, fence);
            var grant = await env.AuthorizeAsync(admit.AttemptId);
            Ack(await env.Store.RecordTerminalAsync(grant.AttemptId, TerminalEvidenceClass.Tte1Success, "h"));
            Ack(await env.Store.RetireProducerLocalAsync(grant.ProducerId, "R-a", "reaped"));

            // Retired locally, no handoff recorded: "no handoffs" is not yet distinguishable from "not yet arrived".
            Refused(await env.Store.CloseProducerSetAsync(admit.AttemptId), DispatchCodes.HandoffAccountingIncomplete);
            Assert.Equal(0, await env.CountAsync("SELECT producer_set_closed FROM dispatch_attempts WHERE attempt_id = @a;", ("@a", admit.AttemptId)));

            // The producer's positive statement distinguishes "no handoffs" and permits closure.
            await env.CompleteAccountingAsync(grant.ProducerId);
            Ack(await env.Store.CloseProducerSetAsync(admit.AttemptId));
        }

        [Fact]
        public async Task R1_04_LateHandoffEvidenceAfterReleaseIsKeptAndBlocksTheJobAgain()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("r1-04-late");
            var fence = await env.LeaseAsync(job);
            var (admit, grant, holdId) = await env.HeldAttemptAsync(job, fence);
            Ack(await env.Store.RecordDispositionAsync(holdId, HoldDisposition.MarkFailed, "op", "r", "op-d"));
            await env.RetireAndCloseAsync(admit.AttemptId, grant.ProducerId);
            Ack(await env.Store.ReleaseAsync(job, new[] { holdId }, "op", "release", "op-r"));

            var late = await env.Store.RecordRemoteHandoffAsync(grant.ProducerId, RemoteContinuation.Unknown);
            Ack(late);
            Assert.True(late.Value!.Late);

            Assert.Equal(1, await env.CountAsync("SELECT COUNT(*) FROM dispatch_evidence WHERE attempt_id = @a AND kind = 'LATE_REMOTE_HANDOFF';", ("@a", admit.AttemptId)));
            Refused(await env.Store.AdmitAsync(new AdmitRequest(Guid.NewGuid().ToString("N"), "user:alice", "run-now",
                DispatchTestEnvironment.Script, job, "owner-a", fence, await env.GenerationAsync(job)), env.Node), DispatchCodes.Held);
        }

        [Fact]
        public async Task R1_04_ASingleIdleGatewayCheckIsNotASufficientAssessment()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("r1-04-assessment");
            var fence = await env.LeaseAsync(job);
            var (_, grant, _) = await env.HeldAttemptAsync(job, fence);

            // Sol's example: one idle gateway check, the live lease and the sandbox admission not checked.
            var gatewayOnly = await env.AssessmentAsync(grant.ProducerId, new ActivityCheck("gateway", ActivityObserved: false, EvidenceAvailable: true, "Idle"));
            Refused(await env.Store.AttestRetirementAsync(grant.ProducerId, RetirementPart.Both, "op", "r", "ack", gatewayOnly, "op-a"),
                DispatchCodes.AssessmentInsufficient);
            Assert.Equal(0, await env.CountAsync("SELECT remote_attested FROM producers WHERE producer_id = @p;", ("@p", grant.ProducerId)));
        }

        // ---- dispatch rule authorization result contract ------------------------------------------------------

        [Fact]
        public async Task R1_06_WithheldGrantCarriesNoUsablePayload()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("r1-06-withheld");
            var fence = await env.LeaseAsync(job);
            var admit = await env.AdmitAsync(job, fence);
            env.Hooks.FailMarkWriteFor = t => t == "T3-R1";
            var grant = await env.Store.AuthorizeR1Async(admit.AttemptId, new ExecutorProducer("r1", "n#1", null), env.Node);
            env.Hooks.FailMarkWriteFor = null;

            Assert.Equal(DispatchOutcomeKind.GrantWithheld, grant.Kind);
            Assert.Null(grant.Value);
        }

        [Fact]
        public async Task R1_06_PostCommitFailureIsContainedAsANonGrantOutcome()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("r1-06-post-commit");
            var fence = await env.LeaseAsync(job);
            var admit = await env.AdmitAsync(job, fence);
            env.Hooks.OnPoint = (t, p, ct) => t == "T3-R1" && p == DispatchHookPoint.AfterCommit
                ? throw new System.IO.IOException("injected post-commit failure")
                : Task.CompletedTask;

            var grant = await env.Store.AuthorizeR1Async(admit.AttemptId, new ExecutorProducer("r1", "n#1", null), env.Node);
            env.Hooks.OnPoint = null;
            await env.ExecuteIfGrantedAsync(grant);

            Assert.Equal(DispatchOutcomeKind.GrantWithheld, grant.Kind);
            Assert.Null(grant.Value);
            Assert.Equal(0, await env.EffectCountAsync());
        }

        // ---- dispatch rule history replacement through an alternate handle -----------------------------------

        [Fact]
        public async Task R1_07_AlternateHandleCannotReplaceOrTruncateProtectedHistory()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("r1-07-replace");
            var fence = await env.LeaseAsync(job);
            var admit = await env.AdmitAsync(job, fence);
            var unprotected = await env.Legacy.LogJobStartAsync(new ETL_SQL.Core.Data.JobId(job));

            if (env.Provider.Kind == DispatchProviderKind.Sqlite)
            {
                // A plain handle: recursive_triggers is off, so REPLACE's implicit delete fires no delete trigger.
                await Assert.ThrowsAnyAsync<Exception>(() => RawExecAsync(env, """
                    INSERT OR REPLACE INTO job_history (id, job_id, tenant_id, job_name, start_time, status)
                    VALUES (@h, @j, '', 'x', '2026-01-01T00:00:00.0000000Z', 'SUCCESS');
                    """, ("@h", admit.HistoryId), ("@j", job)));
                await Assert.ThrowsAnyAsync<Exception>(() => RawExecAsync(env,
                    "UPDATE OR REPLACE job_history SET id = @h WHERE id = @u;", ("@h", admit.HistoryId), ("@u", unprotected)));
                await Assert.ThrowsAnyAsync<Exception>(() => RawExecAsync(env, """
                    INSERT OR REPLACE INTO dispatch_attempts (attempt_id, occurrence_id, attempt_seq, tenant_key, job_id, history_id, assignment_id,
                        script_sha256, script_length, executor_kind, phase, created_at_us)
                    VALUES (@a, 'o', 1, 't', NULL, -903, 'asg-x', 'x', 1, 'k', 'Succeeded', 0);
                    """, ("@a", admit.AttemptId)));
            }
            else
            {
                await Assert.ThrowsAnyAsync<Exception>(() => RawExecAsync(env, "TRUNCATE job_history;"));
                await Assert.ThrowsAnyAsync<Exception>(() => RawExecAsync(env, "TRUNCATE dispatch_attempts;"));
            }

            Assert.Equal("RUNNING", await env.TextAsync("SELECT status FROM job_history WHERE id = @h;", ("@h", admit.HistoryId)));
            Assert.Equal(admit.HistoryId, await env.CountAsync("SELECT history_id FROM dispatch_attempts WHERE attempt_id = @a;", ("@a", admit.AttemptId)));
        }

        /// <summary>A plain connection that bypasses the provider's per-open settings (an alternate writer).</summary>
        private static async Task<int> RawExecAsync(DispatchTestEnvironment env, string sql, params (string Name, object? Value)[] parameters)
        {
            await using DbConnection connection = env.Provider.Kind == DispatchProviderKind.Sqlite
                ? new SqliteConnection(env.ConnectionString)
                : new NpgsqlConnection(env.ConnectionString);
            await connection.OpenAsync();
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            foreach (var (name, value) in parameters) command.AddParam(name, value);
            return await command.ExecuteNonQueryAsync();
        }

        // ---- additional acceptance conditions ----------------------------------------------------------

        [Fact]
        public async Task R1_X_ConcurrentActivationsGetDistinctGenerations()
        {
            await using var env = await NewEnvironmentAsync();
            var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var first = 0;
            env.Hooks.OnPoint = async (t, p, ct) =>
            {
                if (t == "ACTIVATE" && p == DispatchHookPoint.BeforeCommit && Interlocked.Exchange(ref first, 1) == 0)
                {
                    paused.SetResult();
                    await release.Task;
                }
            };

            var other = new NodeAuthorityStore(env.NodeDirectory + "-concurrent");
            var a = Task.Run(() => env.Store.ActivateAsync(ActivationLevels.As1, "op", "a", new[] { env.NodeAuthority }));
            await paused.Task.WaitAsync(TimeSpan.FromSeconds(30));
            var b = Task.Run(() => env.Store.ActivateAsync(ActivationLevels.As1, "op", "b", new[] { other }));
            if (env.Provider.Kind == DispatchProviderKind.Postgres) await WaitForLockWaiterAsync(env);
            release.SetResult();
            var first1 = await a.WaitAsync(TimeSpan.FromSeconds(30));
            var second = await b.WaitAsync(TimeSpan.FromSeconds(30));

            Ack(first1);
            Ack(second);
            Assert.NotEqual(first1.Value!.Generation, second.Value!.Generation);
            Assert.Equal(Math.Max(first1.Value.Generation, second.Value.Generation),
                await env.CountAsync("SELECT authority_generation FROM orchestrator_store_compat WHERE id = 1;"));
        }

        [Fact]
        public async Task R1_X_ReleaseKeepsAManualOnlySchedule()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("r1-x-manual");
            var manual = ETL_SQL.Core.Data.JobDefinition.ManualOnlyNextRun.ToString("O", CultureInfo.InvariantCulture);
            await env.ExecAsync("UPDATE jobs SET next_run = @n WHERE id = @j;", ("@n", manual), ("@j", job));
            var fence = await env.LeaseAsync(job);
            var (admit, grant, holdId) = await env.HeldAttemptAsync(job, fence);
            Ack(await env.Store.RecordDispositionAsync(holdId, HoldDisposition.MarkFailed, "op", "r", "op-d"));
            await env.RetireAndCloseAsync(admit.AttemptId, grant.ProducerId);
            Ack(await env.Store.ReleaseAsync(job, new[] { holdId }, "op", "release", "op-r"));

            Assert.Equal(manual, await env.TextAsync("SELECT next_run FROM jobs WHERE id = @j;", ("@j", job)));
        }

        [Fact]
        public async Task R1_X_SchemaApplyRejectsAnIncompatibleStoredVersion()
        {
            await using var env = await NewEnvironmentAsync();
            await env.ExecAsync("UPDATE orchestrator_store_compat SET schema_version = 99 WHERE id = 1;");
            Assert.NotEqual(DispatchOutcomeKind.Acknowledged, (await env.Store.ApplySchemaAsync()).Kind);
        }

        [Fact]
        public async Task R1_X_SchemaApplyRejectsAMissingDispatchColumn()
        {
            await using var env = await NewEnvironmentAsync();
            await env.ExecAsync("ALTER TABLE dispatch_attempts DROP COLUMN original_status;");
            Assert.NotEqual(DispatchOutcomeKind.Acknowledged, (await env.Store.ApplySchemaAsync()).Kind);
        }

        [Fact]
        public async Task R1_X_ActivationRejectsAMissingOrDisabledGuard()
        {
            await using var env = await NewEnvironmentAsync();
            if (env.Provider.Kind == DispatchProviderKind.Sqlite)
            {
                await env.ExecAsync("DROP TRIGGER dd_attempt_delete;");
            }
            else
            {
                await env.ExecAsync("ALTER TABLE dispatch_attempts DISABLE TRIGGER dd_attempt_delete;");
            }

            Refused(await env.Store.ActivateAsync(ActivationLevels.As1, "op", "reactivate", new[] { env.NodeAuthority }), DispatchCodes.SchemaInvalid);
        }

        // ---- R1 coverage added with the corrections (new API; no pre-correction form) --------------------

        [Fact]
        public async Task R1_Y_RegistrationUnknownCommitReplaysTheSameProducer()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("r1-y-tpr-unknown");
            var fence = await env.LeaseAsync(job);
            var admit = await env.AdmitAsync(job, fence);
            var launcher = new ExecutorProducer("cold-launcher", "node-a#1", "launch:1");

            env.Hooks.CommitFaultFor = t => t == "T-PR" ? CommitFault.LoseAcknowledgement : CommitFault.None;
            var lost = await env.Store.RegisterProducerAsync(admit.AttemptId, launcher, "op-pr-1");
            env.Hooks.CommitFaultFor = null;
            Assert.Equal(DispatchOutcomeKind.Unknown, lost.Kind);
            Assert.Null(lost.Value);
            var replay = await env.Store.RegisterProducerAsync(admit.AttemptId, launcher, "op-pr-1");
            Assert.Equal(DispatchOutcomeKind.Replayed, replay.Kind);

            env.Hooks.CommitFaultFor = t => t == "T-PR" ? CommitFault.FailWithoutCommit : CommitFault.None;
            Assert.Equal(DispatchOutcomeKind.Unknown, (await env.Store.RegisterProducerAsync(admit.AttemptId, launcher, "op-pr-2")).Kind);
            env.Hooks.CommitFaultFor = null;
            Ack(await env.Store.RegisterProducerAsync(admit.AttemptId, launcher, "op-pr-2"));

            Assert.Equal(2, await env.CountAsync("SELECT COUNT(*) FROM producers WHERE attempt_id = @a;", ("@a", admit.AttemptId)));
            Assert.Equal(replay.Value, await env.TextAsync("SELECT result FROM dispatch_operations WHERE op_id = 'op-pr-1';"));
        }

        [Fact]
        public async Task R1_Y_ClosureUnknownCommitIsResolvedByRepeatingIt()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("r1-y-tpc-unknown");
            var fence = await env.LeaseAsync(job);
            var admit = await env.AdmitAsync(job, fence);
            var grant = await env.AuthorizeAsync(admit.AttemptId);
            Ack(await env.Store.RecordTerminalAsync(grant.AttemptId, TerminalEvidenceClass.Tte1Success, "h"));
            Ack(await env.Store.RetireProducerLocalAsync(grant.ProducerId, "R-a", "reaped"));
            await env.CompleteAccountingAsync(grant.ProducerId);

            env.Hooks.CommitFaultFor = t => t == "T-PC" ? CommitFault.FailWithoutCommit : CommitFault.None;
            Assert.Equal(DispatchOutcomeKind.Unknown, (await env.Store.CloseProducerSetAsync(admit.AttemptId)).Kind);
            env.Hooks.CommitFaultFor = t => t == "T-PC" ? CommitFault.LoseAcknowledgement : CommitFault.None;
            Assert.Equal(DispatchOutcomeKind.Unknown, (await env.Store.CloseProducerSetAsync(admit.AttemptId)).Kind);
            env.Hooks.CommitFaultFor = null;

            var repeated = await env.Store.CloseProducerSetAsync(admit.AttemptId);
            Ack(repeated);
            Assert.False(repeated.Value);
            Assert.Equal(1, await env.CountAsync("SELECT producer_set_closed FROM dispatch_attempts WHERE attempt_id = @a;", ("@a", admit.AttemptId)));
        }

        [Fact]
        public async Task R1_Y_RegistrationRacingClosureIsRefusedOnceTheSetIsClosed()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("r1-y-pair");
            var fence = await env.LeaseAsync(job);
            var admit = await env.AdmitAsync(job, fence);
            var grant = await env.AuthorizeAsync(admit.AttemptId);
            Ack(await env.Store.RecordTerminalAsync(grant.AttemptId, TerminalEvidenceClass.Tte1Success, "h"));
            Ack(await env.Store.RetireProducerLocalAsync(grant.ProducerId, "R-a", "reaped"));
            await env.CompleteAccountingAsync(grant.ProducerId);
            var locked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            env.Hooks.OnPoint = async (t, p, ct) =>
            {
                if (t == "T-PC" && p == DispatchHookPoint.AfterLock)
                {
                    locked.TrySetResult();
                    await release.Task;
                }
            };

            var close = Task.Run(() => env.Store.CloseProducerSetAsync(admit.AttemptId));
            await locked.Task.WaitAsync(TimeSpan.FromSeconds(30));
            var register = Task.Run(() => env.Store.RegisterProducerAsync(admit.AttemptId, new ExecutorProducer("late", "n#1", null), "op-race"));
            await WaitForLockWaiterAsync(env);
            release.SetResult();
            Ack(await close.WaitAsync(TimeSpan.FromSeconds(30)));
            Refused(await register.WaitAsync(TimeSpan.FromSeconds(30)), DispatchCodes.ProducerSetClosed);
            Assert.Equal(1, await env.CountAsync("SELECT COUNT(*) FROM producers WHERE attempt_id = @a;", ("@a", admit.AttemptId)));
        }

        [Fact]
        public async Task R1_Y_HandoffRacingClosureLeavesTheLateEvidenceHeld()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("r1-y-late-race");
            var fence = await env.LeaseAsync(job);
            var admit = await env.AdmitAsync(job, fence);
            var grant = await env.AuthorizeAsync(admit.AttemptId);
            Ack(await env.Store.RecordTerminalAsync(grant.AttemptId, TerminalEvidenceClass.Tte1Success, "h"));
            Ack(await env.Store.RetireProducerLocalAsync(grant.ProducerId, "R-a", "reaped"));
            await env.CompleteAccountingAsync(grant.ProducerId);
            var locked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            env.Hooks.OnPoint = async (t, p, ct) =>
            {
                if (t == "T-PC" && p == DispatchHookPoint.AfterLock)
                {
                    locked.TrySetResult();
                    await release.Task;
                }
            };

            var close = Task.Run(() => env.Store.CloseProducerSetAsync(admit.AttemptId));
            await locked.Task.WaitAsync(TimeSpan.FromSeconds(30));
            var handoff = Task.Run(() => env.Store.RecordRemoteHandoffAsync(grant.ProducerId, RemoteContinuation.Unknown));
            await WaitForLockWaiterAsync(env);
            release.SetResult();
            Ack(await close.WaitAsync(TimeSpan.FromSeconds(30)));
            var late = await handoff.WaitAsync(TimeSpan.FromSeconds(30));

            Ack(late);
            Assert.True(late.Value!.Late);
            Assert.Equal(1, await env.CountAsync("SELECT COUNT(*) FROM holds WHERE attempt_id = @a AND released_at_us IS NULL AND reason_code = 'LATE_REMOTE_HANDOFF';", ("@a", admit.AttemptId)));
            Refused(await env.Store.AdmitAsync(new AdmitRequest(Guid.NewGuid().ToString("N"), "user:alice", "run-now",
                DispatchTestEnvironment.Script, job, "owner-a", fence, await env.GenerationAsync(job)), env.Node), DispatchCodes.Held);
        }

        [Fact]
        public async Task R1_Y_LateUnknownBeforeReleaseClearsTheAttestationAndBlocksReleaseUntilReattested()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("r1-y-late-before-release");
            var fence = await env.LeaseAsync(job);
            var (admit, grant, holdId) = await env.HeldAttemptAsync(job, fence);
            Ack(await env.Store.RecordDispositionAsync(holdId, HoldDisposition.MarkFailed, "op", "r", "op-d"));
            Ack(await env.Store.AttestRetirementAsync(grant.ProducerId, RetirementPart.Both, "op", "r", "ack",
                await env.IdleAssessmentAsync(grant.ProducerId), "op-a1"));
            Ack(await env.Store.CloseProducerSetAsync(admit.AttemptId));

            var late = await env.Store.RecordRemoteHandoffAsync(grant.ProducerId, RemoteContinuation.Unknown);
            Ack(late);
            Assert.True(late.Value!.Late);
            Assert.Equal(0, await env.CountAsync("SELECT remote_attested FROM producers WHERE producer_id = @p;", ("@p", grant.ProducerId)));
            Refused(await env.Store.ReleaseAsync(job, new[] { holdId }, "op", "release", "op-r1"), DispatchCodes.ProducersOutstanding);

            Ack(await env.Store.AttestRetirementAsync(grant.ProducerId, RetirementPart.Remote, "op", "receiver checked again", "ack",
                await env.IdleAssessmentAsync(grant.ProducerId, RetirementPart.Remote), "op-a2"));
            Ack(await env.Store.ReleaseAsync(job, new[] { holdId }, "op", "release", "op-r2"));
        }

        [Fact]
        public async Task R1_Y_AssessmentMustBeTrustedCurrentAndForThisProducer()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("r1-y-assessment-trust");
            var fence = await env.LeaseAsync(job);
            var (_, grant, _) = await env.HeldAttemptAsync(job, fence);
            var good = await env.IdleAssessmentAsync(grant.ProducerId);

            Refused(await env.Store.AttestRetirementAsync(grant.ProducerId, RetirementPart.Both, "op", "r", "ack",
                good with { AssessorId = "operator-free-text" }, "op-a1"), DispatchCodes.AssessmentUntrusted);
            Refused(await env.Store.AttestRetirementAsync(grant.ProducerId, RetirementPart.Both, "op", "r", "ack",
                good with { AssessedAtUs = good.AssessedAtUs - DispatchTestEnvironment.Policy.MaxAgeUs - 1_000_000 }, "op-a2"), DispatchCodes.AssessmentUntrusted);
            Refused(await env.Store.AttestRetirementAsync(grant.ProducerId, RetirementPart.Both, "op", "r", "ack",
                good with { ProducerId = "another-producer" }, "op-a3"), DispatchCodes.AssessmentUntrusted);
            Refused(await env.Store.AttestRetirementAsync(grant.ProducerId, RetirementPart.Both, "op", "r", "ack",
                good with { Checks = good.Checks.Where(c => c.Source != ActivitySources.SandboxAdmission).ToArray() }, "op-a4"), DispatchCodes.AssessmentInsufficient);
            Ack(await env.Store.AttestRetirementAsync(grant.ProducerId, RetirementPart.Both, "op", "r", "ack", good, "op-a5"));
        }

        [Fact]
        public async Task R1_Y_DefaultPolicyTrustsNoAssessor()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("r1-y-fail-closed");
            var fence = await env.LeaseAsync(job);
            var (_, grant, _) = await env.HeldAttemptAsync(job, fence);
            var unwired = new DispatchAuthorityStore(env.Provider, new FixedStepSchedule());
            Refused(await unwired.AttestRetirementAsync(grant.ProducerId, RetirementPart.Both, "op", "r", "ack",
                await env.IdleAssessmentAsync(grant.ProducerId), "op-a"), DispatchCodes.AssessmentUntrusted);
        }

        [Fact]
        public async Task R1_Y_BaselineLifecycleAndPortabilityRestrictionsArePreserved()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("r1-y-lifecycle");
            await env.ExecAsync("UPDATE jobs SET tenant_id = 'tenant-x' WHERE id = @j;", ("@j", job));
            var fence = await env.LeaseAsync(job);
            var admit = await env.AdmitAsync(job, fence);

            await env.ExecAsync("""
                INSERT INTO shared_tenant_control_planes (tenant_id, state, active_release, max_concurrent_jobs, max_storage_mb,
                    max_report_sessions, created_at_utc, updated_at_utc)
                VALUES ('tenant-x', 'Suspended', 'r', 1, 1, 1, '2026-01-01', '2026-01-01');
                """);
            Refused(await env.Store.AuthorizeR1Async(admit.AttemptId, new ExecutorProducer("r1", "n#1", null), env.Node), DispatchCodes.TenantInactive);
            Refused(await env.Store.ClaimJobLeaseAsync(job, "owner-a", DispatchTestEnvironment.LeaseUs), DispatchCodes.TenantInactive);

            await env.ExecAsync("UPDATE shared_tenant_control_planes SET state = 'Active' WHERE tenant_id = 'tenant-x';");
            await env.ExecAsync("""
                INSERT INTO tenant_portability_cutovers (tenant_id, operation_id, authority, fence_epoch, source_schedules_enabled,
                    target_schedules_enabled, source_active_executions, updated_at_utc)
                VALUES ('tenant-x', 'cutover-1', 'Target', 1, 0, 1, 0, '2026-01-01');
                """);
            Refused(await env.Store.AuthorizeR1Async(admit.AttemptId, new ExecutorProducer("r1", "n#1", null), env.Node), DispatchCodes.PortabilityFenced);
            Ack(await env.Store.CloseUndeliveredAsync(admit.AttemptId, "FENCED", retryable: false));
            Refused(await env.Store.AdmitAsync(new AdmitRequest(Guid.NewGuid().ToString("N"), "user:alice", "run-now",
                DispatchTestEnvironment.Script, job, "owner-a", fence, await env.GenerationAsync(job)), env.Node), DispatchCodes.PortabilityFenced);
            Assert.Equal(0, await env.EffectCountAsync());
        }

        [Fact]
        public async Task R1_Y_DisabledJobIsRefusedAtAdmissionAndLeaseClaim()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("r1-y-disabled");
            var fence = await env.LeaseAsync(job);
            await env.ExecAsync("UPDATE jobs SET is_enabled = 0 WHERE id = @j;", ("@j", job));
            Refused(await env.Store.AdmitAsync(new AdmitRequest(Guid.NewGuid().ToString("N"), "user:alice", "run-now",
                DispatchTestEnvironment.Script, job, "owner-a", fence, await env.GenerationAsync(job)), env.Node), DispatchCodes.JobDisabled);
            Refused(await env.Store.ClaimJobLeaseAsync(job, "owner-b", DispatchTestEnvironment.LeaseUs), DispatchCodes.JobDisabled);
        }

        [Fact]
        public async Task R1_Y_JoblessOccurrenceRecoveryStillRecoversAfterItsLeaseExpires()
        {
            await using var env = await NewEnvironmentAsync();
            var admitted = await env.Store.AdmitAsync(new AdmitRequest(Guid.NewGuid().ToString("N"), "svc:portal", "adhoc", DispatchTestEnvironment.Script,
                TenantKey: "tenant-a", AdhocKind: "portal-report", OccurrenceLeaseOwner: "owner-a", OccurrenceLeaseUs: DispatchTestEnvironment.LeaseUs), env.Node);
            Ack(admitted);
            Refused(await env.Store.RecoverOccurrenceAsync(admitted.Value!.OccurrenceId), DispatchCodes.LeaseHeld);
            await env.ExecAsync("UPDATE occurrences SET lease_expires_us = 1 WHERE occurrence_id = @o;", ("@o", admitted.Value.OccurrenceId));
            var recovered = await env.Store.RecoverOccurrenceAsync(admitted.Value.OccurrenceId);
            Ack(recovered);
            Assert.Equal(1, recovered.Value);
        }

        /// <summary>
        /// Closure is its own release condition: with every producer retired and accounting
        /// complete but the set not closed, a producer could still be registered, so release is refused.
        /// </summary>
        [Fact]
        public async Task R1_Y_ReleaseIsRefusedUntilTheProducerSetIsClosedEvenWithEveryProducerRetired()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("r1-y-release-needs-closure");
            var fence = await env.LeaseAsync(job);
            var (admit, grant, holdId) = await env.HeldAttemptAsync(job, fence);
            Ack(await env.Store.RecordDispositionAsync(holdId, HoldDisposition.MarkFailed, "op", "r", "op-d"));
            Ack(await env.Store.RetireProducerLocalAsync(grant.ProducerId, "R-a", "reaped"));
            await env.CompleteAccountingAsync(grant.ProducerId);

            Refused(await env.Store.ReleaseAsync(job, new[] { holdId }, "op", "r", "op-r1"), DispatchCodes.ProducersOutstanding);
            Ack(await env.Store.CloseProducerSetAsync(admit.AttemptId));
            Ack(await env.Store.ReleaseAsync(job, new[] { holdId }, "op", "r", "op-r2"));
        }

        [Fact]
        public async Task R1_Y_ProducerRowsAndOpenHoldsAreProtectedFromDeleteAndReplace()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("r1-y-companions");
            var fence = await env.LeaseAsync(job);
            var (admit, grant, holdId) = await env.HeldAttemptAsync(job, fence);

            await Assert.ThrowsAnyAsync<Exception>(() => RawExecAsync(env, "DELETE FROM producers WHERE producer_id = @p;", ("@p", grant.ProducerId)));
            // A second open hold for the attempt is a uniqueness conflict the database refuses.
            await Assert.ThrowsAnyAsync<Exception>(() => RawExecAsync(env, """
                INSERT INTO holds (hold_id, tenant_key, job_id, occurrence_id, attempt_id, reason_code, created_at_us)
                VALUES ('hold-dup', '~unscoped', @j, @o, @a, 'X', 0);
                """, ("@j", job), ("@o", admit.OccurrenceId), ("@a", admit.AttemptId)));
            if (env.Provider.Kind == DispatchProviderKind.Sqlite)
            {
                await Assert.ThrowsAnyAsync<Exception>(() => RawExecAsync(env, """
                    INSERT OR REPLACE INTO holds (hold_id, tenant_key, job_id, occurrence_id, attempt_id, reason_code, created_at_us)
                    VALUES ('hold-dup', '~unscoped', @j, @o, @a, 'X', 0);
                    """, ("@j", job), ("@o", admit.OccurrenceId), ("@a", admit.AttemptId)));
                await Assert.ThrowsAnyAsync<Exception>(() => RawExecAsync(env, """
                    INSERT OR REPLACE INTO producers (producer_id, attempt_id, producer_kind, node_incarnation, local_state, remote_continuation, registered_at_us)
                    VALUES (@p, 'other', 'k', 'n', 'Retired', 'None', 0);
                    """, ("@p", grant.ProducerId)));
            }
            else
            {
                await Assert.ThrowsAnyAsync<Exception>(() => RawExecAsync(env, "TRUNCATE producers;"));
                await Assert.ThrowsAnyAsync<Exception>(() => RawExecAsync(env, "TRUNCATE holds;"));
            }

            Assert.Equal(holdId, await env.TextAsync("SELECT hold_id FROM holds WHERE attempt_id = @a;", ("@a", admit.AttemptId)));
            Assert.Equal(admit.AttemptId, await env.TextAsync("SELECT attempt_id FROM producers WHERE producer_id = @p;", ("@p", grant.ProducerId)));
        }
    }
}
