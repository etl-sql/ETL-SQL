using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text;
using ETL_SQL.Core;
using ETL_SQL.Reporting.Semantics;
using ETL_SQL.Reporting.Semantics.Runtime;

namespace ETL_SQL.Reporting.Renderers;

internal sealed record PlotSvgRenderOptions(bool EmbedInCard = false, bool? SuppressTitle = null)
{
    public static PlotSvgRenderOptions Standalone { get; } = new(EmbedInCard: false);
    public static PlotSvgRenderOptions Card { get; } = new(EmbedInCard: true);
    public bool EffectiveSuppressTitle => SuppressTitle ?? EmbedInCard;
}

internal sealed class PlotPlanSvgRenderer
{
    private const decimal Left = 60m;
    private const decimal Right = 20m;
    private readonly decimal Top;
    private readonly decimal Bottom;
    private readonly PlotSvgRenderOptions _options;
    private readonly SvgThemePalette _theme;
    private readonly bool _compactCanvas;

    private readonly record struct SvgThemePalette(
        bool IsDark,
        string Background,
        string TitleColor,
        string TextSecondary,
        string TextMuted,
        string AxisLine,
        string GridLine,
        string OverlayBg,
        string OverlayBorder,
        string WhiskerStroke,
        string MedianStroke,
        string GroupHeaderBg,
        string GroupHeaderBorder,
        string GroupHeaderText,
        string ArcBorder,
        string RadarRing,
        string MapNullFill)
    {
        public static SvgThemePalette From(PlotPlan plan, PlotSvgRenderOptions options)
        {
            var themeName = Style(plan, "THEME") ?? string.Empty;
            var isDark = themeName.Contains("dark", StringComparison.OrdinalIgnoreCase)
                || string.Equals(Style(plan, "MODE"), "DARK", StringComparison.OrdinalIgnoreCase);
            var authoredBg = Style(plan, "BACKGROUND");
            var background = options.EmbedInCard
                ? (authoredBg is not null && SafePaint(authoredBg, string.Empty) is { Length: > 0 } safeBg ? safeBg : "transparent")
                : SafePaint(authoredBg, isDark ? "#1f2430" : "white");
            return new SvgThemePalette(
                IsDark: isDark,
                Background: background,
                TitleColor: isDark ? "#e6e8ee" : "#333",
                TextSecondary: isDark ? "#cbd5e1" : "#444",
                TextMuted: isDark ? "#94a3b8" : "#666",
                AxisLine: isDark ? "#475569" : "#bbb",
                GridLine: isDark ? "#334155" : "#e5e7eb",
                OverlayBg: isDark ? "#1e293b" : "white",
                OverlayBorder: isDark ? "#334155" : "#e5e7eb",
                WhiskerStroke: isDark ? "#94a3b8" : "#374151",
                MedianStroke: isDark ? "#e0e7ff" : "#1e3a8a",
                GroupHeaderBg: isDark ? "#2b3242" : "#f1f5f9",
                GroupHeaderBorder: isDark ? "#334155" : "#e2e8f0",
                GroupHeaderText: isDark ? "#e2e8f0" : "#334155",
                ArcBorder: isDark ? "#1e293b" : "white",
                RadarRing: isDark ? "#475569" : "#d1d5db",
                MapNullFill: isDark ? "#2b3242" : "#e5e7eb");
        }
    }

    public PlotPlanSvgRenderer()
    {
        Top = 40m;
        Bottom = 60m;
        _options = PlotSvgRenderOptions.Standalone;
        _theme = new SvgThemePalette(false, "white", "#333", "#444", "#666", "#bbb", "#e5e7eb", "white", "#e5e7eb", "#374151", "#1e3a8a", "#f1f5f9", "#e2e8f0", "#334155", "white", "#d1d5db", "#e5e7eb");
        _compactCanvas = false;
    }

    private PlotPlanSvgRenderer(PlotPlan plan, PlotSvgRenderOptions options)
    {
        _options = options;
        _theme = SvgThemePalette.From(plan, options);
        _compactCanvas = options.EmbedInCard && (plan.Bounds.Height <= 340m || plan.Bounds.Width <= 480m);

        if (!options.EffectiveSuppressTitle)
        {
            Top = 40m;
        }
        else
        {
            var hasContinuousColor = plan.Scales.Any(s => s.ColorRange is not null);
            var hasTopLegend = LegendEnabled(plan) && !hasContinuousColor && plan.Legend.Length > 1
                && ResolveEffectiveLegendPosition(plan, options) == "TOP";
            Top = hasContinuousColor ? 36m : hasTopLegend ? 32m : 14m;
        }

        if (!options.EmbedInCard)
        {
            Bottom = 60m;
        }
        else if (plan.Bounds.Height <= 340m)
        {
            var hasBottomLegend = LegendEnabled(plan) && plan.Legend.Length > 1
                && ResolveEffectiveLegendPosition(plan, options) == "BOTTOM";
            var xScale = plan.Scales.FirstOrDefault(s => s.Channel == FieldChannel.X);
            var hasRotation = !string.IsNullOrWhiteSpace(xScale?.LabelRotation) && xScale.LabelRotation != "0";
            Bottom = hasBottomLegend ? 52m : hasRotation ? 48m : 38m;
        }
        else
        {
            Bottom = 56m;
        }
    }

    private sealed record OverlayLabel(decimal EndpointX, decimal EndpointY, string Text, string Color, int ZIndex);
    private sealed record PositionedOverlayLabel(OverlayLabel Label, decimal Y);
    private sealed record ArcLabel(decimal AnchorX, decimal AnchorY, decimal ElbowX, decimal PreferredY, string Text, bool IsRight);
    private sealed record PositionedArcLabel(ArcLabel Label, decimal Y);
    private sealed record SmartLabel(int RowIndex, decimal X, decimal Y, string Text, string Color, int Priority, decimal FontSize = 9m, decimal? Opacity = null);
    private sealed record LabelBox(decimal Left, decimal Top, decimal Right, decimal Bottom);

    public string Render(PlotPlan plan, PlotSvgRenderOptions? options = null)
    {
        plan.Validate();
        var renderer = new PlotPlanSvgRenderer(plan, options ?? PlotSvgRenderOptions.Standalone);
        return renderer.RenderValidated(plan);
    }

    // Facet copies adapt indices for rendering after the authoritative full plan has been validated.
    private string RenderValidated(PlotPlan plan)
    {
        var width = plan.Bounds.Width;
        var height = plan.Bounds.Height;
        var builder = new StringBuilder();
        var animOpt = Style(plan, "ANIMATION");
        var animDurationOpt = Style(plan, "ANIMATION_DURATION");
        var animEasingOpt = Style(plan, "ANIMATION_EASING");
        var updateAnimOpt = Style(plan, "UPDATE_ANIMATION");
        var hoverFocusOpt = Style(plan, "HOVER_FOCUS");

        var extraSvgAttrs = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(animOpt))
        {
            var normAnim = animOpt.Equals("True", StringComparison.OrdinalIgnoreCase) ? "on" : (animOpt.Equals("False", StringComparison.OrdinalIgnoreCase) ? "off" : animOpt.ToLowerInvariant());
            extraSvgAttrs.Append($" data-animation='{Esc(normAnim)}'");
        }
        if (!string.IsNullOrWhiteSpace(animDurationOpt))
            extraSvgAttrs.Append($" data-animation-duration='{Esc(animDurationOpt)}'");
        if (!string.IsNullOrWhiteSpace(animEasingOpt))
            extraSvgAttrs.Append($" data-animation-easing='{Esc(animEasingOpt.ToLowerInvariant())}'");
        if (!string.IsNullOrWhiteSpace(updateAnimOpt))
        {
            var normUpdate = updateAnimOpt.Equals("True", StringComparison.OrdinalIgnoreCase) ? "on" : (updateAnimOpt.Equals("False", StringComparison.OrdinalIgnoreCase) ? "off" : updateAnimOpt.ToLowerInvariant());
            extraSvgAttrs.Append($" data-update-animation='{Esc(normUpdate)}'");
        }
        if (!string.IsNullOrWhiteSpace(hoverFocusOpt) && !hoverFocusOpt.Equals("NONE", StringComparison.OrdinalIgnoreCase))
            extraSvgAttrs.Append($" data-hover-focus='{Esc(hoverFocusOpt.ToLowerInvariant())}'");
        var syncAxesOpt = Style(plan, "SYNC_AXES");
        if (!string.IsNullOrWhiteSpace(syncAxesOpt))
        {
            var normSync = syncAxesOpt.Equals("True", StringComparison.OrdinalIgnoreCase) || syncAxesOpt.Equals("ON", StringComparison.OrdinalIgnoreCase) ? "on" : "off";
            extraSvgAttrs.Append($" data-sync-axes='{Esc(normSync)}'");
        }

        builder.AppendLine($"<svg xmlns='http://www.w3.org/2000/svg' width='{N(width)}' height='{N(height)}' viewBox='0 0 {N(width)} {N(height)}' role='img' aria-labelledby='{Esc(plan.SpecId)}-title {Esc(plan.SpecId)}-desc' font-family='sans-serif'{extraSvgAttrs}>");
        builder.AppendLine($"<title id='{Esc(plan.SpecId)}-title'>{Esc(plan.Title ?? plan.SpecId)}</title>");
        builder.AppendLine($"<desc id='{Esc(plan.SpecId)}-desc'>{Esc(plan.AccessibleSummary)}</desc>");
        if (Style(plan, "MICRO_CHART") is { } micro)
        {
            if (micro.Equals("PROGRESS", StringComparison.OrdinalIgnoreCase)) RenderMicroProgress(builder, plan);
            else RenderMicroSparkline(builder, plan);
            builder.AppendLine("</svg>");
            return builder.ToString();
        }

        if (!string.Equals(_theme.Background, "transparent", StringComparison.OrdinalIgnoreCase))
            builder.AppendLine($"<rect width='{N(width)}' height='{N(height)}' fill='{Esc(_theme.Background)}'/>");
        if (!_options.EffectiveSuppressTitle)
            builder.AppendLine($"<text x='{N(width / 2)}' y='17' text-anchor='middle' font-size='13' font-weight='bold' fill='{Esc(_theme.TitleColor)}'>{Esc(plan.Title ?? plan.SpecId)}</text>");

        var standardLayout = plan.Layers.Select(layer => LayerStyle(layer, "layout")).FirstOrDefault(value => value is not null);
        if (standardLayout is not null)
        {
            if (standardLayout.Equals("gauge", StringComparison.OrdinalIgnoreCase)) RenderGauge(builder, plan);
            else if (standardLayout.Equals("funnel", StringComparison.OrdinalIgnoreCase)) RenderFunnel(builder, plan);
            else if (standardLayout.Equals("heatmap", StringComparison.OrdinalIgnoreCase)) RenderHeatMap(builder, plan);
            else if (standardLayout.Equals("boxplot", StringComparison.OrdinalIgnoreCase)) RenderBoxPlot(builder, plan);
            else if (standardLayout.Equals("waterfall", StringComparison.OrdinalIgnoreCase)) RenderWaterfall(builder, plan);
            else if (standardLayout.Equals("candlestick", StringComparison.OrdinalIgnoreCase)) RenderCandlestick(builder, plan);
            else if (standardLayout.Equals("gantt", StringComparison.OrdinalIgnoreCase)) RenderGantt(builder, plan);
            else if (standardLayout.Equals("radar", StringComparison.OrdinalIgnoreCase)) RenderRadar(builder, plan);
            else throw new InvalidOperationException($"Unsupported native standard layout '{standardLayout}'.");
            builder.AppendLine("</svg>");
            return builder.ToString();
        }

        if (plan.Coordinate?.Kind == CoordinateKind.Geographic)
        {
            RenderGeographic(builder, plan);
            builder.AppendLine("</svg>");
            return builder.ToString();
        }

        if (!plan.Facets.IsDefaultOrEmpty && !plan.Layers.Any(layer => layer.Mark == MarkKind.Arc))
        {
            foreach (var facet in plan.Facets)
            {
                var rows = facet.RowIndices.ToHashSet();
                var label = string.Join(" / ", new[] { facet.RowLabel, facet.ColumnLabel }.Where(value => !string.IsNullOrEmpty(value)));
                var panel = plan with
                {
                    Title = label,
                    Bounds = new PlotBounds(0, 0, facet.Bounds.Width, facet.Bounds.Height),
                    CartesianViewport = facet.CartesianViewport is null ? null : facet.CartesianViewport with
                    {
                        X = facet.CartesianViewport.X - facet.Bounds.X,
                        Y = facet.CartesianViewport.Y - facet.Bounds.Y
                    },
                    Scales = facet.Scales,
                    Layers = plan.Layers.Select(layer => layer.Connections.IsDefault
                        ? layer with { Data = layer.Data.Where(datum => rows.Contains(datum.RowIndex)).ToImmutableArray() }
                        : ConnectedMarkResolver.SelectFacet(layer, facet.Id, rows)).ToImmutableArray(),
                    Facets = []
                };
                var facetOptions = _options with { SuppressTitle = false };
                var nested = new PlotPlanSvgRenderer(panel, facetOptions).RenderValidated(panel);
                builder.AppendLine($"<g transform='translate({N(facet.Bounds.X)},{N(facet.Bounds.Y)})'>{nested}</g>");
            }
            builder.AppendLine("</svg>");
            return builder.ToString();
        }

        if (plan.Layers.Any(layer => layer.Mark == MarkKind.Arc)) RenderArcs(builder, plan);
        else if (plan.CartesianViewport is { } viewport)
        {
            builder.AppendLine($"<g class='plot-aspect-viewport' transform='translate({N(viewport.X)},{N(viewport.Y)})'>");
            RenderCartesian(builder, plan with
            {
                Bounds = new PlotBounds(0m, 0m, viewport.Width, viewport.Height),
                CartesianViewport = null
            });
            builder.AppendLine("</g>");
        }
        else RenderCartesian(builder, plan);
        builder.AppendLine("</svg>");
        return builder.ToString();
    }

    internal readonly record struct CartesianPlotArea(
        decimal Left,
        decimal Top,
        decimal Width,
        decimal Height)
    {
        public decimal Right => Left + Width;
        public decimal Bottom => Top + Height;
    }

    internal sealed record SeriesLabelPlacement(
        string SeriesKey,
        string FullLabel,
        decimal EndpointX,
        decimal EndpointY,
        string PreferredSide,
        string Color,
        int Order
    );

    private static int CategoryIndexForDatum(ResolvedDatum datum, ResolvedScale? scale, int fallbackIndex)
    {
        if (scale is null || scale.Categories.IsDefaultOrEmpty)
            return fallbackIndex;
        var category = DisplayChannel(datum, FieldChannel.X);
        if (category is null)
            return fallbackIndex;
        var found = scale.Categories.IndexOf(category);
        return found >= 0 ? found : fallbackIndex;
    }

    private static bool HasOffsetChannel(ResolvedMarkLayer layer) =>
        HasOffsetChannel(layer, FieldChannel.XOffset) || HasOffsetChannel(layer, FieldChannel.YOffset);

    private static bool HasOffsetChannel(ResolvedMarkLayer layer, FieldChannel channel) =>
        layer.Data.Any(datum => Channel(datum, channel) is { Kind: not ChartValueKind.Null });

    private static int OffsetCategoryCount(PlotPlan plan, FieldChannel channel) =>
        Math.Max(1, plan.Scales.FirstOrDefault(scale => scale.Channel == channel)?.Categories.Length ?? 1);

    private void RenderCartesian(StringBuilder builder, PlotPlan plan, bool transposedPointAxes = false)
    {
        if (plan.Coordinate?.Kind == CoordinateKind.TransposedCartesian)
        {
            if (plan.Coordinate.AspectRatio is not null || plan.Layers.Any(layer => !layer.Connections.IsDefault))
            {
                // Adapt positional coordinates to physical axes without mutating the authoritative plan.
                static FieldChannel Transpose(FieldChannel channel) => channel switch
                {
                    FieldChannel.X => FieldChannel.Y,
                    FieldChannel.Y => FieldChannel.X,
                    FieldChannel.XStart => FieldChannel.YStart,
                    FieldChannel.XEnd => FieldChannel.YEnd,
                    FieldChannel.YStart => FieldChannel.XStart,
                    FieldChannel.YEnd => FieldChannel.XEnd,
                    _ => channel
                };
                RenderCartesian(builder, plan with
                {
                    Coordinate = plan.Coordinate with { Kind = CoordinateKind.Cartesian },
                    CartesianAxes = plan.CartesianAxes is { } axes ? new ResolvedCartesianAxes(axes.YScaleId, axes.XScaleId) : null,
                    Scales = plan.Scales.Select(scale => scale with { Channel = Transpose(scale.Channel) }).ToImmutableArray(),
                    Layers = plan.Layers.Select(layer => layer with
                    {
                        Data = !layer.Connections.IsDefault ? layer.Data : layer.Data.Select(datum => datum with
                        {
                            Channels = datum.Channels.Select(channel => channel with
                            {
                                Channel = layer.AreaConfidence ? channel.Channel switch
                                {
                                    FieldChannel.ConfidenceLow => FieldChannel.XStart,
                                    FieldChannel.ConfidenceHigh => FieldChannel.XEnd,
                                    _ => Transpose(channel.Channel)
                                } : Transpose(channel.Channel)
                            }).ToImmutableArray()
                        }).ToImmutableArray()
                    }).ToImmutableArray()
                }, transposedPointAxes: true);
                return;
            }
            RenderTransposedCartesian(builder, plan);
            return;
        }

        var xScale = plan.Scales.FirstOrDefault(scale => plan.CartesianAxes is { } axes ? scale.Id.Equals(axes.XScaleId, StringComparison.OrdinalIgnoreCase) : scale.Channel == FieldChannel.X);
        var categories = xScale?.Categories ?? ImmutableArray<string>.Empty;
        var yScale = plan.Scales.FirstOrDefault(scale => plan.CartesianAxes is { } axes ? scale.Id.Equals(axes.YScaleId, StringComparison.OrdinalIgnoreCase) : scale.Channel == FieldChannel.Y);
        var y2Scale = plan.Scales.FirstOrDefault(scale => scale.Channel == FieldChannel.Y2);
        // COMPAT_BREAK: 0.20.0 — a shared ribbon scale also owns the displayed primary Y axis.
        var sharedRibbonScaleId = plan.Layers.FirstOrDefault()?.AreaRibbonScaleId;
        if (plan.CartesianAxes is null && sharedRibbonScaleId is not null && plan.Layers.All(layer =>
            string.Equals(layer.AreaRibbonScaleId, sharedRibbonScaleId, StringComparison.OrdinalIgnoreCase)))
            yScale = plan.Scales.Single(scale => scale.Id.Equals(sharedRibbonScaleId, StringComparison.OrdinalIgnoreCase));

        var effectiveLegendPos = ResolveEffectiveLegendPosition(plan, _options);
        var dynamicLeftMargin = CartesianPlotLayout.BaseLeftMargin;
        if (_options.EmbedInCard && yScale is not null && !yScale.Ticks.IsDefaultOrEmpty)
        {
            var yTitleForMargin = yScale.Title ?? Style(plan, "axis:y:label") ?? Style(plan, "axis:y:title");
            var maxTickChars = yScale.Ticks.Max(t => t.Label?.Length ?? 0);
            var charWidth = _compactCanvas ? 6.2m : 5.6m;
            var titleGutter = string.IsNullOrWhiteSpace(yTitleForMargin) ? 14m : 28m;
            dynamicLeftMargin = Math.Clamp(maxTickChars * charWidth + titleGutter, CartesianPlotLayout.BaseLeftMargin, 112m);
        }
        var (areaBounds, sideLabelsGutter, sideLabelsRight) = CartesianPlotLayout.ResolveCartesianMetrics(
            plan.Bounds, plan.Style, plan.Layers, plan.Series, xScale, plan.Legend.Length,
            Top, Bottom, effectiveLegendPos, dynamicLeftMargin);
        var plotLeft = areaBounds.X;
        var plotWidth = areaBounds.Width;
        var plotHeight = areaBounds.Height;

        if (transposedPointAxes)
        {
            var physical = TransposedAspectLayout.Resolve(plan.Bounds, plan.Style, plan.Layers, plan.Legend.Length);
            plotLeft = physical.X;
            plotWidth = physical.Width;
            plotHeight = physical.Height;
        }
        CartesianPlotArea area = new(plotLeft, Top, plotWidth, plotHeight);

        var overlayLabels = new List<OverlayLabel>();
        var smartLabels = new List<SmartLabel>();
        var seriesLabelPlacements = new List<SeriesLabelPlacement>();

        RenderPlotPanel(builder, plan, area.Left, area.Top, area.Width, area.Height);
        if (AxisLineEnabled(plan, "y"))
            builder.AppendLine($"<line class='plot-axis-line' x1='{N(area.Left)}' y1='{N(area.Top)}' x2='{N(area.Left)}' y2='{N(area.Bottom)}' stroke='{Esc(_theme.AxisLine)}'/>");
        if (AxisLineEnabled(plan, "x"))
            builder.AppendLine($"<line class='plot-axis-line' x1='{N(area.Left)}' y1='{N(area.Bottom)}' x2='{N(area.Right)}' y2='{N(area.Bottom)}' stroke='{Esc(_theme.AxisLine)}'/>");

        var rectLayers = plan.Layers.Where(layer => layer.Mark == MarkKind.Rect && LayerStyle(layer, "overlayType") is null).ToList();
        var lineLayers = plan.Layers.Where(layer => layer.Mark == MarkKind.Line &&
            LayerStyle(layer, "overlayType") is null).ToList();
        var showLabels = IsEnabled(plan.Style, "DATA_LABELS");

        if (yScale is not null && IsEnabledByDefault(plan.Style, "GRID_LINES"))
        {
            decimal? previousGridValue = null;
            foreach (var tick in yScale.Ticks)
            {
                var value = PositionNumber(tick.Value) ?? 0m;
                var y = MapY(value, yScale, area.Height);
                RenderGridLine(builder, plan, area.Left, y, area.Right, y);
                if (previousGridValue.HasValue && IsEnabled(plan.Style, "MINOR_GRID_LINES"))
                {
                    var minorY = MapY((previousGridValue.Value + value) / 2m, yScale, area.Height);
                    RenderGridLine(builder, plan, area.Left, minorY, area.Right, minorY, minor: true);
                }
                previousGridValue = value;
            }
        }

        if (yScale is not null && IsEnabled(plan.Style, "ZERO_LINE"))
        {
            var (minimum, maximum) = Domain(yScale);
            if (minimum <= 0m && maximum >= 0m)
            {
                var zeroY = MapY(0m, yScale, area.Height);
                var color = SafePaint(Style(plan, "ZERO_LINE_COLOR"), "#6b7280");
                var width = SafeLineWidth(Style(plan, "ZERO_LINE_WIDTH"), "1.5");
                var dash = DashAttribute(Style(plan, "ZERO_LINE_DASH"));
                builder.AppendLine($"<line class='plot-zero-line' x1='{N(area.Left)}' y1='{N(zeroY)}' x2='{N(area.Right)}' y2='{N(zeroY)}' stroke='{Esc(color)}' stroke-width='{width}'{dash}/>");
            }
        }

        var clipId = $"{plan.SpecId}-plot-clip";
        builder.AppendLine($"<defs><clipPath id='{Esc(clipId)}'><rect x='{N(area.Left)}' y='{N(area.Top)}' width='{N(area.Width)}' height='{N(area.Height)}'/></clipPath></defs>");
        builder.AppendLine($"<g clip-path='url(#{Esc(clipId)})'>");
        var deferredLabels = new StringBuilder();

        var hasPrimaryPoints = plan.Layers.Any(layer => layer.Mark == MarkKind.Point && LayerStyle(layer, "overlayType") is null);
        // COMPAT_BREAK: 0.20.0 — connected compositions paint every mark in authored z-order, including ordinary points.
        var orderedLayers = plan.Layers.Any(layer => !layer.Connections.IsDefault) ? plan.Layers.AsEnumerable() : plan.Layers
            .OrderBy(item => LayerStyle(item, "overlayType") == "ReferenceBand" ? -1
                : hasPrimaryPoints && item.Mark == MarkKind.Point && LayerStyle(item, "overlayType") is null ? 1 : 0)
            .ThenBy(item => item.ZIndex);
        foreach (var layer in orderedLayers.Select(item => ApplySampling(plan, item, area)))
        {
            var color = SafePaint(LayerStyle(layer, "color"),
                plan.Palette.FirstOrDefault(item => item.SeriesKey == layer.SeriesKey)?.Color ?? "#5470c6");
            var overlayType = LayerStyle(layer, "overlayType");
            if (layer.ConnectionInterpolation is not null)
            {
                var semanticPlan = transposedPointAxes ? plan with { Coordinate = plan.Coordinate! with { Kind = CoordinateKind.TransposedCartesian } } : plan;
                RenderInterpolatedConnections(builder, semanticPlan, layer, area, xScale!, yScale!, color, transposedPointAxes);
                if (layer.Mark == MarkKind.Line || layer.ConnectionDecorations)
                    RenderConnectionDecorations(builder, plan, layer, area, xScale!, yScale!, color, showLabels, smartLabels, seriesLabelPlacements, transposedPointAxes);
                continue;
            }
            if (transposedPointAxes && !layer.Connections.IsDefault)
            {
                RenderTransposedConnections(builder, plan, layer, area, xScale!, yScale!, color, showLabels, smartLabels, seriesLabelPlacements);
                continue;
            }
            if (overlayType is not null)
                builder.AppendLine($"<g class='plot-overlay' data-overlay-type='{Esc(overlayType)}' data-z-index='{layer.ZIndex}'>");
            switch (layer.Mark)
            {
                case MarkKind.Rect:
                    if (overlayType == "ReferenceBand")
                        RenderReferenceBand(builder, layer, area, yScale, overlayLabels);
                    else if (IsBoxPlotLayer(layer))
                        RenderBoxPlotLayer(builder, layer, categories, area, yScale, color);
                    else if (IsCandlestickLayer(layer))
                        RenderCandlestickLayer(builder, layer, categories, area, yScale);
                    else
                    {
                        var rectScale = layer.Data.Any(datum => Channel(datum, FieldChannel.Y2) is not null) ? y2Scale ?? yScale : yScale;
                        RenderRects(builder, deferredLabels, plan, layer, rectLayers, layer.Stack != StackMode.None, categories.Length, area, xScale, rectScale, color, showLabels, transposedPointAxes);
                    }
                    break;
                case MarkKind.Line:
                    var lineScale = layer.Data.Any(datum => Channel(datum, FieldChannel.Y2) is not null) ? y2Scale ?? yScale : yScale;
                    if (layer.Stack != StackMode.None && overlayType is null)
                        RenderStackedLine(builder, deferredLabels, plan, layer, lineLayers, categories.Length, area, xScale, lineScale, color, showLabels, seriesLabelPlacements);
                    else
                        RenderLine(builder, plan, layer, categories.Length, area, xScale, lineScale, color, showLabels, overlayLabels, smartLabels, seriesLabelPlacements, transposedPointAxes);
                    break;
                case MarkKind.Area:
                    if (transposedPointAxes)
                    {
                        RenderHorizontalArea(builder, layer, yScale,
                            value => MapX(value, xScale!, area), (datum, _) => MapY(PositionNumber(Channel(datum, FieldChannel.Y))!.Value, yScale!, area.Height), color, true);
                        break;
                    }
                    // COMPAT_BREAK: 0.20.0 — map connected ribbons through their shared bound scale.
                    var areaScale = layer.AreaRibbonScaleId is { } ribbonScaleId
                        ? plan.Scales.Single(scale => scale.Id.Equals(ribbonScaleId, StringComparison.OrdinalIgnoreCase))
                        : layer.Data.Any(datum => Channel(datum, FieldChannel.Y2) is not null) ? y2Scale ?? yScale : yScale;
                    RenderArea(builder, plan, layer, categories.Length, area, xScale, areaScale, color);
                    if (layer.ConnectionDecorations)
                        RenderConnectionDecorations(builder, plan, layer, area, xScale!, areaScale!, color, showLabels, smartLabels, seriesLabelPlacements, false);
                    break;
                case MarkKind.Point:
                    if (overlayType == "AnnotationPoint")
                    {
                        RenderAnnotationPoint(builder, plan, layer, area, xScale, yScale);
                        break;
                    }
                    var pointScale = layer.Data.Any(datum => Channel(datum, FieldChannel.Y2) is not null)
                        ? y2Scale ?? yScale
                        : yScale;
                    RenderPoints(builder, plan, layer, categories.Length, area, xScale, pointScale, color, smartLabels,
                        horizontalErrors: transposedPointAxes);
                    break;
                case MarkKind.Rule:
                    RenderRule(builder, layer, area, xScale, yScale, overlayLabels, transposedPointAxes);
                    break;
                case MarkKind.Text:
                    RenderText(layer, categories.Length, area, xScale,
                        layer.Data.Any(datum => Channel(datum, FieldChannel.Y2) is not null) ? y2Scale ?? yScale : yScale,
                        color, smartLabels, transposedPointAxes, ColorScale(plan), plan.Scales.FirstOrDefault(s => s.Channel == FieldChannel.Opacity));
                    break;
                case MarkKind.Tick:
                    RenderTicks(builder, plan, layer, categories.Length, area, xScale, yScale, color);
                    break;
            }
            if (overlayType is not null) builder.AppendLine("</g>");
        }
        builder.AppendLine("</g>");
        if (deferredLabels.Length > 0) builder.Append(deferredLabels);
        RenderSmartLabels(builder, plan, smartLabels, area);
        RenderSideLabels(builder, area, overlayLabels, seriesLabelPlacements, sideLabelsGutter, sideLabelsRight);

        if (categories.Length > 0)
            RenderHorizontalCategoryAxisLabels(builder, plan, categories, area, xScale);
        else if (xScale is not null && Continuous(xScale))
        {
            for (var index = 0; index < xScale.Ticks.Length; index++)
            {
                var tick = xScale.Ticks[index];
                var x = MapX(PositionNumber(tick.Value) ?? 0m, xScale, area);
                builder.AppendLine($"<line x1='{N(x)}' y1='{N(area.Bottom)}' x2='{N(x)}' y2='{N(area.Bottom + 4m)}' stroke='{Esc(_theme.AxisLine)}'/>");
                if (!SkipTickLabel(xScale, index))
                {
                    var angle = AxisLabelAngle(xScale.LabelRotation, 0);
                    var y = area.Bottom + 16m;
                    var rotation = angle == 0 ? string.Empty : $" transform='rotate(-{angle} {N(x)} {N(y)})'";
                    builder.AppendLine($"<text class='plot-axis-label' data-axis-index='{index}' x='{N(x)}' y='{N(y)}' text-anchor='{(angle == 0 ? "middle" : "end")}' {AxisLabelFont(plan)}{rotation}>{Esc(tick.Label)}</text>");
                }
            }
            RenderHorizontalMinorTicks(builder, xScale, area);
        }
        if (yScale is not null)
        {
            var autoYStride = _options.EmbedInCard && area.Height < 200m && yScale.LabelSkip is null && yScale.Ticks.Length > 5
                ? Math.Max(2, (int)Math.Ceiling(yScale.Ticks.Length / 4.0))
                : 1;
            for (var index = 0; index < yScale.Ticks.Length; index++)
            {
                var tick = yScale.Ticks[index];
                var y = MapY(PositionNumber(tick.Value) ?? 0m, yScale, area.Height);
                builder.AppendLine($"<line x1='{N(area.Left - 4)}' y1='{N(y)}' x2='{N(area.Left)}' y2='{N(y)}' stroke='{Esc(_theme.AxisLine)}'/>");
                var skipCompact = autoYStride > 1 && index % autoYStride != 0 && index != yScale.Ticks.Length - 1;
                if (!SkipTickLabel(yScale, index) && !skipCompact)
                    builder.AppendLine($"<text x='{N(area.Left - 6)}' y='{N(y + 4)}' text-anchor='end' {AxisLabelFont(plan)}>{Esc(tick.Label)}</text>");
            }
            RenderVerticalMinorTicks(builder, yScale, area.Height, area.Left, -4m);
        }
        if (y2Scale is not null)
        {
            var autoY2Stride = _options.EmbedInCard && area.Height < 200m && y2Scale.LabelSkip is null && y2Scale.Ticks.Length > 5
                ? Math.Max(2, (int)Math.Ceiling(y2Scale.Ticks.Length / 4.0))
                : 1;
            for (var index = 0; index < y2Scale.Ticks.Length; index++)
            {
                var tick = y2Scale.Ticks[index];
                var y = MapY(PositionNumber(tick.Value) ?? 0m, y2Scale, area.Height);
                builder.AppendLine($"<line x1='{N(area.Right)}' y1='{N(y)}' x2='{N(area.Right + 4m)}' y2='{N(y)}' stroke='{Esc(_theme.AxisLine)}'/>");
                var skipCompact = autoY2Stride > 1 && index % autoY2Stride != 0 && index != y2Scale.Ticks.Length - 1;
                if (!SkipTickLabel(y2Scale, index) && !skipCompact)
                    builder.AppendLine($"<text x='{N(area.Right + 6m)}' y='{N(y + 4m)}' {AxisLabelFont(plan)}>{Esc(tick.Label)}</text>");
            }
            RenderVerticalMinorTicks(builder, y2Scale, area.Height, area.Right, 4m);
        }

        var xTitle = xScale?.Title ?? Style(plan, "axis:x:label") ?? Style(plan, "axis:x:title");
        var yTitle = yScale?.Title ?? Style(plan, "axis:y:label") ?? Style(plan, "axis:y:title");
        if (!string.IsNullOrWhiteSpace(xTitle))
            builder.AppendLine($"<text x='{N(area.Left + area.Width / 2m)}' y='{N(plan.Bounds.Height - 8m)}' text-anchor='middle' {AxisTitleFont(plan)}>{Esc(xTitle)}</text>");
        if (!string.IsNullOrWhiteSpace(yTitle))
            builder.AppendLine($"<text x='12' y='{N(Top + area.Height / 2m)}' text-anchor='middle' {AxisTitleFont(plan)} transform='rotate(-90 12 {N(Top + area.Height / 2m)})'>{Esc(yTitle)}</text>");

        RenderLegend(builder, plan);
    }

    private void RenderTransposedCartesian(StringBuilder builder, PlotPlan plan)
    {
        var plotWidth = plan.Bounds.Width - Left - Right;
        var plotHeight = plan.Bounds.Height - Top - Bottom;
        var bandScale = plan.Scales.FirstOrDefault(scale => scale.Channel == FieldChannel.X);
        var categories = bandScale?.Categories ?? [];
        var rectLayers = plan.Layers.Where(layer => layer.Mark == MarkKind.Rect && LayerStyle(layer, "overlayType") is null).ToList();
        var stacked = rectLayers.Any(layer => layer.Stack != StackMode.None);
        var (slot, outerOffset) = CategoryLayout(categories.Length, plotHeight, bandScale);
        var showLabels = IsEnabled(plan.Style, "DATA_LABELS");
        var hasOffsetDodging = rectLayers.Any(l => HasOffsetChannel(l));
        var hasDistinctSeries = rectLayers
            .Select(l => l.SeriesKey)
            .Where(k => !string.IsNullOrWhiteSpace(k))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count() > 1;
        var isGrouped = rectLayers.Count > 1 && !hasOffsetDodging && (hasDistinctSeries || rectLayers.Any(l => LayerStyle(l, "series") is not null));
        var transposedValueScale = plan.Scales.FirstOrDefault(item => item.Channel == FieldChannel.Y);
        var sharedRibbonScaleId = plan.Layers.FirstOrDefault()?.AreaRibbonScaleId;
        if (sharedRibbonScaleId is not null && plan.Layers.All(layer => string.Equals(layer.AreaRibbonScaleId, sharedRibbonScaleId, StringComparison.OrdinalIgnoreCase)))
            transposedValueScale = plan.Scales.Single(scale => scale.Id.Equals(sharedRibbonScaleId, StringComparison.OrdinalIgnoreCase));
        RenderPlotPanel(builder, plan, Left, Top, plotWidth, plotHeight);
        if (AxisLineEnabled(plan, "x"))
            builder.AppendLine($"<line class='plot-axis-line' x1='{N(Left)}' y1='{N(Top)}' x2='{N(Left)}' y2='{N(Top + plotHeight)}' stroke='{Esc(_theme.AxisLine)}'/>");
        if (AxisLineEnabled(plan, "y"))
            builder.AppendLine($"<line class='plot-axis-line' x1='{N(Left)}' y1='{N(Top + plotHeight)}' x2='{N(Left + plotWidth)}' y2='{N(Top + plotHeight)}' stroke='{Esc(_theme.AxisLine)}'/>");
        if (IsEnabledByDefault(plan.Style, "GRID_LINES"))
        {
            var gridScale = transposedValueScale;
            if (gridScale is not null)
            {
                decimal? previousGridValue = null;
                foreach (var tick in gridScale.Ticks)
                {
                    var value = PositionNumber(tick.Value) ?? 0m;
                    var x = MapHorizontal(value, gridScale, plotWidth);
                    RenderGridLine(builder, plan, x, Top, x, Top + plotHeight);
                    if (previousGridValue.HasValue && IsEnabled(plan.Style, "MINOR_GRID_LINES"))
                    {
                        var minorX = MapHorizontal((previousGridValue.Value + value) / 2m, gridScale, plotWidth);
                        RenderGridLine(builder, plan, minorX, Top, minorX, Top + plotHeight, minor: true);
                    }
                    previousGridValue = value;
                }
            }
        }
        if (transposedValueScale is not null && IsEnabled(plan.Style, "ZERO_LINE"))
        {
            var (minimum, maximum) = Domain(transposedValueScale);
            if (minimum <= 0m && maximum >= 0m)
            {
                var zeroX = MapHorizontal(0m, transposedValueScale, plotWidth);
                var color = SafePaint(Style(plan, "ZERO_LINE_COLOR"), "#6b7280");
                var width = SafeLineWidth(Style(plan, "ZERO_LINE_WIDTH"), "1.5");
                var dash = DashAttribute(Style(plan, "ZERO_LINE_DASH"));
                builder.AppendLine($"<line class='plot-zero-line' x1='{N(zeroX)}' y1='{N(Top)}' x2='{N(zeroX)}' y2='{N(Top + plotHeight)}' stroke='{Esc(color)}' stroke-width='{width}'{dash}/>");
            }
        }
        var overlayLabels = new List<OverlayLabel>();
        foreach (var layer in plan.Layers
            .OrderBy(layer => LayerStyle(layer, "overlayType") == "ReferenceBand" ? -1 : 0)
            .ThenBy(layer => layer.ZIndex))
        {
            var scale = layer.Data.Any(datum => Channel(datum, FieldChannel.Y2) is not null)
                ? plan.Scales.FirstOrDefault(item => item.Channel == FieldChannel.Y2)
                : plan.Scales.FirstOrDefault(item => item.Channel == FieldChannel.Y);
            if (layer.AreaRibbonScaleId is { } ribbonScaleId)
                scale = plan.Scales.Single(item => item.Id.Equals(ribbonScaleId, StringComparison.OrdinalIgnoreCase));
            if (scale is null) continue;

            var overlayType = LayerStyle(layer, "overlayType");
            if (layer.Mark == MarkKind.Rect && overlayType == "ReferenceBand")
            {
                builder.AppendLine($"<g class='plot-overlay' data-overlay-type='ReferenceBand' data-z-index='{layer.ZIndex}'>");
                RenderTransposedReferenceBand(builder, layer, scale, plotWidth, plotHeight, overlayLabels);
                builder.AppendLine("</g>");
                continue;
            }
            if (layer.Mark == MarkKind.Rule && overlayType is not null)
            {
                builder.AppendLine($"<g class='plot-overlay' data-overlay-type='{Esc(overlayType)}' data-z-index='{layer.ZIndex}'>");
                var ruleColor = SafePaint(LayerStyle(layer, "color") ?? LayerStyle(layer, "fill") ?? LayerStyle(layer, "stroke"), "#888888");
                var strokeWidth = LayerStyle(layer, "stroke_width") ?? LayerStyle(layer, "width") ?? "2";
                var dashAttributes = RuleDashAttributes(layer);
                var ruleClass = overlayType == "ReferenceLine" ? " class='plot-reference-line'" : string.Empty;
                var val = layer.Data.Select(datum => Channel(datum, FieldChannel.Y)).FirstOrDefault(item => item is not null && item.Kind != ChartValueKind.Null);
                var num = PositionNumber(val);
                if (num.HasValue)
                {
                    var x = MapHorizontal(num.Value, scale, plotWidth);
                    builder.AppendLine($"<line{ruleClass} x1='{N(x)}' y1='{N(Top)}' x2='{N(x)}' y2='{N(Top + plotHeight)}' stroke='{Esc(ruleColor)}' stroke-width='{Esc(strokeWidth)}'{dashAttributes}/>");
                    var label = LayerStyle(layer, "label");
                    if (!string.IsNullOrWhiteSpace(label))
                        overlayLabels.Add(new OverlayLabel(x, Top + 15m, label, ruleColor, layer.ZIndex));
                }
                builder.AppendLine("</g>");
                continue;
            }

            var defaultColor = plan.Palette.FirstOrDefault(item => item.SeriesKey == layer.SeriesKey)?.Color ?? "#5470c6";
            var color = SafePaint(LayerStyle(layer, "fill") ?? LayerStyle(layer, "color"), defaultColor);
            // COMPAT_BREAK: 0.20.0 — accepted transposed Y_START/Y_END ribbons previously emitted no geometry.
            if (layer.Mark == MarkKind.Area && layer.Data.Any(datum => Channel(datum, FieldChannel.YStart) is not null))
            {
                RenderHorizontalArea(builder, layer, bandScale, value => MapHorizontal(value, scale, plotWidth), (datum, index) =>
                {
                    if (bandScale is not null && Continuous(bandScale) && PositionNumber(Channel(datum, FieldChannel.X)) is { } position)
                        return MapVertical(position, bandScale, plotHeight);
                    var category = Channel(datum, FieldChannel.X);
                    var categoryIndex = category is null ? index : categories.IndexOf(PlotPlanResolver.Display(category));
                    if (categoryIndex < 0) categoryIndex = index;
                    if (bandScale?.Reverse == true) categoryIndex = Math.Max(0, categories.Length - 1) - categoryIndex;
                    return Top + outerOffset + slot * (categoryIndex + .5m);
                }, color, false);
                continue;
            }
            var layerOpacity = decimal.TryParse(LayerStyle(layer, "opacity"), NumberStyles.Any, CultureInfo.InvariantCulture, out var o) ? o : 1m;
            var errorBarStyle = LayerStyle(layer, "errorBarStyle") ?? LayerStyle(layer, "ERROR_BAR_STYLE") ?? LayerStyle(layer, "error_bar_style") ?? "CAPS";
            var hasCaps = !errorBarStyle.Equals("NO_CAPS", StringComparison.OrdinalIgnoreCase);
            var points = new List<string>();
            var pointCoordinates = new List<(decimal X, decimal Y)>();
            for (var index = 0; index < layer.Data.Length; index++)
            {
                var datum = layer.Data[index];
                var value = PlotPlanResolver.Number(Channel(datum, FieldChannel.Y) ?? Channel(datum, FieldChannel.Y2) ?? ChartValue.Null());
                // Transposed marks read the value axis horizontally; an author-supplied Y_START/Y_END pair
                // is the whole extent, so such a datum carries no plain Y and must not be discarded here.
                var rangeStart = layer.Mark == MarkKind.Rect && layer.Stack == StackMode.None
                    ? PositionNumber(Channel(datum, FieldChannel.YStart)) : null;
                var rangeEnd = layer.Mark == MarkKind.Rect && layer.Stack == StackMode.None
                    ? PositionNumber(Channel(datum, FieldChannel.YEnd)) : null;
                var rangedY = rangeStart.HasValue && rangeEnd.HasValue;
                value ??= rangedY ? rangeEnd : null;
                if (datum.IsGap || !value.HasValue) continue;
                var x = MapHorizontal(value.Value, scale, plotWidth) + datum.DisplayOffsetX;
                var categoryIndex = CategoryIndexForDatum(datum, bandScale, index);
                var y = bandScale is not null && Continuous(bandScale) && categories.IsDefaultOrEmpty && PositionNumber(Channel(datum, FieldChannel.X)) is { } bandPos
                    ? MapVertical(bandPos, bandScale, plotHeight) + datum.DisplayOffsetY
                    : Top + outerOffset + slot * (categoryIndex + .5m) + datum.DisplayOffsetY;
                var datumColor = ResolveDatumColor(ColorScale(plan), datum, color);
                var datumOpacity = DatumOpacity(plan.Scales.FirstOrDefault(s => s.Channel == FieldChannel.Opacity), datum, layerOpacity);
                if (layer.Mark == MarkKind.Rect)
                {
                    var layerIndex = Math.Max(0, rectLayers.IndexOf(layer));
                    var start = rangedY
                        ? rangeStart!.Value
                        : layer.Stack != StackMode.None
                            ? PlotPlanResolver.Number(Channel(datum, FieldChannel.YStart) ?? ChartValue.From(0m)) ?? 0m
                            : 0m;
                    var end = rangedY
                        ? rangeEnd!.Value
                        : layer.Stack != StackMode.None
                            ? PlotPlanResolver.Number(Channel(datum, FieldChannel.YEnd) ?? ChartValue.From(start + value.Value)) ?? start + value.Value
                            : start + value.Value;
                    var startX = MapHorizontal(start, scale, plotWidth) + datum.DisplayOffsetX;
                    var endX = MapHorizontal(end, scale, plotWidth) + datum.DisplayOffsetX;
                    var groupHeight = slot * layer.BandSize;
                    decimal barHeight;
                    decimal top;
                    if (stacked)
                    {
                        barHeight = groupHeight;
                        top = y - groupHeight / 2m;
                    }
                    else if (HasOffsetChannel(layer, FieldChannel.XOffset))
                    {
                        var offsetCount = OffsetCategoryCount(plan, FieldChannel.XOffset);
                        var seriesGap = UnitStyle(plan, "SERIES_GAP");
                        var gapHeight = seriesGap.HasValue
                            ? groupHeight * seriesGap.Value / (offsetCount + seriesGap.Value * (offsetCount - 1))
                            : 0m;
                        barHeight = seriesGap.HasValue
                            ? (groupHeight - gapHeight * (offsetCount - 1)) / offsetCount
                            : groupHeight / offsetCount;
                        top = y - barHeight / 2m;
                    }
                    else if (isGrouped)
                    {
                        var seriesGap = UnitStyle(plan, "SERIES_GAP");
                        var gapHeight = seriesGap.HasValue
                            ? groupHeight * seriesGap.Value / (rectLayers.Count + seriesGap.Value * (rectLayers.Count - 1))
                            : 0m;
                        barHeight = seriesGap.HasValue
                            ? (groupHeight - gapHeight * (rectLayers.Count - 1)) / Math.Max(1, rectLayers.Count)
                            : groupHeight / Math.Max(1, rectLayers.Count);
                        top = y - groupHeight / 2m + layerIndex * (barHeight + gapHeight);
                    }
                    else if (rectLayers.Count > 1 && layer.BandSize < .75m)
                    {
                        barHeight = groupHeight * 0.42m;
                        top = y - barHeight / 2m;
                    }
                    else
                    {
                        barHeight = groupHeight;
                        top = y - groupHeight / 2m;
                    }
                    var drawHeight = Math.Max(1m, barHeight - (UnitStyle(plan, "SERIES_GAP").HasValue ? 0m : 1m));
                    // Transposing swaps the axes, so an X_START/X_END span becomes the vertical extent and
                    // replaces the category band this datum would otherwise occupy.
                    var spanStart = layer.Stack == StackMode.None ? PositionNumber(Channel(datum, FieldChannel.XStart)) : null;
                    var spanEnd = layer.Stack == StackMode.None ? PositionNumber(Channel(datum, FieldChannel.XEnd)) : null;
                    var rangedBand = spanStart.HasValue && spanEnd.HasValue && bandScale is not null && Continuous(bandScale);
                    if (rangedBand)
                    {
                        var firstY = MapVertical(spanStart!.Value, bandScale!, plotHeight) + datum.DisplayOffsetY;
                        var secondY = MapVertical(spanEnd!.Value, bandScale!, plotHeight) + datum.DisplayOffsetY;
                        top = Math.Min(firstY, secondY);
                        drawHeight = Math.Max(1m, Math.Abs(secondY - firstY));
                    }
                    var barMinHeightOpt = Style(plan, "BAR_MIN_HEIGHT") ?? LayerStyle(layer, "bar_min_height") ?? LayerStyle(layer, "barMinHeight");
                    var barMinHeight = 1m;
                    if (barMinHeightOpt is not null && decimal.TryParse(barMinHeightOpt, NumberStyles.Any, CultureInfo.InvariantCulture, out var bmh) && bmh > 1m)
                    {
                        barMinHeight = bmh;
                    }
                    var rawWidth = Math.Abs(endX - startX);
                    var barWidth = Math.Max(barMinHeight, rawWidth);
                    var barLeft = (rangedY || rangedBand) ? Math.Min(startX, endX) : ((endX >= startX) ? startX : (startX - barWidth));
                    var rectLabel = FormatDataLabel(rangedY ? end : value.Value, DataFormat(plan));
                    var rectTitle = rangedY
                        ? $"{FormatDataLabel(start, DataFormat(plan))} to {FormatDataLabel(end, DataFormat(plan))}"
                        : rectLabel;
                    var rangedClass = rangedY || rangedBand ? " class='plot-range-rect'" : string.Empty;
                    var extent = rangedY || rangedBand ? string.Empty : ExtentAttributes(layer);
                    var hoverFocus = LayerStyle(layer, "hoverFocus") ?? LayerStyle(layer, "hover_focus") ?? Style(plan, "HOVER_FOCUS");
                    var seriesAttr = (hoverFocus?.Equals("SERIES", StringComparison.OrdinalIgnoreCase) == true && (layer.SeriesKey ?? layer.Id) is { } sk) ? $" data-series='{Esc(sk)}'" : string.Empty;
                    builder.AppendLine($"<rect{rangedClass} x='{N(barLeft)}' y='{N(top)}' width='{N(barWidth)}' height='{N(drawHeight)}' fill='{Esc(datumColor)}' fill-opacity='{N(Math.Clamp(datumOpacity, 0m, 1m))}' data-row-index='{datum.RowIndex}'{extent}{seriesAttr}><title>{Esc(rectTitle)}</title></rect>");
                    var errorLow = PlotPlanResolver.Number(Channel(datum, FieldChannel.ErrorLow) ?? ChartValue.Null());
                    var errorHigh = PlotPlanResolver.Number(Channel(datum, FieldChannel.ErrorHigh) ?? ChartValue.Null());
                    if (errorLow.HasValue && errorHigh.HasValue)
                    {
                        var lowX = MapHorizontal(errorLow.Value, scale, plotWidth) + datum.DisplayOffsetX;
                        var highX = MapHorizontal(errorHigh.Value, scale, plotWidth) + datum.DisplayOffsetX;
                        var capHeight = Math.Max(2m, Math.Min(drawHeight * 0.3m, 6m));
                        builder.AppendLine($"<g class='plot-error-bar' data-row-index='{datum.RowIndex}'>");
                        builder.AppendLine($"<line class='plot-error-bar-stem' x1='{N(lowX)}' y1='{N(y)}' x2='{N(highX)}' y2='{N(y)}' stroke='{Esc(datumColor)}' stroke-width='1.5'/>");
                        if (hasCaps)
                        {
                            builder.AppendLine($"<line class='plot-error-bar-cap' x1='{N(lowX)}' y1='{N(y - capHeight)}' x2='{N(lowX)}' y2='{N(y + capHeight)}' stroke='{Esc(datumColor)}' stroke-width='1.5'/>");
                            builder.AppendLine($"<line class='plot-error-bar-cap' x1='{N(highX)}' y1='{N(y - capHeight)}' x2='{N(highX)}' y2='{N(y + capHeight)}' stroke='{Esc(datumColor)}' stroke-width='1.5'/>");
                        }
                        builder.AppendLine("</g>");
                    }
                    if (showLabels)
                    {
                        var position = Style(plan, "DATA_LABELS:POSITION") ?? "OUTSIDE_RIGHT";
                        var positive = end >= start;
                        var labelX = endX + (positive ? 4m : -4m);
                        var anchor = positive ? "start" : "end";
                        var labelColor = SafePaint(Style(plan, "DATA_LABELS:COLOR"), _theme.TitleColor);
                        var labelFontSize = FontSize(Style(plan, "DATA_LABELS:FONT_SIZE"));
                        if (position.Contains("INSIDE", StringComparison.OrdinalIgnoreCase))
                        {
                            var ratio = position.Contains("MIDDLE", StringComparison.OrdinalIgnoreCase) ? .5m
                                : position.Contains("LEFT", StringComparison.OrdinalIgnoreCase) || position.Contains("BOTTOM", StringComparison.OrdinalIgnoreCase) ? .12m
                                : .88m;
                            labelX = startX + (endX - startX) * ratio;
                            anchor = "middle";
                            labelColor = SafePaint(Style(plan, "DATA_LABELS:COLOR"), "white");
                        }
                        RenderDataLabelBackground(builder, plan, datum.RowIndex, labelX, y + 3m, anchor, labelFontSize, rectLabel);
                        builder.AppendLine($"<text x='{N(labelX)}' y='{N(y + 3m)}' text-anchor='{anchor}' font-size='{N(labelFontSize)}' fill='{Esc(labelColor)}'>{Esc(rectLabel)}</text>");
                    }
                }
                else if (layer.Mark == MarkKind.Tick)
                {
                    var half = slot * layer.BandSize / 2m;
                    var dx = layer.TickOrientation == TickOrientation.Horizontal ? half : 0m;
                    var dy = dx == 0m ? half : 0m;
                    var width = Math.Clamp(layer.TickThickness * 8m, 1m, 8m);
                    builder.AppendLine($"<line class='plot-tick' x1='{N(x - dx)}' y1='{N(y - dy)}' x2='{N(x + dx)}' y2='{N(y + dy)}' stroke='{Esc(datumColor)}' stroke-width='{N(width)}' data-row-index='{datum.RowIndex}'><title>{Esc(PlotPlanResolver.Display(Channel(datum, FieldChannel.Tooltip) ?? ChartValue.From(value.Value)))}</title></line>");
                }
                else if (layer.Mark == MarkKind.Rule)
                {
                    var ruleHeight = slot * .75m;
                    var y1 = y - ruleHeight / 2m;
                    var y2 = y + ruleHeight / 2m;
                    var strokeWidth = LayerStyle(layer, "stroke_width") ?? LayerStyle(layer, "width") ?? "3";
                    builder.AppendLine($"<line x1='{N(x)}' y1='{N(y1)}' x2='{N(x)}' y2='{N(y2)}' stroke='{Esc(datumColor)}' stroke-width='{Esc(strokeWidth)}'{RuleDashAttributes(layer)}/>");
                }
                else if (layer.Mark == MarkKind.Text)
                {
                    var text = EncodingText(datum, ConditionalEncodingChannel.Text)
                        ?? (Channel(datum, FieldChannel.Text) is { } textValue ? PlotPlanResolver.Display(textValue) : null);
                    if (!string.IsNullOrEmpty(text))
                        builder.AppendLine($"<text x='{N(x)}' y='{N(y - 5m)}' text-anchor='middle' font-size='10' fill='{Esc(datumColor)}'>{Esc(text)}</text>");
                }
                else if (layer.Mark == MarkKind.Point)
                {
                    var errorLow = PlotPlanResolver.Number(Channel(datum, FieldChannel.ErrorLow) ?? ChartValue.Null());
                    var errorHigh = PlotPlanResolver.Number(Channel(datum, FieldChannel.ErrorHigh) ?? ChartValue.Null());
                    if (errorLow.HasValue && errorHigh.HasValue)
                    {
                        var lowX = MapHorizontal(errorLow.Value, scale, plotWidth) + datum.DisplayOffsetX;
                        var highX = MapHorizontal(errorHigh.Value, scale, plotWidth) + datum.DisplayOffsetX;
                        const decimal capHeight = 4m;
                        builder.AppendLine($"<g class='plot-error-bar' data-row-index='{datum.RowIndex}'>");
                        builder.AppendLine($"<line class='plot-error-bar-stem' x1='{N(lowX)}' y1='{N(y)}' x2='{N(highX)}' y2='{N(y)}' stroke='{Esc(datumColor)}' stroke-width='1.5'/>");
                        if (hasCaps)
                        {
                            builder.AppendLine($"<line class='plot-error-bar-cap' x1='{N(lowX)}' y1='{N(y - capHeight)}' x2='{N(lowX)}' y2='{N(y + capHeight)}' stroke='{Esc(datumColor)}' stroke-width='1.5'/>");
                            builder.AppendLine($"<line class='plot-error-bar-cap' x1='{N(highX)}' y1='{N(y - capHeight)}' x2='{N(highX)}' y2='{N(y + capHeight)}' stroke='{Esc(datumColor)}' stroke-width='1.5'/>");
                        }
                        builder.AppendLine("</g>");
                    }
                    RenderPointSymbol(builder, PointShape(plan, layer, datum), x, y, 3m,
                        datumColor, "plot-point", datum.RowIndex, null, PointStrokeAttributes(layer));
                }
                if (layer.Mark == MarkKind.Line && IsEnabledByDefault(plan.Style, "SYMBOLS"))
                    RenderPointSymbol(builder, PointShape(plan, layer, datum), x, y, 3m,
                        datumColor, "plot-line-symbol", datum.RowIndex, FormatDataLabel(value.Value, DataFormat(plan)),
                        PointStrokeAttributes(layer));
                if (layer.Mark is MarkKind.Line or MarkKind.Area)
                {
                    points.Add($"{N(x)} {N(y)}");
                    pointCoordinates.Add((x, y));
                }
            }
            if (layer.Mark == MarkKind.Line && points.Count > 1)
                builder.AppendLine($"<path d='M {string.Join(" L ", points)}' fill='none' stroke='{Esc(color)}' stroke-width='{LineWidth(layer, "2")}'/>");
            else if (layer.Mark == MarkKind.Area)
            {
                var isConfidence = layer.Data.Any(datum => Channel(datum, FieldChannel.ConfidenceLow) is not null || Channel(datum, FieldChannel.ConfidenceHigh) is not null);
                if (isConfidence)
                {
                    var ribbonSegments = new List<(List<(decimal X, decimal Y)> Upper, List<(decimal X, decimal Y)> Lower)>
                        { (new(), new()) };
                    for (var i = 0; i < layer.Data.Length; i++)
                    {
                        var datum = layer.Data[i];
                        var lowVal = PositionNumber(Channel(datum, FieldChannel.ConfidenceLow));
                        var highVal = PositionNumber(Channel(datum, FieldChannel.ConfidenceHigh));
                        if (datum.IsGap || !lowVal.HasValue || !highVal.HasValue)
                        {
                            if (ribbonSegments[^1].Upper.Count > 0) ribbonSegments.Add((new(), new()));
                            continue;
                        }
                        var y = Top + outerOffset + slot * (i + .5m) + datum.DisplayOffsetY;
                        ribbonSegments[^1].Upper.Add((MapHorizontal(highVal.Value, scale, plotWidth), y));
                        ribbonSegments[^1].Lower.Add((MapHorizontal(lowVal.Value, scale, plotWidth), y));
                    }
                    foreach (var segment in ribbonSegments.Where(segment => segment.Upper.Count > 1))
                    {
                        var path = $"M {string.Join(" L ", segment.Upper.Select(p => $"{N(p.X)} {N(p.Y)}"))} " +
                            $"L {string.Join(" L ", segment.Lower.AsEnumerable().Reverse().Select(p => $"{N(p.X)} {N(p.Y)}"))} Z";
                        builder.AppendLine($"<path class='plot-confidence-band' d='{path}' fill='{Esc(color)}' fill-opacity='.2' stroke='{Esc(color)}' stroke-width='1'/>");
                    }
                }
                else if (points.Count > 1)
                {
                    var baselineOpt = LayerStyle(layer, "areaBaseline") ?? LayerStyle(layer, "area_baseline") ?? Style(plan, "AREA_BASELINE");
                    var baselineVal = 0m;
                    if (baselineOpt is not null && decimal.TryParse(baselineOpt, NumberStyles.Any, CultureInfo.InvariantCulture, out var bVal))
                    {
                        baselineVal = bVal;
                    }
                    var baseline = MapHorizontal(baselineVal, scale, plotWidth);
                    var hoverFocus = LayerStyle(layer, "hoverFocus") ?? LayerStyle(layer, "hover_focus") ?? Style(plan, "HOVER_FOCUS");
                    var seriesAttr = (hoverFocus?.Equals("SERIES", StringComparison.OrdinalIgnoreCase) == true && (layer.SeriesKey ?? layer.Id) is { } sk) ? $" data-series='{Esc(sk)}'" : string.Empty;
                    builder.AppendLine($"<path{seriesAttr} d='M {N(baseline)} {N(pointCoordinates[0].Y)} L {string.Join(" L ", points)} L {N(baseline)} {N(pointCoordinates[^1].Y)} Z' fill='{Esc(color)}' fill-opacity='0.25' stroke='{Esc(color)}' stroke-width='2'/>");
                }
            }
        }
        RenderVerticalCategoryAxisLabels(builder, plan, categories, plotHeight, bandScale);
        if (transposedValueScale is not null)
        {
            for (var index = 0; index < transposedValueScale.Ticks.Length; index++)
            {
                if (SkipTickLabel(transposedValueScale, index)) continue;
                var tick = transposedValueScale.Ticks[index];
                var x = MapHorizontal(PositionNumber(tick.Value) ?? 0m, transposedValueScale, plotWidth);
                builder.AppendLine($"<text class='plot-axis-label' data-axis-index='{index}' x='{N(x)}' y='{N(Top + plotHeight + 16m)}' text-anchor='middle' {AxisLabelFont(plan)}>{Esc(tick.Label)}</text>");
            }
        }
        var xTitle = bandScale?.Title ?? Style(plan, "axis:x:label") ?? Style(plan, "axis:x:title");
        var yTitle = transposedValueScale?.Title ?? Style(plan, "axis:y:label") ?? Style(plan, "axis:y:title");
        if (!string.IsNullOrWhiteSpace(yTitle))
            builder.AppendLine($"<text x='{N(Left + plotWidth / 2m)}' y='{N(plan.Bounds.Height - 8m)}' text-anchor='middle' {AxisTitleFont(plan)}>{Esc(yTitle)}</text>");
        if (!string.IsNullOrWhiteSpace(xTitle))
            builder.AppendLine($"<text x='12' y='{N(Top + plotHeight / 2m)}' text-anchor='middle' {AxisTitleFont(plan)} transform='rotate(-90 12 {N(Top + plotHeight / 2m)})'>{Esc(xTitle)}</text>");
        RenderOverlayLabels(builder, overlayLabels, plotHeight);
        RenderLegend(builder, plan);
    }

    private static bool LegendEnabled(PlotPlan plan)
    {
        var value = Style(plan, "LEGEND");
        return value is null || (!value.Equals("OFF", StringComparison.OrdinalIgnoreCase) &&
            !value.Equals("FALSE", StringComparison.OrdinalIgnoreCase) && value != "0");
    }

    private static string LegendPosition(PlotPlan plan)
    {
        var position = Style(plan, "LEGEND_POSITION");
        if (!string.IsNullOrWhiteSpace(position)) return position.ToUpperInvariant();
        position = Style(plan, "LEGEND");
        return position is "TOP" or "BOTTOM" or "LEFT" or "RIGHT" or "INSIDE"
            ? position.ToUpperInvariant()
            : "BOTTOM";
    }

    private static string LegendAnchor(PlotPlan plan)
    {
        var anchor = Style(plan, "LEGEND_ANCHOR");
        return anchor?.ToUpperInvariant() switch
        {
            "TOP_LEFT" => "TOP_LEFT",
            "BOTTOM_LEFT" => "BOTTOM_LEFT",
            "BOTTOM_RIGHT" => "BOTTOM_RIGHT",
            _ => "TOP_RIGHT"
        };
    }

    private static bool LegendIsVertical(PlotPlan plan, string position)
    {
        var orientation = Style(plan, "LEGEND_ORIENTATION");
        if (!string.IsNullOrWhiteSpace(orientation))
        {
            if (orientation.Equals("VERTICAL", StringComparison.OrdinalIgnoreCase)) return true;
            if (orientation.Equals("HORIZONTAL", StringComparison.OrdinalIgnoreCase)) return false;
        }
        return position is "LEFT" or "RIGHT" or "INSIDE";
    }

    private static bool LegendIsReverse(PlotPlan plan)
    {
        var reverse = Style(plan, "LEGEND_REVERSE");
        return reverse is not null && (reverse.Equals("ON", StringComparison.OrdinalIgnoreCase) ||
            reverse.Equals("TRUE", StringComparison.OrdinalIgnoreCase) || reverse == "1");
    }

    private static int? LegendColumns(PlotPlan plan)
    {
        var colStr = Style(plan, "LEGEND_COLUMNS");
        if (int.TryParse(colStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var cols) && cols > 0)
            return cols;
        return null;
    }

    private static string? LegendTitle(PlotPlan plan)
    {
        var title = Style(plan, "LEGEND_TITLE");
        if (string.IsNullOrWhiteSpace(title) || title.Equals("NONE", StringComparison.OrdinalIgnoreCase)) return null;
        return title;
    }

    private static string ResolveEffectiveLegendPosition(PlotPlan plan, PlotSvgRenderOptions options)
    {
        var authored = Style(plan, "LEGEND_POSITION")
            ?? (Style(plan, "LEGEND") is "TOP" or "BOTTOM" or "LEFT" or "RIGHT" or "INSIDE" ? Style(plan, "LEGEND") : null);
        var pos = LegendPosition(plan);
        if (options.EmbedInCard && plan.Legend.Length > 1 && LegendEnabled(plan))
        {
            if (plan.Layers.Any(l => l.Mark == MarkKind.Arc)
                && authored is null
                && plan.Bounds.Width >= plan.Bounds.Height * 1.9m)
                return "RIGHT";
            if (pos == "RIGHT" && plan.Bounds.Width <= 420m)
                return "BOTTOM";
            if (pos == "BOTTOM" && plan.Bounds.Height <= 280m && plan.Bounds.Width >= 560m)
                return "TOP";
        }
        return pos;
    }

    private void RenderLegend(StringBuilder builder, PlotPlan plan)
    {
        if (!LegendEnabled(plan)) return;
        var continuous = plan.Scales.FirstOrDefault(scale => scale.ColorRange is not null);
        if (continuous?.ColorRange is { } range)
        {
            var gradientId = $"{plan.SpecId}-continuous-color";
            var colorbarX = plan.Bounds.Width - 140m;
            var colorbarY = _options.EffectiveSuppressTitle ? 8m : 28m;
            builder.AppendLine($"<defs><linearGradient id='{Esc(gradientId)}'><stop offset='0%' stop-color='{Esc(range.Low)}'/>{(range.Mid is null ? string.Empty : $"<stop offset='{N(ColorMidOffset(continuous, range) * 100m)}%' stop-color='{Esc(range.Mid)}'/>")}<stop offset='100%' stop-color='{Esc(range.High)}'/></linearGradient></defs>");
            builder.AppendLine($"<rect class='plot-colorbar' x='{N(colorbarX)}' y='{N(colorbarY)}' width='110' height='9' fill='url(#{Esc(gradientId)})'><title>{Esc(range.AccessibleDescription)}</title></rect>");
            var colorbarText = _theme.IsDark ? _theme.TextMuted : "#555";
            builder.AppendLine($"<text x='{N(colorbarX)}' y='{N(colorbarY + 19m)}' font-size='8' fill='{Esc(colorbarText)}'>{Esc(continuous.Ticks[0].Label)}</text>");
            builder.AppendLine($"<text x='{N(colorbarX + 110m)}' y='{N(colorbarY + 19m)}' text-anchor='end' font-size='8' fill='{Esc(colorbarText)}'>{Esc(continuous.Ticks[^1].Label)}</text>");
            return;
        }

        if (plan.Legend.Length == 0) return;
        var explicitOn = Style(plan, "LEGEND") is "ON" or "TRUE" or "1";
        var legendTitle = LegendTitle(plan);
        if (plan.Legend.Length <= 1 && !explicitOn && legendTitle is null) return;

        var entries = LegendIsReverse(plan)
            ? plan.Legend.Reverse().ToArray()
            : plan.Legend.ToArray();

        var fontSizeStr = Style(plan, "LEGEND_FONT_SIZE") ?? (_compactCanvas ? "10" : "9");
        var fontColor = Style(plan, "LEGEND_FONT_COLOR") ?? _theme.TextSecondary;
        var fontWeight = Style(plan, "LEGEND_FONT_WEIGHT");
        var weightAttr = !string.IsNullOrWhiteSpace(fontWeight) ? $" font-weight='{Esc(fontWeight)}'" : "";

        decimal fontSizeVal = _compactCanvas ? 10m : 9m;
        var trimmedSize = fontSizeStr.Trim().TrimEnd('p', 'x', 'P', 'X', 't', 'T');
        if (decimal.TryParse(trimmedSize, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsedSize) && parsedSize > 0)
            fontSizeVal = parsedSize;

        var rowHeight = _compactCanvas ? Math.Max(14m, fontSizeVal + 5m) : Math.Max(16m, fontSizeVal + 7m);
        var position = ResolveEffectiveLegendPosition(plan, _options);
        var isInside = position == "INSIDE";
        var anchor = isInside ? LegendAnchor(plan) : "TOP_RIGHT";
        var isVertical = LegendIsVertical(plan, position);
        var columns = LegendColumns(plan);

        if (isInside)
        {
            RenderInsideLegend(builder, plan, entries, legendTitle, fontSizeStr, fontSizeVal, fontColor, fontWeight, weightAttr, rowHeight, anchor, isVertical, columns);
            return;
        }

        if (isVertical)
        {
            RenderVerticalLegend(builder, plan, entries, legendTitle, fontSizeStr, fontSizeVal, fontColor, fontWeight, weightAttr, rowHeight, position, columns);
            return;
        }

        RenderHorizontalLegend(builder, plan, entries, legendTitle, fontSizeStr, fontSizeVal, fontColor, fontWeight, weightAttr, rowHeight, position, columns);
    }

    private void RenderInsideLegend(
        StringBuilder builder,
        PlotPlan plan,
        LegendEntry[] entries,
        string? legendTitle,
        string fontSizeStr,
        decimal fontSizeVal,
        string fontColor,
        string? fontWeight,
        string weightAttr,
        decimal rowHeight,
        string anchor,
        bool isVertical,
        int? columns)
    {
        var titleWeight = !string.IsNullOrWhiteSpace(fontWeight) ? $" font-weight='{Esc(fontWeight)}'" : " font-weight='bold'";
        int cols = columns ?? (isVertical ? 1 : Math.Min(entries.Length, 4));
        int rows = (int)Math.Ceiling((double)entries.Length / cols);

        decimal maxLabelWidth = entries.Length > 0
            ? entries.Max(e => Math.Max(50m, e.Label.Length * (fontSizeVal * 0.65m) + 25m))
            : 65m;
        if (legendTitle is not null)
            maxLabelWidth = Math.Max(maxLabelWidth, legendTitle.Length * (fontSizeVal * 0.7m) + 12m);

        decimal boxWidth = cols * maxLabelWidth + 16m;
        decimal titleHeight = legendTitle is not null ? rowHeight : 0m;
        decimal boxHeight = rows * rowHeight + titleHeight + 12m;

        decimal plotAreaLeft = Left;
        decimal plotAreaTop = Top;
        decimal plotAreaRight = plan.Bounds.Width - Right;
        decimal plotAreaBottom = plan.Bounds.Height - Bottom;

        decimal boxX = anchor switch
        {
            "TOP_LEFT" or "BOTTOM_LEFT" => plotAreaLeft + 8m,
            _ => plotAreaRight - boxWidth - 8m
        };

        decimal boxY = anchor switch
        {
            "BOTTOM_LEFT" or "BOTTOM_RIGHT" => plotAreaBottom - boxHeight - 8m,
            _ => plotAreaTop + 8m
        };

        builder.AppendLine("<g class='plot-legend plot-legend-inside'>");
        builder.AppendLine($"<rect class='plot-legend-bg' x='{N(boxX)}' y='{N(boxY)}' width='{N(boxWidth)}' height='{N(boxHeight)}' fill='{Esc(_theme.OverlayBg)}' fill-opacity='0.88' stroke='{Esc(_theme.OverlayBorder)}' stroke-width='1' rx='4'/>");

        decimal contentX = boxX + 8m;
        decimal currentY = boxY + 6m + fontSizeVal;

        if (legendTitle is not null)
        {
            builder.AppendLine($"<text class='plot-legend-title' x='{N(contentX)}' y='{N(currentY)}' font-size='{Esc(fontSizeStr)}' fill='{Esc(fontColor)}'{titleWeight}>{Esc(legendTitle)}</text>");
            currentY += rowHeight;
        }

        for (int i = 0; i < entries.Length; i++)
        {
            var entry = entries[i];
            int col = i % cols;
            int row = i / cols;
            decimal entryX = contentX + col * maxLabelWidth;
            decimal entryY = currentY + row * rowHeight;

            builder.AppendLine($"<rect x='{N(entryX)}' y='{N(entryY - 8m)}' width='9' height='9' fill='{Esc(SafePaint(entry.Color, "#5470c6"))}'/>");
            builder.AppendLine($"<text x='{N(entryX + 13m)}' y='{N(entryY)}' font-size='{Esc(fontSizeStr)}' fill='{Esc(fontColor)}'{weightAttr}>{Esc(entry.Label)}</text>");
        }

        builder.AppendLine("</g>");
    }

    private void RenderVerticalLegend(
        StringBuilder builder,
        PlotPlan plan,
        LegendEntry[] entries,
        string? legendTitle,
        string fontSizeStr,
        decimal fontSizeVal,
        string fontColor,
        string? fontWeight,
        string weightAttr,
        decimal rowHeight,
        string position,
        int? columns)
    {
        var titleWeight = !string.IsNullOrWhiteSpace(fontWeight) ? $" font-weight='{Esc(fontWeight)}'" : " font-weight='bold'";
        decimal x = position == "RIGHT" ? plan.Bounds.Width - 105m : (position == "LEFT" ? 8m : Left);
        decimal topY = _options.EffectiveSuppressTitle ? 14m : 29m;
        decimal y = position == "TOP" ? topY : (position == "BOTTOM" ? plan.Bounds.Height - 12m - (entries.Length - 1) * rowHeight : Top);

        if (legendTitle is not null)
        {
            builder.AppendLine($"<text class='plot-legend-title' x='{N(x)}' y='{N(y)}' font-size='{Esc(fontSizeStr)}' fill='{Esc(fontColor)}'{titleWeight}>{Esc(legendTitle)}</text>");
            y += rowHeight;
        }

        int cols = columns ?? 1;
        decimal colWidth = cols > 1
            ? Math.Max(70m, entries.Max(e => e.Label.Length * (fontSizeVal * 0.65m) + 25m))
            : 0m;

        for (int i = 0; i < entries.Length; i++)
        {
            var entry = entries[i];
            int col = i % cols;
            int row = i / cols;
            decimal entryX = cols > 1 ? x + col * colWidth : x;
            decimal entryY = y + row * rowHeight;

            builder.AppendLine($"<rect x='{N(entryX)}' y='{N(entryY - 8m)}' width='9' height='9' fill='{Esc(SafePaint(entry.Color, "#5470c6"))}'/>");
            builder.AppendLine($"<text x='{N(entryX + 13m)}' y='{N(entryY)}' font-size='{Esc(fontSizeStr)}' fill='{Esc(fontColor)}'{weightAttr}>{Esc(entry.Label)}</text>");
        }
    }

    private void RenderHorizontalLegend(
        StringBuilder builder,
        PlotPlan plan,
        LegendEntry[] entries,
        string? legendTitle,
        string fontSizeStr,
        decimal fontSizeVal,
        string fontColor,
        string? fontWeight,
        string weightAttr,
        decimal rowHeight,
        string position,
        int? columns)
    {
        var titleWeight = !string.IsNullOrWhiteSpace(fontWeight) ? $" font-weight='{Esc(fontWeight)}'" : " font-weight='bold'";
        decimal startX = position == "RIGHT" ? plan.Bounds.Width - 105m : (position == "LEFT" ? 8m : Left);
        decimal maxX = position == "RIGHT" ? plan.Bounds.Width - 10m : (position == "LEFT" ? Left : plan.Bounds.Width - Right);
        decimal availableWidth = Math.Max(100m, maxX - startX);
        decimal topY = _options.EffectiveSuppressTitle ? 14m : 29m;

        if (columns.HasValue)
        {
            int cols = columns.Value;
            int totalRows = (int)Math.Ceiling((double)entries.Length / cols);
            decimal colWidth = Math.Max(65m, availableWidth / cols);
            decimal startY = position == "TOP" ? topY : (position == "BOTTOM" ? plan.Bounds.Height - 12m - (totalRows - 1) * rowHeight : Top);

            if (legendTitle is not null)
            {
                builder.AppendLine($"<text class='plot-legend-title' x='{N(startX)}' y='{N(startY)}' font-size='{Esc(fontSizeStr)}' fill='{Esc(fontColor)}'{titleWeight}>{Esc(legendTitle)}</text>");
                startY += rowHeight;
            }

            for (int i = 0; i < entries.Length; i++)
            {
                var entry = entries[i];
                int col = i % cols;
                int row = i / cols;
                decimal entryX = startX + col * colWidth;
                decimal entryY = startY + row * rowHeight;

                builder.AppendLine($"<rect x='{N(entryX)}' y='{N(entryY - 8m)}' width='9' height='9' fill='{Esc(SafePaint(entry.Color, "#5470c6"))}'/>");
                builder.AppendLine($"<text x='{N(entryX + 13m)}' y='{N(entryY)}' font-size='{Esc(fontSizeStr)}' fill='{Esc(fontColor)}'{weightAttr}>{Esc(entry.Label)}</text>");
            }
            return;
        }

        decimal curX = startX;
        decimal titleWidth = legendTitle is not null ? legendTitle.Length * (fontSizeVal * 0.7m) + 12m : 0m;
        curX += titleWidth;
        int simRows = 1;
        for (int i = 0; i < entries.Length; i++)
        {
            decimal itemWidth = Math.Max(65m, entries[i].Label.Length * 6m + 25m);
            if (curX + itemWidth > maxX && curX > startX)
            {
                simRows++;
                curX = startX;
            }
            curX += itemWidth;
        }

        decimal renderStartY = position == "TOP" ? topY : (position == "BOTTOM" ? plan.Bounds.Height - 12m - (simRows - 1) * rowHeight : Top);
        curX = startX;
        decimal renderCurrentY = renderStartY;

        if (legendTitle is not null)
        {
            builder.AppendLine($"<text class='plot-legend-title' x='{N(curX)}' y='{N(renderCurrentY)}' font-size='{Esc(fontSizeStr)}' fill='{Esc(fontColor)}'{titleWeight}>{Esc(legendTitle)}:</text>");
            curX += titleWidth;
        }

        for (int i = 0; i < entries.Length; i++)
        {
            var entry = entries[i];
            decimal itemWidth = Math.Max(65m, entry.Label.Length * 6m + 25m);
            if (curX + itemWidth > maxX && curX > startX)
            {
                curX = startX;
                renderCurrentY += rowHeight;
            }

            decimal entryX = curX;
            decimal entryY = renderCurrentY;

            builder.AppendLine($"<rect x='{N(entryX)}' y='{N(entryY - 8m)}' width='9' height='9' fill='{Esc(SafePaint(entry.Color, "#5470c6"))}'/>");
            builder.AppendLine($"<text x='{N(entryX + 13m)}' y='{N(entryY)}' font-size='{Esc(fontSizeStr)}' fill='{Esc(fontColor)}'{weightAttr}>{Esc(entry.Label)}</text>");

            curX += itemWidth;
        }
    }

    private static decimal MapHorizontal(decimal value, ResolvedScale scale, decimal plotWidth)
    {
        var (minimum, maximum) = Domain(scale);
        var ratio = Ratio(value, minimum, maximum, scale.Kind);
        return Left + (scale.Reverse ? 1m - ratio : ratio) * plotWidth;
    }

    private static void RenderMicroSparkline(StringBuilder builder, PlotPlan plan)
    {
        var width = plan.Bounds.Width;
        var height = plan.Bounds.Height;
        var pad = 3m;
        var color = SafePaint(Style(plan, "COLOR"), "#5470c6");
        var layer = plan.Layers.FirstOrDefault();
        var yScale = plan.Scales.FirstOrDefault(scale => scale.Channel == FieldChannel.Y);
        if (layer is null || yScale is null) return;
        var segments = new List<List<(decimal X, decimal Y, decimal Value)>> { new() };
        var denominator = Math.Max(1, layer.Data.Length - 1);
        for (var index = 0; index < layer.Data.Length; index++)
        {
            var datum = layer.Data[index];
            var value = PlotPlanResolver.Number(Channel(datum, FieldChannel.Y) ?? ChartValue.Null());
            if (datum.IsGap || !value.HasValue)
            {
                if (segments[^1].Count > 0) segments.Add(new());
                continue;
            }
            var x = pad + (width - 2m * pad) * index / denominator;
            var (minimum, maximum) = Domain(yScale);
            var y = pad + (height - 2m * pad) - (value.Value - minimum) / (maximum - minimum) * (height - 2m * pad);
            segments[^1].Add((x, Math.Clamp(y, pad, height - pad), value.Value));
        }
        var points = segments.SelectMany(segment => segment).ToList();
        if (points.Count == 0) return;
        if (layer.Mark == MarkKind.Rect)
        {
            var slot = (width - 2m * pad) / Math.Max(1, layer.Data.Length);
            var baseline = height - pad;
            foreach (var point in points)
                builder.AppendLine($"<rect x='{N(point.X - slot * .35m)}' y='{N(point.Y)}' width='{N(Math.Max(1m, slot * .7m))}' height='{N(Math.Max(1m, baseline - point.Y))}' rx='1' fill='{Esc(color)}'/>");
        }
        else
        {
            foreach (var segment in segments.Where(segment => segment.Count > 0))
            {
                var path = "M " + string.Join(" L ", segment.Select(point => $"{N(point.X)} {N(point.Y)}"));
                if (layer.Mark == MarkKind.Area && segment.Count > 1)
                    builder.AppendLine($"<path d='{path} L {N(segment[^1].X)} {N(height - pad)} L {N(segment[0].X)} {N(height - pad)} Z' fill='{Esc(color)}' fill-opacity='.22'/>");
                if (segment.Count > 1)
                    builder.AppendLine($"<path d='{path}' fill='none' stroke='{Esc(color)}' stroke-width='2' stroke-linecap='round' stroke-linejoin='round'/>");
            }
            builder.AppendLine($"<circle cx='{N(points[0].X)}' cy='{N(points[0].Y)}' r='2' fill='{Esc(color)}'/>");
            if (points.Count > 1) builder.AppendLine($"<circle cx='{N(points[^1].X)}' cy='{N(points[^1].Y)}' r='2' fill='{Esc(color)}'/>");
        }

        var ruleLayer = plan.Layers.FirstOrDefault(l => l.Mark == MarkKind.Rule);
        if (ruleLayer is not null)
        {
            var ruleParam = LayerStyle(ruleLayer, "parameter");
            decimal? ruleVal = null;
            if (decimal.TryParse(ruleParam, NumberStyles.Number, CultureInfo.InvariantCulture, out var rv))
                ruleVal = rv;
            else if (ruleLayer.Data.Length > 0)
                ruleVal = PlotPlanResolver.Number(Channel(ruleLayer.Data[0], FieldChannel.Y) ?? ChartValue.Null());

            if (ruleVal.HasValue)
            {
                var (minimum, maximum) = Domain(yScale);
                if (maximum > minimum)
                {
                    var ry = pad + (height - 2m * pad) - (ruleVal.Value - minimum) / (maximum - minimum) * (height - 2m * pad);
                    ry = Math.Clamp(ry, pad, height - pad);
                    var ruleColor = SafePaint(LayerStyle(ruleLayer, "color"), "#ef4444");
                    var ruleWidth = LayerStyle(ruleLayer, "stroke_width") ?? "1.5";
                    var ruleDash = DashAttribute(LayerStyle(ruleLayer, "lineStyle")) ?? " stroke-dasharray='4 2'";
                    builder.AppendLine($"<line class='plot-reference-line' x1='{N(pad)}' y1='{N(ry)}' x2='{N(width - pad)}' y2='{N(ry)}' stroke='{Esc(ruleColor)}' stroke-width='{Esc(ruleWidth)}'{ruleDash}/>");
                }
            }
        }
    }

    private static void RenderMicroProgress(StringBuilder builder, PlotPlan plan)
    {
        var width = plan.Bounds.Width;
        var height = plan.Bounds.Height;
        var scale = plan.Scales.FirstOrDefault(item => item.Channel == FieldChannel.Y);
        var value = plan.Layers.SelectMany(layer => layer.Data)
            .Select(datum => PlotPlanResolver.Number(Channel(datum, FieldChannel.Y) ?? ChartValue.Null()))
            .FirstOrDefault(item => item.HasValue) ?? 0m;
        var (minimum, maximum) = scale is null ? (0m, 1m) : Domain(scale);
        var ratio = Math.Clamp((value - minimum) / (maximum - minimum), 0m, 1m);
        var color = SafePaint(Style(plan, "COLOR"), "#3ba272");
        builder.AppendLine($"<rect x='1' y='3' width='{N(width - 2m)}' height='{N(Math.Max(1m, height - 6m))}' rx='{N(Math.Min(5m, height / 4m))}' fill='#e5e7eb'/>");
        builder.AppendLine($"<rect x='1' y='3' width='{N(Math.Max(0m, (width - 2m) * ratio))}' height='{N(Math.Max(1m, height - 6m))}' rx='{N(Math.Min(5m, height / 4m))}' fill='{Esc(color)}'/>");
    }

    private void RenderHorizontalArea(StringBuilder builder, ResolvedMarkLayer layer, ResolvedScale? verticalScale,
        Func<decimal, decimal> horizontal, Func<ResolvedDatum, int, decimal> vertical, string color, bool transposedAxes)
    {
        var ribbon = layer.AreaRibbon || layer.Data.Any(datum => Channel(datum, transposedAxes ? FieldChannel.XStart : FieldChannel.YStart) is not null);
        var upper = new List<(decimal X, decimal Y)>();
        var lower = new List<(decimal X, decimal Y)>();
        var descriptions = new List<string>();
        var opacity = Math.Clamp(decimal.TryParse(LayerStyle(layer, "opacity"), NumberStyles.Any, CultureInfo.InvariantCulture, out var value) ? value : 1m, 0m, 1m);
        void Flush()
        {
            if (upper.Count > 1)
            {
                var path = $"M {string.Join(" L ", upper.Select(point => $"{N(point.X)} {N(point.Y)}"))} " +
                    $"L {string.Join(" L ", lower.AsEnumerable().Reverse().Select(point => $"{N(point.X)} {N(point.Y)}"))} Z";
                if (layer.PathInterpolation is not null)
                {
                    var interpolation = ResolveInterpolation(LayerStyle(layer, "INTERPOLATION"), smoothFallback: false);
                    if (transposedAxes) interpolation = ReverseStepDirection(interpolation);
                    var lowerPath = PathData(lower.AsEnumerable().Reverse().ToArray(), ReverseStepDirection(interpolation));
                    path = PathData(upper, interpolation) + " L" + lowerPath[1..] + " Z";
                }
                builder.AppendLine($"<path class='{(layer.AreaConfidence ? "plot-confidence-band" : ribbon ? "plot-ribbon" : "plot-area")}' d='{path}' fill='{Esc(color)}' fill-opacity='.2' opacity='{N(opacity)}' stroke='{Esc(color)}' stroke-width='{LineWidth(layer, "1")}'><title>{Esc(string.Join("; ", descriptions))}</title></path>");
            }
            upper.Clear();
            lower.Clear();
            descriptions.Clear();
        }
        for (var index = 0; index < layer.Data.Length; index++)
        {
            var datum = layer.Data[index];
            var position = Channel(datum, transposedAxes ? FieldChannel.Y : FieldChannel.X);
            var start = ribbon ? PositionNumber(Channel(datum, transposedAxes ? FieldChannel.XStart : FieldChannel.YStart)) : 0m;
            var end = PositionNumber(Channel(datum, transposedAxes ? ribbon ? FieldChannel.XEnd : FieldChannel.X : ribbon ? FieldChannel.YEnd : FieldChannel.Y));
            if (datum.IsGap || !start.HasValue || !end.HasValue || position is null || position.Kind == ChartValueKind.Null ||
                verticalScale is not null && Continuous(verticalScale) && PositionNumber(position) is null)
            {
                Flush();
                continue;
            }
            var y = vertical(datum, index) + datum.DisplayOffsetY;
            upper.Add((horizontal(end.Value) + datum.DisplayOffsetX, y));
            lower.Add((horizontal(start.Value) + datum.DisplayOffsetX, y));
            descriptions.Add($"Row {datum.RowIndex + 1}: {(layer.AreaConfidence ? "confidence interval; " : "")}{PlotPlanResolver.CartesianAreaDescription(datum, ribbon, transposedAxes)}");
        }
        Flush();
    }

    private void RenderArea(StringBuilder builder, PlotPlan plan, ResolvedMarkLayer layer, int categoryCount,
        in CartesianPlotArea area, ResolvedScale? xScale, ResolvedScale? scale, string color)
    {
        if (scale is null || layer.Data.IsDefaultOrEmpty) return;
        if (!layer.Connections.IsDefault)
        {
            var baseline = MapY(0m, scale, area.Height);
            if (layer.ConnectionDecorations) BeginDecoratedConnections(builder, plan, layer);
            foreach (var connection in layer.Connections)
            {
                var source = layer.Data[connection.SourceIndex];
                var destination = layer.Data[connection.DestinationIndex];
                var sourceCoordinates = ResolvedMarkConnection.Coordinates(source, layer.AreaRibbon)!;
                var destinationCoordinates = ResolvedMarkConnection.Coordinates(destination, layer.AreaRibbon)!;
                var x0 = MapX(sourceCoordinates.X, xScale!, area) + source.DisplayOffsetX;
                var x1 = MapX(destinationCoordinates.X, xScale!, area) + destination.DisplayOffsetX;
                var y0 = MapY((layer.AreaRibbon ? sourceCoordinates.YEnd : sourceCoordinates.Y)!.Value, scale, area.Height) + source.DisplayOffsetY;
                var y1 = MapY((layer.AreaRibbon ? destinationCoordinates.YEnd : destinationCoordinates.Y)!.Value, scale, area.Height) + destination.DisplayOffsetY;
                var lower0 = (layer.AreaRibbon ? MapY(sourceCoordinates.YStart!.Value, scale, area.Height) : baseline) + source.DisplayOffsetY;
                var lower1 = (layer.AreaRibbon ? MapY(destinationCoordinates.YStart!.Value, scale, area.Height) : baseline) + destination.DisplayOffsetY;
                var paint = EncodingText(source, ConditionalEncodingChannel.Color) is { } candidate ? SafePaint(candidate, color) : color;
                var opacity = Math.Clamp(EncodingNumber(source, ConditionalEncodingChannel.Opacity) ?? 1m, 0m, 1m);
                if (layer.ConnectionDecorations)
                    RenderDecoratedConnectionPath(builder, plan, layer, connection, $"M {N(x0)} {N(y0)} L {N(x1)} {N(y1)} L {N(x1)} {N(lower1)} L {N(x0)} {N(lower0)} Z", paint, opacity);
                else
                    builder.AppendLine($"<path class='plot-conditional-area' data-source-index='{connection.SourceIndex}' data-destination-index='{connection.DestinationIndex}' d='M {N(x0)} {N(y0)} L {N(x1)} {N(y1)} L {N(x1)} {N(lower1)} L {N(x0)} {N(lower0)} Z' fill='{Esc(paint)}' opacity='{N(opacity)}' stroke='none'><title>{Esc(ConnectedMarkResolver.Describe(connection, plan, layer))}</title></path>");
            }
            if (layer.ConnectionDecorations) builder.AppendLine("</g>");
            return;
        }
        var isConfidence = layer.Data.Any(datum => Channel(datum, FieldChannel.ConfidenceLow) is not null || Channel(datum, FieldChannel.ConfidenceHigh) is not null);
        var ribbon = isConfidence || layer.Data.Any(datum => Channel(datum, FieldChannel.YStart) is not null || Channel(datum, FieldChannel.YEnd) is not null);
        if (ribbon)
        {
            var ribbonSegments = new List<(List<(decimal X, decimal Y)> Upper, List<(decimal X, decimal Y)> Lower)>
                { (new(), new()) };
            for (var index = 0; index < layer.Data.Length; index++)
            {
                var datum = layer.Data[index];
                var start = PositionNumber(Channel(datum, isConfidence ? FieldChannel.ConfidenceLow : FieldChannel.YStart));
                var end = PositionNumber(Channel(datum, isConfidence ? FieldChannel.ConfidenceHigh : FieldChannel.YEnd));
                if (datum.IsGap || !start.HasValue || !end.HasValue)
                {
                    if (ribbonSegments[^1].Upper.Count > 0) ribbonSegments.Add((new(), new()));
                    continue;
                }
                var x = (xScale is not null && Continuous(xScale) && PositionNumber(Channel(datum, FieldChannel.X)) is { } rx
                    ? MapX(rx, xScale, area)
                    : CategoryX(index, categoryCount, area, xScale)) + datum.DisplayOffsetX;
                ribbonSegments[^1].Upper.Add((x, MapY(end.Value, scale, area.Height) + datum.DisplayOffsetY));
                ribbonSegments[^1].Lower.Add((x, MapY(start.Value, scale, area.Height) + datum.DisplayOffsetY));
            }
            foreach (var segment in ribbonSegments.Where(segment => segment.Upper.Count > 1))
            {
                var path = $"M {string.Join(" L ", segment.Upper.Select(point => $"{N(point.X)} {N(point.Y)}"))} " +
                    $"L {string.Join(" L ", segment.Lower.AsEnumerable().Reverse().Select(point => $"{N(point.X)} {N(point.Y)}"))} Z";
                var ribbonClass = isConfidence ? "plot-confidence-band" : "plot-ribbon";
                builder.AppendLine($"<path class='{ribbonClass}' d='{path}' fill='{Esc(color)}' fill-opacity='.2' stroke='{Esc(color)}' stroke-width='1'/>");
            }
            return;
        }
        var segments = new List<List<((decimal X, decimal Y) Point, ResolvedDatum Datum)>> { new() };
        for (var index = 0; index < layer.Data.Length; index++)
        {
            var datum = layer.Data[index];
            var value = PlotPlanResolver.Number(Channel(datum, FieldChannel.Y) ?? ChartValue.Null());
            if (datum.IsGap || !value.HasValue)
            {
                if (segments[^1].Count > 0) segments.Add(new());
                continue;
            }
            var xPos = xScale is not null && Continuous(xScale) && PositionNumber(Channel(datum, FieldChannel.X)) is { } ax
                ? MapX(ax, xScale, area)
                : CategoryX(index, categoryCount, area, xScale);
            segments[^1].Add(((xPos + datum.DisplayOffsetX,
                MapY(value.Value, scale, area.Height) + datum.DisplayOffsetY), datum));
        }
        var baselineOpt = LayerStyle(layer, "areaBaseline") ?? LayerStyle(layer, "area_baseline");
        decimal baselineY = area.Bottom;
        if (baselineOpt is not null)
        {
            if (baselineOpt.Equals("ZERO", StringComparison.OrdinalIgnoreCase))
            {
                baselineY = Math.Clamp(MapY(0m, scale, area.Height), area.Top, area.Bottom);
            }
            else if (decimal.TryParse(baselineOpt, NumberStyles.Any, CultureInfo.InvariantCulture, out var bVal))
            {
                baselineY = Math.Clamp(MapY(bVal, scale, area.Height), area.Top, area.Bottom);
            }
        }
        var hoverFocus = LayerStyle(layer, "hoverFocus") ?? LayerStyle(layer, "hover_focus");
        var seriesAttr = (hoverFocus?.Equals("SERIES", StringComparison.OrdinalIgnoreCase) == true && (layer.SeriesKey ?? layer.Id) is { } sk) ? $" data-series='{Esc(sk)}'" : string.Empty;
        var areaInterpolation = ResolveInterpolation(LayerStyle(layer, "INTERPOLATION"), smoothFallback: false);
        var areaDash = LineStyleAttributes(LayerStyle(layer, "lineStyle"));
        var areaStroke = LineWidth(layer, "2");
        var hasSegmentStyles = layer.Data.Any(d => !string.IsNullOrEmpty(d.SegmentColor) || !string.IsNullOrEmpty(d.SegmentLineDash));
        foreach (var items in segments.Where(segment => segment.Count > 1))
        {
            if (hasSegmentStyles)
            {
                for (var i = 1; i < items.Count; i++)
                {
                    var p0 = items[i - 1];
                    var p1 = items[i];
                    var segCol = p1.Datum.SegmentColor ?? p0.Datum.SegmentColor ?? color;
                    var segDash = p1.Datum.SegmentLineDash ?? p0.Datum.SegmentLineDash;
                    var segDashAttr = !string.IsNullOrEmpty(segDash) ? LineStyleAttributes(segDash) : areaDash;
                    var segPaint = SafePaint(segCol, color);
                    var segOpacity = EncodingNumber(p1.Datum, ConditionalEncodingChannel.Opacity)
                        ?? EncodingNumber(p0.Datum, ConditionalEncodingChannel.Opacity)
                        ?? 1m;
                    var fillOpacity = N(Math.Clamp(segOpacity * .2m, 0m, 1m));
                    var segPath = PathData([p0.Point, p1.Point], areaInterpolation);
                    builder.AppendLine($"<path class='plot-area'{seriesAttr} d='{segPath} L {N(p1.Point.X)} {N(baselineY)} L {N(p0.Point.X)} {N(baselineY)} Z' fill='{Esc(segPaint)}' fill-opacity='{fillOpacity}'/>");
                    builder.AppendLine($"<path class='plot-line'{seriesAttr} d='{segPath}' fill='none' stroke='{Esc(segPaint)}' stroke-width='{areaStroke}'{segDashAttr}/>");
                }
            }
            else
            {
                var points = items.Select(item => item.Point).ToList();
                var path = PathData(points, areaInterpolation);
                builder.AppendLine($"<path class='plot-area'{seriesAttr} d='{path} L {N(points[^1].X)} {N(baselineY)} L {N(points[0].X)} {N(baselineY)} Z' fill='{Esc(color)}' fill-opacity='.2'/>");
                builder.AppendLine($"<path class='plot-line'{seriesAttr} d='{path}' fill='none' stroke='{Esc(color)}' stroke-width='{areaStroke}'{areaDash}/>");
            }
        }
    }

    /// <summary>
    /// Publishes the layer's resolved value extent onto the mark itself. A browser needs to know
    /// which dimension of a rectangle carries its value to draw a proportional selection over it;
    /// reading that off the mark keeps it from inferring geometry out of a chart's type name.
    /// </summary>
    private static string ExtentAttributes(ResolvedMarkLayer layer) => layer.ExtentAxis switch
    {
        MarkExtentAxis.Y => " data-extent-axis='y' data-extent-anchor='" + Anchor(layer.ExtentAnchor) + "'",
        MarkExtentAxis.X => " data-extent-axis='x' data-extent-anchor='" + Anchor(layer.ExtentAnchor) + "'",
        _ => string.Empty
    };

    private static string Anchor(MarkExtentAnchor anchor) => anchor == MarkExtentAnchor.End ? "end" : "start";

    private void RenderRects(StringBuilder builder, StringBuilder labelBuilder, PlotPlan plan, ResolvedMarkLayer layer, IReadOnlyList<ResolvedMarkLayer> layers, bool stacked,
        int categoryCount, in CartesianPlotArea area, ResolvedScale? xScale, ResolvedScale? scale, string color, bool showLabels, bool transposedAspect)
    {
        if (scale is null) return;
        // A non-stacked layer whose author supplied X_START/X_END owns its horizontal extent outright and
        // needs no category band. A stacked layer's endpoints are resolver-computed, so it keeps the band.
        var rangedX = !stacked && xScale is not null && Continuous(xScale) &&
            layer.Data.Any(datum => Channel(datum, FieldChannel.XStart) is not null && Channel(datum, FieldChannel.XEnd) is not null);
        var continuousX = !stacked && !rangedX && categoryCount == 0 && xScale is not null && Continuous(xScale);
        if (categoryCount == 0 && !rangedX && !continuousX) return;
        var layerIndex = Enumerable.Range(0, layers.Count).First(index => ReferenceEquals(layers[index], layer));
        var hasOffsetDodging = !stacked && layers.Any(l => HasOffsetChannel(l));
        var layerHasXOffset = !stacked && HasOffsetChannel(layer, FieldChannel.XOffset);
        var layerCount = Math.Max(1, hasOffsetDodging ? 1 : layers.Count);
        var (slot, outerOffset) = CategoryLayout(categoryCount, area.Width, xScale);
        if (continuousX)
        {
            var plotArea = area;
            var mappedXs = layer.Data
                .Where(d => !d.IsGap)
                .Select(d => PositionNumber(Channel(d, FieldChannel.X)))
                .Where(v => v.HasValue)
                .Select(v => MapX(v!.Value, xScale!, plotArea))
                .Distinct()
                .OrderBy(v => v)
                .ToList();
            var minGap = mappedXs.Count >= 2
                ? Enumerable.Range(1, mappedXs.Count - 1).Select(i => mappedXs[i] - mappedXs[i - 1]).Where(g => g > 0m).DefaultIfEmpty(area.Width).Min()
                : area.Width / Math.Max(1, layer.Data.Length);
            slot = Math.Clamp(minGap, 4m, area.Width / Math.Max(1, mappedXs.Count));
        }
        var groupWidth = slot * layer.BandSize;
        var countForWidth = layerHasXOffset ? OffsetCategoryCount(plan, FieldChannel.XOffset) : layerCount;
        var seriesGap = !stacked && countForWidth > 1 ? UnitStyle(plan, "SERIES_GAP") : null;
        var gapWidth = seriesGap.HasValue
            ? groupWidth * seriesGap.Value / (countForWidth + seriesGap.Value * (countForWidth - 1))
            : 0m;
        var barWidth = stacked ? groupWidth : seriesGap.HasValue
            ? (groupWidth - gapWidth * (countForWidth - 1)) / countForWidth
            : groupWidth / countForWidth;
        // Loop-invariant: style lookups are linear scans over the token array and the extent
        // attributes depend only on the layer, so both resolve once per layer, not once per mark.
        var dataFormat = DataFormat(plan);
        var extentAttributes = ExtentAttributes(layer);
        var labelPosition = showLabels ? Style(plan, "DATA_LABELS:POSITION") ?? "OUTSIDE" : "OUTSIDE";
        var labelColorToken = showLabels ? Style(plan, "DATA_LABELS:COLOR") : null;
        var colorScale = ColorScale(plan);
        var errorBarStyle = LayerStyle(layer, "errorBarStyle") ?? LayerStyle(layer, "ERROR_BAR_STYLE") ?? LayerStyle(layer, "error_bar_style") ?? "CAPS";
        var hasCaps = !errorBarStyle.Equals("NO_CAPS", StringComparison.OrdinalIgnoreCase);
        for (var index = 0; index < layer.Data.Length; index++)
        {
            var datum = layer.Data[index];
            if (datum.IsGap) continue;
            var value = PlotPlanResolver.Number(Channel(datum, FieldChannel.Y) ?? Channel(datum, FieldChannel.Y2) ?? ChartValue.Null());
            var rangeStart = stacked ? null : PositionNumber(Channel(datum, FieldChannel.YStart));
            var rangeEnd = stacked ? null : PositionNumber(Channel(datum, FieldChannel.YEnd));
            var rangedY = rangeStart.HasValue && rangeEnd.HasValue;
            if (!rangedY && !value.HasValue) continue;
            var start = rangedY
                ? rangeStart!.Value
                : stacked
                    ? PlotPlanResolver.Number(Channel(datum, FieldChannel.YStart) ?? ChartValue.From(0m)) ?? 0m
                    : 0m;
            var end = rangedY
                ? rangeEnd!.Value
                : stacked
                    ? PlotPlanResolver.Number(Channel(datum, FieldChannel.YEnd) ?? ChartValue.From(start + value!.Value)) ?? start + value!.Value
                    : start + value!.Value;
            var startY = MapY(start, scale, area.Height) + datum.DisplayOffsetY;
            var endY = MapY(end, scale, area.Height) + datum.DisplayOffsetY;
            decimal x;
            if (continuousX)
            {
                if (PositionNumber(Channel(datum, FieldChannel.X)) is not { } continuousVal) continue;
                var centerX = MapX(continuousVal, xScale!, area);
                x = layerHasXOffset
                    ? centerX - barWidth / 2m + datum.DisplayOffsetX
                    : centerX - groupWidth / 2m + (hasOffsetDodging ? 0m : layerIndex * (barWidth + gapWidth)) + datum.DisplayOffsetX;
            }
            else
            {
                var categoryIndex = CategoryIndexForDatum(datum, xScale, index);
                x = layerHasXOffset
                    ? area.Left + outerOffset + slot * (categoryIndex + .5m) - barWidth / 2m + datum.DisplayOffsetX
                    : area.Left + outerOffset + slot * categoryIndex + (slot - groupWidth) / 2m +
                      (stacked || hasOffsetDodging ? 0m : layerIndex * (barWidth + gapWidth)) + datum.DisplayOffsetX;
            }
            var width = Math.Max(1m, barWidth - (seriesGap.HasValue ? 0m : 1m));
            if (rangedX)
            {
                var spanStart = PositionNumber(Channel(datum, FieldChannel.XStart));
                var spanEnd = PositionNumber(Channel(datum, FieldChannel.XEnd));
                if (!spanStart.HasValue || !spanEnd.HasValue) continue;
                var first = MapX(spanStart.Value, xScale!, area) + datum.DisplayOffsetX;
                var second = MapX(spanEnd.Value, xScale!, area) + datum.DisplayOffsetX;
                x = Math.Min(first, second);
                width = transposedAspect ? Math.Abs(second - first) : Math.Max(1m, Math.Abs(second - first));
            }
            var datumColor = ResolveDatumColor(colorScale, datum, color);
            var barMinHeightOpt = Style(plan, "BAR_MIN_HEIGHT") ?? LayerStyle(layer, "bar_min_height") ?? LayerStyle(layer, "barMinHeight");
            var barMinHeight = 1m;
            if (barMinHeightOpt is not null && decimal.TryParse(barMinHeightOpt, NumberStyles.Any, CultureInfo.InvariantCulture, out var bmh) && bmh > 1m)
            {
                barMinHeight = bmh;
            }
            var rawHeight = Math.Abs(endY - startY);
            var barHeight = transposedAspect ? rawHeight : Math.Max(barMinHeight, rawHeight);
            var top = rangedY ? Math.Min(startY, endY) : (endY <= startY ? (startY - barHeight) : startY);
            var errorLow = PlotPlanResolver.Number(Channel(datum, FieldChannel.ErrorLow) ?? ChartValue.Null());
            var errorHigh = PlotPlanResolver.Number(Channel(datum, FieldChannel.ErrorHigh) ?? ChartValue.Null());
            if (errorLow.HasValue && errorHigh.HasValue)
            {
                var lowY = MapY(errorLow.Value, scale, area.Height) + datum.DisplayOffsetY;
                var highY = MapY(errorHigh.Value, scale, area.Height) + datum.DisplayOffsetY;
                var centerX = x + width / 2m;
                const decimal capWidth = 4m;
                builder.AppendLine($"<g class='plot-error-bar' data-row-index='{datum.RowIndex}'>");
                builder.AppendLine($"<line class='plot-error-bar-stem' x1='{N(centerX)}' y1='{N(lowY)}' x2='{N(centerX)}' y2='{N(highY)}' stroke='{Esc(datumColor)}' stroke-width='1.5'/>");
                if (hasCaps)
                {
                    builder.AppendLine($"<line class='plot-error-bar-cap' x1='{N(centerX - capWidth)}' y1='{N(lowY)}' x2='{N(centerX + capWidth)}' y2='{N(lowY)}' stroke='{Esc(datumColor)}' stroke-width='1.5'/>");
                    builder.AppendLine($"<line class='plot-error-bar-cap' x1='{N(centerX - capWidth)}' y1='{N(highY)}' x2='{N(centerX + capWidth)}' y2='{N(highY)}' stroke='{Esc(datumColor)}' stroke-width='1.5'/>");
                }
                builder.AppendLine("</g>");
            }
            var rangedClass = rangedY || rangedX ? " class='plot-range-rect'" : string.Empty;
            var rxAttr = rangedY || rangedX ? string.Empty : " rx='1'";
            var title = transposedAspect ? PlotPlanResolver.CartesianRangeDescription(datum, transposed: true) ?? "" : rangedY
                ? $"{FormatDataLabel(start, dataFormat)} to {FormatDataLabel(end, dataFormat)}"
                : FormatDataLabel(value ?? (end - start), dataFormat);
            var hoverFocus = LayerStyle(layer, "hoverFocus") ?? LayerStyle(layer, "hover_focus") ?? Style(plan, "HOVER_FOCUS");
            var seriesAttr = (hoverFocus?.Equals("SERIES", StringComparison.OrdinalIgnoreCase) == true && (layer.SeriesKey ?? layer.Id) is { } sk) ? $" data-series='{Esc(sk)}'" : string.Empty;
            var rectOpacity = DatumOpacity(plan.Scales.FirstOrDefault(s => s.Channel == FieldChannel.Opacity), datum, decimal.TryParse(LayerStyle(layer, "opacity"), NumberStyles.Any, CultureInfo.InvariantCulture, out var ro) ? ro : 1m);
            var opacityAttr = OpacityAttribute(rectOpacity);
            builder.AppendLine($"<rect{rangedClass} x='{N(x)}' y='{N(top)}' width='{N(width)}' height='{N(barHeight)}'{rxAttr} fill='{Esc(datumColor)}'{opacityAttr}{extentAttributes} data-row-index='{datum.RowIndex}'{seriesAttr}><title>{Esc(title)}</title></rect>");
            if (showLabels)
            {
                var label = transposedAspect ? title : FormatDataLabel(value ?? (end - start), dataFormat);
                var labelFontSize = FontSize(Style(plan, "DATA_LABELS:FONT_SIZE"));
                var position = labelPosition.ToUpperInvariant();
                var labelX = x + width / 2m;
                var labelY = Math.Max(labelFontSize, top - 4m);
                var anchor = "middle";
                var labelColor = SafePaint(labelColorToken, _theme.TextSecondary);
                if (position.Contains("OUTSIDE", StringComparison.OrdinalIgnoreCase))
                {
                    labelY = end >= start ? Math.Max(labelFontSize, top - 4m) : top + barHeight + 12m;
                }
                else if (position.Contains("TOP", StringComparison.OrdinalIgnoreCase))
                {
                    labelY = top + Math.Max(13m, Math.Round(labelFontSize * 0.9m) + 4m);
                    labelColor = SafePaint(labelColorToken, "white");
                }
                else if (position.Contains("LEFT", StringComparison.OrdinalIgnoreCase))
                {
                    labelX = x - 3m;
                    labelY = top + barHeight / 2m + 3m;
                    anchor = "end";
                }
                else if (position.Contains("RIGHT", StringComparison.OrdinalIgnoreCase))
                {
                    labelX = x + width + 3m;
                    labelY = top + barHeight / 2m + 3m;
                    anchor = "start";
                }
                // Paint bar labels outside the plot clip group so OUTSIDE labels on tallest bars are not clipped.
                RenderDataLabelBackground(labelBuilder, plan, datum.RowIndex, labelX, labelY, anchor, labelFontSize, label);
                labelBuilder.AppendLine($"<text x='{N(labelX)}' y='{N(labelY)}' text-anchor='{anchor}' font-size='{N(labelFontSize)}' fill='{Esc(labelColor)}' font-weight='{Esc(Style(plan, "DATA_LABELS:FONT_WEIGHT") ?? "normal")}'>{Esc(label)}</text>");
            }
        }
    }

    private void RenderTicks(StringBuilder builder, PlotPlan plan, ResolvedMarkLayer layer, int categoryCount,
        in CartesianPlotArea area, ResolvedScale? xScale, ResolvedScale? yScale, string color)
    {
        var continuousX = categoryCount == 0 && xScale is not null && Continuous(xScale);
        if ((categoryCount == 0 && !continuousX) || yScale is null) return;
        var effectiveCount = Math.Max(1, categoryCount > 0 ? categoryCount : layer.Data.Length);
        var (slot, _) = CategoryLayout(effectiveCount, area.Width, xScale);
        var length = slot * layer.BandSize;
        var strokeWidth = Math.Clamp(layer.TickThickness * 8m, 1m, 8m);
        var colorScale = ColorScale(plan);
        for (var index = 0; index < layer.Data.Length; index++)
        {
            var datum = layer.Data[index];
            var value = PlotPlanResolver.Number(Channel(datum, FieldChannel.Y) ?? ChartValue.Null());
            if (datum.IsGap || !value.HasValue) continue;
            decimal x;
            if (continuousX)
            {
                var xVal = PositionNumber(Channel(datum, FieldChannel.X));
                if (!xVal.HasValue) continue;
                x = MapX(xVal.Value, xScale!, area) + datum.DisplayOffsetX;
            }
            else
            {
                x = CategoryX(index, categoryCount, area, xScale) + datum.DisplayOffsetX;
            }
            var y = MapY(value.Value, yScale, area.Height) + datum.DisplayOffsetY;
            var vertical = layer.TickOrientation == TickOrientation.Vertical;
            var x1 = vertical ? x : x - length / 2m;
            var x2 = vertical ? x : x + length / 2m;
            var y1 = vertical ? y - Math.Min(length, area.Height / effectiveCount) / 2m : y;
            var y2 = vertical ? y + Math.Min(length, area.Height / effectiveCount) / 2m : y;
            var datumColor = ResolveDatumColor(colorScale, datum, color);
            builder.AppendLine($"<line class='plot-tick' x1='{N(x1)}' y1='{N(y1)}' x2='{N(x2)}' y2='{N(y2)}' stroke='{Esc(datumColor)}' stroke-width='{N(strokeWidth)}' data-row-index='{datum.RowIndex}'><title>{Esc(PlotPlanResolver.Display(Channel(datum, FieldChannel.Tooltip) ?? ChartValue.From(value.Value)))}</title></line>");
        }
    }

    private void RenderTransposedConnections(StringBuilder builder, PlotPlan plan, ResolvedMarkLayer layer,
        in CartesianPlotArea area, ResolvedScale horizontalScale, ResolvedScale verticalScale, string color, bool showLabels,
        ICollection<SmartLabel> labels, ICollection<SeriesLabelPlacement> seriesLabels)
    {
        var frame = area;
        decimal Horizontal(decimal value) => MapX(value, horizontalScale, frame);
        decimal Vertical(decimal value) => MapY(value, verticalScale, frame.Height);
        var semanticPlan = plan with { Coordinate = plan.Coordinate! with { Kind = CoordinateKind.TransposedCartesian } };
        if (layer.ConnectionDecorations) BeginDecoratedConnections(builder, semanticPlan, layer);
        foreach (var connection in layer.Connections)
        {
            var source = ResolvedMarkConnection.Coordinates(layer.Data[connection.SourceIndex], layer.AreaRibbon)!;
            var destination = ResolvedMarkConnection.Coordinates(layer.Data[connection.DestinationIndex], layer.AreaRibbon)!;
            var x0 = Horizontal((layer.AreaRibbon ? source.YEnd : source.Y)!.Value);
            var x1 = Horizontal((layer.AreaRibbon ? destination.YEnd : destination.Y)!.Value);
            var y0 = Vertical(source.X);
            var y1 = Vertical(destination.X);
            var path = $"M {N(x0)} {N(y0)} L {N(x1)} {N(y1)}";
            if (layer.Mark == MarkKind.Area)
                path += $" L {N(Horizontal(layer.AreaRibbon ? destination.YStart!.Value : 0m))} {N(y1)} L {N(Horizontal(layer.AreaRibbon ? source.YStart!.Value : 0m))} {N(y0)} Z";
            var paint = connection.Encodings.FirstOrDefault(encoding => encoding.Channel == ConditionalEncodingChannel.Color)?.Value.Text;
            paint = SafePaint(paint, color);
            var opacity = connection.Encodings.FirstOrDefault(encoding => encoding.Channel == ConditionalEncodingChannel.Opacity)?.Value;
            var alpha = Math.Clamp(opacity is null ? 1m : PlotPlanResolver.Number(opacity) ?? 1m, 0m, 1m);
            var areaMark = layer.Mark == MarkKind.Area;
            var lineAttributes = areaMark ? "" : $" stroke-width='{LineWidth(layer, "2")}'" + LineStyleAttributes(LayerStyle(layer, "lineStyle"));
            if (layer.ConnectionDecorations)
                RenderDecoratedConnectionPath(builder, semanticPlan, layer, connection, path, paint, alpha);
            else
                builder.AppendLine($"<path class='{(areaMark ? "plot-conditional-area" : "plot-conditional-connection")}' data-source-index='{connection.SourceIndex}' data-destination-index='{connection.DestinationIndex}' d='{path}' fill='{(areaMark ? Esc(paint) : "none")}' stroke='{(areaMark ? "none" : Esc(paint))}'{lineAttributes} opacity='{N(alpha)}'><title>{Esc(ConnectedMarkResolver.Describe(connection, semanticPlan, layer))}</title></path>");
        }
        if (layer.ConnectionDecorations) builder.AppendLine("</g>");
        if (layer.ConnectionDecorations)
        {
            RenderConnectionDecorations(builder, plan, layer, frame, horizontalScale, verticalScale, color, showLabels, labels, seriesLabels, true);
            return;
        }
        if (layer.Mark != MarkKind.Line) return;
        var eligible = layer.Data.Where(datum => ResolvedMarkConnection.HasCompleteCoordinates(datum, false)).ToArray();
        var seriesEnabled = IsEnabled(plan.Style, "SERIES_LABELS");
        var position = (Style(plan, "SERIES_LABELS:POSITION") ?? "END").Trim().ToUpperInvariant();
        var target = position == "START" ? eligible.FirstOrDefault() : eligible.LastOrDefault();
        var size = Style(plan, "SYMBOL_SIZE") ?? LayerStyle(layer, "SYMBOL_SIZE");
        var radius = decimal.TryParse(size, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsedSize) && parsedSize > 0m ? parsedSize : 3m;
        foreach (var datum in eligible)
        {
            var coordinates = ResolvedMarkConnection.Coordinates(datum, false)!;
            var x = Horizontal(coordinates.Y!.Value);
            var y = Vertical(coordinates.X);
            var label = ConnectedMarkResolver.ZeroDetail(datum) ?? FormatDataLabel(coordinates.Y.Value, DataFormat(plan));
            var paint = SafePaint(EncodingText(datum, ConditionalEncodingChannel.Color), color);
            var opacity = Math.Clamp(EncodingNumber(datum, ConditionalEncodingChannel.Opacity) ?? 1m, 0m, 1m);
            if (IsEnabledByDefault(plan.Style, "SYMBOLS"))
                RenderPointSymbol(builder, PointShape(plan, layer, datum), x, y, radius, paint, "plot-line-symbol", datum.RowIndex, label,
                    PointStrokeAttributes(layer) + $" opacity='{N(opacity)}'");
            if (showLabels && (!seriesEnabled || datum != target))
                labels.Add(new SmartLabel(datum.RowIndex, x, y, label, SafePaint(Style(plan, "DATA_LABELS:COLOR"), "#444"), 120 + layer.ZIndex, FontSize(Style(plan, "DATA_LABELS:FONT_SIZE"))));
        }
        if (seriesEnabled && target is not null)
        {
            var series = plan.Series.FirstOrDefault(item => item.Key == (layer.SeriesKey ?? layer.Id));
            var coordinates = ResolvedMarkConnection.Coordinates(target, false)!;
            seriesLabels.Add(new SeriesLabelPlacement(series?.Key ?? layer.SeriesKey ?? layer.Id, series?.Label ?? layer.SeriesKey ?? layer.Id,
                Horizontal(coordinates.Y!.Value), Vertical(coordinates.X), position == "START" ? "START" : "END", SafePaint(series?.Color, color), series?.Order ?? layer.ZIndex));
        }
    }

    private void RenderInterpolatedConnections(StringBuilder builder, PlotPlan plan, ResolvedMarkLayer layer,
        in CartesianPlotArea area, ResolvedScale horizontalScale, ResolvedScale verticalScale, string color, bool transposed)
    {
        var frame = area;
        string Point(ResolvedConnectionPoint point) => $"{N(MapX(transposed ? point.Y : point.X, horizontalScale, frame))} {N(MapY(transposed ? point.X : point.Y, verticalScale, frame.Height))}";
        string Boundary(ImmutableArray<ResolvedConnectionPoint> points, bool cubic, bool reverse, string start)
        {
            var values = reverse ? points.Reverse().ToArray() : points.ToArray();
            return start + " " + Point(values[0]) + (cubic ? $" C {Point(values[1])} {Point(values[2])} {Point(values[3])}"
                : string.Concat(values.Skip(1).Select(point => " L " + Point(point))));
        }
        BeginDecoratedConnections(builder, plan, layer);
        foreach (var connection in layer.Connections)
        {
            var geometry = connection.Geometry!;
            var path = Boundary(geometry.Upper, geometry.Cubic, false, "M");
            if (!geometry.Lower.IsDefault) path += " " + Boundary(geometry.Lower, geometry.Cubic, true, "L") + " Z";
            var paint = SafePaint(connection.Encodings.FirstOrDefault(value => value.Channel == ConditionalEncodingChannel.Color)?.Value.Text, color);
            var opacity = Math.Clamp(PlotPlanResolver.Number(connection.Encodings.FirstOrDefault(value => value.Channel == ConditionalEncodingChannel.Opacity)?.Value ?? ChartValue.Null()) ?? 1m, 0m, 1m);
            RenderDecoratedConnectionPath(builder, plan, layer, connection, path, paint, opacity);
        }
        builder.AppendLine("</g>");
    }

    private static void BeginDecoratedConnections(StringBuilder builder, PlotPlan plan, ResolvedMarkLayer layer)
    {
        var series = plan.Series.FirstOrDefault(item => item.Key == layer.SeriesKey)?.Label;
        var owner = $"Layer {layer.Id}{(series is null ? "" : ", series " + series)}";
        if (plan.Title is { } title) owner += (layer.Connections.Any(connection => connection.FacetId is not null) ? ", facet " : ", ") + title;
        if (plan.Coordinate?.Kind == CoordinateKind.TransposedCartesian) owner += "; X vertical, Y horizontal";
        var line = "";
        if (layer.ConnectionInterpolation is { } interpolation)
        {
            owner += "; interpolation " + ResolvedConnectionGeometry.Name(interpolation);
            if (layer.Mark == MarkKind.Line)
                line = $" stroke-width='{LineWidth(layer, "2")}'" + LineStyleAttributes(LayerStyle(layer, "lineStyle"));
        }
        if (layer.Position is { Kind: PositionAdjustmentKind.Nudge, Unit: PositionAdjustmentUnit.Em } nudge)
            owner += $"; nudged {N(nudge.X)}em X, {N(nudge.Y)}em Y";
        else if (layer.Position is { Kind: PositionAdjustmentKind.Nudge, Unit: PositionAdjustmentUnit.Band } band)
            owner += $"; nudged {N(band.X)} plot width X, {N(band.Y)} plot height Y";
        builder.AppendLine($"<g class='plot-connected-layer' role='group' aria-label='{Esc(owner)}'{line}>");
    }

    private void RenderDecoratedConnectionPath(StringBuilder builder, PlotPlan plan, ResolvedMarkLayer layer,
        ResolvedMarkConnection connection, string geometry, string paint, decimal opacity)
    {
        var area = layer.Mark == MarkKind.Area;
        var alpha = opacity == 1m ? "" : $" opacity='{N(opacity)}'";
        var line = area || layer.ConnectionInterpolation is not null ? "" : $" stroke-width='{LineWidth(layer, "2")}'" + LineStyleAttributes(LayerStyle(layer, "lineStyle"));
        builder.AppendLine($"<path class='{(area ? "plot-conditional-area" : "plot-conditional-connection")}' d='{geometry}' fill='{(area ? Esc(paint) : "none")}' stroke='{(area ? "none" : Esc(paint))}'{line}{alpha}><title>{Esc(ConnectedMarkResolver.Describe(connection, plan, layer, includeOwner: false, includeInterpolation: layer.ConnectionInterpolation is null))}</title></path>");
    }

    private void RenderConnectionDecorations(StringBuilder builder, PlotPlan plan, ResolvedMarkLayer layer,
        in CartesianPlotArea area, ResolvedScale horizontalScale, ResolvedScale verticalScale, string color, bool showLabels,
        ICollection<SmartLabel> labels, ICollection<SeriesLabelPlacement> seriesLabels, bool transposed)
    {
        var frame = area;
        decimal Horizontal(ResolvedConnectionDecoration decoration) => MapX(transposed ? decoration.Y : decoration.X, horizontalScale, frame);
        decimal Vertical(ResolvedConnectionDecoration decoration) => MapY(transposed ? decoration.X : decoration.Y, verticalScale, frame.Height);
        var eligible = layer.ConnectionDecorations ? layer.Data.Where(datum => datum.ConnectionDecoration is not null).ToArray()
            : layer.Data.Select(datum => datum with { ConnectionDecoration = ResolvedConnectionDecoration.FromRaw(datum, layer, plan.Style) }).Where(datum => datum.ConnectionDecoration is not null).ToArray();
        var seriesEnabled = layer.Mark == MarkKind.Line && IsEnabled(plan.Style, "SERIES_LABELS");
        var position = (Style(plan, "SERIES_LABELS:POSITION") ?? "END").Trim().ToUpperInvariant();
        var target = position == "START" ? eligible.FirstOrDefault() : eligible.LastOrDefault();
        foreach (var datum in eligible)
        {
            var decoration = datum.ConnectionDecoration!;
            var x = Horizontal(decoration) + datum.DisplayOffsetX;
            var y = Vertical(decoration) + datum.DisplayOffsetY;
            var paint = SafePaint(EncodingText(datum, ConditionalEncodingChannel.Color), color);
            var opacity = Math.Clamp(EncodingNumber(datum, ConditionalEncodingChannel.Opacity) ?? 1m, 0m, 1m);
            if (IsEnabledByDefault(plan.Style, "SYMBOLS"))
                RenderPointSymbol(builder, decoration.Shape == "CIRCLE" ? null : decoration.Shape, x, y, decoration.Radius, paint, layer.ConnectionDecorations ? "plot-connection-symbol" : "plot-line-symbol", datum.RowIndex,
                    ConnectedMarkResolver.DatumDescription(datum, layer) + $"; size {N(decoration.Radius)}px; shape {decoration.Shape}" +
                    (decoration.Text is not { } value ? "" : string.IsNullOrWhiteSpace(PlotPlanResolver.Display(value)) ? "; no text" : "; text " + PlotPlanResolver.Display(value)),
                    PointStrokeAttributes(layer) + (opacity == 1m ? "" : $" opacity='{N(opacity)}'"));
            var caption = decoration.Text is { } text ? PlotPlanResolver.Display(text)
                : showLabels && (!seriesEnabled || datum != target) ? ConnectedMarkResolver.ZeroDetail(datum) ?? FormatDataLabel(decoration.Y, DataFormat(plan)) : null;
            if (!string.IsNullOrWhiteSpace(caption))
                labels.Add(new SmartLabel(datum.RowIndex, x, y, caption, SafePaint(Style(plan, "DATA_LABELS:COLOR"), paint),
                    120 + layer.ZIndex, FontSize(Style(plan, "DATA_LABELS:FONT_SIZE")), opacity));
        }
        if (seriesEnabled && target?.ConnectionDecoration is { } anchor)
        {
            var series = plan.Series.FirstOrDefault(item => item.Key == (layer.SeriesKey ?? layer.Id));
            seriesLabels.Add(new SeriesLabelPlacement(series?.Key ?? layer.SeriesKey ?? layer.Id, series?.Label ?? layer.SeriesKey ?? layer.Id,
                Horizontal(anchor) + target.DisplayOffsetX, Vertical(anchor) + target.DisplayOffsetY, position == "START" ? "START" : "END", SafePaint(series?.Color, color), series?.Order ?? layer.ZIndex));
        }
    }

    private void RenderConnectedLine(StringBuilder builder, PlotPlan plan, ResolvedMarkLayer layer,
        in CartesianPlotArea area, ResolvedScale xScale, ResolvedScale yScale, string color)
    {
        var points = layer.Data.Select(datum => ResolvedMarkConnection.Coordinates(datum, false)).ToArray();
        if (layer.ConnectionDecorations) BeginDecoratedConnections(builder, plan, layer);
        foreach (var connection in layer.Connections)
        {
            var sourceDatum = layer.Data[connection.SourceIndex];
            var destinationDatum = layer.Data[connection.DestinationIndex];
            var source = points[connection.SourceIndex]!;
            var destination = points[connection.DestinationIndex]!;
            var x0 = MapX(source.X, xScale, area) + sourceDatum.DisplayOffsetX;
            var y0 = MapY(source.Y!.Value, yScale, area.Height) + sourceDatum.DisplayOffsetY;
            var x1 = MapX(destination.X, xScale, area) + destinationDatum.DisplayOffsetX;
            var y1 = MapY(destination.Y!.Value, yScale, area.Height) + destinationDatum.DisplayOffsetY;
            var stroke = connection.Encodings.FirstOrDefault(encoding => encoding.Channel == ConditionalEncodingChannel.Color)?.Value;
            var opacity = connection.Encodings.FirstOrDefault(encoding => encoding.Channel == ConditionalEncodingChannel.Opacity)?.Value;
            var paint = stroke is null ? color : SafePaint(PlotPlanResolver.Display(stroke), color);
            var alpha = Math.Clamp(opacity is null ? 1m : PlotPlanResolver.Number(opacity) ?? 1m, 0m, 1m);
            if (layer.ConnectionDecorations)
                RenderDecoratedConnectionPath(builder, plan, layer, connection, $"M {N(x0)} {N(y0)} L {N(x1)} {N(y1)}", paint, alpha);
            else
                builder.AppendLine($"<path class='plot-conditional-connection' data-source-index='{connection.SourceIndex}' data-destination-index='{connection.DestinationIndex}' d='M {N(x0)} {N(y0)} L {N(x1)} {N(y1)}' fill='none' stroke='{Esc(paint)}' stroke-width='{LineWidth(layer, "2")}' opacity='{N(alpha)}'><title>{Esc(ConnectedMarkResolver.Describe(connection, plan, layer))}</title></path>");
        }
        if (layer.ConnectionDecorations) builder.AppendLine("</g>");
    }

    private void RenderLine(StringBuilder builder, PlotPlan plan, ResolvedMarkLayer layer, int categoryCount,
        in CartesianPlotArea area, ResolvedScale? xScale, ResolvedScale? scale, string color, bool showLabels,
        ICollection<OverlayLabel> overlayLabels, ICollection<SmartLabel> smartLabels,
        ICollection<SeriesLabelPlacement> seriesLabelPlacements, bool transposedAspect)
    {
        if (scale is null || layer.Data.IsDefaultOrEmpty) return;
        if (!layer.Connections.IsDefault)
        {
            RenderConnectedLine(builder, plan, layer, area, xScale!, scale, color);
            if (layer.ConnectionDecorations)
            {
                RenderConnectionDecorations(builder, plan, layer, area, xScale!, scale, color, showLabels, smartLabels, seriesLabelPlacements, false);
                return;
            }
        }
        var lineStyle = LayerStyle(layer, "lineStyle");
        var dashAttributes = LineStyleAttributes(lineStyle);
        var isOverlay = LayerStyle(layer, "overlayType") is not null;
        var smooth = isOverlay
            ? LineInterpolation.Linear
            : ResolveInterpolation(
                LayerStyle(layer, "INTERPOLATION") ?? Style(plan, "INTERPOLATION"),
                IsEnabled(plan.Style, "SMOOTH"));
        if (layer.PathInterpolation is not null && transposedAspect)
            smooth = smooth switch
            {
                LineInterpolation.StepBefore => LineInterpolation.StepAfter,
                LineInterpolation.StepAfter => LineInterpolation.StepBefore,
                _ => smooth
            };
        var strokeWidth = isOverlay ? "3" : LineWidth(layer, "2");
        var overlayType = LayerStyle(layer, "overlayType");
        var lineClass = overlayType == "Forecast" ? " class='plot-forecast-line'" : string.Empty;
        (decimal X, decimal Y)? firstPoint = null;
        (decimal X, decimal Y)? lastPoint = null;

        var nullPolicy = plan.Nulls?.Default ?? NullValuePolicy.Gap;
        var layerNullOpt = LayerStyle(layer, "nullHandling");
        if (!string.IsNullOrEmpty(layerNullOpt))
        {
            nullPolicy = layerNullOpt.ToUpperInvariant() switch
            {
                "CONNECT" => NullValuePolicy.Skip,
                "ZERO" => NullValuePolicy.Zero,
                _ => NullValuePolicy.Gap
            };
        }

        var firstRenderableIndex = -1;
        var lastRenderableIndex = -1;
        for (var i = 0; i < layer.Data.Length; i++)
        {
            var d = layer.Data[i];
            if (!layer.Connections.IsDefault && !ResolvedMarkConnection.HasCompleteCoordinates(d, false)) continue;
            if (d.IsGap && nullPolicy != NullValuePolicy.Zero) continue;
            var v = d.ConnectionCoordinates?.Y ?? PlotPlanResolver.Number(Channel(d, FieldChannel.Y) ?? Channel(d, FieldChannel.Y2) ?? ChartValue.Null());
            if (!v.HasValue && nullPolicy != NullValuePolicy.Zero) continue;
            if (xScale is not null && Continuous(xScale))
            {
                var xv = PositionNumber(Channel(d, FieldChannel.X));
                if (!xv.HasValue) continue;
            }
            if (firstRenderableIndex < 0) firstRenderableIndex = i;
            lastRenderableIndex = i;
        }

        var seriesLabelsEnabled = !isOverlay && IsEnabled(plan.Style, "SERIES_LABELS");
        var seriesLabelsPos = (Style(plan, "SERIES_LABELS:POSITION") ?? "END").Trim().ToUpperInvariant();
        var isStartPos = seriesLabelsPos == "START";
        var seriesLabelTargetIndex = isStartPos ? firstRenderableIndex : lastRenderableIndex;

        var hoverFocus = LayerStyle(layer, "hoverFocus") ?? LayerStyle(layer, "hover_focus") ?? Style(plan, "HOVER_FOCUS");
        var seriesAttr = (hoverFocus?.Equals("SERIES", StringComparison.OrdinalIgnoreCase) == true && (layer.SeriesKey ?? layer.Id) is { } sk) ? $" data-series='{Esc(sk)}'" : string.Empty;
        var hasSegmentStyles = layer.Data.Any(d => !string.IsNullOrEmpty(d.SegmentLineDash) || !string.IsNullOrEmpty(d.SegmentColor));
        var segmentPoints = hasSegmentStyles ? new List<((decimal X, decimal Y) Point, ResolvedDatum Datum)>() : null;
        var segment = hasSegmentStyles ? null : new List<(decimal X, decimal Y)>();

        void Flush()
        {
            if (!layer.Connections.IsDefault) { segment?.Clear(); segmentPoints?.Clear(); return; }
            if (hasSegmentStyles)
            {
                if (segmentPoints != null && segmentPoints.Count > 1)
                {
                    var currentSubpath = new List<(decimal X, decimal Y)> { segmentPoints[0].Point };
                    string? currentDashAttr = null;
                    string? currentStrokeColor = null;

                    for (var i = 1; i < segmentPoints.Count; i++)
                    {
                        var p0 = segmentPoints[i - 1];
                        var p1 = segmentPoints[i];
                        var segDash = p1.Datum.SegmentLineDash ?? p0.Datum.SegmentLineDash;
                        var segCol = p1.Datum.SegmentColor ?? p0.Datum.SegmentColor ?? color;
                        var segDashAttr = !string.IsNullOrEmpty(segDash) ? LineStyleAttributes(segDash) : dashAttributes;
                        var segStroke = SafePaint(segCol, color);

                        if (currentDashAttr == null)
                        {
                            currentDashAttr = segDashAttr;
                            currentStrokeColor = segStroke;
                            currentSubpath.Add(p1.Point);
                        }
                        else if (segDashAttr == currentDashAttr && segStroke == currentStrokeColor)
                        {
                            currentSubpath.Add(p1.Point);
                        }
                        else
                        {
                            if (currentSubpath.Count > 1)
                            {
                                builder.AppendLine($"<path{lineClass}{seriesAttr} d='{PathData(currentSubpath, smooth)}' fill='none' stroke='{Esc(currentStrokeColor ?? color)}' stroke-width='{strokeWidth}' stroke-linejoin='round' stroke-linecap='round'{currentDashAttr}/>");
                            }
                            currentSubpath = new List<(decimal X, decimal Y)> { p0.Point, p1.Point };
                            currentDashAttr = segDashAttr;
                            currentStrokeColor = segStroke;
                        }
                    }

                    if (currentSubpath.Count > 1)
                    {
                        builder.AppendLine($"<path{lineClass}{seriesAttr} d='{PathData(currentSubpath, smooth)}' fill='none' stroke='{Esc(currentStrokeColor ?? color)}' stroke-width='{strokeWidth}' stroke-linejoin='round' stroke-linecap='round'{currentDashAttr ?? dashAttributes}/>");
                    }
                }
                segmentPoints?.Clear();
            }
            else
            {
                if (segment != null && segment.Count > 1)
                    builder.AppendLine($"<path{lineClass}{seriesAttr} d='{PathData(segment, smooth)}' fill='none' stroke='{Esc(color)}' stroke-width='{strokeWidth}' stroke-linejoin='round' stroke-linecap='round'{dashAttributes}/>");
                segment?.Clear();
            }
        }
        for (var index = 0; index < layer.Data.Length; index++)
        {
            var datum = layer.Data[index];
            // COMPAT_BREAK: 0.20.0 — connected LINE decorations never invent an X anchor for incomplete rows.
            if (!layer.Connections.IsDefault && !ResolvedMarkConnection.HasCompleteCoordinates(datum, false)) { Flush(); continue; }
            var value = datum.ConnectionCoordinates?.Y ?? PlotPlanResolver.Number(Channel(datum, FieldChannel.Y) ?? Channel(datum, FieldChannel.Y2) ?? ChartValue.Null());
            if (datum.IsGap || !value.HasValue)
            {
                if (nullPolicy == NullValuePolicy.Skip)
                {
                    continue;
                }
                if (nullPolicy == NullValuePolicy.Zero)
                {
                    value = 0m;
                }
                else
                {
                    Flush();
                    continue;
                }
            }
            var xValue = datum.ConnectionCoordinates?.X ?? PositionNumber(Channel(datum, FieldChannel.X));
            var x = xScale is not null && Continuous(xScale) && xValue.HasValue
                ? MapX(xValue.Value, xScale, area)
                : CategoryX(index, categoryCount, area, xScale);
            x += datum.DisplayOffsetX;
            var y = MapY(value.Value, scale, area.Height) + datum.DisplayOffsetY;
            if (index == firstRenderableIndex) firstPoint = (x, y);
            if (index == lastRenderableIndex) lastPoint = (x, y);
            if (hasSegmentStyles)
                segmentPoints!.Add(((x, y), datum));
            else
                segment!.Add((x, y));
            var labelText = ConnectedMarkResolver.ZeroDetail(datum)
                ?? (transposedAspect
                    ? (PlotPlanResolver.Number(Channel(datum, FieldChannel.X) ?? ChartValue.Null()) is { } tx
                        ? FormatDataLabel(tx, DataFormat(plan))
                        : DisplayChannel(datum, FieldChannel.X) ?? string.Empty)
                    : FormatDataLabel(value.Value, DataFormat(plan)));
            var symbolColor = EncodingText(datum, ConditionalEncodingChannel.Color) is { } condColor
                ? SafePaint(condColor, color) : color;
            var symbolSizeStr = Style(plan, "SYMBOL_SIZE") ?? LayerStyle(layer, "SYMBOL_SIZE");
            var symbolRadius = decimal.TryParse(symbolSizeStr, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsedSz) && parsedSz > 0m
                ? parsedSz
                : (isOverlay ? 4m : 3m);
            if (((isOverlay && overlayType != "Forecast") || IsEnabledByDefault(plan.Style, "SYMBOLS")) &&
                (!isOverlay || !plan.Layers.Any(candidate => candidate.Mark == MarkKind.Point && LayerStyle(candidate, "overlayType") is null)))
                RenderPointSymbol(builder, isOverlay ? null : PointShape(plan, layer, datum),
                    x, y, symbolRadius, symbolColor, isOverlay ? "plot-overlay-point" : "plot-line-symbol",
                    datum.RowIndex, labelText,
                    isOverlay ? " stroke='white' stroke-width='1.5'" : PointStrokeAttributes(layer) +
                    (layer.Connections.IsDefault ? string.Empty : $" opacity='{N(Math.Clamp(EncodingNumber(datum, ConditionalEncodingChannel.Opacity) ?? 1m, 0m, 1m))}'"));
            if (showLabels && (!seriesLabelsEnabled || index != seriesLabelTargetIndex))
                smartLabels.Add(new SmartLabel(datum.RowIndex, x, y,
                    labelText,
                    SafePaint(Style(plan, "DATA_LABELS:COLOR"), "#444"),
                    120 + layer.ZIndex,
                    FontSize(Style(plan, "DATA_LABELS:FONT_SIZE"))));
        }
        Flush();
        var overlayLabel = LayerStyle(layer, "label");
        if (isOverlay && lastPoint.HasValue && !string.IsNullOrWhiteSpace(overlayLabel))
            overlayLabels.Add(new OverlayLabel(lastPoint.Value.X, lastPoint.Value.Y, overlayLabel, color, layer.ZIndex));
        if (seriesLabelsEnabled)
        {
            var point = isStartPos ? firstPoint : lastPoint;
            if (point.HasValue)
            {
                var series = plan.Series.FirstOrDefault(item => item.Key.Equals(layer.SeriesKey ?? layer.Id, StringComparison.Ordinal));
                var label = series?.Label ?? layer.SeriesKey ?? layer.Id;
                var seriesColor = SafePaint(series?.Color, color);
                var order = series?.Order ?? layer.ZIndex;
                seriesLabelPlacements.Add(new SeriesLabelPlacement(
                    series?.Key ?? layer.SeriesKey ?? layer.Id,
                    label,
                    point.Value.X,
                    point.Value.Y,
                    isStartPos ? "START" : "END",
                    seriesColor,
                    order
                ));
            }
        }
    }

    private void RenderStackedLine(StringBuilder builder, StringBuilder labelBuilder, PlotPlan plan, ResolvedMarkLayer layer,
        IReadOnlyList<ResolvedMarkLayer> layers, int categoryCount, in CartesianPlotArea area,
        ResolvedScale? xScale, ResolvedScale? scale, string color, bool showLabels,
        ICollection<SeriesLabelPlacement> seriesLabelPlacements)
    {
        if (scale is null || layer.Data.IsDefaultOrEmpty) return;
        var topPoints = new List<(decimal X, decimal Y)>();
        var basePoints = new List<(decimal X, decimal Y)>();
        (decimal X, decimal Y)? firstPoint = null;
        (decimal X, decimal Y)? lastPoint = null;

        var firstRenderableIndex = -1;
        var lastRenderableIndex = -1;
        for (var i = 0; i < layer.Data.Length; i++)
        {
            var d = layer.Data[i];
            if (d.IsGap) continue;
            var v = PlotPlanResolver.Number(Channel(d, FieldChannel.Y) ?? ChartValue.Null());
            if (!v.HasValue) continue;
            if (firstRenderableIndex < 0) firstRenderableIndex = i;
            lastRenderableIndex = i;
        }

        var seriesLabelsEnabled = IsEnabled(plan.Style, "SERIES_LABELS");
        var seriesLabelsPos = (Style(plan, "SERIES_LABELS:POSITION") ?? "END").Trim().ToUpperInvariant();
        var isStartPos = seriesLabelsPos == "START";
        var seriesLabelTargetIndex = isStartPos ? firstRenderableIndex : lastRenderableIndex;

        void Flush()
        {
            if (topPoints.Count > 1)
            {
                var areaPath = $"M {string.Join(" L ", topPoints.Select(point => $"{N(point.X)} {N(point.Y)}"))} " +
                    $"L {string.Join(" L ", basePoints.AsEnumerable().Reverse().Select(point => $"{N(point.X)} {N(point.Y)}"))} Z";
                builder.AppendLine($"<path class='plot-stacked-area' data-series='{Esc(layer.SeriesKey ?? layer.Id)}' d='{areaPath}' fill='{Esc(color)}' fill-opacity='.28'/>");
                builder.AppendLine($"<path d='{PathData(topPoints, false)}' fill='none' stroke='{Esc(color)}' stroke-width='{LineWidth(layer, "2.5")}' stroke-linejoin='round' stroke-linecap='round'/>");
            }
            topPoints.Clear();
            basePoints.Clear();
        }

        for (var index = 0; index < layer.Data.Length; index++)
        {
            var datum = layer.Data[index];
            var value = PlotPlanResolver.Number(Channel(datum, FieldChannel.Y) ?? ChartValue.Null());
            if (datum.IsGap || !value.HasValue) { Flush(); continue; }
            var start = PlotPlanResolver.Number(Channel(datum, FieldChannel.YStart) ?? ChartValue.From(0m)) ?? 0m;
            var end = PlotPlanResolver.Number(Channel(datum, FieldChannel.YEnd) ?? ChartValue.From(start + value.Value)) ?? start + value.Value;
            var xValue = PositionNumber(Channel(datum, FieldChannel.X));
            var x = (xScale is not null && Continuous(xScale) && xValue.HasValue
                ? MapX(xValue.Value, xScale, area)
                : CategoryX(index, categoryCount, area, xScale)) + datum.DisplayOffsetX;
            var topY = MapY(end, scale, area.Height) + datum.DisplayOffsetY;
            if (index == firstRenderableIndex) firstPoint = (x, topY);
            if (index == lastRenderableIndex) lastPoint = (x, topY);
            topPoints.Add((x, topY));
            basePoints.Add((x, MapY(start, scale, area.Height) + datum.DisplayOffsetY));
            var symbolColor = EncodingText(datum, ConditionalEncodingChannel.Color) is { } condColor
                ? SafePaint(condColor, color) : color;
            if (IsEnabledByDefault(plan.Style, "SYMBOLS"))
                RenderPointSymbol(builder, PointShape(plan, layer, datum), x, topY, 3m,
                    symbolColor, "plot-line-symbol", datum.RowIndex, FormatDataLabel(value.Value, DataFormat(plan)),
                    PointStrokeAttributes(layer));
            if (showLabels && (!seriesLabelsEnabled || index != seriesLabelTargetIndex))
            {
                var labelFontSize = FontSize(Style(plan, "DATA_LABELS:FONT_SIZE"));
                var labelY = Math.Max(labelFontSize, topY - 6m);
                RenderDataLabelBackground(labelBuilder, plan, datum.RowIndex, x, labelY, "middle",
                    labelFontSize,
                    FormatDataLabel(value.Value, DataFormat(plan)));
                labelBuilder.AppendLine($"<text x='{N(x)}' y='{N(labelY)}' text-anchor='middle' font-size='{N(labelFontSize)}' fill='{Esc(SafePaint(Style(plan, "DATA_LABELS:COLOR"), "#444"))}'>{Esc(FormatDataLabel(value.Value, DataFormat(plan)))}</text>");
            }
        }
        Flush();
        if (seriesLabelsEnabled)
        {
            var point = isStartPos ? firstPoint : lastPoint;
            if (point.HasValue)
            {
                var series = plan.Series.FirstOrDefault(item => item.Key.Equals(layer.SeriesKey ?? layer.Id, StringComparison.Ordinal));
                var label = series?.Label ?? layer.SeriesKey ?? layer.Id;
                var seriesColor = SafePaint(series?.Color, color);
                var order = series?.Order ?? layer.ZIndex;
                seriesLabelPlacements.Add(new SeriesLabelPlacement(
                    series?.Key ?? layer.SeriesKey ?? layer.Id,
                    label,
                    point.Value.X,
                    point.Value.Y,
                    isStartPos ? "START" : "END",
                    seriesColor,
                    order
                ));
            }
        }
    }

    private static decimal CategoryX(int index, int categoryCount, decimal plotWidth, ResolvedScale? scale = null, decimal plotLeft = Left)
    {
        var (slot, outerOffset) = CategoryLayout(categoryCount, plotWidth, scale);
        return plotLeft + outerOffset + slot * (index + .5m);
    }

    private static decimal CategoryX(int index, int categoryCount, in CartesianPlotArea area, ResolvedScale? scale = null) =>
        CategoryX(index, categoryCount, area.Width, scale, area.Left);

    private static (decimal Slot, decimal OuterOffset) CategoryLayout(int categoryCount, decimal length, ResolvedScale? scale)
    {
        var padding = scale?.Kind == ScaleKind.Band ? Math.Clamp(scale.OuterPadding, 0m, 1m) : 0m;
        var slot = length / Math.Max(1m, categoryCount + 2m * padding);
        return (slot, slot * padding);
    }

    /// <summary>
    /// How a line layer connects its points. <see cref="LineInterpolation.Smooth"/> is the existing
    /// <c>SMOOTH = ON</c> behaviour; the two step modes place the vertical jump before or after the
    /// point it belongs to.
    /// </summary>
    internal enum LineInterpolation { Linear, Smooth, StepBefore, StepAfter }

    internal static LineInterpolation ResolveInterpolation(string? interpolation, bool smoothFallback) =>
        interpolation?.Trim().ToUpperInvariant() switch
        {
            "LINEAR" => LineInterpolation.Linear,
            "SMOOTH" => LineInterpolation.Smooth,
            "STEP_BEFORE" => LineInterpolation.StepBefore,
            "STEP_AFTER" => LineInterpolation.StepAfter,
            _ => smoothFallback ? LineInterpolation.Smooth : LineInterpolation.Linear
        };

    private static LineInterpolation ReverseStepDirection(LineInterpolation interpolation) => interpolation switch
    {
        LineInterpolation.StepBefore => LineInterpolation.StepAfter,
        LineInterpolation.StepAfter => LineInterpolation.StepBefore,
        _ => interpolation
    };

    private static string PathData(IReadOnlyList<(decimal X, decimal Y)> points, bool smooth) =>
        PathData(points, smooth ? LineInterpolation.Smooth : LineInterpolation.Linear);

    private static string PathData(IReadOnlyList<(decimal X, decimal Y)> points, LineInterpolation interpolation)
    {
        if (points.Count == 0) return string.Empty;
        if (interpolation is LineInterpolation.StepBefore or LineInterpolation.StepAfter)
        {
            var steps = new StringBuilder($"M {N(points[0].X)} {N(points[0].Y)}");
            for (var index = 1; index < points.Count; index++)
            {
                var previous = points[index - 1];
                var current = points[index];
                var corner = CartesianInterpolation.StepCorner(previous, current, interpolation == LineInterpolation.StepBefore);
                steps.Append($" L {N(corner.X)} {N(corner.Y)} L {N(current.X)} {N(current.Y)}");
            }
            return steps.ToString();
        }
        var smooth = interpolation == LineInterpolation.Smooth;
        if (!smooth || points.Count < 3)
            return $"M {string.Join(" L ", points.Select(point => $"{N(point.X)} {N(point.Y)}"))}";
        var builder = new StringBuilder($"M {N(points[0].X)} {N(points[0].Y)}");
        for (var index = 0; index < points.Count - 1; index++)
        {
            var before = index == 0 ? points[index] : points[index - 1];
            var start = points[index];
            var end = points[index + 1];
            var after = index + 2 < points.Count ? points[index + 2] : end;
            var controls = CartesianInterpolation.CubicControls(before, start, end, after);
            builder.Append($" C {N(controls.First.X)} {N(controls.First.Y)} {N(controls.Second.X)} {N(controls.Second.Y)} {N(end.X)} {N(end.Y)}");
        }
        return builder.ToString();
    }

    private void RenderPoints(StringBuilder builder, PlotPlan plan, ResolvedMarkLayer layer, int categoryCount,
        in CartesianPlotArea area, ResolvedScale? xScale, ResolvedScale? yScale, string color,
        ICollection<SmartLabel> smartLabels, bool horizontalErrors = false)
    {
        if (xScale is null || yScale is null) return;
        var minimumSize = 0m;
        var maximumSize = 0m;
        var sawSize = false;
        for (var i = 0; i < layer.Data.Length; i++)
        {
            var size = Numeric(layer.Data[i], FieldChannel.Size);
            if (!size.HasValue) continue;
            if (!sawSize)
            {
                minimumSize = size.Value;
                maximumSize = size.Value;
                sawSize = true;
            }
            else
            {
                if (size.Value < minimumSize) minimumSize = size.Value;
                if (size.Value > maximumSize) maximumSize = size.Value;
            }
        }
        var sizeScale = plan.Scales.FirstOrDefault(s => s.Channel == FieldChannel.Size);
        if (sizeScale is { Domain.Length: >= 2 } && sawSize)
        {
            if (PlotPlanResolver.Number(sizeScale.Domain[0]) is { } domMin) minimumSize = domMin;
            if (PlotPlanResolver.Number(sizeScale.Domain[^1]) is { } domMax) maximumSize = domMax;
        }
        var minRadius = 4m;
        var maxRadius = 22m;
        if (sizeScale?.NumericRange is { } sizeRange)
        {
            minRadius = sizeRange.Minimum;
            maxRadius = sizeRange.Maximum;
        }
        var minBubbleStr = Style(plan, "MIN_BUBBLE_SIZE") ?? LayerStyle(layer, "MIN_BUBBLE_SIZE");
        var maxBubbleStr = Style(plan, "MAX_BUBBLE_SIZE") ?? LayerStyle(layer, "MAX_BUBBLE_SIZE");
        var sizeRangeStr = Style(plan, "SIZE_RANGE") ?? LayerStyle(layer, "SIZE_RANGE");
        if (!string.IsNullOrWhiteSpace(sizeRangeStr) && NamedVisualChartLowerer.TryParseSizeRange(sizeRangeStr, out var srMin, out var srMax))
        {
            minRadius = srMin;
            maxRadius = srMax;
        }
        if (!string.IsNullOrWhiteSpace(minBubbleStr) && decimal.TryParse(minBubbleStr, NumberStyles.Number, CultureInfo.InvariantCulture, out var mb))
        {
            minRadius = mb;
        }
        if (!string.IsNullOrWhiteSpace(maxBubbleStr) && decimal.TryParse(maxBubbleStr, NumberStyles.Number, CultureInfo.InvariantCulture, out var xb))
        {
            maxRadius = xb;
        }
        var symbolSizeStr = Style(plan, "SYMBOL_SIZE") ?? LayerStyle(layer, "SYMBOL_SIZE");
        if (!sawSize && decimal.TryParse(symbolSizeStr, NumberStyles.Number, CultureInfo.InvariantCulture, out var ss) && ss > 0m)
        {
            minRadius = ss;
            maxRadius = ss;
        }

        var showLabels = IsEnabled(plan.Style, "DATA_LABELS");
        var labelFormat = DataFormat(plan);
        var labelFontSize = FontSize(Style(plan, "DATA_LABELS:FONT_SIZE"));
        var labelColor = SafePaint(Style(plan, "DATA_LABELS:COLOR"), "#444");
        var colorScale = ColorScale(plan);
        var opacityScale = plan.Scales.FirstOrDefault(s => s.Channel == FieldChannel.Opacity);
        var layerOpacity = decimal.TryParse(LayerStyle(layer, "opacity"), NumberStyles.Any, CultureInfo.InvariantCulture, out var lo) ? lo : 1m;
        var overlayType = LayerStyle(layer, "overlayType");
        var isOverlay = overlayType is not null;
        var pointClass = overlayType == "ForecastAnomaly"
            ? "plot-anomaly-marker"
            : isOverlay ? "plot-overlay-point" : "plot-point";
        var errorBarStyle = LayerStyle(layer, "errorBarStyle") ?? LayerStyle(layer, "ERROR_BAR_STYLE") ?? LayerStyle(layer, "error_bar_style") ?? "CAPS";
        var hasCaps = !errorBarStyle.Equals("NO_CAPS", StringComparison.OrdinalIgnoreCase);
        builder.AppendLine($"<g class='plot-points' data-layer='{Esc(layer.Id)}'>");
        for (var index = 0; index < layer.Data.Length; index++)
        {
            var datum = layer.Data[index];
            var yValue = PlotPlanResolver.Number(Channel(datum, FieldChannel.Y) ?? Channel(datum, FieldChannel.Y2) ?? ChartValue.Null());
            var xChannel = Channel(datum, FieldChannel.X) ?? ChartValue.Null();
            if (datum.IsGap || !yValue.HasValue) continue;
            var rawSize = Numeric(datum, FieldChannel.Size);
            var radius = sizeScale?.Kind == ScaleKind.Identity && rawSize.HasValue
                ? Math.Clamp(rawSize.Value, 1m, 50m)
                : NormalizePointRadius(rawSize, minimumSize, maximumSize, minRadius, maxRadius);
            var datumColor = ResolveDatumColor(colorScale, datum, color);
            var opacity = DatumOpacity(opacityScale, datum, layerOpacity);
            var label = Channel(datum, FieldChannel.Text) is { } labelValue ? PlotPlanResolver.Display(labelValue) : null;
            decimal x;
            if (!xScale.Categories.IsDefaultOrEmpty)
            {
                var category = DisplayChannel(datum, FieldChannel.X);
                var categoryIndex = category is null ? -1 : xScale.Categories.IndexOf(category);
                if (categoryIndex < 0) continue;
                x = CategoryX(categoryIndex, categoryCount, area, xScale);
            }
            else
            {
                var xValue = PositionNumber(xChannel);
                if (!xValue.HasValue) continue;
                x = MapX(xValue.Value, xScale, area);
            }
            x += datum.DisplayOffsetX;
            var y = MapY(yValue.Value, yScale, area.Height) + datum.DisplayOffsetY;
            var errorLow = PlotPlanResolver.Number(Channel(datum, FieldChannel.ErrorLow) ?? ChartValue.Null());
            var errorHigh = PlotPlanResolver.Number(Channel(datum, FieldChannel.ErrorHigh) ?? ChartValue.Null());
            if (errorLow.HasValue && errorHigh.HasValue && horizontalErrors)
            {
                // Error endpoints remain semantic Y values; the transposed adapter maps Y to X.
                var lowX = MapX(errorLow.Value, xScale, area) + datum.DisplayOffsetX;
                var highX = MapX(errorHigh.Value, xScale, area) + datum.DisplayOffsetX;
                const decimal capHeight = 4m;
                builder.AppendLine($"<g class='plot-error-bar' data-row-index='{datum.RowIndex}'>");
                builder.AppendLine($"<line class='plot-error-bar-stem' x1='{N(lowX)}' y1='{N(y)}' x2='{N(highX)}' y2='{N(y)}' stroke='{Esc(datumColor)}' stroke-width='1.5'/>");
                if (hasCaps)
                {
                    builder.AppendLine($"<line class='plot-error-bar-cap' x1='{N(lowX)}' y1='{N(y - capHeight)}' x2='{N(lowX)}' y2='{N(y + capHeight)}' stroke='{Esc(datumColor)}' stroke-width='1.5'/>");
                    builder.AppendLine($"<line class='plot-error-bar-cap' x1='{N(highX)}' y1='{N(y - capHeight)}' x2='{N(highX)}' y2='{N(y + capHeight)}' stroke='{Esc(datumColor)}' stroke-width='1.5'/>");
                }
                builder.AppendLine("</g>");
            }
            else if (errorLow.HasValue && errorHigh.HasValue)
            {
                var lowY = MapY(errorLow.Value, yScale, area.Height) + datum.DisplayOffsetY;
                var highY = MapY(errorHigh.Value, yScale, area.Height) + datum.DisplayOffsetY;
                const decimal capWidth = 4m;
                builder.AppendLine($"<g class='plot-error-bar' data-row-index='{datum.RowIndex}'>");
                builder.AppendLine($"<line class='plot-error-bar-stem' x1='{N(x)}' y1='{N(lowY)}' x2='{N(x)}' y2='{N(highY)}' stroke='{Esc(datumColor)}' stroke-width='1.5'/>");
                if (hasCaps)
                {
                    builder.AppendLine($"<line class='plot-error-bar-cap' x1='{N(x - capWidth)}' y1='{N(lowY)}' x2='{N(x + capWidth)}' y2='{N(lowY)}' stroke='{Esc(datumColor)}' stroke-width='1.5'/>");
                    builder.AppendLine($"<line class='plot-error-bar-cap' x1='{N(x - capWidth)}' y1='{N(highY)}' x2='{N(x + capWidth)}' y2='{N(highY)}' stroke='{Esc(datumColor)}' stroke-width='1.5'/>");
                }
                builder.AppendLine("</g>");
            }
            RenderPointSymbol(builder, PointShape(plan, layer, datum), x, y, Math.Clamp(radius, 0.5m, Math.Max(30m, maxRadius)),
                datumColor, pointClass, datum.RowIndex, label,
                OpacityAttribute(opacity) + PointStrokeAttributes(layer));
            if (showLabels)
                smartLabels.Add(new SmartLabel(datum.RowIndex, x, y,
                    label ?? FormatDataLabel(yValue.Value, labelFormat),
                    labelColor,
                    100 + layer.ZIndex,
                    labelFontSize));
        }
        builder.AppendLine("</g>");
    }

    private static string? PointShape(PlotPlan plan, ResolvedMarkLayer layer, ResolvedDatum datum) =>
        EncodingText(datum, ConditionalEncodingChannel.Shape)
        ?? DisplayChannel(datum, FieldChannel.Shape)
        ?? LayerStyle(layer, "symbolShape")
        ?? Style(plan, "SYMBOL_SHAPE");

    private static string PointStrokeAttributes(ResolvedMarkLayer layer)
    {
        var color = LayerStyle(layer, "SYMBOL_STROKE_COLOR");
        if (!PointMarkerStroke.IsPortableColor(color)) return string.Empty;

        var width = PointMarkerStroke.TryNormalizeWidth(LayerStyle(layer, "SYMBOL_STROKE_WIDTH"), out var normalized)
            ? normalized
            : "1";
        return $" stroke='{Esc(color!)}' stroke-width='{width}'";
    }

    private static string LineWidth(ResolvedMarkLayer layer, string fallback) =>
        LineSeriesWidth.TryNormalize(LayerStyle(layer, "LINE_WIDTH"), out var width) ? width : fallback;

    private void RenderAnnotationPoint(
        StringBuilder builder,
        PlotPlan plan,
        ResolvedMarkLayer layer,
        in CartesianPlotArea area,
        ResolvedScale? xScale,
        ResolvedScale? yScale)
    {
        var seriesName = LayerStyle(layer, "series");
        var annotType = LayerStyle(layer, "annotationType") ?? "MAX";
        var symbol = (LayerStyle(layer, "symbol") ?? "pin").ToLowerInvariant();
        var color = SafePaint(LayerStyle(layer, "color"), "#2563eb");
        var label = LayerStyle(layer, "label") ?? "";

        decimal? targetX = null;
        decimal? targetY = null;

        if (annotType.Equals("COORD", StringComparison.OrdinalIgnoreCase))
        {
            var coordXStr = LayerStyle(layer, "coordX");
            var coordXString = LayerStyle(layer, "coordXString");
            var coordYStr = LayerStyle(layer, "coordY");
            if (decimal.TryParse(coordYStr, NumberStyles.Number, CultureInfo.InvariantCulture, out var cy) && yScale is not null)
            {
                targetY = MapY(cy, yScale, area.Height);
            }
            if (!string.IsNullOrEmpty(coordXString) && xScale is not null && !xScale.Categories.IsDefaultOrEmpty)
            {
                var idx = xScale.Categories.IndexOf(coordXString);
                if (idx >= 0)
                    targetX = CategoryX(idx, xScale.Categories.Length, area, xScale);
            }
            else if (decimal.TryParse(coordXStr, NumberStyles.Number, CultureInfo.InvariantCulture, out var cx) && xScale is not null)
            {
                targetX = MapX(cx, xScale, area);
            }
            else if (xScale is not null && PositionNumber(ChartValue.From(coordXStr ?? string.Empty)) is { } tx)
            {
                targetX = MapX(tx, xScale, area);
            }
        }
        else
        {
            var targetLayer = plan.Layers.FirstOrDefault(l =>
                (LayerStyle(l, "overlayType") is null) &&
                (string.IsNullOrEmpty(seriesName) ||
                 l.Id.Equals(seriesName, StringComparison.OrdinalIgnoreCase) ||
                 (l.SeriesKey is not null && l.SeriesKey.Equals(seriesName, StringComparison.OrdinalIgnoreCase))))
                ?? plan.Layers.FirstOrDefault(l => LayerStyle(l, "overlayType") is null);

            if (targetLayer is not null && !targetLayer.Data.IsDefaultOrEmpty)
            {
                var isMax = annotType.Equals("MAX", StringComparison.OrdinalIgnoreCase);
                decimal? extremeVal = null;
                ResolvedDatum? extremeDatum = null;
                var extremeIdx = -1;

                for (var i = 0; i < targetLayer.Data.Length; i++)
                {
                    var d = targetLayer.Data[i];
                    if (d.IsGap) continue;
                    var val = PlotPlanResolver.Number(Channel(d, FieldChannel.Y) ?? Channel(d, FieldChannel.Y2) ?? ChartValue.Null());
                    if (!val.HasValue) continue;
                    if (!extremeVal.HasValue || (isMax ? val.Value > extremeVal.Value : val.Value < extremeVal.Value))
                    {
                        extremeVal = val.Value;
                        extremeDatum = d;
                        extremeIdx = i;
                    }
                }

                if (extremeDatum is not null && extremeVal.HasValue && yScale is not null)
                {
                    targetY = MapY(extremeVal.Value, yScale, area.Height) + extremeDatum.DisplayOffsetY;
                    if (xScale is not null && !xScale.Categories.IsDefaultOrEmpty)
                    {
                        targetX = CategoryX(extremeIdx, xScale.Categories.Length, area, xScale) + extremeDatum.DisplayOffsetX;
                    }
                    else if (xScale is not null)
                    {
                        var xv = PositionNumber(Channel(extremeDatum, FieldChannel.X));
                        if (xv.HasValue)
                            targetX = MapX(xv.Value, xScale, area) + extremeDatum.DisplayOffsetX;
                    }
                }
            }
        }

        if (targetX.HasValue && targetY.HasValue)
        {
            var tx = targetX.Value;
            var ty = targetY.Value;
            builder.AppendLine($"<g class='plot-annotation-point' data-symbol='{Esc(symbol)}' data-annotation-symbol='{Esc(symbol)}'>");

            switch (symbol)
            {
                case "arrow":
                    builder.AppendLine($"<path d='M {N(tx)} {N(ty)} L {N(tx - 4)} {N(ty - 10)} L {N(tx + 4)} {N(ty - 10)} Z' fill='{Esc(color)}'/>");
                    builder.AppendLine($"<line x1='{N(tx)}' y1='{N(ty - 10)}' x2='{N(tx)}' y2='{N(ty - 16)}' stroke='{Esc(color)}' stroke-width='2'/>");
                    break;
                case "circle":
                    builder.AppendLine($"<circle cx='{N(tx)}' cy='{N(ty)}' r='5' fill='{Esc(color)}' stroke='white' stroke-width='1.5'/>");
                    break;
                case "pin":
                default:
                    builder.AppendLine($"<circle cx='{N(tx)}' cy='{N(ty - 8)}' r='4' fill='{Esc(color)}' stroke='white' stroke-width='1.2'/>");
                    builder.AppendLine($"<path d='M {N(tx - 3.5m)} {N(ty - 6)} L {N(tx)} {N(ty)} L {N(tx + 3.5m)} {N(ty - 6)} Z' fill='{Esc(color)}'/>");
                    break;
            }

            if (!string.IsNullOrWhiteSpace(label))
            {
                var labelY = symbol == "circle" ? ty - 9m : ty - 18m;
                builder.AppendLine($"<text x='{N(tx)}' y='{N(labelY)}' text-anchor='middle' font-size='10' font-weight='600' fill='{Esc(color)}'>{Esc(label)}</text>");
            }
            builder.AppendLine("</g>");
        }
    }

    private void RenderPointSymbol(
        StringBuilder builder,
        string? shape,
        decimal x,
        decimal y,
        decimal radius,
        string color,
        string cssClass,
        int rowIndex,
        string? title,
        string extraAttributes = "")
    {
        var normalized = PointShapeVocabulary.NormalizeOrDefault(shape);
        var shapeAttribute = shape is null ? string.Empty : $" data-symbol-shape='{normalized}'";
        var common = $"class='{cssClass}'{shapeAttribute} fill='{Esc(color)}'{extraAttributes} data-row-index='{rowIndex}'";
        var content = string.IsNullOrWhiteSpace(title) ? string.Empty : $"<title>{Esc(title)}</title>";
        switch (normalized)
        {
            case "SQUARE":
                builder.AppendLine($"<rect {common} x='{N(x - radius)}' y='{N(y - radius)}' width='{N(radius * 2m)}' height='{N(radius * 2m)}'>{content}</rect>");
                break;
            case "TRIANGLE":
                builder.AppendLine($"<polygon {common} points='{N(x)},{N(y - radius)} {N(x + radius)},{N(y + radius)} {N(x - radius)},{N(y + radius)}'>{content}</polygon>");
                break;
            case "DIAMOND":
                builder.AppendLine($"<polygon {common} points='{N(x)},{N(y - radius)} {N(x + radius)},{N(y)} {N(x)},{N(y + radius)} {N(x - radius)},{N(y)}'>{content}</polygon>");
                break;
            case "CROSS":
                var arm = radius / 3m;
                builder.AppendLine($"<polygon {common} points='{N(x - radius)},{N(y - arm)} {N(x - arm)},{N(y - arm)} {N(x - arm)},{N(y - radius)} {N(x + arm)},{N(y - radius)} {N(x + arm)},{N(y - arm)} {N(x + radius)},{N(y - arm)} {N(x + radius)},{N(y + arm)} {N(x + arm)},{N(y + arm)} {N(x + arm)},{N(y + radius)} {N(x - arm)},{N(y + radius)} {N(x - arm)},{N(y + arm)} {N(x - radius)},{N(y + arm)}'>{content}</polygon>");
                break;
            case "STAR":
                builder.AppendLine($"<polygon {common} points='{StarPoints(x, y, radius)}'>{content}</polygon>");
                break;
            default:
                builder.AppendLine($"<circle {common} cx='{N(x)}' cy='{N(y)}' r='{N(radius)}'>{content}</circle>");
                break;
        }
    }

    private static string StarPoints(decimal x, decimal y, decimal radius)
    {
        var points = new string[10];
        for (var index = 0; index < points.Length; index++)
        {
            var angle = -Math.PI / 2d + index * Math.PI / 5d;
            var pointRadius = index % 2 == 0 ? radius : radius * .45m;
            var pointX = x + pointRadius * (decimal)Math.Cos(angle);
            var pointY = y + pointRadius * (decimal)Math.Sin(angle);
            points[index] = $"{N(pointX)},{N(pointY)}";
        }
        return string.Join(" ", points);
    }

    private void RenderFunnel(StringBuilder builder, PlotPlan plan)
    {
        var firstLayer = plan.Layers.FirstOrDefault();
        var data = (firstLayer?.Data ?? []).Where(datum => !datum.IsGap).ToList();
        if (data.Count == 0) return;

        var values = data.Select(datum => Math.Max(0m, PlotPlanResolver.Number(Channel(datum, FieldChannel.Y) ?? ChartValue.Null()) ?? 0m)).ToList();
        var maximum = values.DefaultIfEmpty(1m).Max();
        if (maximum <= 0m) maximum = 1m;

        var showValues = IsEnabled(plan.Style, "DATA_LABELS");
        var showPercent = IsEnabled(plan.Style, "SHOW_PERCENT") ||
            (firstLayer is not null && LayerStyle(firstLayer, "SHOW_PERCENT")?.ToUpperInvariant() is "ON" or "TRUE" or "1");
        var percentMode = (Style(plan, "PERCENT_MODE") ?? (firstLayer is not null ? LayerStyle(firstLayer, "PERCENT_MODE") : null) ?? "STEP").ToUpperInvariant();
        var shape = (Style(plan, "FUNNEL_SHAPE") ?? Style(plan, "SHAPE") ?? (firstLayer is not null ? LayerStyle(firstLayer, "FUNNEL_SHAPE") : null) ?? "FUNNEL").ToUpperInvariant();

        const decimal labelGutter = 160m;
        var availableWidth = Math.Max(120m, plan.Bounds.Width - Left - Right - labelGutter);
        var center = Left + availableWidth / 2m;
        var labelX = Left + availableWidth + 18m;
        var top = Top + 8m;
        var rowHeight = Math.Max(18m, (plan.Bounds.Height - top - 25m) / Math.Max(1, data.Count));

        // Denominator for TOTAL percent mode
        var totalDenominator = shape == "PYRAMID" && values.Count > 0 ? values[^1] : (values.Count > 0 ? values[0] : 1m);
        if (totalDenominator <= 0m) totalDenominator = 1m;

        builder.AppendLine($"<g class='plot-funnel' data-shape='{Esc(shape.ToLowerInvariant())}' data-percent-mode='{Esc(percentMode.ToLowerInvariant())}'>");

        for (var index = 0; index < data.Count; index++)
        {
            var currentWidth = availableWidth * values[index] / maximum;
            decimal topWidth;
            decimal bottomWidth;

            if (shape == "PYRAMID")
            {
                topWidth = index > 0 ? availableWidth * values[index - 1] / maximum : currentWidth * 0.28m;
                bottomWidth = currentWidth;
            }
            else
            {
                topWidth = currentWidth;
                bottomWidth = index + 1 < values.Count ? availableWidth * values[index + 1] / maximum : currentWidth * 0.72m;
            }

            var y1 = top + index * rowHeight;
            var y2 = y1 + rowHeight - 2m;
            var color = plan.Palette.ElementAtOrDefault(index)?.Color ?? DefaultColor(index);
            var points = $"{N(center - topWidth / 2m)},{N(y1)} {N(center + topWidth / 2m)},{N(y1)} {N(center + bottomWidth / 2m)},{N(y2)} {N(center - bottomWidth / 2m)},{N(y2)}";
            var label = DisplayChannel(data[index], FieldChannel.X) ?? $"Stage {index + 1}";

            decimal pct;
            if (percentMode == "TOTAL")
            {
                pct = Math.Round(values[index] / totalDenominator * 100m, 1);
            }
            else // STEP
            {
                if (index == 0)
                {
                    pct = 100m;
                }
                else
                {
                    var prevVal = values[index - 1];
                    pct = prevVal > 0m ? Math.Round(values[index] / prevVal * 100m, 1) : 0m;
                }
            }

            var pctStr = $"{pct.ToString("0.#", CultureInfo.InvariantCulture)}%";
            var tooltip = showPercent ? $"{Esc(label)}: {N(values[index])} ({pctStr})" : $"{Esc(label)}: {N(values[index])}";

            builder.AppendLine($"<polygon points='{points}' fill='{Esc(color)}' data-row-index='{data[index].RowIndex}' data-percent='{N(pct)}'><title>{tooltip}</title></polygon>");

            var midY = y1 + rowHeight / 2m;
            var rightEdge = center + (topWidth + bottomWidth) / 4m;
            builder.AppendLine($"<path d='M {N(rightEdge + 3m)} {N(midY)} H {N(labelX - 6m)}' fill='none' stroke='#9ca3af' stroke-width='1'/>");

            string fullLabel;
            if (showValues && showPercent)
            {
                fullLabel = $"{label} · {N(values[index])} ({pctStr})";
            }
            else if (showValues)
            {
                fullLabel = $"{label} · {N(values[index])}";
            }
            else if (showPercent)
            {
                fullLabel = $"{label} · {pctStr}";
            }
            else
            {
                fullLabel = label;
            }

            var dlFontSize = ClampedDataLabelFontSize(Style(plan, "DATA_LABELS:FONT_SIZE"), 10m);
            if (showValues || showPercent)
            {
                RenderDataLabelBackground(builder, plan, data[index].RowIndex, labelX, midY + 4m, "start", dlFontSize, fullLabel);
            }
            builder.AppendLine($"<text x='{N(labelX)}' y='{N(midY + 4m)}' text-anchor='start' font-size='{N(dlFontSize)}' fill='#374151'>{Esc(fullLabel)}</text>");
        }

        builder.AppendLine("</g>");
    }

    internal static string FormatGaugeValue(decimal value, PlotPlan plan)
    {
        var format = Style(plan, "FORMAT") ?? DataFormat(plan);
        if (string.IsNullOrWhiteSpace(format)) return N(value);
        var normalized = format.Trim().ToUpperInvariant();
        if (normalized.Length >= 2 && normalized[0] is 'N' or 'C' or 'P' &&
            int.TryParse(normalized[1..], NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
        {
            return FormatDataLabel(value, format);
        }
        try
        {
            return value.ToString(format, CultureInfo.InvariantCulture);
        }
        catch
        {
            return FormatDataLabel(value, format);
        }
    }

    private void RenderGauge(StringBuilder builder, PlotPlan plan)
    {
        var datum = plan.Layers.First().Data.FirstOrDefault(item => !item.IsGap);
        if (datum is null) return;
        var value = PlotPlanResolver.Number(Channel(datum, FieldChannel.Radius) ?? ChartValue.Null()) ?? 0m;
        var scale = plan.Scales.FirstOrDefault(item => item.Channel == FieldChannel.Radius);
        var minimum = scale?.Domain.Length > 0 ? PlotPlanResolver.Number(scale.Domain[0]) ?? 0m : 0m;
        var maximum = scale?.Domain.Length > 1 ? PlotPlanResolver.Number(scale.Domain[^1]) ?? 100m : 100m;
        var ratio = maximum <= minimum ? 0m : Math.Clamp((value - minimum) / (maximum - minimum), 0m, 1m);
        var style = (Style(plan, "GAUGE_STYLE") ?? "PROGRESS").Trim().Replace('-', '_').ToUpperInvariant();
        var color = SafePaint(Style(plan, "COLOR"), plan.Palette.FirstOrDefault()?.Color ?? "#5470c6");
        var label = DisplayChannel(datum, FieldChannel.Text);
        var goal = PlotPlanResolver.Number(Channel(datum, FieldChannel.Detail) ?? ChartValue.Null());
        if (!goal.HasValue && decimal.TryParse(Style(plan, "GOAL"), NumberStyles.Number, CultureInfo.InvariantCulture, out var gVal))
            goal = gVal;
        var goalLabel = DisplayChannel(datum, FieldChannel.Low) ?? Style(plan, "GOAL_LABEL") ?? "Goal";

        var goal2 = PlotPlanResolver.Number(Channel(datum, FieldChannel.High) ?? ChartValue.Null());
        if (!goal2.HasValue && decimal.TryParse(Style(plan, "GOAL2"), NumberStyles.Number, CultureInfo.InvariantCulture, out var g2Val))
            goal2 = g2Val;
        var goal2Label = DisplayChannel(datum, FieldChannel.ConfidenceLow) ?? Style(plan, "GOAL2_LABEL") ?? "Goal 2";

        if (style == "BAR")
        {
            RenderGaugeBar(builder, plan, value, ratio, color, label, minimum, maximum, goal, goalLabel, goal2, goal2Label);
            return;
        }
        if (style == "RING")
        {
            RenderGaugeRing(builder, plan, value, ratio, color, label, minimum, maximum, goal, goalLabel, goal2, goal2Label);
            return;
        }

        var cx = plan.Bounds.Width / 2m;
        var semiCircle = style is "SEMI_CIRCLE" or "SEMICIRCLE" or "NEEDLE";
        var cy = semiCircle ? plan.Bounds.Height * .68m : plan.Bounds.Height * .53m;
        var radius = semiCircle
            ? Math.Min(plan.Bounds.Width * .34m, plan.Bounds.Height * .42m)
            : Math.Min(plan.Bounds.Width * .28m, plan.Bounds.Height * .34m);
        var start = semiCircle ? Math.PI : Math.PI * .75d;
        var end = semiCircle ? Math.PI * 2d : Math.PI * 2.25d;
        var valueEnd = start + (end - start) * (double)ratio;
        builder.AppendLine($"<path d='{ArcPath(cx, cy, radius, start, end)}' fill='none' stroke='{Esc(_theme.GridLine)}' stroke-width='24' stroke-linecap='round'/>");
        builder.AppendLine($"<path class='plot-gauge-value' data-gauge-style='{Esc(style)}' d='{ArcPath(cx, cy, radius, start, valueEnd)}' fill='none' stroke='{Esc(color)}' stroke-width='24' stroke-linecap='round'/>");
        if (style == "NEEDLE")
        {
            var needle = PointCoordinates(cx, cy, radius - 14m, valueEnd);
            builder.AppendLine($"<line class='plot-gauge-needle' x1='{N(cx)}' y1='{N(cy)}' x2='{N(needle.X)}' y2='{N(needle.Y)}' stroke='{Esc(_theme.WhiskerStroke)}' stroke-width='3'/><circle cx='{N(cx)}' cy='{N(cy)}' r='6' fill='{Esc(_theme.WhiskerStroke)}'/>");
        }
        if (goal.HasValue)
        {
            var goalRatio = maximum <= minimum ? 0m : Math.Clamp((goal.Value - minimum) / (maximum - minimum), 0m, 1m);
            var goalAngle = start + (end - start) * (double)goalRatio;
            var goalInner = PointCoordinates(cx, cy, radius - 18m, goalAngle);
            var goalOuter = PointCoordinates(cx, cy, radius + 18m, goalAngle);
            builder.AppendLine($"<line class='plot-gauge-goal' x1='{N(goalInner.X)}' y1='{N(goalInner.Y)}' x2='{N(goalOuter.X)}' y2='{N(goalOuter.Y)}' stroke='{Esc(_theme.IsDark ? _theme.TitleColor : "#111827")}' stroke-width='3'><title>{Esc(goalLabel)}: {N(goal.Value)}</title></line>");
        }
        if (goal2.HasValue)
        {
            var goal2Ratio = maximum <= minimum ? 0m : Math.Clamp((goal2.Value - minimum) / (maximum - minimum), 0m, 1m);
            var goal2Angle = start + (end - start) * (double)goal2Ratio;
            var goal2Inner = PointCoordinates(cx, cy, radius - 18m, goal2Angle);
            var goal2Outer = PointCoordinates(cx, cy, radius + 18m, goal2Angle);
            builder.AppendLine($"<line class='plot-gauge-goal plot-gauge-goal2' x1='{N(goal2Inner.X)}' y1='{N(goal2Inner.Y)}' x2='{N(goal2Outer.X)}' y2='{N(goal2Outer.Y)}' stroke='#dc2626' stroke-width='3' stroke-dasharray='4 2'><title>{Esc(goal2Label)}: {N(goal2.Value)}</title></line>");
        }
        var labelPos = (Style(plan, "LABEL_POSITION") ?? Style(plan, "DATA_LABELS:POSITION") ?? "CENTER").Trim().ToUpperInvariant();
        var valueY = labelPos switch
        {
            "BOTTOM" => semiCircle ? cy + 18m : cy + 28m,
            "INSIDE" => semiCircle ? cy - 32m : cy - 10m,
            _ => semiCircle ? cy - 18m : cy + 5m
        };
        var formattedVal = FormatGaugeValue(value, plan);
        builder.AppendLine($"<text class='plot-gauge-value-label' data-label-position='{Esc(labelPos)}' x='{N(cx)}' y='{N(valueY)}' text-anchor='middle' font-size='18' font-weight='bold' fill='{Esc(_theme.TitleColor)}'>{Esc(formattedVal)}</text>");
        if (!string.IsNullOrWhiteSpace(label)) builder.AppendLine($"<text x='{N(cx)}' y='{N(valueY + 18m)}' text-anchor='middle' font-size='10' fill='{Esc(_theme.TextMuted)}'>{Esc(label)}</text>");
        if (semiCircle)
        {
            var minMaxFill = _theme.IsDark ? _theme.TextMuted : "#6b7280";
            builder.AppendLine($"<text x='{N(cx - radius)}' y='{N(cy + 20m)}' text-anchor='middle' font-size='8' fill='{Esc(minMaxFill)}'>{N(minimum)}</text>");
            builder.AppendLine($"<text x='{N(cx + radius)}' y='{N(cy + 20m)}' text-anchor='middle' font-size='8' fill='{Esc(minMaxFill)}'>{N(maximum)}</text>");
        }
    }

    private void RenderGaugeRing(StringBuilder builder, PlotPlan plan, decimal value, decimal ratio, string color,
        string? label, decimal minimum, decimal maximum, decimal? goal, string? goalLabel = null, decimal? goal2 = null, string? goal2Label = null)
    {
        var cx = plan.Bounds.Width / 2m;
        var cy = plan.Bounds.Height * .53m;
        var radius = Math.Min(plan.Bounds.Width, plan.Bounds.Height) * .31m;
        var circumference = 2m * (decimal)Math.PI * radius;
        builder.AppendLine($"<circle cx='{N(cx)}' cy='{N(cy)}' r='{N(radius)}' fill='none' stroke='{Esc(_theme.GridLine)}' stroke-width='24'/>");
        builder.AppendLine($"<circle class='plot-gauge-value' data-gauge-style='RING' cx='{N(cx)}' cy='{N(cy)}' r='{N(radius)}' fill='none' stroke='{Esc(color)}' stroke-width='24' stroke-linecap='round' stroke-dasharray='{N(circumference * ratio)} {N(circumference)}' transform='rotate(-90 {N(cx)} {N(cy)})'/>");
        if (goal.HasValue)
        {
            var goalRatio = maximum <= minimum ? 0m : Math.Clamp((goal.Value - minimum) / (maximum - minimum), 0m, 1m);
            var goalPoint = PointCoordinates(cx, cy, radius, -Math.PI / 2d + 2d * Math.PI * (double)goalRatio);
            builder.AppendLine($"<circle class='plot-gauge-goal' cx='{N(goalPoint.X)}' cy='{N(goalPoint.Y)}' r='4' fill='{Esc(_theme.IsDark ? _theme.TitleColor : "#111827")}'><title>{Esc(goalLabel ?? "Goal")}: {N(goal.Value)}</title></circle>");
        }
        if (goal2.HasValue)
        {
            var goal2Ratio = maximum <= minimum ? 0m : Math.Clamp((goal2.Value - minimum) / (maximum - minimum), 0m, 1m);
            var goal2Point = PointCoordinates(cx, cy, radius, -Math.PI / 2d + 2d * Math.PI * (double)goal2Ratio);
            builder.AppendLine($"<circle class='plot-gauge-goal plot-gauge-goal2' cx='{N(goal2Point.X)}' cy='{N(goal2Point.Y)}' r='4' fill='#dc2626'><title>{Esc(goal2Label ?? "Goal 2")}: {N(goal2.Value)}</title></circle>");
        }
        var labelPos = (Style(plan, "LABEL_POSITION") ?? Style(plan, "DATA_LABELS:POSITION") ?? "CENTER").Trim().ToUpperInvariant();
        var valueY = labelPos == "BOTTOM" ? cy + radius + 18m : cy + 5m;
        var formattedVal = FormatGaugeValue(value, plan);
        builder.AppendLine($"<text class='plot-gauge-value-label' data-label-position='{Esc(labelPos)}' x='{N(cx)}' y='{N(valueY)}' text-anchor='middle' font-size='20' font-weight='bold' fill='{Esc(_theme.TitleColor)}'>{Esc(formattedVal)}</text>");
        if (!string.IsNullOrWhiteSpace(label)) builder.AppendLine($"<text x='{N(cx)}' y='{N(valueY + 18m)}' text-anchor='middle' font-size='10' fill='{Esc(_theme.TextMuted)}'>{Esc(label)}</text>");
    }

    private void RenderGaugeBar(StringBuilder builder, PlotPlan plan, decimal value, decimal ratio, string color,
        string? label, decimal minimum, decimal maximum, decimal? goal, string? goalLabel = null, decimal? goal2 = null, string? goal2Label = null)
    {
        var x = 62m;
        var width = plan.Bounds.Width - 124m;
        var y = plan.Bounds.Height * .48m;
        builder.AppendLine($"<rect x='{N(x)}' y='{N(y)}' width='{N(width)}' height='24' rx='12' fill='{Esc(_theme.GridLine)}'/>");
        builder.AppendLine($"<rect class='plot-gauge-value' data-gauge-style='BAR' x='{N(x)}' y='{N(y)}' width='{N(width * ratio)}' height='24' rx='12' fill='{Esc(color)}'/>");
        if (goal.HasValue)
        {
            var goalRatio = maximum <= minimum ? 0m : Math.Clamp((goal.Value - minimum) / (maximum - minimum), 0m, 1m);
            var goalX = x + width * goalRatio;
            builder.AppendLine($"<line class='plot-gauge-goal' x1='{N(goalX)}' y1='{N(y - 7m)}' x2='{N(goalX)}' y2='{N(y + 31m)}' stroke='{Esc(_theme.IsDark ? _theme.TitleColor : "#111827")}' stroke-width='3'><title>{Esc(goalLabel ?? "Goal")}: {N(goal.Value)}</title></line>");
        }
        if (goal2.HasValue)
        {
            var goal2Ratio = maximum <= minimum ? 0m : Math.Clamp((goal2.Value - minimum) / (maximum - minimum), 0m, 1m);
            var goal2X = x + width * goal2Ratio;
            builder.AppendLine($"<line class='plot-gauge-goal plot-gauge-goal2' x1='{N(goal2X)}' y1='{N(y - 7m)}' x2='{N(goal2X)}' y2='{N(y + 31m)}' stroke='#dc2626' stroke-width='3' stroke-dasharray='4 2'><title>{Esc(goal2Label ?? "Goal 2")}: {N(goal2.Value)}</title></line>");
        }
        var labelPos = (Style(plan, "LABEL_POSITION") ?? Style(plan, "DATA_LABELS:POSITION") ?? "CENTER").Trim().ToUpperInvariant();
        var valueY = labelPos switch
        {
            "BOTTOM" => y + 46m,
            "INSIDE" => y + 17m,
            _ => y - 18m
        };
        var valueColor = labelPos == "INSIDE" ? "#ffffff" : (_theme.IsDark ? _theme.TitleColor : "#333333");
        var formattedVal = FormatGaugeValue(value, plan);
        var minMaxFill = _theme.IsDark ? _theme.TextMuted : "#6b7280";
        builder.AppendLine($"<text class='plot-gauge-value-label' data-label-position='{Esc(labelPos)}' x='{N(plan.Bounds.Width / 2m)}' y='{N(valueY)}' text-anchor='middle' font-size='20' font-weight='bold' fill='{valueColor}'>{Esc(formattedVal)}</text>");
        if (!string.IsNullOrWhiteSpace(label)) builder.AppendLine($"<text x='{N(plan.Bounds.Width / 2m)}' y='{N(y + 52m)}' text-anchor='middle' font-size='10' fill='{Esc(_theme.TextMuted)}'>{Esc(label)}</text>");
        builder.AppendLine($"<text x='{N(x)}' y='{N(y + 42m)}' text-anchor='start' font-size='8' fill='{Esc(minMaxFill)}'>{N(minimum)}</text>");
        builder.AppendLine($"<text x='{N(x + width)}' y='{N(y + 42m)}' text-anchor='end' font-size='8' fill='{Esc(minMaxFill)}'>{N(maximum)}</text>");
    }

    private void RenderHeatMap(StringBuilder builder, PlotPlan plan)
    {
        var layer = plan.Layers.First();
        var xCategories = plan.Scales.FirstOrDefault(scale => scale.Channel == FieldChannel.X)?.Categories ?? [];
        var yCategories = plan.Scales.FirstOrDefault(scale => scale.Channel == FieldChannel.Y)?.Categories ?? [];
        var valueScale = plan.Scales.FirstOrDefault(scale => scale.Channel == FieldChannel.Size);
        if (xCategories.IsDefaultOrEmpty || yCategories.IsDefaultOrEmpty || valueScale is null) return;
        var minimum = PlotPlanResolver.Number(valueScale.Domain[0]) ?? 0m;
        var maximum = PlotPlanResolver.Number(valueScale.Domain[^1]) ?? 1m;
        var plotWidth = plan.Bounds.Width - Left - Right;
        var plotHeight = plan.Bounds.Height - Top - Bottom;
        var cellWidth = plotWidth / xCategories.Length;
        var cellHeight = plotHeight / yCategories.Length;

        // Color resolution
        var range = valueScale.ColorRange;
        var lowColor = SafePaint(range?.Low ?? Style(plan, "COLOR_LOW") ?? Style(plan, "COLOR:low") ?? Style(plan, "COLOR:min"), "#dbeafe");
        var highColor = SafePaint(range?.High ?? Style(plan, "COLOR_HIGH") ?? Style(plan, "COLOR:high") ?? Style(plan, "COLOR:max"), "#1d4ed8");
        var midColor = range?.Mid ?? Style(plan, "COLOR_MID") ?? Style(plan, "COLOR:mid");
        var midpointStr = Style(plan, "MIDPOINT");
        decimal? midpoint = range?.Midpoint;
        if (midpoint is null && !string.IsNullOrWhiteSpace(midpointStr) && decimal.TryParse(midpointStr, NumberStyles.Number, CultureInfo.InvariantCulture, out var mp))
        {
            midpoint = mp;
        }
        var nullColor = SafePaint(range?.NullColor ?? Style(plan, "NULL_COLOR"), "#f1f5f9");
        var isDiverging = (range?.Kind == ColorRangeKind.Diverging) || midColor is not null || midpoint.HasValue;
        if (isDiverging && midColor is null)
        {
            midColor = "#ffffff";
        }

        // Cell border resolution
        var cellBorderOpt = Style(plan, "CELL_BORDER") ?? LayerStyle(layer, "CELL_BORDER");
        var cellBorder = !string.Equals(cellBorderOpt, "OFF", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(cellBorderOpt, "FALSE", StringComparison.OrdinalIgnoreCase);
        var cellBorderColor = Style(plan, "CELL_BORDER_COLOR") ?? LayerStyle(layer, "CELL_BORDER_COLOR");
        var cellBorderWidthStr = Style(plan, "CELL_BORDER_WIDTH") ?? LayerStyle(layer, "CELL_BORDER_WIDTH");
        var borderWidth = decimal.TryParse(cellBorderWidthStr, NumberStyles.Number, CultureInfo.InvariantCulture, out var bw) && bw >= 0m ? bw : 1m;

        var showLabels = IsEnabled(plan.Style, "DATA_LABELS") || IsEnabled(plan.Style, "SHOW_VALUES");

        string GetColor(decimal v)
        {
            var ratio = maximum <= minimum ? 1m : Math.Clamp((v - minimum) / (maximum - minimum), 0m, 1m);
            if (isDiverging && midColor is not null)
            {
                var middle = midpoint.HasValue && maximum > minimum
                    ? Math.Clamp((midpoint.Value - minimum) / (maximum - minimum), 0m, 1m)
                    : 0.5m;
                return ratio <= middle
                    ? InterpolateColor(lowColor, midColor, middle == 0m ? 0m : ratio / middle)
                    : InterpolateColor(midColor, highColor, middle == 1m ? 1m : (ratio - middle) / (1m - middle));
            }
            return InterpolateColor(lowColor, highColor, ratio);
        }

        // Index data cells by coordinate
        var cellMap = new Dictionary<(int X, int Y), (ResolvedDatum Datum, decimal? Value)>();
        foreach (var datum in layer.Data.Where(item => !item.IsGap))
        {
            var x = DisplayChannel(datum, FieldChannel.X);
            var y = DisplayChannel(datum, FieldChannel.Y);
            var xIndex = x is null ? -1 : xCategories.IndexOf(x);
            var yIndex = y is null ? -1 : yCategories.IndexOf(y);
            if (xIndex < 0 || yIndex < 0) continue;
            var value = PlotPlanResolver.Number(Channel(datum, FieldChannel.Size) ?? ChartValue.Null());
            cellMap[(xIndex, yIndex)] = (datum, value);
        }

        var w = cellBorder ? Math.Max(1m, cellWidth - borderWidth) : cellWidth;
        var h = cellBorder ? Math.Max(1m, cellHeight - borderWidth) : cellHeight;
        var strokeAttr = cellBorder && !string.IsNullOrWhiteSpace(cellBorderColor)
            ? $" stroke='{Esc(cellBorderColor)}' stroke-width='{N(borderWidth)}'"
            : string.Empty;

        for (var yIndex = 0; yIndex < yCategories.Length; yIndex++)
        {
            for (var xIndex = 0; xIndex < xCategories.Length; xIndex++)
            {
                var cellX = Left + xIndex * cellWidth;
                var cellY = Top + yIndex * cellHeight;
                var xName = xCategories[xIndex];
                var yName = yCategories[yIndex];

                if (cellMap.TryGetValue((xIndex, yIndex), out var cell) && cell.Value.HasValue)
                {
                    var val = cell.Value.Value;
                    var cellFill = GetColor(val);
                    var datum = cell.Datum;
                    builder.AppendLine($"<rect class='plot-heat-cell' x='{N(cellX)}' y='{N(cellY)}' width='{N(w)}' height='{N(h)}' fill='{Esc(cellFill)}'{strokeAttr} data-row-index='{datum.RowIndex}'><title>{Esc(xName)} / {Esc(yName)}: {N(val)}</title></rect>");
                    if (showLabels)
                    {
                        var valText = N(val);
                        var dlFontSize = FontSize(Style(plan, "DATA_LABELS:FONT_SIZE"));
                        RenderDataLabelBackground(builder, plan, datum.RowIndex, cellX + cellWidth / 2m, cellY + cellHeight / 2m + 4m, "middle", dlFontSize, valText);
                        var ratio = maximum <= minimum ? 1m : Math.Clamp((val - minimum) / (maximum - minimum), 0m, 1m);
                        builder.AppendLine($"<text class='plot-data-label' x='{N(cellX + cellWidth / 2m)}' y='{N(cellY + cellHeight / 2m + 4m)}' text-anchor='middle' font-size='{N(dlFontSize)}' fill='{(ratio > .55m ? "white" : "#1f2937")}'>{valText}</text>");
                    }
                }
                else
                {
                    var rowIndexAttr = cell.Datum is not null ? $" data-row-index='{cell.Datum.RowIndex}'" : string.Empty;
                    builder.AppendLine($"<rect class='plot-heat-cell plot-heat-cell-null' x='{N(cellX)}' y='{N(cellY)}' width='{N(w)}' height='{N(h)}' fill='{Esc(nullColor)}'{strokeAttr}{rowIndexAttr}><title>{Esc(xName)} / {Esc(yName)}: (null)</title></rect>");
                }
            }
        }

        for (var index = 0; index < xCategories.Length; index++)
            builder.AppendLine($"<text x='{N(Left + (index + .5m) * cellWidth)}' y='{N(Top + plotHeight + 16m)}' text-anchor='middle' font-size='9' fill='#666'>{Esc(Truncate(xCategories[index], 12))}</text>");
        for (var index = 0; index < yCategories.Length; index++)
            builder.AppendLine($"<text x='{N(Left - 6m)}' y='{N(Top + (index + .5m) * cellHeight + 4m)}' text-anchor='end' font-size='9' fill='#666'>{Esc(Truncate(yCategories[index], 12))}</text>");
    }

    private void RenderBoxPlot(StringBuilder builder, PlotPlan plan)
    {
        var layer = plan.Layers.First();
        var plotWidth = plan.Bounds.Width - Left - Right;
        var plotHeight = plan.Bounds.Height - Top - Bottom;

        var isHorizontal = plan.Coordinate?.Kind == CoordinateKind.TransposedCartesian
            || string.Equals(Style(plan, "ORIENTATION"), "HORIZONTAL", StringComparison.OrdinalIgnoreCase)
            || string.Equals(LayerStyle(layer, "orientation"), "horizontal", StringComparison.OrdinalIgnoreCase);

        var notchedOpt = Style(plan, "NOTCHED") ?? LayerStyle(layer, "notched");
        var isNotched = string.Equals(notchedOpt, "ON", StringComparison.OrdinalIgnoreCase)
            || string.Equals(notchedOpt, "TRUE", StringComparison.OrdinalIgnoreCase)
            || notchedOpt == "1";

        var showMeanOpt = Style(plan, "SHOW_MEAN") ?? LayerStyle(layer, "show_mean");
        var showMean = string.Equals(showMeanOpt, "ON", StringComparison.OrdinalIgnoreCase)
            || string.Equals(showMeanOpt, "TRUE", StringComparison.OrdinalIgnoreCase)
            || showMeanOpt == "1";

        var showViolinOpt = Style(plan, "SHOW_VIOLIN") ?? Style(plan, "VIOLIN") ?? LayerStyle(layer, "show_violin") ?? LayerStyle(layer, "violin");
        var boxStyleOpt = (Style(plan, "BOX_STYLE") ?? LayerStyle(layer, "box_style") ?? "BOX").ToUpperInvariant();
        var showViolin = string.Equals(showViolinOpt, "ON", StringComparison.OrdinalIgnoreCase)
            || string.Equals(showViolinOpt, "TRUE", StringComparison.OrdinalIgnoreCase)
            || showViolinOpt == "1"
            || boxStyleOpt is "VIOLIN" or "BOTH";
        var showBox = boxStyleOpt is not "VIOLIN";

        var meanColor = SafePaint(Style(plan, "MEAN_COLOR") ?? LayerStyle(layer, "mean_color"), "#dc2626");
        var violinColor = SafePaint(Style(plan, "VIOLIN_COLOR") ?? LayerStyle(layer, "violin_color"), "#93c5fd");

        if (isHorizontal)
        {
            var catScale = plan.Scales.FirstOrDefault(item => item.Categories.Length > 0)
                ?? plan.Scales.First(item => item.Channel == FieldChannel.X);
            var valueScale = plan.Scales.FirstOrDefault(item => item != catScale && item.Categories.Length == 0)
                ?? plan.Scales.FirstOrDefault(item => item.Channel == FieldChannel.Y)
                ?? plan.Scales.First();
            var categories = catScale.Categories;
            var slot = plotHeight / Math.Max(1, categories.Length);

            builder.AppendLine($"<line x1='{N(Left)}' y1='{N(Top)}' x2='{N(Left)}' y2='{N(Top + plotHeight)}' stroke='#bbb'/><line x1='{N(Left)}' y1='{N(Top + plotHeight)}' x2='{N(Left + plotWidth)}' y2='{N(Top + plotHeight)}' stroke='#bbb'/>");
            foreach (var tick in valueScale.Ticks)
            {
                var x = MapHorizontal(PlotPlanResolver.Number(tick.Value) ?? 0m, valueScale, plotWidth);
                builder.AppendLine($"<line x1='{N(x)}' y1='{N(Top)}' x2='{N(x)}' y2='{N(Top + plotHeight)}' stroke='#e5e7eb'/><text x='{N(x)}' y='{N(Top + plotHeight + 14m)}' text-anchor='middle' font-size='9' fill='#666'>{Esc(tick.Label)}</text>");
            }

            foreach (var datum in layer.Data)
            {
                var low = Numeric(datum, FieldChannel.Low); var q1 = Numeric(datum, FieldChannel.Q1);
                var median = Numeric(datum, FieldChannel.Median); var q3 = Numeric(datum, FieldChannel.Q3); var high = Numeric(datum, FieldChannel.High);
                var mean = Numeric(datum, FieldChannel.Mean);
                if (low is null || q1 is null || median is null || q3 is null || high is null) continue;
                var category = DisplayChannel(datum, FieldChannel.X) ?? DisplayChannel(datum, FieldChannel.Text);
                var categoryIndex = category is null ? -1 : categories.IndexOf(category);
                if (categoryIndex < 0) continue;
                var y = Top + slot * (categoryIndex + .5m);
                var boxHeight = slot * .48m;
                var lowX = MapHorizontal(low.Value, valueScale, plotWidth);
                var q1X = MapHorizontal(q1.Value, valueScale, plotWidth);
                var medianX = MapHorizontal(median.Value, valueScale, plotWidth);
                var q3X = MapHorizontal(q3.Value, valueScale, plotWidth);
                var highX = MapHorizontal(high.Value, valueScale, plotWidth);
                var boxColor = SafePaint(Style(plan, "COLOR:" + category), "#93c5fd");
                var borderColor = SafePaint(Style(plan, "COLOR:" + category), "#2563eb");

                builder.AppendLine($"<g data-row-index='{datum.RowIndex}'><title>{Esc(category!)}: {N(low.Value)}, {N(q1.Value)}, {N(median.Value)}, {N(q3.Value)}, {N(high.Value)}</title>");

                if (showViolin)
                {
                    var hViolin = boxHeight * 1.35m;
                    builder.AppendLine($"<path class='plot-violin' d='M {N(lowX)} {N(y)} C {N(q1X)} {N(y - hViolin / 2m)} {N(q3X)} {N(y - hViolin / 2m)} {N(highX)} {N(y)} C {N(q3X)} {N(y + hViolin / 2m)} {N(q1X)} {N(y + hViolin / 2m)} {N(lowX)} {N(y)} Z' fill='{Esc(violinColor)}' fill-opacity='.3' stroke='{Esc(borderColor)}' stroke-dasharray='2 2'/>");
                }

                if (showBox)
                {
                    builder.AppendLine($"<line x1='{N(lowX)}' y1='{N(y)}' x2='{N(highX)}' y2='{N(y)}' stroke='#374151'/>");
                    builder.AppendLine($"<line x1='{N(highX)}' y1='{N(y - boxHeight / 4m)}' x2='{N(highX)}' y2='{N(y + boxHeight / 4m)}' stroke='#374151'/>");
                    builder.AppendLine($"<line x1='{N(lowX)}' y1='{N(y - boxHeight / 4m)}' x2='{N(lowX)}' y2='{N(y + boxHeight / 4m)}' stroke='#374151'/>");

                    if (isNotched)
                    {
                        var iqr = Math.Max(0.01m, q3.Value - q1.Value);
                        var notch = 1.58m * iqr / 3m;
                        var notchLowVal = Math.Max(q1.Value, median.Value - notch);
                        var notchHighVal = Math.Min(q3.Value, median.Value + notch);
                        var notchLowX = MapHorizontal(notchLowVal, valueScale, plotWidth);
                        var notchHighX = MapHorizontal(notchHighVal, valueScale, plotWidth);
                        var hNotch = boxHeight * .6m;

                        builder.AppendLine($"<path class='plot-boxplot-box' d='M {N(q1X)} {N(y - boxHeight / 2m)} L {N(notchLowX)} {N(y - boxHeight / 2m)} L {N(medianX)} {N(y - hNotch / 2m)} L {N(notchHighX)} {N(y - boxHeight / 2m)} L {N(q3X)} {N(y - boxHeight / 2m)} L {N(q3X)} {N(y + boxHeight / 2m)} L {N(notchHighX)} {N(y + boxHeight / 2m)} L {N(medianX)} {N(y + hNotch / 2m)} L {N(notchLowX)} {N(y + boxHeight / 2m)} L {N(q1X)} {N(y + boxHeight / 2m)} Z' fill='{Esc(boxColor)}' stroke='{Esc(borderColor)}' data-notched='true'/>");
                        builder.AppendLine($"<line x1='{N(medianX)}' y1='{N(y - hNotch / 2m)}' x2='{N(medianX)}' y2='{N(y + hNotch / 2m)}' stroke='#1e3a8a' stroke-width='2'/>");
                    }
                    else
                    {
                        var bX = Math.Min(q1X, q3X);
                        var bW = Math.Max(1m, Math.Abs(q3X - q1X));
                        builder.AppendLine($"<rect class='plot-boxplot-box' x='{N(bX)}' y='{N(y - boxHeight / 2m)}' width='{N(bW)}' height='{N(boxHeight)}' fill='{Esc(boxColor)}' stroke='{Esc(borderColor)}'/>");
                        builder.AppendLine($"<line x1='{N(medianX)}' y1='{N(y - boxHeight / 2m)}' x2='{N(medianX)}' y2='{N(y + boxHeight / 2m)}' stroke='#1e3a8a' stroke-width='2'/>");
                    }
                }

                if (showMean && mean.HasValue)
                {
                    var meanX = MapHorizontal(mean.Value, valueScale, plotWidth);
                    builder.AppendLine($"<polygon class='plot-boxplot-mean' points='{N(meanX)},{N(y - 4m)} {N(meanX + 4m)},{N(y)} {N(meanX)},{N(y + 4m)} {N(meanX - 4m)},{N(y)}' fill='{Esc(meanColor)}' stroke='#ffffff' stroke-width='1' data-mean='{N(mean.Value)}'><title>Mean: {N(mean.Value)}</title></polygon>");
                }

                builder.AppendLine("</g>");
                builder.AppendLine($"<text x='{N(Left - 6m)}' y='{N(y + 3m)}' text-anchor='end' font-size='9' fill='#666'>{Esc(Truncate(category!, 12))}</text>");
            }
        }
        else
        {
            var scale = plan.Scales.First(item => item.Channel == FieldChannel.Y);
            var categories = plan.Scales.First(item => item.Channel == FieldChannel.X).Categories;
            var slot = plotWidth / Math.Max(1, categories.Length);

            builder.AppendLine($"<line x1='{N(Left)}' y1='{N(Top)}' x2='{N(Left)}' y2='{N(Top + plotHeight)}' stroke='#bbb'/><line x1='{N(Left)}' y1='{N(Top + plotHeight)}' x2='{N(Left + plotWidth)}' y2='{N(Top + plotHeight)}' stroke='#bbb'/>");
            foreach (var tick in scale.Ticks)
            {
                var y = MapY(PlotPlanResolver.Number(tick.Value) ?? 0m, scale, plotHeight);
                builder.AppendLine($"<line x1='{N(Left)}' y1='{N(y)}' x2='{N(Left + plotWidth)}' y2='{N(y)}' stroke='#e5e7eb'/><text x='{N(Left - 6m)}' y='{N(y + 4m)}' text-anchor='end' font-size='9' fill='#666'>{Esc(tick.Label)}</text>");
            }

            foreach (var datum in layer.Data)
            {
                var low = Numeric(datum, FieldChannel.Low); var q1 = Numeric(datum, FieldChannel.Q1);
                var median = Numeric(datum, FieldChannel.Median); var q3 = Numeric(datum, FieldChannel.Q3); var high = Numeric(datum, FieldChannel.High);
                var mean = Numeric(datum, FieldChannel.Mean);
                if (low is null || q1 is null || median is null || q3 is null || high is null) continue;
                var category = DisplayChannel(datum, FieldChannel.X);
                var categoryIndex = category is null ? -1 : categories.IndexOf(category);
                if (categoryIndex < 0) continue;
                var x = Left + slot * (categoryIndex + .5m);
                var boxWidth = slot * .48m;
                var lowY = MapY(low.Value, scale, plotHeight); var q1Y = MapY(q1.Value, scale, plotHeight);
                var medianY = MapY(median.Value, scale, plotHeight); var q3Y = MapY(q3.Value, scale, plotHeight); var highY = MapY(high.Value, scale, plotHeight);
                var boxColor = SafePaint(Style(plan, "COLOR:" + category), "#93c5fd");
                var borderColor = SafePaint(Style(plan, "COLOR:" + category), "#2563eb");

                builder.AppendLine($"<g data-row-index='{datum.RowIndex}'><title>{Esc(category!)}: {N(low.Value)}, {N(q1.Value)}, {N(median.Value)}, {N(q3.Value)}, {N(high.Value)}</title>");

                if (showViolin)
                {
                    var wViolin = boxWidth * 1.35m;
                    builder.AppendLine($"<path class='plot-violin' d='M {N(x)} {N(lowY)} C {N(x - wViolin / 2m)} {N(q1Y)} {N(x - wViolin / 2m)} {N(q3Y)} {N(x)} {N(highY)} C {N(x + wViolin / 2m)} {N(q3Y)} {N(x + wViolin / 2m)} {N(q1Y)} {N(x)} {N(lowY)} Z' fill='{Esc(violinColor)}' fill-opacity='.3' stroke='{Esc(borderColor)}' stroke-dasharray='2 2'/>");
                }

                if (showBox)
                {
                    builder.AppendLine($"<line x1='{N(x)}' y1='{N(highY)}' x2='{N(x)}' y2='{N(lowY)}' stroke='#374151'/>");
                    builder.AppendLine($"<line x1='{N(x - boxWidth / 4m)}' y1='{N(highY)}' x2='{N(x + boxWidth / 4m)}' y2='{N(highY)}' stroke='#374151'/>");
                    builder.AppendLine($"<line x1='{N(x - boxWidth / 4m)}' y1='{N(lowY)}' x2='{N(x + boxWidth / 4m)}' y2='{N(lowY)}' stroke='#374151'/>");

                    if (isNotched)
                    {
                        var iqr = Math.Max(0.01m, q3.Value - q1.Value);
                        var notch = 1.58m * iqr / 3m;
                        var notchLowVal = Math.Max(q1.Value, median.Value - notch);
                        var notchHighVal = Math.Min(q3.Value, median.Value + notch);
                        var notchLowY = MapY(notchLowVal, scale, plotHeight);
                        var notchHighY = MapY(notchHighVal, scale, plotHeight);
                        var wNotch = boxWidth * .6m;

                        builder.AppendLine($"<path class='plot-boxplot-box' d='M {N(x - boxWidth / 2m)} {N(q3Y)} L {N(x + boxWidth / 2m)} {N(q3Y)} L {N(x + boxWidth / 2m)} {N(notchHighY)} L {N(x + wNotch / 2m)} {N(medianY)} L {N(x + boxWidth / 2m)} {N(notchLowY)} L {N(x + boxWidth / 2m)} {N(q1Y)} L {N(x - boxWidth / 2m)} {N(q1Y)} L {N(x - boxWidth / 2m)} {N(notchLowY)} L {N(x - wNotch / 2m)} {N(medianY)} L {N(x - boxWidth / 2m)} {N(notchHighY)} Z' fill='{Esc(boxColor)}' stroke='{Esc(borderColor)}' data-notched='true'/>");
                        builder.AppendLine($"<line x1='{N(x - wNotch / 2m)}' y1='{N(medianY)}' x2='{N(x + wNotch / 2m)}' y2='{N(medianY)}' stroke='#1e3a8a' stroke-width='2'/>");
                    }
                    else
                    {
                        builder.AppendLine($"<rect class='plot-boxplot-box' x='{N(x - boxWidth / 2m)}' y='{N(q3Y)}' width='{N(boxWidth)}' height='{N(Math.Max(1m, q1Y - q3Y))}' fill='{Esc(boxColor)}' stroke='{Esc(borderColor)}'/>");
                        builder.AppendLine($"<line x1='{N(x - boxWidth / 2m)}' y1='{N(medianY)}' x2='{N(x + boxWidth / 2m)}' y2='{N(medianY)}' stroke='#1e3a8a' stroke-width='2'/>");
                    }
                }

                if (showMean && mean.HasValue)
                {
                    var meanY = MapY(mean.Value, scale, plotHeight);
                    builder.AppendLine($"<polygon class='plot-boxplot-mean' points='{N(x)},{N(meanY - 4m)} {N(x + 4m)},{N(meanY)} {N(x)},{N(meanY + 4m)} {N(x - 4m)},{N(meanY)}' fill='{Esc(meanColor)}' stroke='#ffffff' stroke-width='1' data-mean='{N(mean.Value)}'><title>Mean: {N(mean.Value)}</title></polygon>");
                }

                builder.AppendLine("</g>");
                builder.AppendLine($"<text x='{N(x)}' y='{N(Top + plotHeight + 16m)}' text-anchor='middle' font-size='9' fill='#666'>{Esc(Truncate(category!, 12))}</text>");
            }
        }

        var xTitle = plan.Scales.FirstOrDefault(s => s.Channel == FieldChannel.X)?.Title ?? Style(plan, "axis:x:label") ?? Style(plan, "axis:x:title");
        var yTitle = plan.Scales.FirstOrDefault(s => s.Channel == FieldChannel.Y)?.Title ?? Style(plan, "axis:y:label") ?? Style(plan, "axis:y:title");
        if (!string.IsNullOrWhiteSpace(xTitle))
            builder.AppendLine($"<text x='{N(Left + plotWidth / 2m)}' y='{N(plan.Bounds.Height - 8m)}' text-anchor='middle' {AxisTitleFont(plan)}>{Esc(xTitle)}</text>");
        if (!string.IsNullOrWhiteSpace(yTitle))
            builder.AppendLine($"<text x='12' y='{N(Top + plotHeight / 2m)}' text-anchor='middle' {AxisTitleFont(plan)} transform='rotate(-90 12 {N(Top + plotHeight / 2m)})'>{Esc(yTitle)}</text>");
    }

    private void RenderWaterfall(StringBuilder builder, PlotPlan plan)
    {
        var layer = plan.Layers.First();
        var scale = plan.Scales.First(item => item.Channel == FieldChannel.Y);
        var categories = plan.Scales.First(item => item.Channel == FieldChannel.X).Categories;
        var plotWidth = plan.Bounds.Width - Left - Right;
        var plotHeight = plan.Bounds.Height - Top - Bottom;

        var isHorizontal = plan.Coordinate?.Kind == CoordinateKind.TransposedCartesian
            || string.Equals(Style(plan, "ORIENTATION"), "HORIZONTAL", StringComparison.OrdinalIgnoreCase)
            || string.Equals(LayerStyle(layer, "orientation"), "horizontal", StringComparison.OrdinalIgnoreCase);

        var connectorOpt = Style(plan, "CONNECTOR_LINES") ?? LayerStyle(layer, "connector_lines");
        var showConnectors = !string.Equals(connectorOpt, "OFF", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(connectorOpt, "FALSE", StringComparison.OrdinalIgnoreCase);
        var connectorColor = SafePaint(Style(plan, "CONNECTOR_LINE_COLOR") ?? LayerStyle(layer, "connector_line_color"), "#9ca3af");
        var connectorWidth = Style(plan, "CONNECTOR_LINE_WIDTH") ?? LayerStyle(layer, "connector_line_width");
        var strokeWidthAttr = !string.IsNullOrEmpty(connectorWidth) ? $" stroke-width='{Esc(connectorWidth)}'" : "";

        var totalColor = SafePaint(Style(plan, "COLOR_TOTAL") ?? LayerStyle(layer, "color_total"), "#2980b9");
        var subtotalColor = SafePaint(Style(plan, "COLOR_SUBTOTAL") ?? LayerStyle(layer, "color_subtotal"), "#475569");
        var upColor = SafePaint(Style(plan, "COLOR_UP") ?? Style(plan, "COLOR_INCREASE") ?? LayerStyle(layer, "color_up") ?? LayerStyle(layer, "color_increase"), "#27ae60");
        var downColor = SafePaint(Style(plan, "COLOR_DOWN") ?? Style(plan, "COLOR_DECREASE") ?? LayerStyle(layer, "color_down") ?? LayerStyle(layer, "color_decrease"), "#e74c3c");

        if (isHorizontal)
        {
            var slot = plotHeight / Math.Max(1, layer.Data.Length);
            decimal? previousEndX = null;
            for (var index = 0; index < layer.Data.Length; index++)
            {
                var datum = layer.Data[index];
                var start = Numeric(datum, FieldChannel.YStart) ?? Numeric(datum, FieldChannel.XStart);
                var end = Numeric(datum, FieldChannel.YEnd) ?? Numeric(datum, FieldChannel.XEnd);
                if (start is null || end is null) continue;

                var startX = MapHorizontal(start.Value, scale, plotWidth);
                var endX = MapHorizontal(end.Value, scale, plotWidth);
                var y = Top + slot * index + slot * .15m;
                var height = slot * .7m;

                var barType = DisplayChannel(datum, FieldChannel.Text);
                var total = string.Equals(barType, "TOTAL", StringComparison.OrdinalIgnoreCase);
                var subtotal = string.Equals(barType, "SUBTOTAL", StringComparison.OrdinalIgnoreCase);

                if (!total && !subtotal)
                {
                    var totalText = DisplayChannel(datum, FieldChannel.Detail);
                    total = Math.Abs(start.Value) < .000001m && totalText is not null &&
                        (totalText.Equals("true", StringComparison.OrdinalIgnoreCase) || totalText == "1" || totalText.Equals("total", StringComparison.OrdinalIgnoreCase));
                    subtotal = Math.Abs(start.Value) < .000001m && totalText is not null &&
                        (totalText.Equals("subtotal", StringComparison.OrdinalIgnoreCase) || totalText.Equals("sub_total", StringComparison.OrdinalIgnoreCase));
                }

                var color = total ? totalColor : subtotal ? subtotalColor : end.Value >= start.Value ? upColor : downColor;

                if (showConnectors && previousEndX.HasValue)
                {
                    builder.AppendLine($"<line x1='{N(previousEndX.Value)}' y1='{N(y - slot * .15m)}' x2='{N(previousEndX.Value)}' y2='{N(y)}' stroke='{Esc(connectorColor)}'{strokeWidthAttr} stroke-dasharray='3 2'/>");
                }

                var barMinHeightOpt = Style(plan, "BAR_MIN_HEIGHT") ?? LayerStyle(layer, "bar_min_height") ?? LayerStyle(layer, "barMinHeight");
                var barMinHeight = 1m;
                if (barMinHeightOpt is not null && decimal.TryParse(barMinHeightOpt, NumberStyles.Any, CultureInfo.InvariantCulture, out var bmh) && bmh > 1m)
                {
                    barMinHeight = bmh;
                }
                var rawWidth = Math.Abs(startX - endX);
                var barW = Math.Max(barMinHeight, rawWidth);
                var barX = (endX >= startX) ? startX : (startX - barW);
                var catName = index < categories.Length ? categories[index] : $"Item {index + 1}";

                builder.AppendLine($"<rect x='{N(barX)}' y='{N(y)}' width='{N(barW)}' height='{N(height)}' fill='{color}' data-row-index='{datum.RowIndex}'><title>{Esc(catName)}: {N(end.Value - start.Value)}</title></rect>");
                builder.AppendLine($"<text x='{N(Left - 6m)}' y='{N(y + height / 2m + 3m)}' text-anchor='end' font-size='9' fill='#666'>{Esc(Truncate(catName, 12))}</text>");

                previousEndX = endX;
            }
        }
        else
        {
            var slot = plotWidth / Math.Max(1, layer.Data.Length);
            decimal? previousEndY = null;
            for (var index = 0; index < layer.Data.Length; index++)
            {
                var datum = layer.Data[index];
                var start = Numeric(datum, FieldChannel.YStart); var end = Numeric(datum, FieldChannel.YEnd);
                if (start is null || end is null) continue;
                var startY = MapY(start.Value, scale, plotHeight); var endY = MapY(end.Value, scale, plotHeight);
                var x = Left + slot * index + slot * .15m; var width = slot * .7m;

                var barType = DisplayChannel(datum, FieldChannel.Text);
                var total = string.Equals(barType, "TOTAL", StringComparison.OrdinalIgnoreCase);
                var subtotal = string.Equals(barType, "SUBTOTAL", StringComparison.OrdinalIgnoreCase);

                if (!total && !subtotal)
                {
                    var totalText = DisplayChannel(datum, FieldChannel.Detail);
                    total = Math.Abs(start.Value) < .000001m && totalText is not null &&
                        (totalText.Equals("true", StringComparison.OrdinalIgnoreCase) || totalText == "1" || totalText.Equals("total", StringComparison.OrdinalIgnoreCase));
                    subtotal = Math.Abs(start.Value) < .000001m && totalText is not null &&
                        (totalText.Equals("subtotal", StringComparison.OrdinalIgnoreCase) || totalText.Equals("sub_total", StringComparison.OrdinalIgnoreCase));
                }

                var color = total ? totalColor : subtotal ? subtotalColor : end.Value >= start.Value ? upColor : downColor;

                if (showConnectors && previousEndY.HasValue)
                {
                    builder.AppendLine($"<line x1='{N(x - slot * .15m)}' y1='{N(previousEndY.Value)}' x2='{N(x)}' y2='{N(previousEndY.Value)}' stroke='{Esc(connectorColor)}'{strokeWidthAttr} stroke-dasharray='3 2'/>");
                }

                var barMinHeightOpt = Style(plan, "BAR_MIN_HEIGHT") ?? LayerStyle(layer, "bar_min_height") ?? LayerStyle(layer, "barMinHeight");
                var barMinHeight = 1m;
                if (barMinHeightOpt is not null && decimal.TryParse(barMinHeightOpt, NumberStyles.Any, CultureInfo.InvariantCulture, out var bmh) && bmh > 1m)
                {
                    barMinHeight = bmh;
                }
                var rawHeight = Math.Abs(startY - endY);
                var barHeight = Math.Max(barMinHeight, rawHeight);
                var barY = (endY <= startY) ? (startY - barHeight) : startY;
                builder.AppendLine($"<rect x='{N(x)}' y='{N(barY)}' width='{N(width)}' height='{N(barHeight)}' fill='{color}' data-row-index='{datum.RowIndex}'><title>{Esc(categories[index])}: {N(end.Value - start.Value)}</title></rect>");
                builder.AppendLine($"<text x='{N(x + width / 2m)}' y='{N(Top + plotHeight + 16m)}' text-anchor='middle' font-size='9' fill='#666'>{Esc(Truncate(categories[index], 10))}</text>");
                previousEndY = endY;
            }
        }
    }

    private void RenderCandlestick(StringBuilder builder, PlotPlan plan)
    {
        var candleLayer = plan.Layers.FirstOrDefault(l => IsCandlestickLayer(l)) ?? plan.Layers.First();
        var volumeLayer = plan.Layers.FirstOrDefault(l => l.Id == "volume" || l.Style.Any(s => s.Name == "volumeLayer"));
        var scale = plan.Scales.First(item => item.Channel == FieldChannel.Y);
        var xScale = plan.Scales.First(item => item.Channel == FieldChannel.X);
        var categories = xScale.Categories;
        var plotWidth = plan.Bounds.Width - Left - Right;
        var plotHeight = plan.Bounds.Height - Top - Bottom;

        // Grid lines and Y axis ticks
        foreach (var tick in scale.Ticks)
        {
            var y = MapY(PlotPlanResolver.Number(tick.Value) ?? 0m, scale, plotHeight);
            builder.AppendLine($"<line x1='{N(Left)}' y1='{N(y)}' x2='{N(Left + plotWidth)}' y2='{N(y)}' stroke='#e5e7eb'/><text x='{N(Left - 6m)}' y='{N(y + 4m)}' text-anchor='end' font-size='9' fill='#666'>{Esc(tick.Label)}</text>");
        }

        // Reference bands (if any)
        foreach (var bandLayer in plan.Layers.Where(l => LayerStyle(l, "overlayType") == "ReferenceBand"))
        {
            var lowStr = LayerStyle(bandLayer, "low");
            var highStr = LayerStyle(bandLayer, "high");
            var bandColor = SafePaint(LayerStyle(bandLayer, "color"), "#94a3b8");
            if (decimal.TryParse(lowStr, NumberStyles.Number, CultureInfo.InvariantCulture, out var bLow) &&
                decimal.TryParse(highStr, NumberStyles.Number, CultureInfo.InvariantCulture, out var bHigh))
            {
                var bLowY = MapY(bLow, scale, plotHeight);
                var bHighY = MapY(bHigh, scale, plotHeight);
                var bTop = Math.Min(bLowY, bHighY);
                var bHeight = Math.Max(1m, Math.Abs(bLowY - bHighY));
                builder.AppendLine($"<rect x='{N(Left)}' y='{N(bTop)}' width='{N(plotWidth)}' height='{N(bHeight)}' fill='{Esc(bandColor)}' fill-opacity='0.2'/>");
            }
        }

        var slot = plotWidth / Math.Max(1, candleLayer.Data.Length);

        // Volume bars (if any)
        if (volumeLayer is not null && volumeLayer.Data.Length > 0)
        {
            var volValues = volumeLayer.Data.Select(d => Numeric(d, FieldChannel.Y2) ?? Numeric(d, FieldChannel.Y) ?? 0m).ToList();
            var maxVol = volValues.DefaultIfEmpty(1m).Max();
            if (maxVol <= 0m) maxVol = 1m;
            var volColor = SafePaint(LayerStyle(volumeLayer, "color") ?? Style(plan, "VOLUME_COLOR"), "#94a3b8");
            var maxVolHeight = plotHeight * 0.28m;

            builder.AppendLine("<g class='plot-volume-bars'>");
            for (var i = 0; i < volumeLayer.Data.Length; i++)
            {
                var vDatum = volumeLayer.Data[i];
                var v = Numeric(vDatum, FieldChannel.Y2) ?? Numeric(vDatum, FieldChannel.Y) ?? 0m;
                var vHeight = (v / maxVol) * maxVolHeight;
                var vx = Left + slot * (i + .5m);
                var vWidth = slot * 0.55m;
                var vy = Top + plotHeight - vHeight;
                builder.AppendLine($"<rect x='{N(vx - vWidth / 2m)}' y='{N(vy)}' width='{N(vWidth)}' height='{N(Math.Max(1m, vHeight))}' fill='{Esc(volColor)}' fill-opacity='0.45' stroke='{Esc(volColor)}' stroke-opacity='0.6' data-row-index='{vDatum.RowIndex}'><title>Volume: {N(v)}</title></rect>");
            }
            builder.AppendLine("</g>");
        }

        // Candlesticks
        var colorUp = SafePaint(Style(plan, "COLOR_UP") ?? LayerStyle(candleLayer, "COLOR_UP"), "#26a69a");
        var colorDown = SafePaint(Style(plan, "COLOR_DOWN") ?? LayerStyle(candleLayer, "COLOR_DOWN"), "#ef5350");
        var wickOverride = Style(plan, "WICK_COLOR") ?? LayerStyle(candleLayer, "WICK_COLOR");
        var wickUp = Style(plan, "WICK_COLOR_UP") ?? LayerStyle(candleLayer, "WICK_COLOR_UP") ?? wickOverride;
        var wickDown = Style(plan, "WICK_COLOR_DOWN") ?? LayerStyle(candleLayer, "WICK_COLOR_DOWN") ?? wickOverride;

        builder.AppendLine("<g class='plot-candlestick'>");
        for (var index = 0; index < candleLayer.Data.Length; index++)
        {
            var datum = candleLayer.Data[index];
            var open = Numeric(datum, FieldChannel.Open); var close = Numeric(datum, FieldChannel.Close);
            var low = Numeric(datum, FieldChannel.Low); var high = Numeric(datum, FieldChannel.High);
            if (open is null || close is null || low is null || high is null) continue;
            var x = Left + slot * (index + .5m); var bodyWidth = slot * .55m;
            var openY = MapY(open.Value, scale, plotHeight); var closeY = MapY(close.Value, scale, plotHeight);
            var lowY = MapY(low.Value, scale, plotHeight); var highY = MapY(high.Value, scale, plotHeight);
            var rising = close.Value >= open.Value;
            var candleColor = rising ? colorUp : colorDown;
            var wickColor = rising ? SafePaint(wickUp, candleColor) : SafePaint(wickDown, candleColor);
            var catName = index < categories.Length ? categories[index] : datum.RowIndex.ToString();
            builder.AppendLine($"<g data-row-index='{datum.RowIndex}'><title>{Esc(catName)}: O {N(open.Value)}, H {N(high.Value)}, L {N(low.Value)}, C {N(close.Value)}</title><line x1='{N(x)}' y1='{N(highY)}' x2='{N(x)}' y2='{N(lowY)}' stroke='{Esc(wickColor)}'/><rect x='{N(x - bodyWidth / 2m)}' y='{N(Math.Min(openY, closeY))}' width='{N(bodyWidth)}' height='{N(Math.Max(1m, Math.Abs(openY - closeY)))}' fill='{Esc(candleColor)}' stroke='{Esc(candleColor)}'/></g>");
            builder.AppendLine($"<text x='{N(x)}' y='{N(Top + plotHeight + 16m)}' text-anchor='middle' font-size='9' fill='#666'>{Esc(Truncate(catName, 10))}</text>");
        }
        builder.AppendLine("</g>");

        // Overlays (Line and Rule overlays)
        foreach (var overlayLayer in plan.Layers)
        {
            if (overlayLayer == candleLayer || overlayLayer == volumeLayer) continue;
            var overlayType = LayerStyle(overlayLayer, "overlayType");
            if (string.IsNullOrEmpty(overlayType) || overlayType == "ReferenceBand") continue;

            if (overlayLayer.Mark == MarkKind.Line)
            {
                var linePoints = new List<string>();
                var lineColor = SafePaint(LayerStyle(overlayLayer, "color"), "#f59e0b");
                var lineDash = DashAttribute(LayerStyle(overlayLayer, "lineStyle"));
                for (var i = 0; i < overlayLayer.Data.Length; i++)
                {
                    var d = overlayLayer.Data[i];
                    var val = Numeric(d, FieldChannel.Y);
                    if (val.HasValue)
                    {
                        var px = Left + slot * (i + .5m);
                        var py = MapY(val.Value, scale, plotHeight);
                        linePoints.Add($"{N(px)},{N(py)}");
                    }
                }
                if (linePoints.Count > 1)
                {
                    builder.AppendLine($"<polyline class='plot-overlay-line' data-overlay-type='{Esc(overlayType)}' points='{string.Join(" ", linePoints)}' fill='none' stroke='{Esc(lineColor)}' stroke-width='2'{lineDash}/>");
                }
            }
            else if (overlayLayer.Mark == MarkKind.Rule)
            {
                var ruleColor = SafePaint(LayerStyle(overlayLayer, "color"), "#ef4444");
                var ruleParam = LayerStyle(overlayLayer, "parameter");
                decimal? ruleVal = null;
                if (decimal.TryParse(ruleParam, NumberStyles.Number, CultureInfo.InvariantCulture, out var rv))
                    ruleVal = rv;
                else if (overlayLayer.Data.Length > 0)
                    ruleVal = Numeric(overlayLayer.Data[0], FieldChannel.Y);

                if (ruleVal.HasValue)
                {
                    var ry = MapY(ruleVal.Value, scale, plotHeight);
                    var ruleLabel = LayerStyle(overlayLayer, "label") ?? "";
                    var ruleDash = DashAttribute(LayerStyle(overlayLayer, "lineStyle")) ?? " stroke-dasharray='4 2'";
                    builder.AppendLine($"<line class='plot-reference-line' x1='{N(Left)}' y1='{N(ry)}' x2='{N(Left + plotWidth)}' y2='{N(ry)}' stroke='{Esc(ruleColor)}' stroke-width='1.5'{ruleDash}/>");
                    if (!string.IsNullOrWhiteSpace(ruleLabel))
                    {
                        builder.AppendLine($"<text x='{N(Left + plotWidth - 4m)}' y='{N(ry - 4m)}' text-anchor='end' font-size='9' fill='{Esc(ruleColor)}' font-weight='bold'>{Esc(ruleLabel)}: {N(ruleVal.Value)}</text>");
                    }
                }
            }
        }
    }

    private void RenderGantt(StringBuilder builder, PlotPlan plan)
    {
        var data = plan.Layers.SelectMany(layer => layer.Data).Where(datum => !datum.IsGap)
            .GroupBy(datum => datum.RowIndex).Select(group => group.First()).OrderBy(datum => datum.RowIndex).ToList();
        var xScale = plan.Scales.First(scale => scale.Channel == FieldChannel.X);
        var yCategories = plan.Scales.First(scale => scale.Channel == FieldChannel.Y).Categories;
        var temporal = xScale.Domain.Select(TemporalNumber).Where(value => value.HasValue).Select(value => value!.Value).ToList();
        if (temporal.Count == 0 || yCategories.IsDefaultOrEmpty) return;
        var minimum = temporal.Min(); var maximum = temporal.Max();
        if (maximum <= minimum) maximum = minimum + 1m;
        var plotWidth = plan.Bounds.Width - Left - Right;
        var plotHeight = plan.Bounds.Height - Top - Bottom;

        var layer = plan.Layers.FirstOrDefault();
        var labelPos = layer?.Style.FirstOrDefault(t => t.Name.Equals("LABEL_POSITION", StringComparison.OrdinalIgnoreCase))?.Value?.ToUpperInvariant() ?? "LEFT";
        var todayLineStr = layer?.Style.FirstOrDefault(t => t.Name.Equals("TODAY_LINE", StringComparison.OrdinalIgnoreCase))?.Value;
        var isTodayLine = !string.IsNullOrWhiteSpace(todayLineStr) &&
            (todayLineStr.Equals("ON", StringComparison.OrdinalIgnoreCase) ||
             todayLineStr.Equals("TRUE", StringComparison.OrdinalIgnoreCase) ||
             todayLineStr == "1");
        var todayColor = layer?.Style.FirstOrDefault(t => t.Name.Equals("TODAY_COLOR", StringComparison.OrdinalIgnoreCase))?.Value ?? "#ef4444";
        var todayDateStr = layer?.Style.FirstOrDefault(t => t.Name.Equals("TODAY_DATE", StringComparison.OrdinalIgnoreCase))?.Value;

        var hasGroups = data.Any(datum => !string.IsNullOrWhiteSpace(DisplayChannel(datum, FieldChannel.Row)));
        var tasks = new Dictionary<string, (decimal StartX, decimal EndX, decimal Y)>(StringComparer.OrdinalIgnoreCase);
        builder.AppendLine("<defs><marker id='gantt-arrow' markerWidth='7' markerHeight='7' refX='6' refY='3.5' orient='auto'><path d='M0,0 L7,3.5 L0,7 Z' fill='#6b7280'/></marker></defs>");

        void RenderTask(ResolvedDatum datum, decimal y, decimal rowHeight)
        {
            var label = DisplayChannel(datum, FieldChannel.Y) ?? $"Task {datum.RowIndex + 1}";
            var start = TemporalNumber(Channel(datum, FieldChannel.X));
            var end = TemporalNumber(Channel(datum, FieldChannel.X2));
            if (!start.HasValue || !end.HasValue) return;
            var startX = Left + (start.Value - minimum) / (maximum - minimum) * plotWidth;
            var endX = Left + (end.Value - minimum) / (maximum - minimum) * plotWidth;
            var color = SafePaint(DisplayChannel(datum, FieldChannel.Color), "#5470c6");
            var milestoneFlag = DisplayChannel(datum, FieldChannel.Shape);
            var milestone = !string.IsNullOrWhiteSpace(milestoneFlag) &&
                (milestoneFlag == "1" ||
                 milestoneFlag.Equals("true", StringComparison.OrdinalIgnoreCase) ||
                 milestoneFlag.Equals("yes", StringComparison.OrdinalIgnoreCase) ||
                 milestoneFlag.Equals("on", StringComparison.OrdinalIgnoreCase));

            if (milestone || Math.Abs(endX - startX) < 1m)
            {
                var size = Math.Min(9m, rowHeight * .32m);
                builder.AppendLine($"<path d='M {N(startX)} {N(y - size)} L {N(startX + size)} {N(y)} L {N(startX)} {N(y + size)} L {N(startX - size)} {N(y)} Z' fill='{Esc(color)}' data-row-index='{datum.RowIndex}'><title>{Esc(label)}</title></path>");
            }
            else
            {
                var height = rowHeight * .58m;
                builder.AppendLine($"<rect x='{N(Math.Min(startX, endX))}' y='{N(y - height / 2m)}' width='{N(Math.Max(2m, Math.Abs(endX - startX)))}' height='{N(height)}' rx='2' fill='{Esc(color)}' data-row-index='{datum.RowIndex}'><title>{Esc(label)}: {Esc(DisplayChannel(datum, FieldChannel.X) ?? "")} – {Esc(DisplayChannel(datum, FieldChannel.X2) ?? "")}</title></rect>");
                if (Numeric(datum, FieldChannel.Size) is { } progress)
                    builder.AppendLine($"<rect x='{N(Math.Min(startX, endX))}' y='{N(y - height / 2m)}' width='{N(Math.Max(0m, Math.Abs(endX - startX) * Math.Clamp(progress / 100m, 0m, 1m)))}' height='{N(height)}' rx='2' fill='#111827' fill-opacity='.28'/>");
            }

            if (labelPos != "NONE")
            {
                if (labelPos == "INSIDE" && !milestone && Math.Abs(endX - startX) >= 35m)
                {
                    var minX = Math.Min(startX, endX);
                    builder.AppendLine($"<text x='{N(minX + 6m)}' y='{N(y + 3.5m)}' text-anchor='start' font-size='9' font-weight='500' fill='#ffffff'>{Esc(Truncate(label, 20))}</text>");
                }
                else if (labelPos is "RIGHT" or "INSIDE")
                {
                    var maxX = Math.Max(startX, endX);
                    builder.AppendLine($"<text x='{N(maxX + 6m)}' y='{N(y + 3.5m)}' text-anchor='start' font-size='9' fill='#4b5563'>{Esc(Truncate(label, 16))}</text>");
                }
                else
                {
                    builder.AppendLine($"<text x='{N(Left - 6m)}' y='{N(y + 4m)}' text-anchor='end' font-size='9' fill='#4b5563'>{Esc(Truncate(label, 16))}</text>");
                }
            }

            tasks[label] = (startX, endX, y);
        }

        if (hasGroups)
        {
            var groups = data.GroupBy(d => DisplayChannel(d, FieldChannel.Row) ?? "")
                .Select(g => (Name: g.Key, Items: g.ToList()))
                .ToList();
            int totalSlots = groups.Sum(g => (string.IsNullOrWhiteSpace(g.Name) ? 0 : 1) + g.Items.Count);
            var slot = plotHeight / Math.Max(1, totalSlots);
            decimal currentY = Top;

            foreach (var group in groups)
            {
                if (!string.IsNullOrWhiteSpace(group.Name))
                {
                    var headerHeight = slot * .82m;
                    var headerY = currentY + (slot - headerHeight) / 2m;
                    builder.AppendLine($"<rect x='{N(Left)}' y='{N(headerY)}' width='{N(plotWidth)}' height='{N(headerHeight)}' rx='3' fill='#f1f5f9' stroke='#e2e8f0' stroke-width='1'/>");
                    builder.AppendLine($"<text x='{N(Left + 8m)}' y='{N(headerY + headerHeight / 2m + 3.5m)}' font-size='10' font-weight='bold' fill='#334155'>{Esc(group.Name)}</text>");
                    currentY += slot;
                }

                foreach (var datum in group.Items)
                {
                    var y = currentY + slot * .5m;
                    RenderTask(datum, y, slot);
                    currentY += slot;
                }
            }
        }
        else
        {
            var slot = plotHeight / yCategories.Length;
            foreach (var datum in data)
            {
                var label = DisplayChannel(datum, FieldChannel.Y) ?? $"Task {datum.RowIndex + 1}";
                var row = yCategories.IndexOf(label);
                if (row < 0) continue;
                var y = Top + slot * (row + .5m);
                RenderTask(datum, y, slot);
            }
        }

        if (isTodayLine && !string.IsNullOrWhiteSpace(todayDateStr))
        {
            var todayVal = TemporalNumber(ChartValue.From(todayDateStr));

            if (todayVal.HasValue)
            {
                var todayX = Left + (todayVal.Value - minimum) / (maximum - minimum) * plotWidth;
                if (todayX >= Left && todayX <= Left + plotWidth)
                {
                    builder.AppendLine($"<line x1='{N(todayX)}' y1='{N(Top)}' x2='{N(todayX)}' y2='{N(Top + plotHeight)}' stroke='{Esc(todayColor)}' stroke-width='1.5' stroke-dasharray='4,3'/>");
                    builder.AppendLine($"<text x='{N(todayX)}' y='{N(Top - 4m)}' text-anchor='middle' font-size='9' font-weight='bold' fill='{Esc(todayColor)}'>Today</text>");
                }
            }
        }

        foreach (var datum in data)
        {
            var label = DisplayChannel(datum, FieldChannel.Y);
            var predecessor = DisplayChannel(datum, FieldChannel.Detail);
            if (label is null || predecessor is null || !tasks.TryGetValue(label, out var target) || !tasks.TryGetValue(predecessor, out var source)) continue;
            var elbow = Math.Min(target.StartX - 4m, source.EndX + 12m);
            builder.AppendLine($"<path d='M {N(source.EndX)} {N(source.Y)} L {N(elbow)} {N(source.Y)} L {N(elbow)} {N(target.Y)} L {N(target.StartX)} {N(target.Y)}' fill='none' stroke='#6b7280' stroke-width='1.5' marker-end='url(#gantt-arrow)'/>");
        }
    }

    private void RenderRadar(StringBuilder builder, PlotPlan plan)
    {
        var dimensions = plan.Scales.First(scale => scale.Channel == FieldChannel.Theta).Categories;
        var radiusScale = plan.Scales.First(scale => scale.Channel == FieldChannel.Radius);
        if (dimensions.Length < 3) return;
        var minimum = PlotPlanResolver.Number(radiusScale.Domain[0]) ?? 0m;
        var maximum = PlotPlanResolver.Number(radiusScale.Domain[^1]) ?? 1m;
        var cx = plan.Bounds.Width / 2m; var cy = plan.Bounds.Height / 2m + 10m;
        var outer = Math.Min(plan.Bounds.Width, plan.Bounds.Height) / 2m - 58m;

        var firstLayer = plan.Layers.FirstOrDefault();
        var isIndependentAxes = IsEnabled(plan.Style, "INDEPENDENT_AXES") ||
            (firstLayer is not null && LayerStyle(firstLayer, "INDEPENDENT_AXES")?.ToUpperInvariant() is "ON" or "TRUE" or "1");

        var shape = (Style(plan, "SHAPE") ?? (firstLayer is not null ? LayerStyle(firstLayer, "SHAPE") : null) ?? "POLYGON").ToUpperInvariant();

        var rawOpacity = Style(plan, "FILL_OPACITY") ?? (firstLayer is not null ? LayerStyle(firstLayer, "FILL_OPACITY") : null);
        var fillOpacity = "0.18";
        if (!string.IsNullOrWhiteSpace(rawOpacity) && decimal.TryParse(rawOpacity, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedOpacity))
        {
            fillOpacity = Math.Clamp(parsedOpacity, 0m, 1m).ToString(CultureInfo.InvariantCulture);
        }

        var fillOpt = Style(plan, "FILL") ?? (firstLayer is not null ? LayerStyle(firstLayer, "FILL") : null);
        var isFillOff = fillOpt is not null && (fillOpt.Equals("OFF", StringComparison.OrdinalIgnoreCase) || fillOpt.Equals("FALSE", StringComparison.OrdinalIgnoreCase) || fillOpt == "0");

        // Calculate per-axis domain if INDEPENDENT_AXES is enabled
        var axisScales = new (decimal Min, decimal Max)[dimensions.Length];
        if (isIndependentAxes)
        {
            for (var dimIndex = 0; dimIndex < dimensions.Length; dimIndex++)
            {
                var dimValues = plan.Layers
                    .Select(layer => dimIndex < layer.Data.Length ? Numeric(layer.Data[dimIndex], FieldChannel.Radius) : null)
                    .Where(v => v.HasValue)
                    .Select(v => v!.Value)
                    .ToList();

                var dimMin = dimValues.Count > 0 ? dimValues.Min() : 0m;
                var dimMax = dimValues.Count > 0 ? dimValues.Max() : 1m;

                if (dimMin > 0m) dimMin = 0m;
                if (dimMax <= dimMin) dimMax = dimMin + 1m;

                axisScales[dimIndex] = (dimMin, dimMax);
            }
        }
        else
        {
            for (var dimIndex = 0; dimIndex < dimensions.Length; dimIndex++)
            {
                axisScales[dimIndex] = (minimum, maximum);
            }
        }

        builder.AppendLine($"<g class='plot-radar' data-shape='{Esc(shape.ToLowerInvariant())}' data-independent-axes='{(isIndependentAxes ? "true" : "false")}'>");
        for (var ring = 1; ring <= 4; ring++)
        {
            var ringRadius = outer * ring / 4m;
            if (shape == "CIRCLE")
            {
                builder.AppendLine($"<circle cx='{N(cx)}' cy='{N(cy)}' r='{N(ringRadius)}' fill='none' stroke='{Esc(_theme.RadarRing)}'/>");
            }
            else
            {
                var points = Enumerable.Range(0, dimensions.Length)
                    .Select(index => Point(cx, cy, ringRadius, -Math.PI / 2d + 2d * Math.PI * index / dimensions.Length));
                builder.AppendLine($"<polygon points='{string.Join(" ", points)}' fill='none' stroke='{Esc(_theme.RadarRing)}'/>");
            }
        }
        for (var index = 0; index < dimensions.Length; index++)
        {
            var angle = -Math.PI / 2d + 2d * Math.PI * index / dimensions.Length;
            var edge = PointCoordinates(cx, cy, outer, angle);
            var label = PointCoordinates(cx, cy, outer + 18m, angle);
            builder.AppendLine($"<line x1='{N(cx)}' y1='{N(cy)}' x2='{N(edge.X)}' y2='{N(edge.Y)}' stroke='{Esc(_theme.GridLine)}'/>");
            var axisRangeTitle = isIndependentAxes ? $" [{N(axisScales[index].Min)}..{N(axisScales[index].Max)}]" : "";
            builder.AppendLine($"<text x='{N(label.X)}' y='{N(label.Y + 3m)}' text-anchor='middle' font-size='9' fill='{Esc(_theme.IsDark ? _theme.TextSecondary : "#4b5563")}'><title>{Esc(dimensions[index])}{axisRangeTitle}</title>{Esc(Truncate(dimensions[index], 13))}</text>");
        }
        var showDataLabels = IsEnabled(plan.Style, "DATA_LABELS") || IsEnabled(plan.Style, "SHOW_VALUES");
        var labelFormat = DataFormat(plan);
        var labelColor = SafePaint(Style(plan, "DATA_LABELS:COLOR"), _theme.TitleColor);
        var labelFontSize = FontSize(Style(plan, "DATA_LABELS:FONT_SIZE"));

        foreach (var layer in plan.Layers)
        {
            var points = layer.Data.Select((datum, index) =>
            {
                var (axisMin, axisMax) = index < axisScales.Length ? axisScales[index] : (minimum, maximum);
                var value = Numeric(datum, FieldChannel.Radius) ?? axisMin;
                var ratio = axisMax <= axisMin ? 0m : Math.Clamp((value - axisMin) / (axisMax - axisMin), 0m, 1m);
                return Point(cx, cy, outer * ratio, -Math.PI / 2d + 2d * Math.PI * index / dimensions.Length);
            }).ToArray();
            var color = plan.Palette.FirstOrDefault(item => item.SeriesKey == layer.SeriesKey)?.Color ?? "#5470c6";
            var fillAttr = isFillOff ? "fill='none'" : $"fill='{Esc(color)}' fill-opacity='{Esc(fillOpacity)}'";
            builder.AppendLine($"<polygon points='{string.Join(" ", points)}' {fillAttr} stroke='{Esc(color)}' stroke-width='{LineWidth(layer, "2")}' data-row-index='{layer.Data.FirstOrDefault()?.RowIndex ?? 0}'><title>{Esc(layer.SeriesKey ?? layer.Id)}</title></polygon>");

            if (showDataLabels)
            {
                for (var index = 0; index < layer.Data.Length; index++)
                {
                    var datum = layer.Data[index];
                    var (axisMin, axisMax) = index < axisScales.Length ? axisScales[index] : (minimum, maximum);
                    var value = Numeric(datum, FieldChannel.Radius);
                    if (!value.HasValue) continue;
                    var ratio = axisMax <= axisMin ? 0m : Math.Clamp((value.Value - axisMin) / (axisMax - axisMin), 0m, 1m);
                    var pt = PointCoordinates(cx, cy, outer * ratio, -Math.PI / 2d + 2d * Math.PI * index / dimensions.Length);
                    var formattedText = FormatDataLabel(value.Value, labelFormat);
                    builder.AppendLine($"<text class='plot-data-label plot-radar-data-label' x='{N(pt.X)}' y='{N(pt.Y - 5m)}' text-anchor='middle' font-size='{Esc(labelFontSize.ToString(CultureInfo.InvariantCulture))}' fill='{Esc(labelColor)}'>{Esc(formattedText)}</text>");
                }
            }
        }
        builder.AppendLine("</g>");
        RenderLegend(builder, plan);
    }

    private static decimal? TemporalNumber(ChartValue? value) =>
        value is null ? null : PlotPlanResolver.PositionNumber(value);

    private static decimal? PositionNumber(ChartValue? value) =>
        value is null ? null : PlotPlanResolver.PositionNumber(value);

    private static decimal? Numeric(ResolvedDatum datum, FieldChannel channel) =>
        PlotPlanResolver.Number(Channel(datum, channel) ?? ChartValue.Null());

    private static string ArcPath(decimal cx, decimal cy, decimal radius, double start, double end)
    {
        var first = PointCoordinates(cx, cy, radius, start);
        var last = PointCoordinates(cx, cy, radius, end);
        var large = Math.Abs(end - start) > Math.PI ? 1 : 0;
        var sweep = end >= start ? 1 : 0;
        return $"M {N(first.X)} {N(first.Y)} A {N(radius)} {N(radius)} 0 {large} {sweep} {N(last.X)} {N(last.Y)}";
    }

    private static decimal NormalizePointRadius(decimal? value, decimal minimum, decimal maximum, decimal minRadius = 4m, decimal maxRadius = 22m)
    {
        if (!value.HasValue) return minRadius;
        if (maximum <= minimum) return (minRadius + maxRadius) / 2m;
        return minRadius + ((value.Value - minimum) / (maximum - minimum) * (maxRadius - minRadius));
    }

    private void RenderRule(StringBuilder builder, ResolvedMarkLayer layer, in CartesianPlotArea area,
        ResolvedScale? xScale, ResolvedScale? yScale, ICollection<OverlayLabel> overlayLabels, bool transposedAspect = false)
    {
        var xVal = layer.Data.Select(datum => Channel(datum, FieldChannel.X)).FirstOrDefault(item => item is not null && item.Kind != ChartValueKind.Null);
        var yVal = layer.Data.Select(datum => Channel(datum, FieldChannel.Y)).FirstOrDefault(item => item is not null && item.Kind != ChartValueKind.Null);
        var color = SafePaint(LayerStyle(layer, "color") ?? LayerStyle(layer, "fill") ?? LayerStyle(layer, "stroke"), "#888888");
        var label = LayerStyle(layer, "label");
        var strokeWidth = LayerStyle(layer, "stroke_width") ?? LayerStyle(layer, "width") ?? "2";
        var dashAttributes = RuleDashAttributes(layer);

        if (transposedAspect)
        {
            foreach (var datum in PlotPlanResolver.ReferenceRuleData(layer.Data))
            {
                if (PlotPlanResolver.IsRangeRule(datum))
                {
                    if (xScale is null || yScale is null) continue;
                    var startX = PlotPlanResolver.Number(Channel(datum, FieldChannel.XStart) ?? Channel(datum, FieldChannel.X) ?? ChartValue.Null());
                    var endX = PlotPlanResolver.Number(Channel(datum, FieldChannel.XEnd) ?? Channel(datum, FieldChannel.X) ?? ChartValue.Null());
                    var startY = PlotPlanResolver.Number(Channel(datum, FieldChannel.YStart) ?? Channel(datum, FieldChannel.Y) ?? ChartValue.Null());
                    var endY = PlotPlanResolver.Number(Channel(datum, FieldChannel.YEnd) ?? Channel(datum, FieldChannel.Y) ?? ChartValue.Null());
                    if (!startX.HasValue || !endX.HasValue || !startY.HasValue || !endY.HasValue) continue;
                    var ax = MapX(startX.Value, xScale, area) + datum.DisplayOffsetX;
                    var bx = MapX(endX.Value, xScale, area) + datum.DisplayOffsetX;
                    var ay = MapY(startY.Value, yScale, area.Height) + datum.DisplayOffsetY;
                    var by = MapY(endY.Value, yScale, area.Height) + datum.DisplayOffsetY;
                    var description = PlotPlanResolver.CartesianRangeDescription(datum, transposed: true);
                    builder.AppendLine($"<line class='plot-range-rule' data-layer-id='{Esc(layer.Id)}' data-row-index='{datum.RowIndex}' x1='{N(ax)}' y1='{N(ay)}' x2='{N(bx)}' y2='{N(by)}' stroke='{Esc(color)}' stroke-width='{Esc(strokeWidth)}'{dashAttributes}><title>{Esc(label ?? layer.Id)}: {Esc(description ?? "")}</title></line>");
                    if (!string.IsNullOrWhiteSpace(label))
                        builder.AppendLine($"<text class='plot-reference-rule-label' x='{N(bx + 4m)}' y='{N(by - 4m)}' font-size='10' fill='{Esc(color)}'>{Esc(label)}</text>");
                    continue;
                }
                var ruleX = Channel(datum, FieldChannel.X);
                var ruleY = Channel(datum, FieldChannel.Y);
                var vertical = ruleX is not null;
                var raw = vertical ? ruleX : ruleY;
                var scale = vertical ? xScale : yScale;
                var number = raw is null ? null : PlotPlanResolver.Number(raw);
                if (!number.HasValue || scale is null) return;
                var axis = vertical ? "Y" : "X";
                var x1 = vertical ? MapX(number.Value, scale, area) + datum.DisplayOffsetX : area.Left;
                var y1 = vertical ? area.Top : MapY(number.Value, scale, area.Height) + datum.DisplayOffsetY;
                var x2 = vertical ? x1 : area.Right;
                var y2 = vertical ? area.Bottom : y1;
                builder.AppendLine($"<line class='plot-reference-rule' data-layer-id='{Esc(layer.Id)}' data-semantic-axis='{axis}' x1='{N(x1)}' y1='{N(y1)}' x2='{N(x2)}' y2='{N(y2)}' stroke='{Esc(color)}' stroke-width='{Esc(strokeWidth)}'{dashAttributes}><title>{Esc(label ?? layer.Id)}: {axis} = {Esc(PlotPlanResolver.Display(raw!))}</title></line>");
                if (!string.IsNullOrWhiteSpace(label))
                    builder.AppendLine($"<text class='plot-reference-rule-label' x='{N(vertical ? x1 + 4m : area.Right - 4m)}' y='{N(vertical ? area.Top + 12m : y1 - 4m)}' text-anchor='{(vertical ? "start" : "end")}' font-size='10' fill='{Esc(color)}'>{Esc(label)}</text>");
            }
            return;
        }

        var ranged = false;
        for (var index = 0; index < layer.Data.Length; index++)
        {
            var datum = layer.Data[index];
            var yStart = PositionNumber(Channel(datum, FieldChannel.YStart));
            var yEnd = PositionNumber(Channel(datum, FieldChannel.YEnd));
            var xStart = PositionNumber(Channel(datum, FieldChannel.XStart) ?? Channel(datum, FieldChannel.X));
            var xEnd = PositionNumber(Channel(datum, FieldChannel.XEnd) ?? Channel(datum, FieldChannel.X2));
            if (xStart.HasValue && xEnd.HasValue && yStart.HasValue && yEnd.HasValue && xScale is not null && yScale is not null)
            {
                builder.AppendLine($"<line class='plot-range-rule' x1='{N(MapX(xStart.Value, xScale, area))}' y1='{N(MapY(yStart.Value, yScale, area.Height))}' x2='{N(MapX(xEnd.Value, xScale, area))}' y2='{N(MapY(yEnd.Value, yScale, area.Height))}' stroke='{Esc(color)}' stroke-width='{Esc(strokeWidth)}'{dashAttributes} data-row-index='{datum.RowIndex}'/>");
                ranged = true;
                continue;
            }
            if (yStart.HasValue && yEnd.HasValue && yScale is not null)
            {
                var x = CategoryX(index, Math.Max(1, layer.Data.Length), area, xScale);
                builder.AppendLine($"<line class='plot-range-rule' x1='{N(x)}' y1='{N(MapY(yStart.Value, yScale, area.Height))}' x2='{N(x)}' y2='{N(MapY(yEnd.Value, yScale, area.Height))}' stroke='{Esc(color)}' stroke-width='{Esc(strokeWidth)}'{dashAttributes} data-row-index='{datum.RowIndex}'/>");
                ranged = true;
            }
            if (xStart.HasValue && xEnd.HasValue && xScale is not null)
            {
                var y = area.Top + area.Height * (index + .5m) / Math.Max(1, layer.Data.Length);
                builder.AppendLine($"<line class='plot-range-rule' x1='{N(MapX(xStart.Value, xScale, area))}' y1='{N(y)}' x2='{N(MapX(xEnd.Value, xScale, area))}' y2='{N(y)}' stroke='{Esc(color)}' stroke-width='{Esc(strokeWidth)}'{dashAttributes} data-row-index='{datum.RowIndex}'/>");
                ranged = true;
            }
        }
        if (ranged) return;

        var overlayType = LayerStyle(layer, "overlayType");
        var ruleClass = overlayType == "ReferenceLine"
            ? " class='plot-reference-line'"
            : string.Empty;

        if (yVal is not null && yScale is not null)
        {
            var yNum = PlotPlanResolver.Number(yVal);
            if (yNum.HasValue)
            {
                var y = MapY(yNum.Value, yScale, area.Height);
                builder.AppendLine($"<line{ruleClass} x1='{N(area.Left)}' y1='{N(y)}' x2='{N(area.Right)}' y2='{N(y)}' stroke='{Esc(color)}' stroke-width='{Esc(strokeWidth)}'{dashAttributes}/>");
                if (!string.IsNullOrWhiteSpace(label))
                    overlayLabels.Add(new OverlayLabel(area.Right, y, label, color, layer.ZIndex));
            }
        }
        else if (xVal is not null && xScale is not null)
        {
            var xNum = PlotPlanResolver.Number(xVal);
            if (xNum.HasValue)
            {
                var x = MapX(xNum.Value, xScale, area);
                builder.AppendLine($"<line{ruleClass} x1='{N(x)}' y1='{N(area.Top)}' x2='{N(x)}' y2='{N(area.Bottom)}' stroke='{Esc(color)}' stroke-width='{Esc(strokeWidth)}'{dashAttributes}/>");
            }
        }
    }

    private void RenderReferenceBand(StringBuilder builder, ResolvedMarkLayer layer,
        in CartesianPlotArea area, ResolvedScale? scale, ICollection<OverlayLabel> overlayLabels)
    {
        if (scale is null || layer.Data.IsDefaultOrEmpty) return;
        var low = PositionNumber(Channel(layer.Data[0], FieldChannel.YStart));
        var high = PositionNumber(Channel(layer.Data[0], FieldChannel.YEnd));
        if (!low.HasValue || !high.HasValue) return;
        var firstY = MapY(low.Value, scale, area.Height);
        var secondY = MapY(high.Value, scale, area.Height);
        var top = Math.Min(firstY, secondY);
        var height = Math.Max(1m, Math.Abs(secondY - firstY));
        var color = SafePaint(LayerStyle(layer, "color"), "#94a3b8");
        builder.AppendLine($"<rect class='plot-reference-band' x='{N(area.Left)}' y='{N(top)}' width='{N(area.Width)}' height='{N(height)}' fill='{Esc(color)}' fill-opacity='.18'><title>{N(low.Value)} to {N(high.Value)}</title></rect>");
        var label = LayerStyle(layer, "label");
        if (!string.IsNullOrWhiteSpace(label))
            overlayLabels.Add(new OverlayLabel(area.Right, top + height / 2m, label, color, layer.ZIndex));
    }

    private void RenderTransposedReferenceBand(StringBuilder builder, ResolvedMarkLayer layer,
        ResolvedScale scale, decimal plotWidth, decimal plotHeight, ICollection<OverlayLabel> overlayLabels)
    {
        if (layer.Data.IsDefaultOrEmpty) return;
        var low = PositionNumber(Channel(layer.Data[0], FieldChannel.YStart));
        var high = PositionNumber(Channel(layer.Data[0], FieldChannel.YEnd));
        if (!low.HasValue || !high.HasValue) return;
        var firstX = MapHorizontal(low.Value, scale, plotWidth);
        var secondX = MapHorizontal(high.Value, scale, plotWidth);
        var left = Math.Min(firstX, secondX);
        var width = Math.Max(1m, Math.Abs(secondX - firstX));
        var color = SafePaint(LayerStyle(layer, "color"), "#94a3b8");
        builder.AppendLine($"<rect class='plot-reference-band' x='{N(left)}' y='{N(Top)}' width='{N(width)}' height='{N(plotHeight)}' fill='{Esc(color)}' fill-opacity='.18'><title>{N(low.Value)} to {N(high.Value)}</title></rect>");
        var label = LayerStyle(layer, "label");
        if (!string.IsNullOrWhiteSpace(label))
            overlayLabels.Add(new OverlayLabel(secondX, Top + 15m, label, color, layer.ZIndex));
    }

    private sealed record PositionedSideLabel(
        string Kind,
        string SeriesKey,
        string FullLabel,
        decimal EndpointX,
        decimal EndpointY,
        string Color,
        int Order,
        decimal PreferredY,
        decimal TargetY
    );

    private void RenderSideLabels(
        StringBuilder builder,
        CartesianPlotArea area,
        IReadOnlyCollection<OverlayLabel> overlayLabels,
        IReadOnlyCollection<SeriesLabelPlacement> seriesLabels,
        decimal sideLabelsGutter,
        decimal sideLabelsRight)
    {
        var areaTop = area.Top;
        var areaBottom = area.Bottom;
        var areaLeft = area.Left;

        var startLabels = seriesLabels.Where(s => s.PreferredSide == "START")
            .OrderBy(s => s.EndpointY)
            .ThenBy(s => s.Order)
            .ToList();

        if (startLabels.Count > 0)
        {
            const decimal lineHeight = 18m;
            var positionedStart = startLabels
                .Select(s => (Placement: s, Y: Math.Clamp(s.EndpointY, areaTop + 10m, areaBottom - 4m)))
                .ToList();
            for (var i = 1; i < positionedStart.Count; i++)
            {
                if (positionedStart[i].Y < positionedStart[i - 1].Y + lineHeight)
                    positionedStart[i] = (positionedStart[i].Placement, positionedStart[i - 1].Y + lineHeight);
            }
            var overflowStart = positionedStart[^1].Y - (areaBottom - 4m);
            if (overflowStart > 0m)
            {
                for (var i = 0; i < positionedStart.Count; i++)
                    positionedStart[i] = (positionedStart[i].Placement, positionedStart[i].Y - overflowStart);
            }

            foreach (var placed in positionedStart)
            {
                var item = placed.Placement;
                var y = placed.Y;
                const decimal charWidth = 6.0m;
                var labelX = item.EndpointX - 7m;
                var availableWidth = Math.Max(20m, labelX - 2m);
                var fullWidth = item.FullLabel.Length * charWidth;
                string displayText;
                decimal textWidth;
                if (fullWidth <= availableWidth)
                {
                    displayText = item.FullLabel;
                    textWidth = fullWidth;
                }
                else
                {
                    var maxChars = Math.Max(3, (int)((availableWidth - 8m) / charWidth));
                    displayText = item.FullLabel.Length > maxChars ? item.FullLabel[..maxChars] + "…" : item.FullLabel;
                    textWidth = Math.Min(availableWidth, displayText.Length * charWidth);
                }
                var x = Math.Max(2m + textWidth, labelX);
                if (x >= item.EndpointX) x = item.EndpointX - 2m;
                builder.AppendLine($"<text class='plot-series-label' data-series='{Esc(item.SeriesKey)}' data-series-label='{Esc(item.FullLabel)}' title='{Esc(item.FullLabel)}' x='{N(x)}' y='{N(y + 3m)}' text-anchor='end' font-size='9' font-weight='600' fill='{Esc(item.Color)}'>{Esc(displayText)}</text>");
            }
        }

        var rightItems = new List<PositionedSideLabel>();
        foreach (var ol in overlayLabels)
        {
            rightItems.Add(new PositionedSideLabel(
                "Overlay",
                string.Empty,
                ol.Text,
                ol.EndpointX,
                ol.EndpointY,
                ol.Color,
                ol.ZIndex,
                ol.EndpointY,
                Math.Clamp(ol.EndpointY, areaTop + 10m, areaBottom - 4m)
            ));
        }
        foreach (var sl in seriesLabels.Where(s => s.PreferredSide == "END"))
        {
            rightItems.Add(new PositionedSideLabel(
                "Series",
                sl.SeriesKey,
                sl.FullLabel,
                sl.EndpointX,
                sl.EndpointY,
                sl.Color,
                sl.Order,
                sl.EndpointY,
                Math.Clamp(sl.EndpointY, areaTop + 10m, areaBottom - 4m)
            ));
        }

        if (rightItems.Count == 0) return;

        rightItems = rightItems.OrderBy(item => item.PreferredY)
            .ThenBy(item => item.Kind)
            .ThenBy(item => item.Order)
            .ToList();

        const decimal spacing = 18m;
        for (var i = 1; i < rightItems.Count; i++)
        {
            var minimumY = rightItems[i - 1].TargetY + spacing;
            if (rightItems[i].TargetY < minimumY)
                rightItems[i] = rightItems[i] with { TargetY = minimumY };
        }
        var overflowRight = rightItems[^1].TargetY - (areaBottom - 4m);
        if (overflowRight > 0m)
        {
            for (var i = 0; i < rightItems.Count; i++)
                rightItems[i] = rightItems[i] with { TargetY = rightItems[i].TargetY - overflowRight };
        }

        var maxAllowedRightWidth = Math.Max(0m, sideLabelsGutter - 14m);
        foreach (var item in rightItems)
        {
            if (item.Kind == "Overlay")
            {
                var labelX = item.EndpointX + 10m;
                const decimal overlayCharWidth = 5.4m;
                var availableTextWidth = Math.Max(0m, maxAllowedRightWidth - 8m);
                var fullTextWidth = item.FullLabel.Length * overlayCharWidth;
                var displayText = item.FullLabel;
                if (fullTextWidth > availableTextWidth)
                {
                    var maxChars = Math.Max(0, (int)(availableTextWidth / overlayCharWidth) - 1);
                    displayText = maxChars == 0
                        ? "…"
                        : item.FullLabel[..Math.Min(item.FullLabel.Length, maxChars)] + "…";
                }
                var labelWidth = Math.Min(maxAllowedRightWidth, displayText.Length * overlayCharWidth + 8m);
                var centerY = item.TargetY - 3.5m;
                builder.AppendLine($"<path class='plot-overlay-label-leader' d='M {N(item.EndpointX + 3m)} {N(item.EndpointY)} L {N(labelX - 3m)} {N(centerY)}' fill='none' stroke='{Esc(item.Color)}' stroke-width='1'/>");
                builder.AppendLine($"<rect class='plot-overlay-label-bg' x='{N(labelX - 3m)}' y='{N(item.TargetY - 11m)}' width='{N(labelWidth)}' height='14' rx='2' fill='{Esc(_theme.OverlayBg)}' fill-opacity='.94'/>");
                builder.AppendLine($"<text class='plot-overlay-label' title='{Esc(item.FullLabel)}' x='{N(labelX)}' y='{N(item.TargetY)}' text-anchor='start' font-size='9' font-weight='600' fill='{Esc(item.Color)}'>{Esc(displayText)}</text>");
            }
            else
            {
                const decimal charWidth = 6.0m;
                var labelX = item.EndpointX + 7m;
                var availableWidth = Math.Max(0m, sideLabelsRight - labelX - 2m);
                var fullWidth = item.FullLabel.Length * charWidth;
                string displayText;
                decimal textWidth;
                if (fullWidth <= availableWidth)
                {
                    displayText = item.FullLabel;
                    textWidth = fullWidth;
                }
                else
                {
                    var maxChars = Math.Max(0, (int)(availableWidth / charWidth) - 1);
                    displayText = maxChars == 0
                        ? "…"
                        : item.FullLabel[..Math.Min(item.FullLabel.Length, maxChars)] + "…";
                    textWidth = Math.Min(availableWidth, displayText.Length * charWidth);
                }
                if (labelX + textWidth > sideLabelsRight - 2m)
                    labelX = Math.Max(item.EndpointX + 2m, sideLabelsRight - textWidth - 2m);
                builder.AppendLine($"<text class='plot-series-label' data-series='{Esc(item.SeriesKey)}' data-series-label='{Esc(item.FullLabel)}' title='{Esc(item.FullLabel)}' x='{N(labelX)}' y='{N(item.TargetY + 3m)}' text-anchor='start' font-size='9' font-weight='600' fill='{Esc(item.Color)}'>{Esc(displayText)}</text>");
            }
        }
    }

    private void RenderOverlayLabels(StringBuilder builder, IReadOnlyCollection<OverlayLabel> labels, decimal plotHeight)
    {
        if (labels.Count == 0) return;
        const decimal lineHeight = 15m;
        var positioned = labels.OrderBy(label => label.EndpointY).ThenBy(label => label.ZIndex)
            .Select(label => new PositionedOverlayLabel(label,
                Math.Clamp(label.EndpointY - 7m, Top + 10m, Top + plotHeight - 3m)))
            .ToList();
        for (var index = 1; index < positioned.Count; index++)
        {
            var minimumY = positioned[index - 1].Y + lineHeight;
            if (positioned[index].Y < minimumY) positioned[index] = positioned[index] with { Y = minimumY };
        }
        var overflow = positioned[^1].Y - (Top + plotHeight - 3m);
        if (overflow > 0m)
            for (var index = 0; index < positioned.Count; index++)
                positioned[index] = positioned[index] with { Y = positioned[index].Y - overflow };

        foreach (var item in positioned)
        {
            var labelX = item.Label.EndpointX + 10m;
            var labelWidth = Math.Min(150m, item.Label.Text.Length * 5.4m + 8m);
            var centerY = item.Y - 3.5m;
            builder.AppendLine($"<path class='plot-overlay-label-leader' d='M {N(item.Label.EndpointX + 3m)} {N(item.Label.EndpointY)} L {N(labelX - 3m)} {N(centerY)}' fill='none' stroke='{Esc(item.Label.Color)}' stroke-width='1'/>");
            builder.AppendLine($"<rect class='plot-overlay-label-bg' x='{N(labelX - 3m)}' y='{N(item.Y - 11m)}' width='{N(labelWidth)}' height='14' rx='2' fill='{Esc(_theme.OverlayBg)}' fill-opacity='.94'/>");
            builder.AppendLine($"<text class='plot-overlay-label' x='{N(labelX)}' y='{N(item.Y)}' text-anchor='start' font-size='9' font-weight='600' fill='{Esc(item.Label.Color)}'>{Esc(item.Label.Text)}</text>");
        }
    }

    private static string RuleDashAttributes(ResolvedMarkLayer layer)
    {
        var dash = LayerStyle(layer, "stroke_dash");
        if (!string.IsNullOrWhiteSpace(dash) && dash.Split(',').All(part =>
            decimal.TryParse(part.Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var n) && n > 0))
            return $" stroke-dasharray='{Esc(dash)}'";
        return LineStyleAttributes(LayerStyle(layer, "lineStyle"));
    }

    private static string LineStyleAttributes(string? lineStyle) => lineStyle?.ToUpperInvariant() switch
    {
        "DOTTED" => " stroke-dasharray='1 5'",
        "DASHED" => " stroke-dasharray='7 5'",
        _ => string.Empty
    };

    /// <summary>
    /// Tick-label typography for a chart's axes. The defaults reproduce the historical hard-coded
    /// attributes exactly, so a plan that sets neither option renders byte-identical SVG.
    /// </summary>
    /// <summary>
    /// Render-time downsampling for high-cardinality series (<c>SAMPLING</c>). The plan keeps every
    /// row — only what is drawn is reduced — and every mode selects a <em>real</em> datum for each
    /// bucket rather than synthesising one, so a sampled mark still carries its own row index,
    /// tooltip, and selection identity.
    /// </summary>
    private static ResolvedMarkLayer ApplySampling(PlotPlan plan, ResolvedMarkLayer layer, in CartesianPlotArea area)
    {
        // COMPAT_BREAK: 0.20.0 — source-owned connections require the full raw endpoint array; sampling cannot replace it.
        if (!layer.Connections.IsDefault) return layer;
        if (layer.Mark is not (MarkKind.Line or MarkKind.Point or MarkKind.Area)) return layer;
        if (LayerStyle(layer, "overlayType") is not null) return layer;

        var mode = (LayerStyle(layer, "SAMPLING") ?? Style(plan, "SAMPLING"))?.Trim().ToUpperInvariant();
        if (mode is null or "NONE") return layer;
        if (layer.Data.IsDefaultOrEmpty) return layer;

        // One bucket per pixel of plot width is the standard LTTB target; below that there is
        // nothing to gain, because every bucket would hold at most one point.
        var buckets = (int)Math.Max(2m, Math.Floor(area.Width));
        if (layer.Data.Length <= buckets) return layer;

        return mode switch
        {
            "LTTB" => layer with { Data = SampleLargestTriangleThreeBuckets(layer.Data, buckets) },
            "AVERAGE" or "MAX" or "MIN" => layer with { Data = SampleByBucketStatistic(layer.Data, buckets, mode) },
            _ => layer
        };
    }

    private static decimal? SampleValue(ResolvedDatum datum) =>
        datum.IsGap ? null : PlotPlanResolver.Number(Channel(datum, FieldChannel.Y) ?? Channel(datum, FieldChannel.Y2) ?? ChartValue.Null());

    /// <summary>
    /// Largest Triangle Three Buckets. Keeps the first and last points, and from each intermediate
    /// bucket keeps the point forming the largest triangle with the previously kept point and the
    /// next bucket's average — the selection that best preserves a series' visible shape.
    /// </summary>
    private static ImmutableArray<ResolvedDatum> SampleLargestTriangleThreeBuckets(
        ImmutableArray<ResolvedDatum> data, int buckets)
    {
        var kept = ImmutableArray.CreateBuilder<ResolvedDatum>(buckets);
        kept.Add(data[0]);

        var every = (decimal)(data.Length - 2) / (buckets - 2);
        var previousIndex = 0;
        for (var bucket = 0; bucket < buckets - 2; bucket++)
        {
            var nextStart = (int)Math.Floor((bucket + 1) * every) + 1;
            var nextEnd = Math.Min((int)Math.Floor((bucket + 2) * every) + 1, data.Length);
            decimal averageX = 0m, averageY = 0m;
            var counted = 0;
            for (var index = nextStart; index < nextEnd; index++)
            {
                if (SampleValue(data[index]) is not { } value) continue;
                averageX += index;
                averageY += value;
                counted++;
            }
            if (counted > 0) { averageX /= counted; averageY /= counted; }
            else { averageX = nextStart; averageY = 0m; }

            var rangeStart = (int)Math.Floor(bucket * every) + 1;
            var rangeEnd = Math.Min((int)Math.Floor((bucket + 1) * every) + 1, data.Length);
            var anchorY = SampleValue(data[previousIndex]) ?? 0m;
            var bestArea = -1m;
            var bestIndex = rangeStart;
            for (var index = rangeStart; index < rangeEnd; index++)
            {
                var value = SampleValue(data[index]) ?? 0m;
                var triangle = Math.Abs(
                    (previousIndex - averageX) * (value - anchorY) -
                    (previousIndex - index) * (averageY - anchorY)) / 2m;
                if (triangle <= bestArea) continue;
                bestArea = triangle;
                bestIndex = index;
            }
            if (bestIndex >= data.Length) break;
            kept.Add(data[bestIndex]);
            previousIndex = bestIndex;
        }

        kept.Add(data[^1]);
        return kept.ToImmutable();
    }

    /// <summary>Keeps one representative row per equal-width bucket: its max, its min, or the row nearest the bucket mean.</summary>
    private static ImmutableArray<ResolvedDatum> SampleByBucketStatistic(
        ImmutableArray<ResolvedDatum> data, int buckets, string mode)
    {
        var kept = ImmutableArray.CreateBuilder<ResolvedDatum>(buckets);
        var width = (decimal)data.Length / buckets;
        for (var bucket = 0; bucket < buckets; bucket++)
        {
            var start = (int)Math.Floor(bucket * width);
            var end = bucket == buckets - 1 ? data.Length : (int)Math.Floor((bucket + 1) * width);
            if (end <= start) continue;

            decimal total = 0m;
            var counted = 0;
            for (var index = start; index < end; index++)
            {
                if (SampleValue(data[index]) is not { } value) continue;
                total += value;
                counted++;
            }
            var mean = counted > 0 ? total / counted : 0m;

            var chosen = start;
            decimal? best = null;
            for (var index = start; index < end; index++)
            {
                if (SampleValue(data[index]) is not { } value) continue;
                var score = mode switch
                {
                    "MAX" => value,
                    "MIN" => -value,
                    _ => -Math.Abs(value - mean)
                };
                if (best.HasValue && score <= best.Value) continue;
                best = score;
                chosen = index;
            }
            kept.Add(data[chosen]);
        }
        return kept.ToImmutable();
    }

    private string AxisLabelFont(PlotPlan plan) =>
        $"font-size='{N(Math.Clamp(FontSize(Style(plan, "AXIS_FONT_SIZE"), _compactCanvas ? 10m : 9m), 5m, 48m))}' " +
        $"fill='{Esc(SafePaint(Style(plan, "AXIS_FONT_COLOR"), _theme.TextMuted))}'";

    /// <summary>Axis-title typography; see <see cref="AxisLabelFont"/> for the default-preserving contract.</summary>
    private string AxisTitleFont(PlotPlan plan) =>
        $"font-size='{N(Math.Clamp(FontSize(Style(plan, "AXIS_TITLE_FONT_SIZE"), _compactCanvas ? 10.5m : 10m), 5m, 48m))}' " +
        $"fill='{Esc(SafePaint(Style(plan, "AXIS_FONT_COLOR"), _theme.TextSecondary))}'";

    /// <summary>
    /// Paints <c>PLOT_BACKGROUND</c> and <c>PLOT_BORDER</c> over the region bounded by the axes.
    /// Emits nothing when neither option is present, so existing goldens are untouched.
    /// </summary>
    private void RenderPlotPanel(StringBuilder builder, PlotPlan plan,
        decimal left, decimal top, decimal width, decimal height)
    {
        var background = Style(plan, "PLOT_BACKGROUND");
        var border = Style(plan, "PLOT_BORDER");
        if (string.IsNullOrWhiteSpace(background) && string.IsNullOrWhiteSpace(border)) return;

        var fill = string.IsNullOrWhiteSpace(background)
            ? "none"
            : background.Trim().Equals("transparent", StringComparison.OrdinalIgnoreCase)
                ? "none"
                : SafePaint(background, "none");
        var strokeAttributes = PlotBorderAttributes(border);
        builder.AppendLine($"<rect class='plot-panel' x='{N(left)}' y='{N(top)}' width='{N(width)}' height='{N(height)}' fill='{Esc(fill)}'{strokeAttributes}/>");
    }

    /// <summary>
    /// Reads a CSS-shorthand border (<c>'1px dashed #999999'</c>) into SVG stroke attributes. Order
    /// is free: the width is the numeric token, the style is one of SOLID/DASHED/DOTTED, and the
    /// colour is whatever survives <see cref="SafePaint"/>.
    /// </summary>
    private static string PlotBorderAttributes(string? border)
    {
        if (string.IsNullOrWhiteSpace(border)) return string.Empty;
        string? width = null;
        string? style = null;
        string? color = null;
        foreach (var token in border.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
        {
            var upper = token.ToUpperInvariant();
            if (upper is "SOLID" or "DASHED" or "DOTTED") { style = upper; continue; }
            if (upper is "NONE" or "HIDDEN") return string.Empty;
            var numeric = upper.EndsWith("PX", StringComparison.Ordinal) ? token[..^2] : token;
            if (decimal.TryParse(numeric, NumberStyles.Number, CultureInfo.InvariantCulture, out _))
            {
                width ??= numeric;
                continue;
            }
            color ??= token;
        }
        return $" stroke='{Esc(SafePaint(color, "#d1d5db"))}' stroke-width='{SafeLineWidth(width, "1")}'{DashAttribute(style)}";
    }

    private static bool AxisLineEnabled(PlotPlan plan, string axis)
    {
        var value = Style(plan, $"axis:{axis}:axis_line");
        return value is null || !value.Equals("OFF", StringComparison.OrdinalIgnoreCase) &&
            !value.Equals("FALSE", StringComparison.OrdinalIgnoreCase) && value != "0";
    }

    private void RenderGridLine(StringBuilder builder, PlotPlan plan,
        decimal x1, decimal y1, decimal x2, decimal y2, bool minor = false)
    {
        var color = SafePaint(Style(plan, "GRID_LINE_COLOR"), _theme.GridLine);
        var width = SafeLineWidth(Style(plan, "GRID_LINE_WIDTH"), "1");
        var dash = DashAttribute(Style(plan, "GRID_LINE_DASH"));
        var opacity = minor ? " stroke-opacity='.55'" : string.Empty;
        builder.AppendLine($"<line class='{(minor ? "plot-minor-grid-line" : "plot-grid-line")}' x1='{N(x1)}' y1='{N(y1)}' x2='{N(x2)}' y2='{N(y2)}' stroke='{Esc(color)}' stroke-width='{width}'{dash}{opacity}/>");
    }

    private static string SafeLineWidth(string? value, string fallback) =>
        decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var width)
            ? N(Math.Clamp(width, .1m, 10m))
            : fallback;

    private static string DashAttribute(string? value) => LineStyleAttributes(value);

    private static decimal FontSize(string? value) => ClampedDataLabelFontSize(value, 9m);

    private static decimal ClampedDataLabelFontSize(string? value, decimal fallback) =>
        Math.Clamp(FontSize(value, fallback), 5m, 72m);

    private void RenderSmartLabels(
        StringBuilder builder,
        PlotPlan plan,
        IReadOnlyCollection<SmartLabel> labels,
        decimal plotWidth,
        decimal plotHeight,
        decimal plotLeft = Left) =>
        RenderSmartLabels(builder, plan, labels, new CartesianPlotArea(plotLeft, Top, plotWidth, plotHeight));

    /// <summary>
    /// Deterministic priority-aware placement shared by explicit TEXT layers and data labels.
    /// Higher-priority author TEXT wins, lower-priority labels try stable offsets, and labels that
    /// cannot fit remain in the SVG description instead of overflowing the viewBox.
    /// </summary>
    private void RenderSmartLabels(
        StringBuilder builder,
        PlotPlan plan,
        IReadOnlyCollection<SmartLabel> labels,
        in CartesianPlotArea area)
    {
        if (labels.Count == 0) return;
        var occupied = new List<LabelBox>();
        var offsets = new (decimal X, decimal Y)[]
        {
            (0m, -7m), (7m, -13m), (-7m, -13m), (9m, 8m), (-9m, 8m), (0m, 17m)
        };
        foreach (var label in labels
                     .OrderByDescending(item => item.Priority)
                     .ThenBy(item => item.RowIndex)
                     .ThenBy(item => item.Text, StringComparer.Ordinal))
        {
            var labelWidth = Math.Min(160m, Math.Max(8m, label.Text.Length * label.FontSize * .56m));
            var labelHeight = label.FontSize + 4m;
            if (labelWidth > area.Width || labelHeight + 2m > area.Height)
            {
                builder.AppendLine($"<desc class='plot-smart-label-occluded' data-row-index='{label.RowIndex}'>{Esc(label.Text)}</desc>");
                continue;
            }
            (decimal X, decimal Y, LabelBox Box)? placed = null;
            foreach (var offset in offsets)
            {
                var x = Math.Clamp(label.X + offset.X, area.Left + labelWidth / 2m, area.Right - labelWidth / 2m);
                var y = Math.Clamp(label.Y + offset.Y, area.Top + labelHeight, area.Bottom - 2m);
                var box = new LabelBox(x - labelWidth / 2m, y - labelHeight, x + labelWidth / 2m, y + 2m);
                if (occupied.All(existing => !Overlaps(box, existing)))
                {
                    placed = (x, y, box);
                    break;
                }
            }

            if (placed is null)
            {
                builder.AppendLine($"<desc class='plot-smart-label-occluded' data-row-index='{label.RowIndex}'>{Esc(label.Text)}</desc>");
                continue;
            }

            occupied.Add(placed.Value.Box);
            var moved = Math.Abs(placed.Value.X - label.X) > 1m || Math.Abs(placed.Value.Y - label.Y) > 8m;
            // A label the renderer displaced on its own must stay connected to its mark, or the
            // reader cannot tell which datum it belongs to — that connector is the placement
            // guarantee, not an opt-in decoration. LEADER_LINE styles it, and an explicit OFF
            // suppresses it; the option's absence is not a request to drop the connection. PIE and
            // DONUT outside labels are a separate, genuinely opt-in path in the arc renderer and
            // keep their documented OFF default.
            var leaderSuppressed = Style(plan, "DATA_LABELS:LEADER_LINE") is not null
                && !IsEnabled(plan.Style, "DATA_LABELS:LEADER_LINE");
            if (moved && !leaderSuppressed)
            {
                var leaderColor = SafePaint(Style(plan, "DATA_LABELS:LEADER_LINE:COLOR"), label.Color);
                var leaderDash = LeaderLineDash(Style(plan, "DATA_LABELS:LEADER_LINE:STYLE"));
                builder.AppendLine($"<path class='plot-smart-label-leader' data-row-index='{label.RowIndex}' d='M {N(label.X)} {N(label.Y)} L {N(placed.Value.X)} {N(placed.Value.Y - label.FontSize / 2m)}' fill='none' stroke='{Esc(leaderColor)}' stroke-width='.75'{leaderDash}/>");
            }
            RenderDataLabelBackground(builder, plan, label.RowIndex, placed.Value.X, placed.Value.Y, "middle", label.FontSize, label.Text);
            var opacity = label.Opacity is { } alpha ? $" opacity='{N(Math.Clamp(alpha, 0m, 1m))}'" : "";
            builder.AppendLine($"<text class='plot-smart-label' data-row-index='{label.RowIndex}' data-priority='{label.Priority}' x='{N(placed.Value.X)}' y='{N(placed.Value.Y)}' text-anchor='middle' font-size='{N(label.FontSize)}' fill='{Esc(label.Color)}'{opacity}>{Esc(label.Text)}</text>");
        }
    }

    private static bool IsBoxPlotLayer(ResolvedMarkLayer layer) =>
        layer.Data.Any(datum => Channel(datum, FieldChannel.Q1) is not null || Channel(datum, FieldChannel.Median) is not null || Channel(datum, FieldChannel.Q3) is not null);

    private static bool IsCandlestickLayer(ResolvedMarkLayer layer) =>
        layer.Data.Any(datum => Channel(datum, FieldChannel.Open) is not null || Channel(datum, FieldChannel.Close) is not null);

    private void RenderBoxPlotLayer(StringBuilder builder, ResolvedMarkLayer layer, ImmutableArray<string> categories,
        in CartesianPlotArea area, ResolvedScale? scale, string color)
    {
        if (scale is null) return;
        var slot = area.Width / Math.Max(1, categories.Length);

        var notchedOpt = LayerStyle(layer, "notched");
        var isNotched = string.Equals(notchedOpt, "ON", StringComparison.OrdinalIgnoreCase)
            || string.Equals(notchedOpt, "TRUE", StringComparison.OrdinalIgnoreCase)
            || notchedOpt == "1";

        var showMeanOpt = LayerStyle(layer, "show_mean");
        var showMean = string.Equals(showMeanOpt, "ON", StringComparison.OrdinalIgnoreCase)
            || string.Equals(showMeanOpt, "TRUE", StringComparison.OrdinalIgnoreCase)
            || showMeanOpt == "1";

        var showViolinOpt = LayerStyle(layer, "show_violin") ?? LayerStyle(layer, "violin");
        var boxStyleOpt = (LayerStyle(layer, "box_style") ?? "BOX").ToUpperInvariant();
        var showViolin = string.Equals(showViolinOpt, "ON", StringComparison.OrdinalIgnoreCase)
            || string.Equals(showViolinOpt, "TRUE", StringComparison.OrdinalIgnoreCase)
            || showViolinOpt == "1"
            || boxStyleOpt is "VIOLIN" or "BOTH";
        var showBox = boxStyleOpt is not "VIOLIN";

        var meanColor = SafePaint(LayerStyle(layer, "mean_color"), "#dc2626");
        var violinColor = SafePaint(LayerStyle(layer, "violin_color"), color);

        builder.AppendLine($"<g class='plot-boxplot' data-layer='{Esc(layer.Id)}'>");
        foreach (var datum in layer.Data)
        {
            var low = Numeric(datum, FieldChannel.Low); var q1 = Numeric(datum, FieldChannel.Q1);
            var median = Numeric(datum, FieldChannel.Median); var q3 = Numeric(datum, FieldChannel.Q3); var high = Numeric(datum, FieldChannel.High);
            var mean = Numeric(datum, FieldChannel.Mean);
            if (low is null || q1 is null || median is null || q3 is null || high is null) continue;
            var category = DisplayChannel(datum, FieldChannel.X);
            var index = category is null ? -1 : categories.IndexOf(category);
            if (index < 0) continue;
            var x = area.Left + slot * (index + .5m); var width = slot * layer.BandSize * .65m;
            var lowY = MapY(low.Value, scale, area.Height); var q1Y = MapY(q1.Value, scale, area.Height);
            var medianY = MapY(median.Value, scale, area.Height); var q3Y = MapY(q3.Value, scale, area.Height); var highY = MapY(high.Value, scale, area.Height);

            builder.AppendLine($"<g data-row-index='{datum.RowIndex}'><title>{Esc(category!)}: low {N(low.Value)}, Q1 {N(q1.Value)}, median {N(median.Value)}, Q3 {N(q3.Value)}, high {N(high.Value)}</title>");

            if (showViolin)
            {
                var wViolin = width * 1.35m;
                builder.AppendLine($"<path class='plot-violin' d='M {N(x)} {N(lowY)} C {N(x - wViolin / 2m)} {N(q1Y)} {N(x - wViolin / 2m)} {N(q3Y)} {N(x)} {N(highY)} C {N(x + wViolin / 2m)} {N(q3Y)} {N(x + wViolin / 2m)} {N(q1Y)} {N(x)} {N(lowY)} Z' fill='{Esc(violinColor)}' fill-opacity='.25' stroke='{Esc(color)}' stroke-dasharray='2 2'/>");
            }

            if (showBox)
            {
                builder.AppendLine($"<line x1='{N(x)}' y1='{N(highY)}' x2='{N(x)}' y2='{N(lowY)}' stroke='{Esc(color)}'/>");
                builder.AppendLine($"<line x1='{N(x - width / 4m)}' y1='{N(highY)}' x2='{N(x + width / 4m)}' y2='{N(highY)}' stroke='{Esc(color)}'/>");
                builder.AppendLine($"<line x1='{N(x - width / 4m)}' y1='{N(lowY)}' x2='{N(x + width / 4m)}' y2='{N(lowY)}' stroke='{Esc(color)}'/>");

                if (isNotched)
                {
                    var iqr = Math.Max(0.01m, q3.Value - q1.Value);
                    var notch = 1.58m * iqr / 3m;
                    var notchLowVal = Math.Max(q1.Value, median.Value - notch);
                    var notchHighVal = Math.Min(q3.Value, median.Value + notch);
                    var notchLowY = MapY(notchLowVal, scale, area.Height);
                    var notchHighY = MapY(notchHighVal, scale, area.Height);
                    var wNotch = width * .6m;

                    builder.AppendLine($"<path class='plot-boxplot-box' d='M {N(x - width / 2m)} {N(q3Y)} L {N(x + width / 2m)} {N(q3Y)} L {N(x + width / 2m)} {N(notchHighY)} L {N(x + wNotch / 2m)} {N(medianY)} L {N(x + width / 2m)} {N(notchLowY)} L {N(x + width / 2m)} {N(q1Y)} L {N(x - width / 2m)} {N(q1Y)} L {N(x - width / 2m)} {N(notchLowY)} L {N(x - wNotch / 2m)} {N(medianY)} L {N(x - width / 2m)} {N(notchHighY)} Z' fill='{Esc(color)}' fill-opacity='.35' stroke='{Esc(color)}' data-notched='true'/>");
                    builder.AppendLine($"<line x1='{N(x - wNotch / 2m)}' y1='{N(medianY)}' x2='{N(x + wNotch / 2m)}' y2='{N(medianY)}' stroke='{Esc(color)}' stroke-width='2'/>");
                }
                else
                {
                    builder.AppendLine($"<rect class='plot-boxplot-box' x='{N(x - width / 2m)}' y='{N(q3Y)}' width='{N(width)}' height='{N(Math.Max(1m, q1Y - q3Y))}' fill='{Esc(color)}' fill-opacity='.35' stroke='{Esc(color)}'/>");
                    builder.AppendLine($"<line x1='{N(x - width / 2m)}' y1='{N(medianY)}' x2='{N(x + width / 2m)}' y2='{N(medianY)}' stroke='{Esc(color)}' stroke-width='2'/>");
                }
            }

            if (showMean && mean.HasValue)
            {
                var meanY = MapY(mean.Value, scale, area.Height);
                builder.AppendLine($"<polygon class='plot-boxplot-mean' points='{N(x)},{N(meanY - 4m)} {N(x + 4m)},{N(meanY)} {N(x)},{N(meanY + 4m)} {N(x - 4m)},{N(meanY)}' fill='{Esc(meanColor)}' stroke='#ffffff' stroke-width='1' data-mean='{N(mean.Value)}'><title>Mean: {N(mean.Value)}</title></polygon>");
            }

            builder.AppendLine("</g>");
        }
        builder.AppendLine("</g>");
    }

    private void RenderCandlestickLayer(StringBuilder builder, ResolvedMarkLayer layer, ImmutableArray<string> categories,
        in CartesianPlotArea area, ResolvedScale? scale)
    {
        if (scale is null) return;
        var slot = area.Width / Math.Max(1, categories.Length);
        var colorUp = SafePaint(LayerStyle(layer, "COLOR_UP"), "#26a69a");
        var colorDown = SafePaint(LayerStyle(layer, "COLOR_DOWN"), "#ef5350");
        var wickOverride = LayerStyle(layer, "WICK_COLOR");
        var wickUp = LayerStyle(layer, "WICK_COLOR_UP") ?? wickOverride;
        var wickDown = LayerStyle(layer, "WICK_COLOR_DOWN") ?? wickOverride;

        builder.AppendLine($"<g class='plot-candlestick' data-layer='{Esc(layer.Id)}'>");
        foreach (var datum in layer.Data)
        {
            var open = Numeric(datum, FieldChannel.Open); var close = Numeric(datum, FieldChannel.Close);
            var low = Numeric(datum, FieldChannel.Low); var high = Numeric(datum, FieldChannel.High);
            if (open is null || close is null || low is null || high is null) continue;
            var category = DisplayChannel(datum, FieldChannel.X);
            var index = category is null ? -1 : categories.IndexOf(category);
            if (index < 0) continue;
            var x = area.Left + slot * (index + .5m); var width = slot * layer.BandSize * .55m;
            var openY = MapY(open.Value, scale, area.Height); var closeY = MapY(close.Value, scale, area.Height);
            var lowY = MapY(low.Value, scale, area.Height); var highY = MapY(high.Value, scale, area.Height);
            var rising = close.Value >= open.Value;
            var color = rising ? colorUp : colorDown;
            var wickColor = rising ? SafePaint(wickUp, color) : SafePaint(wickDown, color);
            builder.AppendLine($"<g data-row-index='{datum.RowIndex}' data-extent-axis='y'><title>{Esc(category!)}: O {N(open.Value)}, H {N(high.Value)}, L {N(low.Value)}, C {N(close.Value)}</title><line x1='{N(x)}' y1='{N(highY)}' x2='{N(x)}' y2='{N(lowY)}' stroke='{Esc(wickColor)}'/><rect x='{N(x - width / 2m)}' y='{N(Math.Min(openY, closeY))}' width='{N(width)}' height='{N(Math.Max(1m, Math.Abs(openY - closeY)))}' fill='{Esc(color)}' stroke='{Esc(color)}'/></g>");
        }
        builder.AppendLine("</g>");
    }

    private static bool TryParseMapCenter(string? text, out decimal lat, out decimal lon)
    {
        lat = 0m;
        lon = 0m;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var trimmed = text.Trim().Trim('(', ')', '[', ']');
        var parts = trimmed.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2) return false;
        return decimal.TryParse(parts[0], NumberStyles.Number, CultureInfo.InvariantCulture, out lat) &&
            decimal.TryParse(parts[1], NumberStyles.Number, CultureInfo.InvariantCulture, out lon);
    }

    private void RenderGeographic(StringBuilder builder, PlotPlan plan)
    {
        var geography = plan.Geography ?? throw new InvalidOperationException("Geographic PlotPlan has no resolved geometry.");
        var plotWidth = plan.Bounds.Width - Left - Right;
        var plotHeight = plan.Bounds.Height - Top - Bottom;

        var zoom = 1m;
        if (decimal.TryParse(Style(plan, "ZOOM"), NumberStyles.Number, CultureInfo.InvariantCulture, out var zVal) && zVal > 0m)
            zoom = zVal;

        TryParseMapCenter(Style(plan, "CENTER"), out var centerLat, out var centerLon);

        // ZOOM or CENTER keeps the whole-world view they are relative to; otherwise the view is
        // fitted to the geometry (a US_STATES map used to be drawn at world scale).
        var fitted = string.IsNullOrWhiteSpace(Style(plan, "ZOOM")) && string.IsNullOrWhiteSpace(Style(plan, "CENTER"));
        // A fitted bundled US states map draws Alaska and Hawaii as insets; explicit views keep real positions.
        var insets = fitted && geography.SourceAuthority.StartsWith("builtin:", StringComparison.Ordinal) &&
            UsStatesInsets.IsBuiltInUsStates(geography.SourceAuthority["builtin:".Length..]);
        (decimal Lon, decimal Lat) Place(decimal lon, decimal lat) => insets ? UsStatesInsets.Apply(lon, lat) : (lon, lat);
        if (fitted)
        {
            var extent = geography.Features.SelectMany(feature => feature.Rings).SelectMany(ring => ring)
                .Select(point => Place(point.Longitude, point.Latitude));
            if (geography.Features.IsEmpty)
                extent = plan.Layers.SelectMany(layer => layer.Data).Where(datum => !datum.IsGap)
                    .Select(datum => (Lon: Number(Channel(datum, FieldChannel.Longitude)), Lat: Number(Channel(datum, FieldChannel.Latitude))))
                    .Where(point => point.Lon is >= -180m and <= 180m && point.Lat is >= -90m and <= 90m)
                    .Select(point => Place(point.Lon!.Value, point.Lat!.Value));
            if (FitGeographicView(extent, geography.Projection) is { } fit)
                (zoom, centerLat, centerLon) = fit;
        }

        var regionRows = plan.Layers.Where(layer => layer.Mark == MarkKind.Rect)
            .SelectMany(layer => layer.Data.Select(datum => (Layer: layer, Datum: datum)))
            .Where(item => !item.Datum.IsGap && !string.IsNullOrWhiteSpace(DisplayChannel(item.Datum, FieldChannel.Region)))
            .GroupBy(item => DisplayChannel(item.Datum, FieldChannel.Region)!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        var colorValues = regionRows.Values.Select(item => Number(Channel(item.Datum, FieldChannel.Color)))
            .Where(value => value.HasValue).Select(value => value!.Value).ToArray();
        var colorMin = colorValues.DefaultIfEmpty(0m).Min();
        var colorMax = colorValues.DefaultIfEmpty(1m).Max();
        var sortedValues = colorValues.OrderBy(v => v).ToArray();

        var colorScaleType = (Style(plan, "COLOR_SCALE") ?? "LINEAR").Trim().ToUpperInvariant();
        var nullColor = Style(plan, "NULL_COLOR") ?? "#e5e7eb";
        var colorLow = Style(plan, "COLOR_LOW") ?? "#dbeafe";
        var colorHigh = Style(plan, "COLOR_HIGH") ?? "#1d4ed8";

        string ResolveRegionColor(decimal val)
        {
            decimal t;
            if (colorMax <= colorMin)
            {
                t = 1m;
            }
            else if (colorScaleType == "QUANTILE" && sortedValues.Length > 1)
            {
                int rank = Array.BinarySearch(sortedValues, val);
                if (rank < 0) rank = ~rank;
                rank = Math.Clamp(rank, 0, sortedValues.Length - 1);
                int bucket = Math.Clamp((int)Math.Floor((decimal)rank / sortedValues.Length * 5m), 0, 4);
                t = bucket / 4m;
            }
            else if (colorScaleType == "QUANTIZE")
            {
                decimal ratio = Math.Clamp((val - colorMin) / (colorMax - colorMin), 0m, 1m);
                int bucket = Math.Clamp((int)Math.Floor(ratio * 5m), 0, 4);
                t = bucket / 4m;
            }
            else if (colorScaleType == "THRESHOLD")
            {
                decimal ratio = Math.Clamp((val - colorMin) / (colorMax - colorMin), 0m, 1m);
                t = ratio switch
                {
                    < 0.25m => 0.0m,
                    < 0.50m => 0.33m,
                    < 0.75m => 0.67m,
                    _ => 1.0m
                };
            }
            else // LINEAR
            {
                t = Math.Clamp((val - colorMin) / (colorMax - colorMin), 0m, 1m);
            }
            return InterpolateColor(colorLow, colorHigh, t);
        }

        var baseMap = Style(plan, "BASE_MAP");
        if (!string.IsNullOrWhiteSpace(baseMap))
        {
            builder.AppendLine($"<g class='plot-geographic-basemap' data-base-map='{Esc(baseMap)}' data-base-map-url='{Esc(baseMap)}'>");
            builder.AppendLine($"<rect class='plot-geographic-basemap-bg' width='{N(plotWidth)}' height='{N(plotHeight)}' fill='#f1f5f9'/>");
            builder.AppendLine($"<text class='plot-geographic-basemap-attr' x='{N(plotWidth - 8)}' y='{N(plotHeight - 8)}' text-anchor='end' font-size='9' fill='#94a3b8'>Map data © OpenStreetMap contributors</text>");
            builder.AppendLine("</g>");
        }

        builder.AppendLine("<g class='plot-geographic-regions'>");
        foreach (var feature in geography.Features)
        {
            regionRows.TryGetValue(feature.Key, out var match);
            var numeric = match.Datum is null ? null : Number(Channel(match.Datum, FieldChannel.Color));
            var fill = numeric.HasValue ? ResolveRegionColor(numeric.Value) : nullColor;
            var customTooltip = match.Datum is null ? null : DisplayChannel(match.Datum, FieldChannel.Tooltip);
            var titleText = !string.IsNullOrWhiteSpace(customTooltip) ? customTooltip : $"{feature.Key}{(numeric.HasValue ? $": {N(numeric.Value)}" : string.Empty)}";
            foreach (var ring in feature.Rings)
            {
                var path = string.Join(" ", ring.Select((point, index) =>
                {
                    var (lon, lat) = Place(point.Longitude, point.Latitude);
                    var projected = ProjectGeographic(lon, lat, geography.Projection, plotWidth, plotHeight, zoom, centerLat, centerLon);
                    return $"{(index == 0 ? "M" : "L")} {N(projected.X)} {N(projected.Y)}";
                })) + " Z";
                var row = match.Datum is null ? string.Empty : $" data-row-index='{match.Datum.RowIndex}'";
                builder.AppendLine($"<path class='plot-geographic-region'{row} d='{path}' fill='{fill}' stroke='#94a3b8' stroke-width='.45'><title>{Esc(titleText)}</title></path>");
            }
        }
        builder.AppendLine("</g>");

        foreach (var layer in plan.Layers.Where(layer => layer.Mark == MarkKind.Line))
        {
            var routes = layer.Data.Where(datum => !datum.IsGap)
                .GroupBy(datum => DisplayChannel(datum, FieldChannel.Route) ?? string.Empty, StringComparer.Ordinal)
                .Where(group => group.Key.Length > 0).Take(501).ToArray();
            if (routes.Length > 500) throw new InvalidOperationException("Geographic chart exceeds the 500 route limit.");
            foreach (var route in routes)
            {
                var points = route.Select(datum => GeographicDatum(datum, geography.Projection, plotWidth, plotHeight, zoom, centerLat, centerLon, insets))
                    .Where(point => point.HasValue).Select(point => point!.Value).ToArray();
                if (points.Length < 2) continue;
                var path = string.Join(" ", points.Select((point, index) => $"{(index == 0 ? "M" : "L")} {N(point.X)} {N(point.Y)}"));
                builder.AppendLine($"<path class='plot-geographic-route' data-row-index='{route.First().RowIndex}' d='{path}' fill='none' stroke='{Esc(SafePaint(LayerStyle(layer, "stroke") ?? LayerStyle(layer, "color"), "#2563eb"))}' stroke-width='{LineWidth(layer, "1.5")}'><title>{Esc(route.Key)}</title></path>");
            }
        }

        var labels = new List<SmartLabel>();
        var pointCount = 0;
        foreach (var layer in plan.Layers.Where(layer => layer.Mark is MarkKind.Point or MarkKind.Text))
            foreach (var datum in layer.Data.Where(datum => !datum.IsGap))
            {
                if (++pointCount > 20000) throw new InvalidOperationException("Geographic chart exceeds the 20,000 point/label limit.");
                var point = GeographicDatum(datum, geography.Projection, plotWidth, plotHeight, zoom, centerLat, centerLon, insets);
                if (!point.HasValue) continue;
                var customTooltip = DisplayChannel(datum, FieldChannel.Tooltip);
                var text = customTooltip ?? DisplayChannel(datum, FieldChannel.Text) ?? DisplayChannel(datum, FieldChannel.Region) ?? $"Row {datum.RowIndex + 1}";
                var pointColor = SafePaint(
                    DisplayChannel(datum, FieldChannel.Color)
                    ?? EncodingText(datum, ConditionalEncodingChannel.Color)
                    ?? LayerStyle(layer, "fill")
                    ?? LayerStyle(layer, "color"),
                    "#dc2626");
                var sizeVal = Numeric(datum, FieldChannel.Size);
                var radius = sizeVal.HasValue ? Math.Clamp(sizeVal.Value, 2m, 30m) : 4m;
                if (layer.Mark == MarkKind.Point)
                    RenderPointSymbol(builder, PointShape(plan, layer, datum), point.Value.X, point.Value.Y, radius,
                        pointColor,
                        "plot-geographic-point", datum.RowIndex, text, PointStrokeAttributes(layer));
                else labels.Add(new SmartLabel(datum.RowIndex, point.Value.X, point.Value.Y, text,
                    SafePaint(LayerStyle(layer, "color"), "#1f2937"), 200 + layer.ZIndex));
            }
        RenderSmartLabels(builder, plan, labels, plotWidth, plotHeight);
    }

    private (decimal X, decimal Y)? GeographicDatum(ResolvedDatum datum, GeographicProjectionKind projection, decimal width, decimal height, decimal zoom = 1m, decimal centerLat = 0m, decimal centerLon = 0m, bool insets = false)
    {
        var longitude = Number(Channel(datum, FieldChannel.Longitude));
        var latitude = Number(Channel(datum, FieldChannel.Latitude));
        if (!longitude.HasValue || !latitude.HasValue || longitude is < -180m or > 180m || latitude is < -90m or > 90m) return null;
        var (lon, lat) = insets ? UsStatesInsets.Apply(longitude.Value, latitude.Value) : (longitude.Value, latitude.Value);
        return ProjectGeographic(lon, lat, projection, width, height, zoom, centerLat, centerLon);
    }

    /// <summary>
    /// The ZOOM and CENTER that fit an extent into the plot under <see cref="ProjectGeographic"/>,
    /// which at zoom 1 spreads 360° of longitude over the width and the whole world's latitude over
    /// the height. Null when there is nothing to fit.
    /// </summary>
    private static (decimal Zoom, decimal CenterLat, decimal CenterLon)? FitGeographicView(
        IEnumerable<(decimal Longitude, decimal Latitude)> points, GeographicProjectionKind projection)
    {
        decimal minLon = decimal.MaxValue, maxLon = decimal.MinValue, minLat = decimal.MaxValue, maxLat = decimal.MinValue;
        foreach (var (lon, lat) in points)
        {
            minLon = Math.Min(minLon, lon); maxLon = Math.Max(maxLon, lon);
            minLat = Math.Min(minLat, lat); maxLat = Math.Max(maxLat, lat);
        }
        if (minLon > maxLon) return null;

        // A lone point or a tight cluster still gets some surroundings.
        const double minimumSpan = 10d;
        var lonSpan = Math.Max((double)(maxLon - minLon), minimumSpan);
        double centerLat, latFraction;
        if (projection == GeographicProjectionKind.Mercator)
        {
            static double MercatorY(double latitude)
            {
                var radians = Math.Clamp(latitude, -85.05112878d, 85.05112878d) * Math.PI / 180d;
                return .5d - Math.Log(Math.Tan(Math.PI / 4d + radians / 2d)) / (2d * Math.PI);
            }
            var top = MercatorY((double)maxLat);
            var bottom = MercatorY((double)minLat);
            latFraction = Math.Max(bottom - top, minimumSpan / 360d);
            var middle = (top + bottom) / 2d;
            centerLat = (2d * Math.Atan(Math.Exp((.5d - middle) * 2d * Math.PI)) - Math.PI / 2d) * 180d / Math.PI;
        }
        else
        {
            latFraction = Math.Max((double)(maxLat - minLat), minimumSpan) / 180d;
            centerLat = (double)(minLat + maxLat) / 2d;
        }

        var zoom = Math.Max(1d, Math.Min(360d / lonSpan, 1d / latFraction) * .94d);
        return ((decimal)zoom, (decimal)centerLat, (minLon + maxLon) / 2m);
    }

    private (decimal X, decimal Y) ProjectGeographic(decimal longitude, decimal latitude, GeographicProjectionKind projection, decimal width, decimal height, decimal zoom = 1m, decimal centerLat = 0m, decimal centerLon = 0m)
    {
        var cx = Left + width / 2m;
        var cy = Top + height / 2m;
        var x = cx + ((longitude - centerLon) / 360m) * width * zoom;
        decimal normalizedY;
        if (projection == GeographicProjectionKind.Mercator)
        {
            var clamped = Math.Clamp((double)latitude, -85.05112878d, 85.05112878d);
            var radians = clamped * Math.PI / 180d;
            var mercY = (decimal)(.5d - Math.Log(Math.Tan(Math.PI / 4d + radians / 2d)) / (2d * Math.PI));

            var clampedCenter = Math.Clamp((double)centerLat, -85.05112878d, 85.05112878d);
            var radiansCenter = clampedCenter * Math.PI / 180d;
            var mercCenterY = (decimal)(.5d - Math.Log(Math.Tan(Math.PI / 4d + radiansCenter / 2d)) / (2d * Math.PI));

            normalizedY = mercY - mercCenterY;
        }
        else
        {
            normalizedY = (centerLat - latitude) / 180m;
        }
        return (x, cy + normalizedY * height * zoom);
    }

    private static bool Overlaps(LabelBox left, LabelBox right) =>
        left.Left < right.Right + 2m && left.Right + 2m > right.Left
        && left.Top < right.Bottom + 2m && left.Bottom + 2m > right.Top;

    private void RenderHorizontalCategoryAxisLabels(
        StringBuilder builder,
        PlotPlan plan,
        ImmutableArray<string> categories,
        in CartesianPlotArea area,
        ResolvedScale? scale)
    {
        var (step, outerOffset) = CategoryLayout(categories.Length, area.Width, scale);
        var longest = categories.Max(category => Math.Min(18, category.Length));
        var estimatedWidth = longest * 5.2m;
        var crowded = estimatedWidth > step;
        var stride = scale?.LabelSkip is { } labelSkip ? Math.Max(1, labelSkip + 1)
            : crowded ? Math.Max(1, (int)Math.Ceiling(estimatedWidth / Math.Max(1m, step * 1.7m))) : 1;
        var hidden = new List<string>();
        for (var index = 0; index < categories.Length; index++)
        {
            if (index % stride != 0 && index != categories.Length - 1)
            {
                hidden.Add(categories[index]);
                continue;
            }
            var x = area.Left + outerOffset + step * (index + .5m);
            var y = area.Bottom + 16m + (crowded && index % 2 == 1 ? 10m : 0m);
            var angle = AxisLabelAngle(scale?.LabelRotation, crowded ? 35 : 0);
            var rotation = angle == 0 ? string.Empty : $" transform='rotate(-{angle} {N(x)} {N(y)})'";
            builder.AppendLine($"<text class='plot-axis-label' data-axis-index='{index}' x='{N(x)}' y='{N(y)}' text-anchor='{(angle == 0 ? "middle" : "end")}' {AxisLabelFont(plan)}{rotation}>{Esc(Truncate(categories[index], crowded ? 18 : 12))}</text>");
        }
        if (hidden.Count > 0)
            builder.AppendLine($"<desc class='plot-axis-label-occluded'>Additional categories: {Esc(string.Join(", ", hidden))}</desc>");
    }

    private void RenderVerticalCategoryAxisLabels(
        StringBuilder builder,
        PlotPlan plan,
        ImmutableArray<string> categories,
        decimal plotHeight,
        ResolvedScale? scale)
    {
        if (categories.IsDefaultOrEmpty) return;
        var (slot, outerOffset) = CategoryLayout(categories.Length, plotHeight, scale);
        var stride = scale?.LabelSkip is { } labelSkip ? Math.Max(1, labelSkip + 1)
            : slot >= 12m ? 1 : Math.Max(1, (int)Math.Ceiling(12m / Math.Max(1m, slot)));
        var hidden = new List<string>();
        for (var index = 0; index < categories.Length; index++)
        {
            if (index % stride != 0 && index != categories.Length - 1)
            {
                hidden.Add(categories[index]);
                continue;
            }
            var y = Math.Clamp(Top + outerOffset + slot * (index + .5m) + 3m, Top + 9m, Top + plotHeight - 1m);
            builder.AppendLine($"<text class='plot-axis-label' data-axis-index='{index}' x='{N(Left - 6m)}' y='{N(y)}' text-anchor='end' {AxisLabelFont(plan)}>{Esc(Truncate(categories[index], 12))}</text>");
        }
        if (hidden.Count > 0)
            builder.AppendLine($"<desc class='plot-axis-label-occluded'>Additional categories: {Esc(string.Join(", ", hidden))}</desc>");
    }

    private void RenderText(ResolvedMarkLayer layer, int categoryCount,
        in CartesianPlotArea area, ResolvedScale? xScale, ResolvedScale? scale,
        string color, ICollection<SmartLabel> smartLabels, bool transposedAspect = false, ResolvedScale? colorScale = null, ResolvedScale? opacityScale = null)
    {
        if (scale is null) return;
        for (var index = 0; index < layer.Data.Length; index++)
        {
            var datum = layer.Data[index];
            var value = PlotPlanResolver.Number(Channel(datum, FieldChannel.Y) ?? Channel(datum, FieldChannel.Y2) ?? ChartValue.Null());
            if (datum.IsGap || !value.HasValue) continue;
            var text = EncodingText(datum, ConditionalEncodingChannel.Text)
                ?? (Channel(datum, FieldChannel.Text) is { } textValue ? PlotPlanResolver.Display(textValue) : null);
            if (transposedAspect) text = PlotPlanResolver.TextLabel(datum);
            if (string.IsNullOrEmpty(text)) continue;
            var xValue = PositionNumber(Channel(datum, FieldChannel.X));
            var x = xScale is not null && Continuous(xScale) && xValue.HasValue
                ? MapX(xValue.Value, xScale, area)
                : CategoryX(CategoryIndexForDatum(datum, xScale, index), categoryCount, area, xScale);
            x += datum.DisplayOffsetX;
            var y = MapY(value.Value, scale, area.Height) + datum.DisplayOffsetY;
            var labelColor = transposedAspect ? ResolveDatumColor(colorScale, datum, color) : color;
            var fontSize = transposedAspect ? Math.Clamp(EncodingNumber(datum, ConditionalEncodingChannel.Size) ?? 10m, 1m, 100m) : 10m;
            var opacity = Channel(datum, FieldChannel.Opacity) is not null
                ? DatumOpacity(opacityScale, datum, 1m)
                : transposedAspect ? EncodingNumber(datum, ConditionalEncodingChannel.Opacity) : null;
            smartLabels.Add(new SmartLabel(datum.RowIndex, x, y, text, labelColor, 200 + layer.ZIndex, fontSize, opacity));
        }
    }

    private sealed record ArcItem(ResolvedDatum Datum, string Label, decimal Value, bool IsOther = false);

    private void RenderRadialStacks(StringBuilder builder, PlotPlan plan)
    {
        var side = ResolveEffectiveLegendPosition(plan, _options);
        var left = LegendEnabled(plan) && plan.Legend.Length > 1 && side == "LEFT" ? 125m : 16m;
        var right = LegendEnabled(plan) && plan.Legend.Length > 1 && side == "RIGHT" ? 125m : 16m;
        var bottom = LegendEnabled(plan) && plan.Legend.Length > 1 && side == "BOTTOM" ? 34m : 16m;
        var chartTop = _options.EffectiveSuppressTitle ? 10m : 32m;
        var cx = (left + plan.Bounds.Width - right) / 2m;
        var cy = (chartTop + plan.Bounds.Height - bottom) / 2m;
        var outer = Math.Max(1m, Math.Min(plan.Bounds.Width - left - right, plan.Bounds.Height - bottom - chartTop) / 2m - 8m);
        var inner = (plan.Coordinate?.InnerRadius ?? 0m) * outer;
        foreach (var layer in plan.Layers)
            foreach (var datum in layer.Data)
            {
                if (datum.RadialInterval is not { } interval || interval.End <= interval.Start) continue;
                var r0 = inner + (outer - inner) * interval.Start / interval.Maximum;
                var r1 = inner + (outer - inner) * interval.End / interval.Maximum;
                var a = (double)(interval.StartAngle - 90m) * Math.PI / 180d;
                var b = (double)(interval.EndAngle - 90m) * Math.PI / 180d;
                var mid = (a + b) / 2d;
                // Two arcs also represent a full-circle sector without a coincident-endpoint ambiguity.
                var path = $"M {Point(cx, cy, r1, a)} A {N(r1)} {N(r1)} 0 0 1 {Point(cx, cy, r1, mid)} A {N(r1)} {N(r1)} 0 0 1 {Point(cx, cy, r1, b)}";
                path += r0 > 0m
                    ? $" L {Point(cx, cy, r0, b)} A {N(r0)} {N(r0)} 0 0 0 {Point(cx, cy, r0, mid)} A {N(r0)} {N(r0)} 0 0 0 {Point(cx, cy, r0, a)} Z"
                    : $" L {N(cx)} {N(cy)} Z";
                var color = SafePaint(LayerStyle(layer, "COLOR") ?? plan.Series.FirstOrDefault(series => series.Key == layer.SeriesKey)?.Color, "#5470c6");
                builder.AppendLine($"<path class='plot-radial-stack' data-row-index='{datum.RowIndex}' data-radius-start='{N(interval.Start)}' data-radius-end='{N(interval.End)}' d='{path}' fill='{Esc(color)}' stroke='{Esc(_theme.ArcBorder)}' stroke-width='1'><title>{Esc(RadialStackResolver.Description(datum))}</title></path>");
            }
    }

    private void RenderArcs(StringBuilder builder, PlotPlan plan)
    {
        if (plan.Layers.Any(item => item.Mark == MarkKind.Arc && item.Stack != StackMode.None))
        {
            RenderRadialStacks(builder, plan);
            return;
        }
        var layer = plan.Layers.First(item => item.Mark == MarkKind.Arc);
        var rawItems = layer.Data.Where(datum => !datum.IsGap).Select(datum => new ArcItem(
            datum,
            PlotPlanResolver.Display(Channel(datum, FieldChannel.Theta) ?? ChartValue.From("")),
            PlotPlanResolver.Number(Channel(datum, FieldChannel.Radius) ?? ChartValue.Null()) ?? 0m
        )).Where(item => item.Value > 0).ToList();

        // 1. Sort order: SOURCE (default), VALUE_DESC, VALUE_ASC, ALPHA
        var sort = (Style(plan, "SORT") ?? Style(plan, "AXIS_SORT"))?.ToUpperInvariant();
        var items = sort switch
        {
            "VALUE_DESC" or "VALUE" => rawItems.OrderByDescending(x => x.Value).ThenBy(x => x.Label, StringComparer.Ordinal).ToList(),
            "VALUE_ASC" => rawItems.OrderBy(x => x.Value).ThenBy(x => x.Label, StringComparer.Ordinal).ToList(),
            "ALPHA" => rawItems.OrderBy(x => x.Label, StringComparer.OrdinalIgnoreCase).ToList(),
            _ => rawItems
        };

        var total = items.Sum(item => item.Value);
        if (total <= 0) return;

        // 2. Minimum slice threshold / "Other" rollup
        var minSlicePctStr = Style(plan, "MIN_SLICE_PCT");
        var otherLabel = Style(plan, "OTHER_LABEL") ?? "Other";
        if (!string.IsNullOrWhiteSpace(minSlicePctStr) &&
            decimal.TryParse(minSlicePctStr.TrimEnd('%'), NumberStyles.Number, CultureInfo.InvariantCulture, out var minPct) &&
            minPct > 0m)
        {
            var thresholdRatio = minPct >= 1m ? minPct / 100m : minPct;
            var kept = new List<ArcItem>();
            decimal otherTotal = 0m;
            ResolvedDatum? sampleDatum = null;
            foreach (var item in items)
            {
                if (item.Value / total < thresholdRatio)
                {
                    otherTotal += item.Value;
                    sampleDatum ??= item.Datum;
                }
                else
                {
                    kept.Add(item);
                }
            }
            if (otherTotal > 0m && kept.Count > 0)
            {
                kept.Add(new ArcItem(sampleDatum ?? items[0].Datum, otherLabel, otherTotal, true));
                items = kept;
            }
        }

        var legendPosition = ResolveEffectiveLegendPosition(plan, _options);
        var rightReserve = LegendEnabled(plan) && plan.Legend.Length > 1 && legendPosition == "RIGHT" ? 125m : 16m;
        var leftReserve = LegendEnabled(plan) && plan.Legend.Length > 1 && legendPosition == "LEFT" ? 125m : 16m;
        var showLabels = IsEnabled(plan.Style, "DATA_LABELS");
        var labelGutter = showLabels ? 88m : 16m;
        var chartLeft = leftReserve;
        var chartRight = plan.Bounds.Width - rightReserve;
        var cx = (chartLeft + chartRight) / 2m;
        var bottomReserve = LegendEnabled(plan) && plan.Legend.Length > 1 && legendPosition == "BOTTOM" ? 34m : 16m;
        var chartTop = _options.EffectiveSuppressTitle ? 10m : 32m;
        var chartBottom = plan.Bounds.Height - bottomReserve;
        var cy = (chartTop + chartBottom) / 2m;
        var outer = Math.Max(20m, Math.Min((chartRight - chartLeft - labelGutter * 2m) / 2m, (chartBottom - chartTop - 16m) / 2m));
        var inner = (plan.Coordinate?.InnerRadius ?? 0m) * outer;
        var roseMode = IsEnabled(plan.Style, "ROSE_MODE");
        var maximum = items.Max(item => item.Value);
        var labels = new List<ArcLabel>();

        // 3. Start angle: default 12 o'clock (-90° in standard SVG radians)
        var startAngleDeg = plan.Coordinate?.StartAngle;
        if (!startAngleDeg.HasValue)
        {
            var saStr = Style(plan, "START_ANGLE")?.Trim().TrimEnd('°', 'd', 'e', 'g');
            if (decimal.TryParse(saStr, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsedSa))
                startAngleDeg = parsedSa;
        }
        var angle = -Math.PI / 2d + (double)(startAngleDeg ?? 0m) * Math.PI / 180d;

        // 4. Slice borders
        var borderColor = Style(plan, "SLICE_BORDER_COLOR") ?? _theme.ArcBorder;
        var borderWidthStr = Style(plan, "SLICE_BORDER_WIDTH");
        var borderWidth = 2m;
        if (!string.IsNullOrWhiteSpace(borderWidthStr) &&
            decimal.TryParse(borderWidthStr.TrimEnd('p', 'x', 'P', 'X'), NumberStyles.Number, CultureInfo.InvariantCulture, out var bw))
        {
            borderWidth = bw;
        }
        var hasBorder = borderWidth > 0m && !borderColor.Equals("NONE", StringComparison.OrdinalIgnoreCase) && !borderColor.Equals("TRANSPARENT", StringComparison.OrdinalIgnoreCase);
        var strokeAttr = hasBorder
            ? $"stroke='{Esc(borderColor)}' stroke-width='{N(borderWidth)}'"
            : "stroke='none' stroke-width='0'";

        // 5. Slice explosion / pull-out
        var explodeSlice = Style(plan, "EXPLODE");
        var explodeAllStr = Style(plan, "EXPLODE_ALL");
        var explodeDistance = 10m;
        var hasExplodeAll = false;
        if (!string.IsNullOrWhiteSpace(explodeAllStr))
        {
            if (decimal.TryParse(explodeAllStr, NumberStyles.Number, CultureInfo.InvariantCulture, out var dist))
            {
                explodeDistance = dist;
                hasExplodeAll = dist > 0m;
            }
            else if (explodeAllStr.Equals("ON", StringComparison.OrdinalIgnoreCase) || explodeAllStr.Equals("TRUE", StringComparison.OrdinalIgnoreCase))
            {
                hasExplodeAll = true;
            }
        }
        var explodeDistStr = Style(plan, "EXPLODE_DISTANCE");
        if (!string.IsNullOrWhiteSpace(explodeDistStr) &&
            decimal.TryParse(explodeDistStr, NumberStyles.Number, CultureInfo.InvariantCulture, out var ed))
        {
            explodeDistance = ed;
        }

        for (var index = 0; index < items.Count; index++)
        {
            var sweep = roseMode ? 2d * Math.PI / items.Count : 2d * Math.PI * (double)(items[index].Value / total);
            var end = angle + sweep;
            var large = sweep > Math.PI ? 1 : 0;
            var sliceOuter = roseMode ? Math.Max(inner + 2m, outer * (decimal)Math.Sqrt((double)(items[index].Value / maximum))) : outer;

            var isExploded = hasExplodeAll ||
                (!string.IsNullOrWhiteSpace(explodeSlice) && string.Equals(items[index].Label, explodeSlice, StringComparison.OrdinalIgnoreCase));
            var sliceDx = 0m;
            var sliceDy = 0m;
            if (isExploded)
            {
                var midAngle = angle + sweep / 2d;
                sliceDx = explodeDistance * (decimal)Math.Cos(midAngle);
                sliceDy = explodeDistance * (decimal)Math.Sin(midAngle);
            }
            var sliceCx = cx + sliceDx;
            var sliceCy = cy + sliceDy;

            var outerStart = Point(sliceCx, sliceCy, sliceOuter, angle);
            var outerEnd = Point(sliceCx, sliceCy, sliceOuter, end);
            var defaultColor = items[index].IsOther
                ? "#9ca3af"
                : (plan.Palette.FirstOrDefault(item => item.SeriesKey == items[index].Label)?.Color ?? "#5470c6");
            var color = EncodingText(items[index].Datum, ConditionalEncodingChannel.Color) is { } candidate ? SafePaint(candidate, defaultColor) : defaultColor;
            string path;
            if (inner > 0)
            {
                var innerEnd = Point(sliceCx, sliceCy, inner, end);
                var innerStart = Point(sliceCx, sliceCy, inner, angle);
                path = $"M {outerStart} A {N(sliceOuter)} {N(sliceOuter)} 0 {large} 1 {outerEnd} L {innerEnd} A {N(inner)} {N(inner)} 0 {large} 0 {innerStart} Z";
            }
            else path = $"M {N(sliceCx)} {N(sliceCy)} L {outerStart} A {N(sliceOuter)} {N(sliceOuter)} 0 {large} 1 {outerEnd} Z";

            var sliceClass = isExploded ? "plot-arc-slice plot-arc-exploded" : "plot-arc-slice";
            builder.AppendLine($"<path class='{sliceClass}' d='{path}' fill='{Esc(color)}' {strokeAttr} data-row-index='{items[index].Datum.RowIndex}'><title>{Esc(items[index].Label)}: {N(items[index].Value)}</title></path>");

            if (showLabels)
            {
                var midpoint = angle + sweep / 2d;
                var label = $"{items[index].Label}: {FormatDataLabel(items[index].Value, DataFormat(plan), total)}";
                var anchor = PointCoordinates(sliceCx, sliceCy, sliceOuter + 2m, midpoint);
                var elbow = PointCoordinates(sliceCx, sliceCy, outer + 11m, midpoint);
                labels.Add(new ArcLabel(anchor.X, anchor.Y, elbow.X, elbow.Y, label, Math.Cos(midpoint) >= 0d));
            }
            angle = end;
        }
        RenderArcLabels(builder, plan, labels, cx, outer, chartTop, chartBottom);
        RenderArcCenter(builder, plan, total, cx, cy, inner);
        RenderLegend(builder, plan);
    }

    private void RenderArcLabels(StringBuilder builder, PlotPlan plan, IReadOnlyCollection<ArcLabel> labels,
        decimal cx, decimal outer, decimal chartTop, decimal chartBottom)
    {
        if (labels.Count == 0) return;
        const decimal lineHeight = 14m;
        foreach (var side in new[] { false, true })
        {
            var positioned = labels.Where(label => label.IsRight == side)
                .OrderBy(label => label.PreferredY)
                .Select(label => new PositionedArcLabel(label, Math.Clamp(label.PreferredY, chartTop + 8m, chartBottom - 4m)))
                .ToList();
            for (var index = 1; index < positioned.Count; index++)
            {
                var minimumY = positioned[index - 1].Y + lineHeight;
                if (positioned[index].Y < minimumY) positioned[index] = positioned[index] with { Y = minimumY };
            }
            if (positioned.Count > 0)
            {
                var overflow = positioned[^1].Y - (chartBottom - 4m);
                if (overflow > 0m)
                    for (var index = 0; index < positioned.Count; index++)
                        positioned[index] = positioned[index] with { Y = positioned[index].Y - overflow };
            }
            foreach (var item in positioned)
            {
                var textX = cx + (item.Label.IsRight ? outer + 20m : -outer - 20m);
                var lineEndX = textX + (item.Label.IsRight ? -3m : 3m);
                // Arc-label leaders now default OFF and require explicit opt-in.
                if (IsEnabled(plan.Style, "DATA_LABELS:LEADER_LINE"))
                {
                    var leaderColor = SafePaint(Style(plan, "DATA_LABELS:LEADER_LINE:COLOR"), "#9ca3af");
                    var leaderDash = LeaderLineDash(Style(plan, "DATA_LABELS:LEADER_LINE:STYLE"));
                    builder.AppendLine($"<path class='plot-arc-label-leader' d='M {N(item.Label.AnchorX)} {N(item.Label.AnchorY)} L {N(item.Label.ElbowX)} {N(item.Y)} L {N(lineEndX)} {N(item.Y)}' fill='none' stroke='{Esc(leaderColor)}' stroke-width='1'{leaderDash}/>");
                }
                var arcLabelSize = FontSize(Style(plan, "DATA_LABELS:FONT_SIZE"));
                RenderDataLabelBackground(builder, plan, null, textX, item.Y + 3m,
                    item.Label.IsRight ? "start" : "end", arcLabelSize, item.Label.Text);
                builder.AppendLine($"<text class='plot-arc-label' x='{N(textX)}' y='{N(item.Y + 3m)}' text-anchor='{(item.Label.IsRight ? "start" : "end")}' font-size='{N(arcLabelSize)}' fill='{Esc(SafePaint(Style(plan, "DATA_LABELS:COLOR"), _theme.TitleColor))}'>{Esc(item.Label.Text)}</text>");
            }
        }
    }

    private void RenderArcCenter(StringBuilder builder, PlotPlan plan, decimal total, decimal cx, decimal cy, decimal inner)
    {
        if (inner <= 0m) return;
        var centerLabel = Style(plan, "CENTER_LABEL");
        var centerValue = Style(plan, "CENTER_VALUE");
        if (string.IsNullOrWhiteSpace(centerLabel) && string.IsNullOrWhiteSpace(centerValue)) return;
        if (!string.IsNullOrWhiteSpace(centerValue))
        {
            centerValue = centerValue.Equals("TOTAL", StringComparison.OrdinalIgnoreCase)
                ? N(total)
                : centerValue.Replace("{total}", N(total), StringComparison.OrdinalIgnoreCase);
            builder.AppendLine($"<text class='plot-arc-center-value' x='{N(cx)}' y='{N(cy + (string.IsNullOrWhiteSpace(centerLabel) ? 6m : 1m))}' text-anchor='middle' font-size='18' font-weight='700' fill='{Esc(_theme.IsDark ? _theme.TitleColor : "#1f2937")}'>{Esc(centerValue)}</text>");
        }
        if (!string.IsNullOrWhiteSpace(centerLabel))
            builder.AppendLine($"<text class='plot-arc-center-label' x='{N(cx)}' y='{N(cy + (string.IsNullOrWhiteSpace(centerValue) ? 4m : 18m))}' text-anchor='middle' font-size='9' fill='{Esc(_theme.IsDark ? _theme.TextMuted : "#6b7280")}'>{Esc(centerLabel)}</text>");
    }

    private static decimal MapX(decimal value, ResolvedScale scale, decimal plotWidth, decimal plotLeft = Left)
    {
        var (minimum, maximum) = Domain(scale);
        var ratio = Ratio(value, minimum, maximum, scale.Kind);
        return plotLeft + (scale.Reverse ? 1m - ratio : ratio) * plotWidth;
    }

    private static decimal MapX(decimal value, ResolvedScale scale, in CartesianPlotArea area) =>
        MapX(value, scale, area.Width, area.Left);

    /// <summary>Maps a transposed positional value onto the vertical axis in category order, top to bottom.</summary>
    private decimal MapVertical(decimal value, ResolvedScale scale, decimal plotHeight)
    {
        var (minimum, maximum) = Domain(scale);
        var ratio = Ratio(value, minimum, maximum, scale.Kind);
        return Top + (scale.Reverse ? 1m - ratio : ratio) * plotHeight;
    }

    private decimal MapY(decimal value, ResolvedScale scale, decimal plotHeight)
    {
        var (minimum, maximum) = Domain(scale);
        var ratio = Ratio(value, minimum, maximum, scale.Kind);
        return Top + plotHeight - (scale.Reverse ? 1m - ratio : ratio) * plotHeight;
    }

    /// <summary>True when a resolved scale carries a continuous domain that interval endpoints can map onto.</summary>
    private static bool Continuous(ResolvedScale scale) =>
        scale.Kind is ScaleKind.Linear or ScaleKind.Logarithmic or ScaleKind.Time;

    private static (decimal Minimum, decimal Maximum) Domain(ResolvedScale scale)
    {
        var minimum = scale.Domain.Length > 0 ? PositionNumber(scale.Domain[0]) ?? 0m : 0m;
        var maximum = scale.Domain.Length > 1 ? PositionNumber(scale.Domain[^1]) ?? minimum + 1m : minimum + 1m;
        return maximum == minimum ? (minimum, minimum + 1m) : (minimum, maximum);
    }
    private static decimal Ratio(decimal value, decimal minimum, decimal maximum, ScaleKind kind)
    {
        if (kind != ScaleKind.Logarithmic) return (value - minimum) / (maximum - minimum);
        if (value <= 0m || minimum <= 0m || maximum <= 0m) return 0m;
        var minLog = Math.Log10((double)minimum);
        var maxLog = Math.Log10((double)maximum);
        return (decimal)((Math.Log10((double)value) - minLog) / (maxLog - minLog));
    }

    private static readonly SearchValues<char> SvgEscapeChars = SearchValues.Create("&<>'\"");

    private static decimal? Number(ChartValue? value) => value is null ? null : PlotPlanResolver.Number(value);

    private static ChartValue? Channel(ResolvedDatum datum, FieldChannel channel)
    {
        var channels = datum.Channels;
        for (var i = 0; i < channels.Length; i++)
        {
            if (channels[i].Channel == channel)
                return channels[i].Value;
        }
        return null;
    }

    private static string? DisplayChannel(ResolvedDatum datum, FieldChannel channel)
    {
        var channels = datum.Channels;
        for (var i = 0; i < channels.Length; i++)
        {
            if (channels[i].Channel == channel)
                return channels[i].DisplayValue ?? PlotPlanResolver.Display(channels[i].Value);
        }
        return null;
    }

    private static ChartValue? Encoding(ResolvedDatum datum, ConditionalEncodingChannel channel)
    {
        if (datum.Encodings.IsDefault) return null;
        var encodings = datum.Encodings;
        for (var i = 0; i < encodings.Length; i++)
        {
            if (encodings[i].Channel == channel)
                return encodings[i].Value;
        }
        return null;
    }

    private static string? EncodingText(ResolvedDatum datum, ConditionalEncodingChannel channel) => Encoding(datum, channel) is { } value
        ? PlotPlanResolver.Display(value) : null;

    private static decimal? EncodingNumber(ResolvedDatum datum, ConditionalEncodingChannel channel) => Encoding(datum, channel) is { } value
        ? PlotPlanResolver.Number(value) : null;

    private static string FormatDataLabel(decimal value, string? format, decimal? percentageBase = null)
    {
        if (string.IsNullOrWhiteSpace(format)) return N(value);
        var normalized = format.Trim().ToUpperInvariant();
        if (normalized.Length >= 2 && normalized[0] is 'N' or 'C' or 'P' &&
            int.TryParse(normalized[1..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var decimals))
        {
            var amount = normalized[0] == 'P'
                ? percentageBase is > 0m ? value / percentageBase.Value * 100m : value
                : value;
            var text = amount.ToString($"N{Math.Clamp(decimals, 0, 6)}", CultureInfo.InvariantCulture);
            return normalized[0] == 'C' ? "$" + text : normalized[0] == 'P' ? text + "%" : text;
        }
        return N(value);
    }

    private static bool IsEnabled(ImmutableArray<StyleToken> tokens, string name)
    {
        if (tokens.IsDefault) return false;
        for (var i = 0; i < tokens.Length; i++)
        {
            if (tokens[i].Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                var value = tokens[i].Value;
                return value is not null && !value.Equals("OFF", StringComparison.OrdinalIgnoreCase) &&
                    !value.Equals("FALSE", StringComparison.OrdinalIgnoreCase) && value != "0";
            }
        }
        return false;
    }

    private static int AxisLabelAngle(string? value, int automatic) => value?.ToUpperInvariant() switch
    {
        "0" => 0,
        "45" => 45,
        "90" => 90,
        _ => automatic
    };

    private static bool SkipTickLabel(ResolvedScale scale, int index) =>
        scale.LabelSkip is { } skip && skip > 0 && index % (skip + 1) != 0 && index != scale.Ticks.Length - 1;

    private void RenderHorizontalMinorTicks(StringBuilder builder, ResolvedScale scale, in CartesianPlotArea area)
    {
        if (!scale.MinorTicks) return;
        foreach (var value in MinorTickValues(scale))
        {
            var x = MapX(value, scale, area);
            builder.AppendLine($"<line class='plot-minor-tick' x1='{N(x)}' y1='{N(area.Bottom)}' x2='{N(x)}' y2='{N(area.Bottom + 2m)}' stroke='{Esc(_theme.AxisLine)}'/>");
        }
    }

    private void RenderVerticalMinorTicks(StringBuilder builder, ResolvedScale scale, decimal height, decimal x, decimal length)
    {
        if (!scale.MinorTicks) return;
        foreach (var value in MinorTickValues(scale))
        {
            var y = MapY(value, scale, height);
            builder.AppendLine($"<line class='plot-minor-tick' x1='{N(x)}' y1='{N(y)}' x2='{N(x + length / 2m)}' y2='{N(y)}' stroke='{Esc(_theme.AxisLine)}'/>");
        }
    }

    private static IEnumerable<decimal> MinorTickValues(ResolvedScale scale)
    {
        for (var index = 1; index < scale.Ticks.Length; index++)
        {
            var previous = PositionNumber(scale.Ticks[index - 1].Value);
            var current = PositionNumber(scale.Ticks[index].Value);
            if (previous.HasValue && current.HasValue) yield return (previous.Value + current.Value) / 2m;
        }
    }

    private static bool IsEnabledByDefault(ImmutableArray<StyleToken> tokens, string name)
    {
        if (tokens.IsDefault) return true;
        for (var i = 0; i < tokens.Length; i++)
        {
            if (!tokens[i].Name.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
            var value = tokens[i].Value;
            return value is null || !value.Equals("OFF", StringComparison.OrdinalIgnoreCase) &&
                !value.Equals("FALSE", StringComparison.OrdinalIgnoreCase) && value != "0";
        }
        return true;
    }

    private static string? Style(PlotPlan plan, string name)
    {
        var tokens = plan.Style;
        if (tokens.IsDefault) return null;
        for (var i = 0; i < tokens.Length; i++)
        {
            if (tokens[i].Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                return tokens[i].Value;
        }
        return null;
    }

    private static string? DataFormat(PlotPlan plan) => Style(plan, "DATA_LABELS:FORMAT") ?? Style(plan, "FORMAT");

    private static string? LayerStyle(ResolvedMarkLayer layer, string name)
    {
        var tokens = layer.Style;
        if (tokens.IsDefault) return null;
        for (var i = 0; i < tokens.Length; i++)
        {
            if (tokens[i].Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                return tokens[i].Value;
        }
        return null;
    }

    private static ResolvedScale? ColorScale(PlotPlan plan)
    {
        var scales = plan.Scales;
        for (var i = 0; i < scales.Length; i++)
        {
            if (scales[i].Channel == FieldChannel.Color && scales[i].ColorRange is not null)
                return scales[i];
        }
        return null;
    }

    private static decimal? UnitStyle(PlotPlan plan, string name)
    {
        var value = Style(plan, name);
        if (value is null) return null;
        if (!decimal.TryParse(value, NumberStyles.Any, CultureInfo.InvariantCulture, out var number) || number is < 0m or > 1m)
            throw new InvalidOperationException($"{name} must be between zero and one.");
        return number;
    }

    private static string ResolveDatumColor(ResolvedScale? scale, ResolvedDatum datum, string fallback)
    {
        if (EncodingText(datum, ConditionalEncodingChannel.Color) is { } conditional)
            return SafePaint(conditional, fallback);
        if (scale is not null && !scale.DiscreteColors.IsDefaultOrEmpty &&
            Channel(datum, FieldChannel.Color) is { Kind: not ChartValueKind.Null } discreteRaw)
        {
            var key = PlotPlanResolver.Display(discreteRaw);
            foreach (var entry in scale.DiscreteColors)
            {
                if (string.Equals(entry.SeriesKey, key, StringComparison.OrdinalIgnoreCase))
                    return SafePaint(entry.Color, fallback);
            }
        }
        if (scale?.ColorRange is not { } range) return fallback;
        var raw = Channel(datum, FieldChannel.Color);
        var value = raw is null ? null : PlotPlanResolver.Number(raw);
        if (!value.HasValue) return range.NullColor;
        var (minimum, maximum) = Domain(scale);
        var ratio = Math.Clamp(Ratio(value.Value, minimum, maximum, scale.Kind), 0m, 1m);
        if (range.Kind == ColorRangeKind.Diverging && range.Mid is not null)
        {
            var middle = ColorMidOffset(scale, range);
            return ratio <= middle
                ? InterpolateColor(range.Low, range.Mid, middle == 0m ? 0m : ratio / middle)
                : InterpolateColor(range.Mid, range.High, middle == 1m ? 1m : (ratio - middle) / (1m - middle));
        }
        return InterpolateColor(range.Low, range.High, ratio);
    }

    private static decimal DatumOpacity(ResolvedScale? opacityScale, ResolvedDatum datum, decimal fallback)
    {
        if (EncodingNumber(datum, ConditionalEncodingChannel.Opacity) is { } conditional)
            return Math.Clamp(conditional, 0m, 1m);
        if (Channel(datum, FieldChannel.Opacity) is { Kind: not ChartValueKind.Null } raw &&
            PlotPlanResolver.Number(raw) is { } num)
        {
            if (opacityScale is not null)
            {
                var (min, max) = Domain(opacityScale);
                var ratio = Math.Clamp(Ratio(num, min, max, opacityScale.Kind), 0m, 1m);
                if (opacityScale.Reverse) ratio = 1m - ratio;
                return opacityScale.NumericRange is { } range
                    ? Math.Clamp(range.Minimum + (range.Maximum - range.Minimum) * ratio, 0m, 1m)
                    : ratio;
            }
            return Math.Clamp(num, 0m, 1m);
        }
        return Math.Clamp(fallback, 0m, 1m);
    }

    private static string OpacityAttribute(decimal opacity)
    {
        var clamped = Math.Clamp(opacity, 0m, 1m);
        return clamped == 1m ? string.Empty : $" fill-opacity='{N(clamped)}'";
    }

    private static decimal ColorMidOffset(ResolvedScale scale, ResolvedColorRange range)
    {
        if (range.Midpoint is not { } midpoint) return .5m;
        var (minimum, maximum) = Domain(scale);
        return Math.Clamp(Ratio(midpoint, minimum, maximum, scale.Kind), 0m, 1m);
    }

    private static int ParseHexByte(ReadOnlySpan<char> span) =>
        int.Parse(span, NumberStyles.HexNumber, CultureInfo.InvariantCulture);

    internal static string InterpolateColor(string low, string high, decimal ratio)
    {
        ratio = Math.Clamp(ratio, 0m, 1m);
        if (low.Length != 7 || high.Length != 7 || low[0] != '#' || high[0] != '#') return high;
        var rLow = ParseHexByte(low.AsSpan(1, 2));
        var gLow = ParseHexByte(low.AsSpan(3, 2));
        var bLow = ParseHexByte(low.AsSpan(5, 2));

        var rHigh = ParseHexByte(high.AsSpan(1, 2));
        var gHigh = ParseHexByte(high.AsSpan(3, 2));
        var bHigh = ParseHexByte(high.AsSpan(5, 2));

        static int Mix(int first, int second, decimal amount) =>
            (int)Math.Round(first + (second - first) * amount, MidpointRounding.AwayFromZero);

        return $"#{Mix(rLow, rHigh, ratio):X2}{Mix(gLow, gHigh, ratio):X2}{Mix(bLow, bHigh, ratio):X2}";
    }

    internal static string SafePaint(string? candidate, string fallback)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return fallback;
        var value = candidate.Trim();
        if (value.Length is 4 or 7 && value[0] == '#')
        {
            var isHex = true;
            for (var i = 1; i < value.Length; i++)
            {
                if (!Uri.IsHexDigit(value[i])) { isHex = false; break; }
            }
            if (isHex) return value;
        }
        return value.ToLowerInvariant() switch
        {
            "white" or "black" or "transparent" => value.ToLowerInvariant(),
            "red" => "#dc2626",
            "blue" => "#2563eb",
            "cyan" => "#0891b2",
            "green" => "#16a34a",
            "orange" => "#ea580c",
            "purple" => "#9333ea",
            "yellow" => "#ca8a04",
            "gray" or "grey" => "#6b7280",
            _ => fallback
        };
    }

    internal static string DefaultColor(int index) => new[] { "#5470c6", "#91cc75", "#fac858", "#ee6666", "#73c0de", "#3ba272", "#fc8452" }[Math.Abs(index) % 7];
    private static (decimal X, decimal Y) PointCoordinates(decimal cx, decimal cy, decimal radius, double angle) =>
        (cx + radius * (decimal)Math.Cos(angle), cy + radius * (decimal)Math.Sin(angle));
    private static string Point(decimal cx, decimal cy, decimal radius, double angle) => $"{N(cx + radius * (decimal)Math.Cos(angle))} {N(cy + radius * (decimal)Math.Sin(angle))}";
    internal static string N(decimal value) => value.ToString("0.###", CultureInfo.InvariantCulture);
    private static string Truncate(string value, int length) => value.Length <= length ? value : value[..length] + "…";
    private static decimal FontSize(string? candidate, decimal fallback = 9m)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return fallback;
        var trimmed = candidate.Trim();
        if (trimmed.EndsWith("px", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^2];
        return decimal.TryParse(trimmed, NumberStyles.Number, CultureInfo.InvariantCulture, out var size) && size > 0m
            ? size
            : fallback;
    }

    private static string LeaderLineDash(string? style) => style?.ToUpperInvariant() switch
    {
        "DASHED" => " stroke-dasharray='4 3'",
        _ => string.Empty
    };

    private static (decimal Width, string Style, string Color, string Dash)? ParseLabelBorder(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var parts = value.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length != 3) return null;

        decimal? width = null;
        string? style = null;
        string? color = null;

        foreach (var part in parts)
        {
            if (part.EndsWith("px", StringComparison.OrdinalIgnoreCase) &&
                decimal.TryParse(part[..^2], NumberStyles.Number, CultureInfo.InvariantCulture, out var parsedWidth) &&
                parsedWidth is > 0m and <= 12m)
            {
                if (width.HasValue) return null;
                width = parsedWidth;
            }
            else if (part.Equals("solid", StringComparison.OrdinalIgnoreCase) ||
                     part.Equals("dashed", StringComparison.OrdinalIgnoreCase) ||
                     part.Equals("dotted", StringComparison.OrdinalIgnoreCase))
            {
                if (style is not null) return null;
                style = part.ToLowerInvariant();
            }
            else
            {
                if (color is not null) return null;
                var safe = SafePaint(part, string.Empty);
                if (string.IsNullOrEmpty(safe)) return null;
                color = safe;
            }
        }

        if (!width.HasValue || style is null || color is null) return null;

        var dash = style switch
        {
            "dashed" => " stroke-dasharray='4 3'",
            "dotted" => " stroke-dasharray='2 2'",
            _ => string.Empty
        };

        return (width.Value, style, color, dash);
    }

    private void RenderDataLabelBackground(
        StringBuilder builder,
        PlotPlan plan,
        int? rowIndex,
        decimal x,
        decimal y,
        string anchor,
        decimal fontSize,
        string text)
    {
        var background = Style(plan, "DATA_LABELS:LABEL_BACKGROUND");
        var border = Style(plan, "DATA_LABELS:LABEL_BORDER");
        var safeBg = !string.IsNullOrWhiteSpace(background) ? SafePaint(background, string.Empty) : null;
        if (string.IsNullOrEmpty(safeBg)) safeBg = null;
        var parsedBorder = ParseLabelBorder(border);

        if (safeBg is null && parsedBorder is null) return;

        var rowAttr = rowIndex.HasValue ? $" data-row-index='{rowIndex.Value}'" : string.Empty;
        const decimal padX = 4m;
        const decimal padY = 2m;
        var textWidth = Math.Min(200m, Math.Max(8m, text.Length * fontSize * .58m));
        var rectWidth = textWidth + padX * 2m;
        var rectHeight = fontSize + padY * 2m + 2m;
        var rectY = y - fontSize - padY;
        decimal rectX;
        if (anchor.Equals("middle", StringComparison.OrdinalIgnoreCase))
            rectX = x - textWidth / 2m - padX;
        else if (anchor.Equals("end", StringComparison.OrdinalIgnoreCase))
            rectX = x - textWidth - padX;
        else
            rectX = x - padX;

        var bgFill = safeBg ?? "none";
        var borderStroke = parsedBorder.HasValue
            ? $" stroke='{Esc(parsedBorder.Value.Color)}' stroke-width='{N(parsedBorder.Value.Width)}'{parsedBorder.Value.Dash}"
            : " stroke='none'";
        builder.AppendLine($"<rect class='plot-data-label-bg'{rowAttr} x='{N(rectX)}' y='{N(rectY)}' width='{N(rectWidth)}' height='{N(rectHeight)}' rx='2' fill='{Esc(bgFill)}'{borderStroke}/>");
    }

    private static string Esc(string value)
    {
        if (string.IsNullOrEmpty(value) || value.AsSpan().IndexOfAny(SvgEscapeChars) < 0)
            return value;
        return value.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("'", "&apos;").Replace("\"", "&quot;");
    }
}
