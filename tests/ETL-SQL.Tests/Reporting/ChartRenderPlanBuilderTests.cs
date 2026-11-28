using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine;
using ETL_SQL.Reporting;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Reporting;

/// <summary>
/// The 1:1 browser painter only draws what a <see cref="ChartRenderPlan"/> carries. Any chart whose
/// server-resolved plan holds an encoding the painter does not draw must get no render plan, so it keeps
/// the server <c>nativeSvg</c> instead of being painted with that meaning silently dropped.
/// </summary>
public sealed class ChartRenderPlanBuilderTests
{
    private const string Data =
        "SELECT 'North' AS region, 'A' AS product, 10 AS qty, 120 AS amt, 4 AS weight INTO #sales; " +
        "INSERT INTO #sales VALUES ('North', 'B', 12, 80, 9), ('South', 'A', 7, 140, 2), ('South', 'B', 3, 60, 5); ";

    [Fact]
    public async Task KitchenSinkPainterCharts_KeepRenderPlans()
    {
        var path = Path.Combine(FindRepoRoot(), "samples", "10_Kitchen_Sinks", "report_kitchen_sink.rptsql");
        var manifest = await Build(await File.ReadAllTextAsync(path), path);

        string[] painted =
        [
            "BarByRegion", "LineTrend", "DrillRegionDetail", "DrillInByCategory", "ComboRevenueReturns",
            "ScatterQtyRev", "ScatterBrush", "HBarRep", "DonutCat", "PieUnits"
        ];
        foreach (var name in painted)
            Assert.True(manifest.Visuals.Single(v => v.Name == name).RenderPlan is not null, $"{name} lost its render plan.");

        // Stacked, range, box, size-encoded, faceted and geographic charts stay on the server SVG.
        string[] serverOnly =
        [
            "BarMonthlyByRegion", "WaterfallDelta", "BoxRevDist", "HeatmapRegCat", "BubbleSalesPerson",
            "TrellisRevRegion", "GanttMilestones", "StateRevenueMap"
        ];
        foreach (var name in serverOnly)
            Assert.True(manifest.Visuals.Single(v => v.Name == name).RenderPlan is null, $"{name} should not be painted client-side.");

        var line = manifest.Visuals.Single(v => v.Name == "LineTrend").RenderPlan!;
        Assert.Contains(line.Layers!, layer => layer.Mark == "rule" && layer.Label == "Monthly Target");
    }

    [Fact]
    public async Task PlainBar_GetsCartesianRenderPlan()
    {
        var plan = await PlanFor("CREATE VISUAL V AS BAR (SOURCE = (SELECT region, SUM(amt) AS amt FROM #sales GROUP BY region), MAPPINGS (X = region, Y = amt));");

        Assert.NotNull(plan);
        Assert.Equal("cartesian", plan!.Kind);
        var layer = Assert.Single(plan.Layers!);
        Assert.Equal("rect", layer.Mark);
        Assert.Equal(2, layer.Points.Count);
    }

    [Fact]
    public async Task ScatterWithSize_FallsBackToServerSvg()
    {
        var plan = await PlanFor("CREATE VISUAL V AS SCATTER (SOURCE = #sales, MAPPINGS (X = qty, Y = amt, SIZE = weight));");

        Assert.Null(plan);
    }

    [Fact]
    public async Task GroupedSeriesBar_PaintsOneLayerPerSeries()
    {
        var manifest = await Build(Data + "CREATE VISUAL V AS BAR (SOURCE = #sales, MAPPINGS (X = region, Y = amt, SERIES = product), OPTIONS (STACKED = OFF));" + Page);
        var visual = manifest.Visuals.Single(v => v.Name == "V");

        // Each series is its own layer, so the painter lays bars out side by side. A single layer
        // carrying an X offset channel would overlap them, and must fall back instead.
        Assert.NotNull(visual.RenderPlan);
        Assert.DoesNotContain(visual.PlotPlan!.Layers.SelectMany(l => l.Data).SelectMany(d => d.Channels),
            c => c.Channel is ETL_SQL.Reporting.Semantics.FieldChannel.XOffset);
        Assert.Equal(2, visual.RenderPlan!.Layers!.Count(l => l.Mark == "rect"));
        Assert.Equal(4, visual.RenderPlan.Layers!.Sum(l => l.Points.Count));
    }

    [Fact]
    public async Task HorizontalBarWithGoal_FallsBackToServerSvg()
    {
        // The transposed painter draws bars only; painting it would drop the goal rule.
        var plan = await PlanFor(
            "CREATE VISUAL V AS HBAR (SOURCE = (SELECT region, SUM(amt) AS amt FROM #sales GROUP BY region), " +
            "MAPPINGS (X = region, Y = amt), OVERLAYS (GOAL(150) AS DASHED WITH (LABEL = 'Target')));");

        Assert.Null(plan);
    }

    private const string Page = " CREATE PAGE P AS DASHBOARD (LAYOUT (STRUCTURE = 'A', MAP ('A' = V)));";

    private static async Task<ChartRenderPlan?> PlanFor(string visual)
    {
        var manifest = await Build(Data + visual + Page, "render-plan.rptsql");
        var v = manifest.Visuals.Single(x => x.Name == "V");
        Assert.Null(v.Error);
        Assert.NotNull(v.PlotPlan);
        return v.RenderPlan;
    }

    private static async Task<ReportManifest> Build(string sql, string path = "render-plan.rptsql")
    {
        var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        evaluator.RedirectOutput = true;
        evaluator.DisplayExecuteTree = false;
        await evaluator.Evaluate(new Parser(new Lexer(sql).Tokenize(), sql).Parse());
        return await new ManifestBuilder(evaluator).BuildAsync(path);
    }

    private static string FindRepoRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current != null)
        {
            if (File.Exists(Path.Combine(current.FullName, "AGENTS.md")) && Directory.Exists(Path.Combine(current.FullName, "samples")))
                return current.FullName;
            current = current.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate repository root.");
    }
}
