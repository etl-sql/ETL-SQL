using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Orchestrator.Storage.Dispatch;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch
{
    /// <summary>this subsystem-B completion outbox.</summary>
    public abstract partial class DispatchAuthorityConformanceTests
    {
        private const string Poller = "portal-poller";

        private static async Task RegisterAsync(DispatchTestEnvironment env, string consumer = Poller) =>
            Ack(await env.Store.RegisterConsumerAsync(consumer));

        private static async Task<CompletionRecord[]> UnackedAsync(DispatchTestEnvironment env, string consumer = Poller)
        {
            var read = await env.Store.ReadUnacknowledgedAsync(consumer);
            Assert.True(read.Kind == DispatchOutcomeKind.Replayed, read + " " + read.Error);
            return read.Value!.ToArray();
        }

        /// <summary>Runs one attempt of the job to a trusted success and returns the attempt ID.</summary>
        private static async Task<string> SucceedAsync(DispatchTestEnvironment env, string job, long fence)
        {
            var admit = await env.AdmitAsync(job, fence);
            var grant = await env.AuthorizeAsync(admit.AttemptId);
            Ack(await env.Store.RecordTerminalAsync(grant.AttemptId, TerminalEvidenceClass.Tte1Success, new string('e', 64)));
            await env.RetireAndCloseAsync(grant.AttemptId, grant.ProducerId);
            return admit.AttemptId;
        }

        [Fact]
        public async Task DdB_TrustedSuccessPublishesOneCompletionInItsResolutionTransaction()
        {
            await using var env = await NewEnvironmentAsync();
            await RegisterAsync(env);
            var job = await env.CreateJobAsync("ddb-outbox-success");
            var fence = await env.LeaseAsync(job);
            var attempt = await SucceedAsync(env, job, fence);

            var unacked = await UnackedAsync(env);
            var completion = Assert.Single(unacked);
            Assert.Equal(attempt, completion.CompletionId);
            Assert.Equal(CompletionStatuses.Success, completion.Status);
            Assert.Equal(job, completion.JobId);
            Assert.Equal("Resolved", await env.TextAsync("SELECT state FROM occurrences WHERE occurrence_id = @o;", ("@o", completion.OccurrenceId)));
        }

        [Fact]
        public async Task DdB_AcknowledgedCompletionIsNotReturnedAndAReplayedAcknowledgementIsHarmless()
        {
            await using var env = await NewEnvironmentAsync();
            await RegisterAsync(env);
            var job = await env.CreateJobAsync("ddb-outbox-ack");
            var fence = await env.LeaseAsync(job);
            var attempt = await SucceedAsync(env, job, fence);

            var first = await env.Store.AcknowledgeAsync(Poller, attempt);
            Ack(first);
            Assert.True(first.Value);
            var replay = await env.Store.AcknowledgeAsync(Poller, attempt);
            Ack(replay);
            Assert.False(replay.Value);
            Assert.Empty(await UnackedAsync(env));
            Assert.Equal(1, await env.CountAsync("SELECT COUNT(*) FROM completion_acks WHERE completion_id = @c;", ("@c", attempt)));
        }

        [Fact]
        public async Task DdB_SelectionIsByAcknowledgementNotByCursor()
        {
            await using var env = await NewEnvironmentAsync();
            await RegisterAsync(env);
            var jobA = await env.CreateJobAsync("ddb-outbox-order-a");
            var jobB = await env.CreateJobAsync("ddb-outbox-order-b");
            var earlier = await SucceedAsync(env, jobA, await env.LeaseAsync(jobA));
            var later = await SucceedAsync(env, jobB, await env.LeaseAsync(jobB));

            // The later completion is handled first: the earlier one must still be delivered.
            Ack(await env.Store.AcknowledgeAsync(Poller, later));
            var unacked = await UnackedAsync(env);
            Assert.Equal(earlier, Assert.Single(unacked).CompletionId);
        }

        [Fact]
        public async Task DdB_ConsumerSeesOnlyCompletionsFromItsRegistrationAndMustBeRegistered()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("ddb-outbox-registration");
            var fence = await env.LeaseAsync(job);
            await SucceedAsync(env, job, fence);

            Refused(await env.Store.ReadUnacknowledgedAsync(Poller), DispatchCodes.ConsumerNotRegistered);
            Refused(await env.Store.AcknowledgeAsync(Poller, "anything"), DispatchCodes.ConsumerNotRegistered);
            await RegisterAsync(env);
            Assert.Empty(await UnackedAsync(env));
            var after = await SucceedAsync(env, job, fence);
            Assert.Equal(after, Assert.Single(await UnackedAsync(env)).CompletionId);
        }

        [Fact]
        public async Task DdB_ClosuresPublishFailureOrCancelledButARetryableClosureWithAttemptsLeftPublishesNothing()
        {
            await using var env = await NewEnvironmentAsync();
            await RegisterAsync(env);
            var retrying = await env.CreateJobAsync("ddb-outbox-retry", maxRetries: 1);
            var retryFence = await env.LeaseAsync(retrying);
            var first = await env.AdmitAsync(retrying, retryFence);
            Ack(await env.Store.CloseUndeliveredAsync(first.AttemptId, "LEASE_LOST", retryable: true));
            Assert.Empty(await UnackedAsync(env));

            var closed = await env.CreateJobAsync("ddb-outbox-closed");
            var closedAttempt = await env.AdmitAsync(closed, await env.LeaseAsync(closed));
            Ack(await env.Store.CloseUndeliveredAsync(closedAttempt.AttemptId, "SCRIPT_MISSING", retryable: false));
            var cancelled = await env.CreateJobAsync("ddb-outbox-cancelled");
            var cancelledAttempt = await env.AdmitAsync(cancelled, await env.LeaseAsync(cancelled));
            Ack(await env.Store.CancelAsync(cancelledAttempt.AttemptId, "operator", "op-cancel"));

            var statuses = (await UnackedAsync(env)).ToDictionary(c => c.CompletionId, c => c.Status);
            Assert.Equal(2, statuses.Count);
            Assert.Equal(CompletionStatuses.Failure, statuses[closedAttempt.AttemptId]);
            Assert.Equal(CompletionStatuses.Cancelled, statuses[cancelledAttempt.AttemptId]);
        }

        [Theory]
        [InlineData("MarkFailed", "RECONCILED_FAILED")]
        [InlineData("CompletedNoState", null)]
        [InlineData("EffectsUnknown", null)]
        public async Task DdB_HeldOutcomePublishesOnlyItsReconciledDisposition(string dispositionName, string? expected)
        {
            var disposition = System.Enum.Parse<HoldDisposition>(dispositionName);
            await using var env = await NewEnvironmentAsync();
            await RegisterAsync(env);
            var job = await env.CreateJobAsync("ddb-outbox-held-" + disposition);
            var fence = await env.LeaseAsync(job);
            var (admit, _, holdId) = await env.HeldAttemptAsync(job, fence);
            Assert.Empty(await UnackedAsync(env));

            Ack(await env.Store.RecordDispositionAsync(holdId, disposition, "operator", "reconciled", "op-disposition"));
            var unacked = await UnackedAsync(env);
            if (expected is null)
            {
                Assert.Empty(unacked);
            }
            else
            {
                var completion = Assert.Single(unacked);
                Assert.Equal(admit.AttemptId, completion.CompletionId);
                Assert.Equal(expected, completion.Status);
            }
        }

        [Fact]
        public void DdB_SupersessionByReconciliationPublishesNothing()
        {
            Assert.Null(DispatchAuthorityStore.CompletionStatusFor("SUPERSEDED_BY_RECONCILIATION"));
            Assert.Null(DispatchAuthorityStore.CompletionStatusFor("CLOSED_UNDELIVERED:SUPERSEDED_BY_RECONCILIATION"));
            Assert.Null(DispatchAuthorityStore.CompletionStatusFor(DispatchAuthorityStore.AmbiguousResolutionPrefix + "RESULT_UNVERIFIED"));
        }

        [Fact]
        public async Task DdB_PruneKeepsCompletionsARegisteredConsumerHasNotAcknowledged()
        {
            await using var env = await NewEnvironmentAsync();
            await RegisterAsync(env);
            await RegisterAsync(env, "audit-exporter");
            var job = await env.CreateJobAsync("ddb-outbox-prune");
            var fence = await env.LeaseAsync(job);
            var attempt = await SucceedAsync(env, job, fence);
            await env.ExecAsync("UPDATE completion_outbox SET retain_until_us = 1;");

            Ack(await env.Store.AcknowledgeAsync(Poller, attempt));
            var kept = await env.Store.PruneCompletionsAsync();
            Ack(kept);
            Assert.Equal(0, kept.Value);

            // Deregistration is explicit and audited; afterwards the other consumer no longer holds the row.
            Refused(await env.Store.DeregisterConsumerAsync("audit-exporter", "", "", "op-dereg"), DispatchCodes.AcknowledgementRequired);
            Ack(await env.Store.DeregisterConsumerAsync("audit-exporter", "operator", "exporter retired", "op-dereg"));
            Assert.Equal(1, await env.CountAsync("SELECT COUNT(*) FROM reconciliation_dispositions WHERE kind = 'OUTBOX-DEREGISTER';"));
            Refused(await env.Store.RegisterConsumerAsync("audit-exporter"), DispatchCodes.ConsumerDeregistered);

            var pruned = await env.Store.PruneCompletionsAsync();
            Ack(pruned);
            Assert.Equal(1, pruned.Value);
            Assert.Equal(0, await env.CountAsync("SELECT COUNT(*) FROM completion_acks;"));
        }

        [Fact]
        public async Task DdB_PruneNeverRemovesACompletionInsideItsRetention()
        {
            await using var env = await NewEnvironmentAsync();
            await RegisterAsync(env);
            var job = await env.CreateJobAsync("ddb-outbox-retention");
            var fence = await env.LeaseAsync(job);
            var attempt = await SucceedAsync(env, job, fence);
            Ack(await env.Store.AcknowledgeAsync(Poller, attempt));

            var pruned = await env.Store.PruneCompletionsAsync();
            Ack(pruned);
            Assert.Equal(0, pruned.Value);
        }

        [Fact]
        public async Task DdB_CrossStoreActiveDelivery_BlocksListingSettlementAndDuplicateSend_AndAllowsAuditedRecoveryAfterSenderLoss()
        {
            await using var env = await NewEnvironmentAsync();
            var storeB = new DispatchAuthorityStore(env.Provider, new FixedStepSchedule(), env.Hooks.Build());
            var coordA = new ColdCompletionSubscriptionCoordinator(env.Store, Poller);
            var coordB = new ColdCompletionSubscriptionCoordinator(storeB, Poller);
            Ack(await coordA.RegisterConsumerAsync());

            var jobA = await env.CreateJobAsync("ddb-outbox-xstore-a");
            var jobB = await env.CreateJobAsync("ddb-outbox-xstore-b");
            var c1 = await SucceedAsync(env, jobA, await env.LeaseAsync(jobA));
            var c2 = await SucceedAsync(env, jobB, await env.LeaseAsync(jobB));

            // (a) Claim-to-send interval: claim c1 on storeA; before any callback runs, storeB MUST
            //     exclude c1 from held listings, refuse settlement, and refuse duplicate send.
            var claimed = await env.Store.ClaimCompletionDeliveryAsync(Poller, c1);
            Ack(claimed);
            Assert.True(claimed.Value.Claimed);
            Assert.Equal("Sending", claimed.Value.State);
            Assert.Empty((await storeB.ListHeldCompletionDeliveriesAsync(null)).Value!);
            Refused(await storeB.SettleHeldCompletionDeliveryAsync(
                Poller, c1, HeldDeliveryResolution.ReleaseForRetry, "op:bob", "premature", "op-x-claim"),
                DispatchCodes.ProducersOutstanding);

            // (b) Active delivery in flight on coordA for c2; coordB on independent storeB sees c1
            //     and c2 as neither held nor deliverable, and cannot settle or duplicate-send either.
            var sent = 0;
            IReadOnlyList<HeldCompletionDelivery>? listedByB = null;
            DispatchOutcome<bool>? settleByB = null;
            var deliverBCount = 0;
            var resA = await coordA.DeliverPendingAsync(async (rec, _) =>
            {
                Assert.Equal(c2, rec.CompletionId);
                sent++;
                listedByB = (await storeB.ListHeldCompletionDeliveriesAsync(null)).Value;
                settleByB = await storeB.SettleHeldCompletionDeliveryAsync(
                    Poller, c2, HeldDeliveryResolution.ReleaseForRetry, "op:bob", "race", "op-x-flight");
                var resB = await coordB.DeliverPendingAsync((_, _) =>
                {
                    deliverBCount++;
                    return Task.FromResult(CompletionDeliveryState.Delivered);
                });
                Assert.Equal(0, resB.Delivered);
                return CompletionDeliveryState.Delivered;
            });

            Assert.Equal(1, sent);
            Assert.Equal(0, deliverBCount);
            Assert.Equal(1, resA.Delivered);
            Assert.Empty(listedByB!);
            Assert.NotNull(settleByB);
            Refused(settleByB, DispatchCodes.ProducersOutstanding);

            // (c1) Proven sender loss via audited attestation on storeB transitions c1 Sending -> Uncertain.
            Refused(await storeB.AttestCompletionDeliverySenderLostAsync(Poller, c1, "", "missing actor", "op-bad-att"),
                DispatchCodes.AcknowledgementRequired);
            Ack(await storeB.AttestCompletionDeliverySenderLostAsync(Poller, c1, "op:alice", "host terminated", "op-att-c1"));
            Assert.Equal("Uncertain", await env.TextAsync(
                "SELECT state FROM notification_deliveries WHERE attempt_id = @a AND notification_id = 'completion-delivery';",
                ("@a", c1)));

            // Late sender cannot overwrite Uncertain back to Sent.
            var lateMark = await env.Store.MarkCompletionDeliveryStateAsync(Poller, c1, "Sent");
            Assert.False(lateMark.Value);
            Assert.Equal("Uncertain", await env.TextAsync(
                "SELECT state FROM notification_deliveries WHERE attempt_id = @a AND notification_id = 'completion-delivery';",
                ("@a", c1)));

            // No automatic replay after Uncertain; listed for operator; audited ReleaseForRetry allows one delivery.
            var noReplay = await coordB.DeliverPendingAsync((_, _) =>
            {
                deliverBCount++;
                return Task.FromResult(CompletionDeliveryState.Delivered);
            });
            Assert.Equal(0, deliverBCount);
            Assert.Equal(0, noReplay.Delivered);
            Assert.Equal(1, noReplay.HeldCount);
            Assert.Equal(c1, Assert.Single((await storeB.ListHeldCompletionDeliveriesAsync(null)).Value!).CompletionId);

            Ack(await storeB.SettleHeldCompletionDeliveryAsync(
                Poller, c1, HeldDeliveryResolution.ReleaseForRetry, "op:alice", "authorized retry", "op-rel-c1"));
            var recovered = await coordB.DeliverPendingAsync((_, _) =>
            {
                deliverBCount++;
                return Task.FromResult(CompletionDeliveryState.Delivered);
            });
            Assert.Equal(1, deliverBCount);
            Assert.Equal(1, recovered.Delivered);
            Assert.Empty((await storeB.ListHeldCompletionDeliveriesAsync(null)).Value!);

            // (c2) Abandonment sweep also recovers orphaned 'Sending' rows without automatic replay.
            var jobC = await env.CreateJobAsync("ddb-outbox-xstore-c");
            var c3 = await SucceedAsync(env, jobC, await env.LeaseAsync(jobC));
            Ack(await env.Store.ClaimCompletionDeliveryAsync(Poller, c3));
            await env.ExecAsync(
                "UPDATE notification_deliveries SET claimed_at_us = 1 WHERE attempt_id = @a AND notification_id = 'completion-delivery';",
                ("@a", c3));
            var swept = await storeB.MarkAbandonedNotificationClaimsAsync(1_000_000, 10);
            Ack(swept);
            Assert.Equal(1, swept.Value);
            Assert.Equal("Uncertain", await env.TextAsync(
                "SELECT state FROM notification_deliveries WHERE attempt_id = @a AND notification_id = 'completion-delivery';",
                ("@a", c3)));
            Assert.Equal(c3, Assert.Single((await storeB.ListHeldCompletionDeliveriesAsync(Poller)).Value!).CompletionId);
        }
    }
}
