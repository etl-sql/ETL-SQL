using System.Reflection;
using ETL_SQL.Portal.Controllers;
using ETL_SQL.Portal.Data;

namespace ETL_SQL.Portal.Tests;

public class CatalogWordMatchTests
{
    [Theory]
    [Trait("CompatBreak", "0.25")]
    [InlineData("payroll", false)]
    [InlineData("sales payroll", false)]
    [InlineData("sales prices", true)]
    [InlineData("Slaes", true)]
    [InlineData("sal", true)]
    public void MatchesEachQueryWordAgainstReportOrLineage(string query, bool expected)
    {
        var match = typeof(CatalogController).GetMethod("ComputeCatalogMatch", BindingFlags.NonPublic | BindingFlags.Static)!;
        var result = match.Invoke(null, [new Report { Name = "Sales" }, query.Split(' '), new[] { "a", "prices" }])!;
        var score = (double)result.GetType().GetProperty("Score")!.GetValue(result)!;
        Assert.Equal(expected, score > 0.05);
    }
}
