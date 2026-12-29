using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using ETL_SQL.Core.Governance.WorkerProtocol;

namespace ETL_SQL.Common.WorkerConfiguration;

/// <summary>
/// Carries a <see cref="WorkerConfigurationProjection"/> inside the worker assignment and
/// revalidates it in the worker against <b>this build's</b> contract before anything binds it. The
/// worker trusts nothing the frame says about eligibility, shape, value domain or completeness: every
/// entry is checked again, absent entries are restored as absent, and the digest is recomputed and
/// compared. A failure names only a fixed rejection code.
/// </summary>
/// <remarks>
/// The digest is integrity across the channel and process boundary, not authentication: authority
/// comes from the parent-created channel. Sealed values are carried as written and are
/// outside the digest, as in the projection itself.
/// </remarks>
public static class WorkerConfigurationTransport
{
    /// <summary>Most settings plus list elements one assignment may carry.</summary>
    public const int MaximumEntries = 4096;

    private const string SecretProviderPath = "Governance:Secrets:Provider";

    private static readonly FrozenSet<string> LayerSourceNames = new[]
    {
        WorkerSettingSources.Defaults, WorkerSettingSources.Registry, WorkerSettingSources.Operator,
        WorkerSettingSources.InstalledSecrets, WorkerSettingSources.Environment, WorkerSettingSources.Override,
        WorkerSettingSources.Policy,
    }.Select(kind => kind.ToString()).ToFrozenSet(StringComparer.Ordinal);

