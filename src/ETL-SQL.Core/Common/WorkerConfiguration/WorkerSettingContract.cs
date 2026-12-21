using System;
using System.Collections.Immutable;

namespace ETL_SQL.Common.WorkerConfiguration;

/// <summary>The configuration layers a worker setting may come from, lowest precedence first.</summary>
[Flags]
public enum WorkerSettingSources
{
    None = 0,
    Defaults = 1,
    Registry = 2,
    Operator = 4,
    InstalledSecrets = 8,
    Environment = 16,
    Override = 32,
    Policy = 64,

    /// <summary>The layers an operator controls on the worker installation.</summary>
    OperatorLayers = Defaults | Registry | Operator | Environment,
    /// <summary>Operator layers plus signed enterprise policy.</summary>
    OperatorAndPolicy = OperatorLayers | Policy,
    /// <summary>
    /// Non-security tuning: operator layers, per-run overrides and policy. The installed-secrets
    /// file is not a tuning source; a tuning value there is ignored with a diagnostic.
    /// </summary>
    Tuning = OperatorLayers | Override | Policy,
}

public enum WorkerSettingShape
{
    Scalar,
    /// <summary>Indexed children (<c>Path:0</c>, <c>Path:65535</c>); indices are preserved.</summary>
    List,
}

public enum WorkerValueType
{
    Bool,
    Int,
    Long,
    Number,
    Text,
    Enum,
    /// <summary>A file system path; relative paths allowed.</summary>
    PathText,
    /// <summary>A rooted file system path.</summary>
    AbsolutePath,
    /// <summary><c>*</c>, <c>*.example.com</c>, a host name or an IP literal.</summary>
    HostPattern,
    /// <summary>A host name or IP literal; wildcards are malformed.</summary>
    ExactHost,
    Cidr,
    Port,
    Extension,
    /// <summary>An environment variable name or <c>*</c>.</summary>
    EnvVarName,
    /// <summary>Letters, digits and underscores, starting with a letter or underscore (no wildcard).</summary>
    Identifier,
    AbsoluteUri,
    ImageReference,
}

public enum WorkerSettingScope
{
    /// <summary>Read from the worker installation's layers.</summary>
    Host,
    /// <summary>The parent substitutes a tenant-derived value; layers cannot supply it.</summary>
    Tenant,
    /// <summary>The parent supplies the value for this assignment; layers cannot supply it.</summary>
    Assignment,
}

public enum WorkerSensitivity
{
    Public,
    /// <summary>Not secret, but describes internal topology (provider descriptors, roots).</summary>
    Internal,
    /// <summary>Stored as <c>ENC:</c> and passed through without decryption; digests carry the path only.</summary>
    Sealed,
}

/// <summary>How a security setting combines with an assignment restriction (always narrowing).</summary>
public enum WorkerSecurityRole
{
    /// <summary>Not security-relevant: malformed values fall back to the consumer default.</summary>
    None,
    /// <summary>Security-relevant setting the assignment cannot restrict (paths, modes, endpoints).</summary>
    Fixed,
    /// <summary>Grants authority; an assignment restriction intersects.</summary>
    AllowList,
    /// <summary>Removes authority; an assignment restriction is added (union).</summary>
    DenyList,
    /// <summary>A numeric limit; an assignment restriction takes the smaller effective limit.</summary>
    Ceiling,
    /// <summary>A flag whose <c>true</c> adds a restriction; an assignment restriction is ORed.</summary>
    RequireFlag,
    /// <summary>A flag whose <c>true</c> grants authority; an assignment restriction is ANDed.</summary>
    PermitFlag,
}

/// <summary>What the consumer of an allow-list does with an empty list.</summary>
public enum WorkerEmptySemantics
{
    NotApplicable,
    /// <summary>The consumer reads an empty list as "nothing is authorized".</summary>
    DenyAll,
    /// <summary>
    /// The consumer cannot represent an empty authorization and falls back to a wider default.
    /// An effective empty set for such a list refuses the assignment instead.
    /// </summary>
    ConsumerWidens,
}

/// <summary>The hosted assignment a projection is built for.</summary>
public enum WorkerAssignmentKind
{
    /// <summary>A job with no tenant: the host's own administrative work.</summary>
    HostJob = 1,
    /// <summary>A job run on behalf of a tenant: tenant storage authority is mandatory.</summary>
    TenantJob = 2,
}

