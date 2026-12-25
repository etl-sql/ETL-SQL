using System;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Data;
using ETL_SQL.Engine.Services;

namespace ETL_SQL.Engine.Handlers;
/// <summary>
/// Handles the ALTER TABLE statement, supporting ADD COLUMN, DROP COLUMN, and RENAME COLUMN.
/// Delegates to memory sources or pushes down to SQL databases.
/// </summary>
public class AlterTableStatementHandler : IStatementHandler
{
    private readonly ILogger _logger;
    public Type SupportedStatementType => typeof(AlterTableStatement);

    public AlterTableStatementHandler(ILogger logger)
    {
        _logger = logger;
    }

    /// <summary>Executes the ALTER TABLE statement, applying schema modifications.</summary>
    public async Task Execute(Statement statement, IExecutionContext context)
    {
        var stmt = (AlterTableStatement)statement;

        var destination = await context.ResolveReadSourceAsync(stmt.TargetTable);
        if (destination == null)
            throw new ExecutionException($"Unknown table/connection: {stmt.TargetTable.TableName} at Line {stmt.Line}");

        if (context.IsWhatIf)
        {
            _logger.WriteLine($"WHAT IF: Would execute ALTER TABLE {stmt.TargetTable.TableName} ({stmt.Action})", ConsoleColor.Yellow);
            return;
        }

        if (destination is AppendOnlyColumnDataSource)
        {
            var connName = stmt.TargetTable.ConnectionName ?? stmt.TargetTable.TableName;
            destination = await TempTableStorageRouter.EnsureMutableAsync(
                context,
                connName,
                destination,
                "ALTER TABLE");
        }

        if (destination is InMemoryDataSource mem)
        {
            switch (stmt.Action)
            {
                case AlterTableActionType.ADD:
                    ETL_SQL.Core.Data.TypeConverter.RequireKnown(stmt.NewColumn!.DataType);
                    if (stmt.NewColumn.DefaultExpression != null && await HasRowsAsync(mem))
                        await AddFilledColumnAsync(context, stmt, mem);
                    else
                        mem.AddColumn(stmt.NewColumn);
                    break;
                case AlterTableActionType.DROP_COLUMN:
                    mem.DropColumn(stmt.ColumnToDelete!);
                    break;
                case AlterTableActionType.RENAME_COLUMN:
                    mem.RenameColumn(stmt.OldColumnName!, stmt.NewColumnName!);
                    break;
            }
        }
        else if (destination is IDatabaseSource sqlDest)
        {
            // Push down to SQL database
            var sql = $"ALTER TABLE {context.GetSqlTableName(stmt.TargetTable, sqlDest.Dialect)} ";
            switch (stmt.Action)
            {
                case AlterTableActionType.ADD:
                    sql += $"ADD {stmt.NewColumn!.ColumnName} {stmt.NewColumn.DataType}";
                    if (stmt.NewColumn.DefaultExpression != null)
                        sql += $" DEFAULT {context.CompileExpression(stmt.NewColumn.DefaultExpression, sqlDest.Dialect).ToEscapedSql(sqlDest.Dialect)}";
                    break;
                case AlterTableActionType.DROP_COLUMN:
                    sql += $"DROP COLUMN {stmt.ColumnToDelete}";
                    break;
                case AlterTableActionType.RENAME_COLUMN:
                    // Dialect specific rename
                    if (sqlDest.Dialect.Contains("MSSQL") || sqlDest.Dialect.Contains("SQLSERVER"))
                        sql = $"EXEC sp_rename '{context.GetSqlTableName(stmt.TargetTable, sqlDest.Dialect)}.{stmt.OldColumnName}', '{stmt.NewColumnName}', 'COLUMN'";
                    else
                        sql += $"RENAME COLUMN {stmt.OldColumnName} TO {stmt.NewColumnName}";
                    break;
            }
            await foreach (var _ in MutationGuard.Statement(sqlDest, () => sqlDest.ExecuteRawSql(sql))) { }
        }
        else
        {
            throw new ExecutionException($"ALTER TABLE not supported for data source of type {destination.GetType().Name}");
        }
    }

    private static async Task<bool> HasRowsAsync(InMemoryDataSource table)
    {
        await foreach (var batch in table.ReadBatches())
            if (batch.Rows.Count > 0) return true;
        return false;
    }

    // COMPAT_BREAK: 0.24 — the rows of the table got NULL in the new column, not its DEFAULT (#430).
    private static async Task AddFilledColumnAsync(IExecutionContext context, AlterTableStatement stmt, InMemoryDataSource table)
    {
        var column = stmt.NewColumn!;
        var copy = table.CreateEmptyCopy();
        try
        {
            copy.AddColumn(column);
            copy.RefusesInvalidRows = true;
            copy.ReplaceOnConflict = false;
            await MutationGuard.WriteBatches(copy, Filled(), append: true, context.CancellationToken);
            copy.RefusesInvalidRows = table.RefusesInvalidRows;
            copy.ReplaceOnConflict = table.ReplaceOnConflict;
        }
        catch
        {
            await copy.DisposeAsync();
            throw;
        }
        await DestinationReplacement.SwapTempTableAsync(
            context, stmt.TargetTable.ConnectionName ?? stmt.TargetTable.TableName, table, copy);

        async IAsyncEnumerable<DataTable> Filled()
        {
            await foreach (var batch in table.ReadBatches(context.EffectiveBatchSize, context.CancellationToken))
            {
                var filled = new DataTable();
                filled.SetColumns([.. batch.ColumnNames, column.ColumnName]);
                foreach (var row in batch.Rows)
                {
                    var next = filled.NewRow();
                    foreach (var name in batch.ColumnNames) next[name] = row[name];
                    next[column.ColumnName] = await context.EvaluateOperand(column.DefaultExpression!, new Row());
                    filled.Rows.Add(next);
                }
                yield return filled;
            }
        }
    }
}
