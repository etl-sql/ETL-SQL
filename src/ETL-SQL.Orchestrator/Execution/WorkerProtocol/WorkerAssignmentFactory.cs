using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using ETL_SQL.Common.WorkerConfiguration;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Core.Governance;
using ETL_SQL.Core.Governance.WorkerProtocol;
using ETL_SQL.Orchestrator.Governance.CredentialAdmission;
using Microsoft.Extensions.Configuration;

namespace ETL_SQL.Orchestrator.Execution.WorkerProtocol;

/// <summary>
/// The tenant scope the parent validated for a dispatch. A route is never unscoped by omission: an
/// unscoped dispatch says so, and a tenant dispatch names its tenant.
/// </summary>
public sealed record WorkerRouteScope
{
    private WorkerRouteScope(string? tenantId) => TenantId = tenantId;

    /// <summary>The validated tenant, or null for an explicitly unscoped dispatch.</summary>
    public string? TenantId { get; }

    public bool IsUnscoped => TenantId is null;

    /// <summary>A dispatch outside any tenant (host jobs and unscoped runs).</summary>
    public static WorkerRouteScope Unscoped { get; } = new((string?)null);

    /// <summary>A dispatch for <paramref name="tenantId"/>; refuses a tenant id that is not valid.</summary>
    public static WorkerRouteScope ForTenant(string tenantId)
    {
        if (string.IsNullOrWhiteSpace(tenantId) || !ETL_SQL.Core.Multitenancy.TenantId.TryParse(tenantId, out var tenant))
            throw new WorkerAssignmentRefusedException(WorkerAssignmentRefusals.TenantInvalid);
        return new WorkerRouteScope(tenant.Value);
    }
}

/// <summary>
/// The validated route the parent dispatches: who the job runs as, in which tenant scope, which job,
/// which script bytes the parent wrote. Built by the parent from its own records, never from anything
/// a worker or its configuration supplies.
/// </summary>
public sealed record WorkerRoute
{
    /// <summary>The tenant scope the parent validated; must agree with <see cref="Identity"/>.</summary>
    public required WorkerRouteScope Scope { get; init; }

    /// <summary>The identity the parent verified for this dispatch, or null for a host job without one.</summary>
    public ExecutionIdentity? Identity { get; init; }
    public string? JobName { get; init; }

    /// <summary>Carried into the assignment as issued; not verified against a store (see <see cref="WorkerAssignment.JobRevision"/>).</summary>
    public long? JobRevision { get; init; }

    /// <summary>
    /// The job's canonical identity from the parent's own job record (durable dispatch C1), or null for an ad-hoc run with no
    /// orchestration state. Never derived from the job's name.
    /// </summary>
    public string? JobId { get; init; }

    /// <summary>
    /// The job's committed state and its revision, read by the parent in one transaction at dispatch, or
    /// null when the run has no orchestration state. The parent records its base revision on the attempt row.
    /// </summary>
    public WorkerJobState? State { get; init; }
    public bool AdHoc { get; init; }
    public WorkerJobKind JobKind { get; init; } = WorkerJobKind.Script;
    public int AttemptNumber { get; init; } = 1;
    public required Guid AttemptId { get; init; }

    /// <summary>The DD occurrence of the attempt, bound into the assignment and the launch marker.</summary>
    public required string OccurrenceId { get; init; }

    /// <summary>
    /// The assignment id the attempt was admitted with, so the delivery gate and the worker see the attempt's own id.
    /// Null issues a fresh id (no admitted attempt).
    /// </summary>
    public Guid? AssignmentId { get; init; }

    /// <summary>The absolute path of the script file the parent wrote, and those exact bytes.</summary>
    public required string ScriptPath { get; init; }
    public required byte[] ScriptBytes { get; init; }

    /// <summary>The per-run identity envelope the parent wrote for <see cref="Identity"/>, and its key.</summary>
    public string? EnvelopePath { get; init; }
    public string? IdentityKey { get; init; }

    /// <summary>The exact envelope bytes the parent wrote at <see cref="EnvelopePath"/>; their digest is bound.</summary>
    public byte[]? EnvelopeBytes { get; init; }

