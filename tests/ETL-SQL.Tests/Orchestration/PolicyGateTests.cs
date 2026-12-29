using ETL_SQL.Core.Governance;
using ETL_SQL.Orchestrator.Scheduling;

namespace ETL_SQL.Tests.Orchestration;

public sealed class PolicyGateTests
{
    private const string Key = "Security:MaxParallelDegree";

    private static EffectiveEnterprisePolicy View(string ceiling) =>
        new(true, true, "Live", ceiling, null, DateTimeOffset.UnixEpoch, DateTimeOffset.MaxValue, null, null,
            new Dictionary<string, string?> { [Key] = ceiling })
        { PolicyHash = new string('a', 64) };

    private static PolicyGate Gate(EffectiveEnterprisePolicy initial) =>
        new(initial, new PolicyChange(DateTimeOffset.UnixEpoch, true, false, false), TimeProvider.System);

    [Fact]
    public void LeavingEnrollmentFencesExistingRegistrationsBeforeAvailabilityChecks()
    {
        var gate = Gate(View("2"));
        var attempt = gate.Register("existing");
        var standalone = EffectiveEnterprisePolicy.Standalone;
        var change = new PolicyChange(DateTimeOffset.UnixEpoch, false, false, false);
        Assert.Same(attempt, Assert.Single(gate.Apply(standalone, change)));
        Assert.False(attempt.CanProceed);
        Assert.Same(attempt, Assert.Single(gate.Apply(View("2"), change)));
    }

    [Fact]
    public void ApplyComparesEachFrozenViewAndKeepsPendingFencesUntilRetirement()
    {
        var parent = View("2");
        var gate = Gate(parent);
        var early = gate.Register("a");
        ((Dictionary<string, string?>)parent.ConfigurationValues)[Key] = "9";
        Assert.Equal("2", early.View.ConfigurationValues[Key]);
        Assert.Empty(gate.Apply(View("4"), new PolicyChange(DateTimeOffset.UnixEpoch, true, false, false)));
        var later = gate.Register("b");
        Assert.Same(later, Assert.Single(gate.Apply(View("3"), new PolicyChange(DateTimeOffset.UnixEpoch, true, false, false))));
        Assert.True(gate.CanProceed(early));
        Assert.False(gate.CanProceed(later));
        Assert.Throws<InvalidOperationException>(() => gate.Register("b"));
        Assert.Same(later, Assert.Single(gate.Apply(View("5"), new PolicyChange(DateTimeOffset.UnixEpoch, true, false, false))));
        gate.Retire(later);
        Assert.Empty(gate.Apply(View("5"), new PolicyChange(DateTimeOffset.UnixEpoch, true, false, false)));
        Assert.False(gate.CanProceed(later));
        var replacement = gate.Register("b");
        Assert.False(gate.CanProceed(replacement with { }));
        Assert.Throws<InvalidOperationException>(() => gate.Retire(later));
        Assert.True(gate.CanProceed(replacement));
    }

    [Fact]
    public async Task ConcurrentRegistrationIsEitherCapturedOrUsesTheNewGeneration()
    {
        var gate = Gate(View("4"));
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<PolicyGate.Registration> RegisterAsync(int index)
        {
            await start.Task;
            return gate.Register($"attempt-{index}");
        }
        var attempts = Enumerable.Range(0, 64).Select(RegisterAsync).ToArray();
        var before = gate.Register("before");
        start.SetResult();
        var affected = gate.Apply(View("2"), new PolicyChange(DateTimeOffset.UnixEpoch, true, false, false));
        var after = gate.Register("after");
        foreach (var item in (await Task.WhenAll(attempts)).Append(before).Append(after))
        {
            var old = item.Generation == 1;
            Assert.Equal(old ? 1L : 2L, item.Generation);
            Assert.Equal(old ? "4" : "2", item.View.ConfigurationValues[Key]);
            Assert.Equal(old, affected.Contains(item));
            Assert.Equal(!old, gate.CanProceed(item));
        }
        Assert.Contains(before, affected);
        Assert.DoesNotContain(after, affected);
    }

    [Fact]
    public void RevocationBlocksRegistrationAndAPolicyRecoveryCannotReviveOldWork()
    {
        var gate = Gate(View("2"));
        var old = gate.Register("old");
        var revoked = new PolicyChange(DateTimeOffset.UnixEpoch, true, true, false);
        Assert.Same(old, Assert.Single(gate.Apply(View("2"), revoked)));
        Assert.Throws<InvalidOperationException>(() => gate.Register("new"));
        gate.Apply(View("2"), revoked with { Revoked = false });
        Assert.False(gate.CanProceed(old));
        Assert.True(gate.CanProceed(gate.Register("new")));
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void ExpiryBetweenRefreshesBlocksBothNewAndExistingWork()
    {
        var clock = new Clock();
        var status = new PolicyChange(clock.Now, true, false, false);
        var initial = View("2") with { ExpiresAtUtc = clock.Now.AddSeconds(1) };
        var gate = new PolicyGate(initial, status, clock);
        var old = gate.Register("old");
        clock.Now = initial.ExpiresAtUtc.Value;
        Assert.False(gate.CanProceed(old));
        Assert.Throws<InvalidOperationException>(() => gate.Register("new"));
        Assert.Same(old, Assert.Single(gate.Apply(View("2"), status with { ObservedAt = clock.Now })));
        Assert.False(gate.CanProceed(old));
        Assert.True(gate.CanProceed(gate.Register("new")));
    }
}
