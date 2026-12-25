using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Spill;
using ETL_SQL.Data;
using ETL_SQL.Engine.Planning;

namespace ETL_SQL.Engine.Engines;
/// <summary>
/// Coordinates and executes join operations (Hash, Merge, Nested Loop, Semi/Anti, and Apply).
/// </summary>
public class JoinEngine
{
    private readonly IExecutionContext _context;
    private readonly ILogger _logger;

    public JoinEngine(IExecutionContext context, ILogger logger)
    {
        _context = context;
        _logger = logger;
    }

    private static HashSet<string> BuildBareColumnSet(Row sample)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        sample.ForEachColumn((k, _) => set.Add(k.Contains('.') ? k[(k.IndexOf('.') + 1)..] : k));
        return set;
    }

    private static void FlattenAnds(Expression expr, List<Expression> list)
    {
        if (expr is BinaryExpression bin && bin.Operator == TokenType.AND)
        {
            FlattenAnds(bin.Left, list);
            FlattenAnds(bin.Right, list);
        }
        else
        {
            list.Add(expr);
        }
    }

    /// <summary>Orders ASOF candidate keys: same-typed IComparable values directly, else numeric, else ordinal string.</summary>
    private static int CompareAsof(object? a, object? b)
    {
        if (a == null && b == null) return 0;
        if (a == null) return -1;
        if (b == null) return 1;
        if (a is string left && b is string right) return ValueComparison.CompareText(left, right, caseSensitive: true);
        if (a.GetType() == b.GetType() && a is IComparable cmp) return cmp.CompareTo(b);
        if (NumberText.TryToDecimal(a, out var da) && NumberText.TryToDecimal(b, out var db)) return da.CompareTo(db);
        return string.Compare(a.ToString(), b.ToString(), StringComparison.Ordinal);
    }

    public async IAsyncEnumerable<Row> ApplyJoinsStreaming(
        IAsyncEnumerable<Row> leftStream,
        List<JoinClause> joins,
        SelectStatement stmt,
        HashSet<string>? requiredColumns = null)
    {
        var currentStream = leftStream;
        var leftTables = new List<TableReference> { stmt.FromTable };
        foreach (var join in joins)
        {
            if (join.HasSharedColumns) throw new InvalidOperationException("USING and NATURAL must be turned into ON before the join runs.");
            currentStream = StreamSingleJoin(currentStream, join, stmt, leftTables.ToList(), requiredColumns);
            leftTables.Add(join.Table);
        }
        await foreach (var row in currentStream)
        {
            yield return row;
        }
    }

    private async IAsyncEnumerable<Row> StreamSingleJoin(
        IAsyncEnumerable<Row> leftStream,
        JoinClause join,
        SelectStatement stmt,
        List<TableReference> leftTables,
        HashSet<string>? requiredColumns = null)
    {
        var leftAlias = stmt.FromTable.Alias ?? stmt.FromTable.TableName;
        var rightAlias = join.Table.Alias ?? join.Table.TableName;
        var shape = await ShapeForAsync(join, leftTables);

        if (join.IsApply)
        {
            // CROSS/OUTER APPLY (and their LATERAL spellings). The right side is correlated and
            // evaluated per left row. An explicit ON predicate (e.g. `LEFT JOIN LATERAL ... ON cond`)
            // is applied as a post-filter; the common `ON true` case short-circuits with no overhead.
            bool conditionIsTrue = join.Condition is LiteralExpression lit && true.Equals(lit.Value);
            await foreach (var left in leftStream)
            {
                var qualifiedLeft = QualifyForApply(left, leftAlias);

                shape.SeeLeft(qualifiedLeft);
                _context.OuterRowStack.Push(qualifiedLeft);
                try
                {
                    var rightBatches = _context.ResolveAndApplyOperators(join.Table);
                    bool hasMatch = false;
                    await foreach (var rb in rightBatches)
                    {
                        foreach (var rr in rb.Rows)
                        {
                            var qualifiedRight = QualifyForApply(rr, rightAlias);
                            shape.SeeRight(qualifiedRight);
                            var combined = CombineRows(qualifiedLeft, qualifiedRight);
                            if (!conditionIsTrue && !await _context.EvaluateCondition(join.Condition, combined))
                                continue;
                            hasMatch = true;
                            yield return combined;
                        }
                    }
                    if (!hasMatch && join.JoinType.Equals("OUTER APPLY", StringComparison.OrdinalIgnoreCase))
                    {
                        yield return shape.Unmatched(qualifiedLeft);
                    }
                }
                finally { _context.OuterRowStack.Pop(); }
            }
            yield break;
        }

        var streamingLeftKeys = new List<string>();
        var streamingRightKeys = new List<string>();
        var rightSource = await _context.ResolveReadSourceAsync(join.Table);
        var estimatedRightRows = (rightSource as IEstimatedCardinalityDataSource)?.EstimatedRowCount;
        var knownLargeRight = estimatedRightRows > _context.JoinSpillThreshold;
        var isInnerEquiJoin = join.JoinType.Equals("INNER", StringComparison.OrdinalIgnoreCase)
            || join.JoinType.Equals("INNER JOIN", StringComparison.OrdinalIgnoreCase)
            || join.JoinType.Equals("JOIN", StringComparison.OrdinalIgnoreCase);
        if (knownLargeRight && isInnerEquiJoin && !join.IsFuzzy && !join.IsAsof
            && TryExtractEqualityKeys(
                join.Condition, leftAlias, rightAlias, streamingLeftKeys, streamingRightKeys))
        {
            _logger.WriteLine(
                $"HYPER-SCALE: Right-side estimate ({estimatedRightRows} rows) exceeds threshold. " +
                "Streaming both sides directly into ExternalJoinEngine.", ConsoleColor.Yellow);
            var externalJoin = new ExternalJoinEngine(_context, _logger) { Shape = shape };
            await foreach (var row in externalJoin.ApplyHashJoinExternal(
                leftStream,
                GetJoinRowsAsyncEnumerable(join, shape, requiredColumns),
                join,
                streamingLeftKeys,
                streamingRightKeys,
                knownBuildRowCount: estimatedRightRows!.Value))
                yield return row;
            yield break;
        }

        var joinRows = await GetJoinRows(join, shape, requiredColumns); // Buffer right side (usually smaller)
        if (joinRows.Count > 0) shape.SeeRight(joinRows[0]);
        else await DeclareEmptyRightAsync(join, shape, rightSource);

        // Pre-filter the right-side join table using predicates in WHERE that reference ONLY this table (INNER/CROSS only).
        bool isInnerOrCross = !IsLeftOuter(join.JoinType) && !IsRightOuter(join.JoinType) && !IsSemiJoin(join.JoinType) && !IsAntiJoin(join.JoinType);
        if (joinRows.Count > 0 && stmt.WhereClause != null && isInnerOrCross)
        {
            var wherePredicates = new List<Expression>();
            FlattenAnds(stmt.WhereClause, wherePredicates);
            var applicable = new List<Expression>();
            foreach (var p in wherePredicates)
            {
                // A subquery can use another table of this query, which is not joined yet.
                if (ETL_SQL.Engine.Planning.PredicatePushdownOptimizer.ContainsSubquery(p)) continue;
                var tables = p.GetSourceTables().ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (tables.Count == 1 && tables.Contains(rightAlias))
                {
                    applicable.Add(p);
                }
            }
            if (applicable.Count > 0)
            {
                Expression filter = applicable.Count == 1
                    ? applicable[0]
                    : applicable.Skip(1).Aggregate(applicable[0],
                        (acc, p) => (Expression)new BinaryExpression(acc, TokenType.AND, p));

                var filtered = new List<Row>(joinRows.Count);
                foreach (var r in joinRows)
                {
                    if (await _context.EvaluateCondition(filter, r))
                        filtered.Add(r);
                }

                _logger.Debug("[JOIN-STREAM] Pre-join table filter: {Predicates} predicate(s) reduced {Before} → {After} rows for table {Table}",
                    applicable.Count, joinRows.Count, filtered.Count, rightAlias);
                joinRows = filtered;
            }
        }

        // FUZZY JOIN in streaming context — buffer left, run buffered fuzzy join, re-stream
        if (join.IsFuzzy)
        {
            var leftBuffered = new List<Row>();
            await foreach (var l in leftStream) leftBuffered.Add(l);
            var fuzzyEngine = new FuzzyJoinEngine(_context, _logger);
            var results = await fuzzyEngine.PerformFuzzyJoin(leftBuffered, joinRows, join, shape);
            foreach (var r in results) yield return r;
            yield break;
        }

        // ASOF JOIN — nearest-match join. For each left row, among right rows satisfying the equality
        // keys, pick the single closest one satisfying the one inequality predicate. The right side is
        // buffered (joinRows); matching is O(left x right) for this first implementation.
        if (join.IsAsof)
        {
            // Buffer the left stream and alias-qualify bare columns (mirrors the buffered join path)
            // so the ON predicate's left-side references resolve in the combined row.
            var leftBuffered = new List<Row>();
            var pending = new List<(string, object?)>();
            await foreach (var l in leftStream)
            {
                pending.Clear();
                l.ForEachColumn((k, v) => { if (!k.Contains('.')) pending.Add(($"{leftAlias}.{k}", v)); });
                foreach (var (k, v) in pending) l[k] = v;
                leftBuffered.Add(l);
            }
            foreach (var r in await PerformAsofJoin(leftBuffered, joinRows, join, rightAlias, shape))
                yield return r;
            yield break;
        }

        await using var leftEnumerator = leftStream.GetAsyncEnumerator();
        if (!await leftEnumerator.MoveNextAsync())
        {
            if (IsRightOuter(join.JoinType))
            {
                // The left side had no rows and nothing has named its columns yet: ask.
                if (!shape.LeftKnown && joinRows.Count > 0)
                    shape.DeclareLeft(await OuterJoinShape.DeclaredColumnsAsync(leftTables, _context, askSources: true));
                foreach (var right in joinRows)
                    yield return shape.Unmatched(right);
            }
            yield break;
        }

        var firstLeft = leftEnumerator.Current;
        shape.SeeLeft(firstLeft);
        var leftRows = PrependRows(firstLeft, ContinueStream(leftEnumerator));
        var leftColSet = BuildBareColumnSet(firstLeft);
        var rightColSet = joinRows.Count > 0 ? BuildBareColumnSet(joinRows[0]) : null;

        var hashKeysLeft = new List<string>();
        var hashKeysRight = new List<string>();
        bool hasEquality = TryExtractEqualityKeys(join.Condition, leftAlias, rightAlias, hashKeysLeft, hashKeysRight, leftColSet, rightColSet);

        // If right side is large, delegate both sides to ExternalJoinEngine (hash-partition spill).
        // leftStream is still unconsumed here, so it can be passed directly.
        if (hasEquality && joinRows.Count > _context.JoinSpillThreshold)
        {
            _logger.WriteLine($"HYPER-SCALE: Right side ({joinRows.Count} rows) exceeds threshold. Using ExternalJoinEngine.", ConsoleColor.Yellow);
            var externalJoin = new ExternalJoinEngine(_context, _logger) { Shape = shape };
            await foreach (var r in externalJoin.ApplyHashJoinExternal(
                leftRows, joinRows.ToAsyncEnumerable(), join, hashKeysLeft, hashKeysRight,
                knownBuildRowCount: joinRows.Count,
                knownBuildBytes: RowWidthEstimator.EstimateTotalBytes(joinRows)))
                yield return r;
            yield break;
        }

        JoinHint algorithm = GetBestAlgorithm(join, -1, joinRows.Count, hasEquality); // -1 means unknown (stream)

        _logger.Debug("Join Strategy (Streaming): {Algorithm} Join between {LeftAlias} and {RightAlias}", algorithm, leftAlias, rightAlias);

        if (algorithm == JoinHint.Hash)
        {
            await foreach (var r in PerformHashJoinStream(leftRows, joinRows, join, hashKeysLeft, hashKeysRight, shape)) yield return r;
        }
        else if (algorithm == JoinHint.Merge)
        {
            // Merge requires both sides sorted. For simplicity in streaming, we buffer and sort.
            // In a production engine, we'd check if sides are already sorted by an index/ORDER BY.
            var leftBuffered = new List<Row>();
            await foreach (var l in leftRows) leftBuffered.Add(l);
            var results = await PerformMergeJoin(leftBuffered, joinRows, join, hashKeysLeft, hashKeysRight, shape);
            foreach (var r in results) yield return r;
        }
        else
        {
            await foreach (var r in PerformNestedLoopJoinStream(leftRows, joinRows, join, shape)) yield return r;
        }
    }

    private static async IAsyncEnumerable<Row> PrependRows(Row first, IAsyncEnumerable<Row> remaining)
    {
        yield return first;
        await foreach (var row in remaining)
            yield return row;
    }

    private static async IAsyncEnumerable<Row> ContinueStream(IAsyncEnumerator<Row> enumerator)
    {
        while (await enumerator.MoveNextAsync())
            yield return enumerator.Current;
    }

    private JoinHint GetBestAlgorithm(JoinClause join, int leftCount, int rightCount, bool hasEquality)
    {
        if (join.Hint != JoinHint.None)
        {
            if (join.Hint != JoinHint.Loop && !hasEquality)
            {
                _logger.WriteLine($"WARNING: {join.Hint} JOIN requested but no equality condition found. Falling back to LOOP JOIN.", ConsoleColor.Yellow);
                return JoinHint.Loop;
            }
            return join.Hint;
        }

        if (!hasEquality) return JoinHint.Loop;
        if (rightCount < 20 || (leftCount != -1 && leftCount < 20)) return JoinHint.Loop;
        if (rightCount > _context.JoinSpillThreshold && leftCount > _context.JoinSpillThreshold) return JoinHint.Merge;
        return JoinHint.Hash;

    }

    public Task<List<Row>> GetJoinRows(JoinClause join) => GetJoinRows(join, null, null);

    private async Task<List<Row>> GetJoinRows(JoinClause join, OuterJoinShape? shape, HashSet<string>? requiredColumns = null)
    {
        var rows = new List<Row>();
        await foreach (var r in GetJoinRowsAsyncEnumerable(join, shape, requiredColumns)) rows.Add(r);
        return rows;
    }

    public IAsyncEnumerable<Row> GetJoinRowsAsyncEnumerable(JoinClause join) => GetJoinRowsAsyncEnumerable(join, null, null);

    private async IAsyncEnumerable<Row> GetJoinRowsAsyncEnumerable(
        JoinClause join,
        OuterJoinShape? shape,
        HashSet<string>? requiredColumns = null)
    {
        var joinBatches = _context.ResolveAndApplyOperators(join.Table);
        string joinName = join.Table.Alias ?? join.Table.TableName;
        TableSchema? sourceSchema = null;
        TableSchema? joinSchema = null;
        int[] keptIndices = Array.Empty<int>();

        await foreach (var jb in joinBatches)
        {
            // A source with no rows can still hand back a batch that names its columns.
            if (shape != null && jb.Rows.Count == 0 && jb.Schema.ColumnCount > 0)
                shape.DeclareRight(OuterJoinShape.Qualified(jb.Schema.ColumnNames, join.Table));

            foreach (var jr in jb.Rows)
            {
                if (jr.Schema != null && !jr.HasDynamicColumns)
                {
                    // Build schema once per join: bare names are canonical, qualified names are
                    // aliases pointing to the same slot. Prune columns not referenced by the query
                    // so ExternalJoinEngine never spills or packs unused right-side columns.
                    if (!ReferenceEquals(jr.Schema, sourceSchema) || joinSchema == null)
                    {
                        var kept = new List<int>(jr.Schema.ColumnCount);
                        var names = new List<string>(jr.Schema.ColumnCount);
                        for (int i = 0; i < jr.Schema.ColumnCount; i++)
                        {
                            var name = jr.Schema.GetName(i);
                            if (requiredColumns != null && !QualifiedRowLayout.IsColumnOrAliasRequired(jr.Schema, i, name, requiredColumns))
                                continue;
                            kept.Add(i);
                            names.Add(name);
                        }
                        if (kept.Count == 0 && jr.Schema.ColumnCount > 0)
                        {
                            kept.Add(0);
                            names.Add(jr.Schema.GetName(0));
                        }

                        var built = new TableSchema(names);
                        jr.Schema.CopyAliasesTo(built);
                        for (int outIdx = 0; outIdx < names.Count; outIdx++)
                        {
                            if (!names[outIdx].Contains('.'))
                                built.AddAlias($"{joinName}.{names[outIdx]}", outIdx);
                        }
                        sourceSchema = jr.Schema;
                        joinSchema = built;
                        keptIndices = kept.ToArray();
                    }

                    var vals = new object?[keptIndices.Length];
                    for (int i = 0; i < keptIndices.Length; i++)
                        vals[i] = jr[keptIndices[i]];
                    yield return new Row(joinSchema, vals);
                }
                else
                {
                    // Fallback for schema-less rows: use original clone-and-qualify approach.
                    var r = jr.Clone();
                    jr.ForEachColumn((k, v) => r[$"{joinName}.{k}"] = v);
                    yield return r;
                }
            }
        }
    }

    /// <summary>
    /// ASOF join: for each left row, among right rows satisfying the equality predicates, returns the
    /// single closest one satisfying the inequality. <c>&gt;=</c>/<c>&gt;</c> pick the largest qualifying
    /// right value; <c>&lt;=</c>/<c>&lt;</c> pick the smallest. ASOF LEFT keeps unmatched left rows.
    /// Both inputs are expected alias-qualified. O(left x right) for this first implementation.
    /// </summary>
    private async Task<List<Row>> PerformAsofJoin(List<Row> leftRows, List<Row> rightRows, JoinClause join, string rightAlias, OuterJoinShape shape)
    {
        var conjuncts = new List<Expression>();
        FlattenAnds(join.Condition, conjuncts);
        BinaryExpression? inequality = null;
        var equalityParts = new List<Expression>();
        foreach (var c in conjuncts)
        {
            if (inequality == null && c is BinaryExpression be
                && be.Operator is TokenType.LESS_THAN or TokenType.LESS_EQUALS or TokenType.GREATER_THAN or TokenType.GREATER_EQUALS)
                inequality = be;
            else
                equalityParts.Add(c);
        }
        if (inequality == null)
            throw new ETL_SQL.Core.Common.Exceptions.ExecutionException("ASOF JOIN requires exactly one inequality predicate (<, <=, >, >=) in its ON clause.");

        // The operand referencing the right table is the value that varies across candidate rows.
        bool varOnLeft = inequality.Left.GetSourceTables().Any(t => string.Equals(t, rightAlias, StringComparison.OrdinalIgnoreCase));
        var varExpr = varOnLeft ? inequality.Left : inequality.Right;
        bool opIsLess = inequality.Operator is TokenType.LESS_THAN or TokenType.LESS_EQUALS;
        bool pickMax = varOnLeft == opIsLess;

        Expression? equalityPredicate = equalityParts.Count == 0 ? null
            : equalityParts.Skip(1).Aggregate(equalityParts[0], (acc, p) => (Expression)new BinaryExpression(acc, TokenType.AND, p));
        bool asofLeft = join.JoinType.Equals("ASOF LEFT", StringComparison.OrdinalIgnoreCase);
        if (leftRows.Count > 0) shape.SeeLeft(leftRows[0]);

        // A combined schema preserves the right side's qualified aliases (e.g. q.ts) so the ON
        // predicate resolves them — a bare CombineRows would only carry canonical column names.
        TableSchema? schema = leftRows.Count > 0 && rightRows.Count > 0
            ? BuildCombinedSchema(leftRows[0], rightRows[0]) : null;

        var results = new List<Row>();
        foreach (var left in leftRows)
        {
            Row? best = null;
            object? bestKey = null;
            foreach (var right in rightRows)
            {
                var combined = CombineRows(left, right, schema);
                if (equalityPredicate != null && !await _context.EvaluateCondition(equalityPredicate, combined)) continue;
                if (!await _context.EvaluateCondition(inequality, combined)) continue;
                var key = await _context.EvaluateValue(varExpr, combined);
                if (best == null || (pickMax ? CompareAsof(key, bestKey) > 0 : CompareAsof(key, bestKey) < 0))
                {
                    best = combined;
                    bestKey = key;
                }
            }
            if (best != null) results.Add(best);
            else if (asofLeft) results.Add(Unmatched(left, schema, shape));
        }
        return results;
    }

    private async IAsyncEnumerable<Row> PerformNestedLoopJoinStream(IAsyncEnumerable<Row> leftStream, List<Row> rightRows, JoinClause join, OuterJoinShape shape, TableSchema? combinedSchema = null)
    {
        var matchedRight = new HashSet<Row>();

        await foreach (var left in leftStream)
        {
            if (combinedSchema == null && rightRows.Count > 0)
                combinedSchema = BuildCombinedSchema(left, rightRows[0]);

            bool foundMatch = false;
            foreach (var right in rightRows)
            {
                var combined = CombineRows(left, right, combinedSchema);
                if (await _context.EvaluateCondition(join.Condition, combined))
                {
                    foundMatch = true;
                    if (IsSemiJoin(join.JoinType) || IsAntiJoin(join.JoinType)) break;

                    yield return combined;
                    matchedRight.Add(right);
                }
            }

            if (IsSemiJoin(join.JoinType) && foundMatch) yield return left.Clone();
            else if (IsAntiJoin(join.JoinType) && !foundMatch) yield return left.Clone();
            else if (!foundMatch && IsLeftOuter(join.JoinType)) yield return Unmatched(left, combinedSchema, shape);
        }

        if (IsRightOuter(join.JoinType))
        {
            foreach (var right in rightRows)
            {
                if (!matchedRight.Contains(right))
                    yield return combinedSchema != null
                        ? CombineRows(new Row(combinedSchema), right, combinedSchema)
                        : shape.Unmatched(right);
            }
        }
    }

    private async IAsyncEnumerable<Row> PerformHashJoinStream(IAsyncEnumerable<Row> leftStream, List<Row> rightRows, JoinClause join, List<string> leftKeys, List<string> rightKeys, OuterJoinShape shape, TableSchema? combinedSchema = null)
    {
        // Build hash table on the buffered right side
        var hashTable = new Dictionary<CompoundKey, List<Row>>();
        foreach (var r in rightRows)
        {
            var key = GetHashKey(r, rightKeys);
            if (!hashTable.TryGetValue(key, out var list)) { list = new List<Row>(); hashTable[key] = list; }
            list.Add(r);
        }
        bool buildSideUnique = hashTable.Values.All(bucket => bucket.Count <= 1);
        string buildTable = join.Table.GetSourceTables().FirstOrDefault() ?? join.Table.ToSql();

        var matchedRight = new HashSet<Row>();

        await foreach (var left in leftStream)
        {
            // For the streaming entry-point (called from StreamSingleJoin without a pre-built schema),
            // derive the schema on the first left row so subsequent rows share array-based combined rows.
            if (combinedSchema == null && rightRows.Count > 0)
                combinedSchema = BuildCombinedSchema(left, rightRows[0]);

            var key = GetHashKey(left, leftKeys);
            bool foundMatch = false;
            if (hashTable.TryGetValue(key, out var matches))
            {
                foreach (var right in matches)
                {
                    var combined = CombineRows(left, right, combinedSchema);
                    if (await _context.EvaluateCondition(join.Condition, combined))
                    {
                        foundMatch = true;
                        AnnotateJoinReplayObservation(combined, buildTable, buildSideUnique);
                        if (IsSemiJoin(join.JoinType) || IsAntiJoin(join.JoinType)) break;

                        yield return combined;
                        matchedRight.Add(right);
                    }
                }
            }

            if (IsSemiJoin(join.JoinType) && foundMatch) yield return left.Clone();
            else if (IsAntiJoin(join.JoinType) && !foundMatch) yield return left.Clone();
            else if (!foundMatch && IsLeftOuter(join.JoinType))
            {
                var unmatched = Unmatched(left, combinedSchema, shape);
                AnnotateJoinReplayObservation(unmatched, buildTable, buildSideUnique);
                yield return unmatched;
            }
        }

        if (IsRightOuter(join.JoinType))
        {
            foreach (var right in rightRows)
            {
                if (!matchedRight.Contains(right))
                    yield return combinedSchema != null
                        ? CombineRows(new Row(combinedSchema), right, combinedSchema)
                        : shape.Unmatched(right);
            }
        }
    }

    private async Task<List<Row>> PerformMergeJoin(List<Row> leftRows, List<Row> rightRows, JoinClause join, List<string> leftKeys, List<string> rightKeys, OuterJoinShape shape)
    {
        _logger.Debug("  Performing Merge Join (Sorting {LeftCount} and {RightCount} rows)", leftRows.Count, rightRows.Count);
        var sortedLeft = leftRows.OrderBy(r => GetHashKey(r, leftKeys)).ToList();
        var sortedRight = rightRows.OrderBy(r => GetHashKey(r, rightKeys)).ToList();

        TableSchema? combinedSchema = sortedLeft.Count > 0 && sortedRight.Count > 0
            ? BuildCombinedSchema(sortedLeft[0], sortedRight[0]) : null;

        // COMPAT_BREAK: 0.23.0 — merge SEMI/ANTI joins emit only matched/unmatched left rows.
        bool isSemi = IsSemiJoin(join.JoinType);
        bool isAnti = IsAntiJoin(join.JoinType);
        bool leftOnly = isSemi || isAnti;

        var nextRows = new List<Row>();
        var matchedLeft = new HashSet<Row>(ReferenceEqualityComparer.Instance);
        var matchedRight = new HashSet<Row>(ReferenceEqualityComparer.Instance);

        int i = 0, j = 0;
        while (i < sortedLeft.Count && j < sortedRight.Count)
        {
            var lKey = GetHashKey(sortedLeft[i], leftKeys);
            var rKey = GetHashKey(sortedRight[j], rightKeys);

            int cmp = lKey.CompareTo(rKey);
            if (cmp < 0) i++;
            else if (cmp > 0) j++;
            else
            {
                int jStart = j;
                while (i < sortedLeft.Count && GetHashKey(sortedLeft[i], leftKeys).Equals(lKey))
                {
                    j = jStart;
                    while (j < sortedRight.Count && GetHashKey(sortedRight[j], rightKeys).Equals(rKey))
                    {
                        var combined = CombineRows(sortedLeft[i], sortedRight[j], combinedSchema);
                        if (await _context.EvaluateCondition(join.Condition, combined))
                        {
                            matchedLeft.Add(sortedLeft[i]);
                            matchedRight.Add(sortedRight[j]);
                            if (!leftOnly)
                                nextRows.Add(combined);
                        }
                        j++;
                    }
                    i++;
                }
            }
        }

        if (isSemi)
        {
            foreach (var left in leftRows)
                if (matchedLeft.Contains(left)) nextRows.Add(left.Clone());
        }
        else if (isAnti)
        {
            foreach (var left in leftRows)
                if (!matchedLeft.Contains(left)) nextRows.Add(left.Clone());
        }
        else
        {
            if (IsLeftOuter(join.JoinType))
            {
                foreach (var left in leftRows) if (!matchedLeft.Contains(left)) nextRows.Add(Unmatched(left, combinedSchema, shape));
            }
            if (IsRightOuter(join.JoinType))
            {
                foreach (var right in rightRows)
                    if (!matchedRight.Contains(right))
                        nextRows.Add(combinedSchema != null
                            ? CombineRows(new Row(combinedSchema), right, combinedSchema)
                            : shape.Unmatched(right));
            }
        }

        return nextRows;
    }

    /// <summary>
    /// Builds a combined schema from the column names of two sample rows.
    /// Used once per join step so all combined rows share the same schema (array-based storage).
    /// When the right side has a bare column name that conflicts with the left, the right's
    /// qualified alias (e.g. c.cat_id) is added as a new canonical slot so that both sides'
    /// values are independently addressable and join conditions like uc.cat_id = c.cat_id
    /// evaluate correctly even when both tables share a bare column name.
    /// </summary>
    private static TableSchema? BuildCombinedSchema(Row leftSample, Row rightSample)
    {
        var cols = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        leftSample.ForEachColumn((k, _) => { if (seen.Add(k)) cols.Add(k); });
        rightSample.ForEachColumn((k, _) =>
        {
            if (seen.Add(k))
            {
                cols.Add(k);
            }
            else if (rightSample.Schema != null)
            {
                // Bare name conflicts with the left. Add the right's qualified aliases as
                // separate canonical slots so both sides' values remain independently addressable.
                foreach (var alias in rightSample.Schema.EnumerateAliasesOf(k))
                    if (seen.Add(alias)) cols.Add(alias);
            }
        });
        if (cols.Count == 0) return null;

        var schema = new TableSchema(cols);
        // Propagate qualified-name aliases from both sides so lookups like t6.d6
        // resolve correctly in the combined row even when the canonical name is the bare d6.
        leftSample.Schema?.CopyAliasesTo(schema);
        // Right's CopyAliasesTo: for any alias whose canonical was already in the left and
        // whose qualified name is now a separate canonical slot, TryAdd is a no-op (correct).
        rightSample.Schema?.CopyAliasesTo(schema);
        return schema;
    }

    /// <summary>
    /// Merges two rows into one. When <paramref name="schema"/> is provided (built once per join step
    /// via <see cref="BuildCombinedSchema"/>), the result uses array-based storage instead of a
    /// dynamic dictionary, reducing GC pressure by ~5× per combined row.
    /// When a right bare column name conflicts with the left and the combined schema has a separate
    /// canonical slot for the right's qualified alias, the value is written to that slot so the
    /// left's value is not overwritten.
    /// </summary>
    /// <summary>
    /// One side of an APPLY / LATERAL step with every name it answers to held as a real column:
    /// its canonical columns, its schema aliases (<c>d.name</c> from an earlier qualification)
    /// and each bare column qualified by <paramref name="alias"/>. The step combines rows by name
    /// without a combined schema, and a by-name copy carries canonical names only, so a qualified
    /// name kept as a schema alias (SP07) was dropped and the other side's bare column of the same
    /// name took its place (<c>d.name</c> was unknown after <c>CROSS JOIN LATERAL (...) e</c>).
    /// </summary>
    internal static Row QualifyForApply(Row row, string? alias)
    {
        var qualified = new Row
        {
            MayLackColumns = row.MayLackColumns,
            DataQualityReplayProvenance = row.DataQualityReplayProvenance,
        };
        row.ForEachColumn((k, v) => qualified[k] = v);
        var schema = row.Schema;
        if (schema != null)
        {
            for (var i = 0; i < schema.ColumnCount; i++)
            {
                foreach (var name in schema.EnumerateAliasesOf(schema.GetName(i)))
                    if (!qualified.HasColumn(name)) qualified[name] = row[i];
            }
        }
        if (!string.IsNullOrEmpty(alias))
            row.ForEachColumn((k, v) => { if (!k.Contains('.')) qualified[$"{alias}.{k}"] = v; });
        return qualified;
    }

    private static Row CombineRows(Row left, Row right, TableSchema? schema = null)
    {
        var combined = schema != null ? new Row(schema) : new Row();
        combined.MayLackColumns = left.MayLackColumns || right.MayLackColumns;
        combined.DataQualityReplayProvenance = left.DataQualityReplayProvenance;
        left.ForEachColumn((k, v) => combined[k] = v);

        if (schema != null && right.Schema != null)
        {
            right.ForEachColumn((k, v) =>
            {
                // If the bare name maps to a slot already owned by the left, route the right's value
                // to its qualified alias slot (which BuildCombinedSchema created separately).
                if (left.HasColumn(k))
                {
                    int leftSlot = schema.GetIndex(k);
                    string? rightSlot = right.Schema.EnumerateAliasesOf(k)
                        .FirstOrDefault(a => schema.GetIndex(a) != leftSlot && schema.GetIndex(a) >= 0);
                    if (rightSlot != null)
                    { combined[rightSlot] = v; return; }
                }
                combined[k] = v;
            });
        }
        else
        {
            right.ForEachColumn((k, v) => combined[k] = v);
        }

        return combined;
    }

    /// <summary>
    /// The row an outer join returns for a left row with no match: the left values, and NULL in
    /// every column of the other side. With a combined schema the row has the same layout as a
    /// matched row; without one (a side had no rows) <paramref name="shape"/> names the columns.
    /// </summary>
    private static Row Unmatched(Row left, TableSchema? schema, OuterJoinShape shape)
    {
        if (schema == null) return shape.Unmatched(left);

        var combined = new Row(schema)
        {
            MayLackColumns = left.MayLackColumns,
            DataQualityReplayProvenance = left.DataQualityReplayProvenance,
        };
        left.ForEachColumn((k, v) => combined[k] = v);
        return combined;
    }

    /// <summary>
    /// The shape of one join step. Only an outer join returns rows with no match, so only an
    /// outer join pays for looking up what each side declares.
    /// </summary>
    private async Task<OuterJoinShape> ShapeForAsync(JoinClause join, IReadOnlyList<TableReference> leftTables)
    {
        var shape = new OuterJoinShape();
        if (join.IsApply ? join.JoinType.Contains("OUTER", StringComparison.OrdinalIgnoreCase) : IsLeftOuter(join.JoinType))
            shape.DeclareRight(await OuterJoinShape.DeclaredColumnsAsync(new[] { join.Table }, _context));
        if (!join.IsApply && IsRightOuter(join.JoinType))
            shape.DeclareLeft(await OuterJoinShape.DeclaredColumnsAsync(leftTables, _context));
        return shape;
    }

    /// <summary>
    /// The right side of an outer join had no rows and nothing has named its columns yet. A table
    /// function has already run, and <paramref name="rightSource"/> holds what it returned, so
    /// that is asked. Anything else is worked out from the table reference: a file reads its
    /// header, a database its catalog, and a subquery or a PIVOT is read from its own text.
    /// </summary>
    private async Task DeclareEmptyRightAsync(JoinClause join, OuterJoinShape shape, IDataSource rightSource)
    {
        var table = join.Table;
        // An empty derived batch can carry just the first input's schema. Expand
        // the projection across all inputs before null-extending a joined star.
        if (!IsLeftOuter(join.JoinType) || (shape.RightKnown && table.Subquery is null)) return;

        if (table.FunctionCall != null && table.TableOperators.Count == 0)
        {
            // What the function returned when it was read. Only a result held in memory is asked
            // again: a database connection's source would run the function a second time.
            var columns = _context.ReturnedColumns(table)?.ToList()
                ?? (rightSource is InMemoryDataSource
                    ? (await rightSource.GetColumnsAsync(_context.CancellationToken)).ToList()
                    : null);
            if (columns is { Count: > 0 })
                shape.DeclareRight(OuterJoinShape.Qualified(columns, table));
            return;
        }

        shape.DeclareRight(await OuterJoinShape.DeclaredColumnsAsync(new[] { table }, _context, askSources: true));
    }

    private static void AnnotateJoinReplayObservation(Row row, string buildTable, bool buildSideUnique)
    {
        var provenance = row.DataQualityReplayProvenance;
        if (provenance == null) return;

        if (!string.IsNullOrWhiteSpace(provenance.JoinBuildTable)
            && !provenance.JoinBuildTable.Equals(buildTable, StringComparison.OrdinalIgnoreCase))
        {
            row.DataQualityReplayProvenance = provenance with
            {
                JoinObservedN1 = false,
                JoinNonReplayableReason = "join replay supports exactly one build-side join in this version"
            };
            return;
        }

        row.DataQualityReplayProvenance = provenance with
        {
            JoinBuildTable = buildTable,
            JoinObservedN1 = buildSideUnique,
            JoinNonReplayableReason = buildSideUnique ? null : "join replay requires an observed N:1 join gate"
        };
    }

    private static bool IsSemiJoin(string type) => type.Contains("SEMI", StringComparison.OrdinalIgnoreCase);
    private static bool IsAntiJoin(string type) => type.Contains("ANTI", StringComparison.OrdinalIgnoreCase);
    private bool IsLeftOuter(string type) => !IsSemiJoin(type) && !IsAntiJoin(type) && (type.Contains("LEFT", StringComparison.OrdinalIgnoreCase) || type.Contains("FULL", StringComparison.OrdinalIgnoreCase) || type.Contains("OUTER", StringComparison.OrdinalIgnoreCase));
    private bool IsRightOuter(string type) => type.Contains("RIGHT", StringComparison.OrdinalIgnoreCase) || type.Contains("FULL", StringComparison.OrdinalIgnoreCase);

    public bool TryExtractEqualityKeys(
        Expression? cond,
        string leftAlias,
        string rightAlias,
        List<string> leftKeys,
        List<string> rightKeys,
        IReadOnlySet<string>? leftCols = null,
        IReadOnlySet<string>? rightCols = null)
    {
        if (cond is BinaryExpression bin)
        {
            if (bin.Operator == TokenType.EQUALS)
            {
                if (bin.Left is IdentifierExpression lid && bin.Right is IdentifierExpression rid)
                {
                    // Exact match: left is leftAlias, right is rightAlias
                    if (lid.Name.StartsWith(leftAlias + ".", StringComparison.OrdinalIgnoreCase) && rid.Name.StartsWith(rightAlias + ".", StringComparison.OrdinalIgnoreCase))
                    {
                        leftKeys.Add(lid.Name); rightKeys.Add(rid.Name);
                        return true;
                    }
                    if (rid.Name.StartsWith(leftAlias + ".", StringComparison.OrdinalIgnoreCase) && lid.Name.StartsWith(rightAlias + ".", StringComparison.OrdinalIgnoreCase))
                    {
                        leftKeys.Add(rid.Name); rightKeys.Add(lid.Name);
                        return true;
                    }
                    // Fallback for multi-join: the left key may be from any accumulated table,
                    // not just the original FROM table. One side must be rightAlias; the other
                    // must be qualified (contains ".") but not belong to rightAlias.
                    if (rid.Name.StartsWith(rightAlias + ".", StringComparison.OrdinalIgnoreCase)
                        && lid.Name.Contains('.') && !lid.Name.StartsWith(rightAlias + ".", StringComparison.OrdinalIgnoreCase))
                    {
                        leftKeys.Add(lid.Name); rightKeys.Add(rid.Name);
                        return true;
                    }
                    if (lid.Name.StartsWith(rightAlias + ".", StringComparison.OrdinalIgnoreCase)
                        && rid.Name.Contains('.') && !rid.Name.StartsWith(rightAlias + ".", StringComparison.OrdinalIgnoreCase))
                    {
                        leftKeys.Add(rid.Name); rightKeys.Add(lid.Name);
                        return true;
                    }
                    // Unqualified identifiers: use bare column sets to determine which side each belongs to.
                    // Use bare names as hash keys — combined rows carry both unqualified and
                    // qualified column names, so bare lookups work correctly across multi-join
                    // accumulated rows where leftAlias is always the FROM table, not the owning table.
                    if (!lid.Name.Contains('.') && !rid.Name.Contains('.') && leftCols != null && rightCols != null)
                    {
                        bool lidInLeft = leftCols.Contains(lid.Name);
                        bool lidInRight = rightCols.Contains(lid.Name);
                        bool ridInLeft = leftCols.Contains(rid.Name);
                        bool ridInRight = rightCols.Contains(rid.Name);
                        if (lidInLeft && ridInRight && !lidInRight && !ridInLeft)
                        {
                            leftKeys.Add(lid.Name);
                            rightKeys.Add(rid.Name);
                            return true;
                        }
                        if (ridInLeft && lidInRight && !ridInRight && !lidInLeft)
                        {
                            leftKeys.Add(rid.Name);
                            rightKeys.Add(lid.Name);
                            return true;
                        }
                    }
                }
            }
            else if (bin.Operator == TokenType.AND)
            {
                bool left = TryExtractEqualityKeys(bin.Left, leftAlias, rightAlias, leftKeys, rightKeys, leftCols, rightCols);
                bool right = TryExtractEqualityKeys(bin.Right, leftAlias, rightAlias, leftKeys, rightKeys, leftCols, rightCols);
                return left || right;
            }
        }
        return false;
    }

    private CompoundKey GetHashKey(Row row, List<string> keys)
    {
        var values = new object?[keys.Count];
        for (int i = 0; i < keys.Count; i++)
        {
            // A 0–24 h TIME keys as that time on the statement's date, as the comparator places it.
            values[i] = ETL_SQL.Core.Data.StatementDate.ForJoinKey(row[keys[i]]);
        }
        return CompoundKey.CreateJoinKey(_context.CaseSensitiveComparison, values);
    }
}
