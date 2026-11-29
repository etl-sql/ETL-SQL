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
