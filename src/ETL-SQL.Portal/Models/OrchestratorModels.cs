using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using ETL_SQL.Core.Data;

namespace ETL_SQL.Portal.Models;

public record JobDefinitionDto(
    string Name,
    string Script,
    int Interval,
    string Unit,
    string? AtTime,
    DateTime? LastRun,
    DateTime? NextRun,
    bool IsEnabled,
    int MaxRetries,
    int RetryDelaySeconds,
    string? ScriptHash,
    string HashPolicy,
    long Version = 1,
    string? TenantId = null,
    /// <summary>
    /// Who created and last changed this job. Persisted since attribution shipped and never shown,
    /// which made ownership invisible exactly where it decides access: the owner of an object can
    /// manage it, so an administrator looking at a job they cannot change had no way to see why.
    /// </summary>
    string? CreatedBy = null,
    string? ModifiedBy = null,
    string? DisplayName = null,
    string? Description = null,
    string? Options = null,
    JobTargetKind JobType = JobTargetKind.Script,
    string? TargetPath = null,
    JobId Id = default,
    /// <summary>The linked cron schedules, or the interval when the job has none.</summary>
    string? ScheduleLabel = null
);

public record JobHistoryEntryDto(
    long Id,
    string JobName,
    DateTime StartTime,
    DateTime? EndTime,
    string Status,
    string? ErrorMessage,
    long RowsProcessed,
    long PeakMemoryBytes,
    double CpuTimeSeconds,
    string? ScriptHashAtRunTime,
    bool? HashMatched,
    long RowsQuarantined = 0,
    long RowsWarned = 0,
    string? DataQualityFailures = null,
    string? CheckpointLabel = null,
    bool HasResumeSession = false,
    bool CanCancel = false
);

public record OrchestratorMetricsDto(
    int ActiveJobs,
    int QueuedJobs,
    int MaxJobs,
    int AvailableSlots,
    int ActiveProcesses
);

public record OrchestratorStatusDto(
    string Status,
    double UptimeSeconds,
    int ProcessId,
    DateTime StartedAt,
    string Version
);

public record OrchestratorScriptsDto(
    string Root,
    string[] Files
);

public record CreateJobRequest(
    string Name,
    string? ScriptText = null,
    int? Interval = null,
    string? Unit = null,
    string? AtTime = null,
    int? MaxRetries = 0,
    int? RetryDelaySeconds = 30,
    string? HashPolicy = "Warn",
    string? JobType = null,
    string? TargetPath = null,
    string? DisplayName = null,
    string? Description = null,
    Dictionary<string, string>? Options = null,
    string? Mode = null
);

public record UpdateJobRequest(
    string? ScriptText = null,
    int? Interval = null,
    string? Unit = null,
    string? AtTime = null,
    bool? IsEnabled = null,
    int? MaxRetries = null,
    int? RetryDelaySeconds = null,
    string? HashPolicy = null,
    string? TargetPath = null,
    string? DisplayName = null,
    string? Description = null,
    Dictionary<string, string>? Options = null
);

public record TriggerJobRequest(
    Dictionary<string, string>? Variables = null
);

public record UpdateOrchestratorSettingsRequest(
    string? ApiUrl,
    string? ApiKey
);

public sealed record OrchestratorSettingsDto(string? ApiUrl, bool HasApiKey);

public sealed record OrchestratorConnectionStatusDto(bool Online, object? Status);

public record UpdatePortalBrandingRequest(
    string? DisplayName,
    string? FooterText,
    string? LogoUrl
);

public sealed record PortalBrandingDto(string? DisplayName, string? FooterText, string? LogoUrl);

public record JobStateEntryDto(
    string JobName,
    string StateKey,
    string? StateValue,
    DateTime UpdatedAt
);

public record SetJobStateRequest(
    string? Value
);

public record ScheduleDefinitionDto(
    string Name,
    string Cron,
    string TimeZone,
    bool IsEnabled = true,
    string? DisplayName = null,
    string? Description = null,
    string? Options = null,
    string? CreatedBy = null,
    string? ModifiedBy = null,
    long Version = 1,
    string? TenantId = null,
    ScheduleId Id = default
);

public record CreateScheduleRequest(
    string Name,
    string Cron,
    string? TimeZone = null,
    bool IsEnabled = true,
    string? DisplayName = null,
    string? Description = null,
    Dictionary<string, string>? Options = null
);

public record UpdateScheduleRequest(
    string? Cron = null,
    string? TimeZone = null,
    bool? IsEnabled = null,
    string? DisplayName = null,
    string? Description = null,
    Dictionary<string, string>? Options = null
);

