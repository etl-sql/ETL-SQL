using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Execution;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Core.Parser;
using ETL_SQL.Core.Planning;
using ETL_SQL.Core.Quality;
using ETL_SQL.Data;
using ETL_SQL.Engine.Engines;
using ETL_SQL.Engine.Services;

namespace ETL_SQL.Engine.Handlers;
/// <summary>
/// Handles the execution of SELECT statements, including CTEs, joins, aggregates, and window functions.
/// Supports both streaming and multi-pass (buffered) execution strategies.
/// </summary>
public class SelectStatementHandler(ILogger logger) : IStatementHandler
{
    private readonly ILogger _logger = logger;
    private readonly CteManager _cteManager = new(logger);
    private readonly PushdownEngine _pushdownEngine = new(logger);
    private readonly ResultProcessor _resultProcessor = new(logger);

    public Type SupportedStatementType => typeof(SelectStatement);



    /// <summary>
    /// Executes a SELECT statement, handling pushdown to remote sources or local evaluation.
    /// </summary>
    public async Task Execute(Statement statement, IExecutionContext context)
    {
        _logger.Info($"[SELECT] Executing SelectStatement. Session: {context.SessionId}");

        WatermarkConfig? wmConfig = null;
        if (statement is SelectStatement selInitial && await WatermarkManager.ReadConfigAsync(selInitial, context) is { } initialConfig)
        {
            wmConfig = initialConfig;
            var currentWm = await WatermarkManager.GetCurrentWatermarkAsync(wmConfig, context, selInitial.FromTable);
            statement = WatermarkManager.InjectWatermarkFilter(selInitial, wmConfig, currentWm);
        }

        if (SelectAssignment.TryRead(statement, context, out var assigned, out var variables))
        {
            await SelectColumnBinder.ValidateAsync((SelectStatement)assigned, context);
            var values = EvaluateQuery(assigned, context);
            if (context.GetForClause(assigned) is { } format) values = context.EvaluateForClause(values, format);
            await SelectAssignment.RunAsync((SelectStatement)statement, values, variables, context);
            return;
        }

        if (statement is SelectStatement selBind)
            await SelectColumnBinder.ValidateAsync(selBind, context);

        // 1. Handle Pushdown (Optimization: Push simple queries to DB)
        // GROUP BY ALL / ORDER BY ALL / star modifiers are resolved locally in EvaluateSelect;
        // skip the early raw-statement pushdown for them.
        if (statement is SelectStatement selPush && selPush.IntoTable == null
            && selPush.Ctes is not { Count: > 0 }
            && !selPush.GroupByAll && !selPush.OrderByAll && selPush.Sample == null
            && !selPush.Columns.Any(c => c.Expression is StarExpression)
            && !HasDataQualityRules(selPush))
        {
            if (await _pushdownEngine.PlanAsync(selPush, context) is { Connection: { } connName, Query: { } compiled })
            {
                RecordSqlPushdownAccepted(context, "select.sql-pushdown", connName);
                var result = await _pushdownEngine.ExecutePushdown(compiled, connName, context);
                if (wmConfig != null)
                {
                    static async IAsyncEnumerable<DataTable> AsStream(DataTable dt) { yield return dt; }
                    var wmStream = WatermarkManager.TrackWatermarkStream(AsStream(result), wmConfig, context, _logger);
                    await foreach (var _ in wmStream) { }
                }
                context.LastResult = result;
                context.LastResultSets.Add(result);
                context.OnResultSet?.Invoke(result);
                return;
            }
        }

        var intoTable = context.GetIntoTable(statement);
        var forClause = context.GetForClause(statement);

        // 2. Handle SELECT INTO (Extract -> Stage -> Load)
        if (intoTable != null)
        {
            var intoName = intoTable.ConnectionName ?? intoTable.TableName;
            if (context.VarContext.TryGetView(intoName, out _))
                throw new ExecutionException($"View {intoName} is read-only and cannot be used as a SELECT INTO target.");
            QueryMetadataHelper.RequireUniqueWrittenNames(statement, intoTable.TableName);

            // #181: every file the query reads is acquired before the destination is created or
            // emptied, so a missing, directory or locked source fails with the destination untouched.
            EnsureFileSourcesReadable(statement, context);

            var createdHere = !context.Connections.ContainsKey(intoName);
            var destination = await DestinationReplacement.ResolveTargetAsync(context, intoTable);

            // #234 C-5: a preview runs the destination checks, then stops before the destination is emptied or
            // written, and removes a temp table it created only to resolve the destination.
            if (context.IsWhatIf)
            {
                SqliteExecutionProfile.EnsureSelectIntoAllowed(statement, intoTable, destination, context);
                await DestinationReplacement.StopForWhatIfAsync(context, intoName, createdHere);
                WriteOutcomeTracker.RecordDryRun(context, intoTable, null, "dry-run row count not computed for SELECT INTO", statement);
                context.Logger.Info($"WHAT IF: Would replace {intoTable.TableName} with the query result.");
                return;
            }

            try
            {
                await SelectIntoAsync(statement, intoTable, destination, forClause, wmConfig, context);
            }
            catch
            {
                // A temp table this statement created must not outlive its failure: EXPECT SCHEMA
                // would otherwise find an empty table with the query's columns and pass.
                if (createdHere && DestinationReplacement.IsTempTable(destination)
                    && context.Connections.TryGetValue(intoName, out var registered) && ReferenceEquals(registered, destination))
                {
                    context.Connections.Remove(intoName);
                    try { await destination.DisposeAsync(); }
                    catch (Exception disposeError) { _logger.Debug("[SELECT INTO] Disposing failed target {Target}: {Message}", intoName, disposeError.Message); }
                }
                throw;
            }
        }
        // 3. Handle Standard SELECT (Extract -> Display)
        else
        {
            var batches = EvaluateQuery(statement, context);
            if (forClause != null) batches = context.EvaluateForClause(batches, forClause);
            await _resultProcessor.ProcessStream(batches, context, forClause != null);
        }
    }

    /// <summary>
    /// #181: fails before any destination is touched when a file the statement reads cannot be
    /// acquired. Reading still fails closed on its own; this only moves the failure ahead of
    /// destination preparation.
    /// </summary>
    internal static void EnsureFileSourcesReadable(Statement statement, IExecutionContext context)
    {
        foreach (var name in statement.GetSourceTables())
        {
            var connectionName = name.Split('.')[0];
            if (!context.Connections.TryGetValue(connectionName, out var source) && context is Evaluator { IsWhatIf: true } ev)
                ev.PreviewConnections.TryGetValue(connectionName, out source);
            if (source is IFileBackedDataSource file)
                file.EnsureReadable();
        }
    }

