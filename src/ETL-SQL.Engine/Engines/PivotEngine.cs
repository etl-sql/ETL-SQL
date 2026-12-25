using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Data;
using ETL_SQL.Data;

namespace ETL_SQL.Engine.Engines;
/// <summary>
/// Handles PIVOT and UNPIVOT operations, transforming data between long and wide formats.
/// </summary>
public class PivotEngine
{
    private readonly IExecutionContext _context;
    private readonly AggregateEngine _aggregateEngine;
    private readonly ILogger _logger;

    public PivotEngine(IExecutionContext context, ILogger logger)
    {
        _context = context;
        _logger = logger;
        _aggregateEngine = new AggregateEngine(context, logger);
    }

    /// <summary>Transforms a list of rows into a pivoted format based on the specified pivot clause.</summary>
    public async Task<List<Row>> ApplyPivot(List<Row> rows, PivotClause pivot)
    {
        if (rows.Count == 0) return rows;



        // 1. Identify grouping columns (all columns except AggregateColumn and PivotColumn)
        var rawGroupingCols = rows[0].Columns.Keys.Where(c =>
            !c.Equals(pivot.PivotColumn, StringComparison.OrdinalIgnoreCase) &&
            !c.Equals(pivot.AggregateColumn, StringComparison.OrdinalIgnoreCase) &&
            !IsMatch(c, pivot.PivotColumn) &&
            !IsMatch(c, pivot.AggregateColumn)
        ).ToList();

        // Deduplicate: if we have both "Col" and "Table.Col", only keep one (preferring the unprefixed short name for the final result set if possible, or just consistency)
        var groupingCols = new List<string>();
        var seenBaseNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Sort by length so we see short names first or long names first? 
        // If we keep short names, it looks cleaner.
        foreach (var col in rawGroupingCols.OrderBy(c => c.Contains(".") ? 1 : 0))
        {
            var baseName = col.Contains(".") ? col.Split('.').Last() : col;
            if (seenBaseNames.Add(baseName))
            {
                groupingCols.Add(col);
            }
        }

        // 2. Group by grouping columns
        // The key holds the values themselves. Joined text put ('x|y', 'z') and ('x', 'y|z') in
        // one group, and NULL in the group of the text 'NULL'.
        var groups = new Dictionary<CompoundKey, List<Row>>();
        foreach (var row in rows)
        {
            var key = new CompoundKey(groupingCols.Select(c => row[c]).ToArray());
            if (!groups.TryGetValue(key, out var list)) { list = new List<Row>(); groups[key] = list; }
            list.Add(row);
        }

        // 3. Transform groups
        var resultRows = new List<Row>();
        var pivotValueNames = new List<string>();
        var pivotValues = new List<object?>();

        foreach (var valExpr in pivot.PivotValues)
        {
            var val = await PivotValueAsync(valExpr);
            pivotValues.Add(val);
            pivotValueNames.Add(val?.ToString() ?? "NULL");
        }

        foreach (var groupRows in groups.Values)
        {
            var baseRow = new Row();
            foreach (var col in groupingCols) baseRow[col] = groupRows[0][col];

            for (int i = 0; i < pivot.PivotValues.Count; i++)
            {
                var pivotVal = pivotValues[i];
                var targetColName = pivotValueNames[i];

                var filteredRows = groupRows.Where(r =>
                {
                    var rVal = FindValue(r, pivot.PivotColumn);
                    return _context.CompareConstants(rVal, pivotVal) == 0;
                }).ToList();

                // Apply aggregation
                var aggArgs = new List<Expression>();
                if (pivot.AggregateColumn == "*") { /* COUNT(*) case */ }
                else aggArgs.Add(new IdentifierExpression(pivot.AggregateColumn));

                var aggExpr = new FunctionCallExpression(pivot.AggregateFunction, aggArgs);
                baseRow[targetColName] = await _aggregateEngine.EvaluateAggregate(aggExpr, filteredRows);
            }
            resultRows.Add(baseRow);
        }

        return resultRows;
    }

    public async Task<List<Row>> ApplyUnpivot(List<Row> rows, UnpivotClause unpivot)
    {
        if (rows.Count == 0) return rows;

        var unpivotCols = ResolveUnpivotColumns(rows[0], unpivot);
        var resultRows = new List<Row>();
        var allCols = rows[0].Columns.Keys.ToList();
        var colsToKeep = KeptColumns(allCols, unpivotCols);

        foreach (var row in rows)
        {
            foreach (var unpivotCol in unpivotCols)
            {
                // A NULL cell is not a value: UNPIVOT leaves it out.
                var value = FindValue(row, unpivotCol);
                if (value is null or DBNull) continue;

                var newRow = new Row();
                foreach (var col in colsToKeep) newRow[col] = row[col];

                newRow[unpivot.NameColumn] = unpivotCol;
                newRow[unpivot.ValueColumn] = value;
                resultRows.Add(newRow);
            }
        }

        return resultRows;
    }

