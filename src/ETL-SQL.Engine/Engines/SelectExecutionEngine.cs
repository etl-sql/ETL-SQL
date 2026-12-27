using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Execution;
using ETL_SQL.Core.Parser;
using ETL_SQL.Core.Planning;
using ETL_SQL.Data;
using ETL_SQL.Engine.Planning;
using ETL_SQL.Engine.Services;

namespace ETL_SQL.Engine.Engines;
/// <summary>
/// Encapsulates the multi-pass execution pipeline for complex SELECT statements
/// involving JOINS, AGGREGATES, WINDOW FUNCTIONS, and SORTING.
/// </summary>
public class SelectExecutionEngine
{
    private readonly IExecutionContext _context;
    private readonly ILogger _logger;
    private readonly JoinEngine _joinEngine;
    private readonly AggregateEngine _aggregateEngine;
    private readonly WindowEngine _windowEngine;
    private readonly ExternalWindowEngine _externalWindowEngine;

    // Per-query lease into the process-wide memory grant pool. Set for the duration of the
    // pipeline so the spill helpers can force an early spill under global memory pressure.
    private IMemoryGrantLease _memLease = UnlimitedMemoryGrantArbiter.Instance.AcquireLease();
    /// <summary>
    /// The source's columns, kept only when the rows data-quality validation sees are the source's
    /// rows: what an empty quarantine target is built from when no row arrives (#163).
    /// </summary>
    private IReadOnlyList<string>? _qualitySourceColumns;

    internal static bool OnlyInnerOrLeftJoins(SelectStatement stmt) =>
        stmt.Joins.All(j =>
            j.JoinType.Equals("INNER", StringComparison.OrdinalIgnoreCase)
            || j.JoinType.Equals("INNER JOIN", StringComparison.OrdinalIgnoreCase)
            || j.JoinType.Equals("JOIN", StringComparison.OrdinalIgnoreCase)
            || j.JoinType.Equals("LEFT", StringComparison.OrdinalIgnoreCase)
            || j.JoinType.Equals("LEFT JOIN", StringComparison.OrdinalIgnoreCase)
            || j.JoinType.Equals("LEFT OUTER", StringComparison.OrdinalIgnoreCase)
            || j.JoinType.Equals("LEFT OUTER JOIN", StringComparison.OrdinalIgnoreCase));

    public SelectExecutionEngine(IExecutionContext context, ILogger logger)
    {
        _context = context;
        _logger = logger;
        _aggregateEngine = new AggregateEngine(context, logger);
        _joinEngine = new JoinEngine(context, logger);
        _windowEngine = new WindowEngine(context, _aggregateEngine);
        _externalWindowEngine = new ExternalWindowEngine(context, _windowEngine, logger);
    }

    /// <param name="sourceColumns">
    /// The source's declared columns, when known. They reach data-quality validation only where
    /// the rows it validates are the source's rows (#163); see <see cref="_qualitySourceColumns"/>.
    /// </param>
    public async IAsyncEnumerable<DataTable> ExecuteHeavyPipeline(
        SelectStatement stmt,
        IAsyncEnumerable<DataTable> sourceBatches,
        List<SelectColumn> finalColumns,
        List<string> colNames,
        IReadOnlyList<string>? sourceColumns = null)
    {
        using var pipelineCursorScope = PipelineCursorScope.EnterDeferred();
        // Hold a grant-pool lease for the lifetime of in-memory probe/row buffers; released when
        // transitioning to external engines or when the consumer finishes or abandons enumeration.
        _memLease = _context.MemoryArbiter.AcquireLease();
        try
        {
            await foreach (var batch in ExecuteHeavyPipelineCore(stmt, sourceBatches, finalColumns, colNames, sourceColumns))
                yield return batch;
        }
        finally
        {
            _memLease.Dispose();
            _memLease = UnlimitedMemoryGrantArbiter.Instance.AcquireLease();
        }
    }

