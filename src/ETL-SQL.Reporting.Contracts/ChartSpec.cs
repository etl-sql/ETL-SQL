using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace ETL_SQL.Reporting.Semantics;

public enum DataSemanticKind
{
    Quantitative,
    Temporal,
    Nominal,
    Ordinal
}

public enum FieldChannel
{
    X,
    X2,
    XStart,
    XEnd,
    XOffset,
    Y,
    Y2,
    YStart,
    YEnd,
    YOffset,
    Low,
    Q1,
    Median,
    Q3,
    High,
    Mean,
    Open,
    Close,
    ErrorLow,
    ErrorHigh,
    ConfidenceLow,
    ConfidenceHigh,
    Color,
    Opacity,
    Size,
    Shape,
    Theta,
    Radius,
    Longitude,
    Latitude,
    Region,
    Route,
    Text,
    Tooltip,
    Detail,
    Row,
    Column,
    Wrap
}

public enum AxisRole
{
    None,
    Primary,
    Secondary
}

public enum MarkKind
{
    Rect,
    Line,
    Area,
    Point,
    Rule,
    Arc,
    Text,
    Tick
}

public enum CoordinateKind
{
    Cartesian,
    TransposedCartesian,
    Polar,
    Geographic
}

public enum GeographicProjectionKind { Equirectangular, Mercator }
public enum GeographicMapSourceKind { BuiltIn, File }

public sealed record GeographicCoordinateSpec(
    GeographicProjectionKind Projection,
    GeographicMapSourceKind SourceKind,
    string Source,
    string FeatureKey = "name");

public enum ScaleKind
{
    Linear,
    Logarithmic,
    Time,
    Band,
    Point,
    Ordinal,
    Identity
}

public enum ScaleResolutionMode
{
    Shared,
    Independent
}

public enum SortDirection
{
    None,
    Ascending,
    Descending
}

public enum ConditionalEncodingChannel { Color, Opacity, Size, Shape, Text, LineDash }
public enum PredicateKind { Comparison, And, Or, Not, IsNull, IsNotNull, Truthy }
public enum ComparisonKind { Equal, NotEqual, LessThan, LessThanOrEqual, GreaterThan, GreaterThanOrEqual }
public enum PredicateOperandKind { Field, Literal }

public sealed record PredicateOperand(PredicateOperandKind Kind, string? Field, ChartValue? Literal);

public sealed record EncodingPredicate(
    PredicateKind Kind,
    PredicateOperand? Left = null,
    PredicateOperand? Right = null,
    ComparisonKind? Comparison = null,
    EncodingPredicate? First = null,
    EncodingPredicate? Second = null);

public sealed record EncodingConditionSpec(
    ConditionalEncodingChannel Channel,
    EncodingPredicate Predicate,
    ChartValue WhenTrue,
    ChartValue? WhenFalse = null);

public enum NullValuePolicy
{
    Gap,
    Skip,
    Zero,
    Preserve
}

public enum SelectionMode
{
    None,
    Single,
    Multiple,
    Interval
}

public enum InteractionEffect
{
    Highlight,
    Filter,
    SetParameter,
    Drill,
    Navigate
}

public enum BindingSourceKind
{
    Field,
    Datum,
    Value
}

public enum StackMode
{
    None,
    Zero,
    Normalize
}

public enum PositionAdjustmentKind { Identity, Jitter, Nudge }
public enum PositionAdjustmentUnit { Data, Band, Em }
public enum TickOrientation { Auto, Horizontal, Vertical }
public enum ColorRangeKind { Gradient, Diverging }

public sealed record ColorRangeSpec(
    ColorRangeKind Kind,
    string Low,
    string High,
    string? Mid = null,
    decimal? Midpoint = null,
    string NullColor = "#9ca3af");

public sealed record NumericRangeSpec(decimal Minimum, decimal Maximum);

public sealed record PositionAdjustmentSpec(
    PositionAdjustmentKind Kind,
    decimal X = 0m,
    decimal Y = 0m,
    string? StableKeyField = null,
    int Seed = 0,
    PositionAdjustmentUnit Unit = PositionAdjustmentUnit.Band);

