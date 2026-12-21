using System;
using ETL_SQL.Core.Governance;
using ETL_SQL.Orchestrator.Execution;
using Microsoft.Extensions.Configuration;

namespace ETL_SQL.Orchestrator.Governance.CredentialAdmission;

/// <summary>
/// Whether a job may run inside the service process. A run there shares the service's memory,
/// configuration and credentials, so it is allowed only for trusted local use: on a host the operator
/// declared one trusted domain, verified for the run's own tenant partition at the moment it starts.
/// Every in-process executor checks this for every run, so no registration or fallback path bypasses
/// it, and a declaration that expires stops the next run without a restart.
/// </summary>
public static class InProcessExecutionEligibility
{
    /// <summary>The run's tenant is not a valid partition. Stable; never carries values.</summary>
    public const string TenantInvalid = "IN_PROCESS_TENANT_INVALID";

    public static InProcessExecutionDecision Evaluate(IConfiguration? configuration, ExecutionIdentity? identity, DateTimeOffset now)
    {
        if (!ProcessJobExecutor.TryResolveTenantPartition(identity, out var partition))
            return new InProcessExecutionDecision(false, TenantInvalid);

        var verdict = TrustDomain.Evaluate(configuration, partition, now);
        return new InProcessExecutionDecision(verdict.IsSingleTrusted, verdict.Reason);
    }

    /// <summary>The refusal a run outside an eligible declaration fails with.</summary>
    public static string RefusalMessage(string reason) =>
        $"This host runs jobs inside the service process, which is allowed only on a host declared as one trusted domain ({reason}). " +
        $"Set Jobs:UseProcessSpawning=true to run jobs in worker processes, or declare {TrustDomain.ModePath}=SingleTrusted " +
        "with a custodian, scope and expiry.";
}

/// <summary>Whether one run may execute in-process, and why not.</summary>
public sealed record InProcessExecutionDecision(bool IsEligible, string? Reason);