    private async IAsyncEnumerable<DataTable> ExecuteHeavyPipelineCore(
        SelectStatement stmt,
        IAsyncEnumerable<DataTable> sourceBatches,
        List<SelectColumn> finalColumns,
        List<string> colNames,
        IReadOnlyList<string>? sourceColumns)
    {
        // Keep Top-N's admitted bytes reserved through projection, or until its prefix spills.
        // Moving a reservation to another lease can fail under concurrent process pressure.
        using var topNLease = _context.MemoryArbiter.AcquireLease();
        // Qualify bare identifiers (e.g. col → alias.col) so the predicate optimizer
        // can attribute each predicate to the correct source alias.
        stmt = await IdentifierQualifier.QualifyAsync(stmt, _context);
        stmt = await SemiJoinPushdownOptimizer.OptimizeAsync(stmt, _context);

        // Logical optimizer: classify WHERE predicates by scope and promote eligible
        // CROSS JOIN → INNER JOIN rewrites (subsumes CrossJoinPredicatePushdown).
        var logicalPlan = PredicatePushdownOptimizer.Optimize(stmt);
        stmt = logicalPlan.Statement;

        string fromName = stmt.FromTable.Alias ?? stmt.FromTable.TableName;
        bool seedReplayProvenance = stmt.Joins.Count > 0;
        string? replaySourceTable = seedReplayProvenance
            ? stmt.FromTable.GetSourceTables().FirstOrDefault() ?? stmt.FromTable.ToSql()
            : null;
        bool hasAggInColumns = stmt.Columns.Any(c => _aggregateEngine.IsAggregate(c.Expression));
        // A window function can also stand only in QUALIFY (#354) or ORDER BY (#428).
        bool hasWindow = stmt.Columns.Any(c => _windowEngine.IsWindowFunction(c.Expression))
            || WindowEngine.ContainsWindowFunction(stmt.QualifyClause)
            || stmt.OrderBy is { } order && order.Any(item => WindowEngine.ContainsWindowFunction(item.Expression));
        bool hasGroupBy = stmt.GroupBy != null || stmt.GroupingSet != null;
        // The optimizer below needs the names of the source.
        var sourceStatement = stmt;
        List<SelectColumn> hiddenKeys = [];
        if (hasWindow && (hasAggInColumns || hasGroupBy))
        {
            var groupedWindows = new GroupedWindows(stmt, finalColumns, sourceColumns);
            finalColumns = finalColumns.Select(groupedWindows.Rewrite).ToList();
            stmt = stmt with
            {
                Columns = finalColumns,
                QualifyClause = stmt.QualifyClause == null ? null : groupedWindows.Rewrite(WithWindowAliases(stmt.QualifyClause, finalColumns)),
                OrderBy = stmt.OrderBy?.Select(item => WindowEngine.ContainsWindowFunction(item.Expression) ? item.On(groupedWindows.Rewrite(item.Expression)) : item).ToList(),
            };
            hiddenKeys = groupedWindows.HiddenKeys;
        }
        else if (stmt.QualifyClause != null)
            stmt = stmt with { QualifyClause = WithWindowAliases(stmt.QualifyClause, stmt.Columns) };

        // Aggregation calculates only what its columns need, so it also gets the window functions in QUALIFY (#354) and ORDER BY.
        List<FunctionCallExpression> qualifyWindows = [.. WindowEngine.CollectWindowCalls(stmt.QualifyClause),
            .. (stmt.OrderBy ?? []).SelectMany(item => WindowEngine.CollectWindowCalls(item.Expression))];
        List<SelectColumn> aggregateColumns = qualifyWindows.Count + hiddenKeys.Count == 0
            ? finalColumns : [.. finalColumns, .. qualifyWindows.Select(window => new SelectColumn(window)), .. hiddenKeys];
        List<string> aggregateNames = qualifyWindows.Count + hiddenKeys.Count == 0
            ? colNames : [.. colNames, .. qualifyWindows.Select((_, i) => $"__qualify_{i}"), .. hiddenKeys.Select(key => key.Alias!)];
        bool hasPreEvaluatedColumns = hasAggInColumns || hasWindow || hasGroupBy;
        // COMPAT_BREAK: 0.24 — grouping gives rows that have the output columns. A window function only adds its result to the source row, where the
        // name of an output column can be another column: SELECT UPPER(name) AS name (#428).
        bool rowsHaveResults = hasAggInColumns || hasGroupBy;
        // A quarantined row is the row validation saw. Without joins, aggregation or windows that is
        // the source row, so the source's columns are its columns. For INNER and LEFT joins (#253) the
        // FROM-side source row is always the driving capture schema, so with no input rows we pass
        // sourceColumns. RIGHT/FULL/CROSS joins, aggregates and windows have no fixed single-side
        // schema without a row, so none is passed on.
        _qualitySourceColumns = (stmt.Joins.Count == 0 || OnlyInnerOrLeftJoins(stmt)) && !hasPreEvaluatedColumns ? sourceColumns : null;
        bool distinctApplied = false;
        bool orderApplied = false;

        _logger.Debug("[PIPELINE] Initializing Multi-Pass Engine Pipeline for {TableName}", fromName);

        var qualifier = new QualifiedRowLayout(fromName, logicalPlan.RequiredColumns);
        var inputStream = sourceBatches.SelectMany(b => b.Rows.Select(r =>
        {
            // Rows held by their schema qualify into one cached layout; others keep the per-column
            // path. Either way the result is a new row the pipeline owns, as Clone() gave before.
            var qualified = qualifier.TryQualify(r);
            if (qualified != null)
            {
                qualified.MayLackColumns = r.MayLackColumns;
                qualified.DataQualityReplayProvenance = r.DataQualityReplayProvenance is { } provenance
                    ? provenance with { SourceRow = provenance.SourceRow.CloneWithoutReplayProvenance() }
                    : null;
                if (seedReplayProvenance)
                {
                    qualified.DataQualityReplayProvenance ??= new DataQualityReplayProvenance(
                        replaySourceTable!,
                        r.CloneWithoutReplayProvenance());
                }
                return qualified;
            }

            var cloned = r.Clone();
            if (seedReplayProvenance)
            {
                cloned.DataQualityReplayProvenance ??= new DataQualityReplayProvenance(
                    replaySourceTable!,
                    r.CloneWithoutReplayProvenance());
            }
            foreach (var colName in r.GetColumnNames())
            {
                // Only qualify if not already qualified
                if (!colName.Contains("."))
                    cloned[$"{fromName}.{colName}"] = r[colName];
            }
            return cloned;
        }).ToAsyncEnumerable());

        List<Row> allRows;
        bool whereApplied = false;
        bool aggregateApplied = false;
        bool windowApplied = false;
        // Phase 7: Tracks a lazy stream from an external engine (aggregate or window).
        // Downstream stages consume it directly without materializing, unless forced by QUALIFY,
        // ORDER BY without LIMIT, or the final projection loop.
        IAsyncEnumerable<Row>? externalEngineStream = null;

        async Task MaterializeEngineStream()
        {
            if (externalEngineStream != null)
            {
                allRows = await externalEngineStream.ToListAsync();
                externalEngineStream = null;
            }
        }

        // Optimization for streaming aggregates
        bool streamAggregate = (stmt.Joins == null || stmt.Joins.Count == 0)
            && !hasWindow
            && (stmt.GroupBy != null || stmt.GroupingSet != null || hasAggInColumns);

        if (stmt.Joins != null && stmt.Joins.Count > 0)
        {
            // Phase 6: Stream the left side through hash-built right tables (O(right_size) space).
            // Each join's right side is fully buffered into a hash table; the left side (arbitrarily
            // large) streams through without pre-buffering. When a right side exceeds the memory
            // grant, StreamSingleJoin automatically delegates to ExternalJoinEngine for that pair.
            // Intentional materialization: GROUP BY / WINDOW / ORDER BY require random access.

            // Phase 4 (runtime): Apply LeftSingle predicates to the input stream before any hash
            // table is built, unless a RIGHT or FULL outer join needs all left rows to decide matches
            // (filtering a null-extended left side pre-join would turn non-matching left rows into
            // synthetic unmatched right rows).
            // COMPAT_BREAK: 0.23.0 — preserve matches before filtering a null-extended left side.
            bool hasRightOrFullOuterJoin = stmt.Joins.Any(j =>
                j.JoinType.Contains("RIGHT", StringComparison.OrdinalIgnoreCase)
                || j.JoinType.Contains("FULL", StringComparison.OrdinalIgnoreCase));
            var leftPreds = hasRightOrFullOuterJoin
                ? new List<Expression>()
                : PredicatePushdownOptimizer.GetSingleSourcePredicates(logicalPlan, fromName)
                    .Select(p => p.Predicate).ToList();
            var joinInput = leftPreds.Count > 0
                ? WhereStream(inputStream, CombineAnds(leftPreds), _context)
                : inputStream;

            bool canStreamJoinToProjection =
                !hasPreEvaluatedColumns
                && stmt.QualifyClause == null
                && (stmt.OrderBy == null || stmt.OrderBy.Count == 0)
                && !stmt.IsDistinct
                && !stmt.IsTopPercent;

            if (canStreamJoinToProjection)
            {
                RecordRowPipelineDecision("select.join-projection", PlanDecisionOutcome.Accepted,
                    "Join output can stream directly to projection.",
                    ("executionMode", "streaming"),
                    ("stage", "join-projection"));
                IAsyncEnumerable<Row> joinedStream = _joinEngine.ApplyJoinsStreaming(joinInput, stmt.Joins, stmt, logicalPlan.RequiredColumns);
                if (!whereApplied && stmt.WhereClause != null)
                {
                    joinedStream = WhereStream(joinedStream, stmt.WhereClause, _context);
                    whereApplied = true;
                }

                await foreach (var projectedBatch in ProjectAndBatch(
                    ApplyLimitsStream(joinedStream, stmt),
                    stmt,
                    finalColumns,
                    colNames,
                    hasPreEvaluatedColumns,
                    canDeferWhere: false))
                    yield return projectedBatch;
                yield break;
            }

            RecordRowPipelineDecision("select.join-blocking", PlanDecisionOutcome.Degraded,
                "Join output requires a blocking downstream stage.",
                PlanDecisionReasonCodes.SemanticGuard,
                ("executionMode", "blocking"),
                ("stage", hasGroupBy || hasAggInColumns ? "join-aggregate" : hasWindow ? "join-window" : "join-materialize"),
                ("fallbackDestination", "blocking-row-pipeline"));
            IAsyncEnumerable<Row> blockingJoinStream = _joinEngine.ApplyJoinsStreaming(joinInput, stmt.Joins, stmt, logicalPlan.RequiredColumns);
            if (!whereApplied && stmt.WhereClause != null)
            {
                blockingJoinStream = WhereStream(blockingJoinStream, stmt.WhereClause, _context);
                whereApplied = true;
            }

            if (hasGroupBy || hasAggInColumns)
            {
                var bufferedJoinRows = new List<Row>();
                var joinEnumerator = blockingJoinStream.GetAsyncEnumerator();
                bool joinEnumeratorHandedOff = false;
                try
                {
                    long grantBytes = (long)_context.EffectiveOperatorMemoryGrantMB * 1024 * 1024;
                    while (bufferedJoinRows.Count < _context.JoinSpillThreshold && await joinEnumerator.MoveNextAsync())
                    {
                        bufferedJoinRows.Add(joinEnumerator.Current);
                        if (bufferedJoinRows.Count % 1000 == 0
                            && RowWidthEstimator.EstimateTotalBytes(bufferedJoinRows) > grantBytes)
                            break;
                    }

                    var bufferedBytes = RowWidthEstimator.EstimateTotalBytes(bufferedJoinRows);
                    var needsSpill = bufferedJoinRows.Count >= _context.JoinSpillThreshold
                        || bufferedBytes > grantBytes
                        || _memLease.RegisterAndCheckSpill(bufferedBytes);
                    if (needsSpill)
                    {
                        RecordRowPipelineDecision("select.join-aggregate", PlanDecisionOutcome.Degraded,
                            "Join aggregate exceeded the in-memory admission probe; routing to external aggregate.",
                            ("executionMode", "external-streaming"),
                            ("stage", "join-aggregate"),
                            ("bufferedRows", bufferedJoinRows.Count.ToString()),
                            ("bufferedBytes", bufferedBytes.ToString()),
                            ("grantBytes", grantBytes.ToString()),
                            ("rowThreshold", _context.JoinSpillThreshold.ToString()),
                            ("fallbackDestination", "ExternalAggregate"));
                        var externalAggregate = new ExternalAggregateEngine(_context, _logger);
                        var aggregateInput = PrependRows(bufferedJoinRows, ContinueStreamAndDispose(joinEnumerator));
                        joinEnumeratorHandedOff = true;
                        externalEngineStream = externalAggregate.ApplyAggregationExternal(
                            aggregateInput, stmt.GroupBy, aggregateColumns, aggregateNames, stmt.HavingClause, stmt.GroupingSet);
                        allRows = [];
                        ResetProbeMemoryLease();
                    }
                    else
                    {
                        try
                        {
                            allRows = await _aggregateEngine.ApplyAggregation(
                                bufferedJoinRows.ToAsyncEnumerable(), stmt.GroupBy, aggregateColumns, aggregateNames,
                                stmt.HavingClause, stmt.GroupingSet, MemoryGovernor.Ceiling(_context));
                        }
                        catch (AggregateMemoryPressureException)
                        {
                            RecordRowPipelineDecision("select.join-aggregate", PlanDecisionOutcome.Degraded,
                                "In-memory join aggregate exceeded memory budget; routing to external aggregate.",
                                PlanDecisionReasonCodes.MemoryAdmissionRejected,
                                ("executionMode", "external-streaming"),
                                ("stage", "join-aggregate"),
                                ("fallbackDestination", "ExternalAggregate"));
                            var externalAggregate = new ExternalAggregateEngine(_context, _logger);
                            externalEngineStream = externalAggregate.ApplyAggregationExternal(
                                bufferedJoinRows.ToAsyncEnumerable(), stmt.GroupBy, aggregateColumns, aggregateNames,
                                stmt.HavingClause, stmt.GroupingSet,
                                knownRowCount: bufferedJoinRows.Count,
                                knownInputBytes: bufferedBytes);
                            allRows = [];
                        }
                    }
                    aggregateApplied = true;
                }
                finally
                {
                    if (!joinEnumeratorHandedOff)
                        await joinEnumerator.DisposeAsync();
                }
            }
            else if (hasWindow)
            {
                var bufferedJoinRows = new List<Row>();
                var joinEnumerator = blockingJoinStream.GetAsyncEnumerator();
                bool joinEnumeratorHandedOff = false;
                try
                {
                    long grantBytes = (long)_context.EffectiveOperatorMemoryGrantMB * 1024 * 1024;
                    while (bufferedJoinRows.Count < _context.WindowSpillThreshold && await joinEnumerator.MoveNextAsync())
                    {
                        bufferedJoinRows.Add(joinEnumerator.Current);
                        if (bufferedJoinRows.Count % 1000 == 0
                            && RowWidthEstimator.EstimateTotalBytes(bufferedJoinRows) > grantBytes)
                            break;
                    }

                    var bufferedBytes = RowWidthEstimator.EstimateTotalBytes(bufferedJoinRows);
                    var needsSpill = bufferedJoinRows.Count >= _context.WindowSpillThreshold
                        || bufferedBytes > grantBytes
                        || _memLease.RegisterAndCheckSpill(bufferedBytes);
                    if (needsSpill)
                    {
                        RecordRowPipelineDecision("select.join-window", PlanDecisionOutcome.Degraded,
                            "Join window input exceeded the in-memory admission probe; routing to external window.",
                            ("executionMode", "external-streaming"),
                            ("stage", "join-window"),
                            ("bufferedRows", bufferedJoinRows.Count.ToString()),
                            ("bufferedBytes", bufferedBytes.ToString()),
                            ("grantBytes", grantBytes.ToString()),
                            ("rowThreshold", _context.WindowSpillThreshold.ToString()),
                            ("fallbackDestination", "ExternalWindow"));
                        var windowInput = PrependRows(bufferedJoinRows, ContinueStreamAndDispose(joinEnumerator));
                        joinEnumeratorHandedOff = true;
                        externalEngineStream = _externalWindowEngine.ApplyWindowFunctionsExternal(windowInput, stmt);
                        allRows = [];
                        ResetProbeMemoryLease();
                        windowApplied = true;
                    }
                    else
                    {
                        allRows = bufferedJoinRows;
                    }
                }
                finally
                {
                    if (!joinEnumeratorHandedOff)
                        await joinEnumerator.DisposeAsync();
                }
            }
            else
            {
                allRows = await blockingJoinStream.ToListAsync();

                // Drop columns not referenced by downstream clauses before blocking stages.
                PruneColumns(allRows, logicalPlan.RequiredColumns);
            }
        }
        else if (streamAggregate)
        {
            IAsyncEnumerable<Row> aggInput = inputStream;
            if (stmt.WhereClause != null)
            {
                aggInput = WhereStream(inputStream, stmt.WhereClause, _context);
                whereApplied = true;
            }

            // A scalar aggregate with fixed-size states needs O(1) memory, so it streams the whole input:
            // partitioning it to disk (the probe below) would write every row for one running count.
            bool scalarConstantMemory = (stmt.GroupBy == null || stmt.GroupBy.Count == 0)
                && (stmt.GroupingSet == null || stmt.GroupingSet.Type == GroupingSetType.None)
                && _aggregateEngine.HasOnlyConstantMemoryAggregates(
                    finalColumns.Select(c => c.Expression).Append(stmt.HavingClause));
            if (scalarConstantMemory)
            {
                RecordRowPipelineDecision("select.aggregate-stream", PlanDecisionOutcome.Accepted,
                    "Scalar aggregate with constant-memory states streams in memory.",
                    ("executionMode", "streaming"),
                    ("stage", "scalar-aggregate"));
                try
                {
                    allRows = await _aggregateEngine.ApplyAggregation(
                        aggInput, stmt.GroupBy, aggregateColumns, aggregateNames, stmt.HavingClause, stmt.GroupingSet,
                        MemoryGovernor.Ceiling(_context));
                }
                catch (AggregateMemoryPressureException)
                {
                    MemoryGovernor.EnforcePolicy(
                        _context,
                        "Scalar aggregation exceeded the memory governor ceiling (Engine:TotalMemoryGrantMB / OperatorMemoryGrantMB).");
                    allRows = await _aggregateEngine.ApplyAggregation(
                        aggInput, stmt.GroupBy, aggregateColumns, aggregateNames, stmt.HavingClause, stmt.GroupingSet);
                }
            }
            else
            {
                var bufferedForSpill = new List<Row>();
                var enumerator = aggInput.GetAsyncEnumerator();
                bool enumeratorHandedOff = false;
                try
                {
                    int count = 0;
                    long aggGrantBytes = (long)_context.EffectiveOperatorMemoryGrantMB * 1024 * 1024;
                    while (count < _context.JoinSpillThreshold && await enumerator.MoveNextAsync())
                    {
                        bufferedForSpill.Add(enumerator.Current);
                        count++;
                        // Early spill if byte grant exceeded before the row-count backstop fires.
                        if (count % 1000 == 0 && RowWidthEstimator.EstimateTotalBytes(bufferedForSpill) > aggGrantBytes)
                            break;
                    }

                    long aggBufferedBytes = RowWidthEstimator.EstimateTotalBytes(bufferedForSpill);
                    bool aggNeedsSpill = count >= _context.JoinSpillThreshold
                        || aggBufferedBytes > aggGrantBytes
                        // Global pressure: spill if holding this buffer would breach the process-wide pool.
                        || _memLease.RegisterAndCheckSpill(aggBufferedBytes);
                    if (aggNeedsSpill)
                    {
                        RecordRowPipelineDecision("select.aggregate-stream", PlanDecisionOutcome.Degraded,
                            "Streaming aggregate admission probe exceeded the in-memory budget; routing to external aggregate.",
                            ("executionMode", "external-streaming"),
                            ("stage", "aggregate"),
                            ("bufferedRows", count.ToString()),
                            ("bufferedBytes", aggBufferedBytes.ToString()),
                            ("grantBytes", aggGrantBytes.ToString()),
                            ("rowThreshold", _context.JoinSpillThreshold.ToString()),
                            ("fallbackDestination", "ExternalAggregate"));
                        _logger.Info("[SELECT] Aggregate threshold reached ({Count} rows, grant={GrantMB} MB). Switching to ExternalAggregateEngine.", count, _context.EffectiveOperatorMemoryGrantMB);
                        var externalAgg = new ExternalAggregateEngine(_context, _logger);
                        var combinedStream = PrependRows(bufferedForSpill, ContinueStreamAndDispose(enumerator));
                        enumeratorHandedOff = true;
                        externalEngineStream = externalAgg.ApplyAggregationExternal(combinedStream, stmt.GroupBy, aggregateColumns, aggregateNames, stmt.HavingClause, stmt.GroupingSet);
                        allRows = [];
                        ResetProbeMemoryLease();
                    }
                    else
                    {
                        try
                        {
                            allRows = await _aggregateEngine.ApplyAggregation(
                                bufferedForSpill.ToAsyncEnumerable(), stmt.GroupBy, aggregateColumns, aggregateNames,
                                stmt.HavingClause, stmt.GroupingSet, MemoryGovernor.Ceiling(_context));
                        }
                        catch (AggregateMemoryPressureException)
                        {
                            RecordRowPipelineDecision("select.aggregate-stream", PlanDecisionOutcome.Degraded,
                                "In-memory aggregate exceeded the memory ceiling; routing to external aggregate.",
                                PlanDecisionReasonCodes.MemoryAdmissionRejected,
                                ("executionMode", "external-streaming"),
                                ("stage", "aggregate"),
                                ("fallbackDestination", "ExternalAggregate"));
                            var externalAgg = new ExternalAggregateEngine(_context, _logger);
                            externalEngineStream = externalAgg.ApplyAggregationExternal(
                                bufferedForSpill.ToAsyncEnumerable(), stmt.GroupBy, aggregateColumns, aggregateNames,
                                stmt.HavingClause, stmt.GroupingSet,
                                knownRowCount: bufferedForSpill.Count,
                                knownInputBytes: aggBufferedBytes);
                            allRows = [];
                        }
                    }
                }
                finally
                {
                    if (!enumeratorHandedOff)
                        await enumerator.DisposeAsync();
                }
            }
        }
        else
        {
            // Phase 3: Top-N heap — when ORDER BY + LIMIT is present with no blocking
            // aggregate / window / qualify / distinct, stream rows through a size-N heap
            // instead of materializing then full-sorting. O(n log N) time, O(N) space.
            bool canTopN = stmt.OrderBy != null && stmt.OrderBy.Count > 0
                && !stmt.IsTopPercent && !stmt.WithTies && !stmt.IsDistinct
                && stmt.QualifyClause == null && !hasAggInColumns && !hasWindow
                && (stmt.LimitCount != null || stmt.TopCount != null);

            if (canTopN)
            {
                RecordRowPipelineDecision("select.topn", PlanDecisionOutcome.Accepted,
                    "ORDER BY with LIMIT/TOP can use bounded Top-N heap.",
                    ("executionMode", "streaming"),
                    ("stage", "top-n"));
                int limit = Convert.ToInt32(await _context.EvaluateValue(
                    stmt.LimitCount ?? stmt.TopCount!, new Row()));
                int topOffset = stmt.Offset != null
                    ? Convert.ToInt32(await _context.EvaluateValue(stmt.Offset, new Row()))
                    : 0;

                var src = !whereApplied && stmt.WhereClause != null
                    ? WhereStream(inputStream, stmt.WhereClause, _context)
                    : inputStream;
                if (!whereApplied && stmt.WhereClause != null) whereApplied = true;

                var topNResult = await TopNFromStream(src, stmt.OrderBy!, colNames, finalColumns, limit, topOffset, hasPreEvaluatedColumns, topNLease);
                orderApplied = true;
                if (topNResult.ExternalStream != null)
                {
                    externalEngineStream = topNResult.ExternalStream;
                    allRows = [];
                }
                else
                {
                    allRows = topNResult.Rows!;
                }
            }
            else
            {
                var canHybridFullSort = stmt.OrderBy is { Count: > 0 }
                    && !stmt.IsDistinct
                    && stmt.QualifyClause == null && !hasAggInColumns && !hasWindow
                    && (stmt.LimitCount == null && stmt.TopCount == null || stmt.IsTopPercent || stmt.WithTies);
                if (canHybridFullSort)
                {
                    var sortInput = !whereApplied && stmt.WhereClause != null
                        ? WhereStream(inputStream, stmt.WhereClause, _context)
                        : inputStream;
                    if (!whereApplied && stmt.WhereClause != null) whereApplied = true;

                    var sortPrefix = new List<Row>();
                    var sortEnumerator = sortInput.GetAsyncEnumerator();
                    bool sortEnumeratorHandedOff = false;
                    try
                    {
                        while (sortPrefix.Count < _context.ExternalSortChunkSize && await sortEnumerator.MoveNextAsync())
                            sortPrefix.Add(sortEnumerator.Current);
                        if (sortPrefix.Count >= _context.ExternalSortChunkSize)
                        {
                            RecordRowPipelineDecision("select.sort-probe", PlanDecisionOutcome.Degraded,
                                "ORDER BY exceeded the in-memory prefix probe; deferring to external sort.",
                                ("executionMode", "external-streaming"),
                                ("stage", "sort"),
                                ("bufferedRows", sortPrefix.Count.ToString()),
                                ("rowThreshold", _context.ExternalSortChunkSize.ToString()),
                                ("fallbackDestination", "ExternalSort"));
                            externalEngineStream = PrependRows(sortPrefix, ContinueStreamAndDispose(sortEnumerator));
                            sortEnumeratorHandedOff = true;
                            allRows = [];
                        }
                        else
                        {
                            RecordRowPipelineDecision("select.sort-probe", PlanDecisionOutcome.Accepted,
                                "ORDER BY input fit inside the in-memory prefix probe.",
                                ("executionMode", "blocking"),
                                ("stage", "sort"),
                                ("bufferedRows", sortPrefix.Count.ToString()),
                                ("rowThreshold", _context.ExternalSortChunkSize.ToString()));
                            allRows = sortPrefix;
                        }
                    }
                    finally
                    {
                        if (!sortEnumeratorHandedOff)
                            await sortEnumerator.DisposeAsync();
                    }
                }
                else
                {
                    var canStreamDistinctSource = stmt.IsDistinct
                        && stmt.QualifyClause == null && !hasAggInColumns && !hasWindow;
                    // Window queries: prefix-buffer hybrid (mirrors the sort hybrid above). Small inputs
                    // stay in-memory (the in-memory window engine normalizes partition values); large
                    // inputs stream through the external window engine, which partitions/spills internally
                    // (ProcessBucketDeepSpill streams ranking funcs). This avoids materializing the whole
                    // input into allRows — the dominant memory cost at scale (ROW_NUMBER over one huge
                    // partition was OOMing).
                    // Grouping comes first, so a grouped query must not take this path (#355).
                    bool canHybridWindow = hasWindow && !hasGroupBy && !hasAggInColumns && stmt.QualifyClause == null;
                    if (canStreamDistinctSource)
                    {
                        externalEngineStream = !whereApplied && stmt.WhereClause != null
                            ? WhereStream(inputStream, stmt.WhereClause, _context)
                            : inputStream;
                        if (!whereApplied && stmt.WhereClause != null) whereApplied = true;
                        allRows = [];
                    }
                    else if (canHybridWindow)
                    {
                        var winInput = !whereApplied && stmt.WhereClause != null
                            ? WhereStream(inputStream, stmt.WhereClause, _context)
                            : inputStream;
                        if (!whereApplied && stmt.WhereClause != null) whereApplied = true;

                        var winPrefix = new List<Row>();
                        long winBytes = 0;
                        long winCeiling = MemoryGovernor.Ceiling(_context);
                        var winEnumerator = winInput.GetAsyncEnumerator(_context.CancellationToken);
                        bool winHandedOff = false;
                        int winCap = Math.Max(1, _context.WindowSpillThreshold);
                        bool winExceeded = false;
                        try
                        {
                            while (winPrefix.Count < winCap && await winEnumerator.MoveNextAsync())
                            {
                                var r = winEnumerator.Current;
                                winPrefix.Add(r);
                                winBytes = checked(winBytes + r.EstimateHeapBytes());
                                if ((winCeiling > 0 && winBytes > winCeiling) || _memLease.RegisterAndCheckSpill(winBytes))
                                {
                                    winExceeded = true;
                                    break;
                                }
                            }
                            if (winPrefix.Count >= winCap || winExceeded)
                            {
                                RecordRowPipelineDecision("select.window-probe", PlanDecisionOutcome.Degraded,
                                    "Window input exceeded the in-memory prefix probe; routing to external window.",
                                    ("executionMode", "external-streaming"),
                                    ("stage", "window"),
                                    ("bufferedRows", winPrefix.Count.ToString()),
                                    ("rowThreshold", winCap.ToString()),
                                    ("fallbackDestination", "ExternalWindow"));
                                externalEngineStream = PrependRows(winPrefix, ContinueStreamAndDispose(winEnumerator));
                                winHandedOff = true;
                                allRows = [];
                                ResetProbeMemoryLease();
                            }
                            else
                            {
                                RecordRowPipelineDecision("select.window-probe", PlanDecisionOutcome.Accepted,
                                    "Window input fit inside the in-memory prefix probe.",
                                    ("executionMode", "blocking"),
                                    ("stage", "window"),
                                    ("bufferedRows", winPrefix.Count.ToString()),
                                    ("rowThreshold", winCap.ToString()));
                                allRows = winPrefix;
                            }
                        }
                        finally
                        {
                            if (!winHandedOff) await winEnumerator.DisposeAsync();
                        }
                    }
                    else
                    {
                        allRows = new List<Row>();
                        if (!whereApplied && stmt.WhereClause != null)
                        {
                            // Apply WHERE during materialization so unmatched rows are never buffered.
                            await foreach (var r in WhereStream(inputStream, stmt.WhereClause, _context))
                                allRows.Add(r);
                            whereApplied = true;
                        }
                        else
                        {
                            await foreach (var r in inputStream) allRows.Add(r);
                        }
                    }
                }
            }
        }

        // 1. WHERE
        // When no post-WHERE stage needs all rows upfront (no GROUP BY, WINDOW, QUALIFY,
        // ORDER BY, LIMIT, or DISTINCT), defer the filter to the projection loop so we avoid
        // allocating a second List<Row> copy of the join output.
        bool canDeferWhere = !whereApplied && stmt.WhereClause != null
            && !(stmt.GroupBy != null || stmt.GroupingSet != null || hasAggInColumns)
            && !hasWindow
            && stmt.QualifyClause == null
            && (stmt.OrderBy == null || stmt.OrderBy.Count == 0)
            && stmt.Offset == null && stmt.LimitCount == null && stmt.TopCount == null
            && !stmt.IsDistinct;

        if (!whereApplied && !canDeferWhere && stmt.WhereClause != null)
        {
            var filtered = new List<Row>();
            var compiledWhere = RowExpressionCompiler.TryCompilePredicate(_context, stmt.WhereClause, out var wherePredicate)
                ? wherePredicate
                : null;
            foreach (var r in allRows)
            {
                var passesWhere = compiledWhere != null
                    ? compiledWhere(r)
                    : await _context.EvaluateCondition(stmt.WhereClause, r);
                if (passesWhere) filtered.Add(r);
            }
            allRows = filtered;
        }

        // 2. GROUP BY
        if (!streamAggregate && !aggregateApplied && (stmt.GroupBy != null || stmt.GroupingSet != null || hasAggInColumns))
        {
            if (ShouldSpill(allRows))
            {
                var externalAgg = new ExternalAggregateEngine(_context, _logger);
                // Phase 7: Keep as lazy stream; WINDOW can chain directly; QUALIFY or full ORDER BY forces materialization.
                externalEngineStream = externalAgg.ApplyAggregationExternal(
                    allRows.ToAsyncEnumerable(), stmt.GroupBy, aggregateColumns, aggregateNames,
                    stmt.HavingClause, stmt.GroupingSet,
                    knownRowCount: allRows.Count,
                    knownInputBytes: RowWidthEstimator.EstimateTotalBytes(allRows));
                allRows = [];
                ResetProbeMemoryLease();
            }
            else
            {
                try
                {
                    allRows = await _aggregateEngine.ApplyAggregation(
                        allRows.ToAsyncEnumerable(), stmt.GroupBy, aggregateColumns, aggregateNames,
                        stmt.HavingClause, stmt.GroupingSet, MemoryGovernor.Ceiling(_context));
                }
                catch (AggregateMemoryPressureException)
                {
                    var externalAgg = new ExternalAggregateEngine(_context, _logger);
                    externalEngineStream = externalAgg.ApplyAggregationExternal(
                        allRows.ToAsyncEnumerable(), stmt.GroupBy, aggregateColumns, aggregateNames,
                        stmt.HavingClause, stmt.GroupingSet,
                        knownRowCount: allRows.Count,
                        knownInputBytes: RowWidthEstimator.EstimateTotalBytes(allRows));
                    allRows = [];
                    ResetProbeMemoryLease();
                }
            }
        }

        // 3. WINDOW FUNCTIONS
        var postWhereRequired = whereApplied
            ? RequiredColumnAnalyzer.Analyze(sourceStatement, includeWhere: false)
            : logicalPlan.RequiredColumns;
        bool canPrunePostWhere = whereApplied
            && postWhereRequired != null
            && logicalPlan.RequiredColumns != null
            && postWhereRequired.Count < logicalPlan.RequiredColumns.Count;
        // Source-column pruning only applies to pre-projection rows. Once GROUP BY / aggregation
        // has replaced source columns with projected aliases/expressions, pruning by source names
        // strips aggregated output columns.
        bool canPruneBeforeWindow = canPrunePostWhere && !hasGroupBy && !hasAggInColumns;

        if (hasWindow && !windowApplied)
        {
            if (externalEngineStream != null)
            {
                // Phase 7: External agg output streams directly into the window engine —
                // no intermediate materialization. The result stays lazy until QUALIFY or ORDER BY forces it.
                var windowInput = canPruneBeforeWindow
                    ? ProjectRequiredStream(externalEngineStream, postWhereRequired!)
                    : externalEngineStream;
                externalEngineStream = _externalWindowEngine.ApplyWindowFunctionsExternal(windowInput, stmt);
            }
            else if (ShouldSpillWindow(allRows))
            {
                _logger.WriteLine($"HYPER-SCALE: Switching to ExternalWindowEngine. Row count {allRows.Count} >= threshold {_context.WindowSpillThreshold}. Session: {_context.SessionId}", ConsoleColor.Yellow);
                var windowInput = canPruneBeforeWindow
                    ? ProjectRequiredStream(allRows.ToAsyncEnumerable(), postWhereRequired!)
                    : allRows.ToAsyncEnumerable();
                externalEngineStream = _externalWindowEngine.ApplyWindowFunctionsExternal(
                    windowInput, stmt,
                    knownRowCount: allRows.Count,
                    knownInputBytes: RowWidthEstimator.EstimateTotalBytes(allRows));
                allRows = [];
                ResetProbeMemoryLease();
            }
            else
            {
                allRows = await _windowEngine.ApplyWindowFunctions(allRows, stmt);
            }

            if (rowsHaveResults)
            {
                if (externalEngineStream != null) externalEngineStream = FillWindowColumns(externalEngineStream, finalColumns, colNames);
                else allRows = await FillWindowColumns(allRows.ToAsyncEnumerable(), finalColumns, colNames).ToListAsync();
            }
        }

        // 4. QUALIFY
        if (stmt.QualifyClause != null)
        {
            if (externalEngineStream != null)
            {
                externalEngineStream = QualifyStream(externalEngineStream, stmt);
            }
            else
            {
                var filtered = new List<Row>();
                var compiledQualify = TryCompileQualify(stmt.QualifyClause!, out var qualifyPredicate)
                    ? qualifyPredicate
                    : null;
                foreach (var r in allRows)
                {
                    var passesQualify = compiledQualify != null
                        ? compiledQualify(r)
                        : await _context.EvaluateCondition(stmt.QualifyClause, r);
                    if (passesQualify) filtered.Add(r);
                }
                allRows = filtered;
            }
        }

        // DISTINCT is defined over projected rows and logically precedes ORDER BY.
        if (stmt.IsDistinct)
        {
            var distinctInput = externalEngineStream ?? allRows.ToAsyncEnumerable();
            externalEngineStream = new ExternalDistinctEngine(_context).ApplyAsync(
                ProjectRows(distinctInput, stmt, finalColumns, colNames, rowsHaveResults, canDeferWhere));
            allRows = [];
            ResetProbeMemoryLease();
            hasPreEvaluatedColumns = true;
            rowsHaveResults = true;
            whereApplied = true;
            canDeferWhere = false;
            distinctApplied = true;
        }

        // 5. ORDER BY
        if (!orderApplied && stmt.OrderBy != null && stmt.OrderBy.Count > 0)
        {
            // Phase 7: If an external engine stream is pending and the query has a LIMIT/TOP,
            // run the TopN heap directly on the stream to avoid full materialization.
            if (externalEngineStream != null
                && !stmt.IsTopPercent && !stmt.WithTies
                && (stmt.LimitCount != null || stmt.TopCount != null))
            {
                int limit = Convert.ToInt32(await _context.EvaluateValue(stmt.LimitCount ?? stmt.TopCount!, new Row()));
                int topOffset = stmt.Offset != null ? Convert.ToInt32(await _context.EvaluateValue(stmt.Offset, new Row())) : 0;
                var topNResult = await TopNFromStream(externalEngineStream, stmt.OrderBy, colNames, finalColumns, limit, topOffset, rowsHaveResults, topNLease);
                if (topNResult.ExternalStream != null)
                {
                    externalEngineStream = topNResult.ExternalStream;
                    allRows = [];
                }
                else
                {
                    allRows = topNResult.Rows!;
                    externalEngineStream = null;
                }
            }
            else if (externalEngineStream != null)
            {
                var externalSort = new ExternalSortEngine(_context, _logger);
                bool canPruneBeforeSort = canPrunePostWhere && !hasPreEvaluatedColumns && !distinctApplied;
                var sortInput = canPruneBeforeSort
                    ? ProjectRequiredStream(externalEngineStream, postWhereRequired!)
                    : externalEngineStream;
                externalEngineStream = externalSort.SortStreamAsync(sortInput,
                    hasPreEvaluatedColumns ? stmt.OrderBy : OnSourceRows(stmt.OrderBy, colNames, finalColumns),
                    hasPreEvaluatedColumns ? ProjectedSortKeys(stmt.OrderBy, colNames, finalColumns, rowsHaveResults) : null);
            }
            else
            {
                await MaterializeEngineStream();
                if (ShouldSpill(allRows))
                {
                    // Stay a stream from here: OFFSET / LIMIT and projection read the merge directly.
                    // Collecting the sorted rows into a list again would hold the whole result in
                    // memory, which is what spilling the sort was meant to avoid.
                    var externalSort = new ExternalSortEngine(_context, _logger);
                    bool canPruneBeforeSort = canPrunePostWhere && !hasPreEvaluatedColumns && !distinctApplied;
                    var sortInput = canPruneBeforeSort
                        ? ProjectRequiredStream(allRows.ToAsyncEnumerable(), postWhereRequired!)
                        : allRows.ToAsyncEnumerable();
                    externalEngineStream = externalSort.SortStreamAsync(sortInput,
                    hasPreEvaluatedColumns ? stmt.OrderBy : OnSourceRows(stmt.OrderBy, colNames, finalColumns),
                    hasPreEvaluatedColumns ? ProjectedSortKeys(stmt.OrderBy, colNames, finalColumns, rowsHaveResults) : null);
                    allRows = [];
                    ResetProbeMemoryLease();
                }
                else
                {
                    allRows = await SortInMemory(allRows, stmt.OrderBy, colNames, finalColumns, rowsHaveResults);
                }
            }
        }

        // 6. OFFSET / LIMIT
        // Phase 7: If a spill-backed operator still has a lazy stream, keep it lazy through
        // OFFSET / LIMIT and final projection. Percentage limits count and replay through
        // encrypted spill storage; WITH TIES retains only the boundary sort keys.
        if (externalEngineStream != null)
        {
            int? percentTake = null;
            if (stmt.IsTopPercent)
            {
                var replay = await SpillForReplay(externalEngineStream);
                externalEngineStream = replay.Rows;
                var offset = stmt.Offset != null
                    ? Convert.ToInt32(await _context.EvaluateValue(stmt.Offset, new Row()))
                    : 0;
                var percent = Convert.ToInt32(await _context.EvaluateValue(stmt.TopCount!, new Row()));
                percentTake = (int)Math.Ceiling(Math.Max(0, replay.Count - offset) * percent / 100.0);
            }
            await foreach (var projectedBatch in ProjectAndBatch(
                ApplyLimitsStream(externalEngineStream, stmt, colNames, finalColumns, rowsHaveResults, percentTake),
                stmt,
                finalColumns,
                colNames,
                rowsHaveResults,
                canDeferWhere,
                distinctApplied))
                yield return projectedBatch;
            yield break;
        }

        // Flush pending external streams only when a downstream semantic needs the full list.
        await MaterializeEngineStream();
        allRows = await ApplyLimits(allRows, stmt, colNames, finalColumns, rowsHaveResults);

        // Final Projection & Batching
        await foreach (var projectedBatch in ProjectAndBatch(
            allRows.ToAsyncEnumerable(),
            stmt,
            finalColumns,
            colNames,
            rowsHaveResults,
            canDeferWhere,
            distinctApplied))
            yield return projectedBatch;
    }