public sealed record FieldBinding(
    FieldChannel Channel,
    string? Field,
    DataSemanticKind SemanticKind,
    string? ScaleId = null,
    AxisRole Axis = AxisRole.None,
    SortDirection Sort = SortDirection.None,
    string? Format = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public BindingSourceKind SourceKind { get; init; } = BindingSourceKind.Field;
    public ChartValue? Constant { get; init; }
    public string? Parameter { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public StackMode Stack { get; init; }

    public static FieldBinding Datum(FieldChannel channel, ChartValue value, DataSemanticKind semanticKind,
        string? scaleId = null, AxisRole axis = AxisRole.None, string? parameter = null) =>
        new(channel, null, semanticKind, scaleId, axis)
        {
            SourceKind = BindingSourceKind.Datum,
            Constant = value,
            Parameter = parameter
        };

    public static FieldBinding Value(FieldChannel channel, ChartValue value, DataSemanticKind semanticKind,
        string? parameter = null) => new(channel, null, semanticKind)
        {
            SourceKind = BindingSourceKind.Value,
            Constant = value,
            Parameter = parameter
        };
}

public sealed record MarkLayerSpec(
    string Id,
    MarkKind Mark,
    int ZIndex,
    ImmutableArray<FieldBinding> Bindings,
    ImmutableArray<StyleToken> Style,
    string? LegendTitle = null)
{
    public ImmutableArray<EncodingConditionSpec> Conditions { get; init; } = [];
    public decimal BandSize { get; init; } = .75m;
    public decimal TickThickness { get; init; } = .15m;
    public TickOrientation TickOrientation { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PositionAdjustmentSpec? Position { get; init; }
}

public sealed record StyleToken(string Name, string Value);

public sealed record CoordinateSpec(
    CoordinateKind Kind,
    decimal? StartAngle = null,
    decimal? EndAngle = null,
    decimal? InnerRadius = null,
    decimal? AspectRatio = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GeographicCoordinateSpec? Geography { get; init; }
}

public sealed record ScaleSpec(
    string Id,
    FieldChannel Channel,
    ScaleKind Kind,
    bool IncludeZero,
    ImmutableArray<string> CategoryOrder,
    ChartValue? DomainMinimum = null,
    ChartValue? DomainMaximum = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Reverse = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? MajorTickCount = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] decimal? TickInterval = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool MinorTicks = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? LabelRotation = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? LabelSkip = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] decimal OuterPadding = 0m,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? TickFormat = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? TimeUnit = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Title = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ColorRangeSpec? ColorRange { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public NumericRangeSpec? NumericRange { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<string> DiscreteRange { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<PaletteAssignment> DiscreteColorMap { get; init; }
}

public sealed record ScaleResolutionSpec(
    ScaleResolutionMode X = ScaleResolutionMode.Shared,
    ScaleResolutionMode Y = ScaleResolutionMode.Shared,
    ScaleResolutionMode Color = ScaleResolutionMode.Shared);

public sealed record FacetSpec(
    string? RowField,
    string? ColumnField,
    ScaleResolutionSpec Resolution,
    string? WrapField = null,
    int? Columns = null);

public sealed record FieldFormat(string Field, string? Format, string? NullLabel = null);

public sealed record FormattingSpec(
    string Locale,
    string TimeZone,
    string NullLabel,
    ImmutableArray<FieldFormat> Fields);

public sealed record FieldNullPolicy(string Field, NullValuePolicy Policy);

public sealed record NullHandlingSpec(
    NullValuePolicy Default,
    ImmutableArray<FieldNullPolicy> Fields);

public sealed record SelectionSpec(string Id, SelectionMode Mode, ImmutableArray<string> Fields);

public sealed record InteractionBinding(
    string Trigger,
    InteractionEffect Effect,
    string? Target = null,
    string? Parameter = null);

public sealed record InteractionSpec(
    ImmutableArray<SelectionSpec> Selections,
    ImmutableArray<InteractionBinding> Bindings);

public sealed record ThemeSpec(string Name, ImmutableArray<StyleToken> Tokens);

public sealed record AccessibilitySpec(
    string Label,
    string? Description,
    string? SummaryTemplate,
    bool IncludeDataTableFallback);

public sealed record ChartSpec(
    string Schema,
    int Version,
    string Id,
    string? Title,
    string DataReference,
    ImmutableArray<FieldBinding> Bindings,
    ImmutableArray<MarkLayerSpec> Layers,
    CoordinateSpec Coordinate,
    ImmutableArray<ScaleSpec> Scales,
    ScaleResolutionSpec ScaleResolution,
    FacetSpec? Facet,
    FormattingSpec Formatting,
    NullHandlingSpec NullHandling,
    InteractionSpec Interactions,
    ThemeSpec Theme,
    AccessibilitySpec Accessibility) : IVersionedChartContract
{
    public static ChartSpec Create(
        string id,
        string dataReference,
        ImmutableArray<FieldBinding> bindings,
        ImmutableArray<MarkLayerSpec> layers,
        CoordinateSpec coordinate,
        ImmutableArray<ScaleSpec> scales,
        FormattingSpec formatting,
        NullHandlingSpec nullHandling,
        ThemeSpec theme,
        AccessibilitySpec accessibility,
        string? title = null,
        ScaleResolutionSpec? scaleResolution = null,
        FacetSpec? facet = null,
        InteractionSpec? interactions = null) => new(
            UsesConnectedLineBandNudge(coordinate, layers, facet) ? ChartContractVersions.ConnectedLineBandNudgeChartSpecSchema : UsesConnectedAreaRibbonEmNudge(coordinate, layers, facet) ? ChartContractVersions.ConnectedAreaRibbonEmNudgeChartSpecSchema : UsesConnectedAreaZeroEmNudge(coordinate, layers, facet) ? ChartContractVersions.ConnectedAreaZeroEmNudgeChartSpecSchema : UsesConnectedEmNudge(coordinate, layers, facet) ? ChartContractVersions.ConnectedLineEmNudgeChartSpecSchema : UsesTransposedConfidence(coordinate, layers) ? ChartContractVersions.TransposedConfidenceChartSpecSchema : UsesOrdinaryAreaInterpolation(coordinate, layers) ? ChartContractVersions.OrdinaryAreaInterpolationChartSpecSchema : UsesOrdinaryInterpolation(coordinate, layers) ? ChartContractVersions.OrdinaryInterpolationChartSpecSchema : UsesConnectedInterpolation(coordinate, layers) ? ChartContractVersions.InterpolatedConnectedChartSpecSchema : UsesConnectedDecorations(coordinate, layers) ? ChartContractVersions.DecoratedConnectedChartSpecSchema : UsesTransposedConnections(coordinate, layers) ? ChartContractVersions.TransposedConnectedChartSpecSchema : UsesZeroConditions(coordinate, layers) ? ChartContractVersions.ZeroConnectedChartSpecSchema : UsesConnectedComposition(coordinate, layers, facet) ? ChartContractVersions.ConnectedCompositionChartSpecSchema : UsesTransposedAreaAspect(coordinate, layers) ? ChartContractVersions.TransposedAreaChartSpecSchema : UsesConnectConditions(coordinate, layers) ? ChartContractVersions.ConnectChartSpecSchema : layers.Any(layer => IsConnectedConditionLayer(coordinate, layer)) ? ChartContractVersions.ConnectedChartSpecSchema : ChartContractVersions.ChartSpecSchema,
            UsesConnectedLineBandNudge(coordinate, layers, facet) ? ChartContractVersions.ConnectedLineBandNudgeChartSpecVersion : UsesConnectedAreaRibbonEmNudge(coordinate, layers, facet) ? ChartContractVersions.ConnectedAreaRibbonEmNudgeChartSpecVersion : UsesConnectedAreaZeroEmNudge(coordinate, layers, facet) ? ChartContractVersions.ConnectedAreaZeroEmNudgeChartSpecVersion : UsesConnectedEmNudge(coordinate, layers, facet) ? ChartContractVersions.ConnectedLineEmNudgeChartSpecVersion : UsesTransposedConfidence(coordinate, layers) ? ChartContractVersions.TransposedConfidenceChartSpecVersion : UsesOrdinaryAreaInterpolation(coordinate, layers) ? ChartContractVersions.OrdinaryAreaInterpolationChartSpecVersion : UsesOrdinaryInterpolation(coordinate, layers) ? ChartContractVersions.OrdinaryInterpolationChartSpecVersion : UsesConnectedInterpolation(coordinate, layers) ? ChartContractVersions.InterpolatedConnectedChartSpecVersion : UsesConnectedDecorations(coordinate, layers) ? ChartContractVersions.DecoratedConnectedChartSpecVersion : UsesTransposedConnections(coordinate, layers) ? ChartContractVersions.TransposedConnectedChartSpecVersion : UsesZeroConditions(coordinate, layers) ? ChartContractVersions.ZeroConnectedChartSpecVersion : UsesConnectedComposition(coordinate, layers, facet) ? ChartContractVersions.ConnectedCompositionChartSpecVersion : UsesTransposedAreaAspect(coordinate, layers) ? ChartContractVersions.TransposedAreaChartSpecVersion : UsesConnectConditions(coordinate, layers) ? ChartContractVersions.ConnectChartSpecVersion : layers.Any(layer => IsConnectedConditionLayer(coordinate, layer)) ? ChartContractVersions.ConnectedChartSpecVersion : ChartContractVersions.ChartSpecCurrent,
            id,
            title,
            dataReference,
            bindings,
            layers,
            coordinate,
            scales,
            scaleResolution ?? new ScaleResolutionSpec(),
            facet,
            formatting,
            nullHandling,
            interactions ?? new InteractionSpec([], []),
            theme,
            accessibility);

    public void Validate()
    {
        var connected = Layers.Any(layer => IsConnectedConditionLayer(Coordinate, layer));
        var connect = UsesConnectConditions(Coordinate, Layers);
        ChartContractValidation.RequireVersion(Schema, Version, HasConnectedLineBandNudge ? ChartContractVersions.ConnectedLineBandNudgeChartSpecSchema : HasConnectedAreaRibbonEmNudge ? ChartContractVersions.ConnectedAreaRibbonEmNudgeChartSpecSchema : HasConnectedAreaZeroEmNudge ? ChartContractVersions.ConnectedAreaZeroEmNudgeChartSpecSchema : HasConnectedEmNudge ? ChartContractVersions.ConnectedLineEmNudgeChartSpecSchema : HasTransposedConfidence ? ChartContractVersions.TransposedConfidenceChartSpecSchema : HasOrdinaryAreaInterpolation ? ChartContractVersions.OrdinaryAreaInterpolationChartSpecSchema : HasOrdinaryInterpolation ? ChartContractVersions.OrdinaryInterpolationChartSpecSchema : HasConnectedInterpolation ? ChartContractVersions.InterpolatedConnectedChartSpecSchema : HasConnectedDecorations ? ChartContractVersions.DecoratedConnectedChartSpecSchema : IsTransposedConnected ? ChartContractVersions.TransposedConnectedChartSpecSchema : UsesZeroConditions(Coordinate, Layers) ? ChartContractVersions.ZeroConnectedChartSpecSchema : IsConnectedComposition ? ChartContractVersions.ConnectedCompositionChartSpecSchema : IsTransposedAreaAspect ? ChartContractVersions.TransposedAreaChartSpecSchema : connect ? ChartContractVersions.ConnectChartSpecSchema : connected ? ChartContractVersions.ConnectedChartSpecSchema : ChartContractVersions.ChartSpecSchema,
            HasConnectedLineBandNudge ? ChartContractVersions.ConnectedLineBandNudgeChartSpecVersion : HasConnectedAreaRibbonEmNudge ? ChartContractVersions.ConnectedAreaRibbonEmNudgeChartSpecVersion : HasConnectedAreaZeroEmNudge ? ChartContractVersions.ConnectedAreaZeroEmNudgeChartSpecVersion : HasConnectedEmNudge ? ChartContractVersions.ConnectedLineEmNudgeChartSpecVersion : HasTransposedConfidence ? ChartContractVersions.TransposedConfidenceChartSpecVersion : HasOrdinaryAreaInterpolation ? ChartContractVersions.OrdinaryAreaInterpolationChartSpecVersion : HasOrdinaryInterpolation ? ChartContractVersions.OrdinaryInterpolationChartSpecVersion : HasConnectedInterpolation ? ChartContractVersions.InterpolatedConnectedChartSpecVersion : HasConnectedDecorations ? ChartContractVersions.DecoratedConnectedChartSpecVersion : IsTransposedConnected ? ChartContractVersions.TransposedConnectedChartSpecVersion : UsesZeroConditions(Coordinate, Layers) ? ChartContractVersions.ZeroConnectedChartSpecVersion : IsConnectedComposition ? ChartContractVersions.ConnectedCompositionChartSpecVersion : IsTransposedAreaAspect ? ChartContractVersions.TransposedAreaChartSpecVersion : connect ? ChartContractVersions.ConnectChartSpecVersion : connected ? ChartContractVersions.ConnectedChartSpecVersion : ChartContractVersions.ChartSpecCurrent, nameof(ChartSpec));
        ChartContractValidation.RequireName(Id, nameof(Id));
        ChartContractValidation.RequireName(DataReference, nameof(DataReference));
        ChartContractValidation.RequireUnique(Layers.Select(layer => layer.Id), "layer id");
        ChartContractValidation.RequireUnique(Scales.Select(scale => scale.Id), "scale id");

        if (Layers.IsDefaultOrEmpty)
            throw new InvalidDataException("A ChartSpec must contain at least one mark layer.");
        if (IsConnectedComposition)
        {
            if (Coordinate.Kind is not (CoordinateKind.Cartesian or CoordinateKind.TransposedCartesian) || Layers.Any(layer => layer.Bindings.Any(binding => binding.Stack != StackMode.None || binding.Channel == FieldChannel.Y2 || binding.Axis == AxisRole.Secondary)))
                throw new InvalidDataException("Connected compositions require Cartesian or transposed Cartesian coordinates, primary axes and unstacked layers.");
            var axes = ResolveConnectedAxes()!;
            if (Layers.Any(layer => layer.Mark is (MarkKind.Line or MarkKind.Area) && !layer.Conditions.IsDefaultOrEmpty &&
                layer.Bindings.Any(binding => binding.Channel == FieldChannel.Y) && layer.Style.Any(token => token.Name.Equals("nullHandling", StringComparison.OrdinalIgnoreCase) && token.Value.Equals("ZERO", StringComparison.OrdinalIgnoreCase))))
            {
                var y = Scales.First(scale => scale.Id.Equals(axes.YScaleId, StringComparison.OrdinalIgnoreCase));
                if (y.DomainMinimum is { } minimum && (minimum.Decimal is > 0m || minimum.Integer is > 0L || minimum.FloatingPoint is > 0d) ||
                    y.DomainMaximum is { } maximum && (maximum.Decimal is < 0m || maximum.Integer is < 0L || maximum.FloatingPoint is < 0d))
                    throw new InvalidDataException("Connected ZERO scalar Y requires a linear Y domain containing zero.");
            }
        }
        if (Coordinate.Kind == CoordinateKind.Polar && Layers.Any(layer => layer.Bindings.Any(binding => binding.Stack != StackMode.None)))
        {
            if (Facet is not null || Layers.Any(layer => layer.Mark != MarkKind.Arc || layer.Position is not (null or { Kind: PositionAdjustmentKind.Identity }) || !layer.Conditions.IsDefaultOrEmpty))
                throw new InvalidDataException("Radial stacking requires ARC layers, IDENTITY, no CONDITIONS, and no FACET.");
            if ((Coordinate.EndAngle ?? (Coordinate.StartAngle ?? 0m) + 360m) - (Coordinate.StartAngle ?? 0m) is <= 0m or > 360m)
                throw new InvalidDataException("Radial stacking requires an angular sweep greater than zero and at most 360 degrees.");
            if (Scales.Any(scale => scale.Channel == FieldChannel.Radius && (scale.Kind != ScaleKind.Linear || scale.DomainMinimum is not null || scale.DomainMaximum is not null || scale.Reverse)))
                throw new InvalidDataException("Radial stacking owns the zero-based linear RADIUS domain; custom bounds or reversal are not supported.");
            foreach (var layer in Layers)
                if (layer.Bindings.FirstOrDefault(binding => binding.Channel == FieldChannel.Theta)?.SemanticKind is not (DataSemanticKind.Nominal or DataSemanticKind.Ordinal) ||
                    layer.Bindings.FirstOrDefault(binding => binding.Channel == FieldChannel.Radius)?.Stack is not (StackMode.Zero or StackMode.Normalize) ||
                    layer.Bindings.Any(binding => binding.Channel is not (FieldChannel.Theta or FieldChannel.Radius or FieldChannel.Color) || binding.SourceKind == BindingSourceKind.Value || binding.Channel == FieldChannel.Color && binding.SemanticKind is not (DataSemanticKind.Nominal or DataSemanticKind.Ordinal)))
                    throw new InvalidDataException("Radial stacking requires categorical THETA and stacked quantitative RADIUS, with optional nominal COLOR only.");
            if (Layers.SelectMany(layer => layer.Bindings).Where(binding => binding.Stack != StackMode.None).Select(binding => binding.Stack).Distinct().Count() != 1)
                throw new InvalidDataException("Radial stacking requires one shared STACK mode.");
        }
        if (Coordinate.Kind == CoordinateKind.Polar && Coordinate.InnerRadius is < 0m or >= 1m)
            throw new InvalidDataException("Polar inner radius must be at least zero and less than one.");
        if (Coordinate.Kind == CoordinateKind.Geographic)
        {
            if (Coordinate.Geography is null)
                throw new InvalidDataException("Geographic coordinates require a geography contract.");
            ChartContractValidation.RequireName(Coordinate.Geography.Source, "geographic map source");
            ChartContractValidation.RequireName(Coordinate.Geography.FeatureKey, "geographic feature key");
            if (Facet is not null)
                throw new InvalidDataException("Geographic coordinates do not support facets.");
        }
        else if (Coordinate.Geography is not null)
            throw new InvalidDataException("A geography contract requires Geographic coordinates.");
        if (Coordinate.AspectRatio is <= 0m)
            throw new InvalidDataException("Cartesian ASPECT_RATIO must be greater than zero.");
        if (Coordinate.AspectRatio is not null || IsTransposedConnected)
        {
            var transposedCompositionLabel = IsTransposedConnected ? "TRANSPOSED_CARTESIAN connected composition" : "TRANSPOSED_CARTESIAN ASPECT_RATIO";
            if (Coordinate.Kind is not (CoordinateKind.Cartesian or CoordinateKind.TransposedCartesian))
                throw new InvalidDataException("ASPECT_RATIO requires CARTESIAN or TRANSPOSED_CARTESIAN coordinates.");
            var axes = ResolveCartesianAxes();
            var xScale = Scales.FirstOrDefault(scale => axes is null ? scale.Channel == FieldChannel.X : scale.Id.Equals(axes.XScaleId, StringComparison.OrdinalIgnoreCase));
            var yScale = Scales.FirstOrDefault(scale => axes is null ? scale.Channel == FieldChannel.Y : scale.Id.Equals(axes.YScaleId, StringComparison.OrdinalIgnoreCase));
            if (xScale?.Kind is not (ScaleKind.Linear or ScaleKind.Logarithmic) ||
                yScale?.Kind is not (ScaleKind.Linear or ScaleKind.Logarithmic))
                throw new InvalidDataException("ASPECT_RATIO requires continuous quantitative primary X and Y scales.");
            if (Coordinate.Kind == CoordinateKind.TransposedCartesian && Layers.Any(layer =>
                layer.Mark is not (MarkKind.Point or MarkKind.Text or MarkKind.Rule or MarkKind.Rect or MarkKind.Line or MarkKind.Area) ||
                layer.Position is not (null or { Kind: PositionAdjustmentKind.Identity } or { Kind: PositionAdjustmentKind.Jitter } or
                { Kind: PositionAdjustmentKind.Nudge, Unit: PositionAdjustmentUnit.Em or PositionAdjustmentUnit.Band or PositionAdjustmentUnit.Data }) ||
                layer.Bindings.Any(binding => binding.Stack != StackMode.None ||
                    binding.Channel == FieldChannel.Y2)))
                throw new InvalidDataException($"{transposedCompositionLabel} supports POINT, TEXT, supported LINE/AREA/RECT and RULE layers without stacking or secondary axes.");
            if (Coordinate.Kind == CoordinateKind.TransposedCartesian)
                foreach (var layer in Layers.Where(layer => layer.Mark is MarkKind.Rule or MarkKind.Rect or MarkKind.Line or MarkKind.Area))
                {
                    var bindings = layer.Bindings.Where(binding => binding.Channel is not (FieldChannel.Row or FieldChannel.Column or FieldChannel.Wrap)).ToArray();
                    var channels = bindings.Select(binding => binding.Channel).ToHashSet();
                    if (layer.Mark is (MarkKind.Line or MarkKind.Area) && !layer.Conditions.IsDefaultOrEmpty) continue;
                    if (layer.Mark == MarkKind.Area)
                    {
                        var ribbon = channels.SetEquals([FieldChannel.X, FieldChannel.YStart, FieldChannel.YEnd]) ||
                            Coordinate.AspectRatio is not null && channels.SetEquals([FieldChannel.X, FieldChannel.ConfidenceLow, FieldChannel.ConfidenceHigh]);
                        var baseline = layer.Style.FirstOrDefault(style => style.Name.Equals("areaBaseline", StringComparison.OrdinalIgnoreCase));
                        if ((!ribbon && !channels.SetEquals([FieldChannel.X, FieldChannel.Y])) ||
                            (ribbon ? baseline is not null : !string.Equals(baseline?.Value, "ZERO", StringComparison.OrdinalIgnoreCase) || yScale?.Kind != ScaleKind.Linear) ||
                            !(layer.Position is null or { Kind: PositionAdjustmentKind.Identity } || Coordinate.AspectRatio is not null && layer.Position is ({ Kind: PositionAdjustmentKind.Jitter } or { Kind: PositionAdjustmentKind.Nudge, Unit: PositionAdjustmentUnit.Em or PositionAdjustmentUnit.Band or PositionAdjustmentUnit.Data })) || !layer.Conditions.IsDefaultOrEmpty ||
                            !layer.Style.Any(style => style.Name.Equals("nullHandling", StringComparison.OrdinalIgnoreCase) && style.Value.Equals("GAP", StringComparison.OrdinalIgnoreCase)) ||
                            !layer.Style.Any(style => style.Name.Equals("INTERPOLATION", StringComparison.OrdinalIgnoreCase) && (style.Value.Equals("LINEAR", StringComparison.OrdinalIgnoreCase) || Coordinate.AspectRatio is not null && ResolvedConnectionGeometry.Supports(style.Value))) ||
                            bindings.Any(binding => binding.SemanticKind != DataSemanticKind.Quantitative || binding.SourceKind is not (BindingSourceKind.Field or BindingSourceKind.Datum)))
                            throw new InvalidDataException($"{transposedCompositionLabel} AREA requires quantitative field/DATUM X/Y with AREA_BASELINE = ZERO and a linear Y scale, or X/Y_START/Y_END with no baseline (also X/CONFIDENCE_LOW/CONFIDENCE_HIGH with ASPECT_RATIO); IDENTITY (or JITTER/NUDGE UNIT EM/BAND/DATA with ASPECT_RATIO), GAP, LINEAR interpolation (or SMOOTH/STEP_BEFORE/STEP_AFTER with ASPECT_RATIO) and no CONDITIONS.");
                        continue;
                    }
                    if (layer.Mark == MarkKind.Line)
                    {
                        if (!channels.SetEquals([FieldChannel.X, FieldChannel.Y]) ||
                            !(layer.Position is null or { Kind: PositionAdjustmentKind.Identity } || Coordinate.AspectRatio is not null && layer.Position is ({ Kind: PositionAdjustmentKind.Jitter } or { Kind: PositionAdjustmentKind.Nudge, Unit: PositionAdjustmentUnit.Em or PositionAdjustmentUnit.Band or PositionAdjustmentUnit.Data })) || !layer.Conditions.IsDefaultOrEmpty ||
                            !layer.Style.Any(style => style.Name.Equals("nullHandling", StringComparison.OrdinalIgnoreCase) && style.Value.Equals("GAP", StringComparison.OrdinalIgnoreCase)) ||
                            !layer.Style.Any(style => style.Name.Equals("INTERPOLATION", StringComparison.OrdinalIgnoreCase) && (style.Value.Equals("LINEAR", StringComparison.OrdinalIgnoreCase) || Coordinate.AspectRatio is not null && ResolvedConnectionGeometry.Supports(style.Value))) ||
                            bindings.Any(binding => binding.SemanticKind != DataSemanticKind.Quantitative || binding.SourceKind is not (BindingSourceKind.Field or BindingSourceKind.Datum)))
                            throw new InvalidDataException($"{transposedCompositionLabel} LINE requires exactly quantitative field/DATUM X/Y bindings, IDENTITY (or JITTER/NUDGE UNIT EM/BAND/DATA with ASPECT_RATIO), NULL_HANDLING = GAP, STYLE INTERPOLATION = LINEAR (or SMOOTH/STEP_BEFORE/STEP_AFTER with ASPECT_RATIO), and no CONDITIONS.");
                        continue;
                    }
                    if (layer.Mark == MarkKind.Rect)
                    {
                        if (!channels.SetEquals([FieldChannel.XStart, FieldChannel.XEnd, FieldChannel.YStart, FieldChannel.YEnd]) ||
                            layer.Position is not (null or { Kind: PositionAdjustmentKind.Identity } or { Kind: PositionAdjustmentKind.Jitter } or { Kind: PositionAdjustmentKind.Nudge, Unit: PositionAdjustmentUnit.Em or PositionAdjustmentUnit.Band or PositionAdjustmentUnit.Data }) || !layer.Conditions.IsDefaultOrEmpty ||
                            bindings.Any(binding => binding.SemanticKind != DataSemanticKind.Quantitative ||
                                binding.SourceKind is not (BindingSourceKind.Field or BindingSourceKind.Datum)))
                            throw new InvalidDataException($"{transposedCompositionLabel} RECT requires exactly four quantitative field/DATUM X_START/X_END/Y_START/Y_END bindings, IDENTITY, JITTER or NUDGE UNIT EM/BAND/DATA, and no CONDITIONS.");
                        continue;
                    }
                    var ranged = channels.SetEquals([FieldChannel.X, FieldChannel.YStart, FieldChannel.YEnd]) ||
                        channels.SetEquals([FieldChannel.Y, FieldChannel.XStart, FieldChannel.XEnd]) ||
                        channels.SetEquals([FieldChannel.XStart, FieldChannel.XEnd, FieldChannel.YStart, FieldChannel.YEnd]);
                    if (ranged)
                    {
                        if (layer.Position is not (null or { Kind: PositionAdjustmentKind.Identity } or { Kind: PositionAdjustmentKind.Jitter } or
                            { Kind: PositionAdjustmentKind.Nudge, Unit: PositionAdjustmentUnit.Em or PositionAdjustmentUnit.Band or PositionAdjustmentUnit.Data }) || !layer.Conditions.IsDefaultOrEmpty ||
                            bindings.Any(binding => binding.SemanticKind != DataSemanticKind.Quantitative ||
                                binding.SourceKind is not (BindingSourceKind.Field or BindingSourceKind.Datum)))
                            throw new InvalidDataException($"{transposedCompositionLabel} RULE segments require quantitative field/DATUM bindings, IDENTITY, JITTER or NUDGE UNIT EM/BAND/DATA, and no CONDITIONS.");
                        continue;
                    }
                    if (layer.Position is not (null or { Kind: PositionAdjustmentKind.Identity } or { Kind: PositionAdjustmentKind.Jitter } or
                        { Kind: PositionAdjustmentKind.Nudge, Unit: PositionAdjustmentUnit.Em or PositionAdjustmentUnit.Band or PositionAdjustmentUnit.Data }) || !layer.Conditions.IsDefaultOrEmpty ||
                        bindings.Length != 1 || bindings[0].Channel is not (FieldChannel.X or FieldChannel.Y) ||
                        bindings[0].SourceKind is not (BindingSourceKind.Datum or BindingSourceKind.Field) || bindings[0].SemanticKind != DataSemanticKind.Quantitative ||
                        layer.Position is { Kind: PositionAdjustmentKind.Nudge or PositionAdjustmentKind.Jitter } position &&
                        (bindings[0].Channel == FieldChannel.X ? position.Y != 0m : position.X != 0m))
                        throw new InvalidDataException($"{transposedCompositionLabel} RULE requires one quantitative field or DATUM X or Y binding, IDENTITY, JITTER or NUDGE UNIT EM/BAND/DATA along the bound axis only, and no CONDITIONS or other encodings.");
                }
        }
        if (Facet is not null)
        {
            if (string.IsNullOrWhiteSpace(Facet.RowField) && string.IsNullOrWhiteSpace(Facet.ColumnField) && string.IsNullOrWhiteSpace(Facet.WrapField))
                throw new InvalidDataException("A facet must declare ROW, COLUMN, or WRAP.");
            if (Facet.WrapField is not null && (Facet.RowField is not null || Facet.ColumnField is not null))
                throw new InvalidDataException("FACET WRAP is mutually exclusive with ROW and COLUMN.");
            if (Facet.Columns is not null && Facet.WrapField is null)
                throw new InvalidDataException("FACET COLUMNS may be used only with WRAP.");
            if (Facet.Columns is < 1 or > 12)
                throw new InvalidDataException("FACET COLUMNS must be between 1 and 12.");
            if (Facet.RowField is not null && Facet.RowField.Equals(Facet.ColumnField, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Facet row and column fields must be different.");
        }

        var scaleIds = Scales.Select(scale => scale.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var scale in Scales)
        {
            ChartContractValidation.RequireName(scale.Id, "scale id");
            if (scale.CategoryOrder.IsDefault)
                throw new InvalidDataException($"Scale '{scale.Id}' category order must be initialized.");
            scale.DomainMinimum?.Validate();
            scale.DomainMaximum?.Validate();
            if (scale.Kind == ScaleKind.Logarithmic && scale.IncludeZero)
                throw new InvalidDataException($"Logarithmic scale '{scale.Id}' cannot include zero.");
            if (scale.ColorRange is { } range)
            {
                if ((scale.Channel != FieldChannel.Color && scale.Channel != FieldChannel.Size) || scale.Kind is not (ScaleKind.Linear or ScaleKind.Logarithmic))
                    throw new InvalidDataException($"Scale '{scale.Id}' color RANGE requires a quantitative COLOR linear/logarithmic scale.");
                ValidatePortableColor(range.Low, scale.Id);
                ValidatePortableColor(range.High, scale.Id);
                ValidatePortableColor(range.NullColor, scale.Id);
                if (range.Kind == ColorRangeKind.Diverging && (range.Mid is null || range.Midpoint is null))
                    throw new InvalidDataException($"DIVERGING range on scale '{scale.Id}' requires MID and MIDPOINT.");
                if (range.Mid is not null) ValidatePortableColor(range.Mid, scale.Id);
                if (!Bindings.Concat(Layers.SelectMany(layer => layer.Bindings)).Any(binding =>
                    binding.ScaleId == scale.Id && (binding.Channel == FieldChannel.Color || binding.Channel == FieldChannel.Size) && binding.SemanticKind == DataSemanticKind.Quantitative))
                    throw new InvalidDataException($"Scale '{scale.Id}' color RANGE requires a quantitative COLOR binding.");
            }
            if (scale.NumericRange is { } numRange)
            {
                if (scale.Channel is not (FieldChannel.Size or FieldChannel.Opacity) || scale.Kind is not (ScaleKind.Linear or ScaleKind.Logarithmic))
                    throw new InvalidDataException($"Scale '{scale.Id}' numeric RANGE requires a linear/logarithmic SIZE or OPACITY scale.");
                if (numRange.Minimum < 0m || (scale.Channel == FieldChannel.Opacity && numRange.Maximum > 1m) || numRange.Maximum < numRange.Minimum)
                    throw new InvalidDataException($"Scale '{scale.Id}' numeric RANGE bounds are invalid.");
            }
            if (!scale.DiscreteRange.IsDefaultOrEmpty)
            {
                if (scale.Channel != FieldChannel.Color || scale.Kind is not (ScaleKind.Ordinal or ScaleKind.Band or ScaleKind.Point))
                    throw new InvalidDataException($"Scale '{scale.Id}' discrete RANGE requires a categorical COLOR scale.");
                foreach (var color in scale.DiscreteRange) ValidatePortableColor(color, scale.Id);
            }
            if (!scale.DiscreteColorMap.IsDefaultOrEmpty)
            {
                if (scale.Channel != FieldChannel.Color || scale.Kind is not (ScaleKind.Ordinal or ScaleKind.Band or ScaleKind.Point))
                    throw new InvalidDataException($"Scale '{scale.Id}' discrete color map requires a categorical COLOR scale.");
                foreach (var entry in scale.DiscreteColorMap) ValidatePortableColor(entry.Color, scale.Id);
            }
        }
        foreach (var binding in Bindings.Concat(Layers.SelectMany(layer => layer.Bindings)))
        {
            if (binding.SourceKind == BindingSourceKind.Field)
            {
                ChartContractValidation.RequireName(binding.Field, "binding field");
                if (binding.Constant is not null || binding.Parameter is not null)
                    throw new InvalidDataException("A field binding cannot carry a constant or parameter dependency.");
            }
            else
            {
                if (binding.Field is not null)
                    throw new InvalidDataException($"A {binding.SourceKind.ToString().ToUpperInvariant()} binding cannot name a source field.");
                if (binding.Constant is null)
                    throw new InvalidDataException($"A {binding.SourceKind.ToString().ToUpperInvariant()} binding requires a typed constant.");
                binding.Constant.Validate();
                ValidateConstant(binding);
                if (binding.SourceKind == BindingSourceKind.Value && binding.ScaleId is not null)
                    throw new InvalidDataException("A VALUE binding bypasses data scales and cannot declare SCALE.");
                if (binding.SourceKind == BindingSourceKind.Value && binding.Axis != AxisRole.None)
                    throw new InvalidDataException("A VALUE binding cannot declare an axis.");
                if (binding.SourceKind == BindingSourceKind.Value && binding.Channel is FieldChannel.X or FieldChannel.X2 or FieldChannel.XStart or FieldChannel.XEnd or FieldChannel.Y or FieldChannel.Y2 or FieldChannel.YStart or FieldChannel.YEnd or FieldChannel.ErrorLow or FieldChannel.ErrorHigh or FieldChannel.ConfidenceLow or FieldChannel.ConfidenceHigh or FieldChannel.Mean)
                    throw new InvalidDataException($"A visual-range VALUE cannot bind positional channel {binding.Channel}.");
            }
            if (binding.ScaleId is not null && !scaleIds.Contains(binding.ScaleId))
                throw new InvalidDataException($"Binding scale '{binding.ScaleId}' is not declared by the ChartSpec.");
            if (binding.ScaleId is not null)
            {
                var scale = Scales.First(item => item.Id.Equals(binding.ScaleId, StringComparison.OrdinalIgnoreCase));
                if (!CompatibleScaleChannel(scale.Channel, binding.Channel))
                    throw new InvalidDataException($"Binding channel {binding.Channel} is incompatible with scale '{scale.Id}' channel {scale.Channel}.");
                var compatibleKind = binding.SemanticKind switch
                {
                    DataSemanticKind.Quantitative => scale.Kind is ScaleKind.Linear or ScaleKind.Logarithmic or ScaleKind.Identity,
                    DataSemanticKind.Temporal => scale.Kind == ScaleKind.Time,
                    DataSemanticKind.Nominal or DataSemanticKind.Ordinal => scale.Kind is ScaleKind.Band or ScaleKind.Point or ScaleKind.Ordinal or ScaleKind.Identity,
                    _ => false
                };
                if (!compatibleKind)
                    throw new InvalidDataException($"Binding TYPE {binding.SemanticKind} is incompatible with {scale.Kind} scale '{scale.Id}'.");
            }
        }

        foreach (var layer in Layers)
        {
            if (layer.ZIndex < 0)
                throw new InvalidDataException($"Layer '{layer.Id}' has a negative z-index.");
            if (layer.BandSize <= 0m || layer.BandSize > 1m)
                throw new InvalidDataException($"Layer '{layer.Id}' BAND_SIZE must be greater than zero and at most one.");
            if (layer.TickThickness <= 0m || layer.TickThickness > 1m)
                throw new InvalidDataException($"Layer '{layer.Id}' TICK THICKNESS must be greater than zero and at most one em.");
            if (layer.Position is { } position)
            {
                if (position.Kind == PositionAdjustmentKind.Jitter && string.IsNullOrWhiteSpace(position.StableKeyField))
                    throw new InvalidDataException($"Layer '{layer.Id}' JITTER requires a stable KEY field.");
                if (position.Kind == PositionAdjustmentKind.Jitter && (position.X < 0m || position.Y < 0m || position.X > 1m || position.Y > 1m))
                    throw new InvalidDataException($"Layer '{layer.Id}' JITTER amplitudes must be between zero and one.");
                if (position.Kind == PositionAdjustmentKind.Nudge && position.Unit == PositionAdjustmentUnit.Data &&
                    Coordinate.Kind != CoordinateKind.Cartesian &&
                    Coordinate is not { Kind: CoordinateKind.TransposedCartesian, AspectRatio: not null } && !IsTransposedConnected)
                    throw new InvalidDataException($"Layer '{layer.Id}' data-domain NUDGE requires Cartesian coordinates or a supported transposed ASPECT_RATIO composition.");
            }
            foreach (var binding in layer.Bindings)
            {
                if (binding.Channel is FieldChannel.XOffset or FieldChannel.YOffset &&
                    binding.SemanticKind is not (DataSemanticKind.Nominal or DataSemanticKind.Ordinal))
                    throw new InvalidDataException($"Layer '{layer.Id}' offset channel {binding.Channel} requires NOMINAL or ORDINAL TYPE.");
                if (binding.Channel is FieldChannel.XOffset or FieldChannel.YOffset && binding.SourceKind == BindingSourceKind.Value)
                    throw new InvalidDataException($"Layer '{layer.Id}' offset channel {binding.Channel} cannot use a visual VALUE source.");
                if (binding.Channel is FieldChannel.ErrorLow or FieldChannel.ErrorHigh &&
                    (binding.SemanticKind != DataSemanticKind.Quantitative || binding.SourceKind == BindingSourceKind.Value ||
                     binding.Axis == AxisRole.Secondary))
                    throw new InvalidDataException($"Statistical error bar channel {binding.Channel} requires primary quantitative data.");
                if (binding.Channel is FieldChannel.ConfidenceLow or FieldChannel.ConfidenceHigh &&
                    (binding.SemanticKind != DataSemanticKind.Quantitative || binding.SourceKind == BindingSourceKind.Value ||
                     binding.Axis == AxisRole.Secondary))
                    throw new InvalidDataException($"Confidence channel {binding.Channel} requires primary quantitative data.");
                if (binding.Stack != StackMode.None &&
                    (binding.SemanticKind != DataSemanticKind.Quantitative || binding.SourceKind == BindingSourceKind.Value ||
                     !(Coordinate.Kind == CoordinateKind.Polar && binding.Channel == FieldChannel.Radius ||
                       Coordinate.Kind is CoordinateKind.Cartesian or CoordinateKind.TransposedCartesian && binding.Channel is FieldChannel.Y or FieldChannel.Y2)))
                    throw new InvalidDataException($"Layer '{layer.Id}' STACK requires a quantitative Cartesian/transposed Y/Y2 or polar RADIUS data-domain binding.");
            }
            var stackModes = layer.Bindings.Where(binding => binding.Stack != StackMode.None).Select(binding => binding.Stack).Distinct().ToArray();
            if (stackModes.Length > 1)
                throw new InvalidDataException($"Layer '{layer.Id}' cannot declare multiple STACK modes.");
            if (layer.Bindings.Any(binding => binding.Stack != StackMode.None) &&
                layer.Bindings.Any(binding => binding.Channel is FieldChannel.XOffset or FieldChannel.YOffset))
                throw new InvalidDataException($"Layer '{layer.Id}' cannot combine STACK with an offset channel.");
            var channels = layer.Bindings.Select(binding => binding.Channel).ToHashSet();
            var hasErrorLow = channels.Contains(FieldChannel.ErrorLow);
            var hasErrorHigh = channels.Contains(FieldChannel.ErrorHigh);
            if (hasErrorLow || hasErrorHigh)
            {
                if (layer.Mark is not (MarkKind.Point or MarkKind.Rect))
                    throw new InvalidDataException($"{layer.Mark.ToString().ToUpperInvariant()} layer '{layer.Id}' does not support error bars; only POINT and RECT marks support error bars.");
                if (Coordinate.Kind is not (CoordinateKind.Cartesian or CoordinateKind.TransposedCartesian))
                    throw new InvalidDataException($"Layer '{layer.Id}' error bars require Cartesian or TransposedCartesian coordinates.");
                if (!hasErrorLow || !hasErrorHigh)
                    throw new InvalidDataException($"{layer.Mark.ToString().ToUpperInvariant()} layer '{layer.Id}' requires both ERROR_LOW and ERROR_HIGH.");
                var low = layer.Bindings.First(b => b.Channel == FieldChannel.ErrorLow);
                var high = layer.Bindings.First(b => b.Channel == FieldChannel.ErrorHigh);
                if (low.SemanticKind != DataSemanticKind.Quantitative || high.SemanticKind != DataSemanticKind.Quantitative)
                    throw new InvalidDataException($"{layer.Mark.ToString().ToUpperInvariant()} layer '{layer.Id}' error bar endpoints require QUANTITATIVE type.");

                var y = layer.Bindings.FirstOrDefault(b => b.Channel == FieldChannel.Y);
                if (y is null || y.SemanticKind != DataSemanticKind.Quantitative)
                    throw new InvalidDataException($"{layer.Mark.ToString().ToUpperInvariant()} layer '{layer.Id}' with error bars requires a quantitative primary Y binding.");

                if (y.Axis == AxisRole.Secondary || low.Axis == AxisRole.Secondary || high.Axis == AxisRole.Secondary)
                    throw new InvalidDataException($"Layer '{layer.Id}' error bars and Y binding must use the primary axis.");

                var yScaleId = y.ScaleId ?? Scales.FirstOrDefault(s => s.Channel == FieldChannel.Y)?.Id ?? "y";
                var lowScaleId = low.ScaleId ?? Scales.FirstOrDefault(s => s.Channel == FieldChannel.Y)?.Id ?? "y";
                var highScoreId = high.ScaleId ?? Scales.FirstOrDefault(s => s.Channel == FieldChannel.Y)?.Id ?? "y";
                if (!string.Equals(lowScaleId, highScoreId, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(lowScaleId, yScaleId, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Layer '{layer.Id}' ERROR_LOW, ERROR_HIGH, and Y must resolve to the same scale ID.");
            }
            var hasConfLow = channels.Contains(FieldChannel.ConfidenceLow);
            var hasConfHigh = channels.Contains(FieldChannel.ConfidenceHigh);
            if (hasConfLow || hasConfHigh)
            {
                if (layer.Mark != MarkKind.Area)
                    throw new InvalidDataException($"{layer.Mark.ToString().ToUpperInvariant()} layer '{layer.Id}' does not support confidence channels; only AREA marks support confidence channels.");
                if (Coordinate.Kind is not (CoordinateKind.Cartesian or CoordinateKind.TransposedCartesian))
                    throw new InvalidDataException($"Layer '{layer.Id}' confidence channels require Cartesian or TransposedCartesian coordinates.");
                if (!hasConfLow || !hasConfHigh)
                    throw new InvalidDataException($"{layer.Mark.ToString().ToUpperInvariant()} layer '{layer.Id}' requires both CONFIDENCE_LOW and CONFIDENCE_HIGH.");
                var low = layer.Bindings.First(b => b.Channel == FieldChannel.ConfidenceLow);
                var high = layer.Bindings.First(b => b.Channel == FieldChannel.ConfidenceHigh);
                if (low.SemanticKind != DataSemanticKind.Quantitative || high.SemanticKind != DataSemanticKind.Quantitative)
                    throw new InvalidDataException($"{layer.Mark.ToString().ToUpperInvariant()} layer '{layer.Id}' confidence endpoints require QUANTITATIVE type.");

                if (low.Axis == AxisRole.Secondary || high.Axis == AxisRole.Secondary)
                    throw new InvalidDataException($"Layer '{layer.Id}' confidence channels must use the primary axis.");

                var lowScaleId = low.ScaleId ?? Scales.FirstOrDefault(s => s.Channel == FieldChannel.Y)?.Id ?? "y";
                var highScoreId = high.ScaleId ?? Scales.FirstOrDefault(s => s.Channel == FieldChannel.Y)?.Id ?? "y";
                if (!string.Equals(lowScaleId, highScoreId, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Layer '{layer.Id}' CONFIDENCE_LOW and CONFIDENCE_HIGH must resolve to the same scale ID.");

                if (!channels.Contains(FieldChannel.X))
                    throw new InvalidDataException($"{layer.Mark.ToString().ToUpperInvariant()} layer '{layer.Id}' with confidence channels requires an X binding.");

                if (channels.Contains(FieldChannel.Y) || channels.Contains(FieldChannel.Y2) ||
                    channels.Contains(FieldChannel.YStart) || channels.Contains(FieldChannel.YEnd))
                    throw new InvalidDataException($"AREA layer '{layer.Id}' cannot combine CONFIDENCE_LOW/CONFIDENCE_HIGH with Y, Y2, Y_START, or Y_END; confidence endpoints own the band's extent.");
            }
            if (Coordinate.Kind == CoordinateKind.Geographic)
            {
                var hasPoint = channels.Contains(FieldChannel.Longitude) && channels.Contains(FieldChannel.Latitude);
                if (layer.Mark == MarkKind.Rect && !channels.Contains(FieldChannel.Region))
                    throw new InvalidDataException($"Geographic RECT layer '{layer.Id}' requires REGION.");
                if (layer.Mark is MarkKind.Point or MarkKind.Text && !hasPoint)
                    throw new InvalidDataException($"Geographic {layer.Mark.ToString().ToUpperInvariant()} layer '{layer.Id}' requires LONGITUDE and LATITUDE.");
                if (layer.Mark == MarkKind.Line && (!hasPoint || !channels.Contains(FieldChannel.Route)))
                    throw new InvalidDataException($"Geographic LINE layer '{layer.Id}' requires LONGITUDE, LATITUDE, and ROUTE.");
                if (layer.Mark is not (MarkKind.Rect or MarkKind.Point or MarkKind.Text or MarkKind.Line))
                    throw new InvalidDataException($"Geographic coordinates do not support {layer.Mark} layers.");
            }
            if (layer.Mark == MarkKind.Rect)
            {
                ValidateIntervalPair(layer, FieldChannel.XStart, FieldChannel.XEnd, "X_START/X_END");
                ValidateIntervalPair(layer, FieldChannel.YStart, FieldChannel.YEnd, "Y_START/Y_END");
                if (channels.Contains(FieldChannel.YStart) && (channels.Contains(FieldChannel.Y) || channels.Contains(FieldChannel.Y2)))
                    throw new InvalidDataException($"RECT layer '{layer.Id}' cannot combine Y or Y2 with Y_START/Y_END; the interval endpoints are the rectangle's extent.");
                if (channels.Contains(FieldChannel.XStart) && (channels.Contains(FieldChannel.X) || channels.Contains(FieldChannel.X2)))
                    throw new InvalidDataException($"RECT layer '{layer.Id}' cannot combine X or X2 with X_START/X_END; the interval endpoints are the rectangle's extent.");
            }
            if (layer.Mark == MarkKind.Area)
            {
                var hasStart = channels.Contains(FieldChannel.YStart);
                var hasEnd = channels.Contains(FieldChannel.YEnd);
                if (hasStart != hasEnd)
                    throw new InvalidDataException($"AREA layer '{layer.Id}' requires both Y_START and Y_END for a floating ribbon.");
                if (channels.Contains(FieldChannel.Y) && hasStart)
                    throw new InvalidDataException($"AREA layer '{layer.Id}' cannot combine Y with Y_START/Y_END.");
                if (hasStart)
                {
                    var start = layer.Bindings.First(binding => binding.Channel == FieldChannel.YStart);
                    var end = layer.Bindings.First(binding => binding.Channel == FieldChannel.YEnd);
                    if (start.SemanticKind != end.SemanticKind || start.SemanticKind is not (DataSemanticKind.Quantitative or DataSemanticKind.Temporal))
                        throw new InvalidDataException($"AREA layer '{layer.Id}' ribbon endpoints require matching quantitative or temporal types.");
                    var defaultScale = Scales.FirstOrDefault(scale => scale.Channel == FieldChannel.Y)?.Id;
                    // COMPAT_BREAK: 0.20.0 — ribbons cannot mix endpoint domains.
                    if (!string.Equals(start.ScaleId ?? defaultScale, end.ScaleId ?? defaultScale, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException($"AREA layer '{layer.Id}' ribbon endpoints must use the same Y scale.");
                }
            }
            if (layer.Mark == MarkKind.Tick)
            {
                var x = layer.Bindings.FirstOrDefault(binding => binding.Channel == FieldChannel.X);
                var y = layer.Bindings.FirstOrDefault(binding => binding.Channel == FieldChannel.Y);
                if (x?.SemanticKind is not (DataSemanticKind.Nominal or DataSemanticKind.Ordinal) ||
                    y?.SemanticKind != DataSemanticKind.Quantitative)
                    throw new InvalidDataException($"TICK layer '{layer.Id}' requires a nominal/ordinal X binding and a quantitative Y binding.");
            }
            if (layer.Mark == MarkKind.Rule)
            {
                ValidateIntervalPair(layer, FieldChannel.XStart, FieldChannel.XEnd, "X_START/X_END");
                ValidateIntervalPair(layer, FieldChannel.YStart, FieldChannel.YEnd, "Y_START/Y_END");
                if (channels.Contains(FieldChannel.X2) && !channels.Contains(FieldChannel.X))
                    throw new InvalidDataException($"RULE layer '{layer.Id}' requires X with X2.");
                if (channels.Contains(FieldChannel.Y2) && !channels.Contains(FieldChannel.Y))
                    throw new InvalidDataException($"RULE layer '{layer.Id}' requires Y with Y2.");
            }
            if (!layer.Style.IsDefault) ChartContractValidation.RequireUnique(layer.Style.Select(token => token.Name), $"style token in layer '{layer.Id}'");
            if (IsConnectedConditionLayer(Coordinate, layer))
            {
                var positions = layer.Bindings.Where(binding => binding.Channel is not (FieldChannel.Color or FieldChannel.Row or FieldChannel.Column or FieldChannel.Wrap)).ToArray();
                var ribbon = layer.Mark == MarkKind.Area && positions.Select(binding => binding.Channel).ToHashSet()
                    .SetEquals([FieldChannel.X, FieldChannel.YStart, FieldChannel.YEnd]);
                var layerConnect = layer.Style.Any(style => style.Name.Equals("nullHandling", StringComparison.OrdinalIgnoreCase) && style.Value.Equals("CONNECT", StringComparison.OrdinalIgnoreCase));
                var layerZero = layer.Style.Any(style => style.Name.Equals("nullHandling", StringComparison.OrdinalIgnoreCase) && style.Value.Equals("ZERO", StringComparison.OrdinalIgnoreCase));
                if (Coordinate.Kind is not (CoordinateKind.Cartesian or CoordinateKind.TransposedCartesian) ||
                    !(layer.Position is null or { Kind: PositionAdjustmentKind.Identity } || IsSupportedConnectedEmNudge(Coordinate, Layers, Facet, layer) || IsSupportedConnectedAreaZeroEmNudge(Coordinate, Layers, Facet, layer) || IsSupportedConnectedAreaRibbonEmNudge(Coordinate, Layers, Facet, layer) || IsSupportedConnectedLineBandNudge(Coordinate, Layers, Facet, layer)) ||
                    !layer.Style.Any(style => style.Name.Equals("nullHandling", StringComparison.OrdinalIgnoreCase) &&
                        style.Value.Equals(layerZero ? "ZERO" : layerConnect ? "CONNECT" : "GAP", StringComparison.OrdinalIgnoreCase)) ||
                    !layer.Style.Any(style => style.Name.Equals("INTERPOLATION", StringComparison.OrdinalIgnoreCase) && ResolvedConnectionGeometry.Supports(style.Value)) ||
                    (!ribbon && !positions.Select(binding => binding.Channel).ToHashSet().SetEquals([FieldChannel.X, FieldChannel.Y])) ||
                    positions.Any(binding => binding.SemanticKind != DataSemanticKind.Quantitative || binding.Stack != StackMode.None || binding.SourceKind is not (BindingSourceKind.Field or BindingSourceKind.Datum)) ||
                    layer.Bindings.Any(binding => binding.Channel == FieldChannel.Color && (binding.SemanticKind is not (DataSemanticKind.Nominal or DataSemanticKind.Ordinal) || binding.SourceKind != BindingSourceKind.Field)) ||
                    (!IsConnectedComposition && (Scales.Any(scale => scale.Kind != ScaleKind.Linear) || NullHandling.Default != (layerConnect ? NullValuePolicy.Skip : NullValuePolicy.Gap))) ||
                    layer.Mark == MarkKind.Area && (ribbon ? layer.Style.Any(style => style.Name.Equals("areaBaseline", StringComparison.OrdinalIgnoreCase)) : !layer.Style.Any(style => style.Name.Equals("areaBaseline", StringComparison.OrdinalIgnoreCase) && style.Value.Equals("ZERO", StringComparison.OrdinalIgnoreCase))) ||
                    layer.Conditions.Any(condition => !Enum.IsDefined(condition.Channel)))
                    throw new InvalidDataException($"Connected layer '{layer.Id}' CONDITIONS require Cartesian or transposed Cartesian LINE or AREA, quantitative unstacked X/Y, shared linear primary scales, optional categorical COLOR series, IDENTITY, GAP, CONNECT or ZERO, LINEAR/SMOOTH/STEP_BEFORE/STEP_AFTER interpolation, COLOR/OPACITY connections and SIZE/SHAPE/TEXT row decorations; AREA requires AREA_BASELINE = ZERO or X/Y_START/Y_END with no baseline.");
            }
            if (!layer.Conditions.IsDefault)
                foreach (var condition in layer.Conditions)
                {
                    condition.WhenTrue.Validate();
                    condition.WhenFalse?.Validate();
                    if (layer.Mark is (MarkKind.Line or MarkKind.Area))
                    {
                        ResolvedConnectionDecoration.ValidateEncoding(new(condition.Channel, condition.WhenTrue));
                        if (condition.WhenFalse is not null) ResolvedConnectionDecoration.ValidateEncoding(new(condition.Channel, condition.WhenFalse));
                    }
                    ValidatePredicate(condition.Predicate, layer.Id);
                }
        }
    }

    private static void ValidateConstant(FieldBinding binding)
    {
        var value = binding.Constant!;
        if (value.Kind == ChartValueKind.Null && binding.Channel is not (FieldChannel.Color or FieldChannel.Text or FieldChannel.Tooltip or FieldChannel.Detail))
            throw new InvalidDataException($"Channel {binding.Channel} does not support a null constant binding.");
        if (value.Kind == ChartValueKind.Null) return;
        var compatible = binding.SemanticKind switch
        {
            DataSemanticKind.Quantitative => value.Kind is ChartValueKind.Integer or ChartValueKind.FloatingPoint or ChartValueKind.Decimal,
            DataSemanticKind.Temporal => value.Kind is ChartValueKind.Date or ChartValueKind.Time or ChartValueKind.LocalDateTime or ChartValueKind.OffsetDateTime,
            DataSemanticKind.Nominal or DataSemanticKind.Ordinal => true,
            _ => false
        };
        if (!compatible)
            throw new InvalidDataException($"{binding.SourceKind.ToString().ToUpperInvariant()} value kind {value.Kind} is incompatible with declared {binding.SemanticKind} TYPE on {binding.Channel}.");
    }

    private static void ValidatePortableColor(string value, string scaleId)
    {
        if (value.Length != 7 || value[0] != '#' || value.Skip(1).Any(character => !Uri.IsHexDigit(character)))
            throw new InvalidDataException($"Scale '{scaleId}' color RANGE accepts portable #RRGGBB colors only; found '{value}'.");
    }

    [JsonIgnore]
    public bool IsTransposedAreaAspect => UsesTransposedAreaAspect(Coordinate, Layers);

    [JsonIgnore]
    public bool IsConnectedComposition => IsTransposedConnected || UsesConnectedComposition(Coordinate, Layers, Facet);

    [JsonIgnore]
    public bool HasConnectedDecorations => UsesConnectedDecorations(Coordinate, Layers);

    [JsonIgnore]
    public bool HasConnectedInterpolation => UsesConnectedInterpolation(Coordinate, Layers);

    [JsonIgnore]
    public bool HasOrdinaryInterpolation => UsesOrdinaryInterpolation(Coordinate, Layers);

    [JsonIgnore]
    public bool HasOrdinaryAreaInterpolation => UsesOrdinaryAreaInterpolation(Coordinate, Layers);

    [JsonIgnore]
    public bool HasTransposedConfidence => UsesTransposedConfidence(Coordinate, Layers);

    [JsonIgnore]
    public bool HasConnectedEmNudge => UsesConnectedEmNudge(Coordinate, Layers, Facet);

    [JsonIgnore]
    public bool HasConnectedAreaZeroEmNudge => UsesConnectedAreaZeroEmNudge(Coordinate, Layers, Facet);

    [JsonIgnore]
    public bool HasConnectedAreaRibbonEmNudge => UsesConnectedAreaRibbonEmNudge(Coordinate, Layers, Facet);

    [JsonIgnore]
    public bool HasConnectedLineBandNudge => UsesConnectedLineBandNudge(Coordinate, Layers, Facet);

    public static bool IsConnectedConditionLayer(CoordinateSpec coordinate, MarkLayerSpec layer)
    {
        if (layer.Mark is not (MarkKind.Line or MarkKind.Area) || layer.Conditions.IsDefaultOrEmpty)
            return false;
        if (layer.Bindings.Any(binding =>
            binding.Channel is FieldChannel.X or FieldChannel.X2 or FieldChannel.XStart or FieldChannel.XEnd or
                FieldChannel.Y or FieldChannel.Y2 or FieldChannel.YStart or FieldChannel.YEnd &&
            binding.SemanticKind != DataSemanticKind.Quantitative))
            return false;
        var hasExplicitInterpolation = layer.Style.Any(style => style.Name.Equals("INTERPOLATION", StringComparison.OrdinalIgnoreCase));
        var hasConnectedNullPolicy = layer.Style.Any(style => style.Name.Equals("nullHandling", StringComparison.OrdinalIgnoreCase) &&
            (style.Value.Equals("CONNECT", StringComparison.OrdinalIgnoreCase) || style.Value.Equals("ZERO", StringComparison.OrdinalIgnoreCase)));
        return coordinate.Kind == CoordinateKind.TransposedCartesian || hasExplicitInterpolation || hasConnectedNullPolicy;
    }

    private static bool UsesTransposedConfidence(CoordinateSpec coordinate, ImmutableArray<MarkLayerSpec> layers) =>
        coordinate is { Kind: CoordinateKind.TransposedCartesian, AspectRatio: not null } && layers.Any(layer =>
            layer.Mark == MarkKind.Area && layer.Bindings.Any(binding => binding.Channel is FieldChannel.ConfidenceLow or FieldChannel.ConfidenceHigh));

    private static bool UsesOrdinaryAreaInterpolation(CoordinateSpec coordinate, ImmutableArray<MarkLayerSpec> layers) =>
        coordinate is { Kind: CoordinateKind.TransposedCartesian, AspectRatio: not null } && layers.Any(layer =>
            layer.Mark == MarkKind.Area && layer.Conditions.IsDefaultOrEmpty && ResolvedConnectionGeometry.Kind(layer.Style) is not null);

    private static bool UsesOrdinaryInterpolation(CoordinateSpec coordinate, ImmutableArray<MarkLayerSpec> layers) =>
        coordinate is { Kind: CoordinateKind.TransposedCartesian, AspectRatio: not null } && layers.Any(layer =>
            layer.Mark is (MarkKind.Line or MarkKind.Area) && layer.Conditions.IsDefaultOrEmpty && ResolvedConnectionGeometry.Kind(layer.Style) is not null);

    private static bool UsesConnectedInterpolation(CoordinateSpec coordinate, ImmutableArray<MarkLayerSpec> layers) => layers.Any(layer =>
        IsConnectedConditionLayer(coordinate, layer) && ResolvedConnectionGeometry.Kind(layer.Style) is not null);

    private static bool UsesConnectedDecorations(CoordinateSpec coordinate, ImmutableArray<MarkLayerSpec> layers) => layers.Any(layer =>
        IsConnectedConditionLayer(coordinate, layer) && layer.Conditions.Any(condition => ResolvedConnectionDecoration.IsDecorationChannel(condition.Channel)));

    [JsonIgnore]
    public bool IsTransposedConnected => UsesTransposedConnections(Coordinate, Layers);

    private static bool UsesTransposedConnections(CoordinateSpec coordinate, ImmutableArray<MarkLayerSpec> layers) =>
        coordinate.Kind == CoordinateKind.TransposedCartesian && layers.Any(layer => IsConnectedConditionLayer(coordinate, layer));

    private static bool IsSupportedConnectedEmNudgeBase(CoordinateSpec coordinate, ImmutableArray<MarkLayerSpec> layers, FacetSpec? facet, MarkLayerSpec layer) =>
        layer.Position is { Kind: PositionAdjustmentKind.Nudge, Unit: PositionAdjustmentUnit.Em } &&
        IsSupportedConnectedNudgeTarget(coordinate, layers, facet, layer);

    // One unstacked Cartesian GAP/LINEAR layer with no series or facets: the shared target of every
    // connected nudge unit. The unit and mark decide which guarded envelope applies.
    private static bool IsSupportedConnectedNudgeTarget(CoordinateSpec coordinate, ImmutableArray<MarkLayerSpec> layers, FacetSpec? facet, MarkLayerSpec layer) =>
        coordinate.Kind == CoordinateKind.Cartesian &&
        layers.Length == 1 &&
        facet is null &&
        layer.Style.Any(style => style.Name.Equals("nullHandling", StringComparison.OrdinalIgnoreCase) && style.Value.Equals("GAP", StringComparison.OrdinalIgnoreCase)) &&
        layer.Style.Any(style => style.Name.Equals("INTERPOLATION", StringComparison.OrdinalIgnoreCase) && style.Value.Equals("LINEAR", StringComparison.OrdinalIgnoreCase)) &&
        !layer.Bindings.Any(binding => binding.Channel == FieldChannel.Color);

    private static bool IsSupportedConnectedEmNudge(CoordinateSpec coordinate, ImmutableArray<MarkLayerSpec> layers, FacetSpec? facet, MarkLayerSpec layer) =>
        IsSupportedConnectedEmNudgeBase(coordinate, layers, facet, layer) &&
        layer.Mark == MarkKind.Line;

    private static bool IsSupportedConnectedAreaZeroEmNudge(CoordinateSpec coordinate, ImmutableArray<MarkLayerSpec> layers, FacetSpec? facet, MarkLayerSpec layer) =>
        IsSupportedConnectedEmNudgeBase(coordinate, layers, facet, layer) &&
        layer.Mark == MarkKind.Area &&
        layer.Style.Any(style => style.Name.Equals("areaBaseline", StringComparison.OrdinalIgnoreCase) && style.Value.Equals("ZERO", StringComparison.OrdinalIgnoreCase)) &&
        layer.Bindings.Select(binding => binding.Channel).ToHashSet().SetEquals([FieldChannel.X, FieldChannel.Y]);

    private static bool IsSupportedConnectedAreaRibbonEmNudge(CoordinateSpec coordinate, ImmutableArray<MarkLayerSpec> layers, FacetSpec? facet, MarkLayerSpec layer) =>
        IsSupportedConnectedEmNudgeBase(coordinate, layers, facet, layer) &&
        layer.Mark == MarkKind.Area &&
        !layer.Style.Any(style => style.Name.Equals("areaBaseline", StringComparison.OrdinalIgnoreCase)) &&
        layer.Bindings.Select(binding => binding.Channel).ToHashSet().SetEquals([FieldChannel.X, FieldChannel.YStart, FieldChannel.YEnd]);

    // A BAND fraction moves the path by at most one fitted plot width or height.
    private static bool IsSupportedConnectedLineBandNudge(CoordinateSpec coordinate, ImmutableArray<MarkLayerSpec> layers, FacetSpec? facet, MarkLayerSpec layer) =>
        layer.Mark == MarkKind.Line &&
        layer.Position is { Kind: PositionAdjustmentKind.Nudge, Unit: PositionAdjustmentUnit.Band } band &&
        Math.Abs(band.X) <= 1m && Math.Abs(band.Y) <= 1m &&
        IsSupportedConnectedNudgeTarget(coordinate, layers, facet, layer);

    private static bool UsesConnectedLineBandNudge(CoordinateSpec coordinate, ImmutableArray<MarkLayerSpec> layers, FacetSpec? facet) =>
        layers.Any(layer => IsConnectedConditionLayer(coordinate, layer) && IsSupportedConnectedLineBandNudge(coordinate, layers, facet, layer));

    private static bool UsesConnectedEmNudge(CoordinateSpec coordinate, ImmutableArray<MarkLayerSpec> layers, FacetSpec? facet) =>
        layers.Any(layer => IsConnectedConditionLayer(coordinate, layer) && IsSupportedConnectedEmNudge(coordinate, layers, facet, layer));

    private static bool UsesConnectedAreaZeroEmNudge(CoordinateSpec coordinate, ImmutableArray<MarkLayerSpec> layers, FacetSpec? facet) =>
        layers.Any(layer => IsConnectedConditionLayer(coordinate, layer) && IsSupportedConnectedAreaZeroEmNudge(coordinate, layers, facet, layer));

    private static bool UsesConnectedAreaRibbonEmNudge(CoordinateSpec coordinate, ImmutableArray<MarkLayerSpec> layers, FacetSpec? facet) =>
        layers.Any(layer => IsConnectedConditionLayer(coordinate, layer) && IsSupportedConnectedAreaRibbonEmNudge(coordinate, layers, facet, layer));

    private static bool UsesConnectedComposition(CoordinateSpec coordinate, ImmutableArray<MarkLayerSpec> layers, FacetSpec? facet) =>
        layers.Any(layer => IsConnectedConditionLayer(coordinate, layer)) &&
        (UsesConnectedLineBandNudge(coordinate, layers, facet) || UsesConnectedAreaRibbonEmNudge(coordinate, layers, facet) || UsesConnectedAreaZeroEmNudge(coordinate, layers, facet) || UsesConnectedEmNudge(coordinate, layers, facet) || UsesConnectedInterpolation(coordinate, layers) || UsesConnectedDecorations(coordinate, layers) || UsesZeroConditions(coordinate, layers) || layers.Length > 1 || facet is not null || layers.Any(layer => IsConnectedConditionLayer(coordinate, layer) && layer.Bindings.Any(binding => binding.Channel == FieldChannel.Color)));

    private static bool UsesZeroConditions(CoordinateSpec coordinate, ImmutableArray<MarkLayerSpec> layers) => layers.Any(layer =>
        IsConnectedConditionLayer(coordinate, layer) &&
        layer.Style.Any(style => style.Name.Equals("nullHandling", StringComparison.OrdinalIgnoreCase) && style.Value.Equals("ZERO", StringComparison.OrdinalIgnoreCase)));

    public ResolvedCartesianAxes? ResolveCartesianAxes() => ResolveConnectedAxes() ?? ResolveTransposedAreaAxes();

    public ResolvedCartesianAxes? ResolveConnectedAxes()
    {
        if (!IsConnectedComposition) return null;
        string Axis(FieldChannel axis)
        {
            var bindings = Layers.SelectMany(layer => layer.Bindings).Where(binding => CompatibleScaleChannel(axis, binding.Channel)).ToArray();
            var ids = bindings.Select(binding => binding.ScaleId ?? Scales.FirstOrDefault(scale => scale.Channel == axis)?.Id).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (ids.Length != 1 || ids[0] is not { } id || bindings.Any(binding => binding.SemanticKind != DataSemanticKind.Quantitative) ||
                !Scales.Any(scale => scale.Id.Equals(id, StringComparison.OrdinalIgnoreCase) && scale.Channel == axis && scale.Kind == ScaleKind.Linear))
                throw new InvalidDataException("Connected compositions require one shared linear quantitative primary scale per X/Y axis.");
            return Scales.First(scale => scale.Id.Equals(id, StringComparison.OrdinalIgnoreCase)).Id;
        }
        return new ResolvedCartesianAxes(Axis(FieldChannel.X), Axis(FieldChannel.Y));
    }

    private static bool UsesTransposedAreaAspect(CoordinateSpec coordinate, ImmutableArray<MarkLayerSpec> layers) =>
        coordinate is { Kind: CoordinateKind.TransposedCartesian, AspectRatio: not null } && layers.Any(layer => layer.Mark == MarkKind.Area);

    public ResolvedCartesianAxes? ResolveTransposedAreaAxes()
    {
        if (!IsTransposedAreaAspect && !HasOrdinaryInterpolation) return null;
        string Axis(FieldChannel axis)
        {
            var bindings = Layers.SelectMany(layer => layer.Bindings).Where(binding => CompatibleScaleChannel(axis, binding.Channel)).ToArray();
            var ids = bindings.Select(binding => binding.ScaleId ?? Scales.FirstOrDefault(scale => scale.Channel == axis)?.Id)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (ids.Length != 1 || ids[0] is not { } id || bindings.Any(binding => binding.SemanticKind != DataSemanticKind.Quantitative) ||
                !Scales.Any(scale => scale.Id.Equals(id, StringComparison.OrdinalIgnoreCase) && scale.Channel == axis && scale.Kind is ScaleKind.Linear or ScaleKind.Logarithmic))
                throw new InvalidDataException("TRANSPOSED_CARTESIAN ASPECT_RATIO AREA compositions require one shared quantitative primary scale per X/Y axis.");
            return Scales.First(scale => scale.Id.Equals(id, StringComparison.OrdinalIgnoreCase)).Id;
        }
        return new ResolvedCartesianAxes(Axis(FieldChannel.X), Axis(FieldChannel.Y));
    }

    private static bool UsesConnectConditions(CoordinateSpec coordinate, ImmutableArray<MarkLayerSpec> layers) => layers.Any(layer =>
        IsConnectedConditionLayer(coordinate, layer) &&
        layer.Style.Any(style => style.Name.Equals("nullHandling", StringComparison.OrdinalIgnoreCase) && style.Value.Equals("CONNECT", StringComparison.OrdinalIgnoreCase)));

    private static void ValidateIntervalPair(MarkLayerSpec layer, FieldChannel start, FieldChannel end, string name)
    {
        var mark = layer.Mark.ToString().ToUpperInvariant();
        var first = layer.Bindings.FirstOrDefault(binding => binding.Channel == start);
        var second = layer.Bindings.FirstOrDefault(binding => binding.Channel == end);
        if ((first is null) == (second is null))
        {
            if (first is null) return;
            if (first.SemanticKind != second!.SemanticKind || first.SemanticKind is not (DataSemanticKind.Quantitative or DataSemanticKind.Temporal))
                throw new InvalidDataException($"{mark} layer '{layer.Id}' interval {name} requires matching quantitative or temporal endpoint types.");
            return;
        }
        throw new InvalidDataException($"{mark} layer '{layer.Id}' requires both endpoints in {name}.");
    }

    private static bool CompatibleScaleChannel(FieldChannel scale, FieldChannel binding) => scale == binding ||
        scale == FieldChannel.X && binding is FieldChannel.X2 or FieldChannel.XStart or FieldChannel.XEnd ||
        scale == FieldChannel.Y && binding is FieldChannel.Y2 or FieldChannel.YStart or FieldChannel.YEnd or
            FieldChannel.Low or FieldChannel.Q1 or FieldChannel.Median or FieldChannel.Q3 or FieldChannel.High or FieldChannel.Mean or
            FieldChannel.Open or FieldChannel.Close or FieldChannel.ErrorLow or FieldChannel.ErrorHigh or
            FieldChannel.ConfidenceLow or FieldChannel.ConfidenceHigh;

    private static void ValidatePredicate(EncodingPredicate predicate, string layerId)
    {
        if (predicate.Kind == PredicateKind.Comparison &&
            (predicate.Comparison is null || predicate.Left is null || predicate.Right is null))
            throw new InvalidDataException($"Layer '{layerId}' has an incomplete comparison condition.");
        if (predicate.Kind is PredicateKind.And or PredicateKind.Or &&
            (predicate.First is null || predicate.Second is null))
            throw new InvalidDataException($"Layer '{layerId}' has an incomplete logical condition.");
        if (predicate.Kind == PredicateKind.Not && predicate.First is null)
            throw new InvalidDataException($"Layer '{layerId}' has an incomplete NOT condition.");
        predicate.Left?.Literal?.Validate();
        predicate.Right?.Literal?.Validate();
        if (predicate.First is not null) ValidatePredicate(predicate.First, layerId);
        if (predicate.Second is not null) ValidatePredicate(predicate.Second, layerId);
    }
}
