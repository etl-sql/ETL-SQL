using ETL_SQL.Portal.Services;
using Xunit;

namespace ETL_SQL.Portal.Tests;

public class SubscriptionScheduleTests
{
    [Theory]
    [InlineData("30 7 * * *", null, "30 7 * * *")]
    [InlineData("Daily", "07:30", "30 7 * * *")]
    [InlineData("0 6 * * 1", "", "0 6 * * 1")]
    public void ValidSchedulesReachScheduler(string schedule, string? atTime, string expected) =>
        Assert.Equal(expected, SubscriptionOrchestration.ToCron(schedule, atTime));

    [Theory]
    [InlineData("30 7 * * *", "08:00")]
    [InlineData("99 7 * * *", null)]
    [InlineData("invalid", null)]
    public void InvalidSchedulesAreRejected(string schedule, string? atTime) =>
        Assert.Throws<ArgumentException>(() => SubscriptionOrchestration.ToCron(schedule, atTime));
}
