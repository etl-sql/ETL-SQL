using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Core.Quality;
using ETL_SQL.Data;
using ETL_SQL.Engine.Services;

namespace ETL_SQL.Engine.Handlers;
/// <summary>
/// Handles the execution of UPDATE statements, supporting both remote SQL pushdown and in-memory updates with OUTPUT clause support.
/// </summary>
public partial class UpdateStatementHandler(ILogger logger) : IStatementHandler
{
    private readonly ILogger _logger = logger;
    public Type SupportedStatementType => typeof(UpdateStatement);

    /// <summary>Executes the UPDATE statement against the target data source.</summary>
    public async Task Execute(Statement statement, IExecutionContext context)
    {
        var stmt = (UpdateStatement)statement;

        string connName = stmt.TargetTable.ConnectionName ?? stmt.TargetTable.TableName;
        _logger.Debug("Updating {ConnName}", connName);
        if (context.VarContext.TryGetView(connName, out _))
            throw new ExecutionException($"View {connName} is read-only and cannot be used as an UPDATE target.");
        if (!context.Connections.TryGetValue(connName, out var connection)) throw new ExecutionException($"Unknown connection: {connName}");
        // GitHub #188, amendment 11: no UPDATE runs on SQLite, natively or through the engine's
        // whole-table rewrite. Refused before the target is resolved, WHAT_IF included.
        if (SqliteExecutionProfile.Applies(connection)) SqliteExecutionProfile.RefuseMutation(stmt, connName, context);
        // COMPAT_BREAK: 0.20.0 — enlist the target before executing the first transactional mutation.
        connection = await context.ResolveReadSourceAsync(stmt.TargetTable);
        _logger.Debug("Connection resolved as {ConnectionType}", connection.GetType().Name);
        if (stmt.Output != null) await OutputClauseHelper.ValidateNamesAsync(stmt.Output, context, await connection.GetColumnsAsync(context.CancellationToken));

        var dataQualityStatusAssignment = GetDataQualityStatusAssignment(stmt);
        bool touchesDataQualityColumns = dataQualityStatusAssignment != null
            || stmt.Assignments.Any(a => DataQualityColumns.IsDataQualityColumn(a.ColumnName));
        ValidateDataQualityAssignments(stmt);

        if (connection is IDatabaseSource sqlConn && context.IsSqlPushdown(connName) && !touchesDataQualityColumns)
        {
            _logger.Debug("Strategy: Remote SQL UPDATE");
            var allParams = new Dictionary<string, object?>();
            int paramIdx = 0;

            string CompileAndMerge(Expression e)
            {
                var compiled = context.CompileExpression(e, sqlConn.Dialect);
                var names = new Dictionary<string, string>();
                foreach (var p in compiled.Parameters)
                {
                    // COMPAT_BREAK: 0.20.0 — provider binding and SQL use the same canonical names.
                    string newName = $"@p{paramIdx++}";
                    names[p.Key] = newName;
                    allParams[newName] = p.Value;
                }
                // Replace tokens once so a renamed @p0 cannot be renamed again as @p1.
                // Quoted values and identifiers are not parameter tokens.
                return ParameterTokens().Replace(compiled.Sql, match =>
                    match.Groups["parameter"].Success && names.TryGetValue(match.Value, out var name)
                        ? name : match.Value);
            }

            var assignments = stmt.Assignments.Select(a => $"{a.ColumnName} = {CompileAndMerge(a.Value)}").ToList();
            var sql = $"UPDATE {context.GetSqlTableName(stmt.TargetTable, sqlConn.Dialect)} SET {string.Join(", ", assignments)}";
            if (stmt.WhereClause != null) sql += $"\nWHERE {CompileAndMerge(stmt.WhereClause)}";

            if (context.IsWhatIf)
            {
                var whatIfAssignments = stmt.Assignments.Select(a => $"{a.ColumnName} = {context.CompileExpression(a.Value, sqlConn.Dialect).ToEscapedSql(sqlConn.Dialect)}");
                var whatIfSql = $"UPDATE {context.GetSqlTableName(stmt.TargetTable, sqlConn.Dialect)} SET {string.Join(", ", whatIfAssignments)}";
                if (stmt.WhereClause != null) whatIfSql += $"\nWHERE {context.CompileExpression(stmt.WhereClause, sqlConn.Dialect).ToEscapedSql(sqlConn.Dialect)}";

                _logger.WriteLine($"WHAT IF: Would execute remote SQL update on {connName}:\n{whatIfSql}", ConsoleColor.Yellow);
            }
            else
            {
                await foreach (var batch in MutationGuard.Statement(sqlConn, () => sqlConn.ExecuteRawSql(sql, allParams.Values, context.CancellationToken)))
                {
                    if (batch.RowsAffected >= 0) context.Telemetry.RowsProcessed += batch.RowsAffected;
                }
            }
        }
        else
        {
            _logger.Debug("Strategy: Engine-side Batch UPDATE (Streaming)");

            // A row accepts any column name, so SET on a misspelt column added that column to the
            // updated rows and the statement succeeded.
            var knownColumns = new HashSet<string>(await connection.GetColumnsAsync(context.CancellationToken), StringComparer.OrdinalIgnoreCase);
            if (knownColumns.Count > 0)
            {
                var unknown = stmt.Assignments.FirstOrDefault(a =>
                    !knownColumns.Contains(a.ColumnName) && !DataQualityColumns.IsDataQualityColumn(a.ColumnName));
                if (unknown != null)
                    throw new ExecutionException($"Unknown column '{unknown.ColumnName}' in UPDATE of {connName}. Known columns: {string.Join(", ", knownColumns)}.");
            }

            if (context.IsWhatIf)
            {
                _logger.WriteLine($"WHAT IF: Would update rows in {connName} via engine-side streaming.", ConsoleColor.Yellow);
                return;
            }

            if (connection is AppendOnlyColumnDataSource columnar && stmt.Output == null && !touchesDataQualityColumns)
            {
                var nativeUpdated = await columnar.UpdateWhereAsync(
                    stmt.WhereClause,
                    context.CaseSensitiveComparison,
                    async row =>
                    {
                        foreach (var assignment in stmt.Assignments)
                            row[assignment.ColumnName] = await context.EvaluateOperand(assignment.Value, row);
                        return row;
                    },
                    context.CancellationToken);
                if (nativeUpdated.HasValue)
                {
                    context.IncrementOperationCount(
                        OperationType.EngineInternal,
                        count: nativeUpdated.Value > int.MaxValue ? int.MaxValue : (int)nativeUpdated.Value);
                    context.Telemetry.RowsProcessed += nativeUpdated.Value;
                    if (context.IsVerbose)
                        _logger.WriteLine($"Finished appending {nativeUpdated.Value} update deltas in {connName}");
                    return;
                }
            }

            connection = await TempTableStorageRouter.EnsureMutableAsync(context, connName, connection, "UPDATE");

            // 1. Prepare temp storage to avoid reading/writing to the same file simultaneously
            var tempStore = new InMemoryDataSource();

            // 2. Read batches from source, transform, and stream to temp
            int updatedCount = 0;
            var baseline = new RewriteBaseline();
            var batches = connection.ReadBatches(context.EffectiveBatchSize);
            if (DestinationReplacement.ChecksRewrites(connection)) batches = baseline.Observe(batches, context.CancellationToken);
            var rowInfos = new List<(Row? Before, Row? After, string? Action)>();

            async IAsyncEnumerable<DataTable> ProcessBatches()
            {
                await foreach (var batch in batches)
                {
                    foreach (var row in batch.Rows)
                    {
                        if (stmt.WhereClause == null || await context.EvaluateCondition(stmt.WhereClause, row))
                        {
                            var before = stmt.Output != null ? row.Clone() : null;
                            if (dataQualityStatusAssignment != null)
                            {
                                var nextStatus = await context.EvaluateOperand(dataQualityStatusAssignment.Value, row);
                                ValidateDataQualityStatusTransition(row[DataQualityColumns.Status], nextStatus);
                            }

                            foreach (var a in stmt.Assignments)
                            {
                                row[a.ColumnName] = await context.EvaluateOperand(a.Value, row);
                            }

                            if (stmt.Output != null)
                            {
                                rowInfos.Add((before, row.Clone(), "UPDATE"));
                            }

                            updatedCount++;
                        }
                    }
                    yield return batch;
                }
            }

            // For large files, writing to memory first then back to source is safer to avoid access violations.
            // If it's too large for memory, we should have used a temp file, but IDataSource.WriteBatches on file sources
            // usually overwrites anyway.

            var processed = ProcessBatches();
            var materialized = new List<DataTable>();
            await foreach (var b in processed) materialized.Add(b);

            await DestinationReplacement.RewriteAsync(
                connection, stmt.TargetTable.FullyQualifiedName, baseline, materialized.ToAsyncEnumerable(), context.CancellationToken);

            if (stmt.Output != null)
            {
                await OutputClauseHelper.ProcessAsync(stmt.Output, context, rowInfos);
            }

            context.IncrementOperationCount(OperationType.EngineInternal, count: updatedCount);
            context.Telemetry.RowsProcessed += updatedCount;

            if (context.IsVerbose) _logger.WriteLine($"Finished updating {updatedCount} rows in {connName}");
        }
    }