    /// <summary>
    /// The exact workspace policy bytes the parent staged in the run directory, or null when it staged none
    /// (governed absence). Their digest and length are bound; the worker refuses any other policy state.
    /// </summary>
    public byte[]? WorkspacePolicyBytes { get; init; }

    public IReadOnlyDictionary<string, string>? Variables { get; init; }

    /// <summary>The scripts the run may include, as admission bound them.</summary>
    public ArtifactBinding? Includes { get; init; }
    public string SessionId { get; init; } = Guid.NewGuid().ToString("N");
    public bool Resume { get; init; }
}

/// <summary>
/// The parent's own inputs to one assignment: its effective policy, its own configuration (which
/// decides grant enforcement and session placement), the worker configuration layers, and any
/// narrowing. The factory projects the configuration itself, so an assignment can never pair a
/// route with a projection made for another one.
/// </summary>
public sealed record WorkerIssuanceContext
{
    public required EffectiveEnterprisePolicy Policy { get; init; }

    /// <summary>The service's own option that tool use needs a grant.</summary>
    public bool ServiceRequiresToolUseGrants { get; init; }

    /// <summary>The parent's own validated configuration.</summary>
    public IConfiguration? ParentConfiguration { get; init; }

    /// <summary>The worker configuration layers, highest precedence last.</summary>
    public required IReadOnlyList<WorkerConfigurationLayer> Layers { get; init; }

    public IReadOnlyDictionary<string, WorkerSettingRestriction>? Restrictions { get; init; }

    /// <summary>
    /// Further parent-derived values for tenant- or assignment-scoped settings. Never grant
    /// enforcement or the session root: those the factory derives itself.
    /// </summary>
    public IReadOnlyDictionary<string, string?>? ParentValues { get; init; }

    /// <summary>
    /// The run's audit spool capacity. It is bound by
    /// the inputs digest; a capacity outside <see cref="WorkerAuditCapacity"/>'s bounds refuses.
    /// </summary>
    public WorkerAuditCapacity AuditCapacity { get; init; } = WorkerAuditCapacity.Default;
}

/// <summary>Fixed reasons the parent refuses to issue an assignment.</summary>
public static class WorkerAssignmentRefusals
{
    public const string TenantInvalid = "TENANT_INVALID";
    public const string ScopeMismatch = "SCOPE_MISMATCH";
    public const string IdentityRequired = "IDENTITY_REQUIRED";
    public const string PolicyUnsupported = "POLICY_UNSUPPORTED";
    public const string ConfigurationRefused = "CONFIGURATION_REFUSED";
    public const string ParentValueReserved = "PARENT_VALUE_RESERVED";
    public const string SessionRootUnavailable = "SESSION_ROOT_UNAVAILABLE";
    public const string VariableInvalid = "VARIABLE_INVALID";
    /// <summary>The attempt id, number, revision or job name is not one the worker accepts.</summary>
    public const string AttemptInvalid = "ATTEMPT_INVALID";
    public const string AuditCapacityInvalid = "AUDIT_CAPACITY_INVALID";
}

public sealed class WorkerAssignmentRefusedException(string reason)
    : InvalidOperationException($"Worker assignment refused ({reason}).")
{
    public string Reason { get; } = reason;
}

/// <summary>
/// Issues a cold worker assignment (this subsystem). Parent-owned values come only from the validated
/// route and the parent's own configuration and policy: the factory derives grant enforcement and
/// the tenant session root, projects the configuration for this route's kind, and checks that the
/// projection carries exactly those values before it issues anything.
/// </summary>
public static class WorkerAssignmentFactory
{
    public const string RequireUseGrantsPath = "Governance:Tools:RequireUseGrants";
    public const string SessionRootPath = "Session:Root";

    /// <summary>Default lifetime of an assignment from issue to the last moment a worker accepts it.</summary>
    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Whether tool use requires a grant for this assignment: the service's own option or the
    /// parent's own validated configuration. Never lowered by anything below the parent.
    /// </summary>
    public static bool DeriveRequireUseGrants(bool serviceRequiresGrants, IConfiguration? parentConfiguration) =>
        serviceRequiresGrants || parentConfiguration?.GetValue<bool>(RequireUseGrantsPath) == true;

