using System;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Governance;
using ETL_SQL.Orchestrator.Execution;
using ETL_SQL.Orchestrator.Scheduling;
using Microsoft.Extensions.Configuration;

namespace ETL_SQL.Orchestrator.Governance.CredentialAdmission;

/// <summary>
/// Whom a hosted run runs as. A submitted revision runs as its submitter and a job as its owner, as everywhere else. A job
/// without an owner is refused, also when an administrator starts it: nobody vouches for its script, so it must not get
/// the rights of whoever starts it. An administrator assigns an owner, which can be a service principal. Only a host that
/// is verifiably one trust domain, where jobs have no owners, can name one identity for them
/// (<see cref="OwnerlessPath"/>). It never is an administrator.
/// </summary>
public static class HostedJobIdentity
{
    /// <summary>The service principal, as <c>service:name</c>, for jobs without an owner.</summary>
    public const string OwnerlessPath = "Execution:OwnerlessJobIdentity";

    private const string ServicePrefix = "service:";

    /// <summary>Why a run is refused. Stable; never carry values.</summary>
    public static class Reasons
    {
        public const string OwnerRequired = "JOB_OWNER_REQUIRED";
        public const string IdentityInvalid = "JOB_SERVICE_IDENTITY_INVALID";
    }

    public static HostedJobIdentityDecision Decide(
        JobDefinition job, ExecutionIdentity? caller, ExecutionIdentity? submitter, IConfiguration? configuration, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(job);
        if (submitter is not null || !string.IsNullOrWhiteSpace(job.CreatedBy))
            return new(SchedulerService.ResolveJobExecutionIdentity(job, caller, submitter), null);

        var named = configuration?[OwnerlessPath];
        if (string.IsNullOrWhiteSpace(named))
            return new(null, Reasons.OwnerRequired);
        var partition = string.IsNullOrWhiteSpace(job.TenantId) ? WorkerSessionRoots.UnscopedTenantPartition : job.TenantId;
        if (!TrustDomain.Evaluate(configuration, partition, now).IsSingleTrusted)
            return new(null, Reasons.OwnerRequired);
        return named.StartsWith(ServicePrefix, StringComparison.Ordinal) && LegacyCatalogAdmission.IsValidAlias(named[ServicePrefix.Length..])
            ? new(SchedulerService.ResolveJobExecutionIdentity(job with { CreatedBy = named }), null)
            : new(null, Reasons.IdentityInvalid);
    }
}

/// <summary>The identity, or why there is none and the run must not start.</summary>
public sealed record HostedJobIdentityDecision(ExecutionIdentity? Identity, string? Reason);
