using ETL_SQL.Core.Data;
using ETL_SQL.Core.Governance;
using ETL_SQL.Core.Multitenancy;

namespace ETL_SQL.Orchestrator.Execution;

/// <remarks>
/// <c>runId</c> is the attempt's run identity, minted once by the scheduler. The scheduler meters the
/// attempt under the same id, so a sandbox run and its metering event always correlate, including
/// when no history row could be written.
/// </remarks>
public interface ISandboxScheduledJobExecutor
{
    bool SupportsSubmitterIdentity => false;

    Task<ScriptExecutionResult> ExecuteAsync(
        JobDefinition job, string runId, int attempt, string sessionId, bool resumeFromCheckpoint,
        long queueWaitMs, IReadOnlyDictionary<string, string>? variableOverrides,
        CancellationToken cancellationToken, ExecutionIdentity? executionIdentity) =>
        executionIdentity is null
            ? ExecuteAsync(job, runId, attempt, sessionId, resumeFromCheckpoint, queueWaitMs, variableOverrides, cancellationToken)
            : throw new InvalidOperationException("This sandbox executor cannot carry a submitter identity.");

    Task<ScriptExecutionResult> ExecuteAsync(
        JobDefinition job,
        string runId,
        int attempt,
        string sessionId,
        bool resumeFromCheckpoint,
        long queueWaitMs,
        IReadOnlyDictionary<string, string>? variableOverrides,
        CancellationToken cancellationToken);
}

public interface ISandboxTenantContextResolver
{
    TenantContext Resolve(JobDefinition job);
}

public sealed class SandboxTenantContextResolver(string? hostFixedTenantId) : ISandboxTenantContextResolver
{
    private readonly string? _hostFixedTenantId = string.IsNullOrWhiteSpace(hostFixedTenantId)
        ? null
        : TenantId.FromTrustedSource(hostFixedTenantId).Value;

    public TenantContext Resolve(JobDefinition job)
    {
        ArgumentNullException.ThrowIfNull(job);
        if (string.IsNullOrWhiteSpace(job.TenantId))
            throw new InvalidOperationException("An unbound job cannot enter tenant sandbox execution.");

        var context = _hostFixedTenantId is null
            ? TenantContext.FromVerifiedCredential(job.TenantId)
            : TenantContext.FromHostConfiguration(_hostFixedTenantId);
        context.RequireTenant(job.TenantId);
        return context;
    }
}

public sealed class SandboxScheduledJobExecutorOptions
{
    public required string PolicyVersion { get; init; }
    public required string BindingVersion { get; init; }
}

