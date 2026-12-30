using ETL_SQL.Portal.Data;
using ETL_SQL.Portal.Services;
using Xunit;

namespace ETL_SQL.Portal.Tests;

/// <summary>GitHub #677: a report without a description gets the one in the header of its script.</summary>
[Trait("CompatBreak", "0.25")]
public sealed class ReportDescriptionFromScriptTests
{
    [Theory]
    [InlineData("/* @description: Sales by day */ SELECT 1;", null, "Sales by day")]
    [InlineData("/* @description: Sales by day */ SELECT 1;", "Mine", "Mine")]
    [InlineData("/* @description: Sales by day */ SELECT 'abc", null, null)] // An unfinished script can still be saved.
    [InlineData("SELECT 1;", null, null)]
    public void TheHeaderFillsAnEmptyDescription(string script, string? before, string? after)
    {
        var report = new Report { Kind = CatalogDocumentKind.Report, Description = before };
        ReportScriptSaveService.FillDescription(report, script);
        Assert.Equal(after, report.Description);
    }
}
