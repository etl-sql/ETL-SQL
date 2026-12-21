using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using ETL_SQL.Core.Governance;
using Microsoft.Extensions.Configuration;

namespace ETL_SQL.Common.WorkerConfiguration;

/// <summary>
/// Selects the worker's configuration from the worker installation's layers, contract entry by
/// contract entry. Each layer is queried on its own, every eligible security input is validated
/// before precedence is applied, ineligible sources are discarded first, and the merged root is
/// never read. Administrative replacement (an explicit empty list in a higher layer) and assignment
/// restriction (always narrowing) are separate steps. Nothing outside the catalog is projected.
/// </summary>
public static partial class WorkerConfigurationProjector
{
    public static WorkerProjectionResult Project(IReadOnlyList<WorkerConfigurationLayer> layers, WorkerAssignmentInput assignment) =>
        Project(layers, assignment, WorkerSettingCatalog.Entries);

    internal static WorkerProjectionResult Project(
        IReadOnlyList<WorkerConfigurationLayer> layers,
        WorkerAssignmentInput assignment,
        IReadOnlyDictionary<string, WorkerSettingContract> catalog)
    {
        ArgumentNullException.ThrowIfNull(layers);
        ArgumentNullException.ThrowIfNull(assignment);
        ArgumentNullException.ThrowIfNull(catalog);
        if (!Enum.IsDefined(assignment.Kind))
            throw new ArgumentException("Unknown assignment kind.", nameof(assignment));

        var refusals = new List<WorkerProjectionDiagnostic>();
        var diagnostics = new List<WorkerProjectionDiagnostic>();

        var restrictions = Canonicalize(assignment.Restrictions, catalog, WorkerProjectionSources.Assignment, refusals);
        var parentValues = Canonicalize(assignment.ParentValues, catalog, WorkerProjectionSources.Parent, refusals);
        foreach (var (path, _) in parentValues)
        {
            if (catalog[path].Scope == WorkerSettingScope.Host)
                refusals.Add(new(WorkerProjectionCodes.ParentValueNotParentOwned, path, WorkerProjectionSources.Parent));
        }

        CheckAlternateSeparatorKeys(layers, catalog, refusals, diagnostics);
        CheckCollidedKeys(layers, catalog, refusals, diagnostics);

        var settings = new Dictionary<string, WorkerProjectedSetting>(StringComparer.Ordinal);
        foreach (var entry in catalog.Values.OrderBy(entry => entry.Path, StringComparer.Ordinal))
        {
            // Every input is checked for source and value first, granted or not: suppression below
            // must not become a way around validation.
            var setting = entry.Scope == WorkerSettingScope.Host
                ? ProjectHostSetting(entry, layers, refusals, diagnostics)
                : ProjectParentSetting(entry, layers, parentValues, assignment.Kind, refusals, diagnostics);
            if (setting is null) continue;

            if (entry.RequiresSecretProviderGrant && assignment.SecretProviderGrant is null)
            {
                // Operator configuration alone does not entitle a job to a secret provider.
                if (setting.State != WorkerProjectedState.Absent)
                    diagnostics.Add(new(WorkerProjectionCodes.SecretProviderNotGranted, entry.Path, null));
                setting = WorkerProjectedSetting.Absent(entry);
            }

            if (restrictions.TryGetValue(entry.Path, out var restriction))
                setting = ApplyRestriction(entry, setting, restriction, refusals);
            if (setting is null) continue;

            settings[entry.Path] = setting;
        }

        CheckEmptyAuthorization(catalog, settings, refusals);
        CheckSecretProviderGrant(assignment.SecretProviderGrant, catalog, settings, refusals, diagnostics);
        CheckWellFormedText(settings, refusals);

        if (refusals.Count > 0)
            return new WorkerProjectionResult(null, [.. refusals]);

        // The worker applies these same provenance rules (AT-C2), with precedence in the host's layer
        // order (WorkerConfigurationLayers.ForInstallation). Layers given in another order can merge a
        // list the worker would refuse; that projection is never emitted.
        foreach (var setting in settings.Values)
        {
            if (!WorkerProjectionProvenance.IsProducible(catalog[setting.Path], setting))
                throw new InvalidOperationException("The worker configuration layers merged a list outside the host's precedence order.");
        }

        var frozen = settings.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
        var digest = ComputeDigest(WorkerSettingCatalog.ContractVersion, assignment.Kind, frozen, catalog);
        return new WorkerProjectionResult(
            new WorkerConfigurationProjection(WorkerSettingCatalog.ContractVersion, assignment.Kind, frozen, [.. diagnostics], digest),
            []);
    }

