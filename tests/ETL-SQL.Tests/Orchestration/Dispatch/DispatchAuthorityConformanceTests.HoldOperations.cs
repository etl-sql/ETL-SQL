using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Governance;
using ETL_SQL.Orchestrator.Storage.Dispatch;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch;

/// <summary>What an operator may do about a held job, who may do it, and what evidence it takes.</summary>
public abstract partial class DispatchAuthorityConformanceTests
{
    private sealed class EventSink : ISecurityEventSink
    {
        public List<SecurityEvent> Events { get; } = [];
        public void Emit(SecurityEvent securityEvent)
        {
            lock (Events) Events.Add(securityEvent);
        }
        public IReadOnlyList<(SecurityEventDecision, string)> Seen => [.. Events.Select(e => (e.Decision, e.SanitizedTarget))];
    }

    private static ExecutionIdentity Operator(string name, string? tenant = null) =>
        new() { EffectiveUser = "user:" + name, RealUser = "user:" + name, IsAdmin = false, TenantId = tenant, Roles = [] };

    // The reconciler may settle and release. Only the attester may also vouch that a worker is gone.
    private static bool Permitted(ExecutionIdentity who, string permission) => who.RealUser switch
    {
        "user:attester" => true,
        "user:reconciler" => permission == HoldOperations.ReconcilePermission,
        _ => false
    };

    private static HoldOperations Holds(DispatchTestEnvironment env, ProducerSighting sighting = ProducerSighting.Gone) =>
        new(new DispatchAuthorityStore(env.Provider, new FixedStepSchedule(), env.Hooks.Build()) { ActivityPolicy = HoldOperations.Policy },
            Permitted, (_, _) => Task.FromResult(sighting));

    private static async Task<(string Job, string Hold, string Producer)> HeldAsync(DispatchTestEnvironment env, string name)
    {
        var job = await env.CreateJobAsync(name);
        var fence = await env.LeaseAsync(job);
        var (_, grant, hold) = await env.HeldAttemptAsync(job, fence);
        Ack(await env.Store.ReleaseJobLeaseAsync(job, "owner-a", fence));
        return (job, hold, grant.ProducerId);
    }

    [Fact]
    public async Task HoldOperations_LeadFromAHeldJobToOneThatMayRunAgain()
    {
        await using var env = await NewEnvironmentAsync();
        var (job, hold, producer) = await HeldAsync(env, "ho-whole");
        var holds = Holds(env);
        var (reconciler, attester) = (Operator("reconciler"), Operator("attester"));
        var sink = new EventSink();
        using var events = SecurityEventRuntime.UseSinkForScope(sink);

        Assert.Equal(hold, Assert.Single((await holds.ListAsync(reconciler, jobId: job)).Value!.Holds).HoldId);
        var detail = (await holds.ReadAsync(reconciler, hold)).Value!;
        var open = Assert.Single(detail.Producers);
        Assert.Equal((producer, false, false), (open.ProducerId, open.LocalRetired, open.RemoteSettled));

        Refused(await holds.ReleaseAsync(reconciler, job, [hold], "checked the target", "op-early"), DispatchCodes.HoldNotDisposed);
        Ack(await holds.SettleAsync(reconciler, hold, HoldDisposition.MarkFailed, "the target has no rows", "op-settle"));
        Refused(await holds.ReleaseAsync(reconciler, job, [hold], "checked the target", "op-early-2"), DispatchCodes.ProducersOutstanding);
        Ack(await holds.AttestAsync(attester, hold, producer, RetirementPart.Both, "the node was rebuilt", "I checked that the worker is gone", "op-attest"));
        Assert.All((await holds.ReadAsync(reconciler, hold)).Value!.Producers, p => Assert.True(p.LocalRetired && p.RemoteSettled));
        Ack(await holds.ReleaseAsync(reconciler, job, [hold], "checked the target", "op-release"));

        // The same request again reports the release and changes nothing.
        Assert.Equal(DispatchOutcomeKind.Replayed, (await holds.ReleaseAsync(reconciler, job, [hold], "checked the target", "op-release")).Kind);
        Assert.Empty((await holds.ListAsync(reconciler, jobId: job)).Value!.Holds);
        foreach (var (kind, actor) in new[] { ("T10-D:MarkFailed", "user:reconciler"), ("T10-A:Both", "user:attester"), ("T10-R", "user:reconciler") })
            Assert.Equal(actor, await env.TextAsync("SELECT actor FROM reconciliation_dispositions WHERE kind = @k AND (hold_id = @h OR producer_id = @p);",
                ("@k", kind), ("@h", hold), ("@p", producer)));
        Assert.Equal(3, sink.Events.Count);
        Assert.All(sink.Events, e => Assert.Equal(SecurityEventDecision.Allowed, e.Decision));
        Assert.DoesNotContain(sink.Events, e => e.Reason.Contains("no rows") || e.Reason.Contains("rebuilt"));
        await env.LeaseAsync(job);
    }