    /// <summary>
    /// The columns that UNPIVOT leaves as they are. A row can also hold each column under its table name (<c>t.id</c>),
    /// which <c>SELECT *</c> returned as one more column (#369).
    /// </summary>
    private List<string> KeptColumns(List<string> columns, List<string> unpivoted)
    {
        var plain = columns.Where(c => !c.Contains('.')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return columns.Where(c => !unpivoted.Any(u => IsMatch(c, u)) && (!c.Contains('.') || !plain.Contains(c.Split('.').Last()))).ToList();
    }

    /// <summary>
    /// Resolves the effective set of columns to unpivot. For DuckDB <c>ON COLUMNS(* EXCLUDE (...))</c>
    /// this is every source column except the excluded ones and the generated name/value columns;
    /// otherwise it is the explicit list.
    /// </summary>
    private List<string> ResolveUnpivotColumns(Row firstRow, UnpivotClause unpivot)
    {
        if (!unpivot.AllColumnsExcept) return unpivot.UnpivotColumns;
        var excludes = unpivot.ExcludeColumns ?? new List<string>();
        var result = new List<string>();
        var seenBase = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Prefer unprefixed names; dedupe prefixed/unprefixed pairs (e.g. "t.q1" vs "q1") by base name.
        foreach (var c in firstRow.Columns.Keys.OrderBy(k => k.Contains('.') ? 1 : 0))
        {
            if (c.Equals(unpivot.NameColumn, StringComparison.OrdinalIgnoreCase)
                || c.Equals(unpivot.ValueColumn, StringComparison.OrdinalIgnoreCase)) continue;
            if (excludes.Any(e => IsMatch(c, e) || c.Equals(e, StringComparison.OrdinalIgnoreCase))) continue;
            var baseName = c.Contains('.') ? c.Split('.').Last() : c;
            if (seenBase.Add(baseName)) result.Add(c);
        }
        return result;
    }

    /// <summary>
    /// DuckDB-style PIVOT: supports multiple ON columns, multiple aggregates, dynamic value discovery,
    /// and an explicit or implicit row grouping. Implemented by synthesizing one FILTER-ed aggregate per
    /// (value-combination × aggregate) and delegating to the standard aggregate engine.
    /// </summary>
    public async Task<List<Row>> ApplyDuckPivot(List<Row> rows, DuckPivotClause pivot)
    {
        if (rows.Count == 0) return rows;

        var aggCols = pivot.Aggregates
            .Where(a => a.Column != null && a.Column != "*")
            .Select(a => a.Column!)
            .ToList();

        // Row (grouping) columns: explicit GROUP BY, else all columns not consumed by ON or the aggregates.
        List<string> rawGroupingCols = pivot.GroupByColumns ?? rows[0].Columns.Keys
            .Where(c => !pivot.OnColumns.Any(on => IsMatch(c, on) || c.Equals(on, StringComparison.OrdinalIgnoreCase)))
            .Where(c => !aggCols.Any(ac => IsMatch(c, ac) || c.Equals(ac, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        // Dedupe prefixed/unprefixed pairs (e.g. "t.region" vs "region"), preferring unprefixed.
        var groupingCols = new List<string>();
        var seenBase = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in rawGroupingCols.OrderBy(k => k.Contains('.') ? 1 : 0))
        {
            var bn = c.Contains('.') ? c.Split('.').Last() : c;
            if (seenBase.Add(bn)) groupingCols.Add(c);
        }
        static string CleanName(string c) => c.Contains('.') ? c.Split('.').Last() : c;

        // Pivot value combinations: explicit IN list (single ON column) or distinct combinations from data.
        List<List<object?>> combos;
        if (pivot.InValues != null)
        {
            combos = new List<List<object?>>();
            foreach (var v in pivot.InValues)
                combos.Add(new List<object?> { await PivotValueAsync(v) });
        }
        else
        {
            var seen = new Dictionary<CompoundKey, List<object?>>();
            foreach (var row in rows)
            {
                var combo = pivot.OnColumns.Select(on => row[on] is DBNull ? null : row[on]).ToList();
                var key = new CompoundKey(combo.ToArray());
                if (!seen.ContainsKey(key)) seen[key] = combo;
            }
            combos = seen.Values.OrderBy(c => c, Comparer<List<object?>>.Create(CompareCombo)).ToList();
        }

        bool suffixAgg = pivot.Aggregates.Count > 1;
        var groupByExprs = groupingCols.Select(c => (Expression)new IdentifierExpression(c)).ToList();
        var finalColumns = groupingCols.Select(c => new SelectColumn(new IdentifierExpression(c), c)).ToList();
        var colNames = new List<string>(groupingCols);

        foreach (var combo in combos)
        {
            Expression? comboFilter = null;
            for (int i = 0; i < pivot.OnColumns.Count; i++)
            {
                var eq = ValueFilter(pivot.OnColumns[i], combo[i]);
                comboFilter = comboFilter == null ? eq : new BinaryExpression(comboFilter, TokenType.AND, eq);
            }

            var comboName = string.Join("_", combo.Select(v => v?.ToString() ?? "NULL"));
            foreach (var agg in pivot.Aggregates)
            {
                var args = (agg.Column == null || agg.Column == "*")
                    ? new List<Expression>()
                    : new List<Expression> { new IdentifierExpression(agg.Column) };
                var aggExpr = new FunctionCallExpression(agg.Function, args) { Filter = comboFilter };
                var outName = suffixAgg ? $"{comboName}_{agg.Alias ?? agg.Function.ToLowerInvariant()}" : comboName;
                finalColumns.Add(new SelectColumn(aggExpr, outName));
                colNames.Add(outName);
            }
        }

        var aggregated = await _aggregateEngine.ApplyAggregation(rows.ToAsyncEnumerable(), groupByExprs, finalColumns, colNames);

        // Final projection: expose only the declared output columns with clean (unprefixed) grouping
        // names, dropping the aggregate engine's AGG_* intermediate columns.
        var pivotOutNames = colNames.Skip(groupingCols.Count).ToList();
        var projected = new List<Row>(aggregated.Count);
        foreach (var r in aggregated)
        {
            var nr = new Row();
            foreach (var g in groupingCols) nr[CleanName(g)] = r[g];
            foreach (var pn in pivotOutNames) nr[pn] = r[pn];
            projected.Add(nr);
        }
        return projected;
    }

    private static int CompareCombo(List<object?>? a, List<object?>? b)
    {
        if (a == null || b == null) return 0;
        for (int i = 0; i < a.Count && i < b.Count; i++)
        {
            var (x, y) = (a[i], b[i]);
            if (x == null && y == null) continue;
            if (x == null) return -1;
            if (y == null) return 1;
            int cmp = NumberText.TryToDecimal(x, out var dx) && NumberText.TryToDecimal(y, out var dy)
                ? dx.CompareTo(dy)
                : string.Compare(x.ToString(), y.ToString(), StringComparison.Ordinal);
            if (cmp != 0) return cmp;
        }
        return a.Count.CompareTo(b.Count);
    }

    /// <summary>
    /// A value in the IN list of a PIVOT. <c>[1]</c> or a bare word there is the value by name, not
    /// a column: it read as NULL, which named every output column <c>NULL</c>.
    /// </summary>
    private Task<object?> PivotValueAsync(Expression value) => PivotValueAsync(value, _context);

    /// <summary>The filter that picks the rows of one pivot value. <c>= NULL</c> picks none.</summary>
    private static Expression ValueFilter(string column, object? value) =>
        value is null or DBNull
            ? new IsNullExpression(new IdentifierExpression(column), false)
            : new BinaryExpression(new IdentifierExpression(column), TokenType.EQUALS, LiteralFor(value));

    private static Expression LiteralFor(object? value) => value switch
    {
        null => new LiteralExpression(null, TokenType.NULL),
        bool b => new LiteralExpression(b, TokenType.NUMBER),
        decimal or int or long or double or float or short or byte => new LiteralExpression(Convert.ToDecimal(value), TokenType.NUMBER),
        _ => new LiteralExpression(value.ToString(), TokenType.STRING)
    };

    public async IAsyncEnumerable<Row> ApplyPivotStream(IAsyncEnumerable<Row> rows, PivotClause pivot)
    {
        await using var enumerator = rows.GetAsyncEnumerator();
        var buffered = new List<Row>();
        var threshold = Math.Max(1, _context.JoinSpillThreshold);
        while (buffered.Count <= threshold && await enumerator.MoveNextAsync())
            buffered.Add(enumerator.Current);

        if (buffered.Count == 0)
            yield break;

        if (buffered.Count <= threshold)
        {
            foreach (var row in await ApplyPivot(buffered, pivot))
                yield return row;
            yield break;
        }

        _logger.WriteLine($"HYPER-SCALE: PIVOT input exceeded {threshold:N0} rows. Switching to spill-backed filtered aggregation.", ConsoleColor.Yellow);
        var groupingCols = GetGroupingColumns(buffered[0], pivot);
        var groupBy = groupingCols.Select(c => (Expression)new IdentifierExpression(c)).ToList();
        var finalColumns = groupingCols
            .Select(c => new SelectColumn(new IdentifierExpression(c), c))
            .ToList();
        var colNames = groupingCols.ToList();

        foreach (var valueExpression in pivot.PivotValues)
        {
            var pivotValue = await PivotValueAsync(valueExpression);
            var targetName = pivotValue?.ToString() ?? "NULL";
            var arguments = pivot.AggregateColumn == "*"
                ? new List<Expression>()
                : new List<Expression> { new IdentifierExpression(pivot.AggregateColumn) };
            var aggregate = new FunctionCallExpression(pivot.AggregateFunction, arguments)
            {
                Filter = ValueFilter(pivot.PivotColumn, pivotValue)
            };
            finalColumns.Add(new SelectColumn(aggregate, targetName));
            colNames.Add(targetName);
        }

        async IAsyncEnumerable<Row> ReplayRows()
        {
            foreach (var row in buffered)
                yield return row;
            while (await enumerator.MoveNextAsync())
                yield return enumerator.Current;
        }

        // Expose only the declared output columns, as ApplyPivot does: the aggregate engine's rows
        // also carry its AGG_* intermediate columns, which SELECT * returned on a spilled PIVOT.
        var pivotOutNames = colNames.Skip(groupingCols.Count).ToList();
        static string CleanName(string c) => c.Contains('.') ? c.Split('.').Last() : c;
        var externalAggregate = new ExternalAggregateEngine(_context, _logger);
        await foreach (var row in externalAggregate.ApplyAggregationExternal(
            ReplayRows(), groupBy, finalColumns, colNames))
        {
            var projected = new Row();
            foreach (var g in groupingCols) projected[CleanName(g)] = row[g];
            foreach (var pn in pivotOutNames) projected[pn] = row[pn];
            yield return projected;
        }
    }

    public async IAsyncEnumerable<Row> ApplyUnpivotStream(IAsyncEnumerable<Row> rows, UnpivotClause unpivot)
    {
        await using var enumerator = rows.GetAsyncEnumerator();
        if (!await enumerator.MoveNextAsync())
            yield break;

        var first = enumerator.Current;
        var unpivotCols = ResolveUnpivotColumns(first, unpivot);
        var allCols = first.Columns.Keys.ToList();
        var colsToKeep = KeptColumns(allCols, unpivotCols);

        foreach (var row in UnpivotRow(first, colsToKeep, unpivotCols, unpivot))
            yield return row;

        while (await enumerator.MoveNextAsync())
        {
            foreach (var row in UnpivotRow(enumerator.Current, colsToKeep, unpivotCols, unpivot))
                yield return row;
        }
    }

    private IEnumerable<Row> UnpivotRow(Row row, List<string> colsToKeep, List<string> unpivotCols, UnpivotClause unpivot)
    {
        foreach (var unpivotCol in unpivotCols)
        {
            var value = FindValue(row, unpivotCol);
            if (value is null or DBNull) continue;

            var newRow = new Row();
            foreach (var col in colsToKeep) newRow[col] = row[col];

            newRow[unpivot.NameColumn] = unpivotCol;
            newRow[unpivot.ValueColumn] = value;
            yield return newRow;
        }
    }

    private static List<string> GetGroupingColumns(Row row, PivotClause pivot)
    {
        var rawGroupingCols = row.Columns.Keys.Where(c =>
            !c.Equals(pivot.PivotColumn, StringComparison.OrdinalIgnoreCase) &&
            !c.Equals(pivot.AggregateColumn, StringComparison.OrdinalIgnoreCase) &&
            !IsColumnMatch(c, pivot.PivotColumn) &&
            !IsColumnMatch(c, pivot.AggregateColumn));
        var groupingCols = new List<string>();
        var seenBaseNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var col in rawGroupingCols.OrderBy(c => c.Contains('.') ? 1 : 0))
        {
            var baseName = col.Contains('.') ? col.Split('.').Last() : col;
            if (seenBaseNames.Add(baseName))
                groupingCols.Add(col);
        }
        return groupingCols;
    }

    private static bool IsColumnMatch(string fullColName, string targetColName)
    {
        return fullColName.Equals(targetColName, StringComparison.OrdinalIgnoreCase)
            || fullColName.EndsWith("." + targetColName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The column names a table operator (<c>PIVOT</c>, <c>UNPIVOT</c>, <c>MATCH_RECOGNIZE</c>)
    /// returns for a source with the given columns, or null when they depend on rows that are not
    /// known. An outer join uses it to name the columns of a side that returned no rows.
    /// <para>
    /// A pivot value written as an expression or <c>@variable</c> is evaluated, as the pivot itself
    /// does. A DuckDB <c>PIVOT</c> with no <c>IN</c> list takes its values from the rows, so its
    /// names are known only when <paramref name="inputEmpty"/> says there were none: then it has
    /// only its grouping columns.
    /// </para>
    /// </summary>
    public static async Task<List<string>?> DeclaredColumnsAsync(
        IReadOnlyList<string> sourceColumns, AstNode tableOperator, IExecutionContext context, bool inputEmpty = false)
    {
        static bool Names(string column, string target) =>
            column.Equals(target, StringComparison.OrdinalIgnoreCase)
            || column.EndsWith("." + target, StringComparison.OrdinalIgnoreCase);
        static string CleanName(string c) => c.Contains('.') ? c.Split('.').Last() : c;

        switch (tableOperator)
        {
            case PivotClause pivot:
                {
                    var names = sourceColumns
                        .Where(c => !Names(c, pivot.PivotColumn) && !Names(c, pivot.AggregateColumn)).ToList();
                    foreach (var value in pivot.PivotValues)
                        names.Add((await PivotValueAsync(value, context))?.ToString() ?? "NULL");
                    return names;
                }
            case DuckPivotClause duck:
                {
                    if (duck.InValues == null && !inputEmpty) return null;
                    var aggregateColumns = duck.Aggregates.Where(a => a.Column != null && a.Column != "*").Select(a => a.Column!).ToList();
                    var grouping = duck.GroupByColumns ?? sourceColumns
                        .Where(c => !duck.OnColumns.Any(on => Names(c, on)) && !aggregateColumns.Any(ac => Names(c, ac)))
                        .ToList();
                    var names = grouping.Select(CleanName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    foreach (var value in duck.InValues ?? new List<Expression>())
                    {
                        var comboName = (await PivotValueAsync(value, context))?.ToString() ?? "NULL";
                        foreach (var aggregate in duck.Aggregates)
                            names.Add(duck.Aggregates.Count > 1
                                ? $"{comboName}_{aggregate.Alias ?? aggregate.Function.ToLowerInvariant()}"
                                : comboName);
                    }
                    return names;
                }
            case UnpivotClause unpivot:
                {
                    var names = unpivot.AllColumnsExcept
                        ? sourceColumns.Where(c => (unpivot.ExcludeColumns ?? new List<string>()).Any(e => Names(c, e))).ToList()
                        : sourceColumns.Where(c => !unpivot.UnpivotColumns.Any(u => Names(c, u))).ToList();
                    names.Add(unpivot.NameColumn);
                    names.Add(unpivot.ValueColumn);
                    return names;
                }
            case MatchRecognizeClause matchRecognize:
                return MatchRecognizeEngine.DeclaredColumns(sourceColumns, matchRecognize);
            default:
                return null;
        }
    }

    /// <summary>A pivot value as the pivot reads it: a bare word is the value by name.</summary>
    private static async Task<object?> PivotValueAsync(Expression value, IExecutionContext context) =>
        value is IdentifierExpression id && !id.Name.StartsWith('@')
            ? id.Name
            : await context.EvaluateValue(value, new Row());

    private bool IsMatch(string fullColName, string targetColName)
    {
        if (fullColName.Equals(targetColName, StringComparison.OrdinalIgnoreCase)) return true;
        if (fullColName.EndsWith("." + targetColName, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private object? FindValue(Row row, string colName)
    {
        if (row.Columns.TryGetValue(colName, out var val)) return val;
        var match = row.Columns.Keys.FirstOrDefault(k => k.EndsWith("." + colName, StringComparison.OrdinalIgnoreCase));
        if (match != null) return row[match];
        return null;
    }
}