    private async IAsyncEnumerable<DataTable> ProjectAndBatch(
        IAsyncEnumerable<Row> rows,
        SelectStatement stmt,
        List<SelectColumn> finalColumns,
        List<string> colNames,
        bool hasPreEvaluatedColumns,
        bool canDeferWhere,
        bool alreadyProjected = false)
    {
        var projectedRows = alreadyProjected
            ? rows
            : ProjectRows(rows, stmt, finalColumns, colNames, hasPreEvaluatedColumns, canDeferWhere);
        var batch = new DataTable();
        batch.SetColumns(colNames);
        long targetBytes = _context.EffectiveBatchTargetBytes;
        long batchBytes = 0;
        bool yielded = false;
        await foreach (var row in projectedRows)
        {
            await batch.AddRowAsync(row);
            batchBytes += row.EstimateHeapBytes();
            if (batch.Rows.Count >= _context.EffectiveBatchSize
                || (targetBytes > 0 && batchBytes >= targetBytes))
            {
                yield return batch;
                yielded = true;
                batch = new DataTable();
                batch.SetColumns(colNames);
                batchBytes = 0;
            }
        }
        if (batch.Rows.Count > 0 || !yielded) yield return batch;
    }

    private async IAsyncEnumerable<Row> ProjectRows(
        IAsyncEnumerable<Row> rows,
        SelectStatement stmt,
        List<SelectColumn> finalColumns,
        List<string> colNames,
        bool hasPreEvaluatedColumns,
        bool canDeferWhere)
    {
        // Data-quality rules (EXPECT clauses): null when no column carries them, so a rule-free
        // statement pays nothing. Rules validate the projected value; QUARANTINE captures the
        // pre-projection input row, which the pair stream keeps alongside it.
        var qualityValidator = ColumnQualityValidator.TryCreate(_context, _logger, stmt, colNames, _qualitySourceColumns);
        var pairs = ProjectPairs(
            rows, stmt, finalColumns, colNames, hasPreEvaluatedColumns, canDeferWhere,
            keepInput: qualityValidator != null);

        if (qualityValidator == null)
        {
            await foreach (var pair in pairs) yield return pair.Projected;
            yield break;
        }

        await qualityValidator.InitializeAsync(_context.CancellationToken);

        if (!qualityValidator.RequiresUniquePrePass)
        {
            await foreach (var (input, projectedRow) in pairs)
            {
                if (await qualityValidator.TryAcceptRowAsync(input, projectedRow, _context.CancellationToken))
                    yield return projectedRow;
            }
            await qualityValidator.CompleteAsync(_context.CancellationToken);
            yield break;
        }

        // UNIQUE rules need to see the whole stream before any row's fate is known. The stream is
        // materialized to spill exactly once (design decision 7) — the source is never read twice,
        // which is impossible or inconsistent for non-rewindable sources (Kafka, paginated REST)
        // and can observe different data even for rewindable ones. Both the duplicate-key pre-pass
        // and the main validation pass read from that same spill.
        var spill = await SpillPairsAsync(pairs);
        try
        {
            long ordinal = 0;
            await foreach (var (_, projectedRow) in spill.ReadAsync())
                await qualityValidator.CollectUniqueKeysAsync(projectedRow, ordinal++, _context.CancellationToken);
            await qualityValidator.FinalizeUniquePrePassAsync();

            ordinal = 0;
            await foreach (var (input, projectedRow) in spill.ReadAsync())
            {
                if (await qualityValidator.TryAcceptRowAsync(input, projectedRow, ordinal++, _context.CancellationToken))
                    yield return projectedRow;
            }
            await qualityValidator.CompleteAsync(_context.CancellationToken);
        }
        finally
        {
            spill.Delete();
        }
    }

