using System;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Orchestrator.Storage.Dispatch;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch
{
    /// <summary>
    /// Record 42c §3 (offline recovery) and 42b §3 AST-DD2-09 item 4: the fence withdraws authority and lists what was
    /// outstanding; the quarantine keeps everything that could have been active in the loss interval from starting again
    /// until it is reconciled and released.
    /// </summary>
    public abstract partial class DispatchAuthorityConformanceTests
    {
        private static long NowUs() => (DateTime.UtcNow.Ticks - DateTime.UnixEpoch.Ticks) / 10;

        private static Task ReactivateAsync(DispatchTestEnvironment env) =>
            env.Store.ActivateAsync(ActivationLevels.As1, "test-operator", "recovered", new[] { env.NodeAuthority });

        private static async Task<string> QuietJobAsync(DispatchTestEnvironment env, string name)
        {
            var job = await env.CreateJobAsync(name);
            await env.ExecAsync("UPDATE jobs SET next_run = '2999-01-01T00:00:00.0000000Z' WHERE id = @j;", ("@j", job));
            return job;
        }

        [Fact]
        public async Task FENCE_WithdrawsAuthorityAndListsWhatWasOutstanding()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("fence-inflight");
            var admit = await env.AdmitAsync(job, await env.LeaseAsync(job));
            var grant = await env.AuthorizeAsync(admit.AttemptId);
            var other = await QuietJobAsync(env, "fence-other");
            var before = await env.CountAsync("SELECT authority_generation FROM orchestrator_store_compat WHERE id = 1;");

            var fence = await env.Store.FenceAsync("operator", "storage replacement");

            Ack(fence);
            Assert.Equal(before + 1, fence.Value!.Generation);
            Assert.Equal(before + 1, await env.CountAsync("SELECT authority_generation FROM orchestrator_store_compat WHERE id = 1;"));
            Assert.NotEqual(fence.Value.Generation, env.NodeAuthority.ReadActivation().Value!.Generation);
            Assert.Contains(fence.Value!.Outstanding, o => o.Kind == "attempt" && o.Id == admit.AttemptId);
            Assert.Contains(fence.Value.Outstanding, o => o.Kind.StartsWith("producer:", StringComparison.Ordinal) && o.Id == grant.ProducerId);
            Assert.Equal("1", await env.TextAsync("SELECT dispatch_suspended FROM orchestrator_store_compat WHERE id = 1;"));
            // Every node's activation record is now behind the store's generation, even one nobody could delete.
            var refused = await env.Store.ClaimScheduledAsync(new ScheduledClaimRequest(other, "owner-a", await env.LeaseAsync(other), DispatchTestEnvironment.Script), env.Node);
            Assert.Equal(DispatchOutcomeKind.Refused, refused.Kind);
            Assert.Equal(1, await env.CountAsync("SELECT COUNT(*) FROM reconciliation_dispositions WHERE kind = 'FENCE';"));
        }

        // Step 1 on the nodes: the activation record is removed, so the node refuses until reprovisioned.
        [Fact]
        public async Task FENCE_RemovesEachNodesActivationRecordAndReportsWhatItCouldNotReach()
        {
            await using var env = await NewEnvironmentAsync();
            Assert.Equal(NodeFileState.Valid, env.NodeAuthority.ReadActivation().State);
            // A node directory that is really a file: its record cannot be reached, as on a lost host's share.
            var blocked = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dd-node-file-" + Guid.NewGuid().ToString("N"));
            await System.IO.File.WriteAllTextAsync(blocked, "not a directory");
            var lost = new NodeAuthorityStore(blocked, TimeSpan.FromSeconds(1));

            var report = await DispatchRecoveryTools.FenceAsync(env.Store, new[] { ("node-a", env.NodeAuthority), ("node-lost", lost) }, "operator", "replace");

            Ack(report);
            Assert.Equal(new[] { "node-a" }, report.Value!.Cleared);
            Assert.Single(report.Value.Unreachable, u => u.StartsWith("node-lost: ", StringComparison.Ordinal));
            Assert.NotEqual(NodeFileState.Valid, env.NodeAuthority.ReadActivation().State);
            System.IO.File.Delete(blocked);
        }

        // Step 4: the interval runs from the last authority record to the fence; with no fence it cannot be bounded.
        [Fact]
        public async Task RECOVERY_TheIntervalRunsFromTheLastAuthorityRecordToTheFence()
        {
            await using var env = await NewEnvironmentAsync();
            Refused(await env.Store.ReadRecoveryIntervalAsync(), DispatchCodes.IntervalInvalid);
            var job = await QuietJobAsync(env, "recovery-interval");
            var admit = await env.AdmitAsync(job, await env.LeaseAsync(job));
            var admittedAt = await env.CountAsync("SELECT created_at_us FROM dispatch_attempts WHERE attempt_id = @a;", ("@a", admit.AttemptId));
            var fence = await env.Store.FenceAsync("operator", "restore");

            var interval = await env.Store.ReadRecoveryIntervalAsync();

            Assert.Equal(DispatchOutcomeKind.Replayed, interval.Kind);
            Assert.Equal(admittedAt, interval.Value!.LastAuthorityUs);
            Assert.Equal(fence.Value!.FencedAtUs, interval.Value.FencedAtUs);
            Ack(await env.Store.QuarantineRestoredScopeAsync(interval.Value.LastAuthorityUs, interval.Value.FencedAtUs,
                "operator", "restore"));
        }

        [Fact]
        public async Task QUARANTINE_IsRefusedUnlessDispatchIsSuspendedAndTheIntervalIsBounded()
        {
            await using var env = await NewEnvironmentAsync();
            var now = NowUs();

            Refused(await env.Store.QuarantineRestoredScopeAsync(now - 60_000_000, now - 1_000_000, "operator", "restore"), DispatchCodes.NotSuspended);
            Ack(await env.Store.FenceAsync("operator", "restore"));
            Refused(await env.Store.QuarantineRestoredScopeAsync(now, now - 1_000_000, "operator", "restore"), DispatchCodes.IntervalInvalid);
            Refused(await env.Store.QuarantineRestoredScopeAsync(now - 1_000_000, now + 3_600_000_000, "operator", "restore"), DispatchCodes.IntervalInvalid);
            Refused(await env.Store.QuarantineRestoredScopeAsync(now - 1_000_000, now - 1, "operator", ""), DispatchCodes.AcknowledgementRequired);
            Assert.Equal(0, await env.CountAsync("SELECT COUNT(*) FROM dispatch_quarantines;"));
        }

        [Fact]
        public async Task QUARANTINE_HoldsAJobActiveInTheIntervalAndLeavesAQuietOne()
        {
            await using var env = await NewEnvironmentAsync();
            var start = NowUs() - 60_000_000;
            var active = await QuietJobAsync(env, "quarantine-active");
            var quiet = await QuietJobAsync(env, "quarantine-quiet");
            var admit = await env.AdmitAsync(active, await env.LeaseAsync(active));
            Ack(await env.Store.CloseUndeliveredAsync(admit.AttemptId, "LAUNCH_FAILED", retryable: false));
            Ack(await env.Store.FenceAsync("operator", "restore"));

            var report = await env.Store.QuarantineRestoredScopeAsync(start, NowUs() - 1_000_000, "operator", "restore");
            await ReactivateAsync(env);

            Ack(report);
            Assert.Contains(active, report.Value!.Jobs);
            Assert.DoesNotContain(quiet, report.Value.Jobs);
            Refused(await env.Store.ClaimJobLeaseAsync(active, "owner-b", DispatchTestEnvironment.LeaseUs), DispatchCodes.AuthorityRecovery);
            Ack(await env.Store.ClaimJobLeaseAsync(quiet, "owner-b", DispatchTestEnvironment.LeaseUs));

            Ack(await env.Store.ReleaseQuarantineAsync(QuarantineScopes.Job, active, "operator", "reconciled"));
            Refused(await env.Store.ReleaseQuarantineAsync(QuarantineScopes.Job, active, "operator", "again"), DispatchCodes.NotFound);
            Assert.NotEqual(DispatchCodes.AuthorityRecovery, (await env.Store.ClaimJobLeaseAsync(active, "owner-b", DispatchTestEnvironment.LeaseUs)).Code);
        }

        // An attempt admitted before the fence is already refused after reactivation (its activation changed); a new
        // attempt for a quarantined jobless occurrence is refused by the quarantine.
        [Fact]
        public async Task QUARANTINE_AJoblessOccurrenceFromTheIntervalIsNotRetried()
        {
            await using var env = await NewEnvironmentAsync();
            var start = NowUs() - 60_000_000;
            var admitted = await env.Store.AdmitAsync(new AdmitRequest(Guid.NewGuid().ToString("N"), "user:alice", "adhoc",
                DispatchTestEnvironment.Script, TenantKey: "tenant-a", AdhocKind: "portal-report",
                OccurrenceLeaseOwner: "owner-a", OccurrenceLeaseUs: DispatchTestEnvironment.LeaseUs), env.Node);
            Ack(admitted);
            await env.ExecAsync("UPDATE occurrences SET max_attempts = 3 WHERE occurrence_id = @o;", ("@o", admitted.Value!.OccurrenceId));
            Ack(await env.Store.CloseUndeliveredAsync(admitted.Value.AttemptId, "LAUNCH_FAILED", retryable: true));
            Ack(await env.Store.FenceAsync("operator", "restore"));
            var report = await env.Store.QuarantineRestoredScopeAsync(start, NowUs() - 1_000_000, "operator", "restore");
            await ReactivateAsync(env);

            Assert.Contains(admitted.Value.OccurrenceId, report.Value!.Occurrences);
            Refused(await env.Store.AdmitRetryAsync(admitted.Value.OccurrenceId, "owner-a", null, DispatchTestEnvironment.Script, env.Node),
                DispatchCodes.AuthorityRecovery);
            Ack(await env.Store.ReleaseQuarantineAsync(QuarantineScopes.Occurrence, admitted.Value.OccurrenceId, "operator", "reconciled"));
            Ack(await env.Store.AdmitRetryAsync(admitted.Value.OccurrenceId, "owner-a", null, DispatchTestEnvironment.Script, env.Node));
        }

        // A key absent from a restored store may have been admitted on the lost primary: refused until released.
        [Fact]
        public async Task QUARANTINE_AnAbsentClientKeyIsRefusedUntilReleased()
        {
            await using var env = await NewEnvironmentAsync();
            Ack(await env.Store.FenceAsync("operator", "restore"));
            Ack(await env.Store.QuarantineRestoredScopeAsync(NowUs() - 60_000_000, NowUs() - 1_000_000, "operator", "restore"));
            await ReactivateAsync(env);

            Refused(await KeyedAdhocAsync(env, Key("k-restore", RequestA, tenant: "tenant-a")), DispatchCodes.AuthorityRecovery);

            Ack(await env.Store.ReleaseQuarantineAsync(QuarantineScopes.ClientKeys, QuarantineScopes.AllTenants, "operator", "reconciled"));
            Ack(await KeyedAdhocAsync(env, Key("k-restore", RequestA, tenant: "tenant-a")));
        }
    }
}
