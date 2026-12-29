using System;
using System.Threading.Tasks;
using ETL_SQL.Orchestrator.Storage.Dispatch;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch
{
    /// <summary>
    /// durable dispatch reconciliation reads: RC-1 tenant-scoped listing of open holds of both kinds, RC-2 hold
    /// detail without secret values, and RC-6 open-hold metrics with the constant age warning.
    /// </summary>
    public abstract partial class DispatchAuthorityConformanceTests
    {
        private const long HourUs = 3_600_000_000L;

        [Fact]
        public async Task RC1_ListsOpenHoldsOfBothKindsForOneTenantWithFilters()
        {
            await using var env = await NewEnvironmentAsync(activate: false);
            var job = await env.CreateJobAsync("rc1-legacy");
            var other = await env.CreateJobAsync("rc1-other");
            await HistoryAsync(env, job, "rc1-legacy", "RUNNING");
            await HistoryAsync(env, other, "rc1-other", "FAILURE");
            Ack(await env.Store.MigrateLegacyAsync("report-1", Receipt, "operator"));
            Ack(await env.Store.ActivateAsync(ActivationLevels.As1, "test-operator", "activate", new[] { env.NodeAuthority }));
            var held = await env.CreateJobAsync("rc1-dispatch");
            var (_, _, dispatchHold) = await env.HeldAttemptAsync(held, await env.LeaseAsync(held));
            await env.ExecAsync("""
                INSERT INTO legacy_holds (hold_id, tenant_key, job_id, source_history_id, original_status, migration_report_id, created_at_us)
                VALUES ('legacy-tenant-b', 'tenant-b', @j, -1, 'RUNNING', 'report-1', 0);
                """, ("@j", job));
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000;
            await env.ExecAsync("UPDATE legacy_holds SET created_at_us = @old WHERE job_id = @j AND tenant_key = '~unscoped';", ("@old", now - 48 * HourUs), ("@j", job));

            var all = await env.Store.ListOpenHoldsAsync(new HoldFilter(null));
            Assert.Equal(DispatchOutcomeKind.Replayed, all.Kind);
            Assert.Equal(3, all.Value!.Holds.Count);
            Assert.False(all.Value.Truncated);
            Assert.DoesNotContain(all.Value.Holds, h => h.HoldId == "legacy-tenant-b");
            Assert.Contains(all.Value.Holds, h => h.HoldId == dispatchHold && h.Kind == HoldKind.Dispatch && h.Reason == "RESULT_UNVERIFIED");
            Assert.Equal(job, all.Value.Holds[0].JobId);
            Assert.Equal("RUNNING", all.Value.Holds[0].OriginalStatus);

            var byJob = await env.Store.ListOpenHoldsAsync(new HoldFilter(null, JobId: other));
            Assert.Equal("FAILURE", Assert.Single(byJob.Value!.Holds).OriginalStatus);
            var byReason = await env.Store.ListOpenHoldsAsync(new HoldFilter(null, Reason: "LEGACY"));
            Assert.Equal(2, byReason.Value!.Holds.Count);
            Assert.All(byReason.Value.Holds, h => Assert.Equal(HoldKind.Legacy, h.Kind));
            var byAge = await env.Store.ListOpenHoldsAsync(new HoldFilter(null, MinAge: TimeSpan.FromHours(24)));
            Assert.Equal(job, Assert.Single(byAge.Value!.Holds).JobId);
            var page = await env.Store.ListOpenHoldsAsync(new HoldFilter(null, Limit: 2));
            Assert.Equal(2, page.Value!.Holds.Count);
            Assert.True(page.Value.Truncated);
            var tenantB = await env.Store.ListOpenHoldsAsync(new HoldFilter("tenant-b"));
            Assert.Equal("legacy-tenant-b", Assert.Single(tenantB.Value!.Holds).HoldId);
        }

        [Fact]
        public async Task RC2_DetailShowsReferencesNotSecretsAndHidesOtherTenants()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("rc2-dispatch");
            var (admit, _, holdId) = await env.HeldAttemptAsync(job, await env.LeaseAsync(job));
            await env.ExecAsync("INSERT INTO dispatch_evidence (evidence_id, attempt_id, kind, detail, recorded_at_us) VALUES ('ev-1', @a, 'GATEWAY_OUTCOME', 'token=do-not-show', 1);",
                ("@a", admit.AttemptId));
            await env.ExecAsync("INSERT INTO dispatch_receipts (attempt_id, evidence_class, result_sha256, disposition, recorded_at_us) VALUES (@a, 'SIGNED', @d, 'COMPLETED', 1);",
                ("@a", admit.AttemptId), ("@d", new string('b', 64)));
            Ack(await env.Store.RecordDispositionAsync(holdId, HoldDisposition.MarkFailed, "operator", "checked the target", "op-rc2"));

            var detail = await env.Store.ReadHoldDetailAsync(null, holdId);

            Assert.Equal(DispatchOutcomeKind.Replayed, detail.Kind);
            var d = detail.Value!;
            Assert.Equal(HoldKind.Dispatch, d.Kind);
            Assert.Equal(job, d.JobId);
            Assert.Equal(admit.AttemptId, d.AttemptId);
            Assert.Equal(admit.HistoryId, d.HistoryId);
            Assert.Equal("owner-a", d.CreatingNode);
            Assert.True(d.ReceiptPresent);
            Assert.Equal("SIGNED", d.ReceiptEvidenceClass);
            Assert.Equal(new[] { "GATEWAY_OUTCOME:ev-1" }, d.EvidenceReferences);
            Assert.Equal("MarkFailed", d.Disposition);
            Assert.Contains(d.Audit, a => a.Actor == "operator" && a.Reason == "checked the target");
            Assert.DoesNotContain("do-not-show", d.ToString(), StringComparison.Ordinal);

            Refused(await env.Store.ReadHoldDetailAsync("tenant-b", holdId), DispatchCodes.NotFound);
            Refused(await env.Store.ReadHoldDetailAsync(null, "no-such-hold"), DispatchCodes.NotFound);
        }

        [Fact]
        public async Task RC2_LegacyDetailHasNoAttemptOrReceipt()
        {
            await using var env = await NewEnvironmentAsync(activate: false);
            var job = await env.CreateJobAsync("rc2-legacy");
            var row = await HistoryAsync(env, job, "rc2-legacy", "INTERRUPTED");
            Ack(await env.Store.MigrateLegacyAsync("report-1", Receipt, "operator"));
            var holdId = await LegacyHoldOfAsync(env, row);

            var detail = (await env.Store.ReadHoldDetailAsync(null, holdId)).Value!;

            Assert.Equal(HoldKind.Legacy, detail.Kind);
            Assert.Equal(row, detail.HistoryId);
            Assert.Equal("INTERRUPTED", detail.OriginalStatus);
            Assert.Null(detail.AttemptId);
            Assert.Null(detail.CreatingNode);
            Assert.False(detail.ReceiptPresent);
            Assert.Empty(detail.EvidenceReferences);
        }

        [Fact]
        public async Task RC6_MetricsCountBothKindsAndWarnOnlyPastTheConstantAge()
        {
            await using var env = await NewEnvironmentAsync(activate: false);
            var empty = await env.Store.ReadHoldMetricsAsync();
            Assert.Equal(0, empty.Value!.Open);
            Assert.Null(empty.Value.OldestAge);
            Assert.False(empty.Value.Warning);

            var job = await env.CreateJobAsync("rc6");
            await HistoryAsync(env, job, "rc6", "RUNNING");
            await HistoryAsync(env, job, "rc6", "FAILURE");
            Ack(await env.Store.MigrateLegacyAsync("report-1", Receipt, "operator"));
            var fresh = (await env.Store.ReadHoldMetricsAsync()).Value!;
            Assert.Equal(2, fresh.OpenLegacy);
            Assert.False(fresh.Warning);

            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000;
            await env.ExecAsync("UPDATE legacy_holds SET created_at_us = @old WHERE job_id = @j;", ("@old", now - 25 * HourUs), ("@j", job));
            var old = (await env.Store.ReadHoldMetricsAsync()).Value!;
            Assert.True(old.Warning);
            Assert.True(old.OldestAge > DispatchAuthorityStore.OldestHoldWarningAge);
            // The warning changes nothing: holds never expire (RC-8).
            Assert.Equal(2, await LegacyHoldCountAsync(env, job));
        }

        // Restore inventory: the open restored-state quarantines are listed, counted in RC-6, and leave as released.
        [Fact]
        public async Task RESTORE_InventoryListsOpenQuarantinesAndTheMetricsCountThem()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("restore-inventory");
            var fence = await env.LeaseAsync(job);
            await env.AdmitAsync(job, fence);
            Ack(await env.Store.FenceAsync("operator", "restore drill"));
            var interval = (await env.Store.ReadRecoveryIntervalAsync()).Value!;
            Ack(await env.Store.QuarantineRestoredScopeAsync(interval.LastAuthorityUs, interval.FencedAtUs, "operator", "restore drill"));

            var inventory = await env.Store.ReadRestoreInventoryAsync();

            Assert.Equal(DispatchOutcomeKind.Replayed, inventory.Kind);
            Assert.Contains(inventory.Value!.Quarantines, q => q.ScopeKind == QuarantineScopes.Job && q.ScopeId == job);
            Assert.Contains(inventory.Value.Quarantines, q => q.ScopeKind == QuarantineScopes.ClientKeys);
            Assert.All(inventory.Value.Quarantines, q => Assert.Equal(interval.LastAuthorityUs, q.IntervalStartUs));
            var count = inventory.Value.Quarantines.Count;
            Assert.Equal(count, (await env.Store.ReadHoldMetricsAsync()).Value!.OpenRestored);
            var page = await env.Store.ReadRestoreInventoryAsync(limit: 1);
            Assert.Single(page.Value!.Quarantines);
            Assert.Equal(count > 1, page.Value.Truncated);

            Ack(await env.Store.ReleaseQuarantineAsync(QuarantineScopes.Job, job, "operator", "reconciled"));
            Assert.DoesNotContain((await env.Store.ReadRestoreInventoryAsync()).Value!.Quarantines, q => q.ScopeId == job);
            Assert.Equal(count - 1, (await env.Store.ReadHoldMetricsAsync()).Value!.OpenRestored);
        }
    }
}