    private async Task SelectIntoAsync(
        Statement statement, TableReference intoTable, IDataSource destination, ForClause? forClause,
        WatermarkConfig? wmConfig, IExecutionContext context)
    {
        {
            // GitHub #188, amendment 11 §5: the destination is emptied before the query ends, so a SELECT
            // INTO a persistent destination from a query that reads SQLite is refused here, untouched.
            SqliteExecutionProfile.EnsureSelectIntoAllowed(statement, intoTable, destination, context);

            // #181, #259: staged file targets and temp tables are not emptied first.
            // Temp tables write into an unregistered empty copy and swap only on success.
            var keepsQueryColumns = DestinationReplacement.ContractOf(destination).KeepsQueryColumns;
            var singleWrite = DestinationReplacement.RequiresSingleWrite(destination);
            var tempReplace = DestinationReplacement.IsTempTable(destination);
            var writeTarget = tempReplace ? DestinationReplacement.CreateEmptyCopy(destination) : destination;
            var swapped = false;
            using var writeScope = WriteOutcomeTracker.BeginTargetWrite(context, intoTable, destination, statement);
            try
            {
                // Import DB catalog metadata first so source comments inherit onto derived columns.
                await context.EnsureCatalogMetadataImportedAsync(statement.GetSourceTables());
                new LineageManager(context.LineageTracker).RecordSelectIntoLineage(statement, intoTable, context);

                IAsyncEnumerable<DataTable> batches;
                var plan = statement is SelectStatement selectQuery && !HasDataQualityRules(selectQuery)
                    ? await _pushdownEngine.PlanAsync(selectQuery with { IntoTable = null }, context) : default;
                if (plan is { Connection: { } connName, Query: { } compiled })
                {
                    RecordSqlPushdownAccepted(context, "select-into.sql-pushdown", connName);
                    batches = _pushdownEngine.ExecuteStreamingPushdown(compiled, (SelectStatement)statement, connName, context, intoTable.TableName);
                    if (wmConfig != null)
                        batches = WatermarkManager.TrackWatermarkStream(batches, wmConfig, context, _logger);
                }
                else
                {
                    if (statement is SelectStatement fallbackSelect)
                        RecordSqlPushdownFallbackIfRemote(context, "select-into.sql-pushdown", fallbackSelect, plan.KeptBy);
                    batches = EvaluateQuery(statement, context);
                }

                // A staged replacement takes the query's columns, as truncating first did: the existing file's columns
                // belong to the contents being replaced and must not reshape the new rows (#181 review F-1).
                if (!keepsQueryColumns)
                {
                    var targetCols = (await destination.GetColumnsAsync(context.CancellationToken)).ToList();
                    if (targetCols.Count > 0)
                        batches = context.AlignColumns(
                            QueryMetadataHelper.RequirePlaceForEachColumn(batches, targetCols, intoTable.TableName, statement), targetCols);
                }
                if (forClause != null) batches = context.EvaluateForClause(batches, forClause);

                var boundBatches = DestinationReplacement.CheckTypesAsync(context, destination, context.InterceptProgress(batches), intoTable);
                long totalRows = 0;
                async IAsyncEnumerable<DataTable> CountBatches(IAsyncEnumerable<DataTable> source)
                {
                    // Sink-side metrics: row count always, per-column null counts only for columns an
                    // ASSERT JOB NULL_PERCENT predicate registered (zero predicates â‡’ zero per-cell work).
                    // Resolve each tracked column's recorder once. Everything except the per-cell
                    // Record call is loop-invariant, so it stays out of the row loop â€” this runs for
                    // every row of every sink write when an ASSERT JOB names a column.
                    var trackedColumns = context.DataQuality.TracksColumnMetrics
                        ? context.DataQuality.ColumnMetricRegistrations
                            .Select(r => r.ColumnName)
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .Select(column => (Column: column,
                                Recorder: context.DataQuality.ResolveRecorder(intoTable.TableName, column)))
                            .Where(t => t.Recorder != null)
                            .ToList()
                        : null;
                    var sinkRecorded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    await foreach (var batch in source)
                    {
                        if (tempReplace && totalRows == 0 && batch.Schema != null && writeTarget is InMemoryDataSource { SourceAliases: null } memory)
                            memory.SourceAliases = OrdinalAliases(statement, batch.Schema, context);
                        totalRows += batch.Rows.Count;
                        if (trackedColumns is { Count: > 0 })
                        {
                            foreach (var (column, recorder) in trackedColumns)
                            {
                                if (batch.Schema?.GetIndex(column) is not >= 0) continue;
                                if (sinkRecorded.Add(column)) recorder!.MarkSinkSeen();

                                bool needsValue = recorder!.NeedsValue;
                                foreach (var row in batch.Rows)
                                {
                                    var cell = row[column];
                                    recorder.Record(cell is null or DBNull, needsValue ? cell : null);
                                }
                            }
                        }
                        yield return batch;
                    }
                }

                if (writeTarget is InMemoryDataSource rowStore)
                {
                    if (tempReplace) rowStore.SourceAliases = StarSource.DirectoryAliases(statement, context);

                    // COMPAT_BREAK: 0.24 — a row-store temp table used to take a protected value and keep it masked (#321).
                    await MutationGuard.WriteOwnedBatches(rowStore, CountBatches(boundBatches), append: true, context.CancellationToken);
                }
                else if (singleWrite)
                    await DestinationReplacement.WriteWholeAsync(context, writeTarget, context.Buffer(CountBatches(boundBatches)), context.CancellationToken);
                else
                {
                    // The first rows show whether the columns fit, so a refusal leaves the destination as it was.
                    var rows = CountBatches(boundBatches).GetAsyncEnumerator(context.CancellationToken);
                    await using (rows)
                    {
                        var hasRows = await rows.MoveNextAsync();
                        await MutationGuard.TruncateAsync(destination);
                        async IAsyncEnumerable<DataTable> FromFirst()
                        {
                            for (; hasRows; hasRows = await rows.MoveNextAsync()) yield return rows.Current;
                        }
                        await MutationGuard.WriteBatches(writeTarget, context.Buffer(FromFirst()), append: true);
                    }
                }

                if (tempReplace)
                {
                    context.CancellationToken.ThrowIfCancellationRequested();
                    await DestinationReplacement.SwapTempTableAsync(context, intoTable.TableName, destination, writeTarget);
                    swapped = true;
                }
                WriteOutcomeTracker.Complete(writeScope, totalRows, destination, context);
                RecordSelectIntoCompletion(intoTable, context, totalRows);
            }
            catch (Exception ex)
            {
                writeScope.Fail(0, ex.Message);
                if (tempReplace && !swapped)
                {
                    try { await writeTarget.DisposeAsync(); }
                    catch (Exception disposeError) { _logger.Debug("[SELECT INTO] Disposing failed temp copy for {Target}: {Message}", intoTable, disposeError.Message); }
                }
                throw;
            }
        }
    }


    /// <summary>Evaluates a query statement and returns a stream of row batches.</summary>
    public async IAsyncEnumerable<DataTable> EvaluateQuery(Statement query, IExecutionContext context)
    {
        ETL_SQL.Core.Common.StackGuard.Check();
        using var pipelineCursorScope = PipelineCursorScope.EnterDeferred();
        // The CTEs live only while this query is read: the scope restores what their names meant before.
        CteScope? cteScope = null;
        if (query.Ctes != null && query.Ctes.Count > 0) cteScope = await _cteManager.RegisterCtes(query.Ctes, context);

        try
        {
            if (query is SelectStatement select)
            {
                await foreach (var batch in EvaluateSelect(select, context)) yield return batch;
            }
            else if (query is SetOperationStatement setOp)
            {
                var setEngine = new SetOperationEngine(context, _logger);
                var batches = setEngine.ApplySetOperation(setOp);
                if (setOp.Tail != null) batches = ApplyTail(setOp, batches, context, _logger);
                await foreach (var batch in batches) yield return batch;
            }
        }
        finally
        {
            if (cteScope != null) await cteScope.DisposeAsync();
        }
    }


    /// <summary>Sorts and limits the whole result of a set operation (#364).</summary>
    internal static async IAsyncEnumerable<DataTable> ApplyTail(
        SetOperationStatement query, IAsyncEnumerable<DataTable> batches, IExecutionContext context, ILogger logger)
    {
        var tail = query.Tail!;
        await using var enumerator = batches.GetAsyncEnumerator(context.CancellationToken);
        if (!await enumerator.MoveNextAsync()) yield break;
        var first = enumerator.Current;
        var names = first.ColumnNames.ToList();
        var columns = names.Select(name => new SelectColumn(new IdentifierExpression(name), name)).ToList();
        var orderBy = tail.OrderByAll
            ? names.Select(name => new OrderByClause(new IdentifierExpression(name), tail.OrderByAllDescending)).ToList()
            : tail.OrderBy?.Select(item => item.On(ColumnAt(item.Expression))).ToList();

        var statement = new SelectStatement(columns, null, new TableReference("__set_result"), [], null, orderBy: orderBy)
        {
            LimitCount = tail.LimitCount,
            Offset = tail.Offset,
            WithTies = tail.WithTies,
        };
        var output = new SelectExecutionEngine(context, logger).ExecuteHeavyPipeline(
            statement, new StreamingQueryEngine(context, logger).ReplayBatches(first, enumerator), columns, names, names);
        var types = Enumerable.Range(0, names.Count).Select(first.Schema.TypeAt).ToList();
        await foreach (var batch in output)
        {
            if (batch.Schema.ColumnCount == types.Count) batch.Schema.SetTypes(types);
            yield return batch;
        }

        Expression ColumnAt(Expression item)
        {
            if (item is not LiteralExpression { Type: TokenType.NUMBER, Value: decimal position })
                return PositionInParts(query, item, names) is { } index ? new IdentifierExpression(names[index]) { Line = item.Line, Column = item.Column } : item;
            if (position != decimal.Truncate(position) || position < 1 || position > names.Count)
                throw new ExecutionException($"ORDER BY position {position} is out of range (1..{names.Count}).", null, item.Line, item.Column);
            return new IdentifierExpression(names[(int)position - 1]) { Line = item.Line, Column = item.Column };
        }
    }

    private static TableSchema? OrdinalAliases(Statement statement, TableSchema output, IExecutionContext context)
    {
        if (statement is not SelectStatement select) return null;
        if (select.Columns is [var only] && StarSources.IsStar(only.Expression, out _) &&
            select.Joins is not { Count: > 0 } && select.FromTable is { } from &&
            context.ReturnedSchema(from) is { } source && source.ColumnNames.SequenceEqual(output.ColumnNames))
        {
            if (source.GetNamesWithAliases().Count == source.ColumnCount) return null;
            var copy = new TableSchema(output.ColumnNames);
            source.CopyAliasesTo(copy);
            return copy;
        }

        if (select.Columns.Count != output.ColumnCount) return null;
        TableSchema? aliases = null;
        for (int i = 0; i < select.Columns.Count; i++)
        {
            var column = select.Columns[i];
            if (column.Alias != null || column.Expression is IdentifierExpression ||
                StarSources.IsStar(column.Expression, out _) || output.GetName(i) != GeneratedColumns.Name(i + 1)) continue;
            aliases ??= new TableSchema(output.ColumnNames);
            aliases.AddAlias($"column{i + 1}", i);
        }
        return aliases;
    }

