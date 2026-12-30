using System.Globalization;
using ETL_SQL.Core.Common;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>A script gives the same result on every host (#434).</summary>
public class HostIndependenceTests
{
    [Fact]
    [Trait("CompatBreak", "0.24")]
    public async Task CalendarNamesDoNotFollowTheLanguageOfTheServer()
    {
        var before = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("de-DE");
        try
        {
            Assert.Equal("month_name,month_short_name,day_name,day_short_name: December,Dec,Monday,Mon", await QueryResultText.RunAsync(
                "GENERATE CALENDAR FROM '2023-12-25' TO '2023-12-25' INTO #c; SELECT month_name, month_short_name, day_name, day_short_name FROM #c;"));
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    /// <summary>Linux hosts such as Ubuntu 26.04 have no old IANA names. .NET turns these Windows ids into old names.</summary>
    [Theory]
    [InlineData("India Standard Time", 5.5)]
    [InlineData("Nepal Standard Time", 5.75)]
    [InlineData("Myanmar Standard Time", 6.5)]
    [InlineData("FLE Standard Time", 2)]
    [InlineData("Argentina Standard Time", -3)]
    [InlineData("US Eastern Standard Time", -5)]
    [InlineData("Greenland Standard Time", -2)]
    public void WindowsZoneNamesWorkOnEveryHost(string name, double hours) =>
        Assert.Equal(TimeSpan.FromHours(hours), TimeZoneResolver.FindTimeZone(name).GetUtcOffset(new DateTime(2024, 1, 15, 0, 0, 0, DateTimeKind.Utc)));
}
