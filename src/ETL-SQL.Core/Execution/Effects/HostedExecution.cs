using System;
using System.Threading;
using ETL_SQL.Common;
using ETL_SQL.Core.Data;

namespace ETL_SQL.Core.Execution.Effects;

/// <summary>
/// Whether the current run is an unattended hosted run (a scheduled, triggered, notification, ad-hoc API or
/// subscription run), as opposed to a run the local user started. PO RG10 (2026-12-15): on hosted runs an automatic
/// retry needs positive evidence that the failed attempt did not take effect. Absence of evidence that it began is not
/// that evidence. Statement-level retries apply the same rule. Standalone runs are unchanged.
/// <para>
/// A run is hosted when its flow entered <see cref="Enter"/> (the in-process hosted callers do), or when this process is
/// an Orchestrator worker or sandbox child (the parent marks its environment).
/// </para>
/// </summary>
public static class HostedExecution
{
    /// <summary>Set in a sandbox child's environment by the Orchestrator; a worker child carries the worker marker.</summary>
    public const string HostedRunEnvironmentName = "ETLSQL_HOSTED_RUN";

    private static readonly AsyncLocal<bool> s_entered = new();
    private static readonly AsyncLocal<JobId> s_job = new();
    private static readonly AsyncLocal<bool> s_jobStateRefused = new();

    /// <summary>True when the current flow runs an unattended hosted run.</summary>
    public static bool IsActive =>
        s_entered.Value || IsChildProcess;

    /// <summary>True in an Orchestrator worker or a sandbox child. Its script is a temporary copy, deleted after the run.</summary>
    public static bool IsChildProcess =>
        WorkerConfigurationBoundary.IsOrchestratorWorker()
        || Environment.GetEnvironmentVariable(HostedRunEnvironmentName) == "1";

    /// <summary>
    /// The job whose run this flow is, or <see cref="JobId.None"/>. A script executor hands it to the engine, which
    /// reads and saves the job's state (<c>WATERMARK</c>, <c>SET_JOB_STATE</c>) by it (#605).
    /// </summary>
    public static JobId CurrentJob => s_job.Value;

    /// <summary>
    /// True when this run may not use its job's state: its text was submitted by a caller who may run the job but not
    /// manage it. It travels with <see cref="CurrentJob"/>, and a script that uses the state then fails (#605).
    /// </summary>
    public static bool IsJobStateRefused => s_jobStateRefused.Value;

    /// <summary>
    /// Marks the current flow as an unattended hosted run until the returned scope is disposed. A run that is not a
    /// run of a job (a notification, a subscription, an ad-hoc run) names none, also inside the flow of a job.
    /// </summary>
    public static IDisposable Enter(JobId job = default, bool jobStateRefused = false)
    {
        var scope = new Scope(s_entered.Value, s_job.Value, s_jobStateRefused.Value);
        s_entered.Value = true;
        s_job.Value = job;
        s_jobStateRefused.Value = jobStateRefused;
        return scope;
    }

    private sealed class Scope(bool previous, JobId previousJob, bool previousRefused) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            s_entered.Value = previous;
            s_job.Value = previousJob;
            s_jobStateRefused.Value = previousRefused;
        }
    }
}