    /// <summary>
    /// The result has the names of the first query. ORDER BY can also repeat a name or an expression of another one:
    /// <c>SELECT a AS k ... UNION SELECT b AS l ... ORDER BY l</c>.
    /// </summary>
    private static int? PositionInParts(SetOperationStatement query, Expression item, List<string> names)
    {
        if (item is IdentifierExpression id && names.Contains(id.Name, StringComparer.OrdinalIgnoreCase)) return null;
        var text = item.ToSql();
        var parts = new Stack<Statement>([query]);
        while (parts.TryPop(out var part))
        {
            if (part is SetOperationStatement { ByName: false } set)
            {
                parts.Push(set.Right);
                parts.Push(set.Left);
            }
            else if (part is SelectStatement select && !select.Columns.Any(column => column.Expression is StarExpression
                || column.Expression is IdentifierExpression { Name: var name } && name.EndsWith('*')))
            {
                var index = select.Columns.FindIndex(column => string.Equals(column.Alias, text, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(column.Expression.ToSql(), text, StringComparison.OrdinalIgnoreCase));
                if (index >= 0 && index < names.Count) return index;
            }
        }
        return null;
    }

    /// <summary>
    /// Evaluates a SELECT statement, choosing between streaming or heavy multi-pass execution.
    /// </summary>
    public async IAsyncEnumerable<DataTable> EvaluateSelect(SelectStatement stmt, IExecutionContext context)
    {
        using var pipelineCursorScope = PipelineCursorScope.EnterDeferred();
        var wmConfig = await WatermarkManager.ReadConfigAsync(stmt, context);
        if (wmConfig != null)
        {
            var currentWm = await WatermarkManager.GetCurrentWatermarkAsync(wmConfig, context, stmt.FromTable);
            stmt = WatermarkManager.InjectWatermarkFilter(stmt, wmConfig, currentWm);
        }

        var stream = EvaluateSelectCore(stmt, context);
        if (wmConfig != null)
            stream = WatermarkManager.TrackWatermarkStream(stream, wmConfig, context, _logger);

        await foreach (var batch in stream)
            yield return batch;
    }

    private async IAsyncEnumerable<DataTable> EvaluateSelectCore(SelectStatement stmt, IExecutionContext context)
    {
        var aggregateEngine = new AggregateEngine(context, _logger);
        var windowEngine = new WindowEngine(context, aggregateEngine);
        var metadataHelper = new QueryMetadataHelper();
        var streamingEngine = new StreamingQueryEngine(context, _logger);

        // A bare name of a shared column is not clear to a database after the change to ON, so the query is not sent.
        // COMPAT_BREAK: 0.25
        if (stmt.GroupBy?.Any(key => aggregateEngine.IsAggregate(key)) == true)
            throw new ExecutionException("GROUP BY cannot contain an aggregate function.");
        if (stmt.Joins is { Count: > 0 })
        {
            var qualifiers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var table in stmt.Joins.Select(join => join.Table).Prepend(stmt.FromTable))
            {
                if (table.Alias == null && (table.Subquery != null || table.FunctionCall != null || table.ValuesRows != null)) continue;
                var qualifier = table.Alias ?? string.Join(".", new[] { table.ConnectionName, table.DatabaseName, table.SchemaName, table.TableName }.Where(part => !string.IsNullOrEmpty(part)));
                if (!qualifiers.Add(qualifier))
                    throw new ExecutionException($"Duplicate table name '{qualifier}'. Give each joined table a distinct alias.");
            }
        }
        bool hasSharedColumns = UsingJoins.HasAny(stmt);
        if (hasSharedColumns) stmt = await UsingJoins.ResolveAsync(stmt, context);

        // 1. Handle Remote Pushdown (delegate to PushdownEngine). ORDER BY ALL, GROUP BY ALL, and star modifiers
        //    (EXCLUDE/REPLACE/RENAME) are resolved locally below, so they are not pushed down.
        bool hasStarModifiers = stmt.Columns.Any(c => c.Expression is StarExpression);
        var plan = !hasSharedColumns && stmt.IntoTable == null && !stmt.OrderByAll && !stmt.GroupByAll && !hasStarModifiers && stmt.Sample == null
            && !HasLateralColumnAlias(stmt.Columns)
            && !HasDataQualityRules(stmt)
            ? await _pushdownEngine.PlanAsync(stmt, context) : default;
        if (plan is { Connection: { } connName, Query: { } compiled })
        {
            RecordSqlPushdownAccepted(context, "select.stream.sql-pushdown", connName);
            await foreach (var batch in _pushdownEngine.ExecuteStreamingPushdown(compiled, stmt, connName, context)) yield return batch;
            yield break;
        }

        if (stmt.IntoTable == null)
            RecordSqlPushdownFallbackIfRemote(context, "select.stream.sql-pushdown", stmt, plan.KeptBy);

        await foreach (var batch in ResultTypes.StampAsync(stmt, EvaluateLocally(stmt, aggregateEngine, windowEngine, metadataHelper, streamingEngine, context), context))
            yield return batch;
    }