    // ── Canonical field identities ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Maps caller keys to catalog paths once, with the catalog's comparer: <c>__</c> reads as
    /// <c>:</c>, case is ignored, and two keys naming one field refuse. An unrecognized key is
    /// reported without its text.
    /// </summary>
    private static Dictionary<string, T> Canonicalize<T>(
        IReadOnlyDictionary<string, T>? input,
        IReadOnlyDictionary<string, WorkerSettingContract> catalog,
        string source,
        List<WorkerProjectionDiagnostic> refusals)
    {
        var result = new Dictionary<string, T>(StringComparer.Ordinal);
        if (input is null) return result;
        foreach (var (key, value) in input)
        {
            var normalized = key?.Replace("__", ConfigurationPath.KeyDelimiter, StringComparison.Ordinal);
            if (normalized is null || !catalog.TryGetValue(normalized, out var entry))
            {
                refusals.Add(new(WorkerProjectionCodes.UnknownField, WorkerProjectionDiagnostic.UnrecognizedPath, source));
                continue;
            }
            if (!result.TryAdd(entry.Path, value))
                refusals.Add(new(WorkerProjectionCodes.DuplicateField, entry.Path, source));
        }
        return result;
    }

    // ── Host-scoped settings: provenance and validation before precedence ───────────────────────

    private static WorkerProjectedSetting? ProjectHostSetting(
        WorkerSettingContract entry,
        IReadOnlyList<WorkerConfigurationLayer> layers,
        List<WorkerProjectionDiagnostic> refusals,
        List<WorkerProjectionDiagnostic> diagnostics)
    {
        var refusedBefore = refusals.Count;
        var eligible = new List<(WorkerConfigurationLayer Layer, LayerState State)>();
        foreach (var layer in layers)
        {
            var state = ReadState(layer, entry);
            if (state.Kind == LayerStateKind.Absent) continue;

            if (!entry.Sources.HasFlag(layer.Kind))
            {
                // Discarded before precedence. For a security setting the operator must resolve it:
                // silently ignoring it could narrow or widen.
                (entry.IsSecurity ? refusals : diagnostics).Add(
                    new(WorkerProjectionCodes.IneligibleSource, entry.Path, layer.Name));
                continue;
            }

            if (state.Kind == LayerStateKind.Malformed)
            {
                (entry.IsSecurity ? refusals : diagnostics).Add(
                    new(WorkerProjectionCodes.MalformedShape, entry.Path, layer.Name));
                continue;
            }

            // Every eligible security input is validated, whether or not it would win.
            if (entry.IsSecurity)
            {
                if (state.Kind == LayerStateKind.Scalar && !IsValidValue(entry, state.Scalar))
                    refusals.Add(new(WorkerProjectionCodes.MalformedValue, entry.Path, layer.Name));
                foreach (var (index, value) in state.Elements)
                {
                    if (!IsValidValue(entry, value))
                        refusals.Add(new(WorkerProjectionCodes.MalformedValue, ElementPath(entry, index), layer.Name));
                }
            }

            eligible.Add((layer, state));
        }

        if (refusals.Count > refusedBefore) return null;

        // Highest precedence first.
        eligible.Reverse();
        return entry.Shape == WorkerSettingShape.Scalar
            ? MergeScalar(entry, eligible, diagnostics)
            : MergeList(entry, eligible);
    }

    private static WorkerProjectedSetting MergeScalar(
        WorkerSettingContract entry,
        List<(WorkerConfigurationLayer Layer, LayerState State)> highestFirst,
        List<WorkerProjectionDiagnostic> diagnostics)
    {
        if (highestFirst.Count == 0) return WorkerProjectedSetting.Absent(entry);

        var (layer, state) = highestFirst[0];
        if (!entry.IsSecurity && !IsValidValue(entry, state.Scalar))
        {
            // The winning layer is malformed: the consumer falls back to its default, as today.
            diagnostics.Add(new(WorkerProjectionCodes.MalformedValue, entry.Path, layer.Name));
            return WorkerProjectedSetting.Absent(entry);
        }
        return new(entry.Path, entry.Shape, WorkerProjectedState.Values, CanonicalValue(entry, state.Scalar!), [], layer.Name);
    }

    /// <summary>
    /// Per-index merge across eligible layers, as configuration merges children, except that an
    /// explicitly empty list is an authoritative administrative replacement: nothing from a lower
    /// layer reappears beneath it, for allow-lists and deny-lists alike. Indices and per-element
    /// sources are preserved.
    /// </summary>
    private static WorkerProjectedSetting MergeList(
        WorkerSettingContract entry,
        List<(WorkerConfigurationLayer Layer, LayerState State)> highestFirst)
    {
        if (highestFirst.Count == 0) return WorkerProjectedSetting.Absent(entry);

        var merged = new SortedDictionary<int, WorkerListElement>();
        var source = highestFirst[0].Layer.Name;
        var sawEmpty = false;
        foreach (var (layer, state) in highestFirst)
        {
            if (state.Kind == LayerStateKind.Empty)
            {
                sawEmpty = true;
                break;
            }
            foreach (var (index, value) in state.Elements)
                merged.TryAdd(index, new WorkerListElement(index, value, layer.Name));
        }

        if (merged.Count > 0)
            return new(entry.Path, entry.Shape, WorkerProjectedState.Values, null, [.. merged.Values], source);
        return sawEmpty
            ? new(entry.Path, entry.Shape, WorkerProjectedState.Empty, null, [], source)
            : WorkerProjectedSetting.Absent(entry);
    }

