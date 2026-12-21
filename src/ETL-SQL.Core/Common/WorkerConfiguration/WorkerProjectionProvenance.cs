using System;
using System.Collections.Generic;
using System.Globalization;

namespace ETL_SQL.Common.WorkerConfiguration;

/// <summary>
/// The provenance rules the projector guarantees for one projected setting, decidable from the
/// setting alone. The projector checks its own output against them and the
/// worker's transport validator checks what it receives, so the two cannot drift apart. They
/// establish structural possibility only: whether the parent was entitled to a restriction, and how
/// much it narrowed, needs the parent's inputs and is not decided here.
/// </summary>
internal static class WorkerProjectionProvenance
{
    /// <summary>
    /// Whether the restriction step could give this field <c>assignment</c> provenance: host scope,
    /// not a union member, and a role the restriction step accepts.
    /// </summary>
    internal static bool CanCarryRestriction(WorkerSettingContract entry) =>
        entry.Scope == WorkerSettingScope.Host
        && entry.UnionGroup is null
        && entry.Role switch
        {
            WorkerSecurityRole.AllowList or WorkerSecurityRole.DenyList => entry.Shape == WorkerSettingShape.List,
            WorkerSecurityRole.Ceiling or WorkerSecurityRole.RequireFlag or WorkerSecurityRole.PermitFlag => entry.Shape == WorkerSettingShape.Scalar,
            _ => false,
        };

    /// <summary>Whether the projector could have produced <paramref name="setting"/> for <paramref name="entry"/>.</summary>
    internal static bool IsProducible(WorkerSettingContract entry, WorkerProjectedSetting setting)
    {
        if (entry.Scope != WorkerSettingScope.Host || setting.State == WorkerProjectedState.Absent) return true;
        if (string.Equals(setting.Source, WorkerProjectionSources.Assignment, StringComparison.Ordinal))
        {
            if (!CanCarryRestriction(entry)) return false;
            switch (entry.Role)
            {
                // A narrowed flag differs from the effective value only in the narrowing direction.
                case WorkerSecurityRole.RequireFlag:
                    return string.Equals(setting.Value, "true", StringComparison.Ordinal);
                case WorkerSecurityRole.PermitFlag:
                    return string.Equals(setting.Value, "false", StringComparison.Ordinal);
                // A narrowed ceiling is below the effective one, so never the "no limit" sentinel.
                case WorkerSecurityRole.Ceiling:
                    return entry.UnlimitedValue is not { } unlimited
                           || decimal.Parse(setting.Value!, NumberStyles.Float, CultureInfo.InvariantCulture) != unlimited;
                default:
                    return IsProducibleNarrowedList(entry, setting.Elements);
            }
        }
        return entry.Shape != WorkerSettingShape.List
               || setting.State != WorkerProjectedState.Values
               || IsProducibleLayerList(setting);
    }

    /// <summary>
    /// A layer's list is merged from the highest eligible layer that sets it down to the first
    /// explicit empty: the declared source is that highest layer, its own elements win their indices
    /// (so at least one is present), and no element comes from a layer above it.
    /// </summary>
    private static bool IsProducibleLayerList(WorkerProjectedSetting setting)
    {
        if (!TryPrecedence(setting.Source, out var winner)) return false;
        var ownElement = false;
        foreach (var element in setting.Elements)
        {
            if (!TryPrecedence(element.Source, out var layer) || layer > winner) return false;
            ownElement |= layer == winner;
        }
        return ownElement;
    }

    /// <summary>
    /// A narrowed list keeps effective elements at their indices and appends its own, in index
    /// order, at consecutive indices after them: a deny-list right after the highest effective
    /// element (or at zero), an allow-list after the highest effective element it was given, which it
    /// may have dropped. Each appended value is new: equal to no kept element and no other appended
    /// one, under the field's comparison.
    /// </summary>
    private static bool IsProducibleNarrowedList(WorkerSettingContract entry, IReadOnlyList<WorkerListElement> elements)
    {
        var comparer = WorkerConfigurationProjector.ComparerFor(entry.ValueType);
        var kept = new HashSet<string>(comparer);
        var appended = new HashSet<string>(comparer);
        var highestKept = -1L;
        long? next = null;
        foreach (var element in elements)
        {
            if (!string.Equals(element.Source, WorkerProjectionSources.Assignment, StringComparison.Ordinal))
            {
                if (next is not null || !TryPrecedence(element.Source, out _)) return false;
                highestKept = element.Index;
                kept.Add(element.Value);
                continue;
            }
            var expected = next is { } following
                ? element.Index == following
                : entry.Role == WorkerSecurityRole.DenyList ? element.Index == highestKept + 1 : element.Index > highestKept;
            if (!expected || kept.Contains(element.Value) || !appended.Add(element.Value)) return false;
            next = element.Index + 1L;
        }
        return true;
    }

    /// <summary>A layer kind's precedence (higher wins), from its exact name only.</summary>
    internal static bool TryPrecedence(string source, out int precedence)
    {
        precedence = 0;
        if (!Enum.TryParse<WorkerSettingSources>(source, ignoreCase: false, out var kind)
            || kind == WorkerSettingSources.None
            || (kind & (kind - 1)) != 0
            || !string.Equals(kind.ToString(), source, StringComparison.Ordinal))
            return false;
        precedence = (int)kind;
        return true;
    }
}
