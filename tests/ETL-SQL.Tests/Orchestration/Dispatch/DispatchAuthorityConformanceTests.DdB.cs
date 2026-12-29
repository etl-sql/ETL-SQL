using System.Threading.Tasks;
using ETL_SQL.Orchestrator.Storage.Dispatch;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch
{
    /// <summary>this subsystem-B cases, on both providers.</summary>
    public abstract partial class DispatchAuthorityConformanceTests
    {
        // ---- T1-S withheld grant names the attempt to reconcile ------------------------------------------

        [Fact]
        public async Task DdB_ScheduledClaimWithheldAfterCommitNamesTheClaimedAttempt()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("ddb-t1s-withheld");
            var fence = await env.LeaseAsync(job);
            env.Hooks.FailMarkWriteFor = t => t == "T1-S";
            var claim = await env.Store.ClaimScheduledAsync(new ScheduledClaimRequest(job, "owner-a", fence, DispatchTestEnvironment.Script), env.Node);
            env.Hooks.FailMarkWriteFor = null;

            Assert.Equal(DispatchOutcomeKind.GrantWithheld, claim.Kind);
            Assert.Null(claim.Value);
            var committed = await env.TextAsync("SELECT attempt_id FROM dispatch_attempts WHERE job_id = @j;", ("@j", job));
            Assert.NotNull(committed);
            Assert.Equal(committed, claim.ReconciliationAttemptId);
        }

        // ---- client idempotency keys ------------------------------------------

        private const string Alice = "caller:user:alice";
        private static readonly string RequestA = new('a', 64);
        private static readonly string RequestB = new('b', 64);

        private static ClientIdempotencyKey Key(string key, string request, string principal = Alice, string tenant = "~unscoped", int canon = 1) =>
            new(tenant, principal, key, request, canon);

        private static async Task<DispatchOutcome<KeyedAdmission>> KeyedRunNowAsync(
            DispatchTestEnvironment env, string job, long fence, ClientIdempotencyKey key, string? principal = null) =>
            await env.Store.AdmitKeyedAsync(new AdmitRequest(Guid.NewGuid().ToString("N"), principal ?? key.PrincipalKey, "run-now",
                DispatchTestEnvironment.Script, job, "owner-a", fence, await env.GenerationAsync(job)), key, env.Node);

        private static Task<DispatchOutcome<KeyedAdmission>> KeyedAdhocAsync(DispatchTestEnvironment env, ClientIdempotencyKey key) =>
            env.Store.AdmitKeyedAsync(new AdmitRequest(Guid.NewGuid().ToString("N"), key.PrincipalKey, "adhoc", DispatchTestEnvironment.Script,
                TenantKey: key.TenantKey, AdhocKind: "portal-report", AdhocLabel: "report",
                OccurrenceLeaseOwner: "owner-a", OccurrenceLeaseUs: DispatchTestEnvironment.LeaseUs), key, env.Node);

        /// <summary>Admits under a key, then resolves the occurrence (non-retryable closure) so its key retention starts.</summary>
        private static async Task<KeyedAdmission> KeyedAndResolvedAsync(DispatchTestEnvironment env, string job, long fence, ClientIdempotencyKey key)
        {
            var first = await KeyedRunNowAsync(env, job, fence, key);
            Ack(first);
            Ack(await env.Store.CloseUndeliveredAsync(first.Value!.Admission.AttemptId, "TEST_CLOSED", retryable: false));
            return first.Value;
        }

        private static Task ExpireKeyAsync(DispatchTestEnvironment env, string key) =>
            env.ExecAsync("UPDATE idem_keys SET retain_until_us = 1 WHERE idem_key = @k;", ("@k", key));

        [Fact]
        public async Task DdB_KeyedReplayReturnsRecordedDecisionWithoutSecondOccurrence()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("ddb-key-replay");
            var fence = await env.LeaseAsync(job);
            var first = await KeyedRunNowAsync(env, job, fence, Key("k-replay", RequestA));
            Ack(first);
            var replay = await KeyedRunNowAsync(env, job, fence, Key("k-replay", RequestA));

            Assert.Equal(DispatchOutcomeKind.Replayed, replay.Kind);
            Assert.Equal(first.Value!.Admission, replay.Value!.Admission);
            Assert.Equal(1, replay.Value.Generation);
            Assert.Equal(1, await env.CountAsync("SELECT COUNT(*) FROM occurrences WHERE job_id = @j;", ("@j", job)));
            Assert.Equal(1, await env.CountAsync("SELECT COUNT(*) FROM dispatch_attempts WHERE job_id = @j;", ("@j", job)));
        }

        [Fact]
        public async Task DdB_KeyedReplayOfResolvedOccurrenceReturnsItsResolutionAndNeverReExecutes()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("ddb-key-resolved");
            var fence = await env.LeaseAsync(job);
            var first = await KeyedAndResolvedAsync(env, job, fence, Key("k-resolved", RequestA));
            var replay = await KeyedRunNowAsync(env, job, fence, Key("k-resolved", RequestA));

            Assert.Equal(DispatchOutcomeKind.Replayed, replay.Kind);
            Assert.Equal("Resolved", replay.Value!.OccurrenceState);
            Assert.Equal(AttemptPhases.ClosedUndelivered, replay.Value.LatestPhase);
            Assert.Equal(first.Admission.AttemptId, replay.Value.LatestAttemptId);
            Assert.Equal(1, await env.CountAsync("SELECT COUNT(*) FROM dispatch_attempts WHERE job_id = @j;", ("@j", job)));
        }

        [Fact]
        public async Task DdB_LiveKeyForAnotherRequestOrCanonicalizationIsRefused()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("ddb-key-reuse");
            var fence = await env.LeaseAsync(job);
            Ack(await KeyedRunNowAsync(env, job, fence, Key("k-reuse", RequestA)));

            Refused(await KeyedRunNowAsync(env, job, fence, Key("k-reuse", RequestB)), DispatchCodes.IdempotencyKeyReused);
            Refused(await KeyedRunNowAsync(env, job, fence, Key("k-reuse", RequestA, canon: 2)), DispatchCodes.IdempotencyCanonChanged);
        }

        [Theory]
        [InlineData("")]
        [InlineData("user:alice")]
        [InlineData("service:unverified")]
        [InlineData("caller:service:unverified")]
        [InlineData("caller:user:")]
        [InlineData("svc:")]
        public async Task DdB_KeyWithoutVerifiedCallerOrServiceScopeIsRefused(string principal)
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("ddb-key-principal");
            var fence = await env.LeaseAsync(job);
            Refused(await KeyedRunNowAsync(env, job, fence, Key("k-principal", RequestA, principal)), DispatchCodes.IdempotencyRequiresVerifiedCaller);
            Assert.Equal(0, await env.CountAsync("SELECT COUNT(*) FROM idem_keys;"));
        }

        [Fact]
        public void DdB_LegacyServiceSubjectCannotBecomeAVerifiedCallerKey()
        {
            Assert.Throws<System.ArgumentException>(() => IdempotencyPrincipals.ForVerifiedCaller("service", "unverified"));
            Assert.Equal("svc:portal", IdempotencyPrincipals.ForServiceScope("portal"));
            Assert.True(IdempotencyPrincipals.IsAcceptable(IdempotencyPrincipals.ForVerifiedCaller("user", "alice")));
        }

        [Fact]
        public async Task DdB_KeyMustBelongToTheAdmittingPrincipalAndTenant()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("ddb-key-scope");
            var fence = await env.LeaseAsync(job);
            Refused(await KeyedRunNowAsync(env, job, fence, Key("k-scope", RequestA), principal: "caller:user:bob"), DispatchCodes.IdempotencyScopeMismatch);
            Refused(await KeyedRunNowAsync(env, job, fence, Key("k-scope", RequestA, tenant: "tenant-other")), DispatchCodes.IdempotencyScopeMismatch);
            Assert.Equal(0, await env.CountAsync("SELECT COUNT(*) FROM occurrences WHERE job_id = @j;", ("@j", job)));
        }

        [Fact]
        public async Task DdB_SameKeyUnderTwoPrincipalsNeverCollides()
        {
            await using var env = await NewEnvironmentAsync();
            var alice = await KeyedAdhocAsync(env, Key("k-shared", RequestA));
            var portal = await KeyedAdhocAsync(env, Key("k-shared", RequestA, principal: "svc:portal"));
            Ack(alice);
            Ack(portal);
            Assert.NotEqual(alice.Value!.Admission.OccurrenceId, portal.Value!.Admission.OccurrenceId);
            Assert.Equal(2, await env.CountAsync("SELECT COUNT(*) FROM idem_keys WHERE idem_key = 'k-shared';"));
        }

        [Fact]
        public async Task DdB_KeyRetentionStartsOnlyAtResolution()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("ddb-key-retention");
            var fence = await env.LeaseAsync(job);
            var first = await KeyedRunNowAsync(env, job, fence, Key("k-retain", RequestA));
            Ack(first);
            Assert.Null(await env.TextAsync("SELECT retain_until_us FROM idem_keys WHERE idem_key = 'k-retain';"));

            var before = await env.NowUsAsync();
            Ack(await env.Store.CloseUndeliveredAsync(first.Value!.Admission.AttemptId, "TEST_CLOSED", retryable: false));
            var until = await env.CountAsync("SELECT retain_until_us FROM idem_keys WHERE idem_key = 'k-retain';");
            Assert.InRange(until - DispatchAuthorityStore.KeyRetentionUs, before, await env.NowUsAsync());
        }

        [Fact]
        public async Task DdB_HeldOccurrenceKeepsItsKeyWithoutExpiryUntilRelease()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("ddb-key-held");
            var fence = await env.LeaseAsync(job);
            var keyed = await KeyedRunNowAsync(env, job, fence, Key("k-held", RequestA));
            Ack(keyed);
            var grant = await env.AuthorizeAsync(keyed.Value!.Admission.AttemptId);
            var unresolved = await env.Store.RecordUnresolvedAsync(grant.AttemptId, "TEST_UNRESOLVED");
            Ack(unresolved);
            Assert.Null(await env.TextAsync("SELECT retain_until_us FROM idem_keys WHERE idem_key = 'k-held';"));

            var holdId = (await env.TextAsync("SELECT hold_id FROM holds WHERE attempt_id = @a;", ("@a", grant.AttemptId)))!;
            Ack(await env.Store.RecordDispositionAsync(holdId, HoldDisposition.MarkFailed, "operator", "reconciled", "op-d"));
            Assert.Null(await env.TextAsync("SELECT retain_until_us FROM idem_keys WHERE idem_key = 'k-held';"));
            await env.RetireAndCloseAsync(grant.AttemptId, grant.ProducerId);
            Ack(await env.Store.ReleaseAsync(job, new[] { holdId }, "operator", "released", "op-r"));
            Assert.NotNull(await env.TextAsync("SELECT retain_until_us FROM idem_keys WHERE idem_key = 'k-held';"));
        }

        [Fact]
        public async Task DdB_ExpiredKeyIsReplacedByTheNextGenerationAndANewOccurrence()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("ddb-key-expired");
            var fence = await env.LeaseAsync(job);
            var first = await KeyedAndResolvedAsync(env, job, fence, Key("k-expired", RequestA));
            await ExpireKeyAsync(env, "k-expired");

            var second = await KeyedRunNowAsync(env, job, fence, Key("k-expired", RequestB));
            Ack(second);
            Assert.Equal(2, second.Value!.Generation);
            Assert.NotEqual(first.Admission.OccurrenceId, second.Value.Admission.OccurrenceId);
            Assert.Equal(second.Value.Admission.OccurrenceId, await env.TextAsync("SELECT occurrence_id FROM idem_keys WHERE idem_key = 'k-expired';"));
            Assert.Equal(1, await env.CountAsync("SELECT COUNT(*) FROM idem_keys WHERE idem_key = 'k-expired';"));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task DdB_ExpiredKeyRaceGivesOneMappingAndOneOccurrence(bool sameRequest)
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("ddb-key-race");
            var fence = await env.LeaseAsync(job);
            await KeyedAndResolvedAsync(env, job, fence, Key("k-race", RequestA));
            await ExpireKeyAsync(env, "k-race");

            var firstLocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var paused = 0;
            env.Hooks.OnPoint = async (transition, point, ct) =>
            {
                if (transition == "T1" && point == DispatchHookPoint.AfterLock && System.Threading.Interlocked.Exchange(ref paused, 1) == 0)
                {
                    firstLocked.SetResult();
                    await release.Task;
                }
            };

            var a = Task.Run(() => KeyedRunNowAsync(env, job, fence, Key("k-race", RequestB)));
            await firstLocked.Task.WaitAsync(System.TimeSpan.FromSeconds(30));
            var b = Task.Run(() => KeyedRunNowAsync(env, job, fence, Key("k-race", sameRequest ? RequestB : RequestA)));

            release.SetResult();
            var first = await a;
            var second = await b;
            env.Hooks.OnPoint = null;

            Ack(first);
            if (sameRequest)
            {
                Assert.Equal(DispatchOutcomeKind.Replayed, second.Kind);
                Assert.Equal(first.Value!.Admission, second.Value!.Admission);
            }
            else
            {
                Refused(second, DispatchCodes.IdempotencyKeyReused);
            }

            Assert.Equal(1, await env.CountAsync("SELECT COUNT(*) FROM idem_keys WHERE idem_key = 'k-race';"));
            Assert.Equal(2, await env.CountAsync("SELECT generation FROM idem_keys WHERE idem_key = 'k-race';"));
            Assert.Equal(2, await env.CountAsync("SELECT COUNT(*) FROM occurrences WHERE job_id = @j;", ("@j", job)));
        }

        [Fact]
        public async Task DdB_PruneRemovesOnlyExpiredKeysAndNeverAReplacement()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("ddb-key-prune");
            var fence = await env.LeaseAsync(job);
            await KeyedAndResolvedAsync(env, job, fence, Key("k-old", RequestA));
            await ExpireKeyAsync(env, "k-old");
            await KeyedAndResolvedAsync(env, job, fence, Key("k-live", RequestA));
            Ack(await KeyedAdhocAsync(env, Key("k-open", RequestA)));

            var pruned = await env.Store.PruneExpiredKeysAsync();
            Ack(pruned);
            Assert.Equal(1, pruned.Value);
            Assert.Equal(0, await env.CountAsync("SELECT COUNT(*) FROM idem_keys WHERE idem_key = 'k-old';"));
            Assert.Equal(2, await env.CountAsync("SELECT COUNT(*) FROM idem_keys WHERE idem_key IN ('k-live', 'k-open');"));
        }
    }
}
