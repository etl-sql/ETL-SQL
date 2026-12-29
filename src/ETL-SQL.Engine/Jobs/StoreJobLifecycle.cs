using System;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Core.Governance;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine.Handlers;

namespace ETL_SQL.Engine.Jobs;

/// <summary>The stores and services behind <see cref="StoreJobLifecycle"/>.</summary>
public sealed record JobLifecycleServices(
    IJobHistoryStore Jobs,
    IJobCatalogStore? Catalog,
    IOrchestratorObjectAuthorizer? Authorizer,
    IOrchestratorAuthorizationStore? Grants,
    IJobManager? Scheduler)
{
    /// <summary>Fills in the version of a bundle path that has none.</summary>
    public Func<string, Task<string>> Pin { get; init; } = Task.FromResult;

    /// <summary>Receives the action, the target and the reason of every change.</summary>
    public Action<string, string, string> Audit { get; init; } = static (_, _, _) => { };
}

/// <summary>
/// Changes jobs in the store for one identity. Names are looked up in that identity's tenant, and permission is checked
/// before anything is written. It is the only place these rules live: scripts on a host with a store and requests from
/// hosted workers both come here.
/// </summary>
public sealed class StoreJobLifecycle(JobLifecycleServices services, ExecutionIdentity? identity) : IJobLifecycle
{
    private string? Actor => string.IsNullOrWhiteSpace(identity?.EffectiveUser) ? null : identity.EffectiveUser;

    public async Task<JobLifecycleOutcome> CreateAsync(JobCreateRequest request, CancellationToken cancellationToken)
    {
        if (request.Name.StartsWith("sub_", StringComparison.OrdinalIgnoreCase))
            throw new JobLifecycleException(JobLifecycleCodes.NameReserved, "CREATE", request.Name);

        var existing = await services.Jobs.GetJobAsync(identity?.TenantId, request.Name);
        if (existing is not null && request.Mode == ObjectCreationMode.Create)
            throw new JobLifecycleException(JobLifecycleCodes.Exists, "CREATE", request.Name);
        if (existing is not null) await DemandAsync(existing, OrchestratorObjectPermission.Manage, "CREATE", cancellationToken);
        else if (services.Authorizer is { } authorizer && !authorizer.CanCreate(identity))
            throw new JobLifecycleException(JobLifecycleCodes.CreateDenied, "CREATE", request.Name);
        if (request.WhatIf) return new(existing is not null, request.TargetPath);

        var isScript = request.TargetKind == JobTargetKind.Script;
        var targetPath = isScript ? await services.Pin(request.TargetPath) : request.TargetPath;
        var (script, scriptHash) = isScript ? RunTarget(targetPath) : (string.Empty, null);
        var replaces = existing is not null && request.Mode == ObjectCreationMode.CreateOrReplace;
        var patched = existing is not null && request.Mode == ObjectCreationMode.CreateOrAlter ? existing : null;
        var job = new JobDefinition(
            request.Name,
            script,
            // Legacy interval columns remain physically present during the normalized-store rollout,
            // but this grammar never drives them. Jobs fire only through JobSchedules links.
            1,
            "HOUR",
            null,
            existing?.LastRun,
            // No schedule link means manual-only: park the job so the interval path never fires it.
            // A linked schedule's next occurrence replaces this when the job is advanced.
            JobDefinition.ManualOnlyNextRun,
            existing?.IsEnabled ?? true,
            request.MaxRetries ?? patched?.MaxRetries ?? 0,
            request.RetryDelaySeconds ?? patched?.RetryDelaySeconds ?? 30,
            ScriptHash: scriptHash,
            HashPolicy: isScript ? request.HashPolicy : "Off",
            Version: existing?.Version ?? 1,
            JobType: request.TargetKind,
            TargetPath: targetPath,
            DisplayName: request.DisplayName ?? (patched is null ? request.Name : patched.DisplayName),
            Description: request.Description ?? patched?.Description,
            Options: CatalogStatementSupport.SerializeOptions(request.Options) ?? patched?.Options,
            CreatedBy: existing?.CreatedBy ?? Actor,
            ModifiedBy: Actor,
            TenantId: existing?.TenantId ?? identity?.TenantId,
            // Round-trip the existing identity so an update keeps the same object; a create leaves it
            // null and the store assigns one.
            Id: existing?.Id ?? JobId.None);

        if (replaces && services.Catalog is null)
            throw new JobLifecycleException(JobLifecycleCodes.LinksUnavailable, "CREATE", request.Name);

        await MutationGuard.SaveJobAsync(services.Jobs, job);
        if (replaces && existing!.Id.IsAssigned) await ResetLinksAsync(services.Catalog!, existing.Id);

        Audit(existing is null ? "CREATE_JOB" : replaces ? "REPLACE_JOB" : "ALTER_JOB", request.Name,
            $"{(existing is null ? "created" : "updated")} as {request.TargetKind.ToString().ToUpperInvariant()} '{targetPath}'.");
        return new(existing is not null, targetPath);
    }