    private async IAsyncEnumerable<DataTable> EvaluateLocally(
        SelectStatement stmt, AggregateEngine aggregateEngine, WindowEngine windowEngine, QueryMetadataHelper metadataHelper,
        StreamingQueryEngine streamingEngine, IExecutionContext context)
    {
        // A database reports such a name itself, so this comes after the pushdown.
        await AmbiguousColumns.RefuseAsync(stmt, context);

        aggregateEngine.RequireOneArgument(stmt);
        // HAVING without GROUP BY makes one group of all rows. Before #365, it was ignored.
        if (stmt.HavingClause != null && stmt.GroupBy == null && stmt.GroupingSet == null && !stmt.GroupByAll)
            stmt = stmt with { GroupBy = [] };

        // The columnar plans below emit rows without evaluating EXPECT rules.
        var allowsColumnarPlan = !HasDataQualityRules(stmt);
        ColumnarJoinSelectPlan? nativeJoinPlan = null;
        if (allowsColumnarPlan && ColumnarJoinSelectPlan.TryCreate(stmt, out nativeJoinPlan)
            && await nativeJoinPlan!.TryOpenAsync(context) is { } nativeJoinExecution)
        {
            RecordPlanDecision(context, "select.join", "ColumnarJoin", PlanDecisionOutcome.Accepted,
                PlanDecisionReasonCodes.SemanticGuard, "Columnar join path accepted.");
            await using (nativeJoinExecution)
                await foreach (var batch in nativeJoinExecution.ExecuteAsync()) yield return batch;
            yield break;
        }
        else if (nativeJoinPlan != null)
        {
            RecordPlanDecision(context, "select.join", "ColumnarJoin", PlanDecisionOutcome.Fallback,
                PlanDecisionReasonCodes.ConnectorCapabilityMissing,
                "Columnar join candidate could not open all sources as replayable columnar inputs with join keys of one physical type.",
                ("fallbackDestination", "row-engine"));
        }

        ColumnarSortSelectPlan? nativeSortPlan = null;
        if (allowsColumnarPlan && ColumnarSortSelectPlan.TryCreate(stmt, out nativeSortPlan)
            && await nativeSortPlan!.TryOpenAsync(context) is { } nativeSortExecution)
        {
            RecordPlanDecision(context, "select.sort", "ColumnarSort", PlanDecisionOutcome.Accepted,
                PlanDecisionReasonCodes.SemanticGuard, "Columnar sort path accepted.");
            await using (nativeSortExecution)
                await foreach (var batch in nativeSortExecution.ExecuteAsync()) yield return batch;
            yield break;
        }
        else if (nativeSortPlan != null)
        {
            RecordPlanDecision(context, "select.sort", "ColumnarSort", PlanDecisionOutcome.Fallback,
                PlanDecisionReasonCodes.ConnectorCapabilityMissing,
                "Columnar sort candidate could not open the source as replayable columnar input.",
                ("fallbackDestination", "row-engine"));
        }

        IColumnarGroupedAggregatePlan? groupedPlan = null;
        if (allowsColumnarPlan && ColumnarGroupedAggregatePlan.TryCreate(context, stmt, out var singleGroupedPlan))
            groupedPlan = singleGroupedPlan;
        else if (allowsColumnarPlan && ColumnarCompositeGroupedAggregatePlan.TryCreate(context, stmt, out var compositeGroupedPlan))
            groupedPlan = compositeGroupedPlan;
        if (groupedPlan == null && IsGroupedColumnarAggregateCandidate(stmt))
        {
            var source = await context.ResolveReadSourceAsync(stmt.FromTable);
            RecordPlanDecision(context, "select.grouped-aggregate", "ColumnarGroupedAggregate",
                PlanDecisionOutcome.Fallback,
                source is IColumnarDataSource
                    ? PlanDecisionReasonCodes.UnsupportedExpression
                    : PlanDecisionReasonCodes.ConnectorCapabilityMissing,
                source is IColumnarDataSource
                    ? "Columnar grouped aggregate planner rejected the statement shape before opening native batches."
                    : "Columnar grouped aggregate candidate source does not expose columnar batches.",
                ("fallbackDestination", "heavy-row-pipeline"));
        }
        else if (groupedPlan != null)
        {
            var source = await context.ResolveReadSourceAsync(stmt.FromTable);
            if (source is IColumnarDataSource columnarSource)
            {
                var sourceColumns = (await source.GetColumnsAsync(context.CancellationToken)).ToList();
                var (groupedColumns, groupedNames) = await metadataHelper.ExpandColumns(stmt, sourceColumns);
                var nativeEnumerator = columnarSource.ReadColumnBatches(context.EffectiveBatchSize, context.CancellationToken)
                    .GetAsyncEnumerator(context.CancellationToken);
                ColumnBatch? firstNative = null;
                ColumnBatch? fallbackFirstNative = null;
                IAsyncEnumerator<ColumnBatch>? fallbackEnumerator = null;
                IReplayableColumnarDataSource? fallbackReplayable = null;
                DataTable? nativeResult = null;
                try
                {
                    if (await nativeEnumerator.MoveNextAsync()) firstNative = nativeEnumerator.Current;
                    if (firstNative == null)
                    {
                        nativeResult = await groupedPlan.FinalizeResultAsync(groupedNames);
                    }
                    else
                    {
                        SelectionVector? firstSelection = null;
                        var supported = groupedPlan.CanApply(firstNative)
                            && (stmt.WhereClause == null || ColumnarPredicateCompiler.TrySelect(
                                firstNative, stmt.WhereClause, out firstSelection,
                                cancellationToken: context.CancellationToken,
                                caseSensitiveComparison: context.CaseSensitiveComparison));
                        if (!supported)
                        {
                            firstSelection?.Dispose();
                            RecordPlanDecision(context, "select.grouped-aggregate", "ColumnarGroupedAggregate",
                                PlanDecisionOutcome.Fallback,
                                groupedPlan.CanApply(firstNative)
                                    ? PlanDecisionReasonCodes.UnsupportedExpression
                                    : PlanDecisionReasonCodes.UnsupportedType,
                                "Columnar grouped aggregate candidate replayed through the row pipeline.",
                                ("fallbackDestination", "heavy-row-pipeline"));
                            fallbackFirstNative = firstNative;
                            firstNative = null;
                            fallbackEnumerator = nativeEnumerator;
                            nativeEnumerator = null;
                        }
                        else
                        {
                            bool firstBatchConsumed = false;
                            try
                            {
                                // COMPAT_BREAK: 0.23 - first-batch fallback retains live native input.
                                using (firstSelection)
                                {
                                    groupedPlan.Accumulate(firstNative, firstSelection);
                                    firstBatchConsumed = true;
                                }
                                // Keep the first batch alive if admission fails: the row fallback
                                // consumes it without reopening a possibly non-replayable source.
                                firstNative.Dispose();
                                firstNative = null;

                                while (await nativeEnumerator.MoveNextAsync())
                                {
                                    using var nativeBatch = nativeEnumerator.Current;
                                    if (!groupedPlan.CanApply(nativeBatch))
                                        throw new InvalidOperationException("Columnar source changed to an incompatible schema during grouped aggregation.");
                                    SelectionVector? selection = null;
                                    if (stmt.WhereClause != null && !ColumnarPredicateCompiler.TrySelect(
                                        nativeBatch, stmt.WhereClause, out selection,
                                        cancellationToken: context.CancellationToken,
                                        caseSensitiveComparison: context.CaseSensitiveComparison))
                                        throw new InvalidOperationException("Columnar source changed to an incompatible predicate type during grouped aggregation.");
                                    using (selection) groupedPlan.Accumulate(nativeBatch, selection);
                                }

                                nativeResult = await groupedPlan.FinalizeResultAsync(groupedNames);
                                RecordPlanDecision(context, "select.grouped-aggregate", "ColumnarGroupedAggregate",
                                    PlanDecisionOutcome.Accepted, PlanDecisionReasonCodes.SemanticGuard,
                                    "Columnar grouped aggregate path accepted.");
                            }
                            catch (ExecutionException ex) when (MemoryGovernor.IsNativeAggregateMemoryRejection(ex))
                            {
                                firstSelection?.Dispose();
                                if (!firstBatchConsumed && firstNative != null)
                                {
                                    RecordPlanDecision(context, "select.grouped-aggregate", "ColumnarGroupedAggregate",
                                        PlanDecisionOutcome.Fallback, PlanDecisionReasonCodes.MemoryAdmissionRejected,
                                        "Columnar grouped aggregate exceeded the memory ceiling; replaying through the spill-capable row pipeline.",
                                        ("fallbackDestination", "heavy-row-pipeline"));
                                    fallbackFirstNative = firstNative;
                                    firstNative = null;
                                    fallbackEnumerator = nativeEnumerator;
                                    nativeEnumerator = null;
                                }
                                else if (columnarSource is IReplayableColumnarDataSource replayable)
                                {
                                    RecordPlanDecision(context, "select.grouped-aggregate", "ColumnarGroupedAggregate",
                                        PlanDecisionOutcome.Fallback, PlanDecisionReasonCodes.MemoryAdmissionRejected,
                                        "Columnar grouped aggregate exceeded the memory ceiling mid-stream; replaying through the spill-capable row pipeline.",
                                        ("fallbackDestination", "heavy-row-pipeline"));
                                    fallbackReplayable = replayable;
                                }
                                else
                                {
                                    throw;
                                }
                            }
                        }
                    }
                }
                finally
                {
                    // Always dispose the native plan and release its IMemoryGrantLease before yielding
                    // results or transferring execution into the fallback row pipeline.
                    groupedPlan.Dispose();
                    firstNative?.Dispose();
                    if (nativeEnumerator != null) await nativeEnumerator.DisposeAsync();
                }

                if (nativeResult != null)
                {
                    yield return nativeResult;
                    yield break;
                }

                if (fallbackFirstNative != null && fallbackEnumerator != null)
                {
                    try
                    {
                        var rowBatches = ReplayNativeAsRows(fallbackFirstNative, fallbackEnumerator);
                        fallbackFirstNative = null;
                        var executionEngine = new SelectExecutionEngine(context, _logger);
                        await foreach (var batch in executionEngine.ExecuteHeavyPipeline(
                            stmt, rowBatches, groupedColumns, groupedNames))
                            yield return batch;
                    }
                    finally
                    {
                        fallbackFirstNative?.Dispose();
                        await fallbackEnumerator.DisposeAsync();
                    }
                    yield break;
                }

                if (fallbackReplayable != null)
                {
                    var rowBatches = ReplayColumnarSourceAsRows(
                        fallbackReplayable, context.EffectiveBatchSize, context.CancellationToken);
                    var executionEngine = new SelectExecutionEngine(context, _logger);
                    await foreach (var batch in executionEngine.ExecuteHeavyPipeline(
                        stmt, rowBatches, groupedColumns, groupedNames))
                        yield return batch;
                    yield break;
                }
            }
            else
            {
                groupedPlan.Dispose();
                RecordPlanDecision(context, "select.grouped-aggregate", "ColumnarGroupedAggregate",
                    PlanDecisionOutcome.Fallback, PlanDecisionReasonCodes.ConnectorCapabilityMissing,
                    "Columnar grouped aggregate candidate source does not expose columnar batches.",
                    ("fallbackDestination", "row-engine"));
            }
        }

        if (IsValidatedCountCandidate(stmt))
        {
            var source = await context.ResolveReadSourceAsync(stmt.FromTable);
            if (source is IValidatedRowCountDataSource validatedCountSource)
            {
                var count = await validatedCountSource.CountRowsValidatedAsync(context.CancellationToken);
                var result = new DataTable();
                var outputName = stmt.Columns[0].Alias ?? "COUNT(*)";
                result.SetColumns(new[] { outputName });
                var row = new Row();
                // AggregateEngine exposes COUNT using the engine's numeric aggregate type.
                row[outputName] = (decimal)count;
                await result.AddRowAsync(row);
                yield return result;
                yield break;
            }
        }

        var globalAggregateCandidate = IsGlobalColumnarAggregateCandidate(stmt) && HasAggregateProjection(stmt);
        if (globalAggregateCandidate
            && ColumnarAggregatePlan.TryCreate(context, stmt.Columns, out var aggregatePlan))
        {
            var source = await context.ResolveReadSourceAsync(stmt.FromTable);
            if (source is IColumnarDataSource columnarSource)
            {
                var sourceColumns = (await source.GetColumnsAsync(context.CancellationToken)).ToList();
                var (aggregateColumns, aggregateNames) = await metadataHelper.ExpandColumns(stmt, sourceColumns);
                var nativeEnumerator = columnarSource.ReadColumnBatches(context.EffectiveBatchSize, context.CancellationToken)
                    .GetAsyncEnumerator(context.CancellationToken);
                ColumnBatch? firstNative = null;
                try
                {
                    if (await nativeEnumerator.MoveNextAsync()) firstNative = nativeEnumerator.Current;
                    if (firstNative == null)
                    {
                        yield return aggregatePlan!.FinalizeResult(aggregateNames);
                        yield break;
                    }

                    SelectionVector? firstSelection = null;
                    var supported = aggregatePlan!.CanApply(firstNative)
                        && (stmt.WhereClause == null || ColumnarPredicateCompiler.TrySelect(
                            firstNative, stmt.WhereClause, out firstSelection,
                            cancellationToken: context.CancellationToken,
                            caseSensitiveComparison: context.CaseSensitiveComparison));
                    if (supported)
                    {
                        RecordPlanDecision(context, "select.aggregate", "ColumnarAggregate",
                            PlanDecisionOutcome.Accepted, PlanDecisionReasonCodes.SemanticGuard,
                            "Columnar aggregate path accepted.");
                        // The finally block releases the first batch if this fails.
                        using (firstSelection)
                            aggregatePlan.Accumulate(firstNative, firstSelection);
                        firstNative.Dispose();
                        firstNative = null;

                        while (await nativeEnumerator.MoveNextAsync())
                        {
                            using var nativeBatch = nativeEnumerator.Current;
                            if (!aggregatePlan.CanApply(nativeBatch))
                                throw new InvalidOperationException("Columnar source changed to an incompatible schema during aggregation.");
                            SelectionVector? selection = null;
                            if (stmt.WhereClause != null && !ColumnarPredicateCompiler.TrySelect(
                                nativeBatch, stmt.WhereClause, out selection,
                                cancellationToken: context.CancellationToken,
                                caseSensitiveComparison: context.CaseSensitiveComparison))
                                throw new InvalidOperationException("Columnar source changed to an incompatible predicate type during aggregation.");
                            using (selection) aggregatePlan.Accumulate(nativeBatch, selection);
                        }
                        yield return aggregatePlan.FinalizeResult(aggregateNames);
                        yield break;
                    }

                    RecordPlanDecision(context, "select.aggregate", "ColumnarAggregate",
                        PlanDecisionOutcome.Fallback,
                        aggregatePlan.CanApply(firstNative)
                            ? PlanDecisionReasonCodes.UnsupportedExpression
                            : PlanDecisionReasonCodes.UnsupportedType,
                        "Columnar aggregate candidate replayed through the row pipeline.",
                        ("fallbackDestination", "heavy-row-pipeline"));
                    var rowBatches = ReplayNativeAsRows(firstNative, nativeEnumerator);
                    firstNative = null;
                    var executionEngine = new SelectExecutionEngine(context, _logger);
                    await foreach (var batch in executionEngine.ExecuteHeavyPipeline(
                        stmt, rowBatches, aggregateColumns, aggregateNames))
                        yield return batch;
                    yield break;
                }
                finally
                {
                    firstNative?.Dispose();
                    await nativeEnumerator.DisposeAsync();
                }
            }
            else
            {
                RecordPlanDecision(context, "select.aggregate", "ColumnarAggregate",
                    PlanDecisionOutcome.Fallback, PlanDecisionReasonCodes.ConnectorCapabilityMissing,
                    "Columnar aggregate candidate source does not expose columnar batches.",
                    ("fallbackDestination", "row-engine"));
            }
        }
        else if (globalAggregateCandidate)
        {
            var source = await context.ResolveReadSourceAsync(stmt.FromTable);
            RecordPlanDecision(context, "select.aggregate", "ColumnarAggregate",
                PlanDecisionOutcome.Fallback,
                source is IColumnarDataSource
                    ? PlanDecisionReasonCodes.UnsupportedExpression
                    : PlanDecisionReasonCodes.ConnectorCapabilityMissing,
                source is IColumnarDataSource
                    ? "Columnar aggregate planner rejected the statement shape before opening native batches."
                    : "Columnar aggregate candidate source does not expose columnar batches.",
                ("fallbackDestination", "heavy-row-pipeline"));
        }

        // Native island for the narrow read-only shape that can preserve semantics today. Complex
        // expressions and unsupported physical types replay through the existing row streaming path.
        // It evaluates each row by itself, so an aggregate that the native plan refused must not come here.
        if (IsSimpleColumnarCandidate(stmt)
            && !stmt.Columns.Any(column => aggregateEngine.IsAggregate(column.Expression)))
        {
            var source = await context.ResolveReadSourceAsync(stmt.FromTable);
            if (source is IColumnarDataSource columnarSource)
            {
                var sourceColumns = (await source.GetColumnsAsync(context.CancellationToken)).ToList();
                var (nativeColumns, nativeNames) = await metadataHelper.ExpandColumns(stmt, sourceColumns);
                // Open the native source once. Unsupported projection shapes replay the already-read
                // batch through the established row evaluator without restarting the source.
                {
                    var nativeEnumerator = columnarSource.ReadColumnBatches(context.EffectiveBatchSize, context.CancellationToken)
                        .GetAsyncEnumerator(context.CancellationToken);
                    ColumnBatch? firstNative = null;
                    try
                    {
                        if (await nativeEnumerator.MoveNextAsync()) firstNative = nativeEnumerator.Current;
                        if (firstNative == null)
                        {
                            var empty = new DataTable();
                            empty.SetColumns(nativeNames);
                            yield return empty;
                            yield break;
                        }

                        if (!ColumnarProjectionCompiler.CanProject(firstNative, nativeColumns))
                        {
                            RecordPlanDecision(context, "select.projection", "ColumnarProjection",
                                PlanDecisionOutcome.Fallback, PlanDecisionReasonCodes.UnsupportedExpression,
                                "Columnar projection candidate replayed through the row streaming path.",
                                ("fallbackDestination", "row-streaming"));
                            var projectionFallbackBatches = ReplayNativeAsRows(firstNative, nativeEnumerator);
                            firstNative = null;
                            await foreach (var batch in streamingEngine.ExecuteStreamingSelect(
                                stmt, projectionFallbackBatches, nativeColumns, nativeNames))
                                yield return batch;
                            yield break;
                        }

                        SelectionVector? firstSelection = null;
                        var predicateSupported = stmt.WhereClause == null
                            || ColumnarPredicateCompiler.TrySelect(
                                firstNative, stmt.WhereClause, out firstSelection,
                                cancellationToken: context.CancellationToken,
                                caseSensitiveComparison: context.CaseSensitiveComparison);
                        if (predicateSupported)
                        {
                            RecordPlanDecision(context, "select.projection", "ColumnarProjection",
                                PlanDecisionOutcome.Accepted, PlanDecisionReasonCodes.SemanticGuard,
                                "Columnar projection/filter path accepted.");
                            var yieldedRows = false;
                            // The reader can stop at the yield below. The finally block must not release the batch again.
                            var ownedBatch = firstNative;
                            firstNative = null;
                            using (ownedBatch)
                            using (firstSelection)
                            {
                                var firstResult = ColumnarProjectionCompiler.ProjectToDataTable(
                                    ownedBatch, nativeColumns, nativeNames, firstSelection,
                                    context.CancellationToken);
                                if (firstResult.Rows.Count > 0)
                                {
                                    yieldedRows = true;
                                    yield return firstResult;
                                }
                            }

                            while (await nativeEnumerator.MoveNextAsync())
                            {
                                using var nativeBatch = nativeEnumerator.Current;
                                if (!ColumnarProjectionCompiler.CanProject(nativeBatch, nativeColumns))
                                    throw new InvalidOperationException("Columnar source changed to an incompatible projection schema during a query.");
                                SelectionVector? selection = null;
                                if (stmt.WhereClause != null
                                    && !ColumnarPredicateCompiler.TrySelect(
                                        nativeBatch, stmt.WhereClause, out selection,
                                        cancellationToken: context.CancellationToken,
                                        caseSensitiveComparison: context.CaseSensitiveComparison))
                                    throw new InvalidOperationException("Columnar source changed to an incompatible schema during a query.");
                                using (selection)
                                {
                                    var result = ColumnarProjectionCompiler.ProjectToDataTable(
                                        nativeBatch, nativeColumns, nativeNames, selection,
                                        context.CancellationToken);
                                    if (result.Rows.Count > 0)
                                    {
                                        yieldedRows = true;
                                        yield return result;
                                    }
                                }
                            }
                            if (!yieldedRows)
                            {
                                var empty = new DataTable();
                                empty.SetColumns(nativeNames);
                                yield return empty;
                            }
                            yield break;
                        }

                        // The expression shape or physical type is unsupported. Replay the already-read
                        // native batch through the established row evaluator; do not restart the source.
                        RecordPlanDecision(context, "select.projection", "ColumnarProjection",
                            PlanDecisionOutcome.Fallback, PlanDecisionReasonCodes.UnsupportedExpression,
                            "Columnar predicate candidate replayed through the row streaming path.",
                            ("fallbackDestination", "row-streaming"));
                        var rowBatches = ReplayNativeAsRows(firstNative, nativeEnumerator);
                        firstNative = null;
                        await foreach (var batch in streamingEngine.ExecuteStreamingSelect(
                            stmt, rowBatches, nativeColumns, nativeNames))
                            yield return batch;
                        yield break;
                    }
                    finally
                    {
                        firstNative?.Dispose();
                        await nativeEnumerator.DisposeAsync();
                    }
                }
            }
            else
            {
                RecordPlanDecision(context, "select.projection", "ColumnarProjection",
                    PlanDecisionOutcome.Fallback, PlanDecisionReasonCodes.ConnectorCapabilityMissing,
                    "Simple columnar candidate source does not expose columnar batches.",
                    ("fallbackDestination", "row-streaming"));
            }
        }

        // 2. Resolve Source
        _logger.Debug("[SELECT] Evaluating local engine for {TableName}", stmt.FromTable.TableName);
        var batches = context.ResolveAndApplyOperators(stmt.FromTable);

        // 3. Metadata Discovery & Column Expansion
        // Closed here too: the checks below can fail before anything reads the batches.
        await using var enumerator = batches.GetAsyncEnumerator();
        var firstBatch = await enumerator.MoveNextAsync() ? enumerator.Current : null;

        var effectiveBatches = streamingEngine.ReplayBatches(firstBatch, enumerator);
        var batchColumns = firstBatch is { ColumnNames.Count: > 0 }
            ? firstBatch.ColumnNames
            // COMPAT_BREAK: 0.25 — keep the observed table-function schema even when no batch was returned.
            : context.ReturnedColumns(stmt.FromTable)?.ToList() ?? await DeclaredInMemoryColumnsAsync(stmt, context) ?? new List<string>();
        await using var starSources = await StarSources.ResolveAsync(stmt, batchColumns, firstBatch, context, _logger);
        stmt = starSources.Statement;
        var (finalColumns, colNames) = metadataHelper.ExpandColumns(stmt, batchColumns, starSources.Tables, firstBatch?.Schema);

        // Lateral column aliases: let a SELECT item reference an alias defined earlier in the same
        // list (e.g. SELECT a+b AS total, total*2 AS dt). Resolved by inlining the earlier alias's
        // expression; a real source column always wins over an alias of the same name.
        finalColumns = ApplyLateralColumnAliases(finalColumns, batchColumns);

        // GROUP BY ALL: now that output columns are fully expanded, group by every non-aggregate, non-window column.
        if (stmt.GroupByAll)
        {
            var groupCols = finalColumns
                .Where(c => !aggregateEngine.IsAggregate(c.Expression) && !windowEngine.IsWindowFunction(c.Expression))
                .Select(c => c.Expression)
                .ToList();
            stmt = stmt with { GroupBy = groupCols, GroupByAll = false };
        }

        // ORDER BY ALL: now that output columns are known, expand to one ORDER BY per column.
        if (stmt.OrderByAll)
        {
            var ob = colNames.Select(n => new OrderByClause(new IdentifierExpression(n), stmt.OrderByAllDescending)).ToList();
            stmt = stmt with { OrderBy = ob, OrderByAll = false };
        }

        // ORDER BY on a grouping key the SELECT list does not return: aggregation emits only the
        // listed columns, so carry the key as a hidden column, sort on it, then drop it.
        var hiddenSortColumns = AddHiddenGroupSortColumns(aggregateEngine, ref stmt, ref finalColumns, ref colNames);

        // 4. Strategy Selection
        bool hasAgg = finalColumns.Any(c => aggregateEngine.IsAggregate(c.Expression)) || stmt.GroupBy != null;
        if ((hasAgg || stmt.HavingClause != null) && context.OuterRowStack.Count > 0 && IsWithoutTable(stmt))
            aggregateEngine.RefuseOuterColumns(finalColumns.Select(column => column.Expression).Append(stmt.HavingClause), context.OuterRowStack);
        bool hasWindow = finalColumns.Any(c => windowEngine.IsWindowFunction(c.Expression));
        bool hasOnlyStreamingRowNumber = hasWindow
            && finalColumns.Where(column => windowEngine.IsWindowFunction(column.Expression))
                .All(column => StreamingQueryEngine.IsStreamingRowNumber(column.Expression));
        bool isComplex = hasAgg || hasWindow && !hasOnlyStreamingRowNumber
            || (stmt.Joins != null && stmt.Joins.Count > 0) || stmt.OrderBy != null
            || !hasOnlyStreamingRowNumber && (stmt.Offset != null || stmt.LimitCount != null)
            // The streaming engine does not know TOP. Before #363, TOP without ORDER BY returned every row.
            || stmt.TopCount != null
            || stmt.IsDistinct || stmt.QualifyClause != null
            // UNIQUE data-quality rules need to see the whole stream before any row's fate is
            // known, which the single-pass streaming engine cannot do â€” route to the pipeline,
            // where the spill-once two-pass scan lives.
            || HasUniqueDataQualityRule(stmt);

        IAsyncEnumerable<DataTable> output;
        if (!isComplex)
        {
            _logger.Debug("[SELECT] Execution Strategy: Fast Streaming");
            output = streamingEngine.ExecuteStreamingSelect(stmt, effectiveBatches, finalColumns, colNames, batchColumns);
        }
        else
        {
            _logger.Debug("[SELECT] Execution Strategy: Multi-Pass Pipeline");
            var executionEngine = new SelectExecutionEngine(context, _logger);
            output = executionEngine.ExecuteHeavyPipeline(stmt, effectiveBatches, finalColumns, colNames, batchColumns);
        }

        if (stmt.Sample != null) output = ApplySample(output, stmt.Sample);
        await foreach (var batch in output)
        {
            if (hiddenSortColumns.Count > 0) batch.RemoveColumns(hiddenSortColumns);
            yield return batch;
        }
    }

