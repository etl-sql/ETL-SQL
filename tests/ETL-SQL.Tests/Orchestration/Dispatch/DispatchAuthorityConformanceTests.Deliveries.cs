using System.Threading.Tasks;
using ETL_SQL.Orchestrator.Storage.Dispatch;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch
{
    /// <summary>Record 42 §2.C: notification delivery is a causal operation, claimed once and never re-sent.</summary>
    public abstract partial class DispatchAuthorityConformanceTests
    {
        private static async Task<string> TerminalAttemptAsync(DispatchTestEnvironment env, string name)
        {
            var job = await env.CreateJobAsync(name);
            var admit = await env.AdmitAsync(job, await env.LeaseAsync(job));
            Ack(await env.Store.CloseUndeliveredAsync(admit.AttemptId, "LAUNCH_FAILED", retryable: false));
            return admit.AttemptId;
        }

        private static Task<string?> DeliveryStateAsync(DispatchTestEnvironment env, string attemptId, string recipient = "ops@example.test") =>
            env.TextAsync("SELECT state FROM notification_deliveries WHERE attempt_id = @a AND notification_id = 'n1' AND recipient = @r;",
                ("@a", attemptId), ("@r", recipient));

        [Theory]
        [InlineData(null)]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ND_ADeliveryIsClaimedOnceAndNeverClaimedAgain(bool? recorded)
        {
            await using var env = await NewEnvironmentAsync();
            var attemptId = await TerminalAttemptAsync(env, "nd-once");
            Ack(await env.Store.ClaimNotificationDeliveryAsync(attemptId, "n1", "ops@example.test", env.Node));
            if (recorded is { } sent) Ack(await env.Store.RecordNotificationDeliveryAsync(attemptId, "n1", "ops@example.test", sent));

            // Whether still claimed, sent or uncertain, a second claim is refused: nothing is re-sent automatically.
            Refused(await env.Store.ClaimNotificationDeliveryAsync(attemptId, "n1", "ops@example.test", env.Node),
                DispatchCodes.DeliveryAlreadyClaimed);
            // Another recipient of the same notification is its own delivery.
            Ack(await env.Store.ClaimNotificationDeliveryAsync(attemptId, "n1", "audit@example.test", env.Node));
        }

        [Fact]
        public async Task ND_OnlyATerminalAttemptHasADeliveryToClaim()
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("nd-running");
            var admit = await env.AdmitAsync(job, await env.LeaseAsync(job));
            Refused(await env.Store.ClaimNotificationDeliveryAsync(admit.AttemptId, "n1", "ops@example.test", env.Node),
                DispatchCodes.AttemptNotTerminal);
        }

        // The claim is a final authorizing transition (42b AST-DD2-08): suspension refuses it.
        [Fact]
        public async Task ND_TheClaimIsRefusedWhileDispatchIsSuspended()
        {
            await using var env = await NewEnvironmentAsync();
            var attemptId = await TerminalAttemptAsync(env, "nd-suspended");
            Ack(await env.Store.SuspendAsync("investigation"));
            Refused(await env.Store.ClaimNotificationDeliveryAsync(attemptId, "n1", "ops@example.test", env.Node), DispatchCodes.Suspended);
            Assert.Null(await DeliveryStateAsync(env, attemptId));
        }

        [Fact]
        public async Task ND_TheClaimIsRefusedBelowAS1()
        {
            await using var env = await NewEnvironmentAsync();
            var attemptId = await TerminalAttemptAsync(env, "nd-as0");
            await env.ExecAsync("UPDATE orchestrator_store_compat SET activation_level = 'AS-0';");
            Refused(await env.Store.ClaimNotificationDeliveryAsync(attemptId, "n1", "ops@example.test", env.Node),
                DispatchCodes.ActivationInsufficient);
        }

        [Fact]
        public async Task ND_AResultIsRecordedOnceAndAConflictingOneChangesNothing()
        {
            await using var env = await NewEnvironmentAsync();
            var attemptId = await TerminalAttemptAsync(env, "nd-record");
            Refused(await env.Store.RecordNotificationDeliveryAsync(attemptId, "n1", "ops@example.test", sent: true), DispatchCodes.NotFound);
            Ack(await env.Store.ClaimNotificationDeliveryAsync(attemptId, "n1", "ops@example.test", env.Node));

            var first = await env.Store.RecordNotificationDeliveryAsync(attemptId, "n1", "ops@example.test", sent: false);
            Ack(first);
            Assert.True(first.Value);
            var repeat = await env.Store.RecordNotificationDeliveryAsync(attemptId, "n1", "ops@example.test", sent: false);
            Ack(repeat);
            Assert.False(repeat.Value);
            Refused(await env.Store.RecordNotificationDeliveryAsync(attemptId, "n1", "ops@example.test", sent: true),
                DispatchCodes.ConflictingEvidence);
            Assert.Equal("Uncertain", await DeliveryStateAsync(env, attemptId));
        }

        // A sender that died while Claimed: its claim becomes Uncertain, and a late confirmation changes nothing.
        [Fact]
        public async Task ND_AnAbandonedClaimBecomesUncertainAndAFreshOneIsLeftAlone()
        {
            await using var env = await NewEnvironmentAsync();
            var abandoned = await TerminalAttemptAsync(env, "nd-abandoned");
            var fresh = await TerminalAttemptAsync(env, "nd-fresh");
            Ack(await env.Store.ClaimNotificationDeliveryAsync(abandoned, "n1", "ops@example.test", env.Node));
            Ack(await env.Store.ClaimNotificationDeliveryAsync(fresh, "n1", "ops@example.test", env.Node));
            await env.ExecAsync("UPDATE notification_deliveries SET claimed_at_us = 1 WHERE attempt_id = @a;", ("@a", abandoned));

            var marked = await env.Store.MarkAbandonedNotificationClaimsAsync(abandonedAfterUs: 60_000_000, limit: 10);

            Ack(marked);
            Assert.Equal(1, marked.Value);
            Assert.Equal("Uncertain", await DeliveryStateAsync(env, abandoned));
            Assert.Equal("Claimed", await DeliveryStateAsync(env, fresh));
            Refused(await env.Store.RecordNotificationDeliveryAsync(abandoned, "n1", "ops@example.test", sent: true),
                DispatchCodes.ConflictingEvidence);
        }
    }
}
