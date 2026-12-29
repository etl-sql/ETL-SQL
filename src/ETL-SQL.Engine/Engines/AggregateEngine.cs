using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Data;

namespace ETL_SQL.Engine.Engines;

/// <summary>
/// Internal signal raised by <see cref="AggregateEngine.ApplyAggregation"/> when its in-memory
/// group state grows past the RAM governor ceiling. The external aggregate engine catches this to
/// repartition the offending partition (or apply the governor policy), rather than letting the
/// in-memory build consume unbounded RAM.
/// </summary>
internal sealed class AggregateMemoryPressureException : Exception
{
    public AggregateMemoryPressureException(string message) : base(message) { }
}

/// <summary>
/// Core engine for performing in-memory aggregations (SUM, AVG, MIN, MAX, COUNT, etc.) with GROUP BY and HAVING support.
/// </summary>
public class AggregateEngine
{
    private readonly IExecutionContext _context;
    private readonly ILogger _logger;

    public AggregateEngine(IExecutionContext context, ILogger logger)
    {
        _context = context;
        _logger = logger;
    }

    /// <summary>Applies aggregation logic to a stream of rows, grouping them and calculating aggregate functions.</summary>
    /// <param name="memoryCeilingBytes">
    /// When &gt; 0, the single-pass group build tracks the live group-state footprint by precise byte
    /// accounting (the real memory of incremental aggregation is O(groups), not O(rows)) and throws
    /// <see cref="AggregateMemoryPressureException"/> once it exceeds the ceiling, so the caller (the
    /// external aggregate engine) can repartition instead of growing unbounded. 0 (default) disables
    /// the check — all existing callers are unaffected. Note: holistic aggregates that buffer whole
    /// rows per group (GenericState) grow beyond this per-group estimate; bounding those is tracked
    /// separately (TODO "Holistic aggregates buffer whole rows").
    /// </param>
    public async Task<List<Row>> ApplyAggregation(IAsyncEnumerable<Row> inputStream, List<Expression>? groupBy, List<SelectColumn> finalColumns, List<string> colNames, Expression? havingClause = null, GroupingSetClause? groupingSet = null, long memoryCeilingBytes = 0, IReadOnlyList<Expression>? allKeys = null)
    {
        void ReserveOrThrow(IMemoryGrantLease lease, ref long trackedBytes, long nextBytes)
        {
            if (nextBytes == trackedBytes) return;
            trackedBytes = nextBytes;
            if ((memoryCeilingBytes > 0 && nextBytes > memoryCeilingBytes) || lease.RegisterAndCheckSpill(nextBytes))
                throw new AggregateMemoryPressureException(
                    $"Aggregation retained footprint ({nextBytes:N0} bytes) exceeded the memory governor ceiling (~{memoryCeilingBytes / (1024 * 1024)} MB).");
        }

        (inputStream, groupBy, groupingSet) = await BindSourceKeys(inputStream, groupBy, groupingSet, finalColumns);

        // When groupingSet is present, expand into multiple GROUP BY passes and union the results.
        if (groupingSet != null && groupingSet.Type != GroupingSetType.None)
        {
            groupBy = groupBy?.Select(key => ResolveAlias(key, finalColumns)).ToList();
            var expandedSets = ExpandGroupingSets(new GroupingSetClause(groupingSet.Type,
                groupingSet.GroupSets.Select(set => set.Select(key => ResolveAlias(key, finalColumns)).ToList()).ToList()));
            var allResults = new List<Row>();
            using var groupingLease = memoryCeilingBytes > 0
                ? (_context.MemoryArbiter ?? MemoryGrantArbiter.Shared).AcquireLease()
                : UnlimitedMemoryGrantArbiter.Instance.AcquireLease();
            long trackedGroupingBytes = 0;
            var cancellation = _context.CancellationToken;

            // For grouping sets, materialize once so multiple passes share the same stream, while accounting
            // the buffered rows plus expanded output against the active ceiling and shared arbiter lease.
            var allBufferedRows = new List<Row>();
            long bufferedBytes = 0;
            await foreach (var row in inputStream.WithCancellation(cancellation))
            {
                cancellation.ThrowIfCancellationRequested();
                allBufferedRows.Add(row);
                if (memoryCeilingBytes > 0)
                {
                    bufferedBytes = checked(bufferedBytes + row.EstimateHeapBytes() + 16L);
                    ReserveOrThrow(groupingLease, ref trackedGroupingBytes, bufferedBytes);
                }
            }

            long resultBytes = 0;
            foreach (var activeGroupBy in expandedSets)
            {
                var remainingCeiling = memoryCeilingBytes > 0
                    ? Math.Max(1L, memoryCeilingBytes - trackedGroupingBytes)
                    : 0L;
                // Pass the materialized list to avoid further materialization in recursive calls
                var setRows = await ApplyAggregation(allBufferedRows.ToAsyncEnumerable(), activeGroupBy, finalColumns, colNames, havingClause, null, remainingCeiling, groupBy ?? expandedSets.SelectMany(set => set).ToList());

                foreach (var row in setRows)
                {
                    if (memoryCeilingBytes > 0)
                    {
                        resultBytes = checked(resultBytes + row.EstimateHeapBytes() + 24L);
                        ReserveOrThrow(groupingLease, ref trackedGroupingBytes, checked(bufferedBytes + resultBytes));
                    }
                }
                allResults.AddRange(setRows);
            }
            allBufferedRows.Clear();
            return allResults;
        }

        bool hasAgg = havingClause != null || finalColumns.Any(c => IsAggregate(c.Expression));
        var aggregateSpecs = new List<(int ColumnIndex, FunctionCallExpression Function, AggregateState State)>();
        var havingAggSpecs = new List<(FunctionCallExpression Function, AggregateState State)>();
        var havingGroupings = new List<FunctionCallExpression>();

        // Identify all aggregates in SELECT.
        // Top-level aggregate functions map to a column index; aggregates nested inside CASE /
        // scalar wrappers (e.g. COALESCE(SUM(x), 0)) use ColumnIndex=-1 and are accessed
        // via the AGG_<expr> key written into the result row during finalization.
        for (int i = 0; i < finalColumns.Count; i++)
        {
            if (finalColumns[i].Expression is FunctionCallExpression f && IsAggregateFunction(f))
            {
                aggregateSpecs.Add((i, f, CreateState(f)));
            }
            else if (IsAggregate(finalColumns[i].Expression) || IsWindowFunction(finalColumns[i].Expression))
            {
                var nestedAggs = new List<FunctionCallExpression>();
                CollectAggregates(finalColumns[i].Expression, nestedAggs);
                foreach (var nested in nestedAggs)
                {
                    if (!aggregateSpecs.Any(s => s.Function.ToSql().Equals(nested.ToSql(), StringComparison.OrdinalIgnoreCase)))
                        aggregateSpecs.Add((-1, nested, CreateState(nested)));
                }
            }
        }

        // Identify all aggregates in HAVING
        if (havingClause != null)
        {
            var havingAggs = new List<FunctionCallExpression>();
            CollectAggregates(havingClause, havingAggs);
            CollectAggregates(havingClause, havingGroupings, f => f.Window == null && f.FunctionName.Equals("GROUPING", StringComparison.OrdinalIgnoreCase));
            foreach (var f in havingAggs)
            {
                havingAggSpecs.Add((f, CreateState(f)));
            }
        }

        // Single-Pass Aggregation
        var groupStates = new Dictionary<CompoundKey, (AggregateState[] SelectStates, AggregateState[] HavingStates)>();

        // RAM governor (precise byte accounting + shared arbiter lease): track live group-state
        // growth (including DISTINCT/STRING_AGG/PERCENTILE/HLL allocations) and result materialization.
        using var lease = memoryCeilingBytes > 0
            ? (_context.MemoryArbiter ?? MemoryGrantArbiter.Shared).AcquireLease()
            : UnlimitedMemoryGrantArbiter.Instance.AcquireLease();
        long trackedBytes = 0;
        long stateBytes = 0;

        // A scalar aggregate streams its whole input here, which can be billions of rows. Pass the
        // run's token to the source and check it ourselves too, since not every source observes it.
        var cancellationToken = _context.CancellationToken;
        long rowsSeen = 0;
        IReadOnlyList<string> sourceColumns = [];
        await foreach (var row in inputStream.WithCancellation(cancellationToken))
        {
            if (rowsSeen == 0) sourceColumns = row.GetColumnNames().ToList();
            if ((++rowsSeen & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
            CompoundKey key;
            if (groupBy != null && groupBy.Count > 0)
            {
                // The key remembers the text it was built from, so a grouped VARCHAR '123' is
                // returned as text and not as the number it was compared as.
                var vals = new object?[groupBy.Count];
                for (int i = 0; i < groupBy.Count; i++) vals[i] = await EvaluateGroupExpr(groupBy[i], finalColumns, row);
                key = CompoundKey.ForGroup(vals);
            }
            else key = new CompoundKey("GLOBAL");

            if (!groupStates.TryGetValue(key, out var states))
            {
                var sStates = aggregateSpecs.Select(s => CreateState(s.Function)).ToArray();
                var hStates = havingAggSpecs.Select(s => CreateState(s.Function)).ToArray();
                states = (sStates, hStates);
                groupStates[key] = states;

                if (memoryCeilingBytes > 0)
                {
                    long initialStateHeap = 0;
                    foreach (var s in sStates) initialStateHeap += s.InitialHeapBytes;
                    foreach (var h in hStates) initialStateHeap += h.InitialHeapBytes;
                    stateBytes = checked(stateBytes + RowMemory.EstimateKeyBytes(key) + (sStates.Length + hStates.Length) * 64L + 48L + initialStateHeap);
                    ReserveOrThrow(lease, ref trackedBytes, stateBytes);
                }
            }

            // Update states and track dynamic per-row growth (e.g., DISTINCT, STRING_AGG, PERCENTILE).
            long addedStateBytes = 0;
            for (int i = 0; i < aggregateSpecs.Count; i++)
            {
                addedStateBytes = checked(addedStateBytes + await states.SelectStates[i].Update(row, aggregateSpecs[i].Function, _context));
            }
            for (int i = 0; i < havingAggSpecs.Count; i++)
            {
                addedStateBytes = checked(addedStateBytes + await states.HavingStates[i].Update(row, havingAggSpecs[i].Function, _context));
            }
            if (memoryCeilingBytes > 0 && addedStateBytes > 0)
            {
                stateBytes = checked(stateBytes + addedStateBytes);
                ReserveOrThrow(lease, ref trackedBytes, stateBytes);
            }
        }

        // Without a key there is one group, also for no rows. So it is for the empty set of GROUPING SETS (#392).
        if (groupStates.Count == 0 && (hasAgg || allKeys != null) && (groupBy == null || groupBy.Count == 0))
        {
            var sStates = aggregateSpecs.Select(s => CreateState(s.Function)).ToArray();
            var hStates = havingAggSpecs.Select(s => CreateState(s.Function)).ToArray();
            groupStates[new CompoundKey("GLOBAL")] = (sStates, hStates);
        }

        var resultRows = new List<Row>();
        var schema = new TableSchema(colNames);
        long resultMaterializedBytes = 0;
        GroupedItems? items = null;
        var boundItems = new Expression?[finalColumns.Count];
        Expression? boundHaving = null;
        foreach (var kvp in groupStates)
        {
            var key = kvp.Key;
            var states = kvp.Value;

            var resRow = new Row(schema);

            // Finalize aggregates
            for (int i = 0; i < aggregateSpecs.Count; i++)
            {
                var val = await states.SelectStates[i].Finalize(this);
                if (aggregateSpecs[i].ColumnIndex >= 0)
                    resRow[aggregateSpecs[i].ColumnIndex] = val;
                resRow[$"AGG_{aggregateSpecs[i].Function.ToSql().ToUpperInvariant()}"] = val;
            }

            // Fill non-aggregate columns (grouping columns). This runs before HAVING so that HAVING
            // can name a SELECT alias of a grouping expression.
            for (int i = 0; i < finalColumns.Count; i++)
            {
                if (aggregateSpecs.Any(spec => spec.ColumnIndex == i)) continue; // Already filled by aggregate

                int groupIdx = -1;
                if (groupBy != null)
                {
                    groupIdx = groupBy.FindIndex(g => NormalizedToSql(g).Equals(NormalizedToSql(finalColumns[i].Expression), StringComparison.OrdinalIgnoreCase));
                    if (groupIdx == -1) // check for alias match
                    {
                        groupIdx = groupBy.FindIndex(g => g is IdentifierExpression { IsSourceColumn: false } id && string.Equals(id.Name, finalColumns[i].Alias, StringComparison.OrdinalIgnoreCase));
                    }
                }

                if (groupIdx >= 0 && groupIdx < key.Length)
                {
                    resRow[i] = key.Original(groupIdx);
                }
                else if (IsWindowFunction(finalColumns[i].Expression)) { /* Handled later */ }
                else if (finalColumns[i].Expression is LiteralExpression literal)
                {
                    // COMPAT_BREAK: 0.25
                    var omitted = allKeys?.Any(g => ReferenceEquals(g, literal) ||
                        (g is IdentifierExpression { IsSourceColumn: false } id &&
                         string.Equals(id.Name, finalColumns[i].Alias, StringComparison.OrdinalIgnoreCase))) == true;
                    resRow[i] = omitted ? null : await _context.EvaluateValue(literal, resRow);
                }
                else
                {
                    items ??= new GroupedItems(groupBy, allKeys, finalColumns, sourceColumns, NormalizedToSql, IsAggregateFunction);
                    var item = boundItems[i] ??= items.Bind(finalColumns[i].Expression);
                    try
                    {
                        resRow[i] = await _context.EvaluateValue(item, items.ContextOf(key.Original, resRow, colNames.Take(i).ToList()));
                    }
                    catch (ExecutionException ex) when (sourceColumns.Count == 0 && ex.Message.StartsWith("Unknown ", StringComparison.Ordinal)
                        && item.GetSourceColumns().FirstOrDefault() is { } column)
                    {
                        // Without rows, the columns of the source are not known here.
                        throw GroupedItems.Ungrouped(column, finalColumns[i]);
                    }
                }
            }

            // Check HAVING
            if (havingClause != null)
            {
                var havingContext = resRow.Clone(); // Use finalized aggregates
                for (int i = 0; i < havingAggSpecs.Count; i++)
                {
                    var val = await states.HavingStates[i].Finalize(this);
                    havingContext[$"AGG_{havingAggSpecs[i].Function.ToSql().ToUpperInvariant()}"] = val;
                }
                // GROUPING(g) is the same for every group of a pass (#411).
                foreach (var grouping in havingGroupings)
                {
                    items ??= new GroupedItems(groupBy, allKeys, finalColumns, sourceColumns, NormalizedToSql, IsAggregateFunction);
                    havingContext[$"AGG_{grouping.ToSql().ToUpperInvariant()}"] = ((LiteralExpression)items.Bind(grouping)).Value;
                }
                // A key of another pass of ROLLUP, CUBE or GROUPING SETS is NULL.
                foreach (var other in allKeys?.OfType<IdentifierExpression>() ?? [])
                    havingContext[other.Name.Split('.').Last()] = null;
                // For grouping columns in HAVING
                if (groupBy != null)
                {
                    for (int i = 0; i < groupBy.Count; i++)
                    {
                        if (groupBy[i] is IdentifierExpression id) havingContext[id.Name.Split('.').Last()] = key.Original(i);
                    }
                }
                items ??= new GroupedItems(groupBy, allKeys, finalColumns, sourceColumns, NormalizedToSql, IsAggregateFunction);
                boundHaving ??= items.BindHaving(havingClause);
                items.AddKeys(havingContext, key.Original);

                if (!await _context.EvaluateCondition(boundHaving, havingContext)) continue;
            }

            if (memoryCeilingBytes > 0)
            {
                resultMaterializedBytes = checked(resultMaterializedBytes + resRow.EstimateHeapBytes() + 24L);
                ReserveOrThrow(lease, ref trackedBytes, checked(stateBytes + resultMaterializedBytes));
            }

            resultRows.Add(resRow);
        }

        groupStates.Clear();
        return resultRows;
    }

    private async Task<object?> EvaluateGroupExpr(Expression expr, List<SelectColumn> finalColumns, Row row)
        => await _context.EvaluateValue(ResolveAlias(expr, finalColumns), row);

    /// <summary>
    /// Marks the keys that name both a column and the alias of another expression. The column wins, as in other databases:
    /// <c>SELECT a % 2 AS a ... GROUP BY a</c> has one group for each <c>a</c> (#396).
    /// </summary>
    internal static async Task<(IAsyncEnumerable<Row> Rows, List<Expression>? GroupBy, GroupingSetClause? GroupingSet)> BindSourceKeys(
        IAsyncEnumerable<Row> rows, List<Expression>? groupBy, GroupingSetClause? groupingSet, List<SelectColumn> columns)
    {
        bool HasTwoMeanings(Expression key) => key is IdentifierExpression { IsSourceColumn: false } id && !ReferenceEquals(ResolveAlias(key, columns), key)
            && !(ResolveAlias(key, columns) is IdentifierExpression named && named.Name.Equals(id.Name, StringComparison.OrdinalIgnoreCase));

        if (!(groupBy ?? []).Concat(groupingSet?.GroupSets.SelectMany(set => set) ?? []).Any(HasTwoMeanings)) return (rows, groupBy, groupingSet);

        // Only the rows tell which columns a join, a subquery or a file has.
        var enumerator = rows.GetAsyncEnumerator();
        bool hasRow;
        try { hasRow = await enumerator.MoveNextAsync(); }
        catch { await enumerator.DisposeAsync(); throw; }
        var first = hasRow ? enumerator.Current : null;

        List<Expression> Mark(List<Expression> keys) => keys.Select(key =>
            HasTwoMeanings(key) && first?.HasColumn(((IdentifierExpression)key).Name) == true ? (IdentifierExpression)key with { IsSourceColumn = true } : key).ToList();
        return (Replay(first, enumerator), groupBy == null ? null : Mark(groupBy),
            groupingSet == null ? null : new GroupingSetClause(groupingSet.Type, groupingSet.GroupSets.Select(Mark).ToList()));

        static async IAsyncEnumerable<Row> Replay(Row? first, IAsyncEnumerator<Row> rest)
        {
            await using (rest)
            {
                if (first == null) yield break;
                yield return first;
                while (await rest.MoveNextAsync()) yield return rest.Current;
            }
        }
    }

    /// <summary>GROUP BY can name the alias of a select item. The spill path reads its keys the same way (#360).</summary>
    internal static Expression ResolveAlias(Expression key, List<SelectColumn> columns) =>
        key is IdentifierExpression { IsSourceColumn: false } id
        && columns.FirstOrDefault(column => string.Equals(column.Alias, id.Name, StringComparison.OrdinalIgnoreCase)) is { } named
            ? named.Expression
            : key;

    /// <summary>Expands a GroupingSetClause into a list of effective GROUP BY lists (one per pass).</summary>
    public List<List<Expression>> ExpandGroupingSets(GroupingSetClause clause)
    {
        var cols = clause.GroupSets[0]; // ROLLUP/CUBE: single list; GroupingSets: N lists
        int n = cols.Count;
        int limit = _context.MaxGroupingSets;

        int totalSets = clause.Type switch
        {
            GroupingSetType.Rollup => n + 1,
            GroupingSetType.Cube => (int)Math.Pow(2, n),
            _ => clause.GroupSets.Count
        };

        if (totalSets > limit)
        {
            throw new ExecutionException($"{clause.Type} operation exceeds the maximum grouping sets limit ({limit}). " +
                $"It would produce {totalSets:N0} sets. Use SET MAX_GROUPING_SETS to increase if necessary.");
        }

        if (totalSets > 64)
        {
            _logger.Warning("{Type} operation generates {Count:N0} grouping sets, which may impact performance.", clause.Type, totalSets);
        }

        if (clause.Type == GroupingSetType.Rollup)
        {
            // ROLLUP(a, b, c) → (a,b,c), (a,b), (a), ()
            var result = new List<List<Expression>>();
            for (int i = n; i >= 0; i--)
                result.Add(cols.Take(i).ToList());
            return result;
        }

        if (clause.Type == GroupingSetType.Cube)
        {
            // CUBE(a, b, c) → all 2^n subsets in descending cardinality order
            var result = new List<List<Expression>>();
            for (int mask = (1 << n) - 1; mask >= 0; mask--)
            {
                var subset = new List<Expression>();
                for (int bit = 0; bit < n; bit++)
                    if ((mask & (1 << bit)) != 0) subset.Add(cols[bit]);
                result.Add(subset);
            }
            return result;
        }

        // GroupingSets: use the sets as-is
        return clause.GroupSets.Select(s => s.ToList()).ToList();
    }

    internal static string NormalizedToSql(Expression e)
    {
        if (e == null) return "";
        var sql = e.ToSql().ToUpperInvariant();
        // Remove parentheses for matching purposes
        while (sql.StartsWith("(") && sql.EndsWith(")")) sql = sql.Substring(1, sql.Length - 2);
        return sql.Trim();
    }

    public bool IsAggregate(Expression? expr)
    {
        if (expr == null) return false;
        if (expr is FunctionCallExpression f)
        {
            if (IsAggregateFunction(f)) return true;

            return f.Arguments.Any(a => IsAggregate(a));
        }
        if (expr is BinaryExpression b) return IsAggregate(b.Left) || IsAggregate(b.Right);
        if (expr is UnaryExpression u) return IsAggregate(u.Expression);
        if (expr is CaseExpression c)
        {
            if (IsAggregate(c.InputExpression)) return true;
            if (c.WhenClauses.Any(w => IsAggregate(w.Condition) || IsAggregate(w.Result))) return true;
            return IsAggregate(c.ElseResult);
        }
        if (expr is IsNullExpression isnull) return IsAggregate(isnull.Expression);
        if (expr is IsDistinctFromExpression idf) return IsAggregate(idf.Left) || IsAggregate(idf.Right);
        if (expr is InExpression inExpr)
        {
            if (IsAggregate(inExpr.Left)) return true;
            if (inExpr.Right is ListExpression list) return list.Items.Any(e => IsAggregate(e));
            return IsAggregate(inExpr.Right);
        }
        if (expr is BetweenExpression between) return IsAggregate(between.Left) || IsAggregate(between.Start) || IsAggregate(between.End);
        if (expr is LikeExpression like) return IsAggregate(like.Left) || IsAggregate(like.Pattern) || IsAggregate(like.EscapeChar);
        if (expr is ListExpression l) return l.Items.Any(e => IsAggregate(e));

        return false;
    }

    public bool IsWindowFunction(Expression expr) => WindowEngine.ContainsWindowFunction(expr);

    /// <summary>
    /// True when the expressions hold at least one aggregate and every aggregate keeps a fixed-size
    /// running state (no <c>DISTINCT</c>, <c>STRING_AGG</c> or percentile, which hold every value).
    /// Without GROUP BY such an aggregate needs O(1) memory whatever the input length.
    /// </summary>
    public bool HasOnlyConstantMemoryAggregates(IEnumerable<Expression?> expressions)
    {
        var aggregates = new List<FunctionCallExpression>();
        foreach (var expression in expressions)
            if (expression != null) CollectAggregates(expression, aggregates);
        return aggregates.Count > 0 && aggregates.All(IsConstantMemoryAggregate);
    }

    private static bool IsConstantMemoryAggregate(FunctionCallExpression f)
        => !f.IsDistinct && f.FunctionName.ToUpperInvariant() is
            "COUNT" or "SUM" or "TOTAL" or "AVG" or "MIN" or "MAX" or "EVERY" or "ANY" or "SOME"
            or "APPROX_COUNT_DISTINCT"
            or "VAR" or "VARP" or "VAR_SAMP" or "VAR_POP"
            or "STDEV" or "STDEVP" or "STDDEV" or "STDDEV_SAMP" or "STDDEV_POP"
            or "CORR" or "COVAR_SAMP" or "COVAR_POP";

    internal static bool IsAggregateFunction(FunctionCallExpression f)
    {
        return f.Window == null && IsAggregateFunctionName(f.FunctionName);
    }

    private static bool IsAggregateFunctionName(string functionName)
    {
        var name = functionName.ToUpperInvariant();
        return name == "COUNT" || name == "SUM" || name == "AVG" || name == "MIN" || name == "MAX"
            || name == "EVERY" || name == "ANY" || name == "SOME"
            || name == "APPROX_COUNT_DISTINCT"
            || name == "STRING_AGG" || name == "LIST_AGG" || name == "LISTAGG" || name == "MEDIAN"
            || name == "PERCENTILE_CONT" || name == "PERCENTILE_DISC"
            || name == "VAR" || name == "VARP" || name == "VAR_SAMP" || name == "VAR_POP"
            || name == "STDEV" || name == "STDEVP" || name == "STDDEV" || name == "STDDEV_SAMP" || name == "STDDEV_POP"
            || name == "CORR" || name == "COVAR_SAMP" || name == "COVAR_POP"
            || name == "TOTAL" || name == "GROUP_CONCAT";
    }

    /// <summary>Finds the aggregates in an expression, or the function calls that <paramref name="wanted"/> selects.</summary>
    private void CollectAggregates(Expression expr, List<FunctionCallExpression> aggs, Func<FunctionCallExpression, bool>? wanted = null)
    {
        if (expr == null) return;
        if (expr is FunctionCallExpression f)
        {
            if ((wanted ?? IsAggregateFunction)(f))
            {
                var fSql = f.ToSql();
                if (!aggs.Any(a => a.ToSql().Equals(fSql, StringComparison.OrdinalIgnoreCase)))
                    aggs.Add(f);
            }
            else
            {
                foreach (var arg in f.Arguments) CollectAggregates(arg, aggs, wanted);
                // ROW_NUMBER() OVER (ORDER BY SUM(v)) needs the sum of each group.
                if (f.Window == null) return;
                foreach (var key in f.Window.PartitionBy ?? []) CollectAggregates(key, aggs, wanted);
                foreach (var order in f.Window.OrderBy ?? []) CollectAggregates(order.Expression, aggs, wanted);
                if (f.Filter != null) CollectAggregates(f.Filter, aggs, wanted);
            }
        }
        else if (expr is BinaryExpression b)
        {
            CollectAggregates(b.Left, aggs, wanted);
            CollectAggregates(b.Right, aggs, wanted);
        }
        else if (expr is UnaryExpression u) CollectAggregates(u.Expression, aggs, wanted);
        else if (expr is CaseExpression c)
        {
            if (c.InputExpression != null) CollectAggregates(c.InputExpression, aggs, wanted);
            foreach (var w in c.WhenClauses)
            {
                CollectAggregates(w.Condition, aggs, wanted);
                CollectAggregates(w.Result, aggs, wanted);
            }
            if (c.ElseResult != null) CollectAggregates(c.ElseResult, aggs, wanted);
        }
        else if (expr is IsNullExpression isnull) CollectAggregates(isnull.Expression, aggs, wanted);
        else if (expr is IsDistinctFromExpression idf) { CollectAggregates(idf.Left, aggs, wanted); CollectAggregates(idf.Right, aggs, wanted); }
        else if (expr is InExpression inExpr)
        {
            CollectAggregates(inExpr.Left, aggs, wanted);
            CollectAggregates(inExpr.Right, aggs, wanted);
        }
        else if (expr is ListExpression l)
        {
            foreach (var item in l.Items) CollectAggregates(item, aggs, wanted);
        }
        else if (expr is BetweenExpression between)
        {
            CollectAggregates(between.Left, aggs, wanted);
            CollectAggregates(between.Start, aggs, wanted);
            CollectAggregates(between.End, aggs, wanted);
        }
        else if (expr is LikeExpression like)
        {
            CollectAggregates(like.Left, aggs, wanted);
            CollectAggregates(like.Pattern, aggs, wanted);
            if (like.EscapeChar != null) CollectAggregates(like.EscapeChar, aggs, wanted);
        }
    }

    /// <summary>
    /// #386: in a subquery without its own table, an aggregate over a column belongs to the outer query. ETL-SQL would
    /// run it for each row, which gives other results, so it is refused.
    /// </summary>
    public void RefuseOuterColumns(IEnumerable<Expression?> expressions, IEnumerable<Row> outerRows)
    {
        var aggregates = new List<FunctionCallExpression>();
        foreach (var expression in expressions) if (expression != null) CollectAggregates(expression, aggregates);
        foreach (var aggregate in aggregates)
        {
            // The name of a date part, as in DATEADD(day, 1, @d), is no column.
            var column = aggregate.GetSourceColumns().FirstOrDefault(name => name != "*"
                && (!s_dateParts.Contains(name) || outerRows.Any(row => row != null && row.TryGetValue(name, out _))));
            if (column != null)
                throw new ExecutionException($"{aggregate.ToSql()} is in a subquery without FROM, but '{column}' is a column of the outer query. "
                    + "Write the aggregate in the outer query, or give the subquery its own FROM.");
        }
    }

    private static readonly HashSet<string> s_dateParts = new(StringComparer.OrdinalIgnoreCase)
    {
        "year", "yyyy", "yy", "quarter", "qq", "q", "month", "mm", "m", "week", "wk", "ww", "isoweek", "weekday", "dw", "dayofyear", "dy", "y",
        "day", "dd", "d", "hour", "hh", "minute", "mi", "n", "second", "ss", "s", "millisecond", "ms", "microsecond", "mcs",
    };

    private static string AggregateName(FunctionCallExpression function)
    {
        var name = function.FunctionName.ToUpperInvariant();
        if (name is "CORR" or "COVAR_SAMP" or "COVAR_POP")
        {
            if (function.Arguments.Count < 2)
                throw new ExecutionException($"{name} requires two input expressions.");
        }
        else if (function.Arguments.Count == 0 && name != "COUNT" && IsAggregateFunctionName(name))
        {
            throw new ExecutionException($"{name} requires an input expression.");
        }
        return name;
    }

    public async Task<object?> EvaluateAggregate(Expression expr, List<Row> rows)
    {
        var scope = new ProtectionScope();
        try { return scope.Close(await EvaluateAggregate(expr, rows, scope)); }
        catch (Exception ex) when (scope.MustReplace(ex)) { throw ProtectedValueException.Failed(ex); }
    }

    private async Task<object?> EvaluateAggregate(Expression expr, List<Row> rows, ProtectionScope scope)
    {
        if (expr is FunctionCallExpression f)
        {
            var name = AggregateName(f);
            if (f.Filter != null)
            {
                var filteredRows = new List<Row>();
                foreach (var row in rows)
                {
                    if (await _context.EvaluateCondition(f.Filter, row))
                        filteredRows.Add(row);
                }
                rows = filteredRows;
            }

            // Collect results for all arguments
            var valsByArg = new List<List<object?>>();
            for (int i = 0; i < f.Arguments.Count; i++)
            {
                var argVals = new List<object?>();
                foreach (var r in rows) argVals.Add(scope.Open(await _context.EvaluateValue(f.Arguments[i], r)));
                valsByArg.Add(argVals);
            }

            switch (name)
            {
                case "COUNT":
                    if (f.Arguments.Count == 0) return (decimal)rows.Count;
                    var countVals = f.IsDistinct ? valsByArg[0].Distinct(DistinctValueComparer.Instance) : valsByArg[0];
                    return (decimal)countVals.Count(v => v is not null and not DBNull || (f.Arguments[0] is IdentifierExpression id && id.Name == "*"));
                case "APPROX_COUNT_DISTINCT":
                    var approxState = new HyperLogLogState();
                    foreach (var val in valsByArg[0])
                        approxState.Add(val);
                    return approxState.Estimate();
                case "SUM":
                    {
                        var sumVals = f.IsDistinct ? valsByArg[0].Distinct(DistinctValueComparer.Instance) : valsByArg[0];
                        var nonNulls = sumVals.Where(v => v is not null and not DBNull).ToList();
                        if (nonNulls.Count == 0) return null;
                        return NumericResult.Of(nonNulls.Sum(v => SafeToDecimal(v, _context)), nonNulls.Exists(NumericResult.IsFloat));
                    }
                case "AVG":
                    {
                        var avgVals = f.IsDistinct ? valsByArg[0].Distinct(DistinctValueComparer.Instance) : valsByArg[0];
                        var nonNulls = avgVals.Where(v => v is not null and not DBNull).ToList();
                        if (nonNulls.Count == 0) return null;
                        // avg.md: AVG never applies integer division, whatever the input type.
                        return NumericResult.Average(nonNulls.Sum(v => SafeToDecimal(v, _context)), nonNulls.Count, nonNulls.Exists(NumericResult.IsFloat));
                    }
                case "MIN":
                    {
                        var nonNulls = valsByArg[0].Where(v => v is not null and not DBNull).ToList();
                        if (nonNulls.Count == 0) return null;
                        return nonNulls.Min(Comparer<object?>.Create(_context.CompareConstants));
                    }
                case "MAX":
                    {
                        var nonNulls = valsByArg[0].Where(v => v is not null and not DBNull).ToList();
                        if (nonNulls.Count == 0) return null;
                        return nonNulls.Max(Comparer<object?>.Create(_context.CompareConstants));
                    }
                case "EVERY":
                    return EvaluateBooleanAggregate(valsByArg[0], requireAll: true);
                case "ANY":
                case "SOME":
                    return EvaluateBooleanAggregate(valsByArg[0], requireAll: false);
                case "TOTAL":
                case "LIST_AGG":
                case "LISTAGG":
                case "MEDIAN":
                    {
                        var state = CreateState(f);
                        foreach (var row in rows) await state.Update(row, f, _context);
                        return await state.Finalize(this);
                    }
                case "STRING_AGG":
                    {
                        var separator = f.Arguments.Count >= 2 ? (scope.Open(await _context.EvaluateValue(f.Arguments[1], new Row())))?.ToString() ?? "" : ",";
                        if (f.WithinGroupOrderBy != null) return string.Join(separator, await SortRows(rows, f.WithinGroupOrderBy, scope));
                        var joined = valsByArg[0].Where(v => v != null && v != DBNull.Value).Select(v => v!.ToString()).ToList();
                        return joined.Count == 0 ? null : string.Join(separator, joined);
                    }
                case "GROUP_CONCAT":
                    {
                        if (valsByArg.Count == 0) return null;
                        var vals = valsByArg[0];
                        var nonNullVals = vals.Where(v => v != null && v != DBNull.Value);
                        if (f.IsDistinct)
                        {
                            nonNullVals = nonNullVals.Distinct(DistinctValueComparer.Instance);
                        }
                        var listToJoin = nonNullVals.Select(v => v!.ToString()).ToList();
                        if (listToJoin.Count == 0) return null;

                        string separator = ",";
                        if (f.Arguments.Count >= 2)
                        {
                            var sepObj = rows.Count > 0 ? scope.Open(await _context.EvaluateValue(f.Arguments[1], rows[0])) : scope.Open(await _context.EvaluateValue(f.Arguments[1], new Row()));
                            separator = sepObj?.ToString() ?? ",";
                        }
                        return string.Join(separator, listToJoin);
                    }
                case "PERCENTILE_CONT":
                    return await EvaluatePercentileCont(WithOrder(f), rows, scope);
                case "PERCENTILE_DISC":
                    return await EvaluatePercentileDisc(WithOrder(f), rows, scope);
                case "VAR":
                case "VAR_SAMP":
                    return Float(CalculateVariance(valsByArg[0], false));
                case "VARP":
                case "VAR_POP":
                    return Float(CalculateVariance(valsByArg[0], true));
                case "STDEV":
                case "STDDEV_SAMP":
                case "STDDEV":
                    return Float(CalculateStDev(valsByArg[0], false));
                case "STDEVP":
                case "STDDEV_POP":
                    return Float(CalculateStDev(valsByArg[0], true));
                case "COVAR_SAMP":
                    return Float(CalculateCovariance(valsByArg[0], valsByArg[1], false));
                case "COVAR_POP":
                    return Float(CalculateCovariance(valsByArg[0], valsByArg[1], true));
                case "CORR":
                    return Float(CalculateCorrelation(valsByArg[0], valsByArg[1]));
                default:
                    throw new ExecutionException(
                        _context.FunctionRegistry.IsRegistered(name)
                            ? $"{name} is not an aggregate or window function, so it cannot have OVER."
                            : $"Unknown aggregate or window function: {name}.", null, f.Line, f.Column);
            }
        }
        return null;
    }

    private static object? Float(decimal? value) => value is { } number ? NumericResult.Of(number, isFloat: true) : null;

    private decimal? CalculateVariance(List<object?> vals, bool population)
    {
        var numbers = vals.Where(v => v is not null and not DBNull).Select(v => SafeToDecimal(v, _context)).ToList();
        int n = numbers.Count;
        if (n == 0 || (!population && n == 1)) return null;

        decimal avg = numbers.Average();
        decimal sumSqDiff = numbers.Sum(x => (x - avg) * (x - avg));
        return sumSqDiff / (population ? n : n - 1);
    }

    /// <summary>x = ANY([1, 2]) of other databases compared x with true (#393).</summary>
    private static void RequireCondition(object value, string function)
    {
        if (value is ListValue)
            throw new ExecutionException($"{function.ToUpperInvariant()} needs a condition, such as {function.ToUpperInvariant()}(a > 5), and not a list. To compare with the items of a list, use IN, such as x IN (1, 2).");
    }

    private static bool? EvaluateBooleanAggregate(IEnumerable<object?> vals, bool requireAll)
    {
        bool hasValue = false;
        bool result = requireAll;
        foreach (var val in vals)
        {
            if (val == null || val == DBNull.Value) continue;
            hasValue = true;
            RequireCondition(val, requireAll ? "EVERY" : "ANY");
            bool boolVal;
            try { boolVal = Convert.ToBoolean(val); }
            catch { boolVal = !string.IsNullOrEmpty(val.ToString()); }

            if (requireAll && !boolVal) return false;
            if (!requireAll && boolVal) return true;
            result = boolVal;
        }
        return hasValue ? result : null;
    }

    private decimal? CalculateStDev(List<object?> vals, bool population)
    {
        var var = CalculateVariance(vals, population);
        if (var == null) return null;
        return (decimal)Math.Sqrt((double)var.Value);
    }

    private decimal? CalculateCovariance(List<object?> xVals, List<object?> yVals, bool population)
    {
        var xNums = new List<decimal>();
        var yNums = new List<decimal>();
        for (int i = 0; i < xVals.Count; i++)
        {
            if (xVals[i] is not null and not DBNull && yVals[i] is not null and not DBNull)
            {
                xNums.Add(SafeToDecimal(xVals[i], _context));
                yNums.Add(SafeToDecimal(yVals[i], _context));
            }
        }

        int n = xNums.Count;
        if (n == 0 || (!population && n == 1)) return null;

        decimal xAvg = xNums.Average();
        decimal yAvg = yNums.Average();
        decimal sumDiffProd = 0;
        for (int i = 0; i < n; i++)
        {
            sumDiffProd += (xNums[i] - xAvg) * (yNums[i] - yAvg);
        }

        return sumDiffProd / (population ? n : n - 1);
    }

    private decimal? CalculateCorrelation(List<object?> xVals, List<object?> yVals)
    {
        var cov = CalculateCovariance(xVals, yVals, true);
        if (cov == null) return null;

        // Specifically for correlation, we need the standard deviations of the SAME set of pairs (where neither is NULL)
        var xNums = new List<decimal>();
        var yNums = new List<decimal>();
        for (int i = 0; i < xVals.Count; i++)
        {
            if (xVals[i] is not null and not DBNull && yVals[i] is not null and not DBNull)
            {
                xNums.Add(SafeToDecimal(xVals[i], _context));
                yNums.Add(SafeToDecimal(yVals[i], _context));
            }
        }

        if (xNums.Count == 0) return null;

        double xStd = Math.Sqrt((double)CalculateVariance(xNums.Cast<object?>().ToList(), true)!);
        double yStd = Math.Sqrt((double)CalculateVariance(yNums.Cast<object?>().ToList(), true)!);

        if (xStd == 0 || yStd == 0) return null;
        return (decimal)((double)cov.Value / (xStd * yStd));
    }

    private async Task<IEnumerable<string>> SortRows(List<Row> rows, List<OrderByClause> orderBy, ProtectionScope scope)
    {
        // Pre-evaluate sort keys to avoid Task.Result deadlocks in Sort()
        var sortData = new List<(Row row, object?[] keys)>();
        foreach (var row in rows)
        {
            var keys = new object?[orderBy.Count];
            for (int i = 0; i < orderBy.Count; i++)
            {
                keys[i] = scope.Open(await _context.EvaluateValue(orderBy[i].Expression, row));
            }
            sortData.Add((row, keys));
        }

        sortData.Sort((a, b) =>
        {
            for (int i = 0; i < orderBy.Count; i++)
            {
                int res = orderBy[i].OutputOrder(_context.CompareConstants(a.keys[i], b.keys[i]), a.keys[i], b.keys[i]);
                if (res != 0) return res;
            }
            return 0;
        });

        var results = new List<string>();
        foreach (var item in sortData)
        {
            // For STRING_AGG, we typicaly just need the first sort expression as the value
            results.Add(item.keys[0]?.ToString() ?? "");
        }
        return results;
    }

    /// <summary>
    /// PERCENTILE_CONT(p) WITHIN GROUP (ORDER BY expr) — continuous interpolation.
    /// Returns a linearly interpolated value at the p-th percentile.
    /// </summary>
    private async Task<object?> EvaluatePercentileCont(FunctionCallExpression f, List<Row> rows, ProtectionScope scope)
    {
        if (f.Arguments.Count == 0 || f.WithinGroupOrderBy == null || f.WithinGroupOrderBy.Count == 0)
            return null;

        double p = Convert.ToDouble(scope.Open(await _context.EvaluateValue(f.Arguments[0], new Row())));
        p = Math.Max(0.0, Math.Min(1.0, p));

        // Collect and sort values from the WITHIN GROUP ORDER BY expression
        var sortExpr = f.WithinGroupOrderBy[0].Expression;
        var sortedVals = new List<decimal>();
        var isFloat = false;
        foreach (var r in rows)
        {
            var v = scope.Open(await _context.EvaluateValue(sortExpr, r));
            if (v is null or DBNull) continue;
            sortedVals.Add(SafeToDecimal(v, _context));
            isFloat |= NumericResult.IsFloat(v);
        }
        if (sortedVals.Count == 0) return null;

        bool descending = f.WithinGroupOrderBy[0].Descending;
        sortedVals.Sort();
        if (descending) sortedVals.Reverse();

        if (sortedVals.Count == 1) return NumericResult.Average(sortedVals[0], 1, isFloat);

        double rowNumber = p * (sortedVals.Count - 1);
        int lower = (int)Math.Floor(rowNumber);
        int upper = (int)Math.Ceiling(rowNumber);
        if (lower == upper) return NumericResult.Average(sortedVals[lower], 1, isFloat);

        decimal fraction = (decimal)(rowNumber - lower);
        return NumericResult.Average(sortedVals[lower] + fraction * (sortedVals[upper] - sortedVals[lower]), 1, isFloat);
    }

    /// <summary>
    /// PERCENTILE_DISC(p) WITHIN GROUP (ORDER BY expr) — discrete selection.
    /// Returns the first value where cumulative distribution >= p.
    /// </summary>
    private async Task<object?> EvaluatePercentileDisc(FunctionCallExpression f, List<Row> rows, ProtectionScope scope)
    {
        if (f.Arguments.Count == 0 || f.WithinGroupOrderBy == null || f.WithinGroupOrderBy.Count == 0)
            return null;

        double p = Convert.ToDouble(scope.Open(await _context.EvaluateValue(f.Arguments[0], new Row())));
        p = Math.Max(0.0, Math.Min(1.0, p));

        var sortExpr = f.WithinGroupOrderBy[0].Expression;
        var sortedVals = new List<decimal>();
        var isFloat = false;
        foreach (var r in rows)
        {
            var v = scope.Open(await _context.EvaluateValue(sortExpr, r));
            if (v is null or DBNull) continue;
            sortedVals.Add(SafeToDecimal(v, _context));
            isFloat |= NumericResult.IsFloat(v);
        }
        if (sortedVals.Count == 0) return null;

        bool descending = f.WithinGroupOrderBy[0].Descending;
        sortedVals.Sort();
        if (descending) sortedVals.Reverse();

        for (int i = 0; i < sortedVals.Count; i++)
        {
            double cumDist = (double)(i + 1) / sortedVals.Count;
            if (cumDist >= p) return NumericResult.Of(sortedVals[i], isFloat);
        }
        return NumericResult.Of(sortedVals[sortedVals.Count - 1], isFloat);
    }
    private static decimal SafeToDecimal(object? v, IExecutionContext? context = null)
    {
        if (v is null or DBNull) return 0m;
        if (v is System.Numerics.BigInteger bi) return (decimal)bi;
        if (v is DateTime dt) throw new ExecutionException($"Cannot perform numeric aggregation on a date value: '{dt:yyyy-MM-dd HH:mm:ss}'. Ensure you are not summing a grouping column like 'month'.");
        if (v is DateOnly d) throw new ExecutionException($"Cannot perform numeric aggregation on a date value: '{d:yyyy-MM-dd}'. Ensure you are not summing a grouping column like 'month'.");
        if (v is TimeSpan ts) throw new ExecutionException($"Cannot perform numeric aggregation on a time duration: '{ts}'.");
        try { return NumericResult.Operand(v); }
        catch (Exception ex)
        {
            throw new ExecutionException($"Invalid numeric value for aggregation: '{TypeConverter.MessageText(v)}'. Details: {ex.Message}");
        }
    }


    /// <summary>
    /// <c>SUM(a, b)</c> and <c>COUNT(DISTINCT a, b)</c> used only the first argument, without an error (#366).
    /// </summary>
    internal void RequireOneArgument(SelectStatement statement)
    {
        // An empty table evaluates no row, so the query itself is checked.
        var filtered = new List<FunctionCallExpression>();
        foreach (var expression in statement.Columns.Select(column => column.Expression).Concat(statement.GroupBy ?? [])
                     .Concat((statement.OrderBy ?? []).Select(item => item.Expression))
                     .Concat((statement.Joins ?? []).Select(join => join.Condition))
                     .Append(statement.WhereClause).Append(statement.HavingClause).Append(statement.QualifyClause))
            if (expression != null) CollectAggregates(expression, filtered, HasUselessFilter);
        foreach (var call in filtered) RefuseUselessFilter(call);

        foreach (var expression in statement.Columns.Select(column => column.Expression).Append(statement.HavingClause).Append(statement.QualifyClause))
        {
            if (expression == null) continue;
            var calls = new List<FunctionCallExpression>(WindowEngine.CollectWindowCalls(expression));
            CollectAggregates(expression, calls);
            foreach (var call in calls)
            {
                if (call.Arguments.Count > 1 && AggregateName(call) is "SUM" or "TOTAL" or "COUNT" or "AVG" or "MIN" or "MAX" or "EVERY" or "ANY" or "SOME"
                    or "APPROX_COUNT_DISTINCT" or "VAR" or "VAR_SAMP" or "VARP" or "VAR_POP" or "STDEV" or "STDDEV" or "STDDEV_SAMP" or "STDEVP" or "STDDEV_POP" or "MEDIAN")
                    throw new ExecutionException(
                        $"{call.FunctionName.ToUpperInvariant()} takes one argument, but it has {call.Arguments.Count}."
                        + (AggregateName(call) is "MIN" or "MAX" ? " Use LEAST or GREATEST to compare values in one row." : ""),
                        null, call.Line, call.Column);
            }
        }
    }

    private static bool HasUselessFilter(FunctionCallExpression call) => call.Filter != null && !IsAggregateFunctionName(call.FunctionName);

    // COMPAT_BREAK: 0.24 — such a FILTER was ignored (#523).
    internal static void RefuseUselessFilter(FunctionCallExpression call)
    {
        if (HasUselessFilter(call))
            throw new ExecutionException($"{call.FunctionName.ToUpperInvariant()} is not an aggregate function of ETL-SQL, so it cannot have FILTER.",
                null, call.Line, call.Column);
    }

    // COMPAT_BREAK: 0.24 — a percentile without WITHIN GROUP was always NULL.
    private static FunctionCallExpression WithOrder(FunctionCallExpression f) => f.Arguments.Count == 1 && f.WithinGroupOrderBy is { Count: > 0 }
        ? f
        : throw new ExecutionException(
            $"{f.FunctionName} needs one fraction and WITHIN GROUP (ORDER BY ...), for example {f.FunctionName}(0.5) WITHIN GROUP (ORDER BY amount).",
            null, f.Line, f.Column);

    private AggregateState CreateState(FunctionCallExpression f)
    {
        var name = AggregateName(f);
        return name switch
        {
            "SUM" => new SumState(f.IsDistinct),
            "TOTAL" => new TotalState(f.IsDistinct),
            "COUNT" => new CountState(f.IsDistinct, f.Arguments.Count == 0 || (f.Arguments[0] is IdentifierExpression id && id.Name == "*")),
            "AVG" => new AvgState(f.IsDistinct),
            "MIN" => new MinState(),
            "MAX" => new MaxState(),
            "EVERY" => new BooleanAggregateState(requireAll: true),
            "ANY" => new BooleanAggregateState(requireAll: false),
            "SOME" => new BooleanAggregateState(requireAll: false),
            "APPROX_COUNT_DISTINCT" => new ApproxCountDistinctState(),
            "VAR" or "VAR_SAMP" or "VARP" or "VAR_POP"
                or "STDEV" or "STDDEV" or "STDDEV_SAMP" or "STDEVP" or "STDDEV_POP" => new VarianceState(name),
            "COVAR_SAMP" or "COVAR_POP" or "CORR" => new CovarianceState(name),
            "STRING_AGG" or "LIST_AGG" or "LISTAGG" or "GROUP_CONCAT" => new StringCollectionState(),
            "MEDIAN" => new MedianState(f.IsDistinct),
            "PERCENTILE_CONT" or "PERCENTILE_DISC" => new PercentileState(WithOrder(f).FunctionName.Equals("PERCENTILE_CONT", StringComparison.OrdinalIgnoreCase)),
            _ => new GenericState(f)
        };
    }

    /// <summary>
    /// One aggregate over one group. The states compute with real values; a result is protected when any
    /// value that went into it was.
    /// </summary>
    private abstract class AggregateState
    {
        private readonly ProtectionScope _scope = new();

        public virtual long InitialHeapBytes => 0;

        public async ValueTask<long> Update(Row row, FunctionCallExpression f, IExecutionContext context)
        {
            try { return await UpdateCore(row, f, context); }
            catch (Exception ex) when (_scope.MustReplace(ex)) { throw ProtectedValueException.Failed(ex); }
        }

        public async ValueTask<object?> Finalize(AggregateEngine engine)
        {
            try { return _scope.Close(await FinalizeCore(engine)); }
            catch (Exception ex) when (_scope.MustReplace(ex)) { throw ProtectedValueException.Failed(ex); }
        }

        protected async ValueTask<object?> Operand(IExecutionContext context, Expression expression, Row row)
            => _scope.Open(await context.EvaluateValue(expression, row));

        protected abstract ValueTask<long> UpdateCore(Row row, FunctionCallExpression f, IExecutionContext context);
        protected abstract ValueTask<object?> FinalizeCore(AggregateEngine engine);
    }

    private static async ValueTask<bool> PassesFilter(Row row, FunctionCallExpression f, IExecutionContext context)
        => f.Filter == null || await context.EvaluateCondition(f.Filter, row);

    private class SumState : AggregateState
    {
        private decimal _sum = 0;
        private bool _isFloat;
        private bool _hasValue = false;
        private HashSet<object?>? _distinctValues;
        private readonly bool _isDistinct;

        public SumState(bool isDistinct) { _isDistinct = isDistinct; if (_isDistinct) _distinctValues = new HashSet<object?>(DistinctValueComparer.Instance); }

        protected override async ValueTask<long> UpdateCore(Row row, FunctionCallExpression f, IExecutionContext context)
        {
            if (!await PassesFilter(row, f, context)) return 0;
            var val = await Operand(context, f.Arguments[0], row);
            if (val is not null and not DBNull)
            {
                _isFloat |= NumericResult.IsFloat(val);
                if (_isDistinct)
                {
                    if (_distinctValues!.Add(val))
                    {
                        _sum += SafeToDecimal(val, context);
                        _hasValue = true;
                        return checked(Row.EstimateValueBytes(val) + 32L);
                    }
                }
                else
                {
                    _sum += SafeToDecimal(val, context);
                    _hasValue = true;
                }
            }
            return 0;
        }

        protected override ValueTask<object?> FinalizeCore(AggregateEngine engine) => new ValueTask<object?>(_hasValue ? NumericResult.Of(_sum, _isFloat) : null);
    }

    private class TotalState : AggregateState
    {
        private decimal _sum = 0;
        private bool _isFloat;
        private HashSet<object?>? _distinctValues;
        private readonly bool _isDistinct;

        public TotalState(bool isDistinct)
        {
            _isDistinct = isDistinct;
            if (_isDistinct) _distinctValues = new HashSet<object?>(DistinctValueComparer.Instance);
        }

        protected override async ValueTask<long> UpdateCore(Row row, FunctionCallExpression f, IExecutionContext context)
        {
            if (!await PassesFilter(row, f, context)) return 0;
            var val = await Operand(context, f.Arguments[0], row);
            if (val is not null and not DBNull)
            {
                _isFloat |= NumericResult.IsFloat(val);
                if (_isDistinct)
                {
                    if (_distinctValues!.Add(val))
                    {
                        _sum += SafeToDecimal(val, context);
                        return checked(Row.EstimateValueBytes(val) + 32L);
                    }
                }
                else
                {
                    _sum += SafeToDecimal(val, context);
                }
            }
            return 0;
        }

        protected override ValueTask<object?> FinalizeCore(AggregateEngine engine) => new ValueTask<object?>(NumericResult.Of(_sum, _isFloat));
    }

    /// <summary>
    /// Equality for an aggregate's DISTINCT values. Binary values compare by content. An integer
    /// compares as the exact decimal it equals (#233): CAST(5 AS INT) is a CLR int, the literal 5 and
    /// a DECIMAL column hold a decimal, and they are one value, as GROUP BY, DISTINCT and UNION treat them.
    /// </summary>
    private sealed class DistinctValueComparer : IEqualityComparer<object?>
    {
        public static readonly DistinctValueComparer Instance = new();

        public new bool Equals(object? x, object? y)
        {
            if (x is byte[] bx && y is byte[] by)
                return bx.AsSpan().SequenceEqual(by);
            if (x is null || y is null) return x is null && y is null;
            return Key(x).Equals(Key(y));
        }

        public int GetHashCode(object obj) =>
            obj is byte[] bytes
                ? CompoundKey.GetBinaryHashCode(bytes)
                : Key(obj).GetHashCode();

        // COMPAT_BREAK: 0.24 — an integer and a decimal of the same value used to count as two.
        private static object Key(object value) => value switch
        {
            byte or sbyte or short or ushort or int or uint or long or ulong
                => Convert.ToDecimal(value, System.Globalization.CultureInfo.InvariantCulture),
            bool flag => flag ? 1m : 0m,
            double number => ValueComparison.TryToDecimal(number, out var wide) ? wide : number,
            float number => ValueComparison.TryToDecimal(number, out var narrow) ? narrow : (double)number,
            string text => ValueComparison.Comparable(text),
            _ => value
        };
    }

    private class CountState : AggregateState
    {
        private long _count = 0;
        private HashSet<object?>? _distinctValues;
        private readonly bool _isDistinct;
        private readonly bool _isStar;

        public CountState(bool isDistinct, bool isStar) { _isDistinct = isDistinct; _isStar = isStar; if (_isDistinct) _distinctValues = new HashSet<object?>(DistinctValueComparer.Instance); }

        protected override async ValueTask<long> UpdateCore(Row row, FunctionCallExpression f, IExecutionContext context)
        {
            if (!await PassesFilter(row, f, context)) return 0;
            if (_isStar)
            {
                _count++;
                return 0;
            }

            var val = await Operand(context, f.Arguments[0], row);
            if (val is not null and not DBNull)
            {
                if (_isDistinct)
                {
                    if (_distinctValues!.Add(val))
                    {
                        _count++;
                        return checked(Row.EstimateValueBytes(val) + 32L);
                    }
                }
                else _count++;
            }
            return 0;
        }

        protected override ValueTask<object?> FinalizeCore(AggregateEngine engine) => new ValueTask<object?>((decimal)_count);
    }

    private class AvgState : AggregateState
    {
        private decimal _sum = 0;
        private bool _isFloat;
        private long _count = 0;
        private HashSet<object?>? _distinctValues;
        private readonly bool _isDistinct;

        public AvgState(bool isDistinct) { _isDistinct = isDistinct; if (_isDistinct) _distinctValues = new HashSet<object?>(DistinctValueComparer.Instance); }

        protected override async ValueTask<long> UpdateCore(Row row, FunctionCallExpression f, IExecutionContext context)
        {
            if (!await PassesFilter(row, f, context)) return 0;
            var val = await Operand(context, f.Arguments[0], row);
            if (val is not null and not DBNull)
            {
                _isFloat |= NumericResult.IsFloat(val);
                if (_isDistinct)
                {
                    if (_distinctValues!.Add(val))
                    {
                        _sum += SafeToDecimal(val, context);
                        _count++;
                        return checked(Row.EstimateValueBytes(val) + 32L);
                    }
                }
                else
                {
                    _sum += SafeToDecimal(val, context);
                    _count++;
                }
            }
            return 0;
        }

        protected override ValueTask<object?> FinalizeCore(AggregateEngine engine)
        {
            if (_count == 0) return new ValueTask<object?>((object?)null);
            // COMPAT_BREAK: 0.24 — an integer AVG used to be truncated.
            // avg.md: AVG never applies integer division, whatever the input type (#233 made INT
            // columns and casts CLR integers, which this used to truncate).
            return new ValueTask<object?>(NumericResult.Average(_sum, _count, _isFloat));
        }
    }

    private class MinState : AggregateState
    {
        private object? _min = null;

        protected override async ValueTask<long> UpdateCore(Row row, FunctionCallExpression f, IExecutionContext context)
        {
            if (!await PassesFilter(row, f, context)) return 0;
            var val = await Operand(context, f.Arguments[0], row);
            if (val is not null and not DBNull)
            {
                // COMPAT_BREAK: 0.24 — text used to order by the language of the machine, and numbers with text failed.
                if (_min == null || context.CompareConstants(val, _min) < 0)
                {
                    long delta = Math.Max(0, Row.EstimateValueBytes(val) - (_min == null ? 0 : Row.EstimateValueBytes(_min)));
                    _min = val;
                    return delta;
                }
            }
            return 0;
        }

        protected override ValueTask<object?> FinalizeCore(AggregateEngine engine) => new ValueTask<object?>(_min);
    }

    private class MaxState : AggregateState
    {
        private object? _max = null;

        protected override async ValueTask<long> UpdateCore(Row row, FunctionCallExpression f, IExecutionContext context)
        {
            if (!await PassesFilter(row, f, context)) return 0;
            var val = await Operand(context, f.Arguments[0], row);
            if (val is not null and not DBNull)
            {
                if (_max == null || context.CompareConstants(val, _max) > 0)
                {
                    long delta = Math.Max(0, Row.EstimateValueBytes(val) - (_max == null ? 0 : Row.EstimateValueBytes(_max)));
                    _max = val;
                    return delta;
                }
            }
            return 0;
        }

        protected override ValueTask<object?> FinalizeCore(AggregateEngine engine) => new ValueTask<object?>(_max);
    }

    private class BooleanAggregateState : AggregateState
    {
        private readonly bool _requireAll;
        private bool _hasValue;
        private bool _result;

        public BooleanAggregateState(bool requireAll)
        {
            _requireAll = requireAll;
            _result = requireAll;
        }

        protected override async ValueTask<long> UpdateCore(Row row, FunctionCallExpression f, IExecutionContext context)
        {
            if (!await PassesFilter(row, f, context)) return 0;
            var val = await Operand(context, f.Arguments[0], row);
            if (val == null || val == DBNull.Value) return 0;
            _hasValue = true;
            bool boolVal;
            RequireCondition(val, f.FunctionName);
            try { boolVal = Convert.ToBoolean(val); }
            catch { boolVal = !string.IsNullOrEmpty(val.ToString()); }

            if (_requireAll && !boolVal) _result = false;
            else if (!_requireAll && boolVal) _result = true;
            else if (!_requireAll && !_result) _result = false;
            return 0;
        }

        protected override ValueTask<object?> FinalizeCore(AggregateEngine engine) => new ValueTask<object?>(_hasValue ? _result : null);
    }

    private sealed class ApproxCountDistinctState : AggregateState
    {
        private readonly HyperLogLogState _state = new();

        public override long InitialHeapBytes => 16_384L;

        protected override async ValueTask<long> UpdateCore(Row row, FunctionCallExpression f, IExecutionContext context)
        {
            if (!await PassesFilter(row, f, context)) return 0;
            var val = await Operand(context, f.Arguments[0], row);
            _state.Add(val);
            return 0;
        }

        protected override ValueTask<object?> FinalizeCore(AggregateEngine engine) => new ValueTask<object?>(_state.Estimate());
    }

    private sealed class HyperLogLogState
    {
        private const int Precision = 14;
        private const int RegisterCount = 1 << Precision;
        private readonly byte[] _registers = new byte[RegisterCount];

        public void Add(object? value)
        {
            if (value == null || value == DBNull.Value) return;

            ulong hash = HashValue(ValueComparison.ComparableKey(value)!);
            int index = (int)(hash >> (64 - Precision));
            ulong remaining = hash << Precision;
            int rank = CountLeadingZeros(remaining, 64 - Precision) + 1;
            if (rank > _registers[index]) _registers[index] = (byte)rank;
        }

        public decimal Estimate()
        {
            double sum = 0;
            int zeros = 0;
            foreach (var register in _registers)
            {
                sum += Math.Pow(2.0, -register);
                if (register == 0) zeros++;
            }

            const double alpha = 0.7213 / (1.0 + 1.079 / RegisterCount);
            double estimate = alpha * RegisterCount * RegisterCount / sum;

            if (estimate <= 2.5 * RegisterCount && zeros > 0)
                estimate = RegisterCount * Math.Log((double)RegisterCount / zeros);

            return (decimal)Math.Round(estimate, 2);
        }

        private static ulong HashValue(object value)
        {
            string stableValue = $"{value.GetType().FullName}:{Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)}";
            Span<byte> hash = stackalloc byte[32];
            SHA256.HashData(Encoding.UTF8.GetBytes(stableValue), hash);
            return BinaryPrimitives.ReadUInt64BigEndian(hash[..8]);
        }

        private static int CountLeadingZeros(ulong value, int width)
        {
            if (value == 0) return width;
            int count = 0;
            ulong mask = 1UL << 63;
            for (int i = 0; i < width; i++)
            {
                if ((value & mask) != 0) break;
                count++;
                mask >>= 1;
            }
            return count;
        }
    }

    private class GenericState : AggregateState
    {
        private readonly FunctionCallExpression _f;
        private readonly List<Row> _rows = new List<Row>();

        public GenericState(FunctionCallExpression f) { _f = f; }

        protected override async ValueTask<long> UpdateCore(Row row, FunctionCallExpression f, IExecutionContext context)
        {
            if (!await PassesFilter(row, f, context)) return 0;
            _rows.Add(row);
            return checked(row.EstimateHeapBytes() + 8L);
        }

        protected override async ValueTask<object?> FinalizeCore(AggregateEngine engine)
        {
            return await engine.EvaluateAggregate(_f, _rows);
        }
    }

    private sealed class StringCollectionState : AggregateState
    {
        private readonly List<CollectedValue> _values = new();
        private HashSet<object?>? _distinct;
        private string? _separator;
        private long _sequence;

        protected override async ValueTask<long> UpdateCore(Row row, FunctionCallExpression f, IExecutionContext context)
        {
            if (!await PassesFilter(row, f, context)) return 0;
            _function ??= f;
            var value = f.Arguments.Count == 0 ? null : await Operand(context, f.Arguments[0], row);
            // Aggregates skip NULL. STRING_AGG and LIST_AGG joined it as an empty string ('a,,b').
            if (value == null || value == DBNull.Value) return 0;
            if (f.IsDistinct && !(_distinct ??= new HashSet<object?>(DistinctValueComparer.Instance)).Add(value)) return 0;
            if (_separator == null && f.Arguments.Count >= 2)
                _separator = (await Operand(context, f.Arguments[1], row))?.ToString();
            object?[]? keys = null;
            if (f.WithinGroupOrderBy is { Count: > 0 })
            {
                keys = new object?[f.WithinGroupOrderBy.Count];
                for (var index = 0; index < keys.Length; index++)
                    keys[index] = await Operand(context, f.WithinGroupOrderBy[index].Expression, row);
            }
            _values.Add(new CollectedValue(value, keys, _sequence++));
            var orderBytes = keys == null ? 0L : RowMemory.EstimateValuesBytes(keys);
            return checked(Row.EstimateValueBytes(value) + orderBytes + 32L + (f.IsDistinct ? 32L : 0L));
        }

        protected override ValueTask<object?> FinalizeCore(AggregateEngine engine)
        {
            // No non-NULL value gives NULL, as for SUM or MAX, not an empty string.
            if (_values.Count == 0)
                return new ValueTask<object?>((object?)null);
            if (_values[0].OrderKeys != null)
            {
                _values.Sort((left, right) =>
                {
                    for (var index = 0; index < left.OrderKeys!.Length; index++)
                    {
                        var order = _function!.WithinGroupOrderBy![index].OutputOrder(
                            engine._context.CompareConstants(left.OrderKeys[index], right.OrderKeys![index]),
                            left.OrderKeys[index], right.OrderKeys[index]);
                        if (order != 0) return order;
                    }
                    return left.Sequence.CompareTo(right.Sequence);
                });
            }
            var separator = _separator ?? ",";
            var values = _values.Select(item => item.Value?.ToString() ?? string.Empty);
            return new ValueTask<object?>(string.Join(separator, values));
        }

        private FunctionCallExpression? _function;

        private readonly record struct CollectedValue(object? Value, object?[]? OrderKeys, long Sequence);
    }

    /// <summary>The middle value, or the average of the two middle values (#403).</summary>
    private sealed class MedianState(bool distinct) : AggregateState
    {
        private readonly List<decimal> _values = new();
        private bool _isFloat;

        protected override async ValueTask<long> UpdateCore(Row row, FunctionCallExpression f, IExecutionContext context)
        {
            if (!await PassesFilter(row, f, context)) return 0;
            var value = await Operand(context, f.Arguments[0], row);
            if (value is null or DBNull) return 0;
            _values.Add(SafeToDecimal(value, context));
            _isFloat |= NumericResult.IsFloat(value);
            return 16L;
        }

        protected override ValueTask<object?> FinalizeCore(AggregateEngine engine)
        {
            if (_values.Count == 0) return new ValueTask<object?>((object?)null);
            var sorted = (distinct ? _values.Distinct() : _values).Order().ToList();
            var (lower, upper) = (sorted[(sorted.Count - 1) / 2], sorted[sorted.Count / 2]);
            return new ValueTask<object?>(NumericResult.Average(lower + upper, 2, _isFloat));
        }
    }

    private sealed class PercentileState(bool continuous) : AggregateState
    {
        private readonly List<decimal> _values = new();
        private bool _isFloat;
        private double? _percentile;
        private bool _descending;

        protected override async ValueTask<long> UpdateCore(Row row, FunctionCallExpression f, IExecutionContext context)
        {
            if (!await PassesFilter(row, f, context) || f.WithinGroupOrderBy is not { Count: > 0 }) return 0;
            if (_percentile == null && f.Arguments.Count > 0)
            {
                _percentile = Math.Clamp(
                    Convert.ToDouble(await Operand(context, f.Arguments[0], row)), 0.0, 1.0);
                _descending = f.WithinGroupOrderBy[0].Descending;
            }
            var value = await Operand(context, f.WithinGroupOrderBy[0].Expression, row);
            if (value is not null and not DBNull)
            {
                _values.Add(SafeToDecimal(value, context));
                _isFloat |= NumericResult.IsFloat(value);
                return 16L;
            }
            return 0;
        }

        protected override ValueTask<object?> FinalizeCore(AggregateEngine engine)
        {
            if (_values.Count == 0 || _percentile == null) return new ValueTask<object?>((object?)null);
            _values.Sort();
            if (_descending) _values.Reverse();
            if (!continuous)
            {
                for (var index = 0; index < _values.Count; index++)
                    if ((double)(index + 1) / _values.Count >= _percentile.Value)
                        return new ValueTask<object?>(NumericResult.Of(_values[index], _isFloat));
                return new ValueTask<object?>(NumericResult.Of(_values[^1], _isFloat));
            }
            if (_values.Count == 1) return new ValueTask<object?>(NumericResult.Average(_values[0], 1, _isFloat));
            var rowNumber = _percentile.Value * (_values.Count - 1);
            var lower = (int)Math.Floor(rowNumber);
            var upper = (int)Math.Ceiling(rowNumber);
            if (lower == upper) return new ValueTask<object?>(NumericResult.Average(_values[lower], 1, _isFloat));
            var fraction = (decimal)(rowNumber - lower);
            return new ValueTask<object?>(NumericResult.Average(_values[lower] + fraction * (_values[upper] - _values[lower]), 1, _isFloat));
        }
    }

    /// <summary>
    /// Incremental single-pass VAR/VAR_SAMP/VARP/VAR_POP/STDEV/STDDEV(_SAMP/_POP)/STDEVP state via
    /// Welford's online algorithm — O(1) memory per group instead of buffering every row through
    /// <see cref="GenericState"/>. Accumulates in double for numerical stability and returns decimal.
    /// </summary>
    private sealed class VarianceState : AggregateState
    {
        private readonly bool _population;
        private readonly bool _sqrt;
        private long _n;
        private double _mean;
        private double _m2;

        public VarianceState(string name)
        {
            var u = name.ToUpperInvariant();
            _sqrt = u.StartsWith("STDEV", StringComparison.Ordinal) || u.StartsWith("STDDEV", StringComparison.Ordinal);
            _population = u is "VARP" or "VAR_POP" or "STDEVP" or "STDDEV_POP";
        }

        protected override async ValueTask<long> UpdateCore(Row row, FunctionCallExpression f, IExecutionContext context)
        {
            if (!await PassesFilter(row, f, context)) return 0;
            var val = await Operand(context, f.Arguments[0], row);
            if (val is null or DBNull) return 0;
            double x = (double)SafeToDecimal(val, context);
            _n++;
            double delta = x - _mean;
            _mean += delta / _n;
            _m2 += delta * (x - _mean);
            return 0;
        }

        protected override ValueTask<object?> FinalizeCore(AggregateEngine engine)
        {
            if (_n == 0 || (!_population && _n == 1)) return new ValueTask<object?>((object?)null);
            double variance = _population ? _m2 / _n : _m2 / (_n - 1);
            if (variance < 0) variance = 0; // clamp tiny negative drift from floating-point rounding
            double result = _sqrt ? Math.Sqrt(variance) : variance;
            return new ValueTask<object?>(NumericResult.Float(result));
        }
    }

    /// <summary>
    /// Incremental single-pass COVAR_SAMP/COVAR_POP/CORR state via the online co-moment algorithm.
    /// Pairs are counted only when both arguments are non-null (matching the buffered semantics).
    /// O(1) memory per group; correlation uses population co-moments (the per-n factors cancel).
    /// </summary>
    private sealed class CovarianceState : AggregateState
    {
        private readonly bool _population;
        private readonly bool _correlation;
        private long _n;
        private double _meanX;
        private double _meanY;
        private double _c;
        private double _m2x;
        private double _m2y;

        public CovarianceState(string name)
        {
            var u = name.ToUpperInvariant();
            _correlation = u == "CORR";
            _population = _correlation || u == "COVAR_POP";
        }

        protected override async ValueTask<long> UpdateCore(Row row, FunctionCallExpression f, IExecutionContext context)
        {
            if (!await PassesFilter(row, f, context)) return 0;
            var xv = await Operand(context, f.Arguments[0], row);
            var yv = await Operand(context, f.Arguments[1], row);
            if (xv is null or DBNull || yv is null or DBNull) return 0;
            double x = (double)SafeToDecimal(xv, context);
            double y = (double)SafeToDecimal(yv, context);
            _n++;
            double dx = x - _meanX;
            double dy = y - _meanY;
            _meanX += dx / _n;
            _meanY += dy / _n;
            _c += dx * (y - _meanY);
            _m2x += dx * (x - _meanX);
            _m2y += dy * (y - _meanY);
            return 0;
        }

        protected override ValueTask<object?> FinalizeCore(AggregateEngine engine)
        {
            if (_correlation)
            {
                if (_n == 0) return new ValueTask<object?>((object?)null);
                double denom = Math.Sqrt(_m2x * _m2y);
                if (denom == 0 || double.IsNaN(denom)) return new ValueTask<object?>((object?)null);
                return new ValueTask<object?>(NumericResult.Float(_c / denom));
            }
            if (_n == 0 || (!_population && _n == 1)) return new ValueTask<object?>((object?)null);
            double cov = _population ? _c / _n : _c / (_n - 1);
            return new ValueTask<object?>(NumericResult.Float(cov));
        }
    }
}
