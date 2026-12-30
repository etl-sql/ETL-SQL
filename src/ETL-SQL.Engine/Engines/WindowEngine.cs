using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Data;

namespace ETL_SQL.Engine.Engines;
/// <summary>
/// Handles window functions (OVER clause) including ranking, offsets, and windowed aggregates.
/// </summary>
public class WindowEngine
{
    private readonly IExecutionContext _context;
    private readonly AggregateEngine _aggregateEngine;

    public WindowEngine(IExecutionContext context, AggregateEngine aggregateEngine)
    {
        _context = context;
        _aggregateEngine = aggregateEngine;
    }

    /// <summary>The different window functions of a query, for memory and for disk.</summary>
    // COMPAT_BREAK: 0.24 — a rank without ORDER BY ran for a table on disk and for an empty one.
    internal static List<FunctionCallExpression> CallsOf(SelectStatement stmt)
    {
        var calls = stmt.Columns
            .Where(c => ContainsWindowFunction(c.Expression))
            .SelectMany(c => CollectWindowCalls(c.Expression))
            .Concat(CollectWindowCalls(stmt.QualifyClause))
            .Concat((stmt.OrderBy ?? []).SelectMany(item => CollectWindowCalls(item.Expression)))
            .GroupBy(f => f.ToSql().ToUpperInvariant())
            .Select(g => g.First())
            .ToList();
        foreach (var call in calls)
        {
            var name = call.FunctionName.ToUpperInvariant();
            // COMPAT_BREAK: 0.25
            if (call.Window?.Frame is { } frame)
            {
                var end = frame.EndBound ?? WindowFrameBoundType.CURRENT_ROW;
                if (frame.StartBound == WindowFrameBoundType.UNBOUNDED_FOLLOWING ||
                    end == WindowFrameBoundType.UNBOUNDED_PRECEDING ||
                    (frame.StartBound == WindowFrameBoundType.CURRENT_ROW && end == WindowFrameBoundType.PRECEDING) ||
                    (frame.StartBound == WindowFrameBoundType.FOLLOWING && end is WindowFrameBoundType.PRECEDING or WindowFrameBoundType.CURRENT_ROW))
                    throw new ExecutionException("Invalid window frame. The start must not follow the end.");
            }
            if (name is "RANK" or "DENSE_RANK" or "PERCENT_RANK" or "CUME_DIST" && call.Window?.OrderBy is not { Count: > 0 })
                throw new ExecutionException($"{name}() requires an ORDER BY clause in the OVER window.");
        }
        return calls;
    }