    /// <summary>
    /// Builds the assignment. Refuses (<see cref="WorkerAssignmentRefusedException"/>) when the route's
    /// scope and identity disagree, a tenant route has no identity envelope, an enrolled policy cannot be
    /// projected into a worker view, a caller supplies its own policy layer or a parent-derived value, the
    /// session root cannot be derived, or the projection is refused.
    /// <para>
    /// An enrolled parent's policy is projected once (<see cref="WorkerPolicyProjector"/>; PA P5 c3, the design contract
    /// §3.2–3.3). Its governed values become the configuration's policy layer, which only this method builds, and
    /// the serialized view travels in the assignment with its digest bound, for the worker to install before DI.
    /// </para>
    /// </summary>
    public static WorkerAssignment Create(
        WorkerRoute route,
        WorkerIssuanceContext context,
        DateTimeOffset now,
        TimeSpan? lifetime = null)
    {
        ArgumentNullException.ThrowIfNull(route);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(route.Scope);
        ArgumentNullException.ThrowIfNull(context.Policy);
        ArgumentNullException.ThrowIfNull(context.Layers);

        // The attempt's own identity, as the worker will check it: never trimmed or normalized here.
        if (route.AttemptId == Guid.Empty || route.AssignmentId == Guid.Empty || route.AttemptNumber < 1 || route.JobRevision is < 0
            || !WorkerExecutionBindings.IsValidOccurrenceId(route.OccurrenceId)
            || (route.JobName is not null && !WorkerJobNames.IsValid(route.JobName))
            || (!route.AdHoc && route.JobName is null)
            || (route.JobId is not null && !WorkerJobIds.IsValid(route.JobId))
            || (route.State is not null && route.JobId is null)
            || (route.JobKind == WorkerJobKind.Report && (route.AdHoc || route.JobId is null || route.JobName is null))
            || (route.ScriptBytes.Length == 0 && (route.JobKind != WorkerJobKind.Report || (route.Includes?.Artifacts.Count ?? 0) != 0)))
            throw new WorkerAssignmentRefusedException(WorkerAssignmentRefusals.AttemptInvalid);

        if (context.AuditCapacity is not { IsValid: true })
            throw new WorkerAssignmentRefusedException(WorkerAssignmentRefusals.AuditCapacityInvalid);

        var tenant = CheckScope(route);
        if (tenant is not null && (route.EnvelopePath is null || route.IdentityKey is null))
            throw new WorkerAssignmentRefusedException(WorkerAssignmentRefusals.IdentityRequired);
        // The envelope digest is bound: an envelope path without the bytes written there cannot be issued.
        if ((route.EnvelopePath is null) != (route.EnvelopeBytes is null))
            throw new WorkerAssignmentRefusedException(WorkerAssignmentRefusals.IdentityRequired);
        var (policyView, policyViewBytes) = ProjectPolicy(context.Policy);
        // One source for the governed values: the projected view. A policy layer from the caller could differ from it.
        if (context.Layers.Any(layer => layer.Kind == WorkerSettingSources.Policy))
            throw new WorkerAssignmentRefusedException(WorkerAssignmentRefusals.PolicyUnsupported);
        IReadOnlyList<WorkerConfigurationLayer> layers = policyView is { IsAvailable: true }
            ? [.. context.Layers, WorkerConfigurationLayers.FromValues(WorkerSettingSources.Policy, policyView.ConfigurationValues)]
            : context.Layers;

        var requireUseGrants = DeriveRequireUseGrants(context.ServiceRequiresToolUseGrants, context.ParentConfiguration);
        // The session root follows the scope, exactly as R1 places it: the tenant's own partition, or
        // the legacy root for an unscoped run.
        string sessionRoot;
        {
            try
            {
                sessionRoot = tenant is null
                    ? WorkerSessionRoots.ResolveLegacySessionRoot(context.ParentConfiguration)
                    : WorkerSessionRoots.ResolveTenantSessionRoot(context.ParentConfiguration, tenant)!;
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or IOException
                                           or NotSupportedException or System.Security.SecurityException)
            {
                throw new WorkerAssignmentRefusedException(WorkerAssignmentRefusals.SessionRootUnavailable);
            }
        }

        var kind = tenant is null ? WorkerAssignmentKind.HostJob : WorkerAssignmentKind.TenantJob;
        var parentValues = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (path, value) in context.ParentValues ?? new Dictionary<string, string?>())
        {
            if (IsReserved(path))
                throw new WorkerAssignmentRefusedException(WorkerAssignmentRefusals.ParentValueReserved);
            parentValues[path] = value;
        }
        parentValues[RequireUseGrantsPath] = requireUseGrants ? "true" : "false";
        parentValues[SessionRootPath] = sessionRoot;
        // Which catalog entries without an access list this run may use, decided here for its partition.
        var legacyAdmission = LegacyCatalogAdmissionPolicy.Decide(
            context.ParentConfiguration, tenant ?? WorkerAssignmentTenants.UnscopedPartition, now).Admission.Serialize();
        parentValues[LegacyCatalogAdmission.ConfigurationPath] = legacyAdmission;