/// <summary>
/// Scheduler-to-sandbox seam. It converts an immutable tenant-bound job into a content-addressed,
/// server-policy-resolved workload and never exposes runtime, pool, mount, or provider arguments to
/// job metadata.
/// </summary>
public sealed class SandboxScheduledJobExecutor(
    SandboxScheduledJobExecutorOptions options,
    ISandboxTenantContextResolver tenants,
    ISandboxWorkloadPolicyResolver policies,
    IImmutableSandboxArtifactStore artifacts,
    SandboxExecutionCoordinator coordinator,
    ISandboxExecutionProvider provider) : ISandboxScheduledJobExecutor
{
    public bool SupportsSubmitterIdentity => true;

    public Task<ScriptExecutionResult> ExecuteAsync(
        JobDefinition job,
        string runId,
        int attempt,
        string sessionId,
        bool resumeFromCheckpoint,
        long queueWaitMs,
        IReadOnlyDictionary<string, string>? variableOverrides,
        CancellationToken cancellationToken) => ExecuteAsync(
            job, runId, attempt, sessionId, resumeFromCheckpoint, queueWaitMs, variableOverrides, cancellationToken, null);

    public async Task<ScriptExecutionResult> ExecuteAsync(
        JobDefinition job, string runId, int attempt, string sessionId, bool resumeFromCheckpoint,
        long queueWaitMs, IReadOnlyDictionary<string, string>? variableOverrides,
        CancellationToken cancellationToken, ExecutionIdentity? executionIdentity)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        if (attempt <= 0) throw new ArgumentOutOfRangeException(nameof(attempt));
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var tenant = tenants.Resolve(job);
        var policy = policies.Resolve(job, tenant);
        var artifact = await artifacts.PutScriptAsync(job.Script, cancellationToken);
        var request = BuildRequest(tenant, policy, artifact, runId, attempt, sessionId, resumeFromCheckpoint,
            variableOverrides, executionIdentity);
        var outcome = await coordinator.ExecuteAsync(provider, request, cancellationToken);
        return ToResult(outcome, sessionId);
    }

    /// <summary>
    /// durable dispatch executor restructuring, before AUTH: resolves the tenant and the server policy and takes
    /// the sandbox admission, the capacity wait that precedes T3-R1. Nothing is staged or started.
    /// </summary>
    internal async Task<PreparedSandboxRun> PrepareAsync(JobDefinition job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var tenant = tenants.Resolve(job);
        var policy = policies.Resolve(job, tenant);
        var admission = await coordinator.AcquireAdmissionAsync(tenant, policy.AdmissionPolicy, cancellationToken);
        return new PreparedSandboxRun(tenant, policy, admission);
    }

    /// <summary>
    /// durable dispatch executor restructuring, inside the authorized delegate only: publishes the admitted text as
    /// the run's artifact and runs it in one sandbox under the admission taken before AUTH. No resume. The returned
    /// outcome is null when the run threw.
    /// </summary>
    internal async Task<(ScriptExecutionResult Result, SandboxExecutionOutcome Outcome)> RunPreparedAsync(
        PreparedSandboxRun prepared, string scriptText, string runId, string sessionId,
        IReadOnlyDictionary<string, string>? variableOverrides, ExecutionIdentity? executionIdentity,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        var admission = prepared.HandOver();
        ImmutableSandboxArtifact artifact;
        try
        {
            artifact = await artifacts.PutScriptAsync(scriptText, cancellationToken);
        }
        catch
        {
            // Nothing ran under the admission.
            await admission.ReleaseAsync();
            throw;
        }

        var request = BuildRequest(prepared.Tenant, prepared.Policy, artifact, runId, attempt: 1, sessionId,
            resumeFromCheckpoint: false, variableOverrides, executionIdentity);
        var outcome = await coordinator.ExecuteAdmittedAsync(provider, request, admission, cancellationToken);
        return (ToResult(outcome, sessionId), outcome);
    }

    private SandboxWorkloadRequest BuildRequest(
        TenantContext tenant, ResolvedSandboxWorkloadPolicy policy, ImmutableSandboxArtifact artifact, string runId,
        int attempt, string sessionId, bool resumeFromCheckpoint, IReadOnlyDictionary<string, string>? variableOverrides,
        ExecutionIdentity? executionIdentity) =>
        new()
        {
            Assignment = new SandboxAssignmentIdentity(tenant, runId, $"attempt-{attempt}"),
            ExecutionIdentity = executionIdentity is null ? null : executionIdentity with
            {
                Groups = executionIdentity.Groups.ToArray(),
                Roles = executionIdentity.Roles.ToArray(),
                Scopes = executionIdentity.Scopes.ToArray()
            },
            ArtifactId = artifact.ArtifactId,
            ArtifactHash = artifact.Hash,
            PolicyVersion = options.PolicyVersion,
            BindingVersion = options.BindingVersion,
            RequiredIsolationTier = policy.RequiredIsolationTier,
            Limits = policy.Limits,
            AdmissionPolicy = policy.AdmissionPolicy,
            SessionId = sessionId,
            ResumeFromCheckpoint = resumeFromCheckpoint,
            CheckpointHandle = resumeFromCheckpoint ? sessionId : null,
            VariableOverrides = variableOverrides ?? new Dictionary<string, string>(StringComparer.Ordinal)
        };

    private static ScriptExecutionResult ToResult(SandboxExecutionOutcome outcome, string sessionId)
    {
        if (outcome.Result is not null)
        {
            return outcome.Result with
            {
                Success = outcome.Status == SandboxTerminalStatus.Succeeded && outcome.Result.Success,
                WasCancelled = outcome.Status == SandboxTerminalStatus.Cancelled || outcome.Result.WasCancelled,
                IsAmbiguous = outcome.Status == SandboxTerminalStatus.Ambiguous || outcome.Result.IsAmbiguous,
                RetryAllowed = outcome.Status == SandboxTerminalStatus.Ambiguous ? false : outcome.Result.RetryAllowed
            };
        }

        return new ScriptExecutionResult(
            outcome.Status == SandboxTerminalStatus.Succeeded,
            0,
            outcome.SanitizedDiagnostic,
            SessionId: sessionId,
            RetryAllowed: outcome.Status != SandboxTerminalStatus.Ambiguous,
            WasCancelled: outcome.Status == SandboxTerminalStatus.Cancelled,
            IsAmbiguous: outcome.Status == SandboxTerminalStatus.Ambiguous,
            CountersAvailable: false);
    }
}