    /// <summary>
    /// Materializes a projected-pair stream to spill storage once and hands back a handle that can
    /// be re-read as many times as needed. Input and projected rows go to sibling chunks written in
    /// one pass and read back in lockstep, so the exact projected values are preserved (rather than
    /// re-evaluated, which would diverge for non-deterministic expressions).
    /// </summary>
    private async Task<SpilledPairs> SpillPairsAsync(IAsyncEnumerable<(Row Input, Row Projected)> pairs)
    {
        var token = Guid.NewGuid().ToString("N");
        var inputName = $"dq_input_{token}.tmp";
        var projectedName = $"dq_projected_{token}.tmp";
        long count = 0;
        long bytes = 0;
        TableSchema? projectedSchema = null;

        await using (var inputWriter = await _context.SpillStore.CreateWriterAsync(inputName))
        await using (var projectedWriter = await _context.SpillStore.CreateWriterAsync(projectedName))
        {
            await foreach (var (input, projected) in pairs)
            {
                projectedSchema ??= projected.Schema;
                await inputWriter.WriteRowAsync(input);
                await projectedWriter.WriteRowAsync(projected);
                bytes += input.EstimateHeapBytes() + projected.EstimateHeapBytes();
                count++;
            }
        }

        _context.Telemetry.TotalSpilledBytes += bytes;
        _logger.Debug("[DQ] UNIQUE pre-pass spilled {RowCount} row(s) (~{Bytes:N0} bytes) for a single-read two-pass scan.",
            count, bytes);
        return new SpilledPairs(_context, inputName, projectedName, projectedSchema);
    }