    /// <summary>Calculates and appends window function results to the result set based on partitioning and ordering.</summary>
    public async Task<List<Row>> ApplyWindowFunctions(List<Row> allBufferedRows, SelectStatement stmt)
    {
        var windowFunctionCalls = CallsOf(stmt);
        if (windowFunctionCalls.Count == 0) return allBufferedRows;

        foreach (var f in windowFunctionCalls)
        {
            var name = f.FunctionName.ToUpperInvariant();
            var window = f.Window!;

            var partitionKeysOrder = new List<CompoundKey>();
            var partitions = new Dictionary<CompoundKey, List<Row>>();
            foreach (var row in allBufferedRows)
            {
                CompoundKey key;
                if (window.PartitionBy != null && window.PartitionBy.Count > 0)
                {
                    var partitionValues = new object?[window.PartitionBy.Count];
                    for (int i = 0; i < window.PartitionBy.Count; i++)
                    {
                        partitionValues[i] = await _context.EvaluateValue(window.PartitionBy[i], row);
                    }
                    key = new CompoundKey(partitionValues);
                }
                else key = new CompoundKey("GLOBAL");

                if (!partitions.ContainsKey(key)) { partitions[key] = new List<Row>(); partitionKeysOrder.Add(key); }
                partitions[key].Add(row);
            }

            foreach (var pKey in partitionKeysOrder)
            {
                var partitionRows = partitions[pKey];

                // Pre-evaluate sort keys to avoid .Result in Sort comparator (deadlock risk).
                List<object?[]>? sortKeys = null;
                if (window.OrderBy != null && window.OrderBy.Count > 0)
                {
                    var withKeys = new List<(Row row, object?[] keys)>(partitionRows.Count);
                    foreach (var row in partitionRows)
                    {
                        var keys = new object?[window.OrderBy.Count];
                        for (int k = 0; k < window.OrderBy.Count; k++)
                            keys[k] = await _context.EvaluateValue(window.OrderBy[k].Expression, row);
                        withKeys.Add((row, keys));
                    }

                    withKeys.Sort((a, b) =>
                    {
                        for (int k = 0; k < window.OrderBy.Count; k++)
                        {
                            int res = window.OrderBy[k].OutputOrder(_context.CompareConstants(a.keys[k], b.keys[k]), a.keys[k], b.keys[k]);
                            if (res != 0) return res;
                        }
                        return 0;
                    });

                    partitionRows = withKeys.Select(x => x.row).ToList();
                    sortKeys = withKeys.Select(x => x.keys).ToList();
                    partitions[pKey] = partitionRows;
                }

                var nonNulls = f.IgnoreNulls ? await NonNullValues(f, partitionRows) : null;
                int currentRank = 1;
                int currentDenseRank = 1;

                for (int i = 0; i < partitionRows.Count; i++)
                {
                    if (i > 0 && sortKeys != null)
                    {
                        bool sameAsPrev = true;
                        for (int k = 0; k < sortKeys[i].Length; k++)
                        {
                            if (_context.CompareConstants(sortKeys[i][k], sortKeys[i - 1][k]) != 0)
                            {
                                sameAsPrev = false;
                                break;
                            }
                        }

                        if (!sameAsPrev)
                        {
                            currentDenseRank++;
                            currentRank = i + 1;
                        }
                    }

                    object? winVal = null;
                    switch (nonNulls == null ? name : "IGNORE NULLS")
                    {
                        case "IGNORE NULLS":
                            winVal = await ValueIgnoringNulls(f, name, i, partitionRows, nonNulls!);
                            break;
                        case "ROW_NUMBER": winVal = (decimal)(i + 1); break;
                        case "RANK":
                            winVal = (decimal)currentRank;
                            break;
                        case "DENSE_RANK":
                            winVal = (decimal)currentDenseRank;
                            break;
                        case "PERCENT_RANK":
                            winVal = partitionRows.Count <= 1 ? 0m
                                : (decimal)(currentRank - 1) / (partitionRows.Count - 1);
                            break;
                        case "CUME_DIST":
                            {
                                // Find the last row in the current peer group (same sort values)
                                int peerEnd = i;
                                while (peerEnd + 1 < partitionRows.Count && sortKeys != null)
                                {
                                    bool samePeer = true;
                                    for (int sk = 0; sk < sortKeys[peerEnd].Length; sk++)
                                    {
                                        if (_context.CompareConstants(sortKeys[peerEnd][sk], sortKeys[peerEnd + 1][sk]) != 0)
                                        { samePeer = false; break; }
                                    }
                                    if (!samePeer) break;
                                    peerEnd++;
                                }
                                winVal = (decimal)(peerEnd + 1) / partitionRows.Count;
                            }
                            break;
                        case "NTH_VALUE":
                            if (f.Arguments.Count < 2) { winVal = null; break; }
                            {
                                int nth = Convert.ToInt32(await _context.EvaluateValue(f.Arguments[1], partitionRows[i]));
                                if (nth < 1) throw new ExecutionException("NTH_VALUE position must be positive.");
                                var nthFrame = partitionRows;
                                if (window.Frame != null)
                                {
                                    nthFrame = await ResolveFrameRows(i, partitionRows, window);
                                }
                                winVal = (nth >= 1 && nth <= nthFrame.Count)
                                    ? await _context.EvaluateValue(f.Arguments[0], nthFrame[nth - 1])
                                    : null;
                            }
                            break;
                        case "LAG":
                            {
                                int lag = f.Arguments.Count >= 2 ? Convert.ToInt32(await _context.EvaluateValue(f.Arguments[1], partitionRows[i])) : 1;
                                if (i - lag >= 0)
                                    winVal = await _context.EvaluateValue(f.Arguments[0], partitionRows[i - lag]);
                                else
                                    winVal = f.Arguments.Count >= 3 ? await _context.EvaluateValue(f.Arguments[2], partitionRows[i]) : null;
                                break;
                            }
                        case "LEAD":
                            {
                                int lead = f.Arguments.Count >= 2 ? Convert.ToInt32(await _context.EvaluateValue(f.Arguments[1], partitionRows[i])) : 1;
                                if (i + lead < partitionRows.Count)
                                    winVal = await _context.EvaluateValue(f.Arguments[0], partitionRows[i + lead]);
                                else
                                    winVal = f.Arguments.Count >= 3 ? await _context.EvaluateValue(f.Arguments[2], partitionRows[i]) : null;
                                break;
                            }
                        case "FIRST_VALUE":
                        case "LAST_VALUE":
                            {
                                // Both read the frame, as NTH_VALUE does. With ORDER BY and no frame
                                // clause the frame is RANGE BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW,
                                // so LAST_VALUE is the current row's last peer and not the last row of
                                // the partition.
                                bool first = name == "FIRST_VALUE";
                                Row? source;
                                if (window.Frame != null)
                                {
                                    var valueFrame = await ResolveFrameRows(i, partitionRows, window);
                                    source = valueFrame.Count == 0 ? null : valueFrame[first ? 0 : valueFrame.Count - 1];
                                }
                                else if (first || window.OrderBy == null || window.OrderBy.Count == 0)
                                {
                                    source = partitionRows[first ? 0 : partitionRows.Count - 1];
                                }
                                else
                                {
                                    // A window built without the parser has no frame: apply the default.
                                    int lastPeer = i;
                                    while (lastPeer + 1 < partitionRows.Count && await ArePeers(partitionRows[i], partitionRows[lastPeer + 1], window.OrderBy))
                                        lastPeer++;
                                    source = partitionRows[lastPeer];
                                }
                                winVal = source == null ? null : await _context.EvaluateValue(f.Arguments[0], source);
                            }
                            break;
                        case "NTILE":
                            if (f.Arguments.Count == 0) { winVal = null; break; }
                            int nBuckets = Convert.ToInt32(await _context.EvaluateValue(f.Arguments[0], partitionRows[i]));
                            if (nBuckets <= 0) { winVal = null; break; }

                            long totalRowCount = partitionRows.Count;
                            long baseSize = totalRowCount / nBuckets;
                            long extraRows = totalRowCount % nBuckets;

                            if (baseSize == 0)
                                winVal = (decimal)(i + 1);
                            else if (i < extraRows * (baseSize + 1))
                                winVal = (decimal)(i / (baseSize + 1) + 1);
                            else
                                winVal = (decimal)((i - extraRows * (baseSize + 1)) / baseSize + extraRows + 1);
                            break;
                        default:
                            // Window Aggregate
                            var frameRows = partitionRows;
                            if (window.Frame != null)
                            {
                                frameRows = await ResolveFrameRows(i, partitionRows, window);
                            }

                            if (f.Filter != null)
                            {
                                var filtered = new List<Row>();
                                foreach (var r in frameRows)
                                {
                                    if (await _context.EvaluateCondition(f.Filter, r)) filtered.Add(r);
                                }
                                frameRows = filtered;
                            }

                            winVal = await _aggregateEngine.EvaluateAggregate(f, frameRows);
                            break;
                    }
                    partitionRows[i][$"WINDOW_{f.ToSql().ToUpperInvariant()}"] = winVal;
                }
            }
            allBufferedRows = partitionKeysOrder.SelectMany(k => partitions[k]).ToList();
        }
        return allBufferedRows;
    }