    public static void Write(Utf8JsonWriter writer, WorkerConfigurationProjection projection)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(projection);
        writer.WriteStartObject();
        writer.WriteNumber("contractVersion", projection.ContractVersion);
        writer.WriteString("assignmentKind", projection.AssignmentKind.ToString());
        writer.WriteString("digest", projection.Digest);
        writer.WriteStartArray("settings");
        foreach (var setting in projection.Settings.Values
                     .Where(setting => setting.State != WorkerProjectedState.Absent)
                     .OrderBy(setting => setting.Path, StringComparer.Ordinal))
        {
            writer.WriteStartObject();
            writer.WriteString("path", setting.Path);
            writer.WriteString("state", setting.State.ToString());
            writer.WriteString("source", setting.Source);
            if (setting.Value is null) writer.WriteNull("value");
            else writer.WriteString("value", setting.Value);
            writer.WriteStartArray("elements");
            foreach (var element in setting.Elements)
            {
                writer.WriteStartObject();
                writer.WriteNumber("index", element.Index);
                writer.WriteString("value", element.Value);
                writer.WriteString("source", element.Source);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    /// <summary>
    /// Rebuilds the projection from <paramref name="element"/> after revalidating every entry, or
    /// throws <see cref="WorkerProtocolException"/> (<see cref="WorkerRejectionCode.ContractVersion"/>,
    /// <see cref="WorkerRejectionCode.Configuration"/>, <see cref="WorkerRejectionCode.Limits"/> or
    /// <see cref="WorkerRejectionCode.Syntax"/>).
    /// </summary>
    public static WorkerConfigurationProjection Read(JsonElement element) => Read(element, WorkerSettingCatalog.Entries);

    internal static WorkerConfigurationProjection Read(JsonElement element, IReadOnlyDictionary<string, WorkerSettingContract> catalog)
    {
        WorkerProtocolJson.RequireMembers(element, "contractVersion", "assignmentKind", "digest", "settings");
        if (WorkerProtocolJson.Int64(element, "contractVersion") != WorkerSettingCatalog.ContractVersion)
            throw new WorkerProtocolException(WorkerRejectionCode.ContractVersion);

        var kind = WorkerProtocolJson.String(element, "assignmentKind", 16) switch
        {
            nameof(WorkerAssignmentKind.HostJob) => WorkerAssignmentKind.HostJob,
            nameof(WorkerAssignmentKind.TenantJob) => WorkerAssignmentKind.TenantJob,
            _ => throw new WorkerProtocolException(WorkerRejectionCode.Configuration),
        };
        var digest = WorkerProtocolJson.String(element, "digest", 64);
        if (!WorkerProtocolText.IsLowerHexSha256(digest))
            throw new WorkerProtocolException(WorkerRejectionCode.Configuration);

        var array = WorkerProtocolJson.Member(element, "settings", JsonValueKind.Array);
        var settings = new Dictionary<string, WorkerProjectedSetting>(StringComparer.Ordinal);
        var entries = 0;
        foreach (var item in array.EnumerateArray())
        {
            if (++entries > MaximumEntries)
                throw new WorkerProtocolException(WorkerRejectionCode.Limits);
            var setting = ReadSetting(item, kind, catalog, ref entries);
            if (!settings.TryAdd(setting.Path, setting))
                throw new WorkerProtocolException(WorkerRejectionCode.Configuration);
        }

        foreach (var entry in catalog.Values)
        {
            if (settings.ContainsKey(entry.Path)) continue;
            // A field the parent must supply for this kind of assignment cannot be absent.
            if (entry.RequiredFor.HasFlag((WorkerAssignmentKinds)(1 << (int)kind)))
                throw new WorkerProtocolException(WorkerRejectionCode.Configuration);
            settings[entry.Path] = WorkerProjectedSetting.Absent(entry);
        }

        CheckEmptyAuthorization(catalog, settings);
        CheckSecretProvider(catalog, settings);

        var frozen = settings.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
        var computed = WorkerConfigurationProjector.ComputeDigest(WorkerSettingCatalog.ContractVersion, kind, frozen, catalog);
        if (!string.Equals(computed, digest, StringComparison.Ordinal))
            throw new WorkerProtocolException(WorkerRejectionCode.Configuration);
        return new WorkerConfigurationProjection(WorkerSettingCatalog.ContractVersion, kind, frozen, [], digest);
    }

    private static WorkerProjectedSetting ReadSetting(
        JsonElement item, WorkerAssignmentKind kind, IReadOnlyDictionary<string, WorkerSettingContract> catalog, ref int entries)
    {
        WorkerProtocolJson.RequireMembers(item, "path", "state", "source", "value", "elements");
        var path = WorkerProtocolJson.String(item, "path", 256);
        // The canonical catalog spelling only: no case or separator variants on the wire.
        if (!catalog.TryGetValue(path, out var entry) || !string.Equals(entry.Path, path, StringComparison.Ordinal))
            throw new WorkerProtocolException(WorkerRejectionCode.Configuration);

        var state = WorkerProtocolJson.String(item, "state", 16) switch
        {
            nameof(WorkerProjectedState.Empty) => WorkerProjectedState.Empty,
            nameof(WorkerProjectedState.Values) => WorkerProjectedState.Values,
            _ => throw new WorkerProtocolException(WorkerRejectionCode.Configuration),
        };
        var source = WorkerProtocolJson.String(item, "source", 32);
        var restricted = string.Equals(source, WorkerProjectionSources.Assignment, StringComparison.Ordinal);
        RequireSource(entry, source, allowAssignment: WorkerProjectionProvenance.CanCarryRestriction(entry));
        var value = WorkerProtocolJson.NullableString(item, "value", WorkerProtocolConstants.AssignmentMaximumBytes);

        var elements = ImmutableArray.CreateBuilder<WorkerListElement>();
        var lastIndex = -1L;
        foreach (var element in WorkerProtocolJson.Member(item, "elements", JsonValueKind.Array).EnumerateArray())
        {
            if (++entries > MaximumEntries)
                throw new WorkerProtocolException(WorkerRejectionCode.Limits);
            WorkerProtocolJson.RequireMembers(element, "index", "value", "source");
            var index = WorkerProtocolJson.Int64(element, "index");
            if (index <= lastIndex || index > int.MaxValue)
                throw new WorkerProtocolException(WorkerRejectionCode.Configuration);
            lastIndex = index;
            var elementValue = WorkerProtocolJson.String(element, "value", WorkerProtocolConstants.AssignmentMaximumBytes);
            var elementSource = WorkerProtocolJson.String(element, "source", 32);
            // Only a narrowed list adds elements of its own; a layer's list holds layer elements only.
            RequireSource(entry, elementSource, allowAssignment: restricted);
            // Security elements carry the same domain the projector enforces; tuning elements are
            // checked only for well-formed text, exactly as the projector delivers them.
            var valid = entry.IsSecurity
                ? WorkerConfigurationProjector.IsValidValue(entry, elementValue)
                : WorkerConfigurationProjector.IsWellFormedUtf16(elementValue);
            if (!valid)
                throw new WorkerProtocolException(WorkerRejectionCode.Configuration);
            elements.Add(new WorkerListElement((int)index, elementValue, elementSource));
        }

        if (entry.Shape == WorkerSettingShape.Scalar)
        {
            if (state != WorkerProjectedState.Values || value is null || elements.Count > 0
                || !WorkerConfigurationProjector.IsValidValue(entry, value)
                || !string.Equals(WorkerConfigurationProjector.CanonicalValue(entry, value), value, StringComparison.Ordinal))
                throw new WorkerProtocolException(WorkerRejectionCode.Configuration);
        }
        else if (value is not null
                 || (state == WorkerProjectedState.Empty) != (elements.Count == 0))
        {
            throw new WorkerProtocolException(WorkerRejectionCode.Configuration);
        }

        var setting = new WorkerProjectedSetting(entry.Path, entry.Shape, state, value, elements.ToImmutable(), source);
        // The projector's own provenance rules, shared with it (AT-C2).
        if (!WorkerProjectionProvenance.IsProducible(entry, setting))
            throw new WorkerProtocolException(WorkerRejectionCode.Configuration);
        return setting;
    }

    /// <summary>
    /// The projector's provider rules, applied again: a provider descriptor names a provider a worker
    /// can construct, and a provider-specific field is present only for that effective provider.
    /// Whether the job was granted a provider at all is the parent's decision (this subsystem).
    /// </summary>
    private static void CheckSecretProvider(
        IReadOnlyDictionary<string, WorkerSettingContract> catalog, Dictionary<string, WorkerProjectedSetting> settings)
    {
        string? provider = null;
        if (settings.TryGetValue(SecretProviderPath, out var descriptor) && descriptor.State == WorkerProjectedState.Values)
        {
            provider = descriptor.Value;
            if (!WorkerSettingCatalog.WorkerSecretProviders.Contains(provider ?? string.Empty, StringComparer.OrdinalIgnoreCase))
                throw new WorkerProtocolException(WorkerRejectionCode.Configuration);
        }
        foreach (var setting in settings.Values.Where(setting => setting.State != WorkerProjectedState.Absent))
        {
            if (catalog[setting.Path].SecretProvider is { } owner
                && (provider is null || !string.Equals(owner, provider, StringComparison.OrdinalIgnoreCase)))
                throw new WorkerProtocolException(WorkerRejectionCode.Configuration);
        }
    }

    /// <summary>
    /// A host field names an eligible layer (or the assignment restriction); a parent-owned field
    /// names the parent. Anything else could not have come from the projector.
    /// </summary>
    private static void RequireSource(WorkerSettingContract entry, string source, bool allowAssignment)
    {
        bool valid;
        if (entry.Scope != WorkerSettingScope.Host)
            valid = string.Equals(source, WorkerProjectionSources.Parent, StringComparison.Ordinal);
        else if (string.Equals(source, WorkerProjectionSources.Assignment, StringComparison.Ordinal))
            valid = allowAssignment;
        else
            valid = LayerSourceNames.Contains(source)
                && Enum.TryParse<WorkerSettingSources>(source, ignoreCase: false, out var layer)
                && entry.Sources.HasFlag(layer);
        if (!valid)
            throw new WorkerProtocolException(WorkerRejectionCode.Configuration);
    }

    /// <summary>The projector's CF-E3 rule, applied again: an unrepresentable empty authorization refuses.</summary>
    private static void CheckEmptyAuthorization(
        IReadOnlyDictionary<string, WorkerSettingContract> catalog, Dictionary<string, WorkerProjectedSetting> settings)
    {
        foreach (var setting in settings.Values.Where(setting => setting.State == WorkerProjectedState.Empty))
        {
            var entry = catalog[setting.Path];
            if (entry.Role != WorkerSecurityRole.AllowList || entry.EmptySemantics != WorkerEmptySemantics.ConsumerWidens)
                continue;
            var unionPopulated = entry.UnionGroup is { } group && settings.Values.Any(other =>
                other.State == WorkerProjectedState.Values && catalog[other.Path].UnionGroup == group);
            if (!unionPopulated)
                throw new WorkerProtocolException(WorkerRejectionCode.Configuration);
        }
    }
}