    // ── Tenant- and assignment-scoped settings: the parent's value only ─────────────────────────

    private static WorkerProjectedSetting? ProjectParentSetting(
        WorkerSettingContract entry,
        IReadOnlyList<WorkerConfigurationLayer> layers,
        IReadOnlyDictionary<string, string?> parentValues,
        WorkerAssignmentKind kind,
        List<WorkerProjectionDiagnostic> refusals,
        List<WorkerProjectionDiagnostic> diagnostics)
    {
        foreach (var layer in layers)
        {
            if (ReadState(layer, entry).Kind != LayerStateKind.Absent)
                diagnostics.Add(new(WorkerProjectionCodes.ParentOwned, entry.Path, layer.Name));
        }

        if (!parentValues.TryGetValue(entry.Path, out var value) || value is null)
        {
            if (entry.RequiredFor.HasFlag(KindFlag(kind)))
            {
                refusals.Add(new(WorkerProjectionCodes.ParentValueRequired, entry.Path, WorkerProjectionSources.Parent));
                return null;
            }
            return WorkerProjectedSetting.Absent(entry);
        }
        if (!IsValidValue(entry, value))
        {
            refusals.Add(new(WorkerProjectionCodes.MalformedValue, entry.Path, WorkerProjectionSources.Parent));
            return null;
        }
        return new(entry.Path, entry.Shape, WorkerProjectedState.Values, CanonicalValue(entry, value), [], WorkerProjectionSources.Parent);
    }

    private static WorkerAssignmentKinds KindFlag(WorkerAssignmentKind kind) => (WorkerAssignmentKinds)(1 << (int)kind);

    // ── Post-merge checks ───────────────────────────────────────────────────────────────────────

    private static void CheckEmptyAuthorization(
        IReadOnlyDictionary<string, WorkerSettingContract> catalog,
        Dictionary<string, WorkerProjectedSetting> settings,
        List<WorkerProjectionDiagnostic> refusals)
    {
        foreach (var setting in settings.Values.Where(setting => setting.State == WorkerProjectedState.Empty))
        {
            var entry = catalog[setting.Path];
            if (entry.Role != WorkerSecurityRole.AllowList || entry.EmptySemantics != WorkerEmptySemantics.ConsumerWidens)
                continue;
            // A consumer that reads the union of a group is safe only if another member is populated.
            var unionPopulated = entry.UnionGroup is { } group && settings.Values.Any(other =>
                other.State == WorkerProjectedState.Values && catalog[other.Path].UnionGroup == group);
            if (!unionPopulated)
                refusals.Add(new(WorkerProjectionCodes.EmptyAuthorizationUnrepresentable, entry.Path, setting.Source));
        }
    }

