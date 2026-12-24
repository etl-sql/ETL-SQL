using System;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Data;

namespace ETL_SQL.Engine.Handlers;
/// <summary>
/// Handles the TRUNCATE TABLE statement, efficiently removing all rows from a target table.
/// </summary>
public class TruncateTableStatementHandler(ILogger logger) : IStatementHandler
{
    private readonly ILogger _logger = logger;
    public Type SupportedStatementType => typeof(TruncateTableStatement);


    /// <summary>Executes the TRUNCATE TABLE statement on the resolved datasource.</summary>
    public async Task Execute(Statement statement, IExecutionContext context)
    {
        if (statement is not TruncateTableStatement truncateStmt)
            throw new ExecutionException("Invalid statement type for TruncateTableStatementHandler");

        var targetName = truncateStmt.TargetTable.ConnectionName ?? truncateStmt.TargetTable.TableName;
        if (context.VarContext.TryGetView(targetName, out _))
            throw new ExecutionException($"View {targetName} is read-only and cannot be truncated.");

        var dataSource = await context.ResolveReadSourceAsync(truncateStmt.TargetTable);
        if (dataSource == null)
            throw new ExecutionException($"Table not found: {truncateStmt.TargetTable.TableName}");

        if (context.IsWhatIf)
        {
            _logger.WriteLine($"WHAT IF: Would truncate table {truncateStmt.TargetTable.TableName}", ConsoleColor.Yellow);
            return;
        }

        await MutationGuard.TruncateAsync(dataSource);
        // A ROLLBACK brings the rows back, so their numbers stay used in a transaction.
        if (context.TranCount == 0 && dataSource is InMemoryDataSource table) table.LastIdentity = null;
    }
}
