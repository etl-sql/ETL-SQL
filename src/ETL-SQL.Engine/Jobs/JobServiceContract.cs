namespace ETL_SQL.Engine.Jobs;

/// <summary>The names of the job requests a hosted worker can send its parent.</summary>
public static class JobServiceContract
{
    public const string Create = "job.create";
    public const string Alter = "job.alter";
    public const string Drop = "job.drop";
    public const string SetEnabled = "job.set-enabled";
    public const string Trigger = "job.trigger";
}