    /// <summary>A spilled (input, projected) pair stream that can be re-read.</summary>
    private sealed class SpilledPairs(IExecutionContext context, string inputName, string projectedName, TableSchema? projectedSchema)
    {
        public async IAsyncEnumerable<(Row Input, Row Projected)> ReadAsync()
        {
            await using var inputReader = await context.SpillStore.CreateReaderAsync(inputName);
            await using var projectedReader = await context.SpillStore.CreateReaderAsync(projectedName);
            var projectedEnumerator = projectedReader.AsEnumerableAsync().GetAsyncEnumerator();
            try
            {
                await foreach (var input in inputReader.AsEnumerableAsync())
                {
                    if (!await projectedEnumerator.MoveNextAsync()) yield break;
                    yield return (input, WithPositions(projectedEnumerator.Current));
                }
            }
            finally
            {
                await projectedEnumerator.DisposeAsync();
            }
        }

        // The JSON format returns rows with names only. The rules read a column by position, found NULL and passed (#432).
        private Row WithPositions(Row row)
        {
            if (row.Schema != null || projectedSchema == null) return row;
            var positioned = new Row(projectedSchema);
            for (var i = 0; i < projectedSchema.ColumnCount; i++) positioned[i] = row[projectedSchema.GetName(i)];
            return positioned;
        }

        public void Delete()
        {
            context.SpillStore.DeleteChunk(inputName);
            context.SpillStore.DeleteChunk(projectedName);
        }
    }

