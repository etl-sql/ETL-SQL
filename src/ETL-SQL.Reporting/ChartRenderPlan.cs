using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization;
using ETL_SQL.Reporting.Renderers;
using ETL_SQL.Reporting.Semantics;
using ETL_SQL.Reporting.Semantics.Runtime;

namespace ETL_SQL.Reporting;

/// <summary>
/// Compact, browser-safe render plan projected from a server-resolved <see cref="PlotPlan"/>
/// for the client-side 1:1 SVG chart painter. Carries zero raw data-shaping or aggregation logic:
/// scales, ticks, formatted labels, overlays, colors, and theme flags are all pre-resolved in C#.
/// </summary>
public sealed record ChartRenderPlan(
    [property: JsonPropertyName("v")] int Version,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("dark")] bool IsDark,
    [property: JsonPropertyName("summary")] string AccessibleSummary)
{
    [JsonPropertyName("t")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Transposed { get; init; }

    [JsonPropertyName("x")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ChartRenderAxis? XAxis { get; init; }

    [JsonPropertyName("y")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ChartRenderAxis? YAxis { get; init; }

    [JsonPropertyName("y2")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ChartRenderAxis? Y2Axis { get; init; }

    [JsonPropertyName("layers")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ChartRenderLayer>? Layers { get; init; }

    [JsonPropertyName("ir")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public double InnerRadius { get; init; }

    [JsonPropertyName("slices")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ChartRenderSlice>? Slices { get; init; }

    [JsonPropertyName("legend")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ChartRenderLegendItem>? Legend { get; init; }

    [JsonPropertyName("wfBars")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ChartRenderWaterfallBar>? WaterfallBars { get; init; }

    [JsonPropertyName("wfConn")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ShowConnectors { get; init; }

    [JsonPropertyName("wfConnColor")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ConnectorColor { get; init; }

    [JsonPropertyName("boxes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ChartRenderBox>? Boxes { get; init; }

    [JsonPropertyName("showMean")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ShowMean { get; init; }

    [JsonPropertyName("meanColor")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MeanColor { get; init; }

    [JsonPropertyName("cells")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ChartRenderHeatCell>? Cells { get; init; }

    [JsonPropertyName("showLabels")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ShowLabels { get; init; }

    [JsonPropertyName("cellBorder")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CellBorder { get; init; }

    [JsonPropertyName("cellBorderColor")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CellBorderColor { get; init; }

    [JsonPropertyName("cellBorderW")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? CellBorderWidth { get; init; }

    [JsonPropertyName("fShape")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FunnelShape { get; init; }

    [JsonPropertyName("showVal")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ShowValues { get; init; }

    [JsonPropertyName("showPct")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ShowPercent { get; init; }

    /// <summary>Pie/donut legend side: <c>right</c>, <c>left</c>, <c>top</c>, <c>bottom</c> or <c>none</c>;
    /// null lets the painter choose from the tile's shape.</summary>
    [JsonPropertyName("lp")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LegendPosition { get; init; }

    [JsonPropertyName("gauge")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ChartRenderGauge? Gauge { get; init; }

    [JsonPropertyName("tree")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ChartRenderTreeNode>? TreeNodes { get; init; }

    [JsonPropertyName("tLabelMin")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? TreeLabelMinSize { get; init; }

    [JsonPropertyName("tOverflow")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TreeLabelOverflow { get; init; }

    [JsonPropertyName("axFs")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? AxisFontSize { get; init; }

    [JsonPropertyName("axTitleFs")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? AxisTitleFontSize { get; init; }

    [JsonPropertyName("axColor")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AxisFontColor { get; init; }

    [JsonPropertyName("sizeScale")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ChartRenderSizeScale? SizeScale { get; init; }

    [JsonPropertyName("dlFs")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? DataLabelFontSize { get; init; }
}

public sealed record ChartRenderSizeStop(
    [property: JsonPropertyName("v")] double Value,
    [property: JsonPropertyName("r")] double Radius,
    [property: JsonPropertyName("l")] string Label);

public sealed record ChartRenderSizeScale(
    [property: JsonPropertyName("min")] double Min,
    [property: JsonPropertyName("max")] double Max,
    [property: JsonPropertyName("minR")] double MinRadius,
    [property: JsonPropertyName("maxR")] double MaxRadius)
{
    [JsonPropertyName("title")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Title { get; init; }

    [JsonPropertyName("id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Identity { get; init; }

    [JsonPropertyName("stops")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ChartRenderSizeStop>? Stops { get; init; }
}

/// <summary>
/// A resolved gauge. Geometry is left to the painter, which sizes the arc, stroke and text to the
/// tile; value, range, colors and goal positions are the ones the server SVG draws.
/// </summary>
public sealed record ChartRenderGauge(
    [property: JsonPropertyName("style")] string Style,
    [property: JsonPropertyName("ratio")] double Ratio,
    [property: JsonPropertyName("vt")] string ValueText,
    [property: JsonPropertyName("c")] string Color,
    [property: JsonPropertyName("min")] string MinText,
    [property: JsonPropertyName("max")] string MaxText,
    [property: JsonPropertyName("lpos")] string LabelPosition)
{
    [JsonPropertyName("label")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Label { get; init; }

    [JsonPropertyName("goals")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ChartRenderGaugeGoal>? Goals { get; init; }
}

public sealed record ChartRenderGaugeGoal(
    [property: JsonPropertyName("ratio")] double Ratio,
    [property: JsonPropertyName("l")] string Label,
    [property: JsonPropertyName("vt")] string ValueText,
    [property: JsonPropertyName("s")] bool Secondary);

/// <summary>One treemap node; <c>p</c> is the index of its parent in the same list, or -1.</summary>
public sealed record ChartRenderTreeNode(
    [property: JsonPropertyName("r")] int RowIndex,
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("p")] int ParentIndex,
    [property: JsonPropertyName("w")] double Weight,
    [property: JsonPropertyName("c")] string Color,
    [property: JsonPropertyName("d")] int Depth);

public sealed record ChartRenderSlice(
    [property: JsonPropertyName("r")] int RowIndex,
    [property: JsonPropertyName("l")] string Label,
    [property: JsonPropertyName("v")] double Value,
    [property: JsonPropertyName("vl")] string ValueLabel,
    [property: JsonPropertyName("pct")] double Percent,
    [property: JsonPropertyName("c")] string Color);

public sealed record ChartRenderTick(
    [property: JsonPropertyName("v")] double Value,
    [property: JsonPropertyName("l")] string Label);

public sealed record ChartRenderAxis(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("min")] double Min,
    [property: JsonPropertyName("max")] double Max,
    [property: JsonPropertyName("ticks")] IReadOnlyList<ChartRenderTick> Ticks)
{
    [JsonPropertyName("cats")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Categories { get; init; }

    [JsonPropertyName("title")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Title { get; init; }

    [JsonPropertyName("rev")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Reverse { get; init; }
}

public sealed record ChartRenderPoint(
    [property: JsonPropertyName("r")] int RowIndex,
    [property: JsonPropertyName("x")] double X,
    [property: JsonPropertyName("y")] double Y)
{
    [JsonPropertyName("c")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Color { get; init; }

    [JsonPropertyName("l")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Label { get; init; }

    [JsonPropertyName("xl")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? XLabel { get; init; }

    [JsonPropertyName("yl")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? YLabel { get; init; }

    [JsonPropertyName("sz")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? SizeRadius { get; init; }

    [JsonPropertyName("sl")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SizeLabel { get; init; }

    [JsonPropertyName("g")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsGap { get; init; }
}

public sealed record ChartRenderLayer(
    [property: JsonPropertyName("mark")] string Mark,
    [property: JsonPropertyName("pts")] IReadOnlyList<ChartRenderPoint> Points)
{
    [JsonPropertyName("series")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SeriesKey { get; init; }

    [JsonPropertyName("color")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Color { get; init; }

    [JsonPropertyName("dash")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? StrokeDash { get; init; }

    [JsonPropertyName("smooth")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Smooth { get; init; }

    [JsonPropertyName("overlay")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsOverlay { get; init; }

    [JsonPropertyName("y2")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool UseY2 { get; init; }

    [JsonPropertyName("label")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Label { get; init; }

    [JsonPropertyName("dlPos")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DataLabelPosition { get; init; }

    [JsonPropertyName("dlColor")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DataLabelColor { get; init; }

    [JsonPropertyName("dlFs")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? DataLabelFontSize { get; init; }
}

public sealed record ChartRenderLegendItem(
    [property: JsonPropertyName("key")] string SeriesKey,
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("color")] string Color);

public sealed record ChartRenderWaterfallBar(
    [property: JsonPropertyName("r")] int RowIndex,
    [property: JsonPropertyName("x")] int XIndex,
    [property: JsonPropertyName("y0")] double Start,
    [property: JsonPropertyName("y1")] double End,
    [property: JsonPropertyName("c")] string Color,
    [property: JsonPropertyName("xl")] string Category,
    [property: JsonPropertyName("yl")] string DeltaLabel);

public sealed record ChartRenderBox(
    [property: JsonPropertyName("r")] int RowIndex,
    [property: JsonPropertyName("x")] int XIndex,
    [property: JsonPropertyName("xl")] string Category,
    [property: JsonPropertyName("low")] double Low,
    [property: JsonPropertyName("q1")] double Q1,
    [property: JsonPropertyName("med")] double Median,
    [property: JsonPropertyName("q3")] double Q3,
    [property: JsonPropertyName("high")] double High,
    [property: JsonPropertyName("fill")] string Fill,
    [property: JsonPropertyName("stroke")] string Stroke)
{
    [JsonPropertyName("mean")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? Mean { get; init; }
}

public sealed record ChartRenderHeatCell(
    [property: JsonPropertyName("r")] int RowIndex,
    [property: JsonPropertyName("x")] int XIndex,
    [property: JsonPropertyName("y")] int YIndex,
    [property: JsonPropertyName("c")] string Color,
    [property: JsonPropertyName("xl")] string XLabel,
    [property: JsonPropertyName("yl")] string YLabel)
{
    [JsonPropertyName("vl")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ValueLabel { get; init; }
}

/// <summary>
/// Projects eligible <see cref="PlotPlan"/> instances (Phase 1: <c>BAR</c>, <c>HBAR</c>, <c>LINE</c>,
/// <c>AREA</c>, <c>SCATTER</c>, <c>COMBO</c>, <c>PIE</c>, <c>DONUT</c>; Phase 2: <c>WATERFALL</c>,
/// <c>BOXPLOT</c>, <c>HEATMAP</c>, <c>FUNNEL</c>) into a compact <see cref="ChartRenderPlan"/> for the
/// 1:1 browser painter. Unsupported visual types return <see langword="null"/> and continue using <c>nativeSvg</c>.
/// </summary>
internal static class ChartRenderPlanBuilder
{
    private static readonly string[] DefaultPalette =
        ["#6366f1", "#10b981", "#f59e0b", "#ef4444", "#8b5cf6", "#06b6d4", "#ec4899", "#84cc16"];

    public static ChartRenderPlan? TryBuild(VisualManifest visual)
    {
        // TREEMAP is a focused layout with no PlotPlan; its nodes come from the specialized renderer.
        if (string.Equals(visual.VisualType, "TREEMAP", StringComparison.OrdinalIgnoreCase))
            return TryBuildTreemap(visual);

        var plan = visual.PlotPlan;
        if (plan is null) return null;
        if (!plan.Facets.IsDefaultOrEmpty || plan.Layers.IsDefaultOrEmpty) return null;

        var visualType = (visual.VisualType ?? string.Empty).ToUpperInvariant();
        if (visualType is "PIE" or "DONUT")
            return TryBuildPolar(visual, plan, visualType == "DONUT");
        if (visualType is "WATERFALL")
            return TryBuildWaterfall(visual, plan);
        if (visualType is "BOXPLOT")
            return TryBuildBoxPlot(visual, plan);
        if (visualType is "HEATMAP")
            return TryBuildHeatMap(visual, plan);
        if (visualType is "FUNNEL")
            return TryBuildFunnel(visual, plan);
        if (visualType is "GAUGE")
            return TryBuildGauge(visual, plan);

        if (visualType is not ("BAR" or "HBAR" or "HORIZONTALBAR" or "LINE" or "AREA" or "SCATTER" or "BUBBLE" or "COMBO"))
            return null;

        var transposed = visualType is "HBAR" or "HORIZONTALBAR"
            || plan.Coordinate?.Kind == CoordinateKind.TransposedCartesian;
        if (plan.Coordinate is not null && plan.Coordinate.Kind is not (CoordinateKind.Cartesian or CoordinateKind.TransposedCartesian))
            return null;

        var xScale = plan.Scales.FirstOrDefault(s => s.Channel == FieldChannel.X);
        var yScale = plan.Scales.FirstOrDefault(s => s.Channel == FieldChannel.Y);
        var y2Scale = plan.Scales.FirstOrDefault(s => s.Channel == FieldChannel.Y2);

        // Phase 1+ scope: unstacked Rect / Line / Area / Point / Rule layers without connected decorations,
        // ribbons, position adjustments, or encodings the painter does not draw. Anything outside that scope
        // must fall back to nativeSvg — painting it would silently drop meaning the server resolved.
        foreach (var layer in plan.Layers)
        {
            if (layer.Mark is not (MarkKind.Rect or MarkKind.Line or MarkKind.Area or MarkKind.Point or MarkKind.Rule))
                return null;
            if (layer.Stack != StackMode.None) return null;
            if (!layer.Connections.IsDefaultOrEmpty || layer.ConnectionDecorations || layer.AreaRibbon || layer.AreaConfidence)
                return null;
            if (layer.Position is not null && layer.Position.Kind != PositionAdjustmentKind.Identity) return null;
            if (!layer.Data.All(datum => datum.Channels.All(c => IsPaintableCartesianChannel(c.Channel, y2Scale is not null, layer.Mark))))
                return null;
        }

        if (plan.Scales.Any(s => s.Channel is FieldChannel.Opacity or FieldChannel.Shape))
            return null;
        if (xScale is null || yScale is null) return null;
        if (xScale.Kind is not (ScaleKind.Band or ScaleKind.Linear)) return null;
        if (yScale.Kind != ScaleKind.Linear) return null;
        if (y2Scale is not null && y2Scale.Kind != ScaleKind.Linear) return null;

        var xAxis = BuildAxis(xScale);
        var yAxis = BuildAxis(yScale);
        var y2Axis = y2Scale is not null ? BuildAxis(y2Scale) : null;
        if (xAxis is null || yAxis is null) return null;

        // Same title precedence as PlotPlanSvgRenderer: the scale's own title, then the authored axis label.
        xAxis = xAxis with { Title = xAxis.Title ?? GetStyle(plan, "axis:x:label") ?? GetStyle(plan, "axis:x:title") };
        yAxis = yAxis with { Title = yAxis.Title ?? GetStyle(plan, "axis:y:label") ?? GetStyle(plan, "axis:y:title") };

        // The transposed painter draws one band axis of bars against one value axis. Reference rules,
        // grouped bar layers, a secondary axis and reversed axes are not drawn there yet.
        if (transposed && (xScale.Kind != ScaleKind.Band || y2Axis is not null || xAxis.Reverse || yAxis.Reverse
            || plan.Layers.Length != 1 || plan.Layers[0].Mark != MarkKind.Rect))
            return null;

        // Overlays the painter draws as rules or lines are fine; point annotations, reference bands and
        // forecast confidence/anomaly marks are not drawn there, so those charts keep the server SVG.
        if (plan.Layers.Any(layer => GetLayerStyle(layer, "overlayType") is
                "AnnotationPoint" or "ReferenceBand" or "ForecastConfidence" or "ForecastAnomaly"))
            return null;

        var paletteByKey = BuildPaletteMap(plan, visual);
        var isDark = IsDarkTheme(plan);
        var smoothLine = IsStyleOn(plan, "SMOOTH");
        var showDataLabels = IsStyleOn(plan, "DATA_LABELS");
        var dataLabelPos = showDataLabels
            ? (GetStyle(plan, "DATA_LABELS:POSITION") ?? (transposed ? "INSIDE_END" : "OUTSIDE_TOP")).ToUpperInvariant()
            : null;
        var dataLabelColor = showDataLabels ? GetStyle(plan, "DATA_LABELS:COLOR") : null;
        var dataLabelFormat = showDataLabels ? GetStyle(plan, "DATA_LABELS:FORMAT") : null;
        var dataLabelFontSize = showDataLabels ? TryParseFontSize(GetStyle(plan, "DATA_LABELS:FONT_SIZE"), 5d, 72d) : null;
        var sizeScaleInfo = ResolvePointSizeScale(plan);

        var layers = new List<ChartRenderLayer>(plan.Layers.Length);
        var seriesIndex = 0;

        foreach (var layer in plan.Layers)
        {
            var isOverlay = !layer.Style.IsDefaultOrEmpty &&
                layer.Style.Any(t => t.Name.Equals("overlayType", StringComparison.OrdinalIgnoreCase));
            var overlayColor = GetLayerStyle(layer, "color");
            var overlayLineStyle = GetLayerStyle(layer, "lineStyle");
            var overlayLabel = GetLayerStyle(layer, "label");
            var overlayType = GetLayerStyle(layer, "overlayType");
            var usesY2 = y2Axis is not null && layer.Data.Any(d => d.Channels.Any(c => c.Channel == FieldChannel.Y2));

            var mark = layer.Mark switch
            {
                MarkKind.Rect => "rect",
                MarkKind.Area => "area",
                MarkKind.Point => "point",
                MarkKind.Rule => "rule",
                _ => "line"
            };
            if (isOverlay && overlayType is "Goal" or "ReferenceLine" or "Average")
                mark = "rule";

            var defaultColor = overlayColor
                ?? (!string.IsNullOrWhiteSpace(layer.SeriesKey) && paletteByKey.TryGetValue(layer.SeriesKey, out var sc) ? sc : null)
                ?? plan.Series.FirstOrDefault(s => string.Equals(s.Key, layer.SeriesKey, StringComparison.OrdinalIgnoreCase))?.Color
                ?? DefaultPalette[seriesIndex % DefaultPalette.Length];

            var points = new List<ChartRenderPoint>(layer.Data.Length);
            for (var i = 0; i < layer.Data.Length; i++)
            {
                var datum = layer.Data[i];
                var xChan = datum.Channels.FirstOrDefault(c => c.Channel == FieldChannel.X);
                var yChan = usesY2
                    ? datum.Channels.FirstOrDefault(c => c.Channel == FieldChannel.Y2) ?? datum.Channels.FirstOrDefault(c => c.Channel == FieldChannel.Y)
                    : datum.Channels.FirstOrDefault(c => c.Channel == FieldChannel.Y) ?? datum.Channels.FirstOrDefault(c => c.Channel == FieldChannel.Y2);
                var colorChan = datum.Channels.FirstOrDefault(c => c.Channel == FieldChannel.Color);

                double xVal;
                string? xLabel = null;
                if (xScale.Kind == ScaleKind.Band)
                {
                    var cat = xChan?.Value.Text ?? xChan?.DisplayValue ?? xChan?.Value.ToString() ?? string.Empty;
                    xLabel = cat;
                    var idx = FindCategoryIndex(xScale.Categories, cat);
                    if (idx < 0) idx = i;
                    xVal = idx;
                }
                else
                {
                    if (!TryToDouble(xChan?.Value, out xVal))
                    {
                        if (datum.IsGap) xVal = i;
                        else continue;
                    }
                    xLabel = xChan?.DisplayValue ?? FormatPlainNumber(xVal);
                }

                if (!TryToDouble(yChan?.Value, out var yVal))
                {
                    if (datum.IsGap)
                        points.Add(new ChartRenderPoint(datum.RowIndex, xVal, 0) { IsGap = true, XLabel = xLabel });
                    continue;
                }

                var yLabel = yChan?.DisplayValue ?? FormatPlainNumber(yVal);
                string? pointColor = null;
                if (mark is "rect" or "point")
                {
                    var colorKey = colorChan?.Value.Text ?? colorChan?.DisplayValue ?? (mark == "rect" ? xLabel : null);
                    pointColor = datum.SegmentColor
                        ?? (!string.IsNullOrWhiteSpace(colorKey) && paletteByKey.TryGetValue(colorKey, out var catColor) ? catColor : null)
                        ?? defaultColor;
                }

                string? dlText = null;
                var textChan = mark == "point" ? datum.Channels.FirstOrDefault(c => c.Channel == FieldChannel.Text) : null;
                if (showDataLabels && !isOverlay)
                {
                    var textVal = textChan?.DisplayValue ?? textChan?.Value.Text;
                    dlText = !string.IsNullOrWhiteSpace(textVal)
                        ? textVal
                        : !string.IsNullOrWhiteSpace(dataLabelFormat)
                            ? FormatWithHint(yVal, dataLabelFormat)
                            : yLabel;
                }

                double? sizeRadius = null;
                string? sizeLabel = null;
                if (mark == "point" && !isOverlay && sizeScaleInfo.HasRadius)
                {
                    var sizeChan = datum.Channels.FirstOrDefault(c => c.Channel == FieldChannel.Size);
                    double? rawSize = TryToDouble(sizeChan?.Value, out var parsedSize) ? parsedSize : null;
                    sizeRadius = sizeScaleInfo.ComputeRadius(rawSize);
                    if (sizeScaleInfo.Scale is not null)
                    {
                        sizeLabel = sizeChan?.DisplayValue ?? (rawSize.HasValue ? FormatPlainNumber(rawSize.Value) : null);
                    }
                }

                var pointLabel = textChan?.DisplayValue ?? textChan?.Value.Text;
                if (!string.IsNullOrWhiteSpace(pointLabel) && !string.IsNullOrWhiteSpace(sizeLabel))
                {
                    xLabel = pointLabel;
                }

                points.Add(new ChartRenderPoint(datum.RowIndex, xVal, yVal)
                {
                    Color = pointColor,
                    Label = dlText,
                    XLabel = xLabel,
                    YLabel = yLabel,
                    SizeRadius = sizeRadius,
                    SizeLabel = sizeLabel,
                    IsGap = datum.IsGap
                });
            }

            if (points.Count == 0) continue;

            var dash = overlayLineStyle?.ToUpperInvariant() switch
            {
                "DASHED" or "DASH" => "6,4",
                "DOTTED" or "DOT" => "2,3",
                _ => null
            };

            layers.Add(new ChartRenderLayer(mark, points)
            {
                SeriesKey = layer.SeriesKey,
                Color = defaultColor,
                StrokeDash = dash,
                Smooth = !isOverlay && mark is "line" or "area" && smoothLine,
                IsOverlay = isOverlay,
                UseY2 = usesY2,
                Label = overlayLabel,
                DataLabelPosition = !isOverlay ? dataLabelPos : null,
                DataLabelColor = !isOverlay ? dataLabelColor : null,
                DataLabelFontSize = !isOverlay ? dataLabelFontSize : null
            });

            if (!isOverlay) seriesIndex++;
        }

        if (layers.Count == 0) return null;

        IReadOnlyList<ChartRenderLegendItem>? legend = null;
        if (!plan.Legend.IsDefaultOrEmpty && plan.Legend.Length > 1)
        {
            legend = plan.Legend
                .OrderBy(item => item.Order)
                .Select(item => new ChartRenderLegendItem(item.SeriesKey, item.Label, item.Color))
                .ToList();
        }

        return new ChartRenderPlan(
            Version: 1,
            Kind: "cartesian",
            IsDark: isDark,
            AccessibleSummary: plan.AccessibleSummary ?? plan.Title ?? visual.Name)
        {
            Transposed = transposed,
            XAxis = xAxis,
            YAxis = yAxis,
            Y2Axis = y2Axis,
            Layers = layers,
            Legend = legend,
            AxisFontSize = TryParseFontSize(GetStyle(plan, "AXIS_FONT_SIZE"), 5d, 48d),
            AxisTitleFontSize = TryParseFontSize(GetStyle(plan, "AXIS_TITLE_FONT_SIZE"), 5d, 48d),
            AxisFontColor = ResolveAxisFontColor(plan),
            SizeScale = sizeScaleInfo.Scale
        };
    }

    private static ChartRenderPlan? TryBuildPolar(VisualManifest visual, PlotPlan plan, bool isDonut)
    {
        var arcLayer = plan.Layers.FirstOrDefault(l => l.Mark == MarkKind.Arc);
        if (arcLayer is null || arcLayer.Data.IsDefaultOrEmpty) return null;
        if (arcLayer.Stack != StackMode.None) return null;

        var paletteByKey = BuildPaletteMap(plan, visual);
        var rawSlices = new List<(int RowIndex, string Label, double Value, string ValueLabel, string Color)>();
        double total = 0;

        for (var i = 0; i < arcLayer.Data.Length; i++)
        {
            var datum = arcLayer.Data[i];
            if (datum.IsGap) continue;
            var labelChan = datum.Channels.FirstOrDefault(c => c.Channel == FieldChannel.Theta)
                ?? datum.Channels.FirstOrDefault(c => c.Channel == FieldChannel.Color)
                ?? datum.Channels.FirstOrDefault(c => c.Channel == FieldChannel.X);
            var valChan = datum.Channels.FirstOrDefault(c => c.Channel == FieldChannel.Radius)
                ?? datum.Channels.FirstOrDefault(c => c.Channel == FieldChannel.Y);
            if (!TryToDouble(valChan?.Value, out var val) || val <= 0) continue;

            var label = labelChan?.Value.Text ?? labelChan?.DisplayValue ?? $"Slice {i + 1}";
            var valueLabel = valChan?.DisplayValue ?? FormatPlainNumber(val);
            var color = datum.SegmentColor
                ?? (paletteByKey.TryGetValue(label, out var mapped) ? mapped : null)
                ?? DefaultPalette[i % DefaultPalette.Length];

            rawSlices.Add((datum.RowIndex, label, val, valueLabel, color));
            total += val;
        }

        if (rawSlices.Count == 0 || total <= 0) return null;

        var slices = rawSlices
            .Select(s => new ChartRenderSlice(
                s.RowIndex,
                s.Label,
                s.Value,
                s.ValueLabel,
                Math.Round(s.Value / total * 100.0, 1),
                s.Color))
            .ToList();

        var innerRadius = isDonut
            ? Math.Clamp((double)(plan.Coordinate?.InnerRadius ?? 0.55m), 0.2, 0.85)
            : 0.0;

        // Same switches the server legend reads: LEGEND = OFF hides it, LEGEND_POSITION (or a side
        // given as LEGEND) places it. Anything else is left to the painter, which knows the tile.
        var legendSetting = GetStyle(plan, "LEGEND")?.Trim().ToUpperInvariant();
        var legendOff = legendSetting is "OFF" or "FALSE" or "0";
        var authoredSide = (GetStyle(plan, "LEGEND_POSITION")?.Trim().ToUpperInvariant()
            ?? (legendSetting is "TOP" or "BOTTOM" or "LEFT" or "RIGHT" ? legendSetting : null));
        var legendPosition = legendOff
            ? "none"
            : authoredSide is "TOP" or "BOTTOM" or "LEFT" or "RIGHT" ? authoredSide.ToLowerInvariant() : null;

        return new ChartRenderPlan(
            Version: 1,
            Kind: "polar",
            IsDark: IsDarkTheme(plan),
            AccessibleSummary: plan.AccessibleSummary ?? plan.Title ?? visual.Name)
        {
            InnerRadius = innerRadius,
            Slices = slices,
            LegendPosition = legendPosition,
            DataLabelFontSize = TryParseFontSize(GetStyle(plan, "DATA_LABELS:FONT_SIZE"), 5d, 72d)
        };
    }

    private static ChartRenderPlan? TryBuildTreemap(VisualManifest visual)
    {
        var inputs = SpecializedNativeSvgRenderer.ResolveTreemapPaintInputs(visual);
        if (inputs is null || inputs.Nodes.Count == 0) return null;
        return new ChartRenderPlan(
            Version: 1,
            Kind: "treemap",
            IsDark: inputs.IsDark,
            AccessibleSummary: inputs.Summary)
        {
            TreeNodes = inputs.Nodes
                .Select(node => new ChartRenderTreeNode(node.Row, node.Id, node.ParentIndex, node.Weight, node.Color, node.Depth))
                .ToList(),
            TreeLabelMinSize = inputs.LabelMinSize,
            TreeLabelOverflow = inputs.LabelOverflow
        };
    }

    /// <summary>
    /// Mirrors <c>PlotPlanSvgRenderer.RenderGauge</c>: same value channel, range, style, color, goal
    /// lines and formatted value text. Micro-chart gauges stay on the server SVG.
    /// </summary>
    private static ChartRenderPlan? TryBuildGauge(VisualManifest visual, PlotPlan plan)
    {
        if (GetStyle(plan, "MICRO_CHART") is not null) return null;
        var layout = plan.Layers.Select(layer => GetLayerStyle(layer, "layout")).FirstOrDefault(value => value is not null);
        if (!string.Equals(layout, "gauge", StringComparison.OrdinalIgnoreCase)) return null;
        var datum = plan.Layers[0].Data.FirstOrDefault(item => !item.IsGap);
        if (datum is null) return null;

        ChartValue? Channel(FieldChannel channel) => datum.Channels.FirstOrDefault(c => c.Channel == channel)?.Value;
        string? Display(FieldChannel channel)
        {
            var found = datum.Channels.FirstOrDefault(c => c.Channel == channel);
            return found is null ? null : found.DisplayValue ?? PlotPlanResolver.Display(found.Value);
        }

        var value = PlotPlanResolver.Number(Channel(FieldChannel.Radius) ?? ChartValue.Null()) ?? 0m;
        var scale = plan.Scales.FirstOrDefault(item => item.Channel == FieldChannel.Radius);
        var minimum = scale?.Domain.Length > 0 ? PlotPlanResolver.Number(scale.Domain[0]) ?? 0m : 0m;
        var maximum = scale?.Domain.Length > 1 ? PlotPlanResolver.Number(scale.Domain[^1]) ?? 100m : 100m;
        double RatioOf(decimal v) => maximum <= minimum ? 0d : (double)Math.Clamp((v - minimum) / (maximum - minimum), 0m, 1m);

        var style = (GetStyle(plan, "GAUGE_STYLE") ?? "PROGRESS").Trim().Replace('-', '_').ToUpperInvariant();
        var kind = style switch
        {
            "BAR" => "bar",
            "RING" => "ring",
            "NEEDLE" => "needle",
            "SEMI_CIRCLE" or "SEMICIRCLE" => "semi",
            _ => "progress"
        };
        var color = PlotPlanSvgRenderer.SafePaint(GetStyle(plan, "COLOR"), plan.Palette.FirstOrDefault()?.Color ?? "#5470c6");

        var goals = new List<ChartRenderGaugeGoal>();
        var goal = PlotPlanResolver.Number(Channel(FieldChannel.Detail) ?? ChartValue.Null());
        if (!goal.HasValue && decimal.TryParse(GetStyle(plan, "GOAL"), NumberStyles.Number, CultureInfo.InvariantCulture, out var gVal))
            goal = gVal;
        if (goal.HasValue)
            goals.Add(new ChartRenderGaugeGoal(RatioOf(goal.Value),
                Display(FieldChannel.Low) ?? GetStyle(plan, "GOAL_LABEL") ?? "Goal", PlotPlanSvgRenderer.N(goal.Value), false));
        var goal2 = PlotPlanResolver.Number(Channel(FieldChannel.High) ?? ChartValue.Null());
        if (!goal2.HasValue && decimal.TryParse(GetStyle(plan, "GOAL2"), NumberStyles.Number, CultureInfo.InvariantCulture, out var g2Val))
            goal2 = g2Val;
        if (goal2.HasValue)
            goals.Add(new ChartRenderGaugeGoal(RatioOf(goal2.Value),
                Display(FieldChannel.ConfidenceLow) ?? GetStyle(plan, "GOAL2_LABEL") ?? "Goal 2", PlotPlanSvgRenderer.N(goal2.Value), true));

        var labelPosition = (GetStyle(plan, "LABEL_POSITION") ?? GetStyle(plan, "DATA_LABELS:POSITION") ?? "CENTER")
            .Trim().ToLowerInvariant();
        var label = Display(FieldChannel.Text);

        return new ChartRenderPlan(
            Version: 1,
            Kind: "gauge",
            IsDark: IsDarkTheme(plan),
            AccessibleSummary: plan.AccessibleSummary ?? plan.Title ?? visual.Name)
        {
            Gauge = new ChartRenderGauge(kind, RatioOf(value), PlotPlanSvgRenderer.FormatGaugeValue(value, plan), color,
                PlotPlanSvgRenderer.N(minimum), PlotPlanSvgRenderer.N(maximum), labelPosition)
            {
                Label = string.IsNullOrWhiteSpace(label) ? null : label,
                Goals = goals.Count > 0 ? goals : null
            }
        };
    }

    private static ChartRenderPlan? TryBuildWaterfall(VisualManifest visual, PlotPlan plan)
    {
        if (plan.Layers.Length != 1) return null;
        var layer = plan.Layers[0];
        if (layer.Data.IsDefaultOrEmpty) return null;

        var isHorizontal = plan.Coordinate?.Kind == CoordinateKind.TransposedCartesian
            || string.Equals(GetStyle(plan, "ORIENTATION"), "HORIZONTAL", StringComparison.OrdinalIgnoreCase)
            || string.Equals(GetLayerStyle(layer, "orientation"), "horizontal", StringComparison.OrdinalIgnoreCase);
        if (isHorizontal) return null;

        var xScale = plan.Scales.FirstOrDefault(s => s.Channel == FieldChannel.X);
        var yScale = plan.Scales.FirstOrDefault(s => s.Channel == FieldChannel.Y);
        if (xScale is null || yScale is null || xScale.Kind != ScaleKind.Band || yScale.Kind != ScaleKind.Linear)
            return null;

        var xAxis = BuildAxis(xScale);
        var yAxis = BuildAxis(yScale);
        if (xAxis is null || yAxis is null) return null;
        xAxis = xAxis with { Title = xAxis.Title ?? GetStyle(plan, "axis:x:label") ?? GetStyle(plan, "axis:x:title") };
        yAxis = yAxis with { Title = yAxis.Title ?? GetStyle(plan, "axis:y:label") ?? GetStyle(plan, "axis:y:title") };

        var connectorOpt = GetStyle(plan, "CONNECTOR_LINES") ?? GetLayerStyle(layer, "connector_lines");
        var showConnectors = !string.Equals(connectorOpt, "OFF", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(connectorOpt, "FALSE", StringComparison.OrdinalIgnoreCase);
        // Paints go through the server renderer's SafePaint, so named colors resolve to the same hex
        // and unsafe values fall back exactly as they do in nativeSvg.
        var connectorColor = PlotPlanSvgRenderer.SafePaint(
            GetStyle(plan, "CONNECTOR_LINE_COLOR") ?? GetLayerStyle(layer, "connector_line_color"), "#9ca3af");

        var totalColor = PlotPlanSvgRenderer.SafePaint(GetStyle(plan, "COLOR_TOTAL") ?? GetLayerStyle(layer, "color_total"), "#2980b9");
        var subtotalColor = PlotPlanSvgRenderer.SafePaint(GetStyle(plan, "COLOR_SUBTOTAL") ?? GetLayerStyle(layer, "color_subtotal"), "#475569");
        var upColor = PlotPlanSvgRenderer.SafePaint(GetStyle(plan, "COLOR_UP") ?? GetStyle(plan, "COLOR_INCREASE")
            ?? GetLayerStyle(layer, "color_up") ?? GetLayerStyle(layer, "color_increase"), "#27ae60");
        var downColor = PlotPlanSvgRenderer.SafePaint(GetStyle(plan, "COLOR_DOWN") ?? GetStyle(plan, "COLOR_DECREASE")
            ?? GetLayerStyle(layer, "color_down") ?? GetLayerStyle(layer, "color_decrease"), "#e74c3c");

        var categories = xScale.Categories;
        var bars = new List<ChartRenderWaterfallBar>(layer.Data.Length);
        for (var i = 0; i < layer.Data.Length; i++)
        {
            var datum = layer.Data[i];
            if (datum.IsGap) continue;
            var startChan = datum.Channels.FirstOrDefault(c => c.Channel == FieldChannel.YStart)
                ?? datum.Channels.FirstOrDefault(c => c.Channel == FieldChannel.XStart);
            var endChan = datum.Channels.FirstOrDefault(c => c.Channel == FieldChannel.YEnd)
                ?? datum.Channels.FirstOrDefault(c => c.Channel == FieldChannel.XEnd);
            if (!TryToDouble(startChan?.Value, out var start) || !TryToDouble(endChan?.Value, out var end))
                continue;

            var barType = datum.Channels.FirstOrDefault(c => c.Channel == FieldChannel.Text)?.DisplayValue
                ?? datum.Channels.FirstOrDefault(c => c.Channel == FieldChannel.Text)?.Value.Text;
            var isTotal = string.Equals(barType, "TOTAL", StringComparison.OrdinalIgnoreCase);
            var isSubtotal = string.Equals(barType, "SUBTOTAL", StringComparison.OrdinalIgnoreCase);

            if (!isTotal && !isSubtotal)
            {
                var detailText = datum.Channels.FirstOrDefault(c => c.Channel == FieldChannel.Detail)?.DisplayValue
                    ?? datum.Channels.FirstOrDefault(c => c.Channel == FieldChannel.Detail)?.Value.Text;
                isTotal = Math.Abs(start) < 1e-6 && detailText is not null &&
                    (detailText.Equals("true", StringComparison.OrdinalIgnoreCase) || detailText == "1" || detailText.Equals("total", StringComparison.OrdinalIgnoreCase));
                isSubtotal = Math.Abs(start) < 1e-6 && detailText is not null &&
                    (detailText.Equals("subtotal", StringComparison.OrdinalIgnoreCase) || detailText.Equals("sub_total", StringComparison.OrdinalIgnoreCase));
            }

            var color = isTotal ? totalColor : isSubtotal ? subtotalColor : end >= start ? upColor : downColor;
            var cat = i < categories.Length ? categories[i] : $"Item {i + 1}";
            var delta = end - start;
            var deltaLabel = FormatPlainNumber(delta);
            bars.Add(new ChartRenderWaterfallBar(datum.RowIndex, i, start, end, color, cat, deltaLabel));
        }

        if (bars.Count == 0) return null;

        return new ChartRenderPlan(
            Version: 1,
            Kind: "waterfall",
            IsDark: IsDarkTheme(plan),
            AccessibleSummary: plan.AccessibleSummary ?? plan.Title ?? visual.Name)
        {
            XAxis = xAxis,
            YAxis = yAxis,
            WaterfallBars = bars,
            ShowConnectors = showConnectors,
            ConnectorColor = showConnectors ? connectorColor : null,
            AxisFontSize = TryParseFontSize(GetStyle(plan, "AXIS_FONT_SIZE"), 5d, 48d),
            AxisTitleFontSize = TryParseFontSize(GetStyle(plan, "AXIS_TITLE_FONT_SIZE"), 5d, 48d),
            AxisFontColor = ResolveAxisFontColor(plan)
        };
    }

    private static ChartRenderPlan? TryBuildBoxPlot(VisualManifest visual, PlotPlan plan)
    {
        if (plan.Layers.Length != 1) return null;
        var layer = plan.Layers[0];
        if (layer.Data.IsDefaultOrEmpty) return null;

        var isHorizontal = plan.Coordinate?.Kind == CoordinateKind.TransposedCartesian
            || string.Equals(GetStyle(plan, "ORIENTATION"), "HORIZONTAL", StringComparison.OrdinalIgnoreCase)
            || string.Equals(GetLayerStyle(layer, "orientation"), "horizontal", StringComparison.OrdinalIgnoreCase);
        var notchedOpt = GetStyle(plan, "NOTCHED") ?? GetLayerStyle(layer, "notched");
        var isNotched = string.Equals(notchedOpt, "ON", StringComparison.OrdinalIgnoreCase)
            || string.Equals(notchedOpt, "TRUE", StringComparison.OrdinalIgnoreCase)
            || notchedOpt == "1";
        var showViolinOpt = GetStyle(plan, "SHOW_VIOLIN") ?? GetStyle(plan, "VIOLIN")
            ?? GetLayerStyle(layer, "show_violin") ?? GetLayerStyle(layer, "violin");
        var boxStyleOpt = (GetStyle(plan, "BOX_STYLE") ?? GetLayerStyle(layer, "box_style") ?? "BOX").ToUpperInvariant();
        var showViolin = string.Equals(showViolinOpt, "ON", StringComparison.OrdinalIgnoreCase)
            || string.Equals(showViolinOpt, "TRUE", StringComparison.OrdinalIgnoreCase)
            || showViolinOpt == "1"
            || boxStyleOpt is "VIOLIN" or "BOTH";

        if (isHorizontal || isNotched || showViolin) return null;

        var xScale = plan.Scales.FirstOrDefault(s => s.Channel == FieldChannel.X);
        var yScale = plan.Scales.FirstOrDefault(s => s.Channel == FieldChannel.Y);
        if (xScale is null || yScale is null || xScale.Kind != ScaleKind.Band || yScale.Kind != ScaleKind.Linear)
            return null;

        var xAxis = BuildAxis(xScale);
        var yAxis = BuildAxis(yScale);
        if (xAxis is null || yAxis is null) return null;
        xAxis = xAxis with { Title = xAxis.Title ?? GetStyle(plan, "axis:x:label") ?? GetStyle(plan, "axis:x:title") };
        yAxis = yAxis with { Title = yAxis.Title ?? GetStyle(plan, "axis:y:label") ?? GetStyle(plan, "axis:y:title") };

        var showMeanOpt = GetStyle(plan, "SHOW_MEAN") ?? GetLayerStyle(layer, "show_mean");
        var showMean = string.Equals(showMeanOpt, "ON", StringComparison.OrdinalIgnoreCase)
            || string.Equals(showMeanOpt, "TRUE", StringComparison.OrdinalIgnoreCase)
            || showMeanOpt == "1";
        var meanColor = PlotPlanSvgRenderer.SafePaint(GetStyle(plan, "MEAN_COLOR") ?? GetLayerStyle(layer, "mean_color"), "#dc2626");

        var boxes = new List<ChartRenderBox>(layer.Data.Length);
        foreach (var datum in layer.Data)
        {
            if (datum.IsGap) continue;
            var lowChan = datum.Channels.FirstOrDefault(c => c.Channel == FieldChannel.Low);
            var q1Chan = datum.Channels.FirstOrDefault(c => c.Channel == FieldChannel.Q1);
            var medChan = datum.Channels.FirstOrDefault(c => c.Channel == FieldChannel.Median);
            var q3Chan = datum.Channels.FirstOrDefault(c => c.Channel == FieldChannel.Q3);
            var highChan = datum.Channels.FirstOrDefault(c => c.Channel == FieldChannel.High);
            if (!TryToDouble(lowChan?.Value, out var low)
                || !TryToDouble(q1Chan?.Value, out var q1)
                || !TryToDouble(medChan?.Value, out var med)
                || !TryToDouble(q3Chan?.Value, out var q3)
                || !TryToDouble(highChan?.Value, out var high))
                continue;

            var xChan = datum.Channels.FirstOrDefault(c => c.Channel == FieldChannel.X)
                ?? datum.Channels.FirstOrDefault(c => c.Channel == FieldChannel.Text);
            var category = xChan?.DisplayValue ?? xChan?.Value.Text;
            if (string.IsNullOrEmpty(category)) continue;
            var catIdx = FindCategoryIndex(xScale.Categories, category);
            if (catIdx < 0) continue;

            var meanChan = datum.Channels.FirstOrDefault(c => c.Channel == FieldChannel.Mean);
            double? mean = TryToDouble(meanChan?.Value, out var meanVal) ? meanVal : null;

            // The server colors a box only from COLOR:<category>, never from the series palette.
            var customColor = GetStyle(plan, "COLOR:" + category);
            var fill = PlotPlanSvgRenderer.SafePaint(customColor, "#93c5fd");
            var stroke = PlotPlanSvgRenderer.SafePaint(customColor, "#2563eb");

            boxes.Add(new ChartRenderBox(datum.RowIndex, catIdx, category, low, q1, med, q3, high, fill, stroke)
            {
                Mean = mean
            });
        }

        if (boxes.Count == 0) return null;

        return new ChartRenderPlan(
            Version: 1,
            Kind: "boxplot",
            IsDark: IsDarkTheme(plan),
            AccessibleSummary: plan.AccessibleSummary ?? plan.Title ?? visual.Name)
        {
            XAxis = xAxis,
            YAxis = yAxis,
            Boxes = boxes,
            ShowMean = showMean,
            MeanColor = showMean ? meanColor : null,
            AxisFontSize = TryParseFontSize(GetStyle(plan, "AXIS_FONT_SIZE"), 5d, 48d),
            AxisTitleFontSize = TryParseFontSize(GetStyle(plan, "AXIS_TITLE_FONT_SIZE"), 5d, 48d),
            AxisFontColor = ResolveAxisFontColor(plan)
        };
    }

    private static ChartRenderPlan? TryBuildHeatMap(VisualManifest visual, PlotPlan plan)
    {
        if (plan.Layers.Length != 1) return null;
        var layer = plan.Layers[0];
        if (layer.Data.IsDefaultOrEmpty) return null;

        var xScale = plan.Scales.FirstOrDefault(s => s.Channel == FieldChannel.X);
        var yScale = plan.Scales.FirstOrDefault(s => s.Channel == FieldChannel.Y);
        var valueScale = plan.Scales.FirstOrDefault(s => s.Channel == FieldChannel.Size);
        if (xScale is null || yScale is null || valueScale is null
            || xScale.Categories.IsDefaultOrEmpty || yScale.Categories.IsDefaultOrEmpty
            || valueScale.Domain.IsDefaultOrEmpty || valueScale.Domain.Length < 2)
            return null;

        var xAxis = BuildAxis(xScale);
        var yAxis = BuildAxis(yScale);
        if (xAxis is null || yAxis is null) return null;
        xAxis = xAxis with { Title = xAxis.Title ?? GetStyle(plan, "axis:x:label") ?? GetStyle(plan, "axis:x:title") };
        yAxis = yAxis with { Title = yAxis.Title ?? GetStyle(plan, "axis:y:label") ?? GetStyle(plan, "axis:y:title") };

        // Same color ramp as the server renderer (decimal math, SafePaint, InterpolateColor), so a
        // painted cell gets exactly the fill the nativeSvg cell would.
        var minimum = PlotPlanResolver.Number(valueScale.Domain[0]) ?? 0m;
        var maximum = PlotPlanResolver.Number(valueScale.Domain[^1]) ?? 1m;

        var range = valueScale.ColorRange;
        var lowColor = PlotPlanSvgRenderer.SafePaint(range?.Low ?? GetStyle(plan, "COLOR_LOW") ?? GetStyle(plan, "COLOR:low") ?? GetStyle(plan, "COLOR:min"), "#dbeafe");
        var highColor = PlotPlanSvgRenderer.SafePaint(range?.High ?? GetStyle(plan, "COLOR_HIGH") ?? GetStyle(plan, "COLOR:high") ?? GetStyle(plan, "COLOR:max"), "#1d4ed8");
        var rawMidColor = range?.Mid ?? GetStyle(plan, "COLOR_MID") ?? GetStyle(plan, "COLOR:mid");
        var midpointStr = GetStyle(plan, "MIDPOINT");
        decimal? midpoint = range?.Midpoint;
        if (midpoint is null && !string.IsNullOrWhiteSpace(midpointStr)
            && decimal.TryParse(midpointStr, NumberStyles.Number, CultureInfo.InvariantCulture, out var mp))
            midpoint = mp;
        var nullColor = PlotPlanSvgRenderer.SafePaint(range?.NullColor ?? GetStyle(plan, "NULL_COLOR"), "#f1f5f9");
        var isDiverging = range?.Kind == ColorRangeKind.Diverging || rawMidColor is not null || midpoint.HasValue;
        var midColor = isDiverging ? PlotPlanSvgRenderer.SafePaint(rawMidColor, "#ffffff") : null;

        var cellBorderOpt = GetStyle(plan, "CELL_BORDER") ?? GetLayerStyle(layer, "CELL_BORDER");
        var cellBorder = !string.Equals(cellBorderOpt, "OFF", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(cellBorderOpt, "FALSE", StringComparison.OrdinalIgnoreCase);
        var rawBorderColor = GetStyle(plan, "CELL_BORDER_COLOR") ?? GetLayerStyle(layer, "CELL_BORDER_COLOR");
        var cellBorderColor = string.IsNullOrWhiteSpace(rawBorderColor) ? null : PlotPlanSvgRenderer.SafePaint(rawBorderColor, "#ffffff");
        var cellBorderWidthStr = GetStyle(plan, "CELL_BORDER_WIDTH") ?? GetLayerStyle(layer, "CELL_BORDER_WIDTH");
        var cellBorderWidth = double.TryParse(cellBorderWidthStr, NumberStyles.Number, CultureInfo.InvariantCulture, out var bw) && bw >= 0 ? bw : 1.0;
        var showLabels = IsStyleOn(plan, "DATA_LABELS") || IsStyleOn(plan, "SHOW_VALUES");

        string ResolveCellColor(decimal v)
        {
            var ratio = maximum <= minimum ? 1m : Math.Clamp((v - minimum) / (maximum - minimum), 0m, 1m);
            if (midColor is not null)
            {
                var middle = midpoint.HasValue && maximum > minimum
                    ? Math.Clamp((midpoint.Value - minimum) / (maximum - minimum), 0m, 1m)
                    : 0.5m;
                return ratio <= middle
                    ? PlotPlanSvgRenderer.InterpolateColor(lowColor, midColor, middle == 0m ? 0m : ratio / middle)
                    : PlotPlanSvgRenderer.InterpolateColor(midColor, highColor, middle == 1m ? 1m : (ratio - middle) / (1m - middle));
            }
            return PlotPlanSvgRenderer.InterpolateColor(lowColor, highColor, ratio);
        }

        var cellMap = new Dictionary<(int X, int Y), (ResolvedDatum Datum, decimal? Value, string? Display)>();
        foreach (var datum in layer.Data)
        {
            if (datum.IsGap) continue;
            var xChan = datum.Channels.FirstOrDefault(c => c.Channel == FieldChannel.X);
            var yChan = datum.Channels.FirstOrDefault(c => c.Channel == FieldChannel.Y);
            var xName = xChan?.DisplayValue ?? xChan?.Value.Text;
            var yName = yChan?.DisplayValue ?? yChan?.Value.Text;
            var xIdx = xName is null ? -1 : FindCategoryIndex(xScale.Categories, xName);
            var yIdx = yName is null ? -1 : FindCategoryIndex(yScale.Categories, yName);
            if (xIdx < 0 || yIdx < 0) continue;
            var valChan = datum.Channels.FirstOrDefault(c => c.Channel == FieldChannel.Size);
            var val = PlotPlanResolver.Number(valChan?.Value ?? ChartValue.Null());
            cellMap[(xIdx, yIdx)] = (datum, val, valChan?.DisplayValue);
        }

        var cells = new List<ChartRenderHeatCell>(xScale.Categories.Length * yScale.Categories.Length);
        for (var yIdx = 0; yIdx < yScale.Categories.Length; yIdx++)
        {
            for (var xIdx = 0; xIdx < xScale.Categories.Length; xIdx++)
            {
                var xName = xScale.Categories[xIdx];
                var yName = yScale.Categories[yIdx];
                var found = cellMap.TryGetValue((xIdx, yIdx), out var cell);
                if (found && cell.Value.HasValue)
                {
                    var val = cell.Value.Value;
                    var vl = cell.Display ?? FormatPlainNumber((double)val);
                    cells.Add(new ChartRenderHeatCell(cell.Datum.RowIndex, xIdx, yIdx, ResolveCellColor(val), xName, yName)
                    {
                        ValueLabel = vl
                    });
                }
                else
                {
                    // A row with a null value is still that row: it stays clickable, as in nativeSvg.
                    cells.Add(new ChartRenderHeatCell(found ? cell.Datum.RowIndex : -1, xIdx, yIdx, nullColor, xName, yName));
                }
            }
        }

        return new ChartRenderPlan(
            Version: 1,
            Kind: "heatmap",
            IsDark: IsDarkTheme(plan),
            AccessibleSummary: plan.AccessibleSummary ?? plan.Title ?? visual.Name)
        {
            XAxis = xAxis,
            YAxis = yAxis,
            Cells = cells,
            ShowLabels = showLabels,
            CellBorder = cellBorder,
            CellBorderColor = cellBorderColor,
            CellBorderWidth = cellBorder ? cellBorderWidth : null,
            AxisFontSize = TryParseFontSize(GetStyle(plan, "AXIS_FONT_SIZE"), 5d, 48d),
            AxisTitleFontSize = TryParseFontSize(GetStyle(plan, "AXIS_TITLE_FONT_SIZE"), 5d, 48d),
            AxisFontColor = ResolveAxisFontColor(plan),
            DataLabelFontSize = showLabels ? TryParseFontSize(GetStyle(plan, "DATA_LABELS:FONT_SIZE"), 5d, 72d) : null
        };
    }

    private static ChartRenderPlan? TryBuildFunnel(VisualManifest visual, PlotPlan plan)
    {
        if (plan.Layers.Length != 1) return null;
        var layer = plan.Layers[0];
        var data = layer.Data.Where(d => !d.IsGap).ToList();
        if (data.Count == 0) return null;

        var values = data
            .Select(d =>
            {
                var yChan = d.Channels.FirstOrDefault(c => c.Channel == FieldChannel.Y);
                return TryToDouble(yChan?.Value, out var v) ? Math.Max(0.0, v) : 0.0;
            })
            .ToList();
        var maximum = values.DefaultIfEmpty(1.0).Max();
        if (maximum <= 0.0) maximum = 1.0;

        var showValues = IsStyleOn(plan, "DATA_LABELS");
        var showPercent = IsStyleOn(plan, "SHOW_PERCENT")
            || (GetLayerStyle(layer, "SHOW_PERCENT")?.ToUpperInvariant() is "ON" or "TRUE" or "1");
        var percentMode = (GetStyle(plan, "PERCENT_MODE") ?? GetLayerStyle(layer, "PERCENT_MODE") ?? "STEP").ToUpperInvariant();
        var shape = (GetStyle(plan, "FUNNEL_SHAPE") ?? GetStyle(plan, "SHAPE")
            ?? GetLayerStyle(layer, "FUNNEL_SHAPE") ?? "FUNNEL").ToUpperInvariant();
        var isPyramid = shape == "PYRAMID";

        var totalDenom = isPyramid ? values[^1] : values[0];
        if (totalDenom <= 0.0) totalDenom = 1.0;

        var slices = new List<ChartRenderSlice>(data.Count);
        for (var i = 0; i < data.Count; i++)
        {
            var datum = data[i];
            var xChan = datum.Channels.FirstOrDefault(c => c.Channel == FieldChannel.X);
            var yChan = datum.Channels.FirstOrDefault(c => c.Channel == FieldChannel.Y);
            var label = xChan?.DisplayValue ?? xChan?.Value.Text ?? $"Stage {i + 1}";
            var valueLabel = yChan?.DisplayValue ?? FormatPlainNumber(values[i]);
            // Same precedence as the server funnel: the palette entry for the stage, else its default.
            var color = (i < plan.Palette.Length ? plan.Palette[i].Color : null)
                ?? PlotPlanSvgRenderer.DefaultColor(i);

            double pct;
            if (percentMode == "TOTAL")
            {
                pct = Math.Round(values[i] / totalDenom * 100.0, 1);
            }
            else
            {
                pct = i == 0
                    ? 100.0
                    : (values[i - 1] > 0.0 ? Math.Round(values[i] / values[i - 1] * 100.0, 1) : 0.0);
            }

            slices.Add(new ChartRenderSlice(datum.RowIndex, label, values[i], valueLabel, pct, color));
        }

        return new ChartRenderPlan(
            Version: 1,
            Kind: "funnel",
            IsDark: IsDarkTheme(plan),
            AccessibleSummary: plan.AccessibleSummary ?? plan.Title ?? visual.Name)
        {
            Slices = slices,
            FunnelShape = isPyramid ? "pyramid" : "funnel",
            ShowValues = showValues,
            ShowPercent = showPercent,
            DataLabelFontSize = TryParseFontSize(GetStyle(plan, "DATA_LABELS:FONT_SIZE"), 5d, 72d)
        };
    }

    private static Dictionary<string, string> BuildPaletteMap(PlotPlan plan, VisualManifest visual)
    {
        var paletteByKey = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!plan.Palette.IsDefaultOrEmpty)
        {
            foreach (var entry in plan.Palette)
                paletteByKey[entry.SeriesKey] = entry.Color;
        }
        if (visual.Options.Count > 0)
        {
            foreach (var (key, value) in visual.Options)
            {
                if (key.StartsWith("color:", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(value))
                    paletteByKey[key["color:".Length..]] = value.Trim();
            }
        }
        return paletteByKey;
    }

    private static ChartRenderAxis? BuildAxis(ResolvedScale scale)
    {
        if (scale.Kind == ScaleKind.Band)
        {
            var cats = scale.Categories.IsDefaultOrEmpty ? Array.Empty<string>() : scale.Categories.ToArray();
            var ticks = !scale.Ticks.IsDefaultOrEmpty
                ? scale.Ticks.Select((t, idx) =>
                {
                    var catIdx = FindCategoryIndex(scale.Categories, t.Value.Text ?? t.Label);
                    return new ChartRenderTick(catIdx >= 0 ? catIdx : idx, t.Label);
                }).ToList()
                : cats.Select((c, idx) => new ChartRenderTick(idx, c)).ToList();

            return new ChartRenderAxis("band", 0, Math.Max(0, cats.Length - 1), ticks)
            {
                Categories = cats,
                Title = scale.Title,
                Reverse = scale.Reverse
            };
        }

        if (scale.Domain.IsDefaultOrEmpty || scale.Domain.Length < 2) return null;
        if (!TryToDouble(scale.Domain[0], out var min) || !TryToDouble(scale.Domain[^1], out var max))
            return null;
        if (Math.Abs(max - min) < 1e-12) max = min + 1;

        var linearTicks = scale.Ticks.IsDefaultOrEmpty
            ? []
            : scale.Ticks
                .Select(t => TryToDouble(t.Value, out var tv) ? new ChartRenderTick(tv, t.Label) : null)
                .Where(t => t is not null)
                .Select(t => t!)
                .ToList();

        return new ChartRenderAxis("linear", min, max, linearTicks)
        {
            Title = scale.Title,
            Reverse = scale.Reverse
        };
    }

    private static bool IsPaintableCartesianChannel(FieldChannel channel, bool hasSecondaryScale, MarkKind mark) => channel switch
    {
        FieldChannel.X or FieldChannel.Y or FieldChannel.Color or FieldChannel.Tooltip or FieldChannel.Detail => true,
        // SIZE and point text labels render only on point marks (SCATTER / BUBBLE).
        FieldChannel.Size or FieldChannel.Text => mark == MarkKind.Point,
        // Without a secondary scale, Y2 is a range end (floating bar), not a second axis.
        FieldChannel.Y2 => hasSecondaryScale,
        _ => false
    };

    private readonly record struct PointSizeScaleInfo(
        ChartRenderSizeScale? Scale,
        bool HasRadius,
        double Minimum,
        double Maximum,
        double MinRadius,
        double MaxRadius,
        bool Identity,
        double? UniformRadius)
    {
        public double ComputeRadius(double? rawValue)
        {
            if (UniformRadius.HasValue)
            {
                return UniformRadius.Value;
            }

            double r;
            if (Identity && rawValue.HasValue)
            {
                r = Math.Clamp(rawValue.Value, 1d, 50d);
            }
            else if (!rawValue.HasValue)
            {
                r = MinRadius;
            }
            else if (Maximum <= Minimum)
            {
                r = (MinRadius + MaxRadius) / 2d;
            }
            else
            {
                r = MinRadius + ((rawValue.Value - Minimum) / (Maximum - Minimum) * (MaxRadius - MinRadius));
            }

            return Math.Round(Math.Clamp(r, 0.5d, Math.Max(30d, MaxRadius)), 2);
        }
    }

    private static PointSizeScaleInfo ResolvePointSizeScale(PlotPlan plan)
    {
        var pointLayers = plan.Layers
            .Where(l => l.Mark == MarkKind.Point && GetLayerStyle(l, "overlayType") is null)
            .ToList();
        if (pointLayers.Count == 0)
        {
            return default;
        }

        double minSize = 0d;
        double maxSize = 0d;
        var sawSize = false;
        foreach (var datum in pointLayers.SelectMany(l => l.Data))
        {
            if (datum.IsGap) continue;
            var sizeChan = datum.Channels.FirstOrDefault(c => c.Channel == FieldChannel.Size);
            if (!TryToDouble(sizeChan?.Value, out var s)) continue;
            if (!sawSize)
            {
                minSize = s;
                maxSize = s;
                sawSize = true;
            }
            else
            {
                if (s < minSize) minSize = s;
                if (s > maxSize) maxSize = s;
            }
        }

        var sizeScale = plan.Scales.FirstOrDefault(s => s.Channel == FieldChannel.Size);
        if (sizeScale is { Domain.Length: >= 2 } && sawSize)
        {
            if (TryToDouble(sizeScale.Domain[0], out var domMin)) minSize = domMin;
            if (TryToDouble(sizeScale.Domain[^1], out var domMax)) maxSize = domMax;
        }

        var minRadius = 4d;
        var maxRadius = 22d;
        if (sizeScale?.NumericRange is { } sizeRange)
        {
            minRadius = (double)sizeRange.Minimum;
            maxRadius = (double)sizeRange.Maximum;
        }

        var firstLayer = pointLayers[0];
        var minBubbleStr = GetStyle(plan, "MIN_BUBBLE_SIZE") ?? GetLayerStyle(firstLayer, "MIN_BUBBLE_SIZE");
        var maxBubbleStr = GetStyle(plan, "MAX_BUBBLE_SIZE") ?? GetLayerStyle(firstLayer, "MAX_BUBBLE_SIZE");
        var sizeRangeStr = GetStyle(plan, "SIZE_RANGE") ?? GetLayerStyle(firstLayer, "SIZE_RANGE");
        if (!string.IsNullOrWhiteSpace(sizeRangeStr)
            && Semantics.Runtime.NamedVisualChartLowerer.TryParseSizeRange(sizeRangeStr, out var srMin, out var srMax))
        {
            minRadius = (double)srMin;
            maxRadius = (double)srMax;
        }

        if (!string.IsNullOrWhiteSpace(minBubbleStr)
            && double.TryParse(minBubbleStr, NumberStyles.Number, CultureInfo.InvariantCulture, out var mb))
        {
            minRadius = mb;
        }

        if (!string.IsNullOrWhiteSpace(maxBubbleStr)
            && double.TryParse(maxBubbleStr, NumberStyles.Number, CultureInfo.InvariantCulture, out var xb))
        {
            maxRadius = xb;
        }

        var symbolSizeStr = GetStyle(plan, "SYMBOL_SIZE") ?? GetLayerStyle(firstLayer, "SYMBOL_SIZE");
        if (!sawSize)
        {
            if (double.TryParse(symbolSizeStr, NumberStyles.Number, CultureInfo.InvariantCulture, out var ss) && ss > 0d)
            {
                var uniform = Math.Round(Math.Clamp(ss, 0.5d, Math.Max(30d, ss)), 2);
                return new PointSizeScaleInfo(null, true, 0d, 0d, uniform, uniform, false, uniform);
            }

            return default;
        }

        var identity = sizeScale?.Kind == ScaleKind.Identity;
        var info = new PointSizeScaleInfo(null, true, minSize, maxSize, minRadius, maxRadius, identity, null);
        var stops = new List<ChartRenderSizeStop>();
        if (maxSize <= minSize)
        {
            stops.Add(new ChartRenderSizeStop(minSize, info.ComputeRadius(minSize), FormatCompactSize(minSize)));
        }
        else
        {
            var midSize = minSize + (maxSize - minSize) / 2d;
            stops.Add(new ChartRenderSizeStop(minSize, info.ComputeRadius(minSize), FormatCompactSize(minSize)));
            stops.Add(new ChartRenderSizeStop(midSize, info.ComputeRadius(midSize), FormatCompactSize(midSize)));
            stops.Add(new ChartRenderSizeStop(maxSize, info.ComputeRadius(maxSize), FormatCompactSize(maxSize)));
        }

        var dtoScale = new ChartRenderSizeScale(minSize, maxSize, minRadius, maxRadius)
        {
            Title = sizeScale?.Title ?? GetStyle(plan, "SIZE_TITLE"),
            Identity = identity,
            Stops = stops
        };

        return info with { Scale = dtoScale };
    }

    private static string FormatCompactSize(double value)
    {
        var abs = Math.Abs(value);
        if (abs >= 1_000_000_000d) return (value / 1_000_000_000d).ToString("0.##", CultureInfo.InvariantCulture) + "B";
        if (abs >= 1_000_000d) return (value / 1_000_000d).ToString("0.##", CultureInfo.InvariantCulture) + "M";
        if (abs >= 10_000d) return (value / 1_000d).ToString("0.#", CultureInfo.InvariantCulture) + "K";
        if (abs >= 1_000d) return (value / 1_000d).ToString("0.##", CultureInfo.InvariantCulture) + "K";
        return FormatPlainNumber(value);
    }

    private static int FindCategoryIndex(System.Collections.Immutable.ImmutableArray<string> categories, string value)
    {
        if (categories.IsDefaultOrEmpty) return -1;
        for (var i = 0; i < categories.Length; i++)
            if (string.Equals(categories[i], value, StringComparison.OrdinalIgnoreCase))
                return i;
        return -1;
    }

    private static bool TryToDouble(ChartValue? value, out double result)
    {
        if (value is null) { result = 0; return false; }
        if (value.Decimal.HasValue) { result = (double)value.Decimal.Value; return true; }
        if (value.FloatingPoint.HasValue) { result = value.FloatingPoint.Value; return true; }
        if (value.Integer.HasValue) { result = value.Integer.Value; return true; }
        if (!string.IsNullOrWhiteSpace(value.Text) &&
            double.TryParse(value.Text, NumberStyles.Any, CultureInfo.InvariantCulture, out result))
            return true;
        result = 0;
        return false;
    }

    private static bool IsDarkTheme(PlotPlan plan)
    {
        var theme = GetStyle(plan, "THEME") ?? string.Empty;
        return theme.Contains("dark", StringComparison.OrdinalIgnoreCase)
            || string.Equals(GetStyle(plan, "MODE"), "DARK", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsStyleOn(PlotPlan plan, string name)
    {
        var v = GetStyle(plan, name);
        return v is not null && (v.Equals("ON", StringComparison.OrdinalIgnoreCase) || v.Equals("TRUE", StringComparison.OrdinalIgnoreCase));
    }

    private static string? GetStyle(PlotPlan plan, string name) =>
        plan.Style.IsDefaultOrEmpty
            ? null
            : plan.Style.FirstOrDefault(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase))?.Value;

    private static string? GetLayerStyle(ResolvedMarkLayer layer, string name) =>
        layer.Style.IsDefaultOrEmpty
            ? null
            : layer.Style.FirstOrDefault(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase))?.Value;

    private static double? TryParseFontSize(string? candidate, double min, double max)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return null;
        }

        var trimmed = candidate.Trim();
        if (trimmed.EndsWith("px", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^2].TrimEnd();
        }

        if (!double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            || !double.IsFinite(parsed)
            || parsed <= 0d)
        {
            return null;
        }

        return Math.Clamp(parsed, min, max);
    }

    private static string? ResolveAxisFontColor(PlotPlan plan)
    {
        var safe = PlotPlanSvgRenderer.SafePaint(GetStyle(plan, "AXIS_FONT_COLOR"), string.Empty);
        return safe.Length > 0 ? safe : null;
    }

    private static string FormatPlainNumber(double v) =>
        Math.Abs(v - Math.Truncate(v)) < 1e-9
            ? Math.Truncate(v).ToString("0", CultureInfo.InvariantCulture)
            : v.ToString("0.##", CultureInfo.InvariantCulture);

    private static string FormatWithHint(double value, string format)
    {
        try
        {
            return value.ToString(format, CultureInfo.GetCultureInfo("en-US"));
        }
        catch (FormatException)
        {
            return FormatPlainNumber(value);
        }
    }
}
