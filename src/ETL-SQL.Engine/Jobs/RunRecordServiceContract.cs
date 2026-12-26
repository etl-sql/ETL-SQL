using System;
using System.Collections.Generic;
using ETL_SQL.Core.Data;

namespace ETL_SQL.Engine.Jobs;

/// <summary>
/// The job and run records a hosted worker can read through its parent, and the few it can write. All are within the run's
/// own tenant. What a run writes is always about its own job, so those requests do not name one.
/// </summary>
public static class RunRecordServiceContract
{
    public const string Jobs = "records.jobs";
    public const string Job = "records.job";
    public const string History = "records.history";
    public const string Statements = "records.statements";
    public const string QualityStatuses = "records.quality-statuses";
    public const string QualityFailures = "records.quality-failures";
    public const string States = "records.states";

    /// <summary>Earlier successful runs of a job, as <c>ASSERT JOB … OF HISTORICAL</c> compares with them.</summary>
    public const string RunMetrics = "metrics.runs";
    public const string ColumnMetrics = "metrics.columns";
    public const string TargetWriteMetrics = "metrics.target-writes";

    public const string AlertState = "metrics.alert-state";
    public const string SaveAlertState = "metrics.save-alert-state";
    public const string ReplayManifest = "quarantine.manifest";
    public const string SaveReplayManifest = "quarantine.save-manifest";
    public const string AcquireReplay = "quarantine.acquire-replay";
    public const string ReleaseReplay = "quarantine.release-replay";

    public const string RequestInvalid = "RECORD_REQUEST_INVALID";
    public const string RowTooLarge = "RECORD_ROW_TOO_LARGE";
    public const string OwnJobMissing = "RECORD_OWN_JOB_MISSING";

    /// <summary>The most rows one read can ask for, which is also the most the store returns.</summary>
    public const int MaximumRows = 10_000;

    /// <summary>The most earlier runs a comparison can ask for.</summary>
    public const int MaximumRuns = 1000;
}

/// <param name="Job">The name of the job; for job states, its id. Null for every job of the tenant.</param>
/// <param name="Skip">How many rows the caller already has.</param>
public sealed record RecordReadRequest(string? Job, int Limit, int Skip);

/// <summary>What statements show of a job. It leaves out the options, hashes and people of its definition.</summary>
public sealed record JobRow(
    JobId Id, string Name, string Script, int Interval, string Unit, string? AtTime, DateTime? LastRun, DateTime? NextRun, bool IsEnabled)
{
    public static JobRow From(JobDefinition job) =>
        new(job.Id, job.Name, job.Script, job.Interval, job.Unit, job.AtTime, job.LastRun, job.NextRun, job.IsEnabled);

    public JobDefinition ToDefinition() => new(Name, Script, Interval, Unit, AtTime, LastRun, NextRun, IsEnabled, Id: Id);
}

public sealed record JobAnswer(JobRow? Found);

public sealed record RunMetricsRequest(string Job, int Limit);

public sealed record ColumnMetricsRequest(string Job, string? Target, string Column, int Limit);

public sealed record TargetWriteMetricsRequest(string Job, string TargetKey, int Limit);

public sealed record RecordList<T>(IReadOnlyList<T> Rows);

public sealed record AlertStateRequest(string Job, string Assertion);

public sealed record AlertStateAnswer(AssertJobAlertState? Found);

public sealed record AlertStateSaveRequest(string Job, string Assertion, AssertJobAlertState State);

public sealed record ReplayTargetRequest(string Target);

public sealed record ReplayManifestAnswer(QuarantineReplayManifest? Found);

/// <param name="Manifest">The parent puts the run's own job in it.</param>
public sealed record ReplayManifestSaveRequest(QuarantineReplayManifest Manifest);

/// <param name="Owner">Tells apart replays of one run. The parent adds which run it is.</param>
public sealed record ReplayLeaseRequest(string Target, string Owner);

/// <param name="Done">Whether the change was made.</param>
public sealed record RecordChanged(bool Done);
