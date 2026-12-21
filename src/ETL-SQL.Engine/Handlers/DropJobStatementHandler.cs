using System;
using System.Threading.Tasks;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Governance.WorkerProtocol;
using ETL_SQL.Engine.Jobs;

namespace ETL_SQL.Engine.Handlers;
/// <summary>
/// Handles the DROP JOB statement, removing a scheduled ETL-SQL script job.
/// </summary>
public class DropJobStatementHandler(IJobHistoryStore store, IJobLifecycle? parent = null) : IStatementHandler
{
    public Type SupportedStatementType => typeof(DropJobStatement);

    public async Task Execute(Statement statement, IExecutionContext context)
    {
        var stmt = (DropJobStatement)statement;
        try
        {
            await JobStatementSupport.RunAsync(context, stmt, parent, store, null, null, jobs =>
                jobs.DropAsync(new JobNameRequest(stmt.Name, context.IsWhatIf), context.CancellationToken));
        }
        catch (ExecutionException ex) when (stmt.IfExists && ex.InnerException is JobLifecycleException { Code: JobLifecycleCodes.NotFound })
        {
            return;
        }
        catch (Exception ex) when (ex is not (ExecutionException or WorkerServiceChannelException))
        {
            throw new ExecutionException($"Failed to drop job '{stmt.Name}': {ex.Message}", null, stmt.Line, stmt.Column);
        }

        context.Log(context.IsWhatIf ? $"WHAT IF: Would drop job '{stmt.Name}'." : $"Job '{stmt.Name}' dropped successfully.",
            ConsoleColor.Yellow);
    }
}