        var projection = WorkerConfigurationProjector.Project(layers, new WorkerAssignmentInput
        {
            Kind = kind,
            ParentValues = parentValues,
            // No secret provider: a hosted worker asks its parent for each secret.
            Restrictions = context.Restrictions ?? new Dictionary<string, WorkerSettingRestriction>(),
        });
        if (projection.IsRefused)
            throw new WorkerAssignmentRefusedException(WorkerAssignmentRefusals.ConfigurationRefused);
        var configuration = projection.GetProjectionOrThrow();
        if (string.Equals(configuration.Settings["Security:PathProtectionMode"].Value,
                nameof(ETL_SQL.Services.PathProtectionMode.Unrestricted), StringComparison.OrdinalIgnoreCase))
            throw new WorkerAssignmentRefusedException(WorkerAssignmentRefusals.ConfigurationRefused);
        if (configuration.AssignmentKind != kind
            || !Carries(configuration, RequireUseGrantsPath, requireUseGrants ? "true" : "false")
            || !Carries(configuration, SessionRootPath, sessionRoot)
            || !Carries(configuration, LegacyCatalogAdmission.ConfigurationPath, legacyAdmission))
            throw new WorkerAssignmentRefusedException(WorkerAssignmentRefusals.ConfigurationRefused);

        var variables = new List<WorkerAssignmentVariable>();
        foreach (var (name, value) in route.Variables ?? new Dictionary<string, string>())
        {
            if (!WorkerRunInputs.IsValidVariableName(name))
                throw new WorkerAssignmentRefusedException(WorkerAssignmentRefusals.VariableInvalid);
            variables.Add(new WorkerAssignmentVariable(WorkerRunInputs.NormalizeVariableName(name), value ?? string.Empty));
        }
        if (variables.Select(variable => variable.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != variables.Count)
            throw new WorkerAssignmentRefusedException(WorkerAssignmentRefusals.VariableInvalid);

        var assignment = new WorkerAssignment
        {
            AssignmentId = route.AssignmentId ?? Guid.NewGuid(),
            AttemptId = route.AttemptId,
            JobName = route.JobName,
            JobRevision = route.JobRevision,
            JobId = route.JobId,
            State = route.State,
            AttemptNumber = route.AttemptNumber,
            AdHoc = route.AdHoc,
            JobKind = route.JobKind,
            TenantPartition = tenant ?? WorkerAssignmentTenants.UnscopedPartition,
            TenantId = tenant,
            ExplicitlyUnscoped = route.Scope.IsUnscoped,
            ScriptPath = route.ScriptPath,
            ScriptSha256 = Convert.ToHexString(SHA256.HashData(route.ScriptBytes)).ToLowerInvariant(),
            ScriptLength = route.ScriptBytes.LongLength,
            EnvelopePath = route.EnvelopePath,
            IdentityKey = route.IdentityKey,
            Variables = variables,
            Includes = route.Includes?.Artifacts ?? [],
            Configuration = configuration,
            PolicyStatus = policyViewBytes is null ? WorkerProtocolConstants.PolicyStatusStandalone : WorkerProtocolConstants.PolicyStatusEnrolled,
            PolicyView = policyViewBytes,
            SessionId = route.SessionId,
            Resume = route.Resume,
            Audit = context.AuditCapacity,
            IssuedAt = now,
            NotAfter = now + (lifetime ?? DefaultLifetime),
            Binding = new WorkerExecutionBinding
            {
                ClaimsVersion = WorkerExecutionBindings.ClaimsVersion,
                Mode = WorkerExecutionBindings.ModeDispatch,
                OccurrenceId = route.OccurrenceId,
                InputsSha256 = string.Empty,
            },
        };
        // v3 binding: the inputs digest over what this assignment issues, and the digests of
        // the exact envelope and workspace policy bytes the parent staged.
        return assignment with
        {
            Binding = assignment.Binding with
            {
                InputsSha256 = WorkerExecutionInputs.Digest(assignment),
                EnvelopeSha256 = route.EnvelopeBytes is null ? null : WorkerExecutionBindings.Sha256(route.EnvelopeBytes),
                PolicySha256 = route.WorkspacePolicyBytes is null ? null : WorkerExecutionBindings.Sha256(route.WorkspacePolicyBytes),
                PolicyLength = route.WorkspacePolicyBytes?.LongLength,
                EnterprisePolicySha256 = policyViewBytes is null ? null : WorkerExecutionBindings.Sha256(policyViewBytes),
                EnterprisePolicyLength = policyViewBytes?.LongLength,
            },
        };
    }

