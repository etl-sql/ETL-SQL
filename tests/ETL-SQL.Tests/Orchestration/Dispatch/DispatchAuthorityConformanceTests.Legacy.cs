using System;
using System.Threading.Tasks;
using ETL_SQL.Orchestrator.Storage.Dispatch;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch
{
    /// <summary>
    /// durable dispatch legacy migration and reconciliation: M-1 backup receipt, the M-2 inventory and
    /// holds taken in one transaction with the schema, the M-3 coverage check, and T10-D/T10-R for legacy holds, single
    /// and in bulk.
    /// </summary>
    public abstract partial class DispatchAuthorityConformanceTests
    {
        private static readonly BackupReceipt Receipt = new("backup-20261216.tar", new string('a', 64), "operator");

        private static async Task<long> HistoryAsync(DispatchTestEnvironment env, string jobId, string jobName, string status, string start = "2026-12-01T00:00:00Z")
        {
            await env.ExecAsync("INSERT INTO job_history (job_id, tenant_id, job_name, start_time, status) VALUES (@j, '', @n, @s, @st);",
                ("@j", jobId), ("@n", jobName), ("@s", start), ("@st", status));
            return await env.CountAsync("SELECT MAX(id) FROM job_history;");
        }

        private static Task<long> LegacyHoldCountAsync(DispatchTestEnvironment env, string? jobId = null) =>
            jobId is null
                ? env.CountAsync("SELECT COUNT(*) FROM legacy_holds;")
                : env.CountAsync("SELECT COUNT(*) FROM legacy_holds WHERE job_id = @j AND released_at_us IS NULL;", ("@j", jobId));

        private static async Task<string> LegacyHoldOfAsync(DispatchTestEnvironment env, long historyId) =>
            (await env.TextAsync("SELECT hold_id FROM legacy_holds WHERE source_history_id = @h;", ("@h", historyId)))!;

        [Fact]
        public async Task MIGRATION_RefusesWithoutAVerifiedBackupReceipt()
        {
            await using var env = await NewEnvironmentAsync(activate: false);
            var job = await env.CreateJobAsync("m1-receipt");
            await HistoryAsync(env, job, "m1-receipt", "RUNNING");

            Refused(await env.Store.MigrateLegacyAsync("report-1", null, "operator"), DispatchCodes.BackupReceiptRequired);
            Refused(await env.Store.MigrateLegacyAsync("report-1", Receipt with { Sha256 = "not-a-digest" }, "operator"), DispatchCodes.BackupReceiptRequired);
            Refused(await env.Store.MigrateLegacyAsync("report-1", Receipt with { VerifiedBy = " " }, "operator"), DispatchCodes.BackupReceiptRequired);
            Assert.Equal(0, await LegacyHoldCountAsync(env));
        }

        [Fact]
        public async Task MIGRATION_RunsOnlyBeforeActivation()
        {
            await using var env = await NewEnvironmentAsync();

            Refused(await env.Store.MigrateLegacyAsync("report-1", Receipt, "operator"), DispatchCodes.MigrationAfterActivation);
        }

        [Fact]
        public async Task MIGRATION_HoldsEveryUnsettledOrStartedFailedRowAndRecordsTheUnattributable()
        {
            await using var env = await NewEnvironmentAsync(activate: false);
            var a = await env.CreateJobAsync("legacy-a");
            var b = await env.CreateJobAsync("legacy-b");
            var gone = await env.CreateJobAsync("legacy-gone");
            await env.ExecAsync("UPDATE jobs SET deleted_at_us = 1 WHERE id = @j;", ("@j", gone));

            var aRunning = await HistoryAsync(env, a, "legacy-a", "RUNNING");
            await HistoryAsync(env, a, "legacy-a", "SUCCESS");
            var aFailed = await HistoryAsync(env, a, "legacy-a", "FAILURE");
            var bCancelled = await HistoryAsync(env, b, "legacy-b", "CANCELLED");
            await HistoryAsync(env, b, "legacy-b", "BLOCKED");
            await HistoryAsync(env, gone, "legacy-gone", "INTERRUPTED");
            var bByName = await HistoryAsync(env, "", "legacy-b", "AMBIGUOUS");
            await HistoryAsync(env, "", "never-a-job", "FAILED");

            var migrated = await env.Store.MigrateLegacyAsync("report-1", Receipt, "operator");

            Ack(migrated);
            Assert.Equal(6, migrated.Value!.Inventoried);
            Assert.Equal(4, migrated.Value.Held);
            Assert.Equal(2, migrated.Value.Unattributable);
            Assert.Equal(2, await LegacyHoldCountAsync(env, a));
            Assert.Equal(2, await LegacyHoldCountAsync(env, b));
            Assert.Equal(b, await env.TextAsync("SELECT job_id FROM legacy_holds WHERE source_history_id = @h;", ("@h", bByName)));
            // Original statuses are kept, in the history and on the hold.
            Assert.Equal("RUNNING", await env.TextAsync("SELECT status FROM job_history WHERE id = @h;", ("@h", aRunning)));
            Assert.Equal("FAILURE", await env.TextAsync("SELECT original_status FROM legacy_holds WHERE source_history_id = @h;", ("@h", aFailed)));
            Assert.Equal("CANCELLED", await env.TextAsync("SELECT original_status FROM legacy_holds WHERE source_history_id = @h;", ("@h", bCancelled)));
            Assert.Equal(2, await env.CountAsync("SELECT COUNT(*) FROM reconciliation_dispositions WHERE kind = 'UNATTRIBUTABLE_RECORDED';"));
            Assert.Equal(0, await env.CountAsync("SELECT COUNT(*) FROM dispatch_attempts;"));

            var coverage = await env.Store.ValidateLegacyCoverageAsync("report-1");
            Assert.Equal(DispatchOutcomeKind.Replayed, coverage.Kind);
            Assert.True(coverage.Value!.Valid);

            var replay = await env.Store.MigrateLegacyAsync("report-1", Receipt, "operator");
            Assert.Equal(DispatchOutcomeKind.Replayed, replay.Kind);
            Assert.Equal(migrated.Value, replay.Value);
            Refused(await env.Store.MigrateLegacyAsync("report-2", Receipt, "operator"), DispatchCodes.AlreadyMigrated);
            Assert.Equal(4, await LegacyHoldCountAsync(env));
        }

        // A crash inside M-2 rolls back every hold and the report; the migration can then run again.
        [Fact]
        public async Task MIGRATION_ACrashInsideTheTransactionLeavesNothing()
        {
            await using var env = await NewEnvironmentAsync(activate: false);
            var job = await env.CreateJobAsync("m2-crash");
            await HistoryAsync(env, job, "m2-crash", "RUNNING");
            env.Hooks.OnPoint = (t, p, _) => t == "M-2" && p == DispatchHookPoint.BeforeCommit
                ? throw new InvalidOperationException("crash inside M-2")
                : Task.CompletedTask;

            var crashed = await env.Store.MigrateLegacyAsync("report-1", Receipt, "operator");

            env.Hooks.OnPoint = null;
            Assert.NotEqual(DispatchOutcomeKind.Acknowledged, crashed.Kind);
            Assert.Equal(0, await LegacyHoldCountAsync(env));
            Assert.Equal(0, await env.CountAsync("SELECT COUNT(*) FROM reconciliation_dispositions WHERE kind = 'MIGRATION-REPORT';"));
            Ack(await env.Store.MigrateLegacyAsync("report-1", Receipt, "operator"));
            Assert.Equal(1, await LegacyHoldCountAsync(env));
        }

        // A crash before M-2 (here, at the lock, before any write) changes nothing.
        [Fact]
        public async Task MIGRATION_ACrashBeforeTheInventoryChangesNothing()
        {
            await using var env = await NewEnvironmentAsync(activate: false);
            var job = await env.CreateJobAsync("m2-before");
            await HistoryAsync(env, job, "m2-before", "RUNNING");
            var dispositions = await env.CountAsync("SELECT COUNT(*) FROM reconciliation_dispositions;");
            env.Hooks.OnPoint = (t, p, _) => t == "M-2" && p == DispatchHookPoint.AfterLock
                ? throw new InvalidOperationException("crash before M-2 writes")
                : Task.CompletedTask;

            var crashed = await env.Store.MigrateLegacyAsync("report-1", Receipt, "operator");

            env.Hooks.OnPoint = null;
            Assert.NotEqual(DispatchOutcomeKind.Acknowledged, crashed.Kind);
            Assert.Equal(0, await LegacyHoldCountAsync(env));
            Assert.Equal(dispositions, await env.CountAsync("SELECT COUNT(*) FROM reconciliation_dispositions;"));
        }

        // A crash after M-2 commits leaves a consistent hold set: coverage is valid and the migration replays.
        [Fact]
        public async Task MIGRATION_ACrashAfterCommitLeavesAConsistentHoldSet()
        {
            await using var env = await NewEnvironmentAsync(activate: false);
            var job = await env.CreateJobAsync("m2-after");
            await HistoryAsync(env, job, "m2-after", "RUNNING");
            await HistoryAsync(env, job, "m2-after", "CANCELLED");
            env.Hooks.OnPoint = (t, p, _) => t == "M-2" && p == DispatchHookPoint.AfterCommit
                ? throw new InvalidOperationException("crash after M-2 commit")
                : Task.CompletedTask;

            await env.Store.MigrateLegacyAsync("report-1", Receipt, "operator");

            env.Hooks.OnPoint = null;
            Assert.Equal(2, await LegacyHoldCountAsync(env, job));
            var coverage = await env.Store.ValidateLegacyCoverageAsync("report-1");
            Assert.True(coverage.Value!.Valid);
            var replay = await env.Store.MigrateLegacyAsync("report-1", Receipt, "operator");
            Assert.Equal(DispatchOutcomeKind.Replayed, replay.Kind);
            Assert.Equal(2, replay.Value!.Held);
        }

        // M-3: a row that appears after M-2 without protection fails coverage, and the problem names it.
        [Fact]
        public async Task COVERAGE_ARowWithoutProtectionFailsValidation()
        {
            await using var env = await NewEnvironmentAsync(activate: false);
            var job = await env.CreateJobAsync("m3-coverage");
            await HistoryAsync(env, job, "m3-coverage", "RUNNING");
            Ack(await env.Store.MigrateLegacyAsync("report-1", Receipt, "operator"));
            var late = await HistoryAsync(env, job, "m3-coverage", "INTERRUPTED");

            Refused(await env.Store.ValidateLegacyCoverageAsync("report-1"), DispatchCodes.MigrationCoverageInvalid);
            var read = await env.Store.ReadLegacyCoverageAsync("report-1");
            Assert.False(read.Value!.Valid);
            Assert.Contains(read.Value.Problems, p => p.Contains($"history {late} ", StringComparison.Ordinal));
            Refused(await env.Store.ValidateLegacyCoverageAsync("report-other"), DispatchCodes.NotFound);
        }

        // M-3: a hold for a row the inventory does not contain (every inventoried row is still protected) fails the count.
        [Fact]
        public async Task COVERAGE_AHoldOutsideTheInventoryFailsTheCount()
        {
            await using var env = await NewEnvironmentAsync(activate: false);
            var job = await env.CreateJobAsync("m3-extra");
            await HistoryAsync(env, job, "m3-extra", "RUNNING");
            var settled = await HistoryAsync(env, job, "m3-extra", "SUCCESS");
            Ack(await env.Store.MigrateLegacyAsync("report-1", Receipt, "operator"));
            await env.ExecAsync("""
                INSERT INTO legacy_holds (hold_id, tenant_key, job_id, source_history_id, original_status, migration_report_id, created_at_us)
                VALUES ('legacy-extra', '~unscoped', @j, @h, 'SUCCESS', 'report-1', 0);
                """, ("@j", job), ("@h", settled));

            Refused(await env.Store.ValidateLegacyCoverageAsync("report-1"), DispatchCodes.MigrationCoverageInvalid);
            var read = await env.Store.ReadLegacyCoverageAsync("report-1");
            Assert.Contains(read.Value!.Problems, p => p.StartsWith("inventory 1 != held 2", StringComparison.Ordinal));
        }

        // Several legacy holds per job: releasing one leaves the job ineligible; releasing the last restores it.
        [Fact]
        public async Task LEGACY_ReleasingOneOfSeveralHoldsLeavesTheJobIneligible()
        {
            await using var env = await NewEnvironmentAsync(activate: false);
            var job = await env.CreateJobAsync("legacy-several");
            var first = await HistoryAsync(env, job, "legacy-several", "RUNNING");
            var second = await HistoryAsync(env, job, "legacy-several", "FAILURE");
            Ack(await env.Store.MigrateLegacyAsync("report-1", Receipt, "operator"));
            var firstHold = await LegacyHoldOfAsync(env, first);
            var secondHold = await LegacyHoldOfAsync(env, second);
            var generation = await env.GenerationAsync(job);

            Refused(await env.Store.ReleaseLegacyAsync(job, new[] { firstHold }, "operator", "checked", "op-r0"), DispatchCodes.HoldNotDisposed);
            Refused(await env.Store.RecordLegacyDispositionAsync(firstHold, HoldDisposition.CompletedPerReceipt, "operator", "checked", "op-d0"),
                DispatchCodes.ReceiptRequired);
            Ack(await env.Store.RecordLegacyDispositionAsync(firstHold, HoldDisposition.MarkFailed, "operator", "checked", "op-d1"));
            var partial = await env.Store.ReleaseLegacyAsync(job, new[] { firstHold }, "operator", "checked", "op-r1");

            Ack(partial);
            Assert.False(partial.Value!.EligibilityRestored);
            Assert.Equal(generation, partial.Value.Generation);
            Assert.Equal(1, await LegacyHoldCountAsync(env, job));
            Assert.Equal("RUNNING", await env.TextAsync("SELECT status FROM job_history WHERE id = @h;", ("@h", first)));

            Ack(await env.Store.RecordLegacyDispositionAsync(secondHold, HoldDisposition.EffectsUnknown, "operator", "checked", "op-d2"));
            Assert.Equal("EffectsUnknown", await env.TextAsync("SELECT disposition FROM legacy_holds WHERE hold_id = @h;", ("@h", secondHold)));
            var last = await env.Store.ReleaseLegacyAsync(job, new[] { secondHold }, "operator", "checked", "op-r2");

            Ack(last);
            Assert.True(last.Value!.EligibilityRestored);
            Assert.Equal(generation + 1, last.Value.Generation);
            var replay = await env.Store.ReleaseLegacyAsync(job, new[] { secondHold }, "operator", "checked", "op-r2");
            Assert.Equal(DispatchOutcomeKind.Replayed, replay.Kind);
            Assert.Equal(last.Value, replay.Value);
            Refused(await env.Store.ReleaseLegacyAsync(job, new[] { secondHold }, "operator", "checked", "op-r3"), DispatchCodes.HoldNotOpen);
        }

        // An open DD hold keeps the job ineligible after its legacy holds are released.
        [Fact]
        public async Task LEGACY_AnOpenDispatchHoldKeepsTheJobIneligible()
        {
            await using var env = await NewEnvironmentAsync(activate: false);
            var job = await env.CreateJobAsync("legacy-and-dd");
            var row = await HistoryAsync(env, job, "legacy-and-dd", "INTERRUPTED");
            Ack(await env.Store.MigrateLegacyAsync("report-1", Receipt, "operator"));
            Ack(await env.Store.ActivateAsync(ActivationLevels.As1, "test-operator", "activate", new[] { env.NodeAuthority }));
            var legacyHold = await LegacyHoldOfAsync(env, row);
            await env.ExecAsync("UPDATE legacy_holds SET disposition = 'MarkFailed' WHERE hold_id = @h;", ("@h", legacyHold));
            await env.ExecAsync("""
                INSERT INTO holds (hold_id, tenant_key, job_id, occurrence_id, attempt_id, reason_code, created_at_us)
                VALUES ('dd-hold-1', '~unscoped', @j, 'occ-x', 'attempt-x', 'TEST', 0);
                """, ("@j", job));

            var released = await env.Store.ReleaseLegacyAsync(job, new[] { legacyHold }, "operator", "checked", "op-r1");

            Ack(released);
            Assert.False(released.Value!.EligibilityRestored);
        }

        [Fact]
        public async Task LEGACY_BulkReconcilesEachListedJobWithOneReason()
        {
            await using var env = await NewEnvironmentAsync(activate: false);
            var a = await env.CreateJobAsync("bulk-a");
            var b = await env.CreateJobAsync("bulk-b");
            var untouched = await env.CreateJobAsync("bulk-untouched");
            await HistoryAsync(env, a, "bulk-a", "RUNNING");
            await HistoryAsync(env, a, "bulk-a", "FAILURE");
            await HistoryAsync(env, b, "bulk-b", "CANCELLED");
            await HistoryAsync(env, untouched, "bulk-untouched", "RUNNING");
            Ack(await env.Store.MigrateLegacyAsync("report-1", Receipt, "operator"));

            var results = await env.Store.ReconcileLegacyBulkAsync(new[] { a, b }, HoldDisposition.MarkFailed, "operator", "upgrade review", "bulk-1");

            Ack(results[a]);
            Ack(results[b]);
            Assert.Equal(2, results[a].Value!.Released);
            Assert.True(results[a].Value!.EligibilityRestored);
            Assert.True(results[b].Value!.EligibilityRestored);
            Assert.Equal(0, await LegacyHoldCountAsync(env, a));
            Assert.Equal(0, await LegacyHoldCountAsync(env, b));
            Assert.Equal(1, await LegacyHoldCountAsync(env, untouched));
            Assert.Equal(3, await env.CountAsync("SELECT COUNT(*) FROM reconciliation_dispositions WHERE kind = 'T10-R-LEGACY' AND reason = 'upgrade review';"));
            Assert.Equal(3, await env.CountAsync("SELECT COUNT(*) FROM reconciliation_dispositions WHERE kind = 'T10-D-LEGACY:MarkFailed';"));

            var replay = await env.Store.ReconcileLegacyBulkAsync(new[] { a, b }, HoldDisposition.MarkFailed, "operator", "upgrade review", "bulk-1");
            Assert.Equal(DispatchOutcomeKind.Replayed, replay[a].Kind);
            Assert.Equal(results[a].Value, replay[a].Value);
            Assert.Equal(3, await env.CountAsync("SELECT COUNT(*) FROM reconciliation_dispositions WHERE kind = 'T10-R-LEGACY';"));
            Refused((await env.Store.ReconcileLegacyBulkAsync(new[] { a }, HoldDisposition.MarkFailed, "operator", "again", "bulk-2"))[a], DispatchCodes.HoldNotOpen);
        }
    }
}