    /// <summary>
    /// The projection step, yielding each output row alongside the pre-projection input row it came
    /// from. Data-quality QUARANTINE/WARN capture needs the input row; every other caller takes the
    /// projected one.
    /// </summary>
    /// <param name="keepInput">
    /// Whether the caller needs the pre-projection input row. Only QUARANTINE capture does. When
    /// false the input is dropped at the yield, so a rule-free statement does not hold every source
    /// row alive alongside its projection for the life of the stream — that retention promotes rows
    /// into higher GC generations and showed up as a uniform GC-pause increase across every
    /// certification scenario.
    /// </param>
    private async IAsyncEnumerable<(Row Input, Row Projected)> ProjectPairs(
        IAsyncEnumerable<Row> rows,
        SelectStatement stmt,
        List<SelectColumn> finalColumns,
        List<string> colNames,
        bool hasPreEvaluatedColumns,
        bool canDeferWhere,
        bool keepInput)
    {
        var expressionKeys = hasPreEvaluatedColumns
            ? finalColumns.Select(c => c.Expression.ToSql()).ToArray()
            : Array.Empty<string>();
        var aggregateKeys = hasPreEvaluatedColumns
            ? expressionKeys.Select(k => $"AGG_{k.ToUpperInvariant()}").ToArray()
            : Array.Empty<string>();
        var windowKeys = finalColumns.Select(c => WindowKey(c.Expression)).ToArray();
        var projected = new DataTable();
        projected.SetColumns(colNames);
        var deferredWhere = canDeferWhere && RowExpressionCompiler.TryCompilePredicate(_context, stmt.WhereClause, out var compiledDeferredWhere)
            ? compiledDeferredWhere
            : null;
        var compiledColumns = new RowExpressionCompiler.RowValue?[finalColumns.Count];
        for (int i = 0; i < finalColumns.Count; i++)
        {
            if (RowExpressionCompiler.TryCompileValue(_context, finalColumns[i].Expression, out var value))
                compiledColumns[i] = value;
        }
        await foreach (var row in rows)
        {
            if (canDeferWhere)
            {
                var passesWhere = deferredWhere != null
                    ? deferredWhere(row)
                    : await _context.EvaluateCondition(stmt.WhereClause!, row);
                if (!passesWhere) continue;
            }
            var resRow = projected.NewRow();

            bool isComputed = hasPreEvaluatedColumns && HasComputedLayout(row, colNames);

            for (int i = 0; i < finalColumns.Count; i++)
            {
                var col = finalColumns[i];
                // Window results are stored in the dynamic dict under WINDOW_ keys, not in the schema slot.
                // Check before isComputed so GROUP BY + window queries resolve correctly.
                if (windowKeys[i] is { } winKey)
                {
                    if (row.HasColumn(winKey)) { resRow[i] = row[winKey]; continue; }
                }

                if (isComputed)
                {
                    resRow[i] = row.Schema != null ? row[i] : row[colNames[i]];
                }
                // If the column (by alias or exact expression match) is already in the row, use it.
                // This is essential after Aggregation or Window functions.
                else if (hasPreEvaluatedColumns && col.Alias != null && row.HasColumn(col.Alias))
                {
                    resRow[i] = row[col.Alias];
                }
                else if (hasPreEvaluatedColumns && row.HasColumn(expressionKeys[i]))
                {
                    resRow[i] = row[expressionKeys[i]];
                }
                else if (hasPreEvaluatedColumns && row.HasColumn(aggregateKeys[i]))
                {
                    resRow[i] = row[aggregateKeys[i]];
                }
                else
                {
                    resRow[i] = compiledColumns[i] != null
                        ? compiledColumns[i]!(row)
                        : await _context.EvaluateValue(col.Expression, row);
                }
            }

            resRow.DataQualityReplayProvenance = row.DataQualityReplayProvenance;
            yield return (keepInput ? row : null!, resRow);
        }
    }

    /// <summary>
    /// Whether the columns of a row are the results of the query. A grouped row that was stored on disk also has its hidden
    /// aggregates and window results as columns after the results, and a row from a JSON spill has no schema (#404).
    /// </summary>
    private static bool HasComputedLayout(Row row, List<string> colNames)
    {
        if (row.Schema is { } schema)
        {
            if (schema.ColumnCount < colNames.Count) return false;
            for (int i = 0; i < schema.ColumnCount; i++)
                if (!Matches(schema.GetName(i), i)) return false;
            return true;
        }

        if (row.ColumnCount < colNames.Count) return false;
        int position = 0;
        foreach (var name in row.GetColumnNames())
            if (!Matches(name, position++)) return false;
        return true;

        bool Matches(string name, int index) => index < colNames.Count
            ? string.Equals(name, colNames[index], StringComparison.OrdinalIgnoreCase)
            : name.StartsWith("AGG_", StringComparison.Ordinal) || name.StartsWith("WINDOW_", StringComparison.Ordinal)
                || name.StartsWith("__qualify_", StringComparison.Ordinal);
    }

    private async IAsyncEnumerable<Row> ApplyLimitsStream(
        IAsyncEnumerable<Row> rows,
        SelectStatement stmt,
        List<string>? colNames = null,
        List<SelectColumn>? finalColumns = null,
        bool hasPreEvaluatedColumns = false,
        int? takeOverride = null)
    {
        int offset = 0;
        if (stmt.Offset != null)
            offset = Convert.ToInt32(await _context.EvaluateValue(stmt.Offset, new Row()));

        int? take = takeOverride;
        if (!take.HasValue && stmt.TopCount != null)
            take = Convert.ToInt32(await _context.EvaluateValue(stmt.TopCount, new Row()));
        else if (!take.HasValue && stmt.LimitCount != null)
            take = Convert.ToInt32(await _context.EvaluateValue(stmt.LimitCount, new Row()));

        var skipped = 0;
        var yielded = 0;
        object?[]? boundaryKeys = null;
        // Build the WITH TIES sort-key extractor once (was recompiled per tied row via the 5-arg overload).
        SortKeyExtractor? tieExtractor = (stmt.WithTies && stmt.OrderBy != null && colNames != null && finalColumns != null)
            ? BuildSortKeyExtractor(stmt.OrderBy, colNames, finalColumns, hasPreEvaluatedColumns)
            : null;
        await foreach (var row in rows)
        {
            if (skipped < offset)
            {
                skipped++;
                continue;
            }

            if (take.HasValue && yielded >= take.Value)
            {
                if (!stmt.WithTies || stmt.OrderBy == null || boundaryKeys == null
                    || colNames == null || finalColumns == null) yield break;

                var keys = await tieExtractor!.ExtractAsync(row);
                var tied = true;
                for (var i = 0; i < keys.Length; i++)
                    if (_context.CompareConstants(keys[i], boundaryKeys[i]) != 0) { tied = false; break; }
                if (!tied) yield break;
                yield return row;
                continue;
            }

            yielded++;
            if (take.HasValue && yielded == take.Value && stmt.WithTies && stmt.OrderBy != null
                && colNames != null && finalColumns != null)
                boundaryKeys = await tieExtractor!.ExtractAsync(row);
            yield return row;
        }
    }

    private async Task<(IAsyncEnumerable<Row> Rows, long Count)> SpillForReplay(IAsyncEnumerable<Row> rows)
    {
        var name = $"select_replay_{Guid.NewGuid():N}.tmp";
        long count = 0;
        await using (var writer = await _context.SpillStore.CreateWriterAsync(name))
        {
            await foreach (var row in rows)
            {
                await writer.WriteRowAsync(row);
                count++;
            }
        }
        return (ReadReplay(name), count);
    }

    private async IAsyncEnumerable<Row> ReadReplay(string name)
    {
        try
        {
            await using var reader = await _context.SpillStore.CreateReaderAsync(name);
            await foreach (var row in reader.AsEnumerableAsync()) yield return row;
        }
        finally
        {
            _context.SpillStore.DeleteChunk(name);
        }
    }

    /// <summary>
    /// The sort keys a spilled ORDER BY reads from rows that are already projected (after an
    /// aggregate, DISTINCT or window step), resolved the way <see cref="SortInMemory"/> and the
    /// TopN heap resolve them: positions, aliases and repeated SELECT expressions read the output
    /// column. For source rows see <see cref="OnSourceRows"/>. Without this, ORDER BY AVG(amount) over a spilled GROUP BY read
    /// a column the aggregate no longer has.
    /// </summary>
    private Func<Row, Task<object?[]>> ProjectedSortKeys(
        List<OrderByClause> orderBy, List<string> colNames, List<SelectColumn> finalColumns, bool rowsHaveResults)
    {
        var extractor = BuildSortKeyExtractor(orderBy, colNames, finalColumns, rowsHaveResults);
        return row => extractor.ExtractAsync(row).AsTask();
    }

    /// <summary>
    /// ORDER BY for the external sort of source rows, which evaluates the items itself. The name of an output column becomes
    /// its expression, because the source can have another column with that name (#428).
    /// </summary>
    private static List<OrderByClause> OnSourceRows(List<OrderByClause> orderBy, List<string> colNames, List<SelectColumn> finalColumns) =>
        orderBy.Select(item =>
        {
            int index = item.Expression switch
            {
                IdentifierExpression id => colNames.FindIndex(name => name.Equals(id.Name, StringComparison.OrdinalIgnoreCase)),
                LiteralExpression { Type: TokenType.NUMBER } literal when decimal.TryParse(literal.Value?.ToString(), out var position)
                    && position > 0 && position <= colNames.Count => (int)position - 1,
                _ => -1,
            };
            return index < 0 ? item : item.On(finalColumns[index].Expression);
        }).ToList();

    private async Task<List<Row>> SortInMemory(List<Row> rows, List<OrderByClause> orderBy, List<string> colNames, List<SelectColumn> finalColumns, bool hasPreEvaluatedColumns)
    {
        var rowSortKeys = new List<(Row Row, object?[] Keys)>(rows.Count);
        var extractor = BuildSortKeyExtractor(orderBy, colNames, finalColumns, hasPreEvaluatedColumns);
        foreach (var row in rows)
            rowSortKeys.Add((row, await extractor.ExtractAsync(row)));

        rowSortKeys.Sort((a, b) =>
        {
            for (int i = 0; i < orderBy.Count; i++)
            {
                var res = orderBy[i].OutputOrder(_context.CompareConstants(a.Keys[i], b.Keys[i]), a.Keys[i], b.Keys[i]);
                if (res != 0) return res;
            }
            return 0;
        });
        return rowSortKeys.Select(x => x.Row).ToList();
    }

    private const long TopNHeapEntryOverheadBytes = 64L;

    private readonly record struct TopNResult(List<Row>? Rows, IAsyncEnumerable<Row>? ExternalStream);