    /// <summary>
    /// Returns true if the expression itself is a window function call OR contains one anywhere
    /// in its sub-expression tree (e.g. Revenue - LAG(...) OVER (...) is a BinaryExpression
    /// that *contains* a window function and must still trigger window pre-computation).
    /// </summary>
    public bool IsWindowFunction(Expression expr) => ContainsWindowFunction(expr);

    public static bool ContainsWindowFunction(Expression? expr) => CollectWindowCalls(expr).Count > 0;

    public static List<FunctionCallExpression> CollectWindowCalls(Expression? expr)
    {
        var result = new List<FunctionCallExpression>();
        CollectWindowCallsInner(expr, result);
        return result;
    }

    private static void CollectWindowCallsInner(Expression? expr, List<FunctionCallExpression> result)
    {
        if (expr == null) return;
        if (expr is FunctionCallExpression fc)
        {
            if (fc.Window != null) { result.Add(fc); return; }
            foreach (var arg in fc.Arguments) CollectWindowCallsInner(arg, result);
            CollectWindowCallsInner(fc.Filter, result);
            return;
        }
        if (expr is BinaryExpression b) { CollectWindowCallsInner(b.Left, result); CollectWindowCallsInner(b.Right, result); return; }
        if (expr is UnaryExpression u) { CollectWindowCallsInner(u.Expression, result); return; }
        if (expr is CaseExpression c)
        {
            foreach (var w in c.WhenClauses) { CollectWindowCallsInner(w.Condition, result); CollectWindowCallsInner(w.Result, result); }
            CollectWindowCallsInner(c.InputExpression, result);
            CollectWindowCallsInner(c.ElseResult, result);
            return;
        }
        if (expr is ListExpression list) { foreach (var item in list.Items) CollectWindowCallsInner(item, result); return; }
        if (expr is AtTimeZoneExpression zone) { CollectWindowCallsInner(zone.Left, result); return; }
        if (expr is IsNullExpression isn) { CollectWindowCallsInner(isn.Expression, result); return; }
        if (expr is IsDistinctFromExpression idf) { CollectWindowCallsInner(idf.Left, result); CollectWindowCallsInner(idf.Right, result); return; }
        if (expr is InExpression inx) { CollectWindowCallsInner(inx.Left, result); CollectWindowCallsInner(inx.Right, result); return; }
        if (expr is LikeExpression lk) { CollectWindowCallsInner(lk.Left, result); CollectWindowCallsInner(lk.Pattern, result); return; }
        if (expr is BetweenExpression bt)
        {
            CollectWindowCallsInner(bt.Left, result);
            CollectWindowCallsInner(bt.Start, result);
            CollectWindowCallsInner(bt.End, result);
        }
    }