    /// <summary>
    /// With a grant, the effective provider is the configured descriptor; with none configured the
    /// worker constructs no provider (a contract root never implies the host default). A configured
    /// descriptor must name the granted provider, and only the fields the effective provider reads
    /// are delivered: every other provider's fields are withheld.
    /// </summary>
    private static void CheckSecretProviderGrant(
        WorkerSecretProviderGrant? grant,
        IReadOnlyDictionary<string, WorkerSettingContract> catalog,
        Dictionary<string, WorkerProjectedSetting> settings,
        List<WorkerProjectionDiagnostic> refusals,
        List<WorkerProjectionDiagnostic> diagnostics)
    {
        if (grant is null) return;
        const string providerPath = "Governance:Secrets:Provider";
        if (!WorkerSettingCatalog.WorkerSecretProviders.Contains(grant.Provider ?? string.Empty, StringComparer.OrdinalIgnoreCase))
        {
            refusals.Add(new(WorkerProjectionCodes.SecretProviderUnsupported, providerPath, WorkerProjectionSources.Assignment));
            return;
        }

        string? effective = null;
        if (settings.TryGetValue(providerPath, out var descriptor) && descriptor.State == WorkerProjectedState.Values)
        {
            if (!string.Equals(descriptor.Value, grant.Provider, StringComparison.OrdinalIgnoreCase))
            {
                refusals.Add(new(WorkerProjectionCodes.SecretProviderGrantMismatch, providerPath, descriptor.Source));
                return;
            }
            effective = descriptor.Value;
        }

        var withheld = settings.Values
            .Where(setting => setting.State != WorkerProjectedState.Absent
                && catalog.TryGetValue(setting.Path, out var entry)
                && entry.SecretProvider is { } owner
                && (effective is null || !string.Equals(owner, effective, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        foreach (var setting in withheld)
        {
            settings[setting.Path] = WorkerProjectedSetting.Absent(catalog[setting.Path]);
            diagnostics.Add(new(WorkerProjectionCodes.SecretProviderFieldWithheld, setting.Path, setting.Source));
        }
    }

    /// <summary>
    /// Last line before encoding: every admitted string is well-formed UTF-16. A lone surrogate would
    /// be replaced during UTF-8 encoding, so two different inputs could bind and hash alike.
    /// </summary>
    private static void CheckWellFormedText(
        Dictionary<string, WorkerProjectedSetting> settings,
        List<WorkerProjectionDiagnostic> refusals)
    {
        foreach (var setting in settings.Values)
        {
            if (setting.Value is not null && !IsWellFormedUtf16(setting.Value))
                refusals.Add(new(WorkerProjectionCodes.MalformedValue, setting.Path, setting.Source));
            foreach (var element in setting.Elements.Where(element => !IsWellFormedUtf16(element.Value)))
                refusals.Add(new(WorkerProjectionCodes.MalformedValue,
                    setting.Path + ConfigurationPath.KeyDelimiter + element.Index.ToString(CultureInfo.InvariantCulture),
                    element.Source));
        }
    }

    internal static bool IsWellFormedUtf16(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            if (char.IsHighSurrogate(value[i]) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                i++;
            else if (char.IsSurrogate(value[i]))
                return false;
        }
        return true;
    }

    // ── Assignment restrictions: narrowing only ─────────────────────────────────────────────────

    private static WorkerProjectedSetting? ApplyRestriction(
        WorkerSettingContract entry,
        WorkerProjectedSetting effective,
        WorkerSettingRestriction? restriction,
        List<WorkerProjectionDiagnostic> refusals)
    {
        WorkerProjectedSetting? Refuse(string code)
        {
            refusals.Add(new(code, entry.Path, WorkerProjectionSources.Assignment));
            return null;
        }

        if (restriction is null) return Refuse(WorkerProjectionCodes.RestrictionInvalid);
        if (entry.Scope != WorkerSettingScope.Host || entry.UnionGroup is not null)
            return Refuse(WorkerProjectionCodes.RestrictionUnsupported);

        switch (entry.Role)
        {
            case WorkerSecurityRole.AllowList:
            case WorkerSecurityRole.DenyList:
                {
                    if (restriction.Values is null || restriction.Scalar is not null
                        || restriction.Values.Any(value => !IsValidValue(entry, value)))
                        return Refuse(WorkerProjectionCodes.RestrictionInvalid);
                    var restricted = entry.Role == WorkerSecurityRole.AllowList
                        ? IntersectAllowList(entry, effective, restriction.Values)
                        : UnionDenyList(entry, effective, restriction.Values);
                    return restricted ?? Refuse(WorkerProjectionCodes.ListIndexExhausted);
                }

            case WorkerSecurityRole.Ceiling:
                {
                    if (restriction.Scalar is null || restriction.Values is not null || !IsValidValue(entry, restriction.Scalar))
                        return Refuse(WorkerProjectionCodes.RestrictionInvalid);
                    var currentText = effective.State == WorkerProjectedState.Values ? effective.Value : entry.DefaultValue;
                    if (currentText is null) return Refuse(WorkerProjectionCodes.RestrictionUnsupported);

                    // Compare effective limits: the unlimited sentinel is larger than every limit.
                    if (EffectiveLimit(entry, restriction.Scalar) >= EffectiveLimit(entry, currentText))
                        return effective;
                    return new(entry.Path, entry.Shape, WorkerProjectedState.Values,
                        CanonicalNumber(entry, restriction.Scalar), [], WorkerProjectionSources.Assignment);
                }

            case WorkerSecurityRole.RequireFlag:
            case WorkerSecurityRole.PermitFlag:
                {
                    if (restriction.Scalar is null || restriction.Values is not null
                        || !bool.TryParse(restriction.Scalar, out var requested))
                        return Refuse(WorkerProjectionCodes.RestrictionInvalid);
                    var currentText = effective.State == WorkerProjectedState.Values ? effective.Value : entry.DefaultValue;
                    if (currentText is null || !bool.TryParse(currentText, out var current))
                        return Refuse(WorkerProjectionCodes.RestrictionUnsupported);

                    var result = entry.Role == WorkerSecurityRole.RequireFlag ? current || requested : current && requested;
                    return result == current
                        ? effective
                        : new(entry.Path, entry.Shape, WorkerProjectedState.Values, result ? "true" : "false", [],
                            WorkerProjectionSources.Assignment);
                }

            default:
                return Refuse(WorkerProjectionCodes.RestrictionUnsupported);
        }
    }

    /// <summary>
    /// Keeps each effective element the restriction covers (original index and source), and adds
    /// each restriction element an effective element covers, after the highest index. Never wider
    /// than either input. Null when an element must be added but no index is left above the highest.
    /// </summary>
    private static WorkerProjectedSetting? IntersectAllowList(
        WorkerSettingContract entry, WorkerProjectedSetting effective, IReadOnlyList<string> restriction)
    {
        var comparer = ComparerFor(entry.ValueType);
        IReadOnlyList<WorkerListElement> current = effective.State switch
        {
            WorkerProjectedState.Values => effective.Elements,
            WorkerProjectedState.Absent when entry.AbsentAuthorizesAll => [new WorkerListElement(-1, "*", WorkerProjectionSources.Absent)],
            _ => [],
        };

        var kept = current
            .Where(element => element.Index >= 0 && restriction.Any(pattern => Covers(entry.ValueType, pattern, element.Value)))
            .ToList();
        var next = NextIndex(current);
        foreach (var value in restriction.Distinct(comparer))
        {
            if (kept.Any(element => comparer.Equals(element.Value, value))) continue;
            if (!current.Any(element => Covers(entry.ValueType, element.Value, value))) continue;
            if (next > int.MaxValue) return null;
            kept.Add(new WorkerListElement((int)next++, value, WorkerProjectionSources.Assignment));
        }
        return Restricted(entry, kept);
    }

    /// <summary>Null when an element must be added but no index is left above the highest.</summary>
    private static WorkerProjectedSetting? UnionDenyList(
        WorkerSettingContract entry, WorkerProjectedSetting effective, IReadOnlyList<string> restriction)
    {
        var comparer = ComparerFor(entry.ValueType);
        var combined = effective.State == WorkerProjectedState.Values ? effective.Elements.ToList() : [];
        var next = NextIndex(combined);
        foreach (var value in restriction.Distinct(comparer))
        {
            if (combined.Any(element => comparer.Equals(element.Value, value))) continue;
            if (next > int.MaxValue) return null;
            combined.Add(new WorkerListElement((int)next++, value, WorkerProjectionSources.Assignment));
        }
        return Restricted(entry, combined);
    }

    /// <summary>The index after the highest, widened so that int.MaxValue + 1 is not negative.</summary>
    private static long NextIndex(IReadOnlyList<WorkerListElement> elements) =>
        elements.Count == 0 ? 0 : elements.Max(element => (long)element.Index) + 1;

    private static WorkerProjectedSetting Restricted(WorkerSettingContract entry, List<WorkerListElement> elements) =>
        elements.Count == 0
            ? new(entry.Path, entry.Shape, WorkerProjectedState.Empty, null, [], WorkerProjectionSources.Assignment)
            : new(entry.Path, entry.Shape, WorkerProjectedState.Values, null,
                [.. elements.OrderBy(element => element.Index)], WorkerProjectionSources.Assignment);

    private static decimal EffectiveLimit(WorkerSettingContract entry, string text)
    {
        var value = decimal.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);
        return entry.UnlimitedValue is { } unlimited && value == unlimited ? decimal.MaxValue : value;
    }

    private static string CanonicalNumber(WorkerSettingContract entry, string text)
    {
        var value = decimal.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);
        if (entry.ValueType != WorkerValueType.Number)
            return decimal.ToInt64(value).ToString(CultureInfo.InvariantCulture);
        // No sign on zero; scale (trailing zeros) is kept, it never changes the number.
        return (value == 0m ? decimal.Zero : value).ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// A validated scalar as consumers receive it: numbers in one invariant spelling (no "+", leading
    /// zeros or signed zero), so every consumer and every culture reads the same number.
    /// </summary>
    internal static string CanonicalValue(WorkerSettingContract entry, string value) =>
        entry.ValueType is WorkerValueType.Int or WorkerValueType.Long or WorkerValueType.Number
            && IsValidValue(entry, value) && !value.StartsWith("ENC:", StringComparison.Ordinal)
            ? CanonicalNumber(entry, value)
            : value;

    internal static bool Covers(WorkerValueType type, string pattern, string element)
    {
        var comparer = ComparerFor(type);
        if (comparer.Equals(pattern, element)) return true;
        if (type is WorkerValueType.HostPattern or WorkerValueType.EnvVarName && pattern == "*") return true;
        if (type == WorkerValueType.HostPattern && pattern.StartsWith("*.", StringComparison.Ordinal))
        {
            // "*.example.com" covers "a.example.com" and "*.a.example.com", never "example.com"
            // itself (narrower than SecurityService, never wider).
            var suffix = pattern[1..];
            var candidate = element.StartsWith("*.", StringComparison.Ordinal) ? element[1..] : element;
            return candidate.Length > suffix.Length && candidate.EndsWith(suffix, StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }

    internal static StringComparer ComparerFor(WorkerValueType type) =>
        type is WorkerValueType.AbsolutePath or WorkerValueType.PathText && OperatingSystem.IsLinux()
            ? StringComparer.Ordinal
            : StringComparer.OrdinalIgnoreCase;

    private static string ElementPath(WorkerSettingContract entry, int index) =>
        entry.Path + ConfigurationPath.KeyDelimiter + index.ToString(CultureInfo.InvariantCulture);

    // ── Reading one layer ───────────────────────────────────────────────────────────────────────

    private enum LayerStateKind { Absent, Empty, Scalar, List, Malformed }

    private sealed record LayerState(LayerStateKind Kind, string? Scalar, IReadOnlyList<(int Index, string Value)> Elements)
    {
        public static readonly LayerState AbsentState = new(LayerStateKind.Absent, null, []);
        public static readonly LayerState EmptyState = new(LayerStateKind.Empty, null, []);
        public static readonly LayerState MalformedState = new(LayerStateKind.Malformed, null, []);
    }

    private static LayerState ReadState(WorkerConfigurationLayer layer, WorkerSettingContract entry)
    {
        var provider = layer.Provider;
        var hasValue = provider.TryGet(entry.Path, out var value);
        var children = provider.GetChildKeys([], entry.Path).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var json = layer.Format == WorkerLayerFormat.Json;

        if (entry.Shape == WorkerSettingShape.Scalar)
        {
            if (children.Length > 0) return LayerState.MalformedState;
            if (!hasValue) return LayerState.AbsentState;
            if (json)
            {
                // The provider reads [] and "" alike, and {} and null alike: the document decides.
                return JsonKind(layer, entry.Path) switch
                {
                    JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False
                        => new LayerState(LayerStateKind.Scalar, value ?? string.Empty, []),
                    // An explicit JSON null reads as "not set", exactly as consumers see it today.
                    JsonValueKind.Null => LayerState.AbsentState,
                    _ => LayerState.MalformedState,
                };
            }
            return value is null ? LayerState.AbsentState : new LayerState(LayerStateKind.Scalar, value, []);
        }

        // One list, one representation per document: an array beside flattened indexed keys for the
        // same list (or two arrays reaching one path) is ambiguous, whatever the provider makes of it.
        if (json && HasConflictingRoutes(layer, entry.Path)) return LayerState.MalformedState;

        if (children.Length == 0)
        {
            if (!hasValue) return LayerState.AbsentState;
            if (json)
            {
                switch (JsonKind(layer, entry.Path))
                {
                    case JsonValueKind.Array:
                        return LayerState.EmptyState;
                    case JsonValueKind.String when entry.AcceptsDelimitedScalar:
                        return Delimited(value);
                    default:
                        // {} or null is not an authorization list, and neither is a bare string.
                        return LayerState.MalformedState;
                }
            }
            if (string.IsNullOrEmpty(value)) return LayerState.EmptyState;
            return entry.AcceptsDelimitedScalar ? Delimited(value) : LayerState.MalformedState;
        }

        // A flat layer that declares the list empty (null or "") and also gives it indexed entries
        // states two different lists in one source: refuse rather than let either win. (In a JSON
        // document the same conflict is caught by HasConflictingRoutes.)
        if (hasValue && (!json || !string.IsNullOrEmpty(value))) return LayerState.MalformedState;

        var elements = new List<(int, string)>();
        foreach (var child in children)
        {
            var childPath = ConfigurationPath.Combine(entry.Path, child);
            // One spelling per index: "00" or "+0" would alias index 0.
            if (!int.TryParse(child, NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                || index.ToString(CultureInfo.InvariantCulture) != child
                || provider.GetChildKeys([], childPath).Any()
                || !provider.TryGet(childPath, out var element)
                || element is null)
                return LayerState.MalformedState;
            if (json && JsonKind(layer, childPath) is not (JsonValueKind.String or JsonValueKind.Number))
                return LayerState.MalformedState;
            elements.Add((index, element));
        }
        return new LayerState(LayerStateKind.List, null, elements);
    }

    private static LayerState Delimited(string? value)
    {
        var parts = (value ?? string.Empty).Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length == 0
            ? LayerState.EmptyState
            : new LayerState(LayerStateKind.List, null, parts.Select((part, index) => (index, part)).ToArray());
    }

    /// <summary>The JSON kind of the node a configuration path names, or Undefined if none does.</summary>
    private static JsonValueKind JsonKind(WorkerConfigurationLayer layer, string path)
    {
        if (layer.Document is not { } root) return JsonValueKind.Undefined;
        return Find(root, path.Split(ConfigurationPath.KeyDelimiter), 0)?.ValueKind ?? JsonValueKind.Undefined;

        static JsonElement? Find(JsonElement node, string[] segments, int at)
        {
            if (at == segments.Length) return node;
            JsonElement? found = null;
            if (node.ValueKind == JsonValueKind.Object)
            {
                // A property name may itself contain ':' (it then spans several segments).
                foreach (var property in node.EnumerateObject())
                {
                    var parts = property.Name.Split(ConfigurationPath.KeyDelimiter);
                    if (at + parts.Length > segments.Length) continue;
                    var matches = true;
                    for (var i = 0; i < parts.Length && matches; i++)
                        matches = string.Equals(parts[i], segments[at + i], StringComparison.OrdinalIgnoreCase);
                    if (matches && Find(property.Value, segments, at + parts.Length) is { } match)
                        found = match;
                }
            }
            else if (node.ValueKind == JsonValueKind.Array
                && int.TryParse(segments[at], NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                && index < node.GetArrayLength())
            {
                found = Find(node[index], segments, at + 1);
            }
            return found;
        }
    }

    /// <summary>
    /// True when a document reaches <paramref name="path"/> by more than one route: two nodes at the
    /// path, or a node at the path plus a node below it whose JSON parent is above the path (a
    /// flattened indexed property beside the list itself).
    /// </summary>
    private static bool HasConflictingRoutes(WorkerConfigurationLayer layer, string path)
    {
        if (layer.Document is not { } root) return false;
        var target = path.Split(ConfigurationPath.KeyDelimiter);
        int atPath = 0, entering = 0;
        Walk(root, []);
        return atPath > 1 || (atPath == 1 && entering > 0);

        void Walk(JsonElement node, List<string> segments)
        {
            if (node.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in node.EnumerateObject())
                    Visit(property.Value, segments, property.Name.Split(ConfigurationPath.KeyDelimiter));
            }
            else if (node.ValueKind == JsonValueKind.Array)
            {
                var index = 0;
                foreach (var item in node.EnumerateArray())
                    Visit(item, segments, [(index++).ToString(CultureInfo.InvariantCulture)]);
            }
        }

        void Visit(JsonElement child, List<string> parent, string[] parts)
        {
            var childPath = new List<string>(parent.Count + parts.Length);
            childPath.AddRange(parent);
            childPath.AddRange(parts);
            var shared = Math.Min(childPath.Count, target.Length);
            for (var i = 0; i < shared; i++)
            {
                if (!string.Equals(childPath[i], target[i], StringComparison.OrdinalIgnoreCase)) return;
            }
            if (childPath.Count == target.Length) atPath++;
            else if (childPath.Count > target.Length && parent.Count < target.Length) entering++;
            // Below the path only the routes into it matter; a node inside the list is not a second route.
            if (childPath.Count < target.Length) Walk(child, childPath);
        }
    }

    private static void CheckAlternateSeparatorKeys(
        IReadOnlyList<WorkerConfigurationLayer> layers,
        IReadOnlyDictionary<string, WorkerSettingContract> catalog,
        List<WorkerProjectionDiagnostic> refusals,
        List<WorkerProjectionDiagnostic> diagnostics)
    {
        foreach (var layer in layers)
        {
            foreach (var key in EnumerateKeys(layer.Provider, null))
            {
                if (!key.Contains("__", StringComparison.Ordinal)) continue;
                var normalized = key.Replace("__", ConfigurationPath.KeyDelimiter, StringComparison.Ordinal);
                var target = catalog.Values.FirstOrDefault(entry =>
                    WorkerSettingCatalog.IsAtOrBelow(normalized, entry.Path)
                    || WorkerSettingCatalog.IsAtOrBelow(entry.Path, normalized));
                if (target is null) continue;
                // The same setting spelled two ways in one layer is ambiguous; consumers today read
                // only the ":" form, so projecting either could change behavior.
                (target.IsSecurity ? refusals : diagnostics).Add(
                    new(WorkerProjectionCodes.AlternateSeparator, target.Path, layer.Name));
            }
        }
    }

    /// <summary>
    /// Keys that two entries of one layer named alike (see <see cref="WorkerConfigurationLayer.CollidedKeys"/>):
    /// for a contract field, which entry won is an accident of input order.
    /// </summary>
    private static void CheckCollidedKeys(
        IReadOnlyList<WorkerConfigurationLayer> layers,
        IReadOnlyDictionary<string, WorkerSettingContract> catalog,
        List<WorkerProjectionDiagnostic> refusals,
        List<WorkerProjectionDiagnostic> diagnostics)
    {
        foreach (var layer in layers)
        {
            foreach (var key in layer.CollidedKeys)
            {
                var target = catalog.Values.FirstOrDefault(entry =>
                    WorkerSettingCatalog.IsAtOrBelow(key, entry.Path)
                    || WorkerSettingCatalog.IsAtOrBelow(entry.Path, key));
                if (target is null) continue; // Not delivered to a worker, so nothing to decide.
                (target.IsSecurity ? refusals : diagnostics).Add(
                    new(WorkerProjectionCodes.CollidingKeys, target.Path, layer.Name));
            }
        }
    }

    private static IEnumerable<string> EnumerateKeys(IConfigurationProvider provider, string? parent)
    {
        foreach (var child in provider.GetChildKeys([], parent).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var path = parent is null ? child : ConfigurationPath.Combine(parent, child);
            yield return path;
            foreach (var descendant in EnumerateKeys(provider, path))
                yield return descendant;
        }
    }

    // ── Validation ──────────────────────────────────────────────────────────────────────────────

    internal static bool IsValidValue(WorkerSettingContract entry, string? value)
    {
        if (value is null || !IsWellFormedUtf16(value)) return false;
        if (entry.Sensitivity == WorkerSensitivity.Sealed && value.StartsWith("ENC:", StringComparison.Ordinal))
            return true;
        if (value.Length > entry.MaxLength || value.Any(char.IsControl)) return false;

        return entry.ValueType switch
        {
            WorkerValueType.Bool => bool.TryParse(value, out _),
            WorkerValueType.Int => IsNumber(entry, value, integral: true) && decimal.Parse(value, CultureInfo.InvariantCulture) is >= int.MinValue and <= int.MaxValue,
            WorkerValueType.Long => IsNumber(entry, value, integral: true) && decimal.Parse(value, CultureInfo.InvariantCulture) is >= long.MinValue and <= long.MaxValue,
            WorkerValueType.Number => IsNumber(entry, value, integral: false),
            WorkerValueType.Text => true,
            WorkerValueType.Enum => entry.AllowedValues.Contains(value, StringComparer.OrdinalIgnoreCase),
            WorkerValueType.PathText => value.Trim().Length > 0 && value.IndexOfAny(Path.GetInvalidPathChars()) < 0,
            WorkerValueType.AbsolutePath => value.Length > 0 && value.IndexOfAny(Path.GetInvalidPathChars()) < 0
                && Path.IsPathFullyQualified(value),
            WorkerValueType.HostPattern => value == "*" || IsHost(value.StartsWith("*.", StringComparison.Ordinal) ? value[2..] : value),
            WorkerValueType.ExactHost => !value.Contains('*') && IsHost(value),
            WorkerValueType.Cidr => InfrastructureEgressFence.IsValidDeniedRange(value),
            WorkerValueType.Port => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var port)
                && port is >= 1 and <= 65535,
            WorkerValueType.Extension => ExtensionRegex().IsMatch(value),
            WorkerValueType.EnvVarName => value == "*" || IdentifierRegex().IsMatch(value),
            WorkerValueType.Identifier => IdentifierRegex().IsMatch(value),
            WorkerValueType.AbsoluteUri => Uri.TryCreate(value, UriKind.Absolute, out var uri)
                && string.IsNullOrEmpty(uri.UserInfo),
            WorkerValueType.ImageReference => value.Length > 0 && !value.Any(char.IsWhiteSpace),
            _ => false,
        };
    }

    /// <summary>Most fractional digits a Number may carry (Docker's own CPU precision is 1e-9).</summary>
    internal const int MaxFractionalDigits = 9;

    /// <summary>
    /// Invariant digits only (no exponent, separators or whitespace), within the entry's domain. A
    /// fractional value must be exact in decimal: a value decimal would round (which could round a
    /// ceiling up) is malformed.
    /// </summary>
    private static bool IsNumber(WorkerSettingContract entry, string value, bool integral)
    {
        var styles = integral ? NumberStyles.AllowLeadingSign : NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint;
        if (!decimal.TryParse(value, styles, CultureInfo.InvariantCulture, out var number)) return false;
        if (!integral)
        {
            var point = value.IndexOf('.', StringComparison.Ordinal);
            var fractionalDigits = point < 0 ? 0 : value.Length - point - 1;
            if (fractionalDigits > MaxFractionalDigits || number.Scale != fractionalDigits) return false;
        }
        if (entry.Minimum is { } minimum && (entry.MinimumExclusive ? number <= minimum : number < minimum)) return false;
        return entry.Maximum is not { } maximum || number <= maximum;
    }

    private static bool IsHost(string value) =>
        value.Length > 0 && Uri.CheckHostName(value.Trim('[', ']')) != UriHostNameType.Unknown;

    [GeneratedRegex(@"^\.?[A-Za-z0-9_-]{1,32}$")]
    private static partial Regex ExtensionRegex();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex IdentifierRegex();

    // ── Canonical encoding and digest ───────────────────────────────────────────────────────────

    /// <summary>
    /// Deterministic canonical JSON of the contract a worker receives: settings in ordinal path
    /// order, every string JSON-escaped (so no element text can imitate a delimiter), list elements
    /// with their indices and sources. Sealed values contribute their path and state only.
    /// </summary>
    internal static byte[] Encode(
        int contractVersion,
        WorkerAssignmentKind kind,
        IReadOnlyDictionary<string, WorkerProjectedSetting> settings,
        IReadOnlyDictionary<string, WorkerSettingContract> catalog)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("contractVersion", contractVersion);
            writer.WriteString("assignmentKind", kind.ToString());
            writer.WriteStartArray("settings");
            foreach (var setting in settings.Values.OrderBy(setting => setting.Path, StringComparer.Ordinal))
            {
                var sealedEntry = catalog.TryGetValue(setting.Path, out var entry) && entry.Sensitivity == WorkerSensitivity.Sealed;
                writer.WriteStartObject();
                writer.WriteString("path", setting.Path);
                writer.WriteString("shape", setting.Shape.ToString());
                writer.WriteString("state", setting.State.ToString());
                writer.WriteString("source", setting.Source);
                if (setting.Value is not null && !sealedEntry) writer.WriteString("value", setting.Value);
                writer.WriteStartArray("elements");
                foreach (var element in setting.Elements)
                {
                    writer.WriteStartObject();
                    writer.WriteNumber("index", element.Index);
                    if (!sealedEntry) writer.WriteString("value", element.Value);
                    writer.WriteString("source", element.Source);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        return buffer.ToArray();
    }

    internal static string ComputeDigest(
        int contractVersion,
        WorkerAssignmentKind kind,
        IReadOnlyDictionary<string, WorkerProjectedSetting> settings,
        IReadOnlyDictionary<string, WorkerSettingContract> catalog) =>
        Convert.ToHexString(SHA256.HashData(Encode(contractVersion, kind, settings, catalog))).ToLowerInvariant();
}
