using ETL_SQL.Core.Governance;
using ETL_SQL.Orchestrator.Scheduling;
using ETL_SQL.Orchestrator.Storage.Dispatch;

namespace ETL_SQL.Tests.Orchestration.Dispatch;

public abstract partial class DispatchAuthorityConformanceTests
{
    [Theory]
    [InlineData("valid")]
    [InlineData("other-attempt")]
    [InlineData("generation")]
    [InlineData("hash")]
    [InlineData("omit")]
    [InlineData("revoked")]
    [InlineData("retired")]
    [InlineData("copy")]
    public async Task PolicyBinding_ReservationAndConfirmationAgree(string scenario)
    {
        await using var env = await NewEnvironmentAsync();
        await ActivateColdAsync(env);
        var (admit, launch) = await AdmittedColdAsync(env, "binding-" + scenario);
        var policy = new EffectiveEnterprisePolicy(true, true, "Live", "v1", null, DateTimeOffset.UnixEpoch,
            DateTimeOffset.MaxValue, null, null, new Dictionary<string, string?>())
        { PolicyHash = new string('a', 64) };
        var gate = new PolicyGate(policy, new PolicyChange(DateTimeOffset.UnixEpoch, true, false, false), TimeProvider.System);
        var registration = gate.Register(scenario == "other-attempt" ? "other" : admit.AttemptId);
        launch = launch with { Policy = registration };
        var reserved = await env.Store.ReserveColdAsync(launch, "node-a#1");
        if (scenario == "other-attempt")
        {
            Refused(reserved, DispatchCodes.ReservationInvalid);
            Assert.Equal("Created", await PhaseAsync(env, admit.AttemptId));
            return;
        }

        Ack(reserved);
        Assert.Equal(1, await env.CountAsync(
            "SELECT policy_generation FROM dispatch_attempts WHERE attempt_id = @a AND policy_hash = @h;",
            ("@a", admit.AttemptId), ("@h", policy.PolicyHash)));
        if (scenario == "revoked") gate.Apply(policy, new PolicyChange(DateTimeOffset.UnixEpoch, true, true, false));
        if (scenario == "retired") gate.Retire(registration);
        var other = new PolicyGate(policy with { PolicyHash = new string('b', 64) },
            new PolicyChange(DateTimeOffset.UnixEpoch, true, false, false), TimeProvider.System);

        if (scenario == "generation") other.Apply(policy, new PolicyChange(DateTimeOffset.UnixEpoch, true, false, false));
        var changed = scenario switch
        {
            "generation" or "hash" => other.Register(admit.AttemptId),
            "copy" => registration with { },
            "omit" => null,
            _ => registration
        };
        var grant = await env.Store.ConfirmColdDeliveryAsync(launch with { Policy = changed },
            reserved.Value!.ReservationId, env.Node);
        if (scenario == "valid") Ack(grant);
        else Refused(grant, DispatchCodes.ReservationInvalid);
        Assert.Equal(scenario == "valid" ? "DeliveryPossible" : "Reserved", await PhaseAsync(env, admit.AttemptId));
    }
}
