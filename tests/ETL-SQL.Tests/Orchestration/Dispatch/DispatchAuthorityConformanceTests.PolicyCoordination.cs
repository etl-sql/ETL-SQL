using ETL_SQL.Core.Governance;
using ETL_SQL.Orchestrator.Scheduling;
using ETL_SQL.Orchestrator.Storage.Dispatch;

namespace ETL_SQL.Tests.Orchestration.Dispatch;

public abstract partial class DispatchAuthorityConformanceTests
{
    [Theory]
    [InlineData("lost")]
    [InlineData("absent")]
    [InlineData("persistent")]
    public async Task PolicyCoordination_ResolvesUnknownWithoutSkippingOtherAttempts(string scenario)
    {
        await using var env = await NewEnvironmentAsync();
        await ActivateColdAsync(env);
        var (first, launch) = await AdmittedColdAsync(env, "first");
        var (second, other) = await AdmittedColdAsync(env, "second");
        var parent = new EffectiveEnterprisePolicy(true, true, "Live", "v", null, DateTimeOffset.UnixEpoch,
            DateTimeOffset.MaxValue, null, null, new Dictionary<string, string?>())
        { PolicyHash = new string('b', 64) };
        var change = new PolicyChange(DateTimeOffset.UtcNow, true, false, false);
        var gate = new PolicyGate(parent, change, TimeProvider.System);
        var coordinator = new PolicyFenceCoordinator(gate, env.Store, TimeProvider.System);
        var a = gate.Register(first.AttemptId);
        var b = gate.Register(second.AttemptId);
        Assert.Empty(await coordinator.ApplyAsync(parent, change, default));
        int calls = 0;
        env.Hooks.CommitFaultFor = transition =>
        {
            if (transition != "PolicyFence" || ++calls > (scenario == "persistent" ? 2 : 1)) return CommitFault.None;
            return scenario == "lost" ? CommitFault.LoseAcknowledgement : CommitFault.FailWithoutCommit;
        };
        var results = await coordinator.ApplyAsync(parent, change with { Revoked = true }, default);
        env.Hooks.CommitFaultFor = null;
        Assert.False(gate.CanProceed(a));
        Assert.False(gate.CanProceed(b));
        Assert.Equal(2, results.Count);
        var uncertain = Assert.Single(results, item => item.First.Kind == DispatchOutcomeKind.Unknown);
        Assert.Equal(scenario != "persistent", uncertain.Durable);
        Assert.Equal(scenario switch
        {
            "lost" => DispatchOutcomeKind.Replayed,
            "absent" => DispatchOutcomeKind.Acknowledged,
            _ => DispatchOutcomeKind.Unknown
        }, uncertain.Retry!.Kind);
        var sibling = Assert.Single(results, item => item.First.Kind == DispatchOutcomeKind.Acknowledged);
        Assert.True(sibling.Durable);
        Assert.Null(sibling.Retry);
        Assert.NotEqual(uncertain.AttemptId, sibling.AttemptId);
        var recovered = await coordinator.ApplyAsync(parent, change, default);
        Assert.Equal(2, recovered.Count);
        Assert.All(recovered, item => Assert.True(item.Durable));
        Refused(await env.Store.ReserveColdAsync(launch, "node-a#1"), DispatchCodes.PolicyFenced);
        Refused(await env.Store.ReserveColdAsync(other, "node-a#1"), DispatchCodes.PolicyFenced);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SR1_PendingInMemoryPolicyFenceBlocksTerminalSuccessAndStateCommit(bool fenceFailsDurably)
    {
        await using var env = await NewEnvironmentAsync();
        await ActivateColdAsync(env);
        var job = await env.CreateJobAsync(fenceFailsDurably ? "sr1-fenced" : "sr1-control");
        var id = ETL_SQL.Core.Data.JobId.From(job);
        await env.Legacy.SetJobStateAsync(id, "watermark", "initial");
        var fence = await env.LeaseAsync(job);
        var admit = await env.AdmitAsync(job, fence);
        var snapshot = await env.Legacy.ReadJobStateSnapshotAsync(id);
        Assert.NotNull(snapshot);
        var stateBase = new ColdStateBase(job, snapshot.BaseRevision);
        var launch = new ColdLaunch(admit.AttemptId, admit.AssignmentId, "launch", "owner-a", fence, Binding, stateBase);
        var reservation = await env.Store.ReserveColdAsync(launch, "node-a#1");
        Ack(reservation);
        Ack(await env.Store.ConfirmColdDeliveryAsync(launch, reservation.Value!.ReservationId, env.Node));

        var parent = new EffectiveEnterprisePolicy(true, true, "Live", "v", null, DateTimeOffset.UnixEpoch,
            DateTimeOffset.MaxValue, null, null, new Dictionary<string, string?>())
        { PolicyHash = new string('c', 64) };
        var change = new PolicyChange(DateTimeOffset.UtcNow, true, false, false);
        var gate = new PolicyGate(parent, change, TimeProvider.System);
        var coordinator = new PolicyFenceCoordinator(gate, env.Store, TimeProvider.System);
        var reg = gate.Register(admit.AttemptId);

        if (fenceFailsDurably)
        {
            env.Hooks.CommitFaultFor = transition =>
                transition == "PolicyFence" ? CommitFault.FailWithoutCommit : CommitFault.None;
            var results = await coordinator.ApplyAsync(parent, change with { Revoked = true }, default);
            env.Hooks.CommitFaultFor = null;
            var fenced = Assert.Single(results);
            Assert.False(fenced.Durable);
            Assert.False(gate.CanProceed(reg));
            Assert.Null(await env.TextAsync(
                "SELECT policy_fenced_at_us FROM dispatch_attempts WHERE attempt_id = @a;", ("@a", admit.AttemptId)));
        }

        var terminal = await env.Store.RecordTerminalWithStateAsync(admit.AttemptId,
            TerminalEvidenceClass.Tte1Success, "result", Delta(snapshot.BaseRevision, ("watermark", "next")));
        Ack(terminal);

        if (fenceFailsDurably)
        {
            Assert.Equal(AttemptPhases.Ambiguous, terminal.Value!.Phase);
            Assert.True(terminal.Value.Changed);
            Assert.Equal("initial", await StateOfAsync(env, job, "watermark"));
            Assert.Equal(1, await RevisionOfAsync(env, job));
            Assert.NotNull(await env.TextAsync(
                "SELECT policy_fenced_at_us FROM dispatch_attempts WHERE attempt_id = @a;", ("@a", admit.AttemptId)));
            Assert.Equal(DispatchCodes.PolicyFencedAfterEffects, await env.TextAsync(
                "SELECT disposition FROM dispatch_receipts WHERE attempt_id = @a;", ("@a", admit.AttemptId)));
            Assert.Equal(DispatchCodes.PolicyFencedAfterEffects, await env.TextAsync(
                "SELECT reason_code FROM holds WHERE attempt_id = @a;", ("@a", admit.AttemptId)));
        }
        else
        {
            Assert.Equal(AttemptPhases.Succeeded, terminal.Value!.Phase);
            Assert.True(terminal.Value.Changed);
            Assert.Equal("next", await StateOfAsync(env, job, "watermark"));
            Assert.Equal(2, await RevisionOfAsync(env, job));
            Assert.Equal(0, await env.CountAsync(
                "SELECT COUNT(*) FROM holds WHERE attempt_id = @a;", ("@a", admit.AttemptId)));
        }
    }

    [Fact]
    public async Task SR2_NonDurableFenceRaisesSecurityEventAndRetriesUntilStored()
    {
        await using var env = await NewEnvironmentAsync();
        await ActivateColdAsync(env);
        var (admit, launch) = await AdmittedColdAsync(env, "sr2-retry");
        var parent = new EffectiveEnterprisePolicy(true, true, "Live", "v", null, DateTimeOffset.UnixEpoch,
            DateTimeOffset.MaxValue, null, null, new Dictionary<string, string?>())
        { PolicyHash = new string('d', 64) };
        var change = new PolicyChange(DateTimeOffset.UtcNow, true, false, false);
        var gate = new PolicyGate(parent, change, TimeProvider.System);
        var events = new System.Collections.Concurrent.ConcurrentQueue<PolicyFenceCoordinator.NonDurableFenceEvent>();
        await using var coordinator = new PolicyFenceCoordinator(
            gate, env.Store, TimeProvider.System,
            onSecurityEvent: evt => events.Enqueue(evt),
            retryInterval: TimeSpan.FromMilliseconds(50));
        var reg = gate.Register(admit.AttemptId);

        // Fail 3 times (both immediate attempts + at least 1 background retry), then let the retry persist.
        var calls = 0;
        env.Hooks.CommitFaultFor = transition =>
            transition == "PolicyFence" && Interlocked.Increment(ref calls) <= 3
                ? CommitFault.FailWithoutCommit
                : CommitFault.None;

        var results = await coordinator.ApplyAsync(parent, change with { Revoked = true }, CancellationToken.None);
        var result = Assert.Single(results);
        Assert.False(result.Durable);
        Assert.False(gate.CanProceed(reg));

        // Wait for background retry loop to persist the fence and drain pending retries.
        for (var i = 0; i < 100 && coordinator.PendingRetryCount > 0; i++)
            await Task.Delay(50);

        env.Hooks.CommitFaultFor = null;
        Assert.Equal(0, coordinator.PendingRetryCount);
        Assert.True(calls >= 4);
        Assert.True(events.Count >= 3);
        Assert.NotNull(await env.TextAsync(
            "SELECT policy_fenced_at_us FROM dispatch_attempts WHERE attempt_id = @a;", ("@a", admit.AttemptId)));
        Refused(await env.Store.ReserveColdAsync(launch, "node-a#1"), DispatchCodes.PolicyFenced);
    }

    [Fact]
    public async Task SR3_PendingFenceSurvivesParentRestartAndBlocksTerminalSuccess()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "etlsql-sr3-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var journalPath = Path.Combine(tempDir, "pending-fences.json");
        try
        {
            await using var env = await NewEnvironmentAsync();
            await ActivateColdAsync(env);
            var job = await env.CreateJobAsync("sr3-restart");
            var id = ETL_SQL.Core.Data.JobId.From(job);
            await env.Legacy.SetJobStateAsync(id, "watermark", "initial");
            var fence = await env.LeaseAsync(job);
            var admit = await env.AdmitAsync(job, fence);
            var snapshot = await env.Legacy.ReadJobStateSnapshotAsync(id);
            Assert.NotNull(snapshot);
            var stateBase = new ColdStateBase(job, snapshot.BaseRevision);
            var launch = new ColdLaunch(admit.AttemptId, admit.AssignmentId, "launch", "owner-a", fence, Binding, stateBase);
            var reservation = await env.Store.ReserveColdAsync(launch, "node-a#1");
            Ack(reservation);
            Ack(await env.Store.ConfirmColdDeliveryAsync(launch, reservation.Value!.ReservationId, env.Node));

            var parent = new EffectiveEnterprisePolicy(true, true, "Live", "v", null, DateTimeOffset.UnixEpoch,
                DateTimeOffset.MaxValue, null, null, new Dictionary<string, string?>())
            { PolicyHash = new string('e', 64) };
            var change = new PolicyChange(DateTimeOffset.UtcNow, true, false, false);

            // Keep durable fence failing across parent #1 shutdown and parent #2 startup.
            env.Hooks.CommitFaultFor = transition =>
                transition == "PolicyFence" ? CommitFault.FailWithoutCommit : CommitFault.None;

            var gate1 = new PolicyGate(parent, change, TimeProvider.System);
            await using (var coordinator1 = new PolicyFenceCoordinator(
                gate1, env.Store, TimeProvider.System,
                retryInterval: TimeSpan.FromSeconds(5),
                pendingJournalPath: journalPath))
            {
                gate1.Register(admit.AttemptId);
                var results = await coordinator1.ApplyAsync(parent, change with { Revoked = true }, CancellationToken.None);
                Assert.False(Assert.Single(results).Durable);
            }

            Assert.True(File.Exists(journalPath));
            Assert.Null(await env.TextAsync(
                "SELECT policy_fenced_at_us FROM dispatch_attempts WHERE attempt_id = @a;", ("@a", admit.AttemptId)));

            // Restarted parent #2 has a brand-new PolicyGate and loads pending fences from disk.
            var gate2 = new PolicyGate(parent, change, TimeProvider.System);
            await using var coordinator2 = new PolicyFenceCoordinator(
                gate2, env.Store, TimeProvider.System,
                retryInterval: TimeSpan.FromMilliseconds(50),
                pendingJournalPath: journalPath);
            Assert.True(gate2.IsPendingFence(admit.AttemptId));

            var terminal = await env.Store.RecordTerminalWithStateAsync(admit.AttemptId,
                TerminalEvidenceClass.Tte1Success, "result", Delta(snapshot.BaseRevision, ("watermark", "next")));
            Ack(terminal);
            Assert.Equal(AttemptPhases.Ambiguous, terminal.Value!.Phase);
            Assert.Equal("initial", await StateOfAsync(env, job, "watermark"));
            Assert.Equal(1, await RevisionOfAsync(env, job));
            Assert.NotNull(await env.TextAsync(
                "SELECT policy_fenced_at_us FROM dispatch_attempts WHERE attempt_id = @a;", ("@a", admit.AttemptId)));
            Assert.Equal(DispatchCodes.PolicyFencedAfterEffects, await env.TextAsync(
                "SELECT reason_code FROM holds WHERE attempt_id = @a;", ("@a", admit.AttemptId)));

            // Once DB recovers, background retry sees terminal/fenced attempt and clears the journal.
            env.Hooks.CommitFaultFor = null;
            for (var i = 0; i < 100 && coordinator2.PendingRetryCount > 0; i++)
                await Task.Delay(50);

            Assert.Equal(0, coordinator2.PendingRetryCount);
            Assert.False(File.Exists(journalPath));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }
}
