using System;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Statements;

/// <summary>#441: a wait is a time of day, and WAIT UNTIL and WHILE use the same rule for true as IF.</summary>
public class WaitConditionTests
{
    private static async Task<Evaluator> RunAsync(string sql)
    {
        var eval = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        // Before the fix, a script here could wait for days.
        await eval.Evaluate(TestHelpers.Parse(sql)).WaitAsync(TimeSpan.FromSeconds(10));
        return eval;
    }

    [Theory]
    [Trait("CompatBreak", "0.24")]
    [InlineData("WAITFOR DELAY '3'")]
    [InlineData("WAITFOR DELAY 3")]
    [InlineData("WAITFOR DELAY '24:00:00'")]
    [InlineData("WAITFOR DELAY '1.00:00:00'")]
    [InlineData("WAITFOR DELAY NULL")]
    [InlineData("WAITFOR TIME '3'")]
    [InlineData("WAITFOR TIME '25:00:00'")]
    [InlineData("WAITFOR TIME NULL")]
    public async Task AWaitThatIsNotATimeOfDay_IsAnError(string sql)
    {
        var error = await Assert.ThrowsAsync<ExecutionException>(() => RunAsync(sql));
        Assert.Contains("invalid time format", error.Message);
    }

    [Theory]
    [InlineData("'00:00:00.001'")]
    [InlineData("'00:00:00.0010000'")]
    [InlineData("'0:0:0'")]
    [InlineData("'00:00'")]
    [InlineData("CAST('00:00:00' AS TIME)")]
    public async Task ADelayInHoursMinutesAndSeconds_Waits(string delay) => await RunAsync($"WAITFOR DELAY {delay}");

    [Theory]
    [Trait("CompatBreak", "0.24")]
    [InlineData("CAST(0 AS DECIMAL(5,2))")]
    [InlineData("CAST(0 AS SMALLINT)")]
    [InlineData("NULL")]
    [InlineData("'false'")]
    public async Task WaitUntil_DoesNotGoOnForAValueThatIsNotTrue(string condition)
    {
        var eval = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        using var stop = new System.Threading.CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => eval.Evaluate(TestHelpers.Parse($"WAIT UNTIL {condition}"), stop.Token).WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Theory]
    [InlineData("1")]
    [InlineData("CAST(0.5 AS DECIMAL(5,2))")]
    [InlineData("1 = 1")]
    [InlineData("'true'")]
    public async Task WaitUntil_GoesOnForAValueThatIsTrue(string condition) => await RunAsync($"WAIT UNTIL {condition}");

    [Fact]
    [Trait("CompatBreak", "0.24")]
    public async Task While_RunsForANumberThatIsNotZero()
    {
        var eval = await RunAsync("DECLARE @n INT = 3; DECLARE @runs INT = 0; WHILE @n BEGIN SET @n = @n - 1; SET @runs = @runs + 1; END; SELECT @runs AS runs;");
        Assert.Equal(3, eval.LastResult!.Rows[0]["runs"]);
    }
}