    public async Task<JobLifecycleOutcome> AlterAsync(JobAlterRequest request, CancellationToken cancellationToken)
    {
        // Require the job to already exist — ALTER is not CREATE.
        var existing = await RequireAsync(request.Name, OrchestratorObjectPermission.Manage, "ALTER", cancellationToken);
        if (request.WhatIf) return new(true, request.TargetPath ?? existing.TargetPath);

        var isScript = existing.JobType == JobTargetKind.Script;
        var targetPath = request.TargetPath ?? existing.TargetPath;
        var (script, scriptHash) = (existing.Script, existing.ScriptHash);
        if (request.TargetPath is not null && isScript)
        {
            targetPath = await services.Pin(request.TargetPath);
            (script, scriptHash) = RunTarget(targetPath);
        }

        await MutationGuard.SaveJobAsync(services.Jobs, existing with
        {
            Script = script,
            TargetPath = targetPath,
            MaxRetries = request.MaxRetries ?? existing.MaxRetries,
            RetryDelaySeconds = request.RetryDelaySeconds ?? existing.RetryDelaySeconds,
            DisplayName = request.DisplayName ?? existing.DisplayName,
            Description = request.Description ?? existing.Description,
            Options = CatalogStatementSupport.SerializeOptions(request.Options) ?? existing.Options,
            ScriptHash = scriptHash,
            HashPolicy = isScript ? request.HashPolicy : existing.HashPolicy,
            ModifiedBy = Actor
        });
        Audit("ALTER_JOB", request.Name, "altered.");
        return new(true, targetPath);
    }

    public async Task<JobLifecycleOutcome> DropAsync(JobNameRequest request, CancellationToken cancellationToken)
    {
        var existing = await RequireAsync(request.Name, OrchestratorObjectPermission.Manage, "DROP", cancellationToken);
        if (request.WhatIf) return new(true, existing.TargetPath);

        // DeleteJobAsync deletes both the job and its history entries.
        await MutationGuard.DeleteJobAsync(services.Jobs, existing.Id);
        // Retire grants by the id captured before the delete: a later job of the same name must
        // start with none of them.
        if (services.Grants is { } grants && existing.Id.IsAssigned)
            await grants.DeleteObjectGrantsAsync(existing.Id.Value, cancellationToken);
        Audit("DROP_JOB", request.Name, "dropped.");
        return new(true, existing.TargetPath);
    }

    public async Task<JobLifecycleOutcome> SetEnabledAsync(JobEnableRequest request, CancellationToken cancellationToken)
    {
        var verb = request.Enabled ? "ENABLE" : "DISABLE";
        var existing = await RequireAsync(request.Name, OrchestratorObjectPermission.Manage, verb, cancellationToken);
        await MutationGuard.SaveJobAsync(services.Jobs, existing with { IsEnabled = request.Enabled, ModifiedBy = Actor });
        Audit($"{verb}_JOB", request.Name, request.Enabled ? "enabled." : "disabled.");
        return new(true, existing.TargetPath);
    }

    public async Task<JobLifecycleOutcome> TriggerAsync(JobNameRequest request, CancellationToken cancellationToken)
    {
        var existing = await RequireAsync(request.Name, OrchestratorObjectPermission.Execute, "TRIGGER", cancellationToken);
        if (services.Scheduler is not { } scheduler)
            throw new JobLifecycleException(JobLifecycleCodes.SchedulerUnavailable, "TRIGGER", request.Name);
        if (request.WhatIf) return new(true, existing.TargetPath);
        if (!await scheduler.TriggerJobAsync(existing.Id))
            throw new JobLifecycleException(JobLifecycleCodes.TriggerRejected, "TRIGGER", request.Name);
        Audit("TRIGGER_JOB", request.Name, "queued for immediate execution.");
        return new(true, existing.TargetPath);
    }

    private async Task<JobDefinition> RequireAsync(
        string name, OrchestratorObjectPermission permission, string verb, CancellationToken cancellationToken)
    {
        var existing = await services.Jobs.GetJobAsync(identity?.TenantId, name)
            ?? throw new JobLifecycleException(JobLifecycleCodes.NotFound, verb, name);
        await DemandAsync(existing, permission, verb, cancellationToken);
        return existing;
    }

    // By the id of the definition already loaded, never by name again: a name means one job only within a tenant.
    private async Task DemandAsync(
        JobDefinition job, OrchestratorObjectPermission permission, string verb, CancellationToken cancellationToken)
    {
        if (services.Authorizer is not { } authorizer) return;
        if (job.Id.IsAssigned && await authorizer.CanAsync(identity, OrchestratorObjectKind.Job, job.Id.ToString(),
                job.TenantId, permission, job.CreatedBy, cancellationToken))
            return;
        throw new JobLifecycleException(
            permission == OrchestratorObjectPermission.Execute ? JobLifecycleCodes.ExecuteDenied : JobLifecycleCodes.ManageDenied,
            verb, job.Name);
    }

    private void Audit(string action, string name, string what) => services.Audit(action, $"JOB:{name}", $"Job '{name}' {what}");

    private static (string Script, string Hash) RunTarget(string path)
    {
        var script = new RunScriptStatement(new LiteralExpression(path, TokenType.STRING_LITERAL), []).ToSql();
        return (script, "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(script))).ToLowerInvariant());
    }

    private static async Task ResetLinksAsync(IJobCatalogStore catalog, JobId jobId)
    {
        foreach (var link in await catalog.GetJobSchedulesAsync(jobId))
            await catalog.RemoveJobScheduleAsync(jobId, link.ScheduleId);
        foreach (var link in await catalog.GetJobNotificationsAsync(jobId))
            await catalog.RemoveJobNotificationAsync(jobId, link.NotificationId, link.Trigger);
    }
}
