using System;
using System.Threading.Tasks;
using ETL_SQL.Core.Data;
using ETL_SQL.Orchestrator.Storage.Dispatch;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch;

public abstract partial class DispatchAuthorityConformanceTests
{
    [Fact]
    public async Task PolicyFence_RefusesR1Authorization()
    {
        await using var env = await NewEnvironmentAsync();
        var job = await env.CreateJobAsync("policy-r1");
        var admit = await env.AdmitAsync(job, await env.LeaseAsync(job));
        Ack(await env.Store.FencePolicyAsync(admit.AttemptId));
        Refused(await env.Store.AuthorizeR1Async(admit.AttemptId,
            new ExecutorProducer("r1-executor", "node-a#1", "pid:1"), env.Node), DispatchCodes.PolicyFenced);
        Assert.Equal("Created", await PhaseAsync(env, admit.AttemptId));
    }

    [Theory]
    [InlineData("created")]
    [InlineData("reserved")]
    [InlineData("state")]
    [InlineData("stateless")]
    public async Task PolicyFence_PreventsDeliveryOrHoldsSuccess(string scenario)
    {
        await using var env = await NewEnvironmentAsync();
        await ActivateColdAsync(env);
        var job = await env.CreateJobAsync("snapshot-" + scenario);
        var id = JobId.From(job);
        await env.Legacy.SetJobStateAsync(id, "watermark", "initial");
        var fence = await env.LeaseAsync(job);
        var admit = await env.AdmitAsync(job, fence);
        var snapshot = await env.Legacy.ReadJobStateSnapshotAsync(id);
        Assert.NotNull(snapshot);
        Assert.Equal(1, snapshot.BaseRevision);
        var a = admit.AttemptId;
        var launch = new ColdLaunch(a, admit.AssignmentId, "launch", "owner-a", fence, Binding,
            scenario == "stateless" ? null : new ColdStateBase(job, snapshot.BaseRevision));
        if (scenario == "created")
        {
            Ack(await env.Store.FencePolicyAsync(a));
            Refused(await env.Store.ReserveColdAsync(launch, "node-a#1"), DispatchCodes.PolicyFenced);
            Assert.Equal("Created", await PhaseAsync(env, a));
            return;
        }
        var reservation = await env.Store.ReserveColdAsync(launch, "node-a#1");
        Ack(reservation);
        if (scenario == "reserved") Ack(await env.Store.FencePolicyAsync(a));
        var grant = await env.Store.ConfirmColdDeliveryAsync(launch, reservation.Value!.ReservationId, env.Node);
        if (scenario == "reserved")
        {
            Refused(grant, DispatchCodes.PolicyFenced);
            Assert.Equal("Reserved", await PhaseAsync(env, a));
            return;
        }
        Ack(grant);
        var first = await env.Store.FencePolicyAsync(a);
        Ack(first);
        var duplicate = await env.Store.FencePolicyAsync(a);
        Assert.Equal(DispatchOutcomeKind.Replayed, duplicate.Kind);
        Assert.Equal(first.Value, duplicate.Value);
        for (var replay = 0; replay < 2; replay++)
        {
            var result = await env.Store.RecordTerminalWithStateAsync(a, TerminalEvidenceClass.Tte1Success, "result",
                scenario == "stateless" ? null : Delta(snapshot.BaseRevision, ("watermark", "next")));
            Assert.Equal(replay == 0 ? DispatchOutcomeKind.Acknowledged : DispatchOutcomeKind.Replayed, result.Kind);
            Assert.Equal(AttemptPhases.Ambiguous, result.Value!.Phase);
            Assert.Equal("POLICY_FENCED_AFTER_EFFECTS", await DispositionOfAsync(env, a));
            Assert.Equal(1, await OpenHoldsOfAsync(env, job));
            Assert.Equal("initial", await StateOfAsync(env, job, "watermark"));
            Assert.Equal(1, await RevisionOfAsync(env, job));
        }
    }
}
