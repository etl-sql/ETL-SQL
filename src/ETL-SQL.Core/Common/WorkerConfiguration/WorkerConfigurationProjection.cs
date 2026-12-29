using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

namespace ETL_SQL.Common.WorkerConfiguration;

/// <summary>
/// The configuration state delivered for one setting. Omitted, explicitly empty and populated stay
/// distinct all the way to the worker; a wildcard is an ordinary populated value; a malformed
/// security value never produces a state because it refuses the assignment.
/// </summary>
public enum WorkerProjectedState
{
    Absent,
    Empty,
    Values,
}

/// <summary>One list element: its original index and the layer (or assignment) it came from.</summary>
public sealed record WorkerListElement(int Index, string Value, string Source);

/// <summary>One projected setting. Immutable; built only by the projector.</summary>
public sealed class WorkerProjectedSetting
{
    internal WorkerProjectedSetting(string path, WorkerSettingShape shape, WorkerProjectedState state, string? value,
        ImmutableArray<WorkerListElement> elements, string source)
    {
        Path = path;
        Shape = shape;
        State = state;
        Value = value;
        Elements = elements.IsDefault ? [] : elements;
        Source = source;
    }

    internal static WorkerProjectedSetting Absent(WorkerSettingContract entry) =>
        new(entry.Path, entry.Shape, WorkerProjectedState.Absent, null, [], WorkerProjectionSources.Absent);

    public string Path { get; }
    public WorkerSettingShape Shape { get; }
    public WorkerProjectedState State { get; }
    public string? Value { get; }
    /// <summary>List elements in index order, with original indices and per-element provenance.</summary>
    public IReadOnlyList<WorkerListElement> Elements { get; }
    /// <summary>The winning layer for a scalar; the highest contributing layer for a list.</summary>
    public string Source { get; }
}

/// <summary>Fixed provenance labels besides the layer kinds.</summary>
public static class WorkerProjectionSources
{
    public const string Absent = "absent";
    public const string Parent = "parent";
    public const string Assignment = "assignment";
}

/// <summary>
/// A projection diagnostic: a fixed code, a trusted path and a trusted source label. It never carries
/// a value or caller-supplied text: an unrecognized key is reported as <see cref="UnrecognizedPath"/>.
/// </summary>
public sealed record WorkerProjectionDiagnostic(string Code, string Path, string? Source)
{
    public const string UnrecognizedPath = "(unrecognized)";

    public override string ToString() => Source is null ? $"{Code}: {Path}" : $"{Code}: {Path} (source {Source})";
}

/// <summary>Fixed diagnostic codes.</summary>
public static class WorkerProjectionCodes
{
    public const string IneligibleSource = "INELIGIBLE_SOURCE";
    public const string MalformedValue = "MALFORMED_VALUE";
    public const string MalformedShape = "MALFORMED_SHAPE";
    public const string AlternateSeparator = "ALTERNATE_SEPARATOR_KEY";
    public const string ParentOwned = "PARENT_OWNED_IN_LAYER";
    public const string EmptyAuthorizationUnrepresentable = "EMPTY_AUTHORIZATION_UNREPRESENTABLE";
    public const string RestrictionInvalid = "RESTRICTION_INVALID";
    public const string RestrictionUnsupported = "RESTRICTION_UNSUPPORTED";
    public const string UnknownField = "UNKNOWN_FIELD";
    public const string DuplicateField = "DUPLICATE_FIELD";
    public const string ParentValueRequired = "PARENT_VALUE_REQUIRED";
    public const string ParentValueNotParentOwned = "PARENT_VALUE_NOT_PARENT_OWNED";
    public const string SecretProviderNotGranted = "SECRET_PROVIDER_NOT_GRANTED";
    public const string SecretProviderGrantMismatch = "SECRET_PROVIDER_GRANT_MISMATCH";
    public const string SecretProviderUnsupported = "SECRET_PROVIDER_UNSUPPORTED";
    public const string SecretProviderFieldWithheld = "SECRET_PROVIDER_FIELD_WITHHELD";
    public const string CollidingKeys = "COLLIDING_KEYS";
    public const string ListIndexExhausted = "LIST_INDEX_EXHAUSTED";
}

