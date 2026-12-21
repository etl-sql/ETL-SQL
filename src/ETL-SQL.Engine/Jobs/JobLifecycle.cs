using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core;
using ETL_SQL.Core.Data;

namespace ETL_SQL.Engine.Jobs;

/// <summary>What CREATE JOB asks for. It names no tenant and no user: those belong to whoever runs the request.</summary>
public sealed record JobCreateRequest(
    string Name, ObjectCreationMode Mode, JobTargetKind TargetKind, string TargetPath,
    int? MaxRetries, int? RetryDelaySeconds, string? DisplayName, string? Description,
    Dictionary<string, string>? Options, string HashPolicy, bool WhatIf);

/// <summary>What ALTER JOB asks for; null leaves a setting as it is.</summary>
public sealed record JobAlterRequest(
    string Name, string? TargetPath, int? MaxRetries, int? RetryDelaySeconds, string? DisplayName, string? Description,
    Dictionary<string, string>? Options, string HashPolicy, bool WhatIf);

public sealed record JobEnableRequest(string Name, bool Enabled);

/// <summary>DROP JOB and TRIGGER JOB.</summary>
public sealed record JobNameRequest(string Name, bool WhatIf);

/// <param name="Existed">Whether the job was there before the request.</param>
/// <param name="TargetPath">The target as it was saved, with a bundle's version filled in.</param>
public sealed record JobLifecycleOutcome(bool Existed, string? TargetPath);

/// <summary>
/// The changes a script can make to scheduled jobs. A host with the job store carries them out itself; a hosted worker,
/// which has no store, asks its parent.
/// </summary>
public interface IJobLifecycle
{
    Task<JobLifecycleOutcome> CreateAsync(JobCreateRequest request, CancellationToken cancellationToken);
    Task<JobLifecycleOutcome> AlterAsync(JobAlterRequest request, CancellationToken cancellationToken);
    Task<JobLifecycleOutcome> DropAsync(JobNameRequest request, CancellationToken cancellationToken);
    Task<JobLifecycleOutcome> SetEnabledAsync(JobEnableRequest request, CancellationToken cancellationToken);
    Task<JobLifecycleOutcome> TriggerAsync(JobNameRequest request, CancellationToken cancellationToken);
}

public static class JobLifecycleCodes
{
    public const string RequestInvalid = "JOB_REQUEST_INVALID";
    public const string NameReserved = "JOB_NAME_RESERVED";
    public const string Exists = "JOB_EXISTS";
    public const string NotFound = "JOB_NOT_FOUND";
    public const string CreateDenied = "JOB_CREATE_DENIED";
    public const string ManageDenied = "JOB_MANAGE_DENIED";
    public const string ExecuteDenied = "JOB_EXECUTE_DENIED";
    public const string LinksUnavailable = "JOB_LINKS_UNAVAILABLE";
    public const string SchedulerUnavailable = "JOB_SCHEDULER_UNAVAILABLE";
    public const string TriggerRejected = "JOB_TRIGGER_REJECTED";

    public static bool IsDenial(string code) => code is CreateDenied or ManageDenied or ExecuteDenied;
}

/// <summary>The request was not carried out, and nothing was changed.</summary>
public sealed class JobLifecycleException(string code, string verb, string name) : Exception(Describe(code, verb, name))
{
    public string Code { get; } = code;

    private static string Describe(string code, string verb, string name) => code switch
    {
        JobLifecycleCodes.NameReserved =>
            "Job names beginning with 'sub_' are reserved for subscription-generated objects. " +
            "Choose a stable script-facing name and use DISPLAY_NAME for the operator-facing label.",
        JobLifecycleCodes.Exists =>
            $"Job '{name}' already exists. Use CREATE OR ALTER JOB to update it, " +
            $"CREATE OR REPLACE JOB to redefine it, or DROP JOB {name} first.",
        JobLifecycleCodes.NotFound when verb == "ALTER" => $"ALTER JOB failed: job '{name}' not found. Use CREATE JOB to create it.",
        JobLifecycleCodes.NotFound => $"{verb} JOB failed: job '{name}' not found.",
        JobLifecycleCodes.CreateDenied => "The authenticated principal may not create JOB objects on this Orchestrator.",
        JobLifecycleCodes.ManageDenied => $"The authenticated principal lacks MANAGE authority on JOB '{name}'.",
        JobLifecycleCodes.ExecuteDenied => $"The authenticated principal lacks EXECUTE authority on JOB '{name}'.",
        JobLifecycleCodes.LinksUnavailable =>
            "CREATE OR REPLACE JOB cannot reset links because the configured job store does not expose the scheduler catalog.",
        JobLifecycleCodes.SchedulerUnavailable =>
            $"TRIGGER JOB failed: no local scheduler is attached for job '{name}'. " +
            $"Route to an Orchestrator connection with EXECUTE <conn> BEGIN TRIGGER JOB {name}; END or TRIGGER JOB {name} AT <conn>.",
        JobLifecycleCodes.TriggerRejected => $"TRIGGER JOB failed: scheduler rejected immediate execution of job '{name}'.",
        _ => $"{verb} JOB '{name}' was refused ({code}). Nothing was changed."
    };
}
