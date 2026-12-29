using ETL_SQL.Reporting;
using ETL_SQL.Reporting.Builders;
using Xunit;

namespace ETL_SQL.Tests.Reporting;

/// <summary>
/// MX02: the static PDF draws a MATRIX as the table the browser shows. With <c>ROW_TOTAL = ON</c>
/// and <c>SUBTOTALS = ON</c> the browser adds a Total column and a "&lt;group&gt; Total" row after
/// each group's rows; the PDF printed neither, because the payload carried only the two flags.
/// </summary>
public sealed class MatrixPdfTableTests
{
    private static VisualManifest RegionCityMatrix(params (string Key, string Value)[] options)
    {
        var visual = new VisualManifest
        {
            Name = "sales",
            VisualType = "MATRIX",
            Columns = ["Region", "City", "Quarter", "Amount"],
            Rows =
            [
                ["North", "Oslo", "Q1", "10"],
                ["South", "Rome", "Q2", "7"],
                ["North", "Oslo", "Q2", "5"],
                ["North", "Bergen", "Q1", "20"],
            ],
            Options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["mapping:row"] = "Region",
                ["mapping:row2"] = "City",
                ["mapping:col"] = "Quarter",
                ["mapping:value"] = "Amount",
            },
        };
        foreach (var (key, value) in options) visual.Options[key] = value;
        visual.ChartConfig = MatrixPivotBuilder.Build(visual);
        return visual;
    }

    private static string?[][] Rows(VisualManifest table) => table.Rows.Select(row => row.ToArray()).ToArray();

    [Fact]
    public void RowTotalsAndSubtotals_PrintAsTheBrowserShowsThem()
    {
        var table = PdfExporter.MatrixAsTable(RegionCityMatrix(
            ("ROW_TOTAL", "ON"), ("SUBTOTALS", "ON"), ("GRAND_TOTAL", "ON")));

        Assert.Equal(["Region", "City", "Q1", "Q2", "Total"], table.Columns);
        Assert.Equal(
            new string?[][]
            {
                ["North", "Oslo", "10", "5", "15"],
                ["North", "Bergen", "20", null, "20"],
                ["North Total", null, "30", "5", "35"],
                ["South", "Rome", null, "7", "7"],
                ["South Total", null, null, "7", "7"],
            },
            Rows(table));
        Assert.Equal("30", table.SummaryData!.GrandTotals!["Q1"]);
        Assert.Equal("12", table.SummaryData.GrandTotals["Q2"]);
        Assert.Equal("42", table.SummaryData.GrandTotals["Total"]);
    }

    [Fact]
    public void WithoutTheOptions_TheTableIsUnchanged()
    {
        var table = PdfExporter.MatrixAsTable(RegionCityMatrix());

        Assert.Equal(["Region", "City", "Q1", "Q2"], table.Columns);
        Assert.Equal(
            new string?[][]
            {
                ["North", "Oslo", "10", "5"],
                ["South", "Rome", null, "7"],
                ["North", "Bergen", "20", null],
            },
            Rows(table));
    }

    [Fact]
    public void SeveralValues_GetOneTotalColumnEach()
    {
        var visual = new VisualManifest
        {
            Name = "two_values",
            VisualType = "MATRIX",
            Columns = ["Region", "Quarter", "Amount", "Units"],
            Rows = [["North", "Q1", "10", "1"], ["North", "Q2", "5", "2"]],
            Options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["mapping:row"] = "Region",
                ["mapping:col"] = "Quarter",
                ["mapping:value"] = "Amount",
                ["mapping:value2"] = "Units",
                ["ROW_TOTAL"] = "ON",
            },
        };

        var table = PdfExporter.MatrixAsTable(visual);

        Assert.Equal(["Region", "Q1 Amount", "Q1 Units", "Q2 Amount", "Q2 Units", "Total Amount", "Total Units"],
            table.Columns);
        Assert.Equal(["North", "10", "1", "5", "2", "15", "3"], table.Rows[0]);
    }
}
