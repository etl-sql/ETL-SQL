using System.Text.Json;
using ETL_SQL.Reporting;
using ETL_SQL.Reporting.Builders;
using Xunit;

namespace ETL_SQL.Tests.Reporting;

public sealed class MatrixPivotBuilderTests
{
    [Fact]
    public void Build_RowAndValueWithoutCol_AggregatesIntoSingleSummaryColumn()
    {
        var visual = new VisualManifest
        {
            Name = "group_summary",
            VisualType = "MATRIX",
            Columns = ["ProductName", "Category", "Price"],
            Rows =
            [
                ["Widget Alpha", "Hardware", "12.50"],
                ["Widget Beta", "Hardware", "27.50"],
                ["Widget Gamma", "Hardware", "65.00"],
                ["Gadget Delta", "Electronics", "45.25"],
                ["Gadget Epsilon", "Electronics", "134.75"]
            ],
            Options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["mapping:row"] = "Category",
                ["mapping:value"] = "Price",
                ["AGGREGATE"] = "SUM"
            }
        };

        var json = MatrixPivotBuilder.Build(visual);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.Empty(root.GetProperty("colHeaders").EnumerateArray());
        var colParts = root.GetProperty("colParts").EnumerateArray().ToArray();
        Assert.Single(colParts);
        Assert.Equal("Price", Assert.Single(colParts[0].EnumerateArray()).GetString());

        var rows = root.GetProperty("rows").EnumerateArray()
            .Select(r => r.EnumerateArray().Select(c => c.GetString()).ToArray())
            .ToArray();
        Assert.Equal(2, rows.Length);
        Assert.Equal<string?>(["Hardware", "105"], rows[0].AsEnumerable());
        Assert.Equal<string?>(["Electronics", "180"], rows[1].AsEnumerable());
    }

    [Fact]
    public void Build_ExplicitRowColValue_PivotsAcrossColumns()
    {
        var visual = new VisualManifest
        {
            Name = "sales_matrix",
            VisualType = "MATRIX",
            Columns = ["Region", "Quarter", "Amount"],
            Rows =
            [
                ["North", "Q1", "10"],
                ["North", "Q2", "20"],
                ["South", "Q1", "30"]
            ],
            Options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["mapping:row"] = "Region",
                ["mapping:col"] = "Quarter",
                ["mapping:value"] = "Amount",
                ["AGGREGATE"] = "SUM"
            }
        };

        var json = MatrixPivotBuilder.Build(visual);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var rows = root.GetProperty("rows").EnumerateArray()
            .Select(r => r.EnumerateArray().Select(c => c.GetString()).ToArray())
            .ToArray();
        Assert.Equal(2, rows.Length);
        Assert.Equal<string?>(["North", "10", "20"], rows[0].AsEnumerable());
        Assert.Equal<string?>(["South", "30", null], rows[1].AsEnumerable());
    }

    /// <summary>
    /// MX01: totals kept six significant digits (G6), so 1,234,567.50 became 1.23457E+06 in the
    /// browser and the static PDF. They keep every digit, as TABLE grand totals do.
    /// </summary>
    [Theory]
    [InlineData("SUM", "1234567.5", "1234568.75")]
    [InlineData("MAX", "1234567.25", "1234567.25")]
    [InlineData("AVG", "617283.75", "411522.91666666666666666666667")]
    public void Build_LargeTotals_KeepEveryDigit(string aggregate, string northTotal, string grandTotal)
    {
        var visual = new VisualManifest
        {
            Name = "big_matrix",
            VisualType = "MATRIX",
            Columns = ["Region", "Amount"],
            Rows =
            [
                ["North", "1234567.25"],
                ["North", "0.25"],
                ["South", "1.25"]
            ],
            Options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["mapping:row"] = "Region",
                ["mapping:value"] = "Amount",
                ["AGGREGATE"] = aggregate,
                ["GRAND_TOTAL"] = "ON"
            }
        };

        using var doc = JsonDocument.Parse(MatrixPivotBuilder.Build(visual));
        var root = doc.RootElement;

        var north = root.GetProperty("rows")[0].EnumerateArray().Select(c => c.GetString()).ToArray();
        Assert.Equal<string?>(["North", northTotal], north.AsEnumerable());
        Assert.Equal(grandTotal, root.GetProperty("grandTotals")[1].GetString());
    }

    /// <summary>
    /// A number outside decimal's range is totaled in double, not read as 0, and sorting columns by
    /// total does not overflow.
    /// </summary>
    [Fact]
    public void Build_NumbersPastDecimalRange_AreTotaledNotDropped()
    {
        var visual = new VisualManifest
        {
            Name = "huge",
            VisualType = "MATRIX",
            Columns = ["Region", "Quarter", "Amount"],
            Rows =
            [
                ["North", "Q1", "1e30"],
                ["North", "Q1", "2"],
                ["North", "Q2", "79228162514264337593543950335"],
                ["South", "Q2", "79228162514264337593543950335"]
            ],
            Options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["mapping:row"] = "Region",
                ["mapping:col"] = "Quarter",
                ["mapping:value"] = "Amount",
                ["AXIS_SORT"] = "DESC",
                ["GRAND_TOTAL"] = "ON"
            }
        };

        using var doc = JsonDocument.Parse(MatrixPivotBuilder.Build(visual));
        var root = doc.RootElement;

        var north = root.GetProperty("rows")[0].EnumerateArray().Select(c => c.GetString()).ToArray();
        Assert.Equal("North", north[0]);
        Assert.Equal(1e30, double.Parse(north[1]!, System.Globalization.CultureInfo.InvariantCulture));
        // Q2's grand total is past decimal's maximum, so it is totaled in double.
        Assert.Equal(2 * 79228162514264337593543950335d,
            double.Parse(root.GetProperty("grandTotals")[2].GetString()!, System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Build_NoExplicitRoles_FallsBackToPositionalColumns()
    {
        var visual = new VisualManifest
        {
            Name = "positional_matrix",
            VisualType = "MATRIX",
            Columns = ["Region", "Quarter", "Amount"],
            Rows =
            [
                ["North", "Q1", "15"],
                ["North", "Q1", "25"]
            ]
        };

        var json = MatrixPivotBuilder.Build(visual);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var rows = root.GetProperty("rows").EnumerateArray()
            .Select(r => r.EnumerateArray().Select(c => c.GetString()).ToArray())
            .ToArray();
        Assert.Single(rows);
        Assert.Equal<string?>(["North", "40"], rows[0].AsEnumerable());
    }
}
