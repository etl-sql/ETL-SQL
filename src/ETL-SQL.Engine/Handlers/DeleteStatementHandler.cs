using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Data;
using ETL_SQL.Engine.Services;

namespace ETL_SQL.Engine.Handlers;
/// <summary>
/// Handles the execution of DELETE statements, supporting both remote SQL pushdown and in-memory deletions with OUTPUT clause support.
/// </summary>
public class DeleteStatementHandler(ILogger logger) : IStatementHandler
{
    private readonly ILogger _logger = logger;
    public Type SupportedStatementType => typeof(DeleteStatement);

    /// <summary>Executes the DELETE statement against the target data source.</summary>
    public async Task Execute(Statement statement, IExecutionContext context)
    {
        var stmt = (DeleteStatement)statement;
        WatermarkManager.Refuse("DELETE", stmt.TargetTable);

        string connName = stmt.TargetTable.ConnectionName ?? stmt.TargetTable.TableName;
        _logger.Debug("Deleting from {ConnName}", connName);
        if (context.VarContext.TryGetView(connName, out _))
            throw new ExecutionException($"View {connName} is read-only and cannot be used as a DELETE target.");
        if (!context.Connections.TryGetValue(connName, out var connection)) throw new ExecutionException($"Unknown: {connName}");
        // GitHub #188, amendment 11: no DELETE runs on SQLite, natively or through the engine's
        // whole-table rewrite. Refused before the target is resolved, WHAT_IF included.
        if (SqliteExecutionProfile.Applies(connection)) SqliteExecutionProfile.RefuseMutation(stmt, connName, context);
        // COMPAT_BREAK: 0.20.0 — enlist the target before executing the first transactional mutation.
        connection = await context.ResolveReadSourceAsync(stmt.TargetTable);
        _logger.Debug("Connection resolved as {ConnectionType}", connection.GetType().Name);
        if (stmt.Output != null) await OutputClauseHelper.ValidateNamesAsync(stmt.Output, context, await connection.GetColumnsAsync(context.CancellationToken));
        if (connection is IDatabaseSource sqlConn && context.IsSqlPushdown(connName))
        {
            OutputClauseHelper.RefuseInDatabase(stmt.Output, "DELETE", stmt.TargetTable, stmt);
            _logger.Debug("Strategy: Remote SQL DELETE");
            var sql = $"DELETE FROM {context.GetSqlTableName(stmt.TargetTable, sqlConn.Dialect)}";
            CompiledSql? compiledWhere = null;
            if (stmt.WhereClause != null)
            {
                compiledWhere = context.CompileExpression(stmt.WhereClause, sqlConn.Dialect);
                if (compiledWhere != null)
                    sql += $"\nWHERE {compiledWhere.Sql}";
            }

            if (context.IsWhatIf)
            {
                var whatIfSql = $"DELETE FROM {context.GetSqlTableName(stmt.TargetTable, sqlConn.Dialect)}";
                if (stmt.WhereClause != null && compiledWhere != null)
                    whatIfSql += $"\nWHERE {compiledWhere.ToEscapedSql(sqlConn.Dialect)}";
                _logger.WriteLine($"WHAT IF: Would execute remote SQL delete on {connName}:\n{whatIfSql}", ConsoleColor.Yellow);
            }
            else
            {
                await foreach (var batch in MutationGuard.Statement(sqlConn, () => sqlConn.ExecuteRawSql(sql, compiledWhere?.Parameters.Values, context.CancellationToken)))
                {
                    if (batch.RowsAffected >= 0) context.Telemetry.RowsProcessed += batch.RowsAffected;
                }
            }
        }
        else
        {
            _logger.Debug("Strategy: Engine-side Batch DELETE (Streaming)");
            await DestinationReplacement.CheckAsync(context, connection, WriteAction.UpdateAndDelete, stmt);

            if (context.IsWhatIf)
            {
                _logger.WriteLine($"WHAT IF: Would delete rows in {connName} via engine-side streaming.", ConsoleColor.Yellow);
                return;
            }

            if (connection is AppendOnlyColumnDataSource columnar && stmt.Output == null)
            {
                var nativeDeleted = await columnar.DeleteWhereAsync(
                    stmt.WhereClause, context.CaseSensitiveComparison, context.CancellationToken);
                if (nativeDeleted.HasValue)
                {
                    context.IncrementOperationCount(
                        OperationType.EngineInternal,
                        count: nativeDeleted.Value > int.MaxValue ? int.MaxValue : (int)nativeDeleted.Value);
                    context.Telemetry.RowsProcessed += nativeDeleted.Value;
                    if (context.IsVerbose)
                        _logger.WriteLine($"Finished tombstoning {nativeDeleted.Value} rows in {connName}");
                    return;
                }
            }

            connection = await TempTableStorageRouter.EnsureMutableAsync(context, connName, connection, "DELETE");

            int deletedCount = 0;
            var rowInfos = new List<(Row? Before, Row? After, string? Action)>();

            async Task<bool> DeletesAsync(Row row)
            {
                if (stmt.WhereClause != null && !await context.EvaluateCondition(stmt.WhereClause, row)) return false;
                GuardDataQualityEvidenceDelete(row, connName);
                if (stmt.Output != null) rowInfos.Add((row.Clone(), null, "DELETE"));
                deletedCount++;
                return true;
            }

            async Task RewriteAsync()
            {
                var baseline = new RewriteBaseline();
                var batches = connection.ReadBatches(context.EffectiveBatchSize);
                if (DestinationReplacement.ChecksRewrites(connection)) batches = baseline.Observe(batches, context.CancellationToken);
                var materialized = new List<DataTable>();
                await foreach (var batch in batches)
                {
                    var survivingRows = new List<Row>();
                    foreach (var row in batch.Rows)
                        if (!await DeletesAsync(row)) survivingRows.Add(row);

                    var surviving = new DataTable();
                    surviving.SetColumnsOf(batch);
                    foreach (var row in survivingRows) await surviving.AddRowAsync(row);
                    materialized.Add(surviving);
                }

                await DestinationReplacement.RewriteAsync(
                    context, connName, connection, stmt.TargetTable, baseline, materialized.ToAsyncEnumerable());
            }

            if (DestinationReplacement.ByRow(connection) is { } byRow)
            {
                await using var changes = new RowChangeList(context, byRow);
                await foreach (var batch in byRow.ReadForChangeAsync(context.EffectiveBatchSize, context.CancellationToken))
                    for (var i = 0; i < batch.Keys.Count; i++)
                        if (await DeletesAsync(batch.Rows.Rows[i])) await changes.DeleteAsync(batch.Keys[i]);
                await changes.ApplyAsync();
            }
            else await RewriteAsync();

            if (stmt.Output != null)
            {
                await OutputClauseHelper.ProcessAsync(stmt.Output, context, rowInfos);
            }

            context.IncrementOperationCount(OperationType.EngineInternal, count: deletedCount);
            context.Telemetry.RowsProcessed += deletedCount;

            if (context.IsVerbose) _logger.WriteLine($"Finished deleting {deletedCount} rows in {connName}");
        }
    }

