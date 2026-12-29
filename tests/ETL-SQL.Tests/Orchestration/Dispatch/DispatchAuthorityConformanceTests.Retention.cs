using System;
using System.Threading.Tasks;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Core.Profiling;
using ETL_SQL.Orchestrator.Storage.Dispatch;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch
{
    /// <summary>
    /// Retention of finished runs. An ordinary run goes as a whole, with its history. Anything that still needs it, or that a
    /// person had to settle, keeps it.
    /// </summary>
    public abstract partial class DispatchAuthorityConformanceTests
    {
        private static readonly TimeSpan Month = TimeSpan.FromDays(30);
        private static readonly string[] RunTables =
            ["dispatch_attempts", "occurrences", "producers", "dispatch_receipts", "dispatch_evidence", "dispatch_reservations", "dispatch_cancels",
             "notification_deliveries", "dispatch_service_operations", "idem_keys", "job_history", "job_statement_metrics", "job_target_write_metrics"];

        /// <summary>One successful run that nothing needs any more, finished long ago.</summary>
        private static async Task<(string Job, long Fence, string Attempt)> OldRunAsync(DispatchTestEnvironment env, string name)
        {
            var job = await env.CreateJobAsync(name);
            var fence = await env.LeaseAsync(job);
            var attempt = await SucceedAsync(env, job, fence);
            await AgeAsync(env);
            return (job, fence, attempt);
        }

        private static async Task AgeAsync(DispatchTestEnvironment env)
        {
            await env.ExecAsync("UPDATE occurrences SET resolved_at_us = 1 WHERE resolved_at_us IS NOT NULL;");
            await env.ExecAsync("DELETE FROM completion_outbox;");
        }

        private static async Task<int> PruneAsync(DispatchTestEnvironment env, int limit = 500)
        {
            var pruned = await env.Store.PruneRunsAsync(Month, limit);
            Ack(pruned);
            return pruned.Value;
        }

        [Fact]
        public async Task Prune_RemovesAnOrdinaryRunWholeWithItsHistory()
        {
            await using var env = await NewEnvironmentAsync();
            var (_, _, attempt) = await OldRunAsync(env, "prune-whole");
            await env.Legacy.SaveJobStatementMetricsAsync(await env.CountAsync("SELECT history_id FROM dispatch_attempts;"),
                [new StatementMetricsPayload { Statement = "s", DurationMs = 1, RowsProcessed = 1 }]);
            Assert.Equal(1, await env.CountAsync("SELECT COUNT(*) FROM job_statement_metrics;"));
            await env.Legacy.SaveJobTargetWriteMetricsAsync(await env.CountAsync("SELECT history_id FROM dispatch_attempts;"),
                [new TargetWriteRunMetric("k", "t", "Table", 1, 0)]);
            Assert.Equal(1, await env.CountAsync("SELECT COUNT(*) FROM job_target_write_metrics;"));
            await env.ExecAsync("INSERT INTO notification_deliveries VALUES (@a, 'n', 'r', 'Sent', 1, 1);", ("@a", attempt));
            await env.ExecAsync("INSERT INTO dispatch_service_operations VALUES (@a, 'op', 'x', 'h', 'Done', NULL, 1, 1);", ("@a", attempt));
            await env.ExecAsync("INSERT INTO dispatch_cancels VALUES (@a, 'user:x', 'op', 1);", ("@a", attempt));
            await env.ExecAsync("INSERT INTO idem_keys SELECT tenant_key, principal_key, 'k', 1, occurrence_id, 'h', 1, 1 FROM occurrences;");

            Assert.Equal(1, await PruneAsync(env));

            foreach (var table in RunTables)
                Assert.True(await env.CountAsync($"SELECT COUNT(*) FROM {table};") == 0, table);
            Assert.Equal(1, await env.CountAsync("SELECT COUNT(*) FROM jobs;"));
            Assert.Equal(0, await PruneAsync(env));
        }

        [Theory]
        [InlineData("recent", "UPDATE occurrences SET resolved_at_us = resolved_at_us + 0;")]
        [InlineData("completion", "INSERT INTO completion_outbox SELECT attempt_id, tenant_key, job_id, occurrence_id, 'SUCCESS', 1, 1 FROM dispatch_attempts;")]
        [InlineData("key without an end", "INSERT INTO idem_keys SELECT tenant_key, principal_key, 'k', 1, occurrence_id, 'h', 1, NULL FROM occurrences;")]
        [InlineData("key still valid", "INSERT INTO idem_keys SELECT tenant_key, principal_key, 'k', 1, occurrence_id, 'h', 1, 9000000000000000000 FROM occurrences;")]
        [InlineData("producers open", "UPDATE dispatch_attempts SET producer_set_closed = 0;")]
        [InlineData("audit not imported", "UPDATE dispatch_attempts SET spool_max_bytes = 1;")]
        [InlineData("audit import failed", "UPDATE dispatch_attempts SET spool_max_bytes = 1, audit_status = 'GAP(import_failed)';")]
        [InlineData("settled hold", "INSERT INTO holds (hold_id, tenant_key, job_id, occurrence_id, attempt_id, reason_code, created_at_us, released_at_us) SELECT 'h', tenant_key, job_id, occurrence_id, attempt_id, 'X', 1, 1 FROM dispatch_attempts;")]
        [InlineData("legacy hold", "INSERT INTO legacy_holds (hold_id, tenant_key, job_id, source_history_id, original_status, migration_report_id, released_at_us, created_at_us) SELECT 'h', tenant_key, job_id, history_id, 'X', 'r', 1, 1 FROM dispatch_attempts;")]
        [InlineData("disposition", "INSERT INTO reconciliation_dispositions (disposition_id, op_id, kind, attempt_id, actor, reason, created_at_us) SELECT 'd', 'o', 'X', attempt_id, 'a', 'r', 1 FROM dispatch_attempts;")]
        [InlineData("delivery uncertain", "INSERT INTO notification_deliveries SELECT attempt_id, 'n', 'r', 'Uncertain', 1, 1 FROM dispatch_attempts;")]
        [InlineData("operation unfinished", "INSERT INTO dispatch_service_operations SELECT attempt_id, 'op', 'x', 'h', 'Claimed', NULL, 1, NULL FROM dispatch_attempts;")]
        [InlineData("job quarantined", "INSERT INTO dispatch_quarantines (quarantine_id, scope_kind, scope_id, reason_code, interval_start_us, interval_end_us, created_at_us) SELECT 'q', 'job', job_id, 'RESTORED_STATE', 1, 1, 1 FROM dispatch_attempts;")]
        [InlineData("run quarantined", "INSERT INTO dispatch_quarantines (quarantine_id, scope_kind, scope_id, reason_code, interval_start_us, interval_end_us, created_at_us) SELECT 'q', 'occurrence', occurrence_id, 'RESTORED_STATE', 1, 1, 1 FROM dispatch_attempts;")]
        [InlineData("outcome unknown", "UPDATE dispatch_attempts SET phase = 'Ambiguous';")]
        [InlineData("result rejected", "UPDATE dispatch_attempts SET phase = 'Rejected';")]
        [InlineData("invariant broken", "UPDATE dispatch_attempts SET phase = 'ClosedUndelivered', close_reason = 'INVARIANT_VIOLATION';")]
        [InlineData("confirmation unknown", "UPDATE dispatch_attempts SET phase = 'ClosedUndelivered', close_reason = 'CONFIRMATION_UNACKNOWLEDGED';")]
        [InlineData("resumed by another run", "INSERT INTO occurrences (occurrence_id, tenant_key, job_id, trigger_kind, principal_key, resume_of_attempt_id, max_attempts, state, created_at_us) SELECT 'next', tenant_key, job_id, 'resume', 'user:x', attempt_id, 1, 'Open', 1 FROM dispatch_attempts;")]
        [InlineData("interval waits for it", "UPDATE jobs SET interval_pending_occurrence = (SELECT occurrence_id FROM occurrences);")]
        public async Task Prune_KeepsARunThatIsStillNeeded(string why, string state)
        {
            await using var env = await NewEnvironmentAsync();
            var (_, _, attempt) = await OldRunAsync(env, "prune-needed");
            await env.ExecAsync(state);
            if (why == "recent") await env.ExecAsync("UPDATE occurrences SET resolved_at_us = @now;", ("@now", await env.NowUsAsync()));

            Assert.Equal(0, await PruneAsync(env));

            Assert.Equal(1, await env.CountAsync("SELECT COUNT(*) FROM job_history h JOIN dispatch_attempts a ON a.history_id = h.id WHERE a.attempt_id = @a;", ("@a", attempt)));
            Assert.Equal(0, await env.CountAsync("SELECT COUNT(*) FROM dispatch_attempts WHERE release_for_delete <> 0;"));
        }

        /// <summary>A person settled this run, so its record is evidence for good.</summary>
        [Fact]
        public async Task Prune_NeverRemovesARunThatWasHeld()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("prune-held");
            var (admit, grant, hold) = await env.HeldAttemptAsync(job, await env.LeaseAsync(job));
            Ack(await env.Store.RecordDispositionAsync(hold, HoldDisposition.MarkFailed, "op", "r", "op-d"));
            await env.RetireAndCloseAsync(admit.AttemptId, grant.ProducerId);
            Ack(await env.Store.ReleaseAsync(job, new[] { hold }, "op", "release", "op-r"));
            await AgeAsync(env);

            Assert.Equal(0, await PruneAsync(env));
            Assert.Equal(1, await env.CountAsync("SELECT COUNT(*) FROM dispatch_attempts;"));
        }

        /// <summary>
        /// An operator who can't find out what a run did says so. That lets the job run again, but claims no result, publishes
        /// nothing, and retires no producer.
        /// </summary>
        [Fact]
        public async Task T10D_EffectsUnknownClaimsNoResultAndStillNeedsTheProducersRetired()
        {
            await using var env = await NewEnvironmentAsync();
            await RegisterAsync(env);
            var job = await env.CreateJobAsync("t10d-unknown");
            var (admit, grant, hold) = await env.HeldAttemptAsync(job, await env.LeaseAsync(job));
            Refused(await env.Store.RecordDispositionAsync(hold, HoldDisposition.EffectsUnknown, "op", " ", "op-d0"), DispatchCodes.AcknowledgementRequired);
            Ack(await env.Store.RecordDispositionAsync(hold, HoldDisposition.EffectsUnknown, "op", "the target is gone", "op-d"));

            Assert.Equal("RECONCILED_EFFECTS_UNKNOWN", await env.TextAsync("SELECT status FROM job_history WHERE id = @h;", ("@h", admit.HistoryId)));
            Assert.Equal("Ambiguous", await env.TextAsync("SELECT original_status FROM dispatch_attempts;"));
            Assert.Equal("the target is gone", await env.TextAsync("SELECT reason FROM reconciliation_dispositions WHERE kind = 'T10-D:EffectsUnknown';"));
            Refused(await env.Store.ReleaseAsync(job, new[] { hold }, "op", "release", "op-r1"), DispatchCodes.ProducersOutstanding);
            await env.RetireAndCloseAsync(admit.AttemptId, grant.ProducerId);
            Ack(await env.Store.ReleaseAsync(job, new[] { hold }, "op", "release", "op-r2"));
            Assert.Empty(await UnackedAsync(env));
        }

        /// <summary>An attempt that is kept keeps the attempts before it, because they explain it.</summary>
        [Fact]
        public async Task Prune_KeepsOrRemovesAllAttemptsOfARunTogether()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("prune-retried", maxRetries: 1);
            var fence = await env.LeaseAsync(job);
            var first = await env.AdmitAsync(job, fence);
            Ack(await env.Store.CloseUndeliveredAsync(first.AttemptId, "LEASE_EXPIRED_SWEPT", retryable: true));
            Ack(await env.Store.CloseProducerSetAsync(first.AttemptId));
            var second = await env.Store.AdmitRetryAsync(first.OccurrenceId, "owner-a", fence, DispatchTestEnvironment.Script, env.Node);
            Ack(second);
            var grant = await env.AuthorizeAsync(second.Value!.AttemptId);
            Ack(await env.Store.RecordTerminalAsync(grant.AttemptId, TerminalEvidenceClass.Tte1Success, new string('e', 64)));
            await AgeAsync(env);

            Assert.Equal(0, await PruneAsync(env)); // The second attempt's producer is not accounted for.
            Assert.Equal(2, await env.CountAsync("SELECT COUNT(*) FROM dispatch_attempts;"));
            await env.RetireAndCloseAsync(grant.AttemptId, grant.ProducerId);
            Assert.Equal(1, await PruneAsync(env));
            Assert.Equal(0, await env.CountAsync("SELECT COUNT(*) FROM dispatch_attempts;"));
            Assert.Equal(0, await env.CountAsync("SELECT COUNT(*) FROM job_history;"));
        }

        [Fact]
        public async Task Prune_RemovesARunWithoutAJobAndOneWhoseJobIsGone()
        {
            await using var env = await NewEnvironmentAsync();
            await OldRunAsync(env, "prune-gone");
            await env.ExecAsync("UPDATE occurrences SET job_id = NULL;");
            await env.ExecAsync("UPDATE dispatch_attempts SET job_id = NULL;");
            await OldRunAsync(env, "prune-dropped");
            await env.ExecAsync("DELETE FROM jobs;");

            Assert.Equal(2, await PruneAsync(env));
            Assert.Equal(0, await env.CountAsync("SELECT COUNT(*) FROM occurrences;"));
        }

        [Fact]
        public async Task Prune_TakesTheOldestFirstAndStopsAtItsLimit()
        {
            await using var env = await NewEnvironmentAsync();
            await OldRunAsync(env, "prune-a");
            var (_, _, newer) = await OldRunAsync(env, "prune-b");
            await env.ExecAsync("UPDATE occurrences SET resolved_at_us = 2 WHERE occurrence_id = (SELECT occurrence_id FROM dispatch_attempts WHERE attempt_id = @a);", ("@a", newer));

            Assert.Equal(1, await PruneAsync(env, limit: 1));
            Assert.Equal(newer, await env.TextAsync("SELECT attempt_id FROM dispatch_attempts;"));
        }

        [Fact]
        public async Task Prune_NeedsAPositiveRetention()
        {
            await using var env = await NewEnvironmentAsync();
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => env.Store.PruneRunsAsync(TimeSpan.Zero));
        }
    }
}