    /// <summary>
    /// Streams <paramref name="source"/> through a byte-bounded min-heap of up to (limit+offset)
    /// rows, returning them in final output order or transitioning to bounded external sorting
    /// without losing retained or unread rows when the byte grant is exceeded.
    /// </summary>
    private async Task<TopNResult> TopNFromStream(
        IAsyncEnumerable<Row> source,
        List<OrderByClause> orderBy,
        List<string> colNames,
        List<SelectColumn> finalColumns,
        int limit,
        int offset,
        bool hasPreEvaluatedColumns,
        IMemoryGrantLease topNLease)
    {
        if (offset < 0)
            throw new ExecutionException("OFFSET must be a non-negative integer.");

        long keepLong = Math.Max(0L, (long)offset + Math.Max(0, limit));
        if (limit <= 0 || keepLong == 0)
            return new TopNResult([], null);

        var extractor = BuildSortKeyExtractor(orderBy, colNames, finalColumns, hasPreEvaluatedColumns);
        long operatorCeiling = MemoryGovernor.Ceiling(_context);
        long retainedBytes = 0;

        // The heap is a MAX-heap over the output order (heap top = worst kept row).
        // PriorityQueue is a min-heap, so we invert the output compare.
        // heap.Peek() returns the row that would appear LAST among the kept rows.
        var heap = new PriorityQueue<(Row Row, object?[] Keys, long EntryBytes), (Row Row, object?[] Keys, long EntryBytes)>(
            Comparer<(Row Row, object?[] Keys, long EntryBytes)>.Create((a, b) =>
            {
                for (int i = 0; i < orderBy.Count; i++)
                {
                    var res = orderBy[i].OutputOrder(_context.CompareConstants(a.Keys[i], b.Keys[i]), a.Keys[i], b.Keys[i]);
                    if (res != 0) return -res; // inverted
                }
                return 0;
            }));

        var enumerator = source.GetAsyncEnumerator(_context.CancellationToken);
        bool enumeratorHandedOff = false;
        try
        {
            while (await enumerator.MoveNextAsync())
            {
                _context.CancellationToken.ThrowIfCancellationRequested();
                var row = enumerator.Current;
                var keys = await extractor.ExtractAsync(row);
                long entryBytes = checked(row.EstimateHeapBytes() + RowMemory.EstimateValuesBytes(keys) + TopNHeapEntryOverheadBytes);
                var entry = (row, keys, entryBytes);

                if (heap.Count < keepLong)
                {
                    long prospective = checked(retainedBytes + entryBytes);
                    if (ExceedsTopNBudget(prospective, operatorCeiling, topNLease))
                    {
                        var externalStream = SpillTopNToExternalSort(
                            heap, (row, keys), enumerator, orderBy, extractor, operatorCeiling, prospective, topNLease);
                        enumeratorHandedOff = true;
                        return new TopNResult(null, externalStream);
                    }

                    heap.Enqueue(entry, entry);
                    retainedBytes = prospective;
                }
                else
                {
                    var peek = heap.Peek();
                    if (IsBetterThanPeek(keys, peek.Keys, orderBy))
                    {
                        long prospective = checked(retainedBytes - peek.EntryBytes + entryBytes);
                        if (prospective > retainedBytes && ExceedsTopNBudget(prospective, operatorCeiling, topNLease))
                        {
                            var externalStream = SpillTopNToExternalSort(
                                heap, (row, keys), enumerator, orderBy, extractor, operatorCeiling, prospective, topNLease);
                            enumeratorHandedOff = true;
                            return new TopNResult(null, externalStream);
                        }

                        heap.DequeueEnqueue(entry, entry);
                        retainedBytes = prospective;
                    }
                }
            }
        }
        finally
        {
            if (!enumeratorHandedOff)
            {
                await enumerator.DisposeAsync();
            }
        }

        // Drain in inverted output order (worst-first), then reverse to get correct order.
        var sorted = new List<Row>(heap.Count);
        while (heap.Count > 0) sorted.Add(heap.Dequeue().Row);
        sorted.Reverse();

        return new TopNResult(sorted, null);
    }

    private static bool ExceedsTopNBudget(long prospectiveBytes, long operatorCeiling, IMemoryGrantLease lease) =>
        (operatorCeiling > 0 && prospectiveBytes > operatorCeiling) || lease.RegisterAndCheckSpill(prospectiveBytes);

    private bool IsBetterThanPeek(object?[] keys, object?[] peekKeys, List<OrderByClause> orderBy)
    {
        for (int i = 0; i < orderBy.Count; i++)
        {
            var res = orderBy[i].OutputOrder(_context.CompareConstants(keys[i], peekKeys[i]), keys[i], peekKeys[i]);
            if (res != 0) return res < 0;
        }
        return false;
    }

    private IAsyncEnumerable<Row> SpillTopNToExternalSort(
        PriorityQueue<(Row Row, object?[] Keys, long EntryBytes), (Row Row, object?[] Keys, long EntryBytes)> heap,
        (Row Row, object?[] Keys) triggeringRow,
        IAsyncEnumerator<Row> enumerator,
        List<OrderByClause> orderBy,
        SortKeyExtractor extractor,
        long operatorCeiling,
        long prospectiveBytes,
        IMemoryGrantLease topNLease)
    {
        var retainedPrefix = new List<(Row Row, object?[] Keys)>(heap.Count + 1);
        while (heap.Count > 0)
        {
            var entry = heap.Dequeue();
            retainedPrefix.Add((entry.Row, entry.Keys));
        }
        retainedPrefix.Add(triggeringRow);

        RecordRowPipelineDecision("select.topn", PlanDecisionOutcome.Degraded,
            "Top-N retained footprint exceeded memory budget; transitioning to external sort.",
            PlanDecisionReasonCodes.MemoryAdmissionRejected,
            ("executionMode", "external-streaming"),
            ("stage", "top-n"),
            ("retainedRows", retainedPrefix.Count.ToString()),
            ("prospectiveBytes", prospectiveBytes.ToString()),
            ("memoryCeilingBytes", operatorCeiling.ToString()),
            ("fallbackDestination", "ExternalSort"));

        var externalSort = new ExternalSortEngine(_context, _logger);
        return SortAndDispose();

        async IAsyncEnumerable<Row> SortAndDispose()
        {
            try
            {
                // COMPAT_BREAK: 0.23 - retain evaluated ORDER BY keys across a spill.
                await foreach (var row in externalSort.SortStreamWithPrefixAsync(
                    ContinueStream(enumerator), orderBy, extractor.ExtractAsync, retainedPrefix, topNLease))
                    yield return row;
            }
            finally
            {
                retainedPrefix.Clear();
                topNLease.Dispose();
                await enumerator.DisposeAsync();
            }
        }
    }

    private static async IAsyncEnumerable<Row> ContinueStream(IAsyncEnumerator<Row> remaining)
    {
        while (await remaining.MoveNextAsync()) yield return remaining.Current;
    }

    /// <summary>
    /// Builds a reusable sort-key extractor: each ORDER BY expression is resolved ONCE to its column
    /// name / compiled delegate / fallback expression, so per-row extraction does no repeated
    /// column-name scans and no expression recompilation. Build once per sort, then call
    /// <see cref="SortKeyExtractor.ExtractAsync"/> for each row.
    /// </summary>
    /// <summary>The name under which a row has the result of a window function. Null for another expression.</summary>
    private static string? WindowKey(Expression? expression) =>
        expression is FunctionCallExpression { Window: not null } ? $"WINDOW_{expression.ToSql().ToUpperInvariant()}" : null;

    private SortKeyExtractor BuildSortKeyExtractor(
        List<OrderByClause> orderBy, List<string> colNames, List<SelectColumn> finalColumns, bool hasPreEvaluatedColumns)
    {
        var compiledOrder = CompileOrderExpressions(orderBy);
        var compiledFinal = CompileFinalColumnExpressions(finalColumns);
        var resolvers = new SortKeyExtractor.Resolver[orderBy.Count];
        for (int i = 0; i < orderBy.Count; i++)
        {
            var expr = orderBy[i].Expression;
            if (expr is LiteralExpression lit && lit.Type == TokenType.NUMBER
                && decimal.TryParse(lit.Value?.ToString(), out var num) && num > 0 && num <= colNames.Count)
            {
                // Positional: direct lookup when already projected (post-agg/window), else evaluate the
                // SELECT expression on the pre-projection source row.
                var colIdx = (int)num - 1;
                resolvers[i] = new SortKeyExtractor.Resolver(
                    hasPreEvaluatedColumns ? colNames[colIdx] : WindowKey(finalColumns[colIdx].Expression), compiledFinal[colIdx], finalColumns[colIdx].Expression);
            }
            else if (expr is IdentifierExpression id && colNames.Contains(id.Name, StringComparer.OrdinalIgnoreCase))
            {
                var colIdx = colNames.FindIndex(c => c.Equals(id.Name, StringComparison.OrdinalIgnoreCase));
                resolvers[i] = new SortKeyExtractor.Resolver(
                    hasPreEvaluatedColumns ? id.Name : colIdx >= 0 ? WindowKey(finalColumns[colIdx].Expression) : null,
                    colIdx >= 0 ? compiledFinal[colIdx] : null,
                    colIdx >= 0 ? finalColumns[colIdx].Expression : null);
            }
            else if (expr is IdentifierExpression idAlias
                && finalColumns.FirstOrDefault(c => string.Equals(c.Alias, idAlias.Name, StringComparison.OrdinalIgnoreCase)) is SelectColumn col)
            {
                var colIdx = finalColumns.IndexOf(col);
                resolvers[i] = new SortKeyExtractor.Resolver(
                    null, colIdx >= 0 ? compiledFinal[colIdx] : null, col.Expression);
            }
            else if (hasPreEvaluatedColumns
                && finalColumns.FindIndex(c => c.Expression.ToSql().Equals(expr.ToSql(), StringComparison.OrdinalIgnoreCase)) is var sameIdx
                && sameIdx >= 0 && sameIdx < colNames.Count)
            {
                // ORDER BY repeats a SELECT expression (ORDER BY AVG(amount) with an unaliased
                // AVG(amount) column): the projected row holds its value under the output name
                // ("column2"), and the expression's own inputs are gone after aggregation.
                resolvers[i] = new SortKeyExtractor.Resolver(
                    colNames[sameIdx], compiledFinal[sameIdx], finalColumns[sameIdx].Expression);
            }
            else
            {
                resolvers[i] = new SortKeyExtractor.Resolver(WindowKey(expr), compiledOrder[i], expr);
            }
        }
        return new SortKeyExtractor(_context, resolvers);
    }

    /// <summary>Per-row ORDER BY key extractor driven by a precomputed plan (see <see cref="BuildSortKeyExtractor"/>).</summary>
    private sealed class SortKeyExtractor
    {
        internal readonly record struct Resolver(
            string? DirectColName, RowExpressionCompiler.RowValue? Compiled, Expression? FallbackExpr);

        private readonly IExecutionContext _ctx;
        private readonly Resolver[] _resolvers;

        public SortKeyExtractor(IExecutionContext ctx, Resolver[] resolvers)
        {
            _ctx = ctx;
            _resolvers = resolvers;
        }

