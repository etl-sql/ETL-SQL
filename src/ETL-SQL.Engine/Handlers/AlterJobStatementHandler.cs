using System;
using System.Threading.Tasks;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Engine.Jobs;

namespace ETL_SQL.Engine.Handlers;
/// <summary>
/// Handles ALTER JOB definition changes. Schedule and notification links are separate statements.
/// Throws <see cref="ExecutionException"/> if the named job does not exist.
/// </summary>
public class AlterJobStatementHandler(IJobHistoryStore store, IJobLifecycle? parent = null) : IStatementHandler
{
    public Type SupportedStatementType => typeof(AlterJobStatement);

    public async Task Execute(Statement statement, IExecutionContext context)
    {
        var stmt = (AlterJobStatement)statement;
        var outcome = await JobStatementSupport.RunAsync(context, stmt, parent, store, null, null, jobs =>
            jobs.AlterAsync(new JobAlterRequest(stmt.JobName, stmt.TargetPath, stmt.MaxRetries, stmt.RetryDelaySeconds,
                stmt.Metadata.DisplayName, stmt.Metadata.Description, stmt.Metadata.Options,
                context.ScriptHashPolicy, context.IsWhatIf), context.CancellationToken));

        if (context.IsWhatIf)
        {
            context.Log($"WHAT IF: Would alter job '{stmt.JobName}'.", ConsoleColor.Yellow);
            return;
        }
        JobStatementSupport.LogPinned(context, stmt.TargetPath, outcome);
        context.Log($"Job '{stmt.JobName}' altered successfully.", ConsoleColor.Green);
    }
}