    private async Task<List<Row>> ResolveFrameRows(int currentIndex, List<Row> partitionRows, WindowClause window)
    {
        var range = await ResolveFrameRange(currentIndex, partitionRows, window);
        if (range.End < range.Start) return new List<Row>();

        var frameRows = partitionRows.GetRange(range.Start, range.End - range.Start + 1);
        var exclusion = window.Frame?.Exclusion ?? WindowFrameExclusion.NoOthers;
        if (exclusion == WindowFrameExclusion.NoOthers) return frameRows;

        var currentRow = partitionRows[currentIndex];
        var filtered = new List<Row>(frameRows.Count);
        foreach (var row in frameRows)
        {
            if (!await IsExcluded(row, currentRow, exclusion, window.OrderBy)) filtered.Add(row);
        }
        return filtered;
    }

    private async Task<bool> IsExcluded(Row row, Row currentRow, WindowFrameExclusion exclusion, List<OrderByClause> orderBy)
    {
        if (exclusion == WindowFrameExclusion.NoOthers) return false;
        bool isCurrent = ReferenceEquals(row, currentRow);
        if (exclusion == WindowFrameExclusion.CurrentRow) return isCurrent;
        bool isPeer = await ArePeers(currentRow, row, orderBy);
        return isPeer && (exclusion == WindowFrameExclusion.Group || !isCurrent);
    }