    /// <summary>
    /// Blocks deletion of quarantine rows whose disposition is still in flight. A
    /// <c>quarantined</c> row is unreviewed evidence and a <c>released</c> row is a steward's
    /// pending fix awaiting replay; deleting either destroys work or the audit trail. Rows that
    /// reached a terminal disposition (<c>replayed</c>/<c>discarded</c>) and warn evidence age out
    /// normally, which is also what retention pruning removes.
    /// </summary>
    private static void GuardDataQualityEvidenceDelete(Row row, string connName)
    {
        var status = row[ETL_SQL.Core.Quality.DataQualityColumns.Status]?.ToString();
        if (string.IsNullOrEmpty(status)) return;

        if (status.Equals(ETL_SQL.Core.Quality.DataQualityColumns.QuarantinedStatus, StringComparison.OrdinalIgnoreCase)
            || status.Equals(ETL_SQL.Core.Quality.DataQualityColumns.ReleasedStatus, StringComparison.OrdinalIgnoreCase))
        {
            throw new ExecutionException(
                $"Cannot delete '{status}' data-quality rows from '{connName}': the disposition is still in flight. "
                + $"Set {ETL_SQL.Core.Quality.DataQualityColumns.Status} to 'discarded' first, "
                + "or let retention pruning age the rows out.");
        }
    }
}