    /// <summary>
    /// The worker view of the parent's effective policy and its bytes; both null when the parent is standalone. A
    /// policy that cannot be projected or carried (an existing worker view, an unknown state, an available policy
    /// with no hash or times) refuses.
    /// </summary>
    private static (EffectiveEnterprisePolicy? View, byte[]? Bytes) ProjectPolicy(EffectiveEnterprisePolicy policy)
    {
        if (!policy.IsEnrolled)
            return policy.IsWorkerView ? throw new WorkerAssignmentRefusedException(WorkerAssignmentRefusals.PolicyUnsupported) : (null, null);
        try
        {
            var view = WorkerPolicyProjector.Project(policy);
            return (view, WorkerPolicyView.Serialize(view));
        }
        catch (InvalidOperationException)
        {
            throw new WorkerAssignmentRefusedException(WorkerAssignmentRefusals.PolicyUnsupported);
        }
    }

    /// <summary>The route's tenant, after checking that its declared scope and its identity agree.</summary>
    private static string? CheckScope(WorkerRoute route)
    {
        var raw = route.Identity?.TenantId;
        string? identityTenant = null;
        if (!string.IsNullOrWhiteSpace(raw))
        {
            if (!ETL_SQL.Core.Multitenancy.TenantId.TryParse(raw, out var parsed))
                throw new WorkerAssignmentRefusedException(WorkerAssignmentRefusals.TenantInvalid);
            identityTenant = parsed.Value;
        }
        if (!string.Equals(identityTenant, route.Scope.TenantId, StringComparison.Ordinal))
            throw new WorkerAssignmentRefusedException(WorkerAssignmentRefusals.ScopeMismatch);
        return route.Scope.TenantId;
    }

    /// <summary>Paths the factory derives itself; configuration keys compare without case.</summary>
    private static bool IsReserved(string path)
    {
        var normalized = path.Replace("__", ":", StringComparison.Ordinal).Trim();
        return string.Equals(normalized, RequireUseGrantsPath, StringComparison.OrdinalIgnoreCase)
               || string.Equals(normalized, SessionRootPath, StringComparison.OrdinalIgnoreCase)
               || string.Equals(normalized, LegacyCatalogAdmission.ConfigurationPath, StringComparison.OrdinalIgnoreCase);
    }

    private static bool Carries(WorkerConfigurationProjection configuration, string path, string expected) =>
        configuration.Settings.TryGetValue(path, out var setting)
        && setting.State == WorkerProjectedState.Values
        && string.Equals(setting.Value, expected, StringComparison.Ordinal);
}
