using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;

namespace ETL_SQL.Engine.Services;

/// <summary>Saved job state decides which rows later runs load, so not every run of a job may use it (#605).</summary>
internal static class JobStateAccess
{
    /// <summary>
    /// Fails if this run may not use saved job state. Going on without it would load every row again, or lose a change.
    /// </summary>
    public static void Require(IExecutionContext context)
    {
        if (!context.JobStateRefused) return;
        throw new ExecutionException(
            $"This run may not use the saved state of job '{context.AssignedJobName}' (WATERMARK, GET_JOB_STATE, SET_JOB_STATE, "
            + "eng.job_state). Its script was submitted without MANAGE permission on the job and is not the "
            + "script that the job stores. Someone with MANAGE can run it, or schedule this version first.");
    }
}