    [GeneratedRegex("""'(?:''|[^'])*'|"(?:""|[^"])*"|\[(?:\]\]|[^\]])*\]|`(?:``|[^`])*`|(?<parameter>(?<![\w@])@p\d+\b)""", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex ParameterTokens();

    private static Assignment? GetDataQualityStatusAssignment(UpdateStatement stmt) =>
        stmt.Assignments.FirstOrDefault(a =>
            a.ColumnName.Equals(DataQualityColumns.Status, StringComparison.OrdinalIgnoreCase));

    private static void ValidateDataQualityAssignments(UpdateStatement stmt)
    {
        foreach (var assignment in stmt.Assignments)
        {
            if (!DataQualityColumns.IsDataQualityColumn(assignment.ColumnName)) continue;
            if (assignment.ColumnName.Equals(DataQualityColumns.Status, StringComparison.OrdinalIgnoreCase)) continue;

            throw new ExecutionException(
                $"Data-quality evidence column '{assignment.ColumnName}' is immutable; only {DataQualityColumns.Status} may be updated for quarantine disposition.");
        }
    }

    private static void ValidateDataQualityStatusTransition(object? currentValue, object? nextValue)
    {
        var current = NormalizeStatus(currentValue);
        var next = NormalizeStatus(nextValue);

        if (!IsKnownDisposition(next))
            throw new ExecutionException(
                $"Invalid data-quality disposition '{next}'. Expected quarantined, released, replaying, replayed, or discarded.");

        if (current.Equals(DataQualityColumns.WarnedStatus, StringComparison.OrdinalIgnoreCase))
            throw new ExecutionException("Warn rows are immutable evidence; __dq_status cannot be changed.");

        if (current.Equals(DataQualityColumns.QuarantinedStatus, StringComparison.OrdinalIgnoreCase))
        {
            if (next.Equals(DataQualityColumns.QuarantinedStatus, StringComparison.OrdinalIgnoreCase)
                || next.Equals(DataQualityColumns.ReleasedStatus, StringComparison.OrdinalIgnoreCase)
                || next.Equals(DataQualityColumns.DiscardedStatus, StringComparison.OrdinalIgnoreCase))
                return;
        }
        else if (current.Equals(DataQualityColumns.ReleasedStatus, StringComparison.OrdinalIgnoreCase))
        {
            if (next.Equals(DataQualityColumns.ReleasedStatus, StringComparison.OrdinalIgnoreCase)
                || next.Equals(DataQualityColumns.ReplayingStatus, StringComparison.OrdinalIgnoreCase)
                || next.Equals(DataQualityColumns.ReplayedStatus, StringComparison.OrdinalIgnoreCase)
                || next.Equals(DataQualityColumns.DiscardedStatus, StringComparison.OrdinalIgnoreCase))
                return;
        }
        else if (current.Equals(DataQualityColumns.ReplayingStatus, StringComparison.OrdinalIgnoreCase))
        {
            if (next.Equals(DataQualityColumns.ReplayingStatus, StringComparison.OrdinalIgnoreCase)
                || next.Equals(DataQualityColumns.ReleasedStatus, StringComparison.OrdinalIgnoreCase)
                || next.Equals(DataQualityColumns.ReplayedStatus, StringComparison.OrdinalIgnoreCase))
                return;
        }
        else if ((current.Equals(DataQualityColumns.ReplayedStatus, StringComparison.OrdinalIgnoreCase)
                  || current.Equals(DataQualityColumns.DiscardedStatus, StringComparison.OrdinalIgnoreCase))
                 && next.Equals(current, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        throw new ExecutionException($"Invalid data-quality disposition transition: {current} -> {next}.");
    }

    private static bool IsKnownDisposition(string status) =>
        status.Equals(DataQualityColumns.QuarantinedStatus, StringComparison.OrdinalIgnoreCase)
        || status.Equals(DataQualityColumns.ReleasedStatus, StringComparison.OrdinalIgnoreCase)
        || status.Equals(DataQualityColumns.ReplayingStatus, StringComparison.OrdinalIgnoreCase)
        || status.Equals(DataQualityColumns.ReplayedStatus, StringComparison.OrdinalIgnoreCase)
        || status.Equals(DataQualityColumns.DiscardedStatus, StringComparison.OrdinalIgnoreCase);

    private static string NormalizeStatus(object? value) =>
        value switch
        {
            null or DBNull => string.Empty,
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture)?.Trim() ?? string.Empty,
            _ => value.ToString()?.Trim() ?? string.Empty
        };
}