    /// <summary>The rows of the partition, by position, for which the first argument is not <c>NULL</c>.</summary>
    private async Task<List<(int Index, object Value)>> NonNullValues(FunctionCallExpression f, List<Row> partitionRows)
    {
        if (f.Arguments.Count == 0)
            throw new ExecutionException($"{f.FunctionName.ToUpperInvariant()} requires an input expression.", null, f.Line, f.Column);
        var values = new List<(int Index, object Value)>();
        for (int i = 0; i < partitionRows.Count; i++)
        {
            if (await _context.EvaluateValue(f.Arguments[0], partitionRows[i]) is { } value and not DBNull)
                values.Add((i, value));
        }
        return values;
    }

    /// <summary>FIRST_VALUE, LAST_VALUE, NTH_VALUE, LAG and LEAD with <c>IGNORE NULLS</c>.</summary>
    private async Task<object?> ValueIgnoringNulls(
        FunctionCallExpression f, string name, int current, List<Row> partitionRows, List<(int Index, object Value)> nonNulls)
    {
        var window = f.Window!;
        var row = partitionRows[current];
        if (name is "LAG" or "LEAD")
        {
            int offset = f.Arguments.Count >= 2 ? Convert.ToInt32(await _context.EvaluateValue(f.Arguments[1], row)) : 1;
            if (offset == 0) return await _context.EvaluateValue(f.Arguments[0], row);
            long step = name == "LAG" ? -(long)offset : offset;
            long target = step < 0 ? FirstAtOrAfter(nonNulls, current) + step : FirstAtOrAfter(nonNulls, current + 1) + step - 1;
            if (target >= 0 && target < nonNulls.Count) return nonNulls[(int)target].Value;
            return f.Arguments.Count >= 3 ? await _context.EvaluateValue(f.Arguments[2], row) : null;
        }

        int nth = 1;
        if (name == "NTH_VALUE")
        {
            if (f.Arguments.Count < 2) return null;
            nth = Convert.ToInt32(await _context.EvaluateValue(f.Arguments[1], row));
            if (nth < 1) throw new ExecutionException("NTH_VALUE position must be positive.");
        }

        var (start, end) = (0, partitionRows.Count - 1);
        if (window.Frame != null)
        {
            (start, end) = await ResolveFrameRange(current, partitionRows, window);
        }
        else if (window.OrderBy is { Count: > 0 })
        {
            // A window built without the parser has no frame: apply the default.
            end = current;
            while (end + 1 < partitionRows.Count && await ArePeers(row, partitionRows[end + 1], window.OrderBy)) end++;
        }
        if (end < start) return null;

        int first = FirstAtOrAfter(nonNulls, start);
        int last = FirstAtOrAfter(nonNulls, end + 1) - 1;
        var exclusion = window.Frame?.Exclusion ?? WindowFrameExclusion.NoOthers;
        bool backward = name == "LAST_VALUE";
        for (int k = backward ? last : first; k >= first && k <= last; k += backward ? -1 : 1)
        {
            if (exclusion == WindowFrameExclusion.NoOthers)
            {
                k += nth - 1;
                return k <= last ? nonNulls[k].Value : null;
            }
            if (!await IsExcluded(partitionRows[nonNulls[k].Index], row, exclusion, window.OrderBy) && --nth == 0)
                return nonNulls[k].Value;
        }
        return null;
    }

    private static int FirstAtOrAfter(List<(int Index, object Value)> nonNulls, int index)
    {
        int low = 0, high = nonNulls.Count;
        while (low < high)
        {
            int middle = low + (high - low) / 2;
            if (nonNulls[middle].Index < index) low = middle + 1;
            else high = middle;
        }
        return low;
    }