    private const string HiddenSortColumnPrefix = "__group_sort_";

    /// <summary>
    /// Rewrites ORDER BY items of a grouped query that name something other than an output column
    /// (a grouping key, aggregate or expression that is not selected) to hidden output columns.
    /// Returns the hidden column names for the caller to drop after sorting.
    /// </summary>
    private static List<string> AddHiddenGroupSortColumns(AggregateEngine aggregateEngine, ref SelectStatement stmt, ref List<SelectColumn> finalColumns, ref List<string> colNames)
    {
        var hidden = new List<string>();
        if ((stmt.GroupBy is not { Count: > 0 } && stmt.GroupingSet == null) || stmt.OrderBy is not { Count: > 0 }
            || stmt.IsDistinct)
            return hidden;

        var outputNames = new HashSet<string>(colNames, StringComparer.OrdinalIgnoreCase);
        foreach (var column in finalColumns)
            if (!string.IsNullOrEmpty(column.Alias)) outputNames.Add(column.Alias);

        List<OrderByClause>? orderBy = null;
        List<SelectColumn>? columns = null;
        List<string>? names = null;
        for (int i = 0; i < stmt.OrderBy.Count; i++)
        {
            // The sort can read an output column, and an item that repeats a select item. For anything else, such as
            // MAX(id) or UPPER(g), the rows of the group are gone, so it is computed with the group (#411, #412).
            var expression = stmt.OrderBy[i].Expression;
            var needsGroup = aggregateEngine.IsAggregate(expression) || IsGrouping(expression)
                || expression.GetSourceColumns().Any(name => !name.StartsWith('@') && !outputNames.Contains(name));
            if (!needsGroup || WindowEngine.ContainsWindowFunction(expression)
                || finalColumns.Any(c => c.Expression.ToSql().Equals(expression.ToSql(), StringComparison.OrdinalIgnoreCase)))
                continue;

            if (expression is IdentifierExpression id && stmt.GroupBy is { Count: > 0 } keys &&
                keys.All(key => !string.Equals(AggregateEngine.NormalizedToSql(key), AggregateEngine.NormalizedToSql(id), StringComparison.OrdinalIgnoreCase)
                    && !(key is IdentifierExpression other && string.Equals(other.Name, id.Name, StringComparison.OrdinalIgnoreCase))))
                throw GroupedItems.Ungrouped(id.Name, id);

            var name = HiddenSortColumnPrefix + i;
            orderBy ??= new List<OrderByClause>(stmt.OrderBy);
            columns ??= new List<SelectColumn>(finalColumns);
            names ??= new List<string>(colNames);
            orderBy[i] = stmt.OrderBy[i].On(new IdentifierExpression(name));
            columns.Add(new SelectColumn(expression, name));
            names.Add(name);
            hidden.Add(name);
        }

        if (orderBy != null)
        {
            // The planner drops the source columns that the statement does not name, so it must see these too.
            stmt = stmt with { OrderBy = orderBy, Columns = [.. stmt.Columns, .. columns!.Skip(finalColumns.Count)] };
            finalColumns = columns!;
            colNames = names!;
        }
        return hidden;
    }