public record NotificationDefinitionDto(
    string Name,
    string ConnectionName,
    string? Recipient = null,
    bool IsEnabled = true,
    string? DisplayName = null,
    string? Description = null,
    string? Options = null,
    string? CreatedBy = null,
    string? ModifiedBy = null,
    long Version = 1,
    string? TenantId = null,
    NotificationId Id = default
);

public record CreateNotificationRequest(
    string Name,
    string ConnectionName,
    string? Recipient = null,
    bool IsEnabled = true,
    string? DisplayName = null,
    string? Description = null,
    Dictionary<string, string>? Options = null
);

public record UpdateNotificationRequest(
    string? ConnectionName = null,
    string? Recipient = null,
    bool? IsEnabled = null,
    string? DisplayName = null,
    string? Description = null,
    Dictionary<string, string>? Options = null
);

public record JobScheduleLinkDto(
    JobId JobId,
    ScheduleId ScheduleId,
    DateTime? LastRun = null,
    DateTime? NextRun = null,
    string? JobName = null,
    string? ScheduleName = null
);

public record JobNotificationLinkDto(
    JobId JobId,
    NotificationId NotificationId,
    string Trigger,
    string? JobName = null,
    string? NotificationName = null
);

public record LinkJobNotificationRequest(
    string Trigger
);

public record JobDependencyNodeDto(
    string Id,
    string Name,
    string? DisplayName,
    bool IsEnabled,
    DateTime? LastRun,
    DateTime? NextRun,
    bool IsCurrent
);

public record JobDependencyEdgeDto(
    string From,
    string To,
    string Type,
    string Detail
);

public record CatalogPipelineLinkDto(
    int PipelineId,
    string JobName,
    string Name,
    string? Description,
    int FolderId,
    string FolderPath,
    string? OwnerPrincipalKey,
    string? OwnerDisplayName,
    long Version,
    bool IsProvisioned,
    string? OrchestratorCreatedBy
);

public record ProvisionPipelineSlotResultDto(
    int PipelineId,
    string JobName,
    bool SlotCreated,
    bool ExecuteGrantApplied,
    string? GrantedPrincipalKey,
    string? Message
);

public record OrchestratorAuthoringModeDto(
    string StudioMode,
    bool ExternalScriptIngressEnabled,
    bool CanCreateInlineScriptJobs
);

public record GovernanceSyncSummaryDto(
    int SecretsSynced,
    int ConnectionsSynced,
    IReadOnlyList<string> Warnings
);

public record JobDependencyChainDto(
    string JobName,
    List<JobDependencyNodeDto> Nodes,
    List<JobDependencyEdgeDto> Edges,
    List<string> Upstream,
    List<string> Downstream,
    List<string> SharedSchedules
);


public record JobRunStatementDto(
    string Statement,
    long DurationMs,
    long RowsProcessed,
    bool Failed
);

public record JobRunDetailResponseDto(
    long RunId,
    string JobName,
    string Status,
    bool Completed,
    DateTime StartTime,
    DateTime? EndTime,
    string? ErrorMessage,
    long RowsProcessed,
    string? ScriptHashAtRunTime,
    bool StatementsTruncated,
    List<JobRunStatementDto> Statements
);

public record FleetNodeCapacityDto(
    long WorkingSetBytes,
    long GcHeapBytes,
    long TotalAvailableMemoryBytes,
    double MemoryLoadPercent,
    double ProcessCpuPercent,
    double HostCpuPercent,
    int ProcessorCount,
    bool IsOverloaded,
    long? StateDiskFreeBytes,
    long? SpillDiskFreeBytes
);

public record FleetNodeHeartbeatDto(
    string NodeId,
    string Role,
    bool IsLive,
    DateTime FirstSeenUtc,
    DateTime LastHeartbeatUtc,
    DateTime ExpiresAtUtc,
    string? Machine,
    int? Pid,
    DateTimeOffset? StartedUtc,
    FleetNodeCapacityDto? Capacity
);

public record SandboxPoolAdmissionDto(
    string AdmissionId,
    string PoolId,
    string TenantId,
    string State,
    int Weight,
    string? LeaseOwner,
    DateTimeOffset EnqueuedUtc,
    DateTimeOffset? LeaseExpiresUtc
);

public record SandboxPoolStateDto(
    string PoolId,
    int Capacity,
    int QueuedCount,
    int ActiveCount,
    int RetainedCount,
    int AvailableSlots,
    List<SandboxPoolAdmissionDto> OpenAdmissions
);

public record OrchestratorFleetSnapshotDto(
    DateTime GeneratedAtUtc,
    bool SandboxAdmissionEnabled,
    List<FleetNodeHeartbeatDto> Nodes,
    List<SandboxPoolStateDto> SandboxPools
);
