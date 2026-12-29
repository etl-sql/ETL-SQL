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
            "ScatterQtyRev", "ScatterBrush", "BubbleSalesPerson", "HBarRep", "DonutCat", "PieUnits",
            "WaterfallDelta", "BoxRevDist", "HeatmapRegCat", "TreemapCat", "GaugeTarget", "GaugeProgress"
        ];
        foreach (var name in painted)
            Assert.True(manifest.Visuals.Single(v => v.Name == name).RenderPlan is not null, $"{name} lost its render plan.");

        // Stacked, faceted, gantt and geographic charts stay on the server SVG.
        string[] serverOnly =
        [
            "BarMonthlyByRegion",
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
    public async Task ScatterAndBubbleWithSize_EmitSizeScaleAndPointRadii()
    {
        var scatterPlan = await PlanFor("CREATE VISUAL V AS SCATTER (SOURCE = #sales, MAPPINGS (X = qty, Y = amt, SIZE = weight));");

        Assert.NotNull(scatterPlan);
        Assert.NotNull(scatterPlan!.SizeScale);
        Assert.Equal(2d, scatterPlan.SizeScale!.Min);
        Assert.Equal(9d, scatterPlan.SizeScale.Max);
        Assert.Equal(4d, scatterPlan.SizeScale.MinRadius);
        Assert.Equal(22d, scatterPlan.SizeScale.MaxRadius);
        Assert.Equal(3, scatterPlan.SizeScale.Stops!.Count);

        var pts = Assert.Single(scatterPlan.Layers!).Points;
        Assert.Equal(4, pts.Count);
        Assert.Contains(pts, p => Math.Abs((p.SizeRadius ?? 0d) - 4d) < 0.01);
        Assert.Contains(pts, p => Math.Abs((p.SizeRadius ?? 0d) - 22d) < 0.01);

        var bubblePlan = await PlanFor(
            "CREATE VISUAL V AS BUBBLE (SOURCE = #sales, MAPPINGS (X = qty, Y = amt, SIZE = weight), " +
            "OPTIONS (SIZE_RANGE = (8, 30)));");
        Assert.NotNull(bubblePlan);
        Assert.Equal(8d, bubblePlan!.SizeScale!.MinRadius);
        Assert.Equal(30d, bubblePlan.SizeScale.MaxRadius);
        var bPts = Assert.Single(bubblePlan.Layers!).Points;
        Assert.Contains(bPts, p => Math.Abs((p.SizeRadius ?? 0d) - 8d) < 0.01);
        Assert.Contains(bPts, p => Math.Abs((p.SizeRadius ?? 0d) - 30d) < 0.01);

        // Fixture verification: 04_SCATTER.rptsql keeps basic scatters painted (with SYMBOL_SIZE on SizedScatter)
        // while ERROR_LOW/ERROR_HIGH and LOG scales remain on server SVG.
        var scatterFixturePath = Path.Combine(FindRepoRoot(), "samples", "10_Kitchen_Sinks", "04_SCATTER.rptsql");
        var scatterManifest = await Build(await File.ReadAllTextAsync(scatterFixturePath), scatterFixturePath);
        var sizedScatter = scatterManifest.Visuals.Single(v => v.Name == "SizedScatter").RenderPlan;
        Assert.NotNull(sizedScatter);
        Assert.Null(sizedScatter!.SizeScale);
        Assert.All(sizedScatter.Layers!.Single().Points, pt => Assert.Equal(11d, pt.SizeRadius));
        Assert.Null(scatterManifest.Visuals.Single(v => v.Name == "ErrorBarScatter").RenderPlan);
        Assert.Null(scatterManifest.Visuals.Single(v => v.Name == "LogScaleScatter").RenderPlan);
    }

    [Fact]
    public async Task ScatterWithShapeOrOpacity_FallsBackToServerSvg()
    {
        var shapeManifest = await Build(Data + "CREATE VISUAL V AS CUSTOM (SOURCE = #sales, CHART (COORDINATE (TYPE = CARTESIAN), LAYERS (pts = POINT (ENCODINGS (X = qty (TYPE = QUANTITATIVE), Y = amt (TYPE = QUANTITATIVE), SHAPE = product (TYPE = NOMINAL))))));" + Page);
        Assert.Null(shapeManifest.Visuals.Single(v => v.Name == "V").RenderPlan);

        var opacityManifest = await Build(Data + "CREATE VISUAL V AS CUSTOM (SOURCE = #sales, CHART (COORDINATE (TYPE = CARTESIAN), LAYERS (pts = POINT (ENCODINGS (X = qty (TYPE = QUANTITATIVE), Y = amt (TYPE = QUANTITATIVE), OPACITY = weight (TYPE = QUANTITATIVE))))));" + Page);
        Assert.Null(opacityManifest.Visuals.Single(v => v.Name == "V").RenderPlan);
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

    [Fact]
    public async Task BrowserDelivery_DropsNativeSvgForPaintedCharts_AndRetainsItForFallbackCharts()
    {
        var path = Path.Combine(FindRepoRoot(), "samples", "10_Kitchen_Sinks", "report_kitchen_sink.rptsql");
        var manifest = await Build(await File.ReadAllTextAsync(path), path);

        var browserJson = BrowserDeliveryProjection.Serialize(manifest);
        var storedJson = BrowserDeliveryProjection.SerializeAuthorizedDiagnostic(manifest);
        var projectedStoredJson = BrowserDeliveryProjection.ProjectStoredJson(storedJson);

        foreach (var json in new[] { browserJson, projectedStoredJson })
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var visuals = doc.RootElement.GetProperty("visuals").EnumerateArray()
                .ToDictionary(v => v.GetProperty("name").GetString()!, StringComparer.OrdinalIgnoreCase);

            foreach (var painted in new[] { "BarByRegion", "LineTrend", "ComboRevenueReturns", "ScatterQtyRev", "HBarRep", "PieUnits", "WaterfallDelta", "BoxRevDist", "HeatmapRegCat" })
            {
                var v = visuals[painted];
                Assert.True(v.TryGetProperty("renderPlan", out var rp) && rp.ValueKind == System.Text.Json.JsonValueKind.Object,
                    $"{painted} must ship renderPlan.");
                Assert.False(v.TryGetProperty("nativeSvg", out _),
                    $"{painted} must not ship redundant nativeSvg alongside renderPlan.");
            }

            foreach (var fallback in new[] { "BarMonthlyByRegion", "GanttMilestones" })
            {
                var v = visuals[fallback];
                Assert.False(v.TryGetProperty("renderPlan", out _),
                    $"{fallback} should not ship renderPlan.");
                Assert.True(v.TryGetProperty("nativeSvg", out var svg) && svg.ValueKind == System.Text.Json.JsonValueKind.String && svg.GetString()!.Contains("<svg", StringComparison.Ordinal),
                    $"{fallback} must retain nativeSvg for server-rendered fallback.");
            }
        }

        // Server-side PDF export still succeeds using PlotPlan even when browser delivery drops nativeSvg.
        var pdf = await new PdfExporter().ExportAsync(manifest);
        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(pdf, 0, 4));
    }

    [Fact]
    public async Task Waterfall_GetsRenderPlan_AndHorizontalFallsBack()
    {
        var wfData =
            "SELECT 'Start' AS step, 100 AS delta INTO #wf; " +
            "INSERT INTO #wf VALUES ('Gain', 40), ('Loss', -25); ";

        var vertical = await Build(
            wfData + "CREATE VISUAL V AS WATERFALL (SOURCE = #wf, MAPPINGS (X = step, Y = delta));" + Page);
        var plan = vertical.Visuals.Single(v => v.Name == "V").RenderPlan;
        Assert.NotNull(plan);
        Assert.Equal("waterfall", plan!.Kind);
        Assert.True(plan.ShowConnectors);
        Assert.Equal(3, plan.WaterfallBars!.Count);

        var horizontal = await Build(
            wfData + "CREATE VISUAL V AS WATERFALL (SOURCE = #wf, MAPPINGS (X = step, Y = delta), OPTIONS (ORIENTATION = 'HORIZONTAL'));" + Page);
        Assert.Null(horizontal.Visuals.Single(v => v.Name == "V").RenderPlan);
    }

    [Fact]
    public async Task BoxPlot_GetsRenderPlan_AndSpecializedVariantsFallBack()
    {
        var boxData =
            "SELECT 'A' AS grp, 10 AS val INTO #bx; " +
            "INSERT INTO #bx VALUES ('A', 20), ('A', 30), ('A', 40), ('B', 15), ('B', 25), ('B', 35), ('B', 50); ";

        var standard = await Build(
            boxData + "CREATE VISUAL V AS BOXPLOT (SOURCE = #bx, MAPPINGS (X = grp, Y = val), OPTIONS (SHOW_MEAN = ON));" + Page);
        var plan = standard.Visuals.Single(v => v.Name == "V").RenderPlan;
        Assert.NotNull(plan);
        Assert.Equal("boxplot", plan!.Kind);
        Assert.True(plan.ShowMean);
        Assert.Equal(2, plan.Boxes!.Count);

        var violin = await Build(
            boxData + "CREATE VISUAL V AS BOXPLOT (SOURCE = #bx, MAPPINGS (X = grp, Y = val), OPTIONS (VIOLIN = ON));" + Page);
        Assert.Null(violin.Visuals.Single(v => v.Name == "V").RenderPlan);

        var notched = await Build(
            boxData + "CREATE VISUAL V AS BOXPLOT (SOURCE = #bx, MAPPINGS (X = grp, Y = val), OPTIONS (NOTCHED = ON));" + Page);
        Assert.Null(notched.Visuals.Single(v => v.Name == "V").RenderPlan);
    }

    [Fact]
    public async Task HeatMap_GetsRenderPlan_WithResolvedCellColors()
    {
        var manifest = await Build(
            Data + "CREATE VISUAL V AS HEATMAP (SOURCE = #sales, MAPPINGS (X = region, Y = product, VALUE = amt), OPTIONS (SHOW_VALUES = ON));" + Page);
        var plan = manifest.Visuals.Single(v => v.Name == "V").RenderPlan;
        Assert.NotNull(plan);
        Assert.Equal("heatmap", plan!.Kind);
        Assert.True(plan.ShowLabels);
        Assert.Equal(4, plan.Cells!.Count);
        Assert.All(plan.Cells!, c => Assert.StartsWith("#", c.Color, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Funnel_GetsRenderPlan_WithStepAndPyramidModes()
    {
        var fData =
            "SELECT 'Leads' AS stage, 1000 AS cnt INTO #fn; " +
            "INSERT INTO #fn VALUES ('Qualified', 400), ('Won', 120); ";

        var funnel = await Build(
            fData + "CREATE VISUAL V AS FUNNEL (SOURCE = #fn, MAPPINGS (X = stage, Y = cnt), OPTIONS (SHOW_PERCENT = ON, DATA_LABELS = ON));" + Page);
        var plan = funnel.Visuals.Single(v => v.Name == "V").RenderPlan;
        Assert.NotNull(plan);
        Assert.Equal("funnel", plan!.Kind);
        Assert.Equal("funnel", plan.FunnelShape);
        Assert.True(plan.ShowPercent);
        Assert.True(plan.ShowValues);
        Assert.Equal(3, plan.Slices!.Count);
        Assert.Equal(100.0, plan.Slices![0].Percent);
        Assert.Equal(40.0, plan.Slices![1].Percent);

        var pyramid = await Build(
            fData + "CREATE VISUAL V AS FUNNEL (SOURCE = #fn, MAPPINGS (X = stage, Y = cnt), OPTIONS (FUNNEL_SHAPE = 'PYRAMID'));" + Page);
        Assert.Equal("pyramid", pyramid.Visuals.Single(v => v.Name == "V").RenderPlan!.FunnelShape);
    }

    /// <summary>
    /// The painter draws the colors the plan carries, so they must be the colors the server SVG
    /// draws for the same chart. Each painted mark color has to appear as a fill in nativeSvg.
    /// </summary>
    [Fact]
    public async Task PhaseTwoPlans_UseTheServerSvgColors()
    {
        var path = Path.Combine(FindRepoRoot(), "samples", "10_Kitchen_Sinks", "report_kitchen_sink.rptsql");
        var manifest = await Build(await File.ReadAllTextAsync(path), path);

        foreach (var name in new[] { "WaterfallDelta", "BoxRevDist", "HeatmapRegCat", "FunnelPipeline" })
        {
            var visual = manifest.Visuals.Single(v => v.Name == name);
            var plan = Assert.IsType<ChartRenderPlan>(visual.RenderPlan);
            var svgFills = System.Text.RegularExpressions.Regex.Matches(visual.NativeSvg ?? string.Empty, "fill='([^']+)'")
                .Select(match => match.Groups[1].Value)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var planColors = (plan.WaterfallBars?.Select(bar => bar.Color) ?? [])
                .Concat(plan.Boxes?.Select(box => box.Fill) ?? [])
                .Concat(plan.Cells?.Select(cell => cell.Color) ?? [])
                .Concat(plan.Kind == "funnel" ? plan.Slices!.Select(slice => slice.Color) : [])
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            Assert.NotEmpty(planColors);
            Assert.All(planColors, color => Assert.True(svgFills.Contains(color),
                $"{name}: painted color {color} is not drawn by nativeSvg ({string.Join(", ", svgFills)})."));
        }
    }

    [Fact]
    public async Task PhaseTwoPlans_ResolveNamedAndUnsafeColorsLikeTheServer()
    {
        var waterfall = await Build(
            "SELECT 'Start' AS step, 100 AS delta INTO #wf; INSERT INTO #wf VALUES ('Gain', 40), ('Loss', -25); " +
            "CREATE VISUAL V AS WATERFALL (SOURCE = #wf, MAPPINGS (X = step, Y = delta), " +
            "STYLE (COLOR_UP = 'green', COLOR_DOWN = 'url(https://example.invalid/x)'));" + Page);
        var bars = waterfall.Visuals.Single(v => v.Name == "V").RenderPlan!.WaterfallBars!;
        Assert.Contains(bars, bar => bar.Color == "#16a34a");
        Assert.DoesNotContain(bars, bar => bar.Color.Contains("url(", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Gauges and treemaps are painted at tile size; what they draw (fills, value text, goal
    /// labels) must be what the server SVG draws, and the pie carries its authored legend side.
    /// </summary>
    [Fact]
    public async Task TilePaintedPlans_MatchTheServerSvg()
    {
        var path = Path.Combine(FindRepoRoot(), "samples", "10_Kitchen_Sinks", "report_kitchen_sink.rptsql");
        var manifest = await Build(await File.ReadAllTextAsync(path), path);

        var treemap = manifest.Visuals.Single(v => v.Name == "TreemapCat");
        var tree = Assert.IsType<ChartRenderPlan>(treemap.RenderPlan);
        Assert.Equal("treemap", tree.Kind);
        Assert.Equal(treemap.Rows.Count, tree.TreeNodes!.Count);
        Assert.All(tree.TreeNodes!, node => Assert.Contains($"fill='{node.Color}'", treemap.NativeSvg));

        foreach (var (name, style) in new[] { ("GaugeTarget", "needle"), ("GaugeProgress", "progress") })
        {
            var visual = manifest.Visuals.Single(v => v.Name == name);
            var gauge = Assert.IsType<ChartRenderPlan>(visual.RenderPlan).Gauge!;
            Assert.Equal(style, gauge.Style);
            Assert.InRange(gauge.Ratio, 0d, 1d);
            Assert.Contains($">{gauge.ValueText}<", visual.NativeSvg);
            Assert.Contains(gauge.Color, visual.NativeSvg);
        }

        Assert.Null(manifest.Visuals.Single(v => v.Name == "PieUnits").RenderPlan!.LegendPosition);
        Assert.Equal("right", manifest.Visuals.Single(v => v.Name == "DonutCat").RenderPlan!.LegendPosition);
    }

    [Fact]
    public async Task BarWithAnnotationPoint_FallsBackToServerSvg()
    {
        var plan = await PlanFor("CREATE VISUAL V AS BAR (SOURCE = (SELECT region, SUM(amt) AS amt FROM #sales GROUP BY region), " +
            "MAPPINGS (X = region, Y = amt), OVERLAYS (ANNOTATIONS (POINT (TYPE = MIN, LABEL = 'Lowest'))));");

        Assert.Null(plan);
    }

    [Fact]
    public async Task Treemap_KeepsHierarchyAndFallsBackForBreadcrumb()
    {
        const string tree =
            "SELECT 'All' AS name, CAST(NULL AS VARCHAR(10)) AS parent, 0 AS amt INTO #t; " +
            "INSERT INTO #t VALUES ('East', 'All', 30), ('West', 'All', 50), ('Boston', 'East', 30); ";
        var nested = await Build(tree +
            "CREATE VISUAL V AS TREEMAP (SOURCE = #t, MAPPINGS (LABEL = name, PARENT = parent, VALUE = amt));" + Page);
        var nodes = nested.Visuals.Single(v => v.Name == "V").RenderPlan!.TreeNodes!;
        var root = Assert.Single(nodes, node => node.ParentIndex < 0);
        Assert.Equal(80d, root.Weight);
        var boston = nodes.Single(node => node.Id == "Boston");
        Assert.Equal("East", nodes[boston.ParentIndex].Id);
        Assert.Equal(2, boston.Depth);

        var breadcrumb = await Build(tree +
            "CREATE VISUAL V AS TREEMAP (SOURCE = #t, MAPPINGS (LABEL = name, PARENT = parent, VALUE = amt), " +
            "OPTIONS (SHOW_BREADCRUMB = ON));" + Page);
        Assert.Null(breadcrumb.Visuals.Single(v => v.Name == "V").RenderPlan);
    }

    [Fact]
    public async Task Bar_ProjectsAuthoredAxisAndDataLabelFontSizes_WhileOmittingDefaults()
    {
        var defaultPlan = await PlanFor(
            "CREATE VISUAL V AS BAR (SOURCE = (SELECT region, SUM(amt) AS amt FROM #sales GROUP BY region), " +
            "MAPPINGS (X = region, Y = amt));");

        Assert.NotNull(defaultPlan);
        Assert.Null(defaultPlan!.AxisFontSize);
        Assert.Null(defaultPlan.AxisTitleFontSize);
        Assert.Null(defaultPlan.AxisFontColor);
        Assert.Null(Assert.Single(defaultPlan.Layers!).DataLabelFontSize);

        var styledManifest = await Build(Data +
            "CREATE VISUAL V AS BAR (" +
            "SOURCE = (SELECT region, SUM(amt) AS amt FROM #sales GROUP BY region), " +
            "MAPPINGS (X = region, Y = amt), " +
            "OPTIONS (AXIS_FONT_SIZE = 44, AXIS_TITLE_FONT_SIZE = '20px', AXIS_FONT_COLOR = '#1e293b', " +
            "DATA_LABELS = ON WITH (POSITION = INSIDE_TOP, FONT_SIZE = 44, COLOR = '#FFFFFF')));" + Page);
        var styledPlan = styledManifest.Visuals.Single(v => v.Name == "V").RenderPlan!;
        var styledLayer = Assert.Single(styledPlan.Layers!);

        Assert.Equal(44d, styledPlan.AxisFontSize);
        Assert.Equal(20d, styledPlan.AxisTitleFontSize);
        Assert.Equal("#1e293b", styledPlan.AxisFontColor);
        Assert.Equal(44d, styledLayer.DataLabelFontSize);
        Assert.Equal("INSIDE_TOP", styledLayer.DataLabelPosition);
        Assert.Equal("#FFFFFF", styledLayer.DataLabelColor);

        var projectedJson = BrowserDeliveryProjection.Serialize(styledManifest);
        Assert.Contains("\"axFs\":44", projectedJson, StringComparison.Ordinal);
        Assert.Contains("\"axTitleFs\":20", projectedJson, StringComparison.Ordinal);
        Assert.Contains("\"axColor\":\"#1e293b\"", projectedJson, StringComparison.Ordinal);
        Assert.Contains("\"dlFs\":44", projectedJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Bar_ClampsAxisFontSizeAboveServerCap()
    {
        var plan = await PlanFor(
            "CREATE VISUAL V AS BAR (SOURCE = (SELECT region, SUM(amt) AS amt FROM #sales GROUP BY region), " +
            "MAPPINGS (X = region, Y = amt), " +
            "OPTIONS (AXIS_FONT_SIZE = 90, AXIS_TITLE_FONT_SIZE = 2, " +
            "DATA_LABELS = ON WITH (FONT_SIZE = 120)));");

        Assert.NotNull(plan);
        Assert.Equal(48d, plan!.AxisFontSize);
        Assert.Equal(5d, plan.AxisTitleFontSize);
        Assert.Equal(72d, Assert.Single(plan.Layers!).DataLabelFontSize);

        var serverSvg = new SvgChartRenderer().Render(await Build(Data +
            "CREATE VISUAL V AS BAR (SOURCE = (SELECT region, SUM(amt) AS amt FROM #sales GROUP BY region), " +
            "MAPPINGS (X = region, Y = amt), " +
            "OPTIONS (DATA_LABELS = ON WITH (FONT_SIZE = '120px', LABEL_BACKGROUND = '#ffffff')));" + Page)
            is var clampedManifest
            ? clampedManifest.Visuals.Single(v => v.Name == "V").PlotPlan!
            : throw new InvalidOperationException());
        Assert.Contains("font-size='72'", serverSvg, StringComparison.Ordinal);
        // Server label background height = clampedFontSize(72) + padY*2(4) + 2 = 78.
        Assert.Contains("height='78'", serverSvg, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PieFunnelAndHeatmap_ProjectDataLabelFontSize_WhileOmittingDefaults()
    {
        var pieDefault = await PlanFor("CREATE VISUAL V AS PIE (SOURCE = (SELECT region, SUM(amt) AS amt FROM #sales GROUP BY region), MAPPINGS (LABEL = region, VALUE = amt));");
        Assert.Null(pieDefault!.DataLabelFontSize);

        var pieStyled = await PlanFor("CREATE VISUAL V AS PIE (SOURCE = (SELECT region, SUM(amt) AS amt FROM #sales GROUP BY region), MAPPINGS (LABEL = region, VALUE = amt), OPTIONS (DATA_LABELS = ON WITH (FONT_SIZE = 19)));");
        Assert.Equal(19d, pieStyled!.DataLabelFontSize);

        var funnelStyled = await PlanFor("CREATE VISUAL V AS FUNNEL (SOURCE = (SELECT region, SUM(amt) AS amt FROM #sales GROUP BY region), MAPPINGS (CATEGORY = region, VALUE = amt), OPTIONS (DATA_LABELS = ON WITH (FONT_SIZE = 18)));");
        Assert.Equal(18d, funnelStyled!.DataLabelFontSize);

        var heatmapStyled = await PlanFor("CREATE VISUAL V AS HEATMAP (SOURCE = #sales, MAPPINGS (X = region, Y = product, VALUE = amt), OPTIONS (DATA_LABELS = ON WITH (FONT_SIZE = 16)));");
        Assert.Equal(16d, heatmapStyled!.DataLabelFontSize);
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
