using System;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Orchestrator.Storage.Dispatch;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch
{
    /// <summary>
    /// A worker's service operation is claimed once per <c>(attempt, operation id)</c>, only while its
    /// attempt is live, and always for the tenant, job and principal the parent recorded at admission.
    /// </summary>
    public abstract partial class DispatchAuthorityConformanceTests
    {
        private static readonly string HashA = new('a', 64);
        private static readonly string HashB = new('b', 64);

        private static ServiceOperationRequest Operation(AdmitResult admit, string id = "op-1", string name = "job.disable", string? hash = null) =>
            new(admit.AttemptId, admit.AssignmentId, id, name, hash ?? HashA);

        private static async Task<(AdmitResult Admit, string Job)> RunningAsync(DispatchTestEnvironment env, string name)
        {
            var job = await env.CreateJobAsync(name);
            var admit = await env.AdmitAsync(job, await env.LeaseAsync(job));
            await env.AuthorizeAsync(admit.AttemptId);
            return (admit, job);
        }

        private static Task<long> OperationRowsAsync(DispatchTestEnvironment env) =>
            env.CountAsync("SELECT COUNT(*) FROM dispatch_service_operations;");

        [Fact]
        public async Task SO_TheClaimCarriesTheIdentityRecordedAtAdmission()
        {
            await using var env = await NewEnvironmentAsync();
            var (admit, job) = await RunningAsync(env, "so-identity");

            var claim = await env.Store.ClaimServiceOperationAsync(Operation(admit), env.Node);

            Ack(claim);
            Assert.False(claim.Value!.Recorded);
            Assert.Equal(new ServiceOperationContext(admit.AttemptId, admit.AssignmentId, "op-1", "~unscoped", job, "user:alice"), claim.Value.Context);
        }

        [Theory]
        [InlineData("created", DispatchCodes.WrongPhase)]
        [InlineData("terminal", DispatchCodes.WrongPhase)]
        [InlineData("held", DispatchCodes.WrongPhase)]
        [InlineData("job-held", DispatchCodes.Held)]
        [InlineData("cancelled", DispatchCodes.CancelRecorded)]
        [InlineData("fenced", DispatchCodes.PolicyFenced)]
        [InlineData("lease-expired", DispatchCodes.LeaseNotHeld)]
        [InlineData("lease-taken", DispatchCodes.LeaseNotHeld)]
        [InlineData("job-deleted", DispatchCodes.JobDeleted)]
        [InlineData("suspended", DispatchCodes.Suspended)]
        [InlineData("wrong-assignment", DispatchCodes.WrongTarget)]
        [InlineData("unknown-attempt", DispatchCodes.NotFound)]
        public async Task SO_OnlyALiveAttemptMayClaim(string state, string code)
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("so-live");
            var admit = await env.AdmitAsync(job, await env.LeaseAsync(job));
            if (state != "created") await env.AuthorizeAsync(admit.AttemptId);
            var request = Operation(admit);
            switch (state)
            {
                case "terminal": Ack(await env.Store.RecordTerminalAsync(admit.AttemptId, TerminalEvidenceClass.Tte1Success, HashB)); break;
                case "held": Ack(await env.Store.RecordUnresolvedAsync(admit.AttemptId, "RESULT_UNVERIFIED")); break;
                case "job-held":
                    await env.ExecAsync("""
                        INSERT INTO legacy_holds (hold_id, tenant_key, job_id, source_history_id, original_status, migration_report_id, created_at_us)
                        VALUES ('h1', '~unscoped', @j, 990001, 'RUNNING', 'm1', 1);
                        """, ("@j", job));
                    break;
                case "cancelled": Ack(await env.Store.CancelAsync(admit.AttemptId, "user:bob", "cancel-1")); break;
                case "fenced": Ack(await env.Store.FencePolicyAsync(admit.AttemptId)); break;
                case "lease-expired": await env.ExecAsync("UPDATE jobs SET dd_lease_expires_us = 1 WHERE id = @j;", ("@j", job)); break;
                case "lease-taken": await env.ExecAsync("UPDATE jobs SET lease_owner = 'owner-b', lease_fence_token = lease_fence_token + 1 WHERE id = @j;", ("@j", job)); break;
                case "job-deleted": await env.ExecAsync("UPDATE jobs SET deleted_at_us = 1 WHERE id = @j;", ("@j", job)); break;
                case "suspended": Ack(await env.Store.SuspendAsync("investigation")); break;
                case "wrong-assignment": request = request with { AssignmentId = Guid.NewGuid().ToString("N") }; break;
                case "unknown-attempt": request = request with { AttemptId = Guid.NewGuid().ToString("N") }; break;
            }

            Refused(await env.Store.ClaimServiceOperationAsync(request, env.Node), code);
            Assert.Equal(0, await OperationRowsAsync(env));
        }

        // Disabling a job stops its next run, not the one already running.
        [Fact]
        public async Task SO_DisablingTheJobDoesNotEndTheRunningAttemptsRights()
        {
            await using var env = await NewEnvironmentAsync();
            var (admit, job) = await RunningAsync(env, "so-disabled");
            await env.ExecAsync("UPDATE jobs SET is_enabled = 0 WHERE id = @j;", ("@j", job));
            Ack(await env.Store.ClaimServiceOperationAsync(Operation(admit), env.Node));
        }

        [Fact]
        public async Task SO_ARepeatOfAFinishedOperationReturnsTheRecordedOutcome()
        {
            await using var env = await NewEnvironmentAsync();
            var (admit, _) = await RunningAsync(env, "so-replay");
            Ack(await env.Store.ClaimServiceOperationAsync(Operation(admit), env.Node));
            Ack(await env.Store.CompleteServiceOperationAsync(admit.AttemptId, "op-1", ServiceOperationStates.Succeeded, "{\"disabled\":true}"));

            var repeat = await env.Store.ClaimServiceOperationAsync(Operation(admit), env.Node);

            Assert.Equal(DispatchOutcomeKind.Replayed, repeat.Kind);
            Assert.True(repeat.Value!.Recorded);
            Assert.Equal(ServiceOperationStates.Succeeded, repeat.Value.State);
            Assert.Equal("{\"disabled\":true}", repeat.Value.Result);
        }

        // Replay is an operation too: an attempt that lost its rights learns nothing more.
        [Fact]
        public async Task SO_AFencedAttemptGetsNoRecordedOutcome()
        {
            await using var env = await NewEnvironmentAsync();
            var (admit, _) = await RunningAsync(env, "so-replay-fenced");
            Ack(await env.Store.ClaimServiceOperationAsync(Operation(admit), env.Node));
            Ack(await env.Store.CompleteServiceOperationAsync(admit.AttemptId, "op-1", ServiceOperationStates.Succeeded, "{}"));
            Ack(await env.Store.FencePolicyAsync(admit.AttemptId));
            Refused(await env.Store.ClaimServiceOperationAsync(Operation(admit), env.Node), DispatchCodes.PolicyFenced);
        }

        [Fact]
        public async Task SO_AResultThatWasNotKeptIsNeverProducedAgain()
        {
            await using var env = await NewEnvironmentAsync();
            var (admit, _) = await RunningAsync(env, "so-not-kept");
            Ack(await env.Store.ClaimServiceOperationAsync(Operation(admit), env.Node));
            Ack(await env.Store.CompleteServiceOperationAsync(admit.AttemptId, "op-1", ServiceOperationStates.Succeeded, null));
            Refused(await env.Store.ClaimServiceOperationAsync(Operation(admit), env.Node), DispatchCodes.ServiceResultNotKept);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task SO_AnOperationIdNamesOneRequest(bool finished)
        {
            await using var env = await NewEnvironmentAsync();
            var (admit, _) = await RunningAsync(env, "so-reused");
            Ack(await env.Store.ClaimServiceOperationAsync(Operation(admit), env.Node));
            if (finished) Ack(await env.Store.CompleteServiceOperationAsync(admit.AttemptId, "op-1", ServiceOperationStates.Succeeded, "{}"));

            Refused(await env.Store.ClaimServiceOperationAsync(Operation(admit, hash: HashB), env.Node), DispatchCodes.OperationIdReused);
            Refused(await env.Store.ClaimServiceOperationAsync(Operation(admit, name: "job.delete"), env.Node), DispatchCodes.OperationIdReused);
        }

        // A claim with no recorded outcome may have had its effect: it is reported, never run again.
        [Fact]
        public async Task SO_AnUnfinishedOperationIsNeverRunAgain()
        {
            await using var env = await NewEnvironmentAsync();
            var (admit, _) = await RunningAsync(env, "so-unfinished");
            Ack(await env.Store.ClaimServiceOperationAsync(Operation(admit), env.Node));
            Refused(await env.Store.ClaimServiceOperationAsync(Operation(admit), env.Node), DispatchCodes.ServiceOperationUnresolved);
        }

        [Theory]
        [InlineData(true, DispatchCodes.ServiceOperationUnresolved)]
        [InlineData(false, null)]
        public async Task SO_AnUncertainClaimGrantsNothing(bool committed, string? repeatRefusal)
        {
            await using var env = await NewEnvironmentAsync();
            var (admit, _) = await RunningAsync(env, "so-uncertain");
            env.Hooks.CommitFaultFor = transition => transition == "T-SO" ? (committed ? CommitFault.LoseAcknowledgement : CommitFault.FailWithoutCommit) : CommitFault.None;
            var claim = await env.Store.ClaimServiceOperationAsync(Operation(admit), env.Node);
            env.Hooks.CommitFaultFor = null;

            Assert.Equal(DispatchOutcomeKind.Unknown, claim.Kind);
            Assert.Null(claim.Value);
            var repeat = await env.Store.ClaimServiceOperationAsync(Operation(admit), env.Node);
            if (repeatRefusal is null) Ack(repeat);
            else Refused(repeat, repeatRefusal);
        }

        [Fact]
        public async Task SO_ConcurrentClaimsOfOneOperationGrantItOnce()
        {
            await using var env = await NewEnvironmentAsync();
            var (admit, _) = await RunningAsync(env, "so-concurrent");
            var claims = await Task.WhenAll(Enumerable.Range(0, 6)
                .Select(_ => Task.Run(() => env.Store.ClaimServiceOperationAsync(Operation(admit), env.Node))));
            Assert.Single(claims, c => c.Kind == DispatchOutcomeKind.Acknowledged);
            Assert.Equal(1, await OperationRowsAsync(env));
        }

        // The outcome is evidence of something that happened, so a fence or cancel after the claim does not discard it.
        [Fact]
        public async Task SO_AnOutcomeIsRecordedEvenAfterTheAttemptLostItsRights()
        {
            await using var env = await NewEnvironmentAsync();
            var (admit, _) = await RunningAsync(env, "so-late");
            Ack(await env.Store.ClaimServiceOperationAsync(Operation(admit), env.Node));
            Ack(await env.Store.FencePolicyAsync(admit.AttemptId));
            Ack(await env.Store.CompleteServiceOperationAsync(admit.AttemptId, "op-1", ServiceOperationStates.Failed, null));
            Assert.Equal("Failed", await env.TextAsync("SELECT state FROM dispatch_service_operations WHERE attempt_id = @a;", ("@a", admit.AttemptId)));
        }

        [Fact]
        public async Task SO_ARecordedOutcomeNeverChanges()
        {
            await using var env = await NewEnvironmentAsync();
            var (admit, _) = await RunningAsync(env, "so-final");
            Refused(await env.Store.CompleteServiceOperationAsync(admit.AttemptId, "op-1", ServiceOperationStates.Succeeded, "{}"), DispatchCodes.NotFound);
            Ack(await env.Store.ClaimServiceOperationAsync(Operation(admit), env.Node));
            Ack(await env.Store.CompleteServiceOperationAsync(admit.AttemptId, "op-1", ServiceOperationStates.Succeeded, "{}"));
            Assert.Equal(DispatchOutcomeKind.Replayed,
                (await env.Store.CompleteServiceOperationAsync(admit.AttemptId, "op-1", ServiceOperationStates.Succeeded, "{}")).Kind);
            Refused(await env.Store.CompleteServiceOperationAsync(admit.AttemptId, "op-1", ServiceOperationStates.Failed, null), DispatchCodes.ConflictingEvidence);
            Refused(await env.Store.CompleteServiceOperationAsync(admit.AttemptId, "op-1", ServiceOperationStates.Succeeded, "{\"x\":1}"), DispatchCodes.ConflictingEvidence);
        }

        [Fact]
        public async Task SO_AnAttemptHasABoundedNumberOfOperations()
        {
            await using var env = await NewEnvironmentAsync();
            var (admit, _) = await RunningAsync(env, "so-bounded");
            var store = new DispatchAuthorityStore(env.Provider, new FixedStepSchedule()) { MaximumServiceOperationsPerAttempt = 2 };
            Ack(await store.ClaimServiceOperationAsync(Operation(admit, "op-1"), env.Node));
            Ack(await store.ClaimServiceOperationAsync(Operation(admit, "op-2"), env.Node));
            Refused(await store.ClaimServiceOperationAsync(Operation(admit, "op-3"), env.Node), DispatchCodes.ServiceOperationLimit);
        }

        // Work with no job has its own lease and its own principal.
        [Fact]
        public async Task SO_JoblessWorkClaimsUnderItsOccurrenceLease()
        {
            await using var env = await NewEnvironmentAsync();
            var admitted = await env.Store.AdmitAsync(new AdmitRequest(Guid.NewGuid().ToString("N"), "svc:portal", "adhoc",
                DispatchTestEnvironment.Script, TenantKey: "~unscoped", AdhocKind: "portal-report", AdhocLabel: "report",
                OccurrenceLeaseOwner: "owner-a", OccurrenceLeaseUs: DispatchTestEnvironment.LeaseUs), env.Node);
            Ack(admitted);
            await env.AuthorizeAsync(admitted.Value!.AttemptId);
            var claim = await env.Store.ClaimServiceOperationAsync(Operation(admitted.Value), env.Node);
            Ack(claim);
            Assert.Null(claim.Value!.Context.JobId);
            Assert.Equal("svc:portal", claim.Value.Context.PrincipalKey);

            await env.ExecAsync("UPDATE occurrences SET lease_expires_us = 1 WHERE occurrence_id = @o;", ("@o", admitted.Value.OccurrenceId));
            Refused(await env.Store.ClaimServiceOperationAsync(Operation(admitted.Value, "op-2"), env.Node), DispatchCodes.LeaseNotHeld);
        }

        [Theory]
        [InlineData("", "job.disable", true)]
        [InlineData("op 1", "job.disable", true)]
        [InlineData("op-1", "", true)]
        [InlineData("op-1", "job.disable", false)]
        public async Task SO_AMalformedRequestIsRefusedBeforeTheStore(string id, string name, bool goodHash)
        {
            await using var env = await NewEnvironmentAsync();
            var (admit, _) = await RunningAsync(env, "so-malformed");
            Refused(await env.Store.ClaimServiceOperationAsync(Operation(admit, id, name, goodHash ? HashA : "ABC"), env.Node),
                DispatchCodes.ServiceRequestInvalid);
        }
    }
}
