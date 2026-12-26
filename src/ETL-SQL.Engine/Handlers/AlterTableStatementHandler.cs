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
            if (stmt.Action == AlterTableActionType.ADD) ETL_SQL.Core.Data.TypeConverter.RequireKnown(stmt.NewColumn!.DataType);
            // COMPAT_BREAK: 0.24 — the rows on disk kept the old columns, so a renamed column was NULL, and ROLLBACK did not
            // undo RENAME and DROP (#477).
            if (mem.SpillChunkCount > 0 || context.TranCount > 0
                || stmt.Action == AlterTableActionType.ADD && stmt.NewColumn!.DefaultExpression != null && await HasRowsAsync(mem))
                await ChangeCopyAsync(context, stmt, mem);
            else
                ChangeColumns(stmt, mem);
            if (stmt.Action != AlterTableActionType.ADD && context.EngineContext is Evaluator evaluator)
                evaluator.SchemaManager.ChangeIndexedColumn(stmt.TargetTable.ConnectionName ?? stmt.TargetTable.TableName,
                    (stmt.OldColumnName ?? stmt.ColumnToDelete)!, stmt.NewColumnName);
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

    private static void ChangeColumns(AlterTableStatement stmt, InMemoryDataSource table)
    {
        switch (stmt.Action)
        {
            case AlterTableActionType.ADD:
                table.AddColumn(stmt.NewColumn!);
                break;
            case AlterTableActionType.DROP_COLUMN:
                table.DropColumn(stmt.ColumnToDelete!);
                break;
            case AlterTableActionType.RENAME_COLUMN:
                table.RenameColumn(stmt.OldColumnName!, stmt.NewColumnName!);
                break;
        }
    }

    // COMPAT_BREAK: 0.24 — the rows of the table got NULL in the new column, not its DEFAULT (#430).
    private static async Task ChangeCopyAsync(IExecutionContext context, AlterTableStatement stmt, InMemoryDataSource table)
    {
        var columns = (await table.GetColumnsAsync()).ToList();
        var copy = table.CreateEmptyCopy();
        try
        {
            ChangeColumns(stmt, copy);
            copy.RefusesInvalidRows = true;
            copy.ReplaceOnConflict = false;
            await MutationGuard.WriteBatches(copy, Changed(), append: true, context.CancellationToken);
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

        string NameAfter(string name) => stmt.Action == AlterTableActionType.RENAME_COLUMN
            && name.Equals(stmt.OldColumnName, StringComparison.OrdinalIgnoreCase) ? stmt.NewColumnName! : name;

        async IAsyncEnumerable<DataTable> Changed()
        {
            var kept = columns.Where(name => stmt.Action != AlterTableActionType.DROP_COLUMN
                || !name.Equals(stmt.ColumnToDelete, StringComparison.OrdinalIgnoreCase)).ToList();
            var added = stmt.Action == AlterTableActionType.ADD ? stmt.NewColumn : null;
            await foreach (var batch in table.ReadBatches(context.EffectiveBatchSize, context.CancellationToken))
            {
                var changed = new DataTable();
                changed.SetColumns([.. kept.Select(NameAfter), .. added == null ? Array.Empty<string>() : [added.ColumnName]]);
                foreach (var row in batch.Rows)
                {
                    var next = changed.NewRow();
                    foreach (var name in kept) next[NameAfter(name)] = row[name];
                    if (added?.DefaultExpression != null)
                        next[added.ColumnName] = await context.EvaluateOperand(added.DefaultExpression, new Row());
                    changed.Rows.Add(next);
                }
                yield return changed;
            }
        }
    }
}