    [Fact]
    public async Task HoldOperations_NeedTheirOwnPermissionAndAKnownPerson()
    {
        await using var env = await NewEnvironmentAsync();
        var (job, hold, producer) = await HeldAsync(env, "ho-permission");
        var holds = Holds(env);
        var sink = new EventSink();
        using var events = SecurityEventRuntime.UseSinkForScope(sink);

        Refused(await holds.AttestAsync(Operator("reconciler"), hold, producer, RetirementPart.Both, "r", "a", "op-1"), HoldOperations.NotPermitted);
        foreach (var who in new[] { Operator("passer-by"), null, Operator("") with { RealUser = "\t" } })
        {
            Refused(await holds.ListAsync(who), HoldOperations.NotPermitted);
            Refused(await holds.ReadAsync(who, hold), HoldOperations.NotPermitted);
            Refused(await holds.SettleAsync(who, hold, HoldDisposition.MarkFailed, "r", "op-2"), HoldOperations.NotPermitted);
            Refused(await holds.ReleaseAsync(who, job, [hold], "r", "op-3"), HoldOperations.NotPermitted);
        }
        Assert.Equal(13, sink.Events.Count);
        Assert.All(sink.Events, e => Assert.Equal(SecurityEventDecision.Denied, e.Decision));
        Assert.Null(await env.TextAsync("SELECT disposition FROM holds WHERE hold_id = @h;", ("@h", hold)));
    }

    /// <summary>A hold of another tenant looks like one that does not exist.</summary>
    [Fact]
    public async Task HoldOperations_StayInTheOperatorsTenant()
    {
        await using var env = await NewEnvironmentAsync();
        var (job, hold, producer) = await HeldAsync(env, "ho-tenant");
        var holds = Holds(env);
        var stranger = Operator("attester", "tenant-two");

        Assert.Empty((await holds.ListAsync(stranger)).Value!.Holds);
        Refused(await holds.ReadAsync(stranger, hold), DispatchCodes.NotFound);
        Refused(await holds.SettleAsync(stranger, hold, HoldDisposition.MarkFailed, "r", "op-1"), DispatchCodes.NotFound);
        Refused(await holds.AttestAsync(stranger, hold, producer, RetirementPart.Both, "r", "a", "op-2"), DispatchCodes.NotFound);
        Refused(await holds.ReleaseAsync(stranger, job, [hold], "r", "op-3"), DispatchCodes.NotFound);
    }

    [Fact]
    public async Task HoldOperations_AttestOnlyAProducerOfTheHold()
    {
        await using var env = await NewEnvironmentAsync();
        var (_, hold, _) = await HeldAsync(env, "ho-one");
        var (otherJob, otherHold, otherProducer) = await HeldAsync(env, "ho-two");
        var holds = Holds(env);

        Refused(await holds.AttestAsync(Operator("attester"), hold, otherProducer, RetirementPart.Both, "r", "a", "op-1"), DispatchCodes.NotFound);
        Refused(await holds.ReleaseAsync(Operator("attester"), otherJob, [otherHold, hold], "r", "op-2"), DispatchCodes.NotFound);
    }

    /// <summary>Nobody can vouch against what the host itself sees. That it sees nothing is recorded as such.</summary>
    [Theory]
    [InlineData(nameof(ProducerSighting.Running), false, false)]
    [InlineData(nameof(ProducerSighting.Gone), true, false)]
    [InlineData(nameof(ProducerSighting.Unknown), false, true)]
    public async Task HoldOperations_RefuseToAttestWhileThereAreSignsOfActivity(string sighting, bool leased, bool accepted)
    {
        await using var env = await NewEnvironmentAsync();
        var job = await env.CreateJobAsync("ho-active");
        var fence = await env.LeaseAsync(job);
        var (_, grant, hold) = await env.HeldAttemptAsync(job, fence);
        if (!leased) Ack(await env.Store.ReleaseJobLeaseAsync(job, "owner-a", fence));

        var outcome = await Holds(env, Enum.Parse<ProducerSighting>(sighting)).AttestAsync(Operator("attester"), hold, grant.ProducerId, RetirementPart.Local, "r", "a", "op-1");

        if (accepted)
        {
            Ack(outcome);
            Assert.Contains("producer-handle=absence-of-evidence", await env.TextAsync("SELECT details FROM reconciliation_dispositions WHERE producer_id = @p;", ("@p", grant.ProducerId)));
            return;
        }
        Refused(outcome, DispatchCodes.ActivityObserved);
        Assert.Equal("Active", await env.TextAsync("SELECT local_state FROM producers WHERE producer_id = @p;", ("@p", grant.ProducerId)));
    }
}