    private static bool IsGrouping(Expression expression) => expression switch
    {
        FunctionCallExpression call => call.FunctionName.Equals("GROUPING", StringComparison.OrdinalIgnoreCase) || call.Arguments.Any(IsGrouping),
        BinaryExpression binary => IsGrouping(binary.Left) || IsGrouping(binary.Right),
        _ => false,
    };

    private static void RecordSelectIntoCompletion(
        TableReference intoTable,
        IExecutionContext context,
        long totalRows)
    {
        context.Variables["@@ROWCOUNT"] = totalRows;
        context.Logger.Info($"{totalRows} rows affected.");

        if (context.InteractiveMode)
            context.OnMessage?.Invoke(new Diagnostic(
                $"{totalRows} rows affected (INTO {intoTable.TableName})",
                0, 0, DiagnosticSeverity.Info));
    }

    private static void RecordPlanDecision(
        IExecutionContext context,
        string operatorId,
        string candidatePath,
        PlanDecisionOutcome outcome,
        string reasonCode,
        string message,
        params (string Key, string Value)[] attributes)
    {
        var facts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in attributes)
            facts[key] = value;

        context.Telemetry.RecordPlanDecision(new PlanDecision(
            QueryId: $"select:{context.SessionId}",
            OperatorId: operatorId,
            CandidatePath: candidatePath,
            Outcome: outcome,
            ReasonCode: reasonCode,
            Message: message,
            Attributes: facts));
    }

    private static void RecordSqlPushdownAccepted(
        IExecutionContext context,
        string operatorId,
        string connectionName)
    {
        RecordPlanDecision(context, operatorId, "SqlPushdown", PlanDecisionOutcome.Accepted,
            PlanDecisionReasonCodes.SemanticGuard,
            "SQL pushdown path accepted.",
            ("connectionName", connectionName));
    }

    private static void RecordSqlPushdownFallbackIfRemote(
        IExecutionContext context,
        string operatorId,
        SelectStatement statement,
        string? keptBy)
    {
        var connectionName = statement.FromTable?.ConnectionName;
        if (string.IsNullOrWhiteSpace(connectionName)) return;

        RecordPlanDecision(context, operatorId, "SqlPushdown", PlanDecisionOutcome.Fallback,
            PlanDecisionReasonCodes.ConnectorCapabilityMissing,
            "SQL pushdown candidate was not accepted; query will execute in the engine."
                + (keptBy == null ? "" : $" Not sent to the database: {keptBy}."),
            ("connectionName", connectionName),
            ("fallbackDestination", "row-engine"));
    }

    /// <summary>
    /// Statements carrying <c>EXPECT</c> data-quality rules are pinned to the local row pipeline:
    /// the columnar/native fast paths bypass local projection entirely, which is where rules are
    /// enforced and where the pre-projection input row for QUARANTINE capture is available.
    /// Upstream predicate/semi-join pushdown is unaffected â€” it moves filters, and rules validate
    /// output rows. A regression test guards this pin.
    /// </summary>
    private static bool HasDataQualityRules(SelectStatement stmt)
        => stmt.OnFailureActions is { Count: > 0 } || stmt.Columns.Any(ETL_SQL.Core.Quality.ColumnExpectProjection.HasRules);

    /// <summary>
    /// True when any column carries a UNIQUE-family rule. Those require the whole-stream pre-pass,
    /// so the statement must run through the multi-pass pipeline rather than the streaming engine.
    /// </summary>
    private static bool HasUniqueDataQualityRule(SelectStatement stmt)
        => stmt.Columns.Any(column => column.Expectations?.Any(
            clause => clause.Rules.FlattenAll().Any(r => r is ETL_SQL.Core.Quality.UniqueRule)) == true);

    private static bool IsSimpleColumnarCandidate(SelectStatement stmt)
        => stmt.FromTable.TableOperators.Count == 0
            && (stmt.Joins == null || stmt.Joins.Count == 0)
            && stmt.GroupBy == null && stmt.GroupingSet == null
            && stmt.OrderBy == null && stmt.Offset == null && stmt.LimitCount == null && stmt.TopCount == null
            && !stmt.IsDistinct && stmt.QualifyClause == null && stmt.Sample == null
            && !stmt.IsTopPercent && !stmt.GroupByAll && !stmt.OrderByAll
            && stmt.HavingClause == null
            && !HasLateralColumnAlias(stmt.Columns)
            && !HasWindowFunction(stmt)
            && !HasDataQualityRules(stmt);

    private static bool IsGlobalColumnarAggregateCandidate(SelectStatement stmt)
        => stmt.FromTable.TableOperators.Count == 0
            && (stmt.Joins == null || stmt.Joins.Count == 0)
            && stmt.GroupBy == null && stmt.GroupingSet == null && stmt.HavingClause == null
            && stmt.OrderBy == null && stmt.Offset == null && stmt.LimitCount == null && stmt.TopCount == null
            && !stmt.IsDistinct && stmt.QualifyClause == null && stmt.Sample == null
            && !stmt.IsTopPercent && !stmt.GroupByAll && !stmt.OrderByAll
            && !HasWindowFunction(stmt)
            && !HasDataQualityRules(stmt);

    private static bool IsGroupedColumnarAggregateCandidate(SelectStatement stmt)
        => stmt.FromTable.TableOperators.Count == 0
            && (stmt.Joins == null || stmt.Joins.Count == 0)
            && stmt.GroupBy is { Count: > 0 } && stmt.GroupingSet == null
            && stmt.OrderBy == null && stmt.Offset == null && stmt.LimitCount == null && stmt.TopCount == null
            && !stmt.IsDistinct && stmt.QualifyClause == null && stmt.Sample == null
            && !stmt.IsTopPercent && !stmt.GroupByAll && !stmt.OrderByAll
            && !HasWindowFunction(stmt)
            && !HasDataQualityRules(stmt);

    // #255: the columnar islands and their row-streaming replay do not compute window functions; a
    // statement with one must take the row pipeline, which does.
    private static bool HasWindowFunction(SelectStatement stmt)
        => stmt.Columns.Any(column => WindowEngine.ContainsWindowFunction(column.Expression));

    private static bool HasAggregateProjection(SelectStatement stmt)
        => stmt.Columns.Any(column => column.Expression is FunctionCallExpression function
            && function.FunctionName.ToUpperInvariant() is "COUNT" or "SUM" or "AVG" or "MIN" or "MAX");

    private static bool IsValidatedCountCandidate(SelectStatement stmt)
        => IsGlobalColumnarAggregateCandidate(stmt)
            && stmt.WhereClause == null
            && stmt.Columns.Count == 1
            && stmt.Columns[0].Expression is FunctionCallExpression function
            && function.FunctionName.Equals("COUNT", StringComparison.OrdinalIgnoreCase)
            && !function.IsDistinct && function.Window == null && function.Filter == null
            && (function.Arguments.Count == 0
                || function.Arguments.Count == 1 && function.Arguments[0] is StarExpression
                || function.Arguments.Count == 1 && function.Arguments[0] is IdentifierExpression identifier
                    && identifier.Name == "*");

    private static async IAsyncEnumerable<DataTable> ReplayNativeAsRows(
        ColumnBatch first,
        IAsyncEnumerator<ColumnBatch> enumerator)
    {
        using (first) yield return ColumnBatchAdapter.ToDataTable(first);
        while (await enumerator.MoveNextAsync())
        {
            using var batch = enumerator.Current;
            yield return ColumnBatchAdapter.ToDataTable(batch);
        }
    }

    private static async IAsyncEnumerable<DataTable> ReplayColumnarSourceAsRows(
        IReplayableColumnarDataSource source,
        int batchSize,
        [System.Runtime.CompilerServices.EnumeratorCancellation] System.Threading.CancellationToken cancellationToken)
    {
        await foreach (var batch in source.ReadColumnBatches(batchSize, cancellationToken).WithCancellation(cancellationToken))
        {
            using (batch) yield return ColumnBatchAdapter.ToDataTable(batch);
        }
    }

    /// <summary>Applies a <c>USING SAMPLE</c> clause: Bernoulli per-row sampling for PERCENT,
    /// reservoir sampling for a fixed ROWS count. A seed makes the result repeatable.</summary>
    private static async IAsyncEnumerable<DataTable> ApplySample(IAsyncEnumerable<DataTable> source, SampleClause sample)
    {
        var rng = sample.Seed.HasValue ? new Random(sample.Seed.Value) : new Random();
        if (sample.IsPercent)
        {
            double p = (double)sample.Count / 100.0;
            await foreach (var batch in source)
            {
                var outB = new DataTable();
                outB.SetColumnsOf(batch);
                foreach (var r in batch.Rows) if (rng.NextDouble() < p) await outB.AddRowAsync(r);
                if (outB.Rows.Count > 0) yield return outB;
            }
        }
        else
        {
            int n = (int)sample.Count;
            var reservoir = new List<Row>(Math.Max(0, n));
            var outB = new DataTable();
            int seen = 0;
            await foreach (var batch in source)
            {
                if (outB.Schema.ColumnCount == 0) outB.SetColumnsOf(batch);
                foreach (var r in batch.Rows)
                {
                    seen++;
                    if (reservoir.Count < n) reservoir.Add(r);
                    else { int j = rng.Next(seen); if (j < n) reservoir[j] = r; }
                }
            }
            foreach (var r in reservoir) await outB.AddRowAsync(r);
            yield return outB;
        }
    }

    /// <summary>
    /// Rewrites the SELECT list so a column may reference an alias defined by an earlier column
    /// (lateral column alias), by inlining the earlier column's (already-inlined) expression. A real
    /// source column always takes precedence over an alias of the same name, so existing queries are
    /// unaffected.
    /// </summary>
    /// <summary>
    /// Conservatively detects whether any SELECT item references an alias defined by an earlier
    /// item (a lateral column alias). Such queries are resolved locally rather than pushed down,
    /// because most remote dialects cannot resolve a SELECT alias laterally. Reuses
    /// <see cref="InlineAliases"/> with an empty source set so detection exactly mirrors inlining
    /// (qualified references are ignored, matching the feature's semantics).
    /// </summary>
    private static bool HasLateralColumnAlias(List<SelectColumn> columns)
    {
        var seen = new Dictionary<string, Expression>(StringComparer.OrdinalIgnoreCase);
        var emptySrc = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var col in columns)
        {
            if (seen.Count > 0 && !ReferenceEquals(InlineAliases(col.Expression, seen, emptySrc), col.Expression))
                return true;
            if (!string.IsNullOrEmpty(col.Alias) && !seen.ContainsKey(col.Alias))
                seen[col.Alias] = col.Expression;
        }
        return false;
    }

    /// <summary>
    /// The declared columns of an empty temp table or CTE, which yields no batch to take them from;
    /// without them <c>SELECT *</c> returned no columns at all. Null for any other source: asking a
    /// file or database for its schema costs a read, and those name their columns in an empty batch.
    /// </summary>
    private static async Task<List<string>?> DeclaredInMemoryColumnsAsync(SelectStatement stmt, IExecutionContext context)
    {
        var table = stmt.FromTable;
        if (table == null || table.Subquery != null || table.FunctionCall != null || table.TableOperators.Count > 0
            || (stmt.Joins is { Count: > 0 } && !SelectExecutionEngine.OnlyInnerOrLeftJoins(stmt))
            || table.ConnectionName != null || table.DatabaseName != null || table.SchemaName != null
            || string.IsNullOrEmpty(table.TableName))
            return null;
        if (!(context.LocalSources.TryGetValue(table.TableName, out var source)
              || context.Connections.TryGetValue(table.TableName, out source))
            || source is not InMemoryDataSource)
            return null;
        var declared = (await source.GetColumnsAsync(context.CancellationToken)).ToList();
        return declared.Count == 0 ? null : declared;
    }

    private static List<SelectColumn> ApplyLateralColumnAliases(List<SelectColumn> columns, List<string> sourceColumns)
    {
        var srcBase = new HashSet<string>(
            sourceColumns.Select(c => c.Contains('.') ? c.Split('.').Last() : c),
            StringComparer.OrdinalIgnoreCase);
        var aliasMap = new Dictionary<string, Expression>(StringComparer.OrdinalIgnoreCase);
        var result = new List<SelectColumn>(columns.Count);
        foreach (var col in columns)
        {
            var rewritten = aliasMap.Count > 0 ? InlineAliases(col.Expression, aliasMap, srcBase) : col.Expression;
            result.Add(ReferenceEquals(rewritten, col.Expression)
                ? col
                : new SelectColumn(rewritten, col.Alias) { Line = col.Line, Column = col.Column, EndLine = col.EndLine, EndColumn = col.EndColumn });
            if (!string.IsNullOrEmpty(col.Alias) && !srcBase.Contains(col.Alias) && !aliasMap.ContainsKey(col.Alias))
                aliasMap[col.Alias] = rewritten;
        }
        return result;
    }

    private static Expression InlineAliases(Expression expr, Dictionary<string, Expression> aliases, HashSet<string> srcBase)
    {
        switch (expr)
        {
            case IdentifierExpression id when !id.Name.Contains('.'):
                return !srcBase.Contains(id.Name) && aliases.TryGetValue(id.Name, out var repl) ? repl : expr;
            case BinaryExpression bin:
                {
                    var l = InlineAliases(bin.Left, aliases, srcBase);
                    var r = InlineAliases(bin.Right, aliases, srcBase);
                    return ReferenceEquals(l, bin.Left) && ReferenceEquals(r, bin.Right) ? expr : new BinaryExpression(l, bin.Operator, r);
                }
            case UnaryExpression un:
                {
                    var inner = InlineAliases(un.Expression, aliases, srcBase);
                    return ReferenceEquals(inner, un.Expression) ? expr : new UnaryExpression(un.Operator, inner);
                }
            case FunctionCallExpression fn:
                {
                    bool changed = false;
                    var newArgs = new List<Expression>(fn.Arguments.Count);
                    foreach (var arg in fn.Arguments) { var q = InlineAliases(arg, aliases, srcBase); newArgs.Add(q); if (!ReferenceEquals(q, arg)) changed = true; }
                    if (!changed) return expr;
                    return new FunctionCallExpression(fn.FunctionName, newArgs)
                    { IsDistinct = fn.IsDistinct, Window = fn.Window, WithinGroupOrderBy = fn.WithinGroupOrderBy, Filter = fn.Filter, IgnoreNulls = fn.IgnoreNulls, JsonTable = fn.JsonTable };
                }
            case InExpression inExpr when inExpr.Subquery == null:
                {
                    var l = InlineAliases(inExpr.Left, aliases, srcBase);
                    var r = InlineAliases(inExpr.Right, aliases, srcBase);
                    return ReferenceEquals(l, inExpr.Left) && ReferenceEquals(r, inExpr.Right) ? expr : new InExpression(l, r, inExpr.IsNot);
                }
            case BetweenExpression bt:
                {
                    var l = InlineAliases(bt.Left, aliases, srcBase);
                    var s = InlineAliases(bt.Start, aliases, srcBase);
                    var e = InlineAliases(bt.End, aliases, srcBase);
                    return ReferenceEquals(l, bt.Left) && ReferenceEquals(s, bt.Start) && ReferenceEquals(e, bt.End) ? expr : new BetweenExpression(l, s, e, bt.IsNot);
                }
            case IsNullExpression isn:
                {
                    var inner = InlineAliases(isn.Expression, aliases, srcBase);
                    return ReferenceEquals(inner, isn.Expression) ? expr : new IsNullExpression(inner, isn.Not);
                }
            case IsDistinctFromExpression idf:
                {
                    var l = InlineAliases(idf.Left, aliases, srcBase);
                    var r = InlineAliases(idf.Right, aliases, srcBase);
                    return ReferenceEquals(l, idf.Left) && ReferenceEquals(r, idf.Right) ? expr : new IsDistinctFromExpression(l, r, idf.Not);
                }
            case LikeExpression like:
                {
                    var l = InlineAliases(like.Left, aliases, srcBase);
                    return ReferenceEquals(l, like.Left) ? expr : new LikeExpression(l, like.Pattern, like.IsNot, like.EscapeChar, like.IsCaseInsensitive);
                }
            case CaseExpression ce:
                {
                    bool changed = false;
                    var whens = new List<(Expression, Expression)>(ce.WhenClauses.Count);
                    foreach (var (c, res) in ce.WhenClauses)
                    {
                        var qc = InlineAliases(c, aliases, srcBase);
                        var qr = InlineAliases(res, aliases, srcBase);
                        whens.Add((qc, qr));
                        if (!ReferenceEquals(qc, c) || !ReferenceEquals(qr, res)) changed = true;
                    }
                    var ni = ce.InputExpression != null ? InlineAliases(ce.InputExpression, aliases, srcBase) : null;
                    var ne = ce.ElseResult != null ? InlineAliases(ce.ElseResult, aliases, srcBase) : null;
                    if (!changed && ReferenceEquals(ni, ce.InputExpression) && ReferenceEquals(ne, ce.ElseResult)) return expr;
                    return new CaseExpression(whens, ne, ni);
                }
            default:
                return expr;
        }
    }

    /// <summary>A SELECT without FROM reads the one row of DUAL.</summary>
    private static bool IsWithoutTable(SelectStatement stmt) =>
        stmt.Joins.Count == 0 && stmt.FromTable is { Subquery: null, FunctionCall: null, ConnectionName: null } from
        && from.TableName.Equals("DUAL", StringComparison.OrdinalIgnoreCase);
}
