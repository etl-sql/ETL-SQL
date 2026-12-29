using System;
using System.Threading.Tasks;
using ETL_SQL.Core;
using ETL_SQL.Core.Data;
using ETL_SQL.Engine.Jobs;

namespace ETL_SQL.Engine.Handlers;
/// <summary>
/// Handles the CREATE JOB statement, scheduling an ETL-SQL script for automated execution.
/// </summary>
public class CreateJobStatementHandler(IJobHistoryStore store, IJobCatalogStore? catalog = null, IJobLifecycle? parent = null)
    : IStatementHandler
{
    public Type SupportedStatementType => typeof(CreateJobStatement);

    /// <summary>Executes the CREATE JOB statement, registering the job in the persistent job store.</summary>
    public async Task Execute(Statement statement, IExecutionContext context)
    {
        var stmt = (CreateJobStatement)statement;
        var outcome = await JobStatementSupport.RunAsync(context, stmt, parent, store, catalog, null, jobs =>
            jobs.CreateAsync(new JobCreateRequest(stmt.JobName, stmt.Mode, stmt.TargetKind, stmt.TargetPath, stmt.MaxRetries,
                stmt.RetryDelaySeconds, stmt.Metadata.DisplayName, stmt.Metadata.Description, stmt.Metadata.Options,
                context.ScriptHashPolicy, context.IsWhatIf), context.CancellationToken));

        var kind = stmt.TargetKind.ToString().ToUpperInvariant();
        if (context.IsWhatIf)
        {
            var action = !outcome.Existed ? "create" : stmt.Mode == ObjectCreationMode.CreateOrReplace ? "replace" : "alter";
            context.Log($"WHAT IF: Would {action} {kind} job '{stmt.JobName}' targeting '{stmt.TargetPath}'.", ConsoleColor.Yellow);
            return;
        }
        JobStatementSupport.LogPinned(context, stmt.TargetPath, outcome);
        context.Log($"Job '{stmt.JobName}' {(outcome.Existed ? "updated" : "created")} as {kind} '{outcome.TargetPath}'.", ConsoleColor.Green);
    }
}
