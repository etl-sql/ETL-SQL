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
/// Handles the execution of MERGE statements, supporting complex matching logic (MATCHED, NOT MATCHED BY TARGET, NOT MATCHED BY SOURCE).
/// Supports remote SQL pushdown for MSSQL and in-memory heterogeneous merges.
/// </summary>
public class MergeStatementHandler : IStatementHandler
{
    private readonly ILogger _logger;
    public Type SupportedStatementType => typeof(MergeStatement);

    public MergeStatementHandler(ILogger logger)
    {
        _logger = logger;
    }

    /// <summary>Executes the MERGE statement, choosing between SQL pushdown or in-memory evaluation.</summary>
    public async Task Execute(Statement statement, IExecutionContext context)
    {
        var stmt = (MergeStatement)statement;
        WatermarkManager.Refuse("MERGE", stmt.TargetTable, stmt.SourceTable);


        string targetConnName = stmt.TargetTable.ConnectionName ?? stmt.TargetTable.TableName;
        _logger.Debug("Merging into {TargetConnName}", targetConnName);
        if (context.VarContext.TryGetView(targetConnName, out _))
            throw new ExecutionException($"View {targetConnName} is read-only and cannot be used as a MERGE target.");
        if (stmt.TargetTable.ConnectionName == null && targetConnName.StartsWith('#') && !context.DataContext.Connections.ContainsKey(targetConnName))
            throw new ExecutionException($"Unknown MERGE target '{targetConnName}'. Nothing has created it; check the spelling, or create it first.", null, stmt.Line, stmt.Column);
        context.LineageTracker.Record(stmt.TargetTable.FullyQualifiedName, stmt.GetSourceTables(), "MERGE", line: stmt.Line, column: stmt.Column);

        var targetSource = await context.ResolveDataSourceAsync(stmt.TargetTable);
        var sourceSource = await context.ResolveReadSourceAsync(stmt.SourceTable);

        if (targetSource == null) throw new ExecutionException($"Unknown target connection: {targetConnName}");
        if (sourceSource == null) throw new ExecutionException($"Unknown source connection: {stmt.SourceTable.ToSql()}");
        foreach (MergeActionClause clause in stmt.MatchedClauses.Concat<MergeActionClause>(stmt.NotMatchedClauses))
        {
            await InsertTarget.RequireColumnsAsync(clause.InsertColumns, targetSource, $"the INSERT of MERGE INTO {targetConnName}", stmt, context);
            await InsertTarget.RequireColumnsAsync(
                clause.UpdateAssignments?.Select(a => a.ColumnName).ToList(), targetSource, $"the UPDATE of MERGE INTO {targetConnName}", stmt, context);
        }
        if (stmt.Output != null) await OutputClauseHelper.ValidateNamesAsync(stmt.Output, context, await targetSource.GetColumnsAsync(context.CancellationToken));

        // Record column-level lineage for MERGE actions
        foreach (var clause in stmt.MatchedClauses)
        {
            if (clause.ActionType == MergeActionType.UPDATE)
            {
                foreach (var a in clause.UpdateAssignments!)
                {
                    var srcTables = a.Value.GetSourceTables().Select(stmt.ResolveLineageTable).ToList();
                    var srcCols = a.Value.GetSourceColumns();
                    var inherited = context.LineageTracker.InheritMetadata(srcTables, srcCols, out var derived);

                    context.LineageTracker.Record(
                        stmt.TargetTable.FullyQualifiedName,
                        srcTables,
                        "MERGE UPDATE",
                        targetColumn: a.ColumnName,
                        sourceColumns: srcCols,
                        metadata: inherited,
                        derivedFromDescriptions: derived,
                        line: a.Line,
                        column: a.Column);
                }
            }
        }
        foreach (var clause in stmt.NotMatchedClauses.Where(c => c.Option == MergeSourceOrTarget.Target))
        {
            if (clause.ActionType == MergeActionType.INSERT)
            {
                var targetCols = (await targetSource.GetColumnsAsync(context.CancellationToken)).ToList();
                var colNames = (clause.InsertColumns != null && clause.InsertColumns.Count > 0) ? clause.InsertColumns : targetCols;
                for (int i = 0; i < colNames.Count && i < clause.InsertValues!.Count; i++)
                {
                    var val = clause.InsertValues[i];
                    var srcTables = val.GetSourceTables().Select(stmt.ResolveLineageTable).ToList();
                    var srcCols = val.GetSourceColumns();
                    var inherited = context.LineageTracker.InheritMetadata(srcTables, srcCols, out var derived);

                    context.LineageTracker.Record(
                        stmt.TargetTable.FullyQualifiedName,
                        srcTables,
                        "MERGE INSERT",
                        targetColumn: colNames[i],
                        sourceColumns: srcCols,
                        metadata: inherited,
                        derivedFromDescriptions: derived,
                        line: val.Line,
                        column: val.Column);
                }
            }
        }

        // Strategy 1: the database runs the statement itself (same connection)
        if (targetSource is IDatabaseSource targetSql && sourceSource is IDatabaseSource sourceSql &&
            targetSql.Writes.Native.HasFlag(NativeChanges.Merge) && targetSql.Dialect == sourceSql.Dialect &&
            string.Equals(targetSql.Path, sourceSql.Path, StringComparison.OrdinalIgnoreCase)
            && CanSend(stmt, targetSql, context))
        {
            _logger.Debug("Strategy: Remote SQL MERGE Pushdown ({Dialect})", targetSql.Dialect);
            var compiled = context.CompileQuery(stmt, targetSql.SqlDialect);
            if (context.IsWhatIf)
            {
                WriteOutcomeTracker.RecordDryRun(context, stmt.TargetTable, null, "dry-run count not supported for pushed-down MERGE", stmt);
                _logger.WriteLine($"WHAT IF: Would execute remote SQL pushdown merge on {targetConnName}:\n{compiled.ToEscapedSql(targetSql.SqlDialect)}", ConsoleColor.Yellow);
            }
            else
            {
                long affected = 0;
                await foreach (var batch in MutationGuard.Statement(targetSql, () => targetSql.ExecuteRawSql(compiled.Sql, compiled.Parameters.Values)))
                {
                    if (batch.RowsAffected >= 0)
                    {
                        context.Telemetry.RowsProcessed += batch.RowsAffected;
                        affected += batch.RowsAffected;
                    }
                }
                // PO D-4 / V-33: pushed-down MERGE does not separate inserts from updates/deletes.
                WriteOutcomeTracker.RecordUnknown(
                    context, stmt.TargetTable, targetSql, affected,
                    "MERGE insert count not reported by the connector", stmt);
            }
            return;
        }

        // Strategy 2: In-Memory / Heterogeneous Merge
        _logger.Debug("Strategy: In-Memory Engine MERGE");
        await DestinationReplacement.CheckAsync(context, targetSource, WriteAction.Merge, stmt);
        await PerformInMemoryMerge(stmt, targetSource, sourceSource, context);
    }