    private async Task<(int Start, int End)> ResolveFrameRange(int currentIndex, List<Row> partitionRows, WindowClause window)
    {
        var frame = window.Frame!;
        int start = 0;
        int end = partitionRows.Count - 1;

        if (frame.Type == WindowFrameType.ROWS)
        {
            start = await ResolveRowsBound(frame.StartBound, frame.StartValue, currentIndex, partitionRows.Count);
            end = frame.EndBound.HasValue
                ? await ResolveRowsBound(frame.EndBound.Value, frame.EndValue, currentIndex, partitionRows.Count)
                : currentIndex;
        }
        else if (frame.Type == WindowFrameType.GROUPS)
        {
            var groups = await BuildPeerGroups(partitionRows, window.OrderBy);
            int currentGroup = groups.FindIndex(g => currentIndex >= g.Start && currentIndex <= g.End);
            start = await ResolveGroupBound(frame.StartBound, frame.StartValue, currentGroup, groups.Count, startBound: true);
            end = frame.EndBound.HasValue
                ? await ResolveGroupBound(frame.EndBound.Value, frame.EndValue, currentGroup, groups.Count, startBound: false)
                : currentGroup;
            // A frame before the first group or after the last one has no rows (#367).
            if (start >= groups.Count || end < 0 || end < start) return NoRows;
            start = groups[Math.Max(0, start)].Start;
            end = groups[Math.Min(groups.Count - 1, end)].End;
        }
        else // RANGE
        {
            var current = partitionRows[currentIndex];
            var hasOffset = IsOffset(frame.StartBound) || frame.EndBound is { } endBound && IsOffset(endBound);
            var currentKey = hasOffset ? await RangeKey(window, current) : null;
            if (currentKey is { } key)
            {
                (start, end) = await ResolveValueRange(partitionRows, window, key, current);
            }
            else
            {
                // Without an offset, a bound is the current row with its peers, or an end of the partition. A NULL key
                // has no distance to another key, so the same is true for it.
                bool toCurrentStart = frame.StartBound != WindowFrameBoundType.UNBOUNDED_PRECEDING;
                bool toCurrentEnd = frame.EndBound != WindowFrameBoundType.UNBOUNDED_FOLLOWING;
                start = toCurrentStart ? currentIndex : 0;
                while (toCurrentStart && start > 0 && await ArePeers(current, partitionRows[start - 1], window.OrderBy)) start--;
                end = toCurrentEnd ? currentIndex : partitionRows.Count - 1;
                while (toCurrentEnd && end + 1 < partitionRows.Count && await ArePeers(current, partitionRows[end + 1], window.OrderBy)) end++;
            }
        }

        return (Math.Max(0, start), Math.Min(partitionRows.Count - 1, end));
    }

    private static readonly (int Start, int End) NoRows = (0, -1);

    private static bool IsOffset(WindowFrameBoundType bound) => bound is WindowFrameBoundType.PRECEDING or WindowFrameBoundType.FOLLOWING;

    /// <summary>The number that RANGE offsets are added to. <c>NULL</c> for a NULL key.</summary>
    private async Task<decimal?> RangeKey(WindowClause window, Row row)
    {
        if (window.OrderBy is not { Count: 1 })
            throw new ExecutionException("RANGE with an offset needs exactly one ORDER BY column.", null, window.Line, window.Column);
        var value = await _context.EvaluateValue(window.OrderBy[0].Expression, row);
        if (value is null or DBNull) return null;
        try
        {
            return NumberText.ToDecimal(value);
        }
        catch (Exception ex) when (ex is InvalidCastException or FormatException or OverflowException)
        {
            // Before #367, the frame was the whole partition.
            throw new ExecutionException("RANGE with an offset needs a numeric ORDER BY column. Use ROWS, or order by a number.", ex, null, window.Line, window.Column);
        }
    }

