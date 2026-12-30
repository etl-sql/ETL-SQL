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
        WatermarkManager.Refuse("UPDATE", [stmt.TargetTable, stmt.FromTable, .. (stmt.Joins ?? []).Select(join => join.Table)]);

        string connName = stmt.TargetTable.ConnectionName ?? stmt.TargetTable.TableName;
        _logger.Debug("Updating {ConnName}", connName);
        if (context.VarContext.TryGetView(connName, out _))
            throw new ExecutionException($"View {connName} is read-only and cannot be used as an UPDATE target.");
        context.Connections.TryGetValue(connName, out var connection);
        // GitHub #188, amendment 11: no UPDATE runs on SQLite, natively or through the engine's
        // whole-table rewrite. Refused before the target is resolved, WHAT_IF included.
        if (connection != null && SqliteExecutionProfile.Applies(connection)) SqliteExecutionProfile.RefuseMutation(stmt, connName, context);
        // COMPAT_BREAK: 0.24.0 — these clauses were ignored, so the update changed every row that WHERE allowed (#368).
        if (stmt.FromTable != null || stmt.Joins is { Count: > 0 })
            throw new ExecutionException(
                "UPDATE does not support FROM or JOIN. Use MERGE to update a table from another one.", null, stmt.Line, stmt.Column);
        // After the check above: in UPDATE t ... FROM #orders t, the target is an alias.
        if (connection == null) throw new ExecutionException($"Unknown connection: {connName}");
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
            OutputClauseHelper.RefuseInDatabase(stmt.Output, "UPDATE", stmt.TargetTable, stmt);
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
            await DestinationReplacement.CheckAsync(context, connection, WriteAction.UpdateAndDelete, stmt);

            // A row accepts any column name, so SET on a misspelt column added that column to the
            // updated rows and the statement succeeded.
            await using var changes = await DestinationReplacement.ByRowAsync(context, connection);
            EnsureKnownColumns("UPDATE", connName, stmt.Assignments, changes?.Columns ?? await connection.GetColumnsAsync(context.CancellationToken));

            if (context.IsWhatIf)
            {
                _logger.WriteLine($"WHAT IF: Would update rows in {connName} via engine-side streaming.", ConsoleColor.Yellow);
                return;
            }

            if (connection is AppendOnlyColumnDataSource columnar && stmt.Output == null && !touchesDataQualityColumns
                && stmt.Assignments.All(a => ReadsOnlyItsRow(a.Value, context)))
            {
                var nativeUpdated = await columnar.UpdateWhereAsync(
                    stmt.WhereClause,
                    context.CaseSensitiveComparison,
                    async row =>
                    {
                        Assign(row, stmt.Assignments, await ValuesOf(stmt.Assignments, row, context));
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

            int updatedCount = 0;
            var rowInfos = new List<(Row? Before, Row? After, string? Action)>();

            // Changes the row in place, if it matches.
            async Task<bool> UpdateRowAsync(Row row)
            {
                if (stmt.WhereClause != null && !await context.EvaluateCondition(stmt.WhereClause, row)) return false;
                var before = stmt.Output != null ? row.Clone() : null;
                if (dataQualityStatusAssignment != null)
                {
                    var nextStatus = await context.EvaluateOperand(dataQualityStatusAssignment.Value, row);
                    ValidateDataQualityStatusTransition(row[DataQualityColumns.Status], nextStatus);
                }

                Assign(row, stmt.Assignments, await ValuesOf(stmt.Assignments, row, context));
                if (stmt.Output != null) rowInfos.Add((before, row.Clone(), "UPDATE"));
                updatedCount++;
                return true;
            }

            // A new value need not have the type that the old one was read with.
            void ForgetTypes(DataTable batch)
            {
                foreach (var name in stmt.Assignments.Select(assignment => assignment.ColumnName))
                    if (batch.Schema.GetIndex(name) is >= 0 and var index) batch.Schema.SetType(index, null);
            }

            async Task RewriteAsync()
            {
                var baseline = new RewriteBaseline();
                var batches = connection.ReadBatches(context.EffectiveBatchSize);
                if (DestinationReplacement.ChecksRewrites(connection)) batches = baseline.Observe(batches, context.CancellationToken);
                var materialized = new List<DataTable>();
                await foreach (var batch in batches)
                {
                    // The rows of a temp table are read in place. A subquery on it must see them unchanged.
                    var result = connection is InMemoryDataSource ? batch.Clone() : batch;
                    if (connection is not InMemoryDataSource) ForgetTypes(result); // a temp table checks that itself
                    foreach (var row in result.Rows) await UpdateRowAsync(row);
                    materialized.Add(result);
                }

                await DestinationReplacement.RewriteAsync(
                    context, connName, connection, stmt.TargetTable, baseline, materialized.ToAsyncEnumerable());
            }

            if (changes != null)
            {
                await foreach (var batch in changes.ReadAsync())
                {
                    ForgetTypes(batch.Rows);
                    for (var i = 0; i < batch.Keys.Count; i++)
                        if (await UpdateRowAsync(batch.Rows.Rows[i]))
                            await changes.UpdateAsync(batch.Keys[i], stmt.Assignments.Select(a => a.ColumnName), batch.Rows.Rows[i]);
                }
                await changes.ApplyAsync();
            }
            else await RewriteAsync();

            if (stmt.Output != null)
            {
                await OutputClauseHelper.ProcessAsync(stmt.Output, context, rowInfos);
            }

            context.IncrementOperationCount(OperationType.EngineInternal, count: updatedCount);
            context.Telemetry.RowsProcessed += updatedCount;

            if (context.IsVerbose) _logger.WriteLine($"Finished updating {updatedCount} rows in {connName}");
        }
    }

    /// <summary>The new values of a row. All are computed before any is assigned, so <c>SET a = b, b = a</c> swaps them.</summary>
    private static async ValueTask<object?[]> ValuesOf(List<Assignment> assignments, Row row, IExecutionContext context)
    {
        var values = new object?[assignments.Count];
        for (var i = 0; i < values.Length; i++) values[i] = await context.EvaluateOperand(assignments[i].Value, row);
        return values;
    }

    /// <summary>
    /// Whether a value needs nothing but the row it is for. A column-stored table is locked while it is updated, so a
    /// subquery or a user function that reads the table would wait for it without end (#370).
    /// </summary>
    private static bool ReadsOnlyItsRow(Expression? value, IExecutionContext context)
    {
        bool Own(Expression? part) => ReadsOnlyItsRow(part, context);
        return value switch
        {
            null or LiteralExpression or IdentifierExpression or VariableExpression or ParameterExpression => true,
            UnaryExpression unary => Own(unary.Expression),
            BinaryExpression binary => Own(binary.Left) && Own(binary.Right),
            MemberAccessExpression member => Own(member.Expression),
            ListExpression list => list.Items.All(Own),
            IsNullExpression isNull => Own(isNull.Expression),
            IsDistinctFromExpression distinct => Own(distinct.Left) && Own(distinct.Right),
            InExpression { Subquery: null } inList => Own(inList.Left) && Own(inList.Right),
            BetweenExpression between => Own(between.Left) && Own(between.Start) && Own(between.End),
            LikeExpression like => Own(like.Left) && Own(like.Pattern) && Own(like.EscapeChar),
            AtTimeZoneExpression zone => Own(zone.Left) && Own(zone.TimeZone),
            CaseExpression choice => Own(choice.InputExpression) && Own(choice.ElseResult)
                && choice.WhenClauses.All(when => Own(when.Condition) && Own(when.Result)),
            FunctionCallExpression call => !context.TryGetFunction(call.FunctionName, out _) && call.Arguments.All(Own),
            _ => false
        };
    }

    internal static void EnsureKnownColumns(string statement, string table, IEnumerable<Assignment> assignments, IEnumerable<string> columns)
    {
        var known = new HashSet<string>(columns, StringComparer.OrdinalIgnoreCase);
        if (known.Count == 0) return;
        var unknown = assignments.FirstOrDefault(a => !known.Contains(a.ColumnName) && !DataQualityColumns.IsDataQualityColumn(a.ColumnName));
        if (unknown != null)
            throw new ExecutionException($"Unknown column '{unknown.ColumnName}' in {statement} of {table}. Known columns: {string.Join(", ", known)}.");
    }

    private static void Assign(Row row, List<Assignment> assignments, object?[] values)
    {
        for (var i = 0; i < values.Length; i++) row[assignments[i].ColumnName] = values[i];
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

