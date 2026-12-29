using System;
using System.Threading.Tasks;
using ETL_SQL.Core.Data;
using ETL_SQL.Orchestrator.Storage.Dispatch;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch;

public abstract partial class DispatchAuthorityConformanceTests
{
    [Theory]
    [InlineData("commit")]
    [InlineData("wrong-job")]
    [InlineData("stale-at-reserve")]
    [InlineData("stale-at-confirm")]
    [InlineData("omit-at-confirm")]
    [InlineData("replace-at-confirm")]
    [InlineData("changed-after-confirm")]
    public async Task C3_ColdReservationBindsTheParentSnapshot(string scenario)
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
        var stateBase = new ColdStateBase(scenario == "wrong-job" ? "another" : job, snapshot.BaseRevision);
        var launch = new ColdLaunch(admit.AttemptId, admit.AssignmentId, "launch", "owner-a", fence, Binding, stateBase);
        if (scenario == "stale-at-reserve") await env.Legacy.SetJobStateAsync(id, "watermark", "other");
        var reservation = await env.Store.ReserveColdAsync(launch, "node-a#1");
        const string readBase = "SELECT base_state_revision FROM dispatch_attempts WHERE attempt_id = @a;";
        if (scenario is "wrong-job" or "stale-at-reserve")
        {
            Refused(reservation, scenario == "wrong-job" ? DispatchCodes.ReservationInvalid : DispatchCodes.RevisionChanged);
            Assert.Equal("Created", await PhaseAsync(env, admit.AttemptId));
            Assert.Null(await env.TextAsync(readBase, ("@a", admit.AttemptId)));
            return;
        }

        Ack(reservation);
        Assert.Equal(1, await env.CountAsync(readBase, ("@a", admit.AttemptId)));
        if (scenario == "stale-at-confirm") await env.Legacy.SetJobStateAsync(id, "watermark", "other");
        if (scenario == "omit-at-confirm") launch = launch with { StateBase = null };
        if (scenario == "replace-at-confirm") launch = launch with { StateBase = stateBase with { Revision = 2 } };
        var grant = await env.Store.ConfirmColdDeliveryAsync(launch, reservation.Value!.ReservationId, env.Node);
        if (scenario is "stale-at-confirm" or "omit-at-confirm" or "replace-at-confirm")
        {
            Refused(grant, scenario == "stale-at-confirm" ? DispatchCodes.RevisionChanged : DispatchCodes.ReservationInvalid);
            Assert.Equal("Reserved", await PhaseAsync(env, admit.AttemptId));
            return;
        }

        Ack(grant);
        if (scenario == "changed-after-confirm") await env.Legacy.SetJobStateAsync(id, "watermark", "other");
        var terminal = await env.Store.RecordTerminalWithStateAsync(admit.AttemptId,
            TerminalEvidenceClass.Tte1Success, "result", Delta(snapshot.BaseRevision, ("watermark", "next")));
        if (scenario == "changed-after-confirm")
        {
            await AssertStateConflictAsync(env, job, admit.AttemptId, terminal);
            Assert.Equal("other", await StateOfAsync(env, job, "watermark"));
            return;
        }
        Ack(terminal);
        Assert.Equal(AttemptPhases.Succeeded, terminal.Value!.Phase);
        Assert.Equal("next", await StateOfAsync(env, job, "watermark"));
        Assert.Equal(2, await RevisionOfAsync(env, job));
    }
}