/// <summary>Assignment kinds, as flags, for <see cref="WorkerSettingContract.RequiredFor"/>.</summary>
[Flags]
public enum WorkerAssignmentKinds
{
    None = 0,
    HostJob = 1 << (int)WorkerAssignmentKind.HostJob,
    TenantJob = 1 << (int)WorkerAssignmentKind.TenantJob,
    All = HostJob | TenantJob,
}

/// <summary>
/// One reviewed configuration path a job worker may receive. Anything not described by an entry
/// never reaches a worker (default deny).
/// </summary>
public sealed record WorkerSettingContract
{
    public required string Path { get; init; }
    public required WorkerSettingShape Shape { get; init; }
    public required WorkerValueType ValueType { get; init; }
    /// <summary>Owning type or feature, for review.</summary>
    public required string Consumer { get; init; }
    public required WorkerSettingSources Sources { get; init; }
    public WorkerSettingScope Scope { get; init; } = WorkerSettingScope.Host;
    public WorkerSensitivity Sensitivity { get; init; } = WorkerSensitivity.Public;
    public WorkerSecurityRole Role { get; init; } = WorkerSecurityRole.None;
    public WorkerEmptySemantics EmptySemantics { get; init; } = WorkerEmptySemantics.NotApplicable;

    /// <summary>
    /// For allow-lists: whether the consumer reads an absent list as "everything" (for example
    /// <c>Security:AllowedHosts</c>, whose default is <c>*</c>). Used to intersect with a restriction.
    /// </summary>
    public bool AbsentAuthorizesAll { get; init; }

    /// <summary>For lists the consumer also reads as one comma- or semicolon-separated scalar.</summary>
    public bool AcceptsDelimitedScalar { get; init; }

    /// <summary>
    /// Lists one consumer reads as a single union (for example the two Docker image approvals).
    /// The empty-set rule applies to the union, and no assignment restriction is accepted for a
    /// member, because restricting one member cannot narrow the union.
    /// </summary>
    public string? UnionGroup { get; init; }

    /// <summary>The consumer's value when the setting is absent, invariant text.</summary>
    public string? DefaultValue { get; init; }

    /// <summary>For ceilings: the value every consumer reads as "no limit" (for example 0).</summary>
    public decimal? UnlimitedValue { get; init; }

    /// <summary>
    /// Smallest value with one meaning for every consumer. Values below it are malformed: consumers
    /// clamp them, substitute their default or disagree about them.
    /// </summary>
    public decimal? Minimum { get; init; }
    /// <summary>When true, <see cref="Minimum"/> itself is excluded.</summary>
    public bool MinimumExclusive { get; init; }
    public decimal? Maximum { get; init; }
    public int MaxLength { get; init; } = 4096;
    public ImmutableArray<string> AllowedValues { get; init; } = [];

    /// <summary>Assignment kinds for which the parent must supply this setting.</summary>
    public WorkerAssignmentKinds RequiredFor { get; init; }

    /// <summary>
    /// A secret-provider descriptor field: projected only for an assignment holding a provider grant.
    /// An operator-configured descriptor alone does not entitle a job to a provider.
    /// </summary>
    public bool RequiresSecretProviderGrant { get; init; }

    /// <summary>
    /// For a provider-specific descriptor field: the one secret provider that reads it. The field is
    /// delivered only when that provider is the effective, granted provider; for any other it is
    /// withheld. Null for the provider selector itself and for fields every provider shares.
    /// </summary>
    public string? SecretProvider { get; init; }

    /// <summary>
    /// Security-relevant: a malformed, ineligible-source, colliding or unrepresentable value refuses
    /// the assignment rather than falling back.
    /// </summary>
    public bool IsSecurity => Role != WorkerSecurityRole.None;
}

/// <summary>
/// Configuration paths a job worker deliberately never receives, with the reason. A path at or
/// below an entry is classified; the inventory test fails on any literal key that is neither here
/// nor in the contract. A catalog entry below an excluded root is still projected.
/// </summary>
public sealed record WorkerExcludedPath(string Path, string Reason);
