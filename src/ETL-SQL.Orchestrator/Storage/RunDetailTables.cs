namespace ETL_SQL.Orchestrator.Storage;

/// <summary>
/// The tables that hold the details of a run, one or more rows for each <c>job_history_id</c>. Every deletion of a run
/// uses this list, so its details never stay behind. A test compares the list with the database.
/// <c>tenant_usage_records</c> is not a detail: it records what a tenant used, and outlives the history of the run.
/// </summary>
internal static class RunDetailTables
{
    public static readonly string[] All =
        ["job_column_metrics", "job_data_quality_failures", "job_statement_metrics", "job_target_write_metrics"];
}