    /// <summary>The rows whose key is between two distances from the key of the current row.</summary>
    private async Task<(int Start, int End)> ResolveValueRange(List<Row> rows, WindowClause window, decimal current, Row currentRow)
    {
        var frame = window.Frame!;
        // In descending order, a following row has a smaller key. With the sign, keys always go up.
        var sign = window.OrderBy![0].Descending ? -1 : 1;
        async Task<decimal> Bound(WindowFrameBoundType bound, Expression? value)
        {
            if (!IsOffset(bound)) return current * sign;
            var offset = Convert.ToDecimal(await _context.EvaluateValue(value, currentRow) ?? throw new ExecutionException("Window frame offset cannot be NULL."), System.Globalization.CultureInfo.InvariantCulture);
            return current * sign + (bound == WindowFrameBoundType.PRECEDING ? -offset : offset);
        }

        var from = await Bound(frame.StartBound, frame.StartValue);
        var to = await Bound(frame.EndBound ?? WindowFrameBoundType.CURRENT_ROW, frame.EndValue);

        // The rows with a NULL key are together at one end, and only an unbounded end reaches them.
        int firstKey = -1, lastKey = -1, start = -1, end = -1;
        for (int i = 0; i < rows.Count; i++)
        {
            if (await RangeKey(window, rows[i]) is not { } key) continue;
            if (firstKey < 0) firstKey = i;
            lastKey = i;
            if (start < 0 && key * sign >= from) start = i;
            if (key * sign <= to) end = i;
        }
        if (start < 0) start = lastKey + 1;
        if (end < 0) end = firstKey - 1;
        return (frame.StartBound == WindowFrameBoundType.UNBOUNDED_PRECEDING ? 0 : start,
            frame.EndBound == WindowFrameBoundType.UNBOUNDED_FOLLOWING ? rows.Count - 1 : end);
    }

    private async Task<int> ResolveGroupBound(WindowFrameBoundType bound, Expression? value, int currentGroup, int groupCount, bool startBound)
    {
        switch (bound)
        {
            case WindowFrameBoundType.UNBOUNDED_PRECEDING: return 0;
            case WindowFrameBoundType.UNBOUNDED_FOLLOWING: return groupCount - 1;
            case WindowFrameBoundType.CURRENT_ROW: return currentGroup;
            case WindowFrameBoundType.PRECEDING:
                int offsetP = Convert.ToInt32(await _context.EvaluateValue(value, new Row()) ?? throw new ExecutionException("Window frame offset cannot be NULL."));
                return currentGroup - offsetP;
            case WindowFrameBoundType.FOLLOWING:
                int offsetF = Convert.ToInt32(await _context.EvaluateValue(value, new Row()) ?? throw new ExecutionException("Window frame offset cannot be NULL."));
                return currentGroup + offsetF;
            default: return startBound ? 0 : currentGroup;
        }
    }

    private async Task<List<(int Start, int End)>> BuildPeerGroups(List<Row> partitionRows, List<OrderByClause> orderBy)
    {
        var groups = new List<(int Start, int End)>();
        if (partitionRows.Count == 0) return groups;

        int start = 0;
        for (int i = 1; i < partitionRows.Count; i++)
        {
            if (!await ArePeers(partitionRows[start], partitionRows[i], orderBy))
            {
                groups.Add((start, i - 1));
                start = i;
            }
        }
        groups.Add((start, partitionRows.Count - 1));
        return groups;
    }

    private async Task<int> ResolveRowsBound(WindowFrameBoundType bound, Expression? value, int currentIndex, int rowCount)
    {
        switch (bound)
        {
            case WindowFrameBoundType.UNBOUNDED_PRECEDING: return 0;
            case WindowFrameBoundType.UNBOUNDED_FOLLOWING: return rowCount - 1;
            case WindowFrameBoundType.CURRENT_ROW: return currentIndex;
            case WindowFrameBoundType.PRECEDING:
                int offsetP = Convert.ToInt32(await _context.EvaluateValue(value, new Row()) ?? throw new ExecutionException("Window frame offset cannot be NULL."));
                return currentIndex - offsetP;
            case WindowFrameBoundType.FOLLOWING:
                int offsetF = Convert.ToInt32(await _context.EvaluateValue(value, new Row()) ?? throw new ExecutionException("Window frame offset cannot be NULL."));
                return currentIndex + offsetF;
            default: return currentIndex;
        }
    }

    private async Task<bool> ArePeers(Row a, Row b, List<OrderByClause> orderBy)
    {
        if (orderBy == null || orderBy.Count == 0) return true;
        foreach (var clause in orderBy)
        {
            var valA = await _context.EvaluateValue(clause.Expression, a);
            var valB = await _context.EvaluateValue(clause.Expression, b);
            if (_context.CompareConstants(valA, valB) != 0) return false;
        }
        return true;
    }
}