        public ValueTask<object?[]> ExtractAsync(Row row)
        {
            var keys = new object?[_resolvers.Length];
            for (int i = 0; i < _resolvers.Length; i++)
            {
                var r = _resolvers[i];
                if (r.DirectColName != null && row.TryGetValue(r.DirectColName, out var directVal))
                    keys[i] = directVal;
                else if (r.Compiled != null)
                    keys[i] = r.Compiled(row);
                else if (r.FallbackExpr != null)
                    return ExtractFallbackAsync(row, keys, i);
                else
                    keys[i] = null;
            }
            return new ValueTask<object?[]>(keys);
        }

        private async ValueTask<object?[]> ExtractFallbackAsync(Row row, object?[] keys, int startIndex)
        {
            for (int i = startIndex; i < _resolvers.Length; i++)
            {
                var r = _resolvers[i];
                if (r.DirectColName != null && row.TryGetValue(r.DirectColName, out var directVal))
                    keys[i] = directVal;
                else if (r.Compiled != null)
                    keys[i] = r.Compiled(row);
                else if (r.FallbackExpr != null)
                    keys[i] = await _ctx.EvaluateValue(r.FallbackExpr, row);
                else
                    keys[i] = null;
            }
            return keys;
        }
    }

    private RowExpressionCompiler.RowValue?[] CompileOrderExpressions(List<OrderByClause> orderBy)
    {
        var compiled = new RowExpressionCompiler.RowValue?[orderBy.Count];
        for (int i = 0; i < orderBy.Count; i++)
        {
            if (RowExpressionCompiler.TryCompileValue(_context, orderBy[i].Expression, out var value))
                compiled[i] = value;
        }
        return compiled;
    }

    private RowExpressionCompiler.RowValue?[] CompileFinalColumnExpressions(List<SelectColumn> finalColumns)
    {
        var compiled = new RowExpressionCompiler.RowValue?[finalColumns.Count];
        for (int i = 0; i < finalColumns.Count; i++)
        {
            if (RowExpressionCompiler.TryCompileValue(_context, finalColumns[i].Expression, out var value))
                compiled[i] = value;
        }
        return compiled;
    }

    private void ResetProbeMemoryLease()
    {
        _memLease.Dispose();
        _memLease = _context.MemoryArbiter.AcquireLease();
    }

    private bool ShouldSpill(IReadOnlyList<Row> rows)
    {
        if (rows.Count > _context.JoinSpillThreshold) return true;
        long grantBytes = (long)_context.EffectiveOperatorMemoryGrantMB * 1024 * 1024;
        long bytes = RowWidthEstimator.EstimateTotalBytes(rows);
        if (bytes > grantBytes) return true;
        // Global pressure: spill if holding this buffer would breach the process-wide pool.
        return _memLease.RegisterAndCheckSpill(bytes);
    }

    private bool ShouldSpillWindow(IReadOnlyList<Row> rows)
    {
        if (rows.Count >= _context.WindowSpillThreshold) return true;
        long grantBytes = (long)_context.EffectiveOperatorMemoryGrantMB * 1024 * 1024;
        long bytes = RowWidthEstimator.EstimateTotalBytes(rows);
        if (bytes > grantBytes) return true;
        return _memLease.RegisterAndCheckSpill(bytes);
    }

    private void RecordRowPipelineDecision(
        string operatorId,
        PlanDecisionOutcome outcome,
        string message,
        params (string Key, string? Value)[] attributes)
        => RecordRowPipelineDecision(operatorId, outcome, message, null, attributes);

    private void RecordRowPipelineDecision(
        string operatorId,
        PlanDecisionOutcome outcome,
        string message,
        string? reasonCode,
        params (string Key, string? Value)[] attributes)
    {
        PlanDecisionRecorder.Record(_context, operatorId, "RowPipeline", outcome,
            reasonCode ?? (outcome == PlanDecisionOutcome.Accepted
                ? PlanDecisionReasonCodes.SemanticGuard
                : PlanDecisionReasonCodes.MemoryAdmissionRejected),
            message,
            attributes);
    }

    private async Task<List<Row>> ApplyLimits(List<Row> rows, SelectStatement stmt,
        List<string>? colNames = null, List<SelectColumn>? finalColumns = null, bool hasPreEvaluatedColumns = false)
    {
        if (stmt.Offset != null)
        {
            int offset = Convert.ToInt32(await _context.EvaluateValue(stmt.Offset, new Row()));
            if (offset < 0) throw new ExecutionException("OFFSET must be a non-negative integer.");
            if (offset > 0) rows = rows.Skip(offset).ToList();
        }

        int take = -1;
        if (stmt.TopCount != null)
        {
            take = Convert.ToInt32(await _context.EvaluateValue(stmt.TopCount, new Row()));
            if (stmt.IsTopPercent) take = (int)Math.Ceiling(rows.Count * take / 100.0);
        }
        else if (stmt.LimitCount != null)
        {
            take = Convert.ToInt32(await _context.EvaluateValue(stmt.LimitCount, new Row()));
        }

        if (take < 0) return rows;

        if (stmt.WithTies && stmt.OrderBy != null && colNames != null && finalColumns != null && take > 0 && take < rows.Count)
        {
            var taken = rows.Take(take).ToList();
            var tieExtractor = BuildSortKeyExtractor(stmt.OrderBy, colNames, finalColumns, hasPreEvaluatedColumns);
            var lastKeys = await tieExtractor.ExtractAsync(taken[^1]);
            for (int i = take; i < rows.Count; i++)
            {
                var keys = await tieExtractor.ExtractAsync(rows[i]);
                bool tied = true;
                for (int j = 0; j < stmt.OrderBy.Count; j++)
                    if (_context.CompareConstants(keys[j], lastKeys[j]) != 0) { tied = false; break; }
                if (!tied) break;
                taken.Add(rows[i]);
            }
            return taken;
        }

        return rows.Take(take).ToList();
    }

    private static async IAsyncEnumerable<Row> PrependRows(IEnumerable<Row> buffered, IAsyncEnumerable<Row> remaining)
    {
        foreach (var r in buffered) yield return r;
        await foreach (var r in remaining) yield return r;
    }

    private async IAsyncEnumerable<Row> QualifyStream(IAsyncEnumerable<Row> source, SelectStatement stmt)
    {
        var compiledQualify = TryCompileQualify(stmt.QualifyClause!, out var qualifyPredicate)
            ? qualifyPredicate
            : null;
        await foreach (var row in source)
        {
            var passesQualify = compiledQualify != null
                ? compiledQualify(row)
                : await _context.EvaluateCondition(stmt.QualifyClause!, row);
            if (passesQualify) yield return row;
        }
    }

    /// <summary>
    /// Replaces the alias of a select item with a window function by the item, so that <c>QUALIFY d &gt; 5</c> compares the
    /// value of the column. For <c>a - LAG(a) OVER (...) AS d</c> it compared the result of LAG.
    /// </summary>
    // COMPAT_BREAK: 0.24
    private static Expression WithWindowAliases(Expression clause, List<SelectColumn> columns) => new ExpressionRewriter(expression =>
        expression is IdentifierExpression id
            ? columns.Find(column => string.Equals(column.Alias, id.Name, StringComparison.OrdinalIgnoreCase) && WindowEngine.ContainsWindowFunction(column.Expression))?.Expression
            : null).Rewrite(clause);

    /// <summary>The rows have the results of the window functions, so the filter can read them by name.</summary>
    private bool TryCompileQualify(Expression clause, out RowExpressionCompiler.RowPredicate predicate) => RowExpressionCompiler.TryCompilePredicate(
        _context, new ExpressionRewriter(expression => WindowKey(expression) is { } key ? new IdentifierExpression(key) : null).Rewrite(clause), out predicate);

    /// <summary>
    /// The row of a group has a place for each select item. This fills the ones with a window function, which grouping left
    /// empty. ORDER BY and the projection read them.
    /// </summary>
    // COMPAT_BREAK: 0.24 — SUM(a) - LAG(SUM(a)) OVER (...) was NULL.
    private async IAsyncEnumerable<Row> FillWindowColumns(IAsyncEnumerable<Row> rows, List<SelectColumn> columns, List<string> names)
    {
        var windowColumns = Enumerable.Range(0, columns.Count).Where(i => WindowEngine.ContainsWindowFunction(columns[i].Expression)).ToArray();
        await foreach (var row in rows)
        {
            foreach (var i in windowColumns)
            {
                var value = await _context.EvaluateValue(columns[i].Expression, row);
                if (row.Schema != null) row[i] = value;
                else row[names[i]] = value;
            }
            yield return row;
        }
    }

    private static async IAsyncEnumerable<Row> ContinueStreamAndDispose(IAsyncEnumerator<Row> e)
    {
        try
        {
            while (await e.MoveNextAsync()) yield return e.Current;
        }
        finally
        {
            await e.DisposeAsync();
        }
    }

    private static async IAsyncEnumerable<Row> WhereStream(IAsyncEnumerable<Row> source, Expression clause, IExecutionContext context)
    {
        var compiledWhere = RowExpressionCompiler.TryCompilePredicate(context, clause, out var predicate)
            ? predicate
            : null;
        await foreach (var r in source)
        {
            var passesWhere = compiledWhere != null
                ? compiledWhere(r)
                : await context.EvaluateCondition(clause, r);
            if (passesWhere) yield return r;
        }
    }

    /// <summary>
    /// Builds a single AND expression from a list of predicates.
    /// </summary>
    private static Expression CombineAnds(List<Expression> preds)
        => preds.Count == 1
            ? preds[0]
            : preds.Skip(1).Aggregate(preds[0],
                (acc, p) => (Expression)new BinaryExpression(acc, TokenType.AND, p));

    /// <summary>
    /// Nulls out column values that are not referenced by any downstream clause
    /// (WHERE / JOIN / GROUP BY / ORDER BY / SELECT projection).
    /// The column slot stays in the schema (Row has no public remove API) but the object
    /// reference is cleared, freeing GC pressure on wide join results.
    /// A null <paramref name="required"/> set (e.g. SELECT *) means pruning is skipped.
    /// </summary>
    private static async IAsyncEnumerable<Row> ProjectRequiredStream(
        IAsyncEnumerable<Row> source,
        HashSet<string> required)
    {
        var layout = new ProjectedRowLayout(required);
        await foreach (var row in source)
            yield return layout.Project(row);
    }

    private static void PruneColumns(List<Row> rows, HashSet<string>? required)
    {
        if (required == null || rows.Count == 0) return;
        // All rows produced by a join share the same schema — compute the drop list once.
        var toDrop = rows[0].GetColumnNames()
            .Where(k => !RequiredColumnAnalyzer.IsRequired(k, required))
            .ToList();
        if (toDrop.Count == 0) return;
        foreach (var row in rows)
            foreach (var k in toDrop)
                row[k] = null;
    }
}
