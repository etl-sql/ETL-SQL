using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization;
using ETL_SQL.Reporting.Semantics;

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
}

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
}

public sealed record ChartRenderLegendItem(
    [property: JsonPropertyName("key")] string SeriesKey,
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("color")] string Color);

/// <summary>
/// Projects eligible Phase 1 <see cref="PlotPlan"/> instances (<c>BAR</c>, <c>HBAR</c>, <c>LINE</c>,
/// <c>AREA</c>, <c>SCATTER</c>, <c>COMBO</c>, <c>PIE</c>, <c>DONUT</c>) into a compact
/// <see cref="ChartRenderPlan"/> for the 1:1 browser painter.
/// Unsupported visual types return <see langword="null"/> and continue using <c>nativeSvg</c>.
/// </summary>
internal static class ChartRenderPlanBuilder
{
    private static readonly string[] DefaultPalette =
        ["#6366f1", "#10b981", "#f59e0b", "#ef4444", "#8b5cf6", "#06b6d4", "#ec4899", "#84cc16"];

    public static ChartRenderPlan? TryBuild(VisualManifest visual)
    {
        var plan = visual.PlotPlan;
        if (plan is null) return null;
        if (!plan.Facets.IsDefaultOrEmpty || plan.Layers.IsDefaultOrEmpty) return null;

        var visualType = (visual.VisualType ?? string.Empty).ToUpperInvariant();
        if (visualType is "PIE" or "DONUT")
            return TryBuildPolar(visual, plan, visualType == "DONUT");

        if (visualType is not ("BAR" or "HBAR" or "HORIZONTALBAR" or "LINE" or "AREA" or "SCATTER" or "COMBO"))
            return null;

        var transposed = visualType is "HBAR" or "HORIZONTALBAR"
            || plan.Coordinate?.Kind == CoordinateKind.TransposedCartesian;
        if (plan.Coordinate is not null && plan.Coordinate.Kind is not (CoordinateKind.Cartesian or CoordinateKind.TransposedCartesian))
            return null;

        var xScale = plan.Scales.FirstOrDefault(s => s.Channel == FieldChannel.X);
        var yScale = plan.Scales.FirstOrDefault(s => s.Channel == FieldChannel.Y);
        var y2Scale = plan.Scales.FirstOrDefault(s => s.Channel == FieldChannel.Y2);

        // Phase 1 scope: unstacked Rect / Line / Area / Point / Rule layers without connected decorations,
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
            if (!layer.Data.All(datum => datum.Channels.All(c => IsPaintableCartesianChannel(c.Channel, y2Scale is not null))))
                return null;
        }

        if (plan.Scales.Any(s => s.Channel is FieldChannel.Opacity or FieldChannel.Size or FieldChannel.Shape))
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

        var paletteByKey = BuildPaletteMap(plan, visual);
        var isDark = IsDarkTheme(plan);
        var smoothLine = IsStyleOn(plan, "SMOOTH");
        var showDataLabels = IsStyleOn(plan, "DATA_LABELS");
        var dataLabelPos = showDataLabels
            ? (GetStyle(plan, "DATA_LABELS:POSITION") ?? (transposed ? "INSIDE_END" : "OUTSIDE_TOP")).ToUpperInvariant()
            : null;
        var dataLabelColor = showDataLabels ? GetStyle(plan, "DATA_LABELS:COLOR") : null;
        var dataLabelFormat = showDataLabels ? GetStyle(plan, "DATA_LABELS:FORMAT") : null;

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
                if (showDataLabels && !isOverlay)
                {
                    dlText = !string.IsNullOrWhiteSpace(dataLabelFormat)
                        ? FormatWithHint(yVal, dataLabelFormat)
                        : yLabel;
                }

                points.Add(new ChartRenderPoint(datum.RowIndex, xVal, yVal)
                {
                    Color = pointColor,
                    Label = dlText,
                    XLabel = xLabel,
                    YLabel = yLabel,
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
                DataLabelColor = !isOverlay ? dataLabelColor : null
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
            Legend = legend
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

        return new ChartRenderPlan(
            Version: 1,
            Kind: "polar",
            IsDark: IsDarkTheme(plan),
            AccessibleSummary: plan.AccessibleSummary ?? plan.Title ?? visual.Name)
        {
            InnerRadius = innerRadius,
            Slices = slices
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

    private static bool IsPaintableCartesianChannel(FieldChannel channel, bool hasSecondaryScale) => channel switch
    {
        FieldChannel.X or FieldChannel.Y or FieldChannel.Color or FieldChannel.Tooltip or FieldChannel.Detail => true,
        // Without a secondary scale, Y2 is a range end (floating bar), not a second axis.
        FieldChannel.Y2 => hasSecondaryScale,
        _ => false
    };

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
