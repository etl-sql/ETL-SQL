using System.DirectoryServices.Protocols;
using ETL_SQL.Tests.Integration.Connectors;
using ETL_SQL.TestSupport;

namespace ETL_SQL.Tests.Core;

public sealed class LoadAwareWaitTests
{
    [Fact]
    public async Task DirectoryProbeRetriesUntilTheServerIsReady()
    {
        int attempts = 0;
        await LoadAwareWait.UntilAsync("LDAP container accepts an admin bind",
            _ => Task.FromResult(ActiveDirectoryFixture.CanBind(() =>
            {
                if (++attempts == 1) throw new DirectoryOperationException("Server unavailable");
                if (attempts == 2) throw new LdapException();
            })), ready => ready, TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(1));
        Assert.Equal(3, attempts);
    }

    [Fact]
    public async Task DirectoryProbeTimesOutWithTheFailedCondition()
    {
        var error = await Assert.ThrowsAsync<TimeoutException>(() =>
            LoadAwareWait.UntilAsync("LDAP container accepts an admin bind",
                _ => Task.FromResult(ActiveDirectoryFixture.CanBind(() => throw new DirectoryOperationException())),
                ready => ready, TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(2)));
        Assert.Contains("LDAP container accepts an admin bind", error.Message);
    }

    [Fact]
    public async Task ReturnsTheFirstSatisfiedObservedState()
    {
        var observations = 0;
        var result = await LoadAwareWait.UntilAsync(
            "counter to reach three",
            _ => Task.FromResult(Interlocked.Increment(ref observations)),
            value => value >= 3,
            TimeSpan.FromSeconds(1),
            TimeSpan.FromMilliseconds(1),
            value => $"counter={value}");

        Assert.Equal(3, result);
    }

    [Fact]
    public async Task TimeoutNamesConditionBudgetCalibrationAndLastState()
    {
        var error = await Assert.ThrowsAsync<TimeoutException>(() => LoadAwareWait.UntilAsync(
            "host to stop",
            _ => Task.FromResult(false),
            stopped => stopped,
            TimeSpan.FromMilliseconds(20),
            TimeSpan.FromMilliseconds(2),
            stopped => $"ApplicationStopping={stopped}"));

        Assert.Contains("host to stop", error.Message, StringComparison.Ordinal);
        Assert.Contains("Baseline budget=", error.Message, StringComparison.Ordinal);
        Assert.Contains("load scale=", error.Message, StringComparison.Ordinal);
        Assert.Contains("last observed state: ApplicationStopping=False", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void CalibrationIsBoundedAndStableForTheProcess()
    {
        var first = LoadAwareWait.BudgetScale;
        var second = LoadAwareWait.BudgetScale;

        Assert.InRange(first, 1d, 4d);
        Assert.Equal(first, second);
    }
}