/// <summary>
/// An explicit secret-provider entitlement for one assignment, produced by credential authority
/// (CA). Without one, a worker receives no secret-provider descriptor whatever the operator
/// configured. Nothing produces a grant yet, so every worker currently gets no provider.
/// </summary>
public sealed record WorkerSecretProviderGrant(string Provider);

/// <summary>
/// A narrowing restriction the parent applies for one assignment. Lists use <see cref="Values"/>;
/// ceilings and flags use <see cref="Scalar"/>. A restriction can never widen a setting.
/// </summary>
public sealed record WorkerSettingRestriction(IReadOnlyList<string>? Values = null, string? Scalar = null);

/// <summary>Everything the parent supplies for one hosted assignment.</summary>
public sealed class WorkerAssignmentInput
{
    public required WorkerAssignmentKind Kind { get; init; }

    /// <summary>Values for tenant- and assignment-scoped settings, derived by the parent (dispatch).</summary>
    public IReadOnlyDictionary<string, string?> ParentValues { get; init; } = FrozenDictionary<string, string?>.Empty;

    /// <summary>Narrowing restrictions keyed by setting path.</summary>
    public IReadOnlyDictionary<string, WorkerSettingRestriction> Restrictions { get; init; } =
        FrozenDictionary<string, WorkerSettingRestriction>.Empty;

    public WorkerSecretProviderGrant? SecretProviderGrant { get; init; }
}

/// <summary>
/// The validated, immutable configuration for one worker assignment. Only the projector constructs
/// one; <see cref="Digest"/> is the SHA-256 of an unambiguous canonical JSON encoding of exactly
/// what <see cref="WorkerContractConfiguration.Build"/> delivers.
/// </summary>
public sealed class WorkerConfigurationProjection
{
    internal WorkerConfigurationProjection(int contractVersion, WorkerAssignmentKind assignmentKind,
        FrozenDictionary<string, WorkerProjectedSetting> settings, ImmutableArray<WorkerProjectionDiagnostic> diagnostics,
        string digest)
    {
        ContractVersion = contractVersion;
        AssignmentKind = assignmentKind;
        Settings = settings;
        Diagnostics = diagnostics;
        Digest = digest;
    }

    public int ContractVersion { get; }
    public WorkerAssignmentKind AssignmentKind { get; }
    public IReadOnlyDictionary<string, WorkerProjectedSetting> Settings { get; }
    public IReadOnlyList<WorkerProjectionDiagnostic> Diagnostics { get; }
    public string Digest { get; }
}

/// <summary>Either a projection or the reasons the assignment is refused.</summary>
public sealed class WorkerProjectionResult
{
    internal WorkerProjectionResult(WorkerConfigurationProjection? projection, ImmutableArray<WorkerProjectionDiagnostic> refusals)
    {
        Projection = projection;
        Refusals = refusals;
    }

    public WorkerConfigurationProjection? Projection { get; }
    public IReadOnlyList<WorkerProjectionDiagnostic> Refusals { get; }
    public bool IsRefused => Projection is null;

    /// <summary>The projection, or an exception naming each refused path and source (no values).</summary>
    public WorkerConfigurationProjection GetProjectionOrThrow() =>
        Projection ?? throw new WorkerProjectionRefusedException(Refusals);
}

public sealed class WorkerProjectionRefusedException(IReadOnlyList<WorkerProjectionDiagnostic> refusals)
    : InvalidOperationException("Worker configuration refused: " + string.Join("; ", refusals))
{
    public IReadOnlyList<WorkerProjectionDiagnostic> Refusals { get; } = refusals;
}