    private static bool CanSend(MergeStatement stmt, IDatabaseSource database, IExecutionContext context)
    {
        OutputClauseHelper.RefuseInDatabase(stmt.Output, "MERGE", stmt.TargetTable, stmt);
        return PushdownEngine.CanSend(stmt, database, null, context);
    }

    /// <summary>Performs a row-by-row merge in memory when pushdown is not possible.</summary>
    /// <remarks>Optimized with O(S+T) hash-join for equality conditions.</remarks>
    private async Task PerformInMemoryMerge(MergeStatement stmt, IDataSource target, IDataSource source, IExecutionContext context)
    {
        // COMPAT_BREAK: 0.24 — a table without an alias was T or S (#464).
        var tAlias = stmt.TargetTable.Alias ?? stmt.TargetTable.TableName;
        var sAlias = stmt.SourceTable.Alias ?? stmt.SourceTable.TableName;
        // With one name for both, ON x.id = x.id compares a column with itself and every row matches.
        if (string.Equals(tAlias, sAlias, StringComparison.OrdinalIgnoreCase))
            throw new ExecutionException($"The target and the source of MERGE have the same name '{tAlias}'. Give each its own alias, such as AS t and AS s.", null, stmt.Line, stmt.Column);

        foreach (var clause in stmt.NotMatchedClauses.Where(c => c.ActionType == MergeActionType.INSERT))
        {
            var columns = clause.InsertColumns is { Count: > 0 } listed ? listed
                : OmittedColumns.Receiving(target, (await target.GetColumnsAsync(context.CancellationToken)).ToList(), clause.InsertValues!.Count);
            OmittedColumns.RequireSameCount(clause.InsertValues!.Count, columns.Count, $"MERGE INTO {stmt.TargetTable.TableName}", clause.InsertColumns is { Count: > 0 }, stmt);
        }

        using var mergeLease = context.MemoryArbiter.AcquireLease();
        var operatorBudget = (long)context.EffectiveOperatorMemoryGrantMB * 1024 * 1024;
        long retainedBytes = 0;
        TableSchema? targetSchema = null;
        var sourceRows = await ReadBoundedRows(source, "source");
        var baseline = new RewriteBaseline();
        await using var byRow = await DestinationReplacement.ByRowAsync(context, target);
        // A rewrite leaves out a misspelt column. By row, a system without fixed columns would add it.
        if (byRow != null)
            UpdateStatementHandler.EnsureKnownColumns("MERGE", stmt.TargetTable.TableName,
                stmt.MatchedClauses.SelectMany(clause => clause.UpdateAssignments ?? []).Concat(stmt.NotMatchedClauses.SelectMany(clause => clause.UpdateAssignments ?? [])), byRow.Columns);
        var keys = new Dictionary<Row, RowKey>(ReferenceEqualityComparer.Instance);
        var targetRows = byRow != null ? await ReadKeyedRows(byRow)
            : await ReadBoundedRows(target, "target", DestinationReplacement.ChecksRewrites(target) && !context.IsWhatIf ? baseline : null);
        // The rows of a temp table are read in place, and adding one to the new table can change it.
        if (target is InMemoryDataSource && !context.IsWhatIf)
        {
            targetRows = targetRows.Select(row => row.Clone()).ToList();
        }

        // Optimization: Detect equality conditions for O(S+T) join
        var (isEquality, targetCols, sourceCols) = TryExtractEqualityJoin(stmt.OnCondition, tAlias, sAlias);

        int processedCount = 0;
        var matchedTargetRows = new HashSet<Row>();
        // The new values of a target row, or null when it is deleted. They are applied after all rows are matched, so
        // that every source row is matched against the target as it was.
        var changes = new Dictionary<Row, ChangedRow>();
        var rowsToAdd = new List<Row>();
        var outputRows = new List<MergeOutputRow>();

        if (isEquality)
        {
            _logger.Debug("Optimizing merge with O(S+T) Hash Join on columns: [{Columns}]", string.Join(", ", targetCols!));
            // COMPAT_BREAK: 0.24 — the keys had to be exactly the same, so 'AB' was left out when 'ab' matched (#466).
            // Equal values have the same hash, and the ON condition decides about each row that has it.
            var targetIndex = new Dictionary<int, List<Row>>();
            foreach (var tr in targetRows)
            {
                var key = KeyHash(tr, targetCols!);
                if (!targetIndex.TryGetValue(key, out var list)) targetIndex[key] = list = new List<Row>();
                list.Add(tr);
            }

            foreach (var sRow in sourceRows)
            {
                var sKey = KeyHash(sRow, sourceCols!);
                var examined = new HashSet<Row>();
                var rowMatched = false;
                if (targetIndex.TryGetValue(sKey, out var tMatches))
                {
                    foreach (var tRow in tMatches)
                    {
                        examined.Add(tRow);
                        var combinedRow = CreateEvalRow(sRow, sAlias, tRow, tAlias);
                        if (await context.EvaluateCondition(stmt.OnCondition, combinedRow))
                        {
                            rowMatched = true;
                            matchedTargetRows.Add(tRow);
                            await HandleMatched(stmt, combinedRow, tRow, changes, outputRows, context, () => processedCount++);
                        }
                    }
                }

                // Some values are equal without the same hash, such as a TIME and its text. A miss here must not
                // become NOT MATCHED and insert a second row, so the other target rows are compared too.
                if (!rowMatched)
                {
                    foreach (var tRow in targetRows)
                    {
                        if (examined.Contains(tRow)) continue;
                        var combinedRow = CreateEvalRow(sRow, sAlias, tRow, tAlias);
                        if (!await context.EvaluateCondition(stmt.OnCondition, combinedRow)) continue;

                        rowMatched = true;
                        matchedTargetRows.Add(tRow);
                        await HandleMatched(stmt, combinedRow, tRow, changes, outputRows, context, () => processedCount++);
                    }
                }

                if (!rowMatched)
                {
                    await HandleNotMatched(stmt, sRow, sAlias, target, rowsToAdd, outputRows, context, () => processedCount++);
                }
            }
        }
        else
        {
            // Fallback: O(S*T) nested loop join
            foreach (var sRow in sourceRows)
            {
                bool rowMatched = false;
                foreach (var tRow in targetRows)
                {
                    var combinedRow = CreateEvalRow(sRow, sAlias, tRow, tAlias);
                    if (await context.EvaluateCondition(stmt.OnCondition, combinedRow))
                    {
                        rowMatched = true;
                        matchedTargetRows.Add(tRow);
                        await HandleMatched(stmt, combinedRow, tRow, changes, outputRows, context, () => processedCount++);
                    }
                }
                if (!rowMatched)
                {
                    await HandleNotMatched(stmt, sRow, sAlias, target, rowsToAdd, outputRows, context, () => processedCount++);
                }
            }
        }

        // Process Target Rows (NOT MATCHED BY SOURCE)
        foreach (var tRow in targetRows)
        {
            if (!matchedTargetRows.Contains(tRow))
            {
                var tEvalRow = CreateEvalRow(null, sAlias, tRow, tAlias);
                foreach (var clause in stmt.NotMatchedClauses.Where(c => c.Option == MergeSourceOrTarget.Source))
                {
                    if (clause.Condition == null || await context.EvaluateCondition(clause.Condition, tEvalRow))
                    {
                        if (clause.ActionType == MergeActionType.DELETE)
                        {
                            changes.Add(tRow, ChangedRow.Deleted);
                            outputRows.Add(new MergeOutputRow(null, tRow, "DELETE"));
                        }
                        else if (clause.ActionType == MergeActionType.UPDATE)
                        {
                            var newRow = await Updated(clause.UpdateAssignments!, tRow, tEvalRow, context);
                            changes.Add(tRow, new ChangedRow(newRow, clause.UpdateAssignments!));
                            outputRows.Add(new MergeOutputRow(newRow.Clone(), tRow.Clone(), "UPDATE"));
                        }
                        processedCount++;
                        break;
                    }
                }
            }
        }

        // Apply Mutations
        if (context.IsWhatIf)
        {
            WriteOutcomeTracker.RecordDryRun(context, stmt.TargetTable, rowsToAdd.Count, statement: stmt);
            _logger.WriteLine($"WHAT IF: Would perform in-memory merge on {target.GetType().Name}. Actions: {processedCount}.", ConsoleColor.Yellow);
        }
        else
        {
            // PO D-4: initial ROWS_WRITTEN counts inserted rows only (rowsToAdd.Count), not updates or deletes.
            using var writeScope = WriteOutcomeTracker.BeginTargetWrite(context, stmt.TargetTable, target, stmt);
            try
            {
                if (byRow != null) await ApplyByRowAsync(byRow);
                else await RewriteAsync();
                WriteOutcomeTracker.Complete(writeScope, rowsToAdd.Count, target, context);
            }
            catch (Exception ex)
            {
                writeScope.Fail(rowsToAdd.Count, ex.Message);
                throw;
            }
        }

        context.Telemetry.RowsProcessed += processedCount;

        if (!context.IsWhatIf && stmt.Output != null && outputRows.Count > 0)
        {
            await OutputClauseHelper.ProcessAsync(stmt.Output, context, outputRows.Select(r => (r.Deleted, r.Inserted, (string?)r.Action)));
        }

        async Task RewriteAsync()
        {
            var finalRows = targetRows.Select(row => changes.TryGetValue(row, out var changed) ? changed.New : row).OfType<Row>().Concat(rowsToAdd);

            _logger.Debug("Finalizing MERGE by overwriting {TargetType}", target.GetType().Name);
            var finalBatch = await CreateDataTable(finalRows, await target.GetColumnsAsync(context.CancellationToken));
            // MERGE sets any value, so a column keeps its declared type only if all its values still have it.
            for (var i = 0; i < finalBatch.Schema.ColumnCount; i++)
                if (targetSchema?.TypeOf(finalBatch.Schema.GetName(i)) is { } type && finalBatch.Rows.All(row => type.Holds(row[i])))
                    finalBatch.Schema.SetType(i, type);
            await DestinationReplacement.RewriteAsync(
                context, stmt.TargetTable.ConnectionName ?? stmt.TargetTable.TableName, target, stmt.TargetTable, baseline, new[] { finalBatch }.ToAsyncEnumerable());
        }

        async Task ApplyByRowAsync(RowChangeList list)
        {
            foreach (var (row, changed) in changes)
            {
                if (changed.New == null) await list.DeleteAsync(keys[row]);
                else await list.UpdateAsync(keys[row], changed.Set.Select(assignment => assignment.ColumnName), changed.New);
            }
            foreach (var row in rowsToAdd) await list.InsertAsync(row);
            await list.ApplyAsync();
        }

        async Task<List<Row>> ReadKeyedRows(RowChangeList list)
        {
            var rows = new List<Row>();
            await foreach (var batch in list.ReadAsync())
            {
                Retain(batch.Rows.Rows, "target", rows);
                for (var i = 0; i < batch.Keys.Count; i++) keys.Add(batch.Rows.Rows[i], batch.Keys[i]);
            }
            return rows;
        }

        async Task<List<Row>> ReadBoundedRows(IDataSource dataSource, string side, RewriteBaseline? observer = null)
        {
            var rows = new List<Row>();
            await foreach (var batch in dataSource.ReadBatches(context.EffectiveBatchSize))
            {
                observer?.Add(batch);
                if (side == "target" && batch.Schema.ColumnCount > 0) targetSchema ??= batch.Schema.CopyColumns();
                Retain(batch.Rows, side, rows);
            }
            return rows;
        }

        void Retain(List<Row> read, string side, List<Row> rows)
        {
            foreach (var row in read)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                // MERGE retains both inputs, hash buckets, match/delete sets, inserted rows,
                // optional before/after OUTPUT clones, and a final rewrite batch. Reserve a
                // conservative multiple before retaining each row so growth remains bounded.
                var rowBudget = checked(256L + row.EstimateHeapBytes() * 6L);
                var prospective = checked(retainedBytes + rowBudget);
                if (operatorBudget > 0 && prospective > operatorBudget
                    || mergeLease.RegisterAndCheckSpill(prospective))
                    throw new ExecutionException(
                        $"Engine MERGE exceeded its bounded memory grant while retaining the {side} input " +
                        $"({retainedBytes:N0} bytes reserved). Increase Engine:OperatorMemoryGrantMB, " +
                        "reduce the merge scope, or use same-database MSSQL pushdown.");
                retainedBytes = prospective;
                rows.Add(row);
            }
        }
    }

    /// <summary>The new row, or null when it is deleted, and what the statement sets in it.</summary>
    private sealed record ChangedRow(Row? New, IReadOnlyList<Assignment> Set)
    {
        public static readonly ChangedRow Deleted = new(null, []);
    }

    private async Task HandleMatched(MergeStatement stmt, Row combinedRow, Row tRow, Dictionary<Row, ChangedRow> changes, List<MergeOutputRow> outputRows, IExecutionContext context, Action onAction)
    {
        foreach (var clause in stmt.MatchedClauses)
        {
            if (clause.Condition == null || await context.EvaluateCondition(clause.Condition, combinedRow))
            {
                // COMPAT_BREAK: 0.24 — the last source row used to win, so the result depended on their order (#377).
                if (changes.ContainsKey(tRow))
                    throw new ExecutionException(
                        "MERGE would change the same target row more than once, because several source rows match it. " +
                        "Make the source rows unique for the ON condition, for example with QUALIFY ROW_NUMBER() OVER (...) = 1.");

                if (clause.ActionType == MergeActionType.UPDATE)
                {
                    var newRow = await Updated(clause.UpdateAssignments!, tRow, combinedRow, context);
                    changes.Add(tRow, new ChangedRow(newRow, clause.UpdateAssignments!));
                    outputRows.Add(new MergeOutputRow(newRow.Clone(), tRow.Clone(), "UPDATE"));
                }
                else if (clause.ActionType == MergeActionType.DELETE)
                {
                    changes.Add(tRow, ChangedRow.Deleted);
                    outputRows.Add(new MergeOutputRow(null, tRow, "DELETE"));
                }
                onAction();
                break;
            }
        }
    }

    private static async Task<Row> Updated(IEnumerable<Assignment> assignments, Row row, Row evaluationRow, IExecutionContext context)
    {
        var updated = row.Clone();
        foreach (var assignment in assignments)
            updated[assignment.ColumnName] = await context.EvaluateOperand(assignment.Value, evaluationRow);
        return updated;
    }

    private async Task HandleNotMatched(MergeStatement stmt, Row sRow, string sAlias, IDataSource target, List<Row> rowsToAdd, List<MergeOutputRow> outputRows, IExecutionContext context, Action onAction)
    {
        var sEvalRow = CreateEvalRow(sRow, sAlias);
        foreach (var clause in stmt.NotMatchedClauses.Where(c => c.Option == MergeSourceOrTarget.Target))
        {
            if (clause.Condition == null || await context.EvaluateCondition(clause.Condition, sEvalRow))
            {
                var newRow = new Row();
                var targetCols = (await target.GetColumnsAsync(context.CancellationToken)).ToList();
                var colNames = (clause.InsertColumns != null && clause.InsertColumns.Count > 0) ? clause.InsertColumns : targetCols;
                var given = clause.InsertColumns is { Count: > 0 } ? colNames : OmittedColumns.Receiving(target, colNames, clause.InsertValues!.Count);
                for (int i = 0; i < given.Count; i++)
                    newRow[given[i]] = await context.EvaluateOperand(clause.InsertValues![i], sEvalRow);
                if (OmittedColumns.Of(target, given) is { } omitted) await omitted.FillAsync(newRow, context);

                rowsToAdd.Add(newRow);
                outputRows.Add(new MergeOutputRow(newRow.Clone(), null, "INSERT"));
                onAction();
                break;
            }
        }
    }


    private static int KeyHash(Row row, List<string> columns)
    {
        var hash = new HashCode();
        foreach (var column in columns) hash.Add(CanonicalEqualityComparer.Instance.GetHashCode(row[column]));
        return hash.ToHashCode();
    }

    private record MergeOutputRow(Row? Inserted, Row? Deleted, string Action);

    private (bool isEquality, List<string>? targetCols, List<string>? sourceCols) TryExtractEqualityJoin(Expression onCondition, string tAlias, string sAlias)
    {
        var targetCols = new List<string>();
        var sourceCols = new List<string>();

        // Flatten AND conditions
        var parts = new List<Expression>();
        void Flatten(Expression e)
        {
            if (e is BinaryExpression b && b.Operator == TokenType.AND) { Flatten(b.Left); Flatten(b.Right); }
            else parts.Add(e);
        }
        Flatten(onCondition);

        foreach (var part in parts)
        {
            if (part is BinaryExpression b && b.Operator == TokenType.EQUALS)
            {
                if (b.Left is IdentifierExpression idL && b.Right is IdentifierExpression idR)
                {
                    var (isTL, colL) = AnalyzeIdentifier(idL, tAlias, sAlias);
                    var (isTR, colR) = AnalyzeIdentifier(idR, tAlias, sAlias);

                    if (isTL && !isTR && colL != null && colR != null) { targetCols.Add(colL); sourceCols.Add(colR); }
                    else if (!isTL && isTR && colL != null && colR != null) { targetCols.Add(colR); sourceCols.Add(colL); }
                    else return (false, null, null);
                }
                else return (false, null, null);
            }
            else return (false, null, null);
        }

        return targetCols.Count > 0 ? (true, targetCols, sourceCols) : (false, null, null);
    }

    private (bool isTarget, string? column) AnalyzeIdentifier(IdentifierExpression id, string tAlias, string sAlias)
    {
        var parts = id.Name.Split('.');
        if (parts.Length == 1) return (false, parts[0]); // Unqualified assumed source or ambiguous
        if (parts[0].Equals(tAlias, StringComparison.OrdinalIgnoreCase)) return (true, parts[1]);
        if (parts[0].Equals(sAlias, StringComparison.OrdinalIgnoreCase)) return (false, parts[1]);
        return (false, null);
    }

    /// <summary>Creates a composite row for evaluating merge conditions, with source and target aliases.</summary>
    private Row CreateEvalRow(Row? sRow, string sAlias, Row? tRow = null, string? tAlias = null)
    {
        var eval = new Row();
        if (sRow != null)
        {
            foreach (var kv in sRow.Columns)
            {
                eval[kv.Key] = kv.Value;
                eval[$"{sAlias}.{kv.Key}"] = kv.Value;
            }
        }
        if (tRow != null && tAlias != null)
        {
            foreach (var kv in tRow.Columns)
            {
                // Target overwrites source for unqualified names if conflict, 
                // but qualified names stay distinct.
                eval[kv.Key] = kv.Value;
                eval[$"{tAlias}.{kv.Key}"] = kv.Value;
            }
        }
        return eval;
    }

    /// <summary>Helper to create a DataTable from a list of rows and column names.</summary>
    private async Task<DataTable> CreateDataTable(IEnumerable<Row> rows, IEnumerable<string> columns)
    {
        var dt = new DataTable();
        dt.SetColumns(columns);
        foreach (var r in rows) await dt.AddRowAsync(r);
        return dt;
    }
}

