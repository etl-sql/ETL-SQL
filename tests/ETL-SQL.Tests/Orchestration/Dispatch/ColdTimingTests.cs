using System;
using ETL_SQL.Orchestrator.Storage.Dispatch;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch;

public sealed class ColdTimingTests
{
    private static TimeSpan Seconds(int value) => TimeSpan.FromSeconds(value);

    [Theory]
    [InlineData(30, "F-1")]
    [InlineData(157, "F-1")]
    [InlineData(158, null)]
    [InlineData(600, null)]
    public void LeaseBudget(int seconds, string? constraint)
    {
        var result = ColdTiming.Assess(Seconds(seconds), Seconds(5), Seconds(30), Seconds(30), Seconds(30));
        Assert.Equal(constraint, result.FailedConstraint);
        Assert.Equal(constraint is null ? null : "DD_TIMING_INFEASIBLE", result.Refusal);
        Assert.Equal(constraint is null ? ColdTiming.Default : null, result.Timing);
    }

    [Fact]
    public void ProviderBudgetIncludesLockWaitAndRejectsUnboundedOrOverflowingValues()
    {
        Assert.Equal(Seconds(35), ColdDispatchPreflight.Estimate(30, 5000));
        Assert.Equal(Seconds(30), ColdDispatchPreflight.Estimate(30, 0));
        Assert.Equal(TimeSpan.Zero, ColdDispatchPreflight.Estimate(0, 5000));
        Assert.Equal(TimeSpan.Zero, ColdDispatchPreflight.Estimate(5, -1));
        Assert.Equal(TimeSpan.Zero, ColdDispatchPreflight.Estimate(30, long.MaxValue));
    }

    [Fact]
    public void ExactFitAndOneTickOver()
    {
        var lease = Seconds(180);
        var startup = Seconds(45);
        var exact = ColdTiming.Assess(lease, Seconds(5), startup, Seconds(30), Seconds(30));
        Assert.Equal(new ColdTiming(80_000_000, 35_000_000, 45_000_000, 30_000_000), exact.Timing);
        Assert.Equal("F-1", ColdTiming.Assess(lease, Seconds(5), startup.Add(TimeSpan.FromTicks(1)),
            Seconds(30), Seconds(30)).FailedConstraint);
    }

    [Fact]
    public void RenewalMustCoverTwoCommitBudgets()
    {
        var lease = Seconds(60);
        var accepted = ColdTiming.Assess(lease, Seconds(10), Seconds(1), Seconds(2), Seconds(3));
        Assert.Equal(new ColdTiming(13_000_000, 13_000_000, 1_000_000, 2_000_000), accepted.Timing);
        var refused = ColdTiming.Assess(lease, Seconds(11), Seconds(1), Seconds(2), Seconds(3));
        Assert.Equal("F-2", refused.FailedConstraint);
        Assert.Equal("DD_TIMING_INFEASIBLE", refused.Refusal);
        Assert.Null(refused.Timing);
    }

    [Fact]
    public void InvalidAndExtremeDurationsCannotWrapIntoEligibility()
    {
        foreach (var invalid in new[] { TimeSpan.Zero, TimeSpan.MinValue, TimeSpan.MaxValue })
        {
            var ok = Seconds(1);
            var lease = Seconds(600);
            Assert.Null(ColdTiming.Assess(lease, invalid, ok, ok, ok).Timing);
            Assert.Null(ColdTiming.Assess(lease, ok, invalid, ok, ok).Timing);
            Assert.Null(ColdTiming.Assess(lease, ok, ok, invalid, ok).Timing);
            Assert.Null(ColdTiming.Assess(lease, ok, ok, ok, invalid).Timing);
        }
    }
}
