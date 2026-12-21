using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;

namespace ETL_SQL.Reporting.Builders;

/// <summary>Builds the renderer-neutral pivot payload consumed by the browser matrix table.</summary>
internal static class MatrixPivotBuilder
{
    private const string Separator = "\u001F";

    public static string Build(VisualManifest visual)
    {
        var rowColumns = Roles(visual, "row", "row1", "row2", "row3");
        var columnColumns = Roles(visual, "col", "col1", "columns", "col2", "col3");
        var valueColumns = Roles(visual, "value", "value2", "value3", "value4", "value5")
            .Select(column => (Column: column, Index: ColumnIndex(visual, column)))
            .ToList();

        // Only fall back to positional columns when the author did not declare explicit roles.
        // A group-summary MATRIX with `MAPPINGS (ROW = Category, VALUE = Price)` intentionally
        // omits COL and must aggregate into a single summary column rather than pivoting on an
        // unrelated positional column (which could even duplicate ROW).
        var hasExplicitRoles = rowColumns.Count > 0 || columnColumns.Count > 0 || valueColumns.Count > 0;
        if (rowColumns.Count == 0 && visual.Columns.Count > 0) rowColumns.Add(visual.Columns[0]);
        if (!hasExplicitRoles && columnColumns.Count == 0 && visual.Columns.Count > 1) columnColumns.Add(visual.Columns[1]);
        if (valueColumns.Count == 0 && visual.Columns.Count > 2)
            valueColumns.Add((visual.Columns[2], 2));

        var valueCount = Math.Max(1, valueColumns.Count);
        var aggregate = (visual.Options.GetValueOrDefault("AGGREGATE") ?? "SUM").ToUpperInvariant();
        var rowIndices = rowColumns.Select(column => ColumnIndex(visual, column)).ToList();
        var columnIndices = columnColumns.Select(column => ColumnIndex(visual, column)).ToList();
        var groups = new Dictionary<string, Dictionary<string, List<string>[]>>(StringComparer.Ordinal);
        var rowOrder = new List<string>();
        var columnOrder = new List<string>();
        var seenColumns = new HashSet<string>(StringComparer.Ordinal);

        foreach (var row in visual.Rows)
        {
            var rowKey = string.Join(Separator, rowIndices.Select(index => Cell(row, index)));
            var columnKey = string.Join(Separator, columnIndices.Select(index => Cell(row, index)));
            if (!groups.TryGetValue(rowKey, out var rowGroup))
            {
                rowGroup = new Dictionary<string, List<string>[]>(StringComparer.Ordinal);
                groups[rowKey] = rowGroup;
                rowOrder.Add(rowKey);
            }
            if (!rowGroup.TryGetValue(columnKey, out var measures))
            {
                measures = Enumerable.Range(0, valueCount).Select(_ => new List<string>()).ToArray();
                rowGroup[columnKey] = measures;
            }
            if (seenColumns.Add(columnKey)) columnOrder.Add(columnKey);
            for (var index = 0; index < valueColumns.Count; index++)
                measures[index].Add(Cell(row, valueColumns[index].Index));
        }

        var columnKeys = ((visual.Options.GetValueOrDefault("AXIS_SORT") ?? "ALPHA")
                .Equals("DESC", StringComparison.OrdinalIgnoreCase)
            ? columnOrder.OrderByDescending(key => groups.Values.Sum(group =>
                group.TryGetValue(key, out var values) ? values[0].Sum(AsDouble) : 0d))
            : columnOrder.OrderBy(key => key, StringComparer.OrdinalIgnoreCase)).ToList();
        var columnParts = columnColumns.Count == 0
            ? new List<List<string>> { new() { valueColumns.Count == 1 ? valueColumns[0].Column : aggregate } }
            : columnKeys.Select(key => key.Split(Separator).ToList()).ToList();
        var rows = rowOrder.Select(rowKey => rowKey.Split(Separator).Cast<string?>()
            .Concat(columnKeys.SelectMany(key => Enumerable.Range(0, valueCount).Select(index =>
                Aggregate(groups[rowKey].GetValueOrDefault(key)?.ElementAtOrDefault(index), aggregate))))
            .ToList()).ToList();

        var colTotalOpt = visual.Options.GetValueOrDefault("COLUMN_TOTAL");
        var grandTotalOpt = visual.Options.GetValueOrDefault("GRAND_TOTAL");
        var rowTotalOpt = visual.Options.GetValueOrDefault("ROW_TOTAL");

        bool columnTotalsEnabled = IsOn(colTotalOpt) || (IsOn(grandTotalOpt) && !IsOff(colTotalOpt));
        bool rowTotalsEnabled = IsOn(rowTotalOpt);
        var defaultExpand = (visual.Options.GetValueOrDefault("DEFAULT_EXPAND") ?? "ALL").ToUpperInvariant();

        List<string?>? grandTotals = null;
        if (columnTotalsEnabled)
        {
            grandTotals = Enumerable.Repeat<string?>(null, rowColumns.Count)
                .Concat(columnKeys.SelectMany(key => Enumerable.Range(0, valueCount).Select(index =>
                    Aggregate(groups.Values.SelectMany(group =>
                        group.TryGetValue(key, out var values) && index < values.Length
                            ? values[index]
                            : []).ToList(), aggregate))))
                .ToList();
        }

        var isDataBar = visual.Options.ContainsKey("mapping:value:data_bar") ||
                        IsOn(visual.Options.GetValueOrDefault("DATA_BAR")) ||
                        IsOn(visual.Options.GetValueOrDefault("DATA_BARS"));
        var dataBarColor = visual.Options.GetValueOrDefault("mapping:value:data_bar_color") ??
                           visual.Options.GetValueOrDefault("DATA_BAR_COLOR") ?? "#4472C4";
        double dataBarMin = 0d;
        double dataBarMax = 0d;
        if (isDataBar)
        {
            double minVal = double.MaxValue;
            double maxVal = double.MinValue;
            bool hasVal = false;
            foreach (var r in rows)
            {
                for (int i = rowColumns.Count; i < r.Count; i++)
                {
                    if (r[i] != null && double.TryParse(r[i], NumberStyles.Any, CultureInfo.InvariantCulture, out var d))
                    {
                        if (d < minVal) minVal = d;
                        if (d > maxVal) maxVal = d;
                        hasVal = true;
                    }
                }
            }
            if (hasVal)
            {
                dataBarMin = minVal < 0 ? minVal : 0d;
                dataBarMax = maxVal;
            }
        }

        var formattingRules = visual.FormattingRules?.Select(r => new
        {
            condition = r.Condition,
            color = r.Color,
            fontColor = r.FontColor
        }).ToList() ?? [];

        return JsonSerializer.Serialize(new
        {
            __matrix = true,
            rowHeaders = rowColumns,
            colHeaders = columnColumns,
            colParts = columnParts,
            aggregate,
            rows,
            grandTotals,
            valueHeaders = valueCount > 1 ? valueColumns.Select(value => value.Column).ToArray() : null,
            subtotalsEnabled = IsOn(visual.Options.GetValueOrDefault("SUBTOTALS")),
            columnTotalsEnabled,
            rowTotalsEnabled,
            defaultExpand,
            dataBar = isDataBar,
            dataBarColor,
            dataBarMin,
            dataBarMax,
            formattingRules
        });
    }

    private static List<string> Roles(VisualManifest visual, params string[] roles) => roles
        .Select(role => visual.Options.GetValueOrDefault("mapping:" + role))
        .Where(column => !string.IsNullOrWhiteSpace(column))
        .Select(column => column!)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();

    private static int ColumnIndex(VisualManifest visual, string column) =>
        visual.Columns.FindIndex(candidate => candidate.Equals(column, StringComparison.OrdinalIgnoreCase));

    private static string Cell(IReadOnlyList<string?> row, int index) =>
        index >= 0 && index < row.Count ? row[index] ?? string.Empty : string.Empty;

    /// <summary>A cell as a number for ordering; text that is not a number counts as 0.</summary>
    private static double AsDouble(string? value) =>
        double.TryParse(value, NumberStyles.Any, CultureInfo.InvariantCulture, out var result) ? result : 0d;

    /// <summary>
    /// Aggregates a group's cells. When every number fits <see cref="decimal"/>, the result is exact
    /// and printed with every digit (G29), as TABLE grand totals are, so 1,234,567.50 is not cut to
    /// six significant digits. A number outside decimal's range, or a sum that overflows it, is
    /// aggregated in double instead of being read as 0. Text that is not a number counts as 0.
    /// </summary>
    private static string? Aggregate(IReadOnlyCollection<string>? cells, string aggregate)
    {
        if (cells is null || cells.Count == 0) return null;
        if (aggregate == "COUNT") return cells.Count.ToString(CultureInfo.InvariantCulture);

        if (!TryDecimals(cells, out var decimals)) return AggregateDoubles(cells, aggregate);
        try
        {
            return (aggregate switch
            {
                "AVG" => decimals.Sum() / decimals.Count,
                "MIN" => decimals.Min(),
                "MAX" => decimals.Max(),
                _ => decimals.Sum()
            }).ToString("G29", CultureInfo.InvariantCulture);
        }
        catch (OverflowException)
        {
            // Every number fits decimal but their sum does not.
            return AggregateDoubles(cells, aggregate);
        }
    }

    private static string AggregateDoubles(IReadOnlyCollection<string> cells, string aggregate)
    {
        var doubles = cells.Select(AsDouble).ToList();
        return (aggregate switch
        {
            "AVG" => doubles.Average(),
            "MIN" => doubles.Min(),
            "MAX" => doubles.Max(),
            _ => doubles.Sum()
        }).ToString("R", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Combines pivoted cells the way the browser matrix does for its row totals, subtotal rows and
    /// displayed cells (<c>aggregateNumbers</c> in <c>rt-matrix.ts</c>): only numeric cells count,
    /// COUNT adds the counts, and the result is rounded to six decimals. Returns null when no cell is
    /// a number, where the browser leaves the cell empty.
    /// </summary>
    internal static string? CombineCells(IEnumerable<string?> cells, string aggregate)
    {
        var numbers = cells
            .Where(cell => double.TryParse(cell, NumberStyles.Any, CultureInfo.InvariantCulture, out _))
            .Select(cell => cell!)
            .ToList();
        var combined = Aggregate(numbers, aggregate.ToUpperInvariant() == "COUNT" ? "SUM" : aggregate.ToUpperInvariant());
        return combined is not null && decimal.TryParse(combined, NumberStyles.Any, CultureInfo.InvariantCulture, out var exact)
            ? Math.Round(exact, 6, MidpointRounding.AwayFromZero).ToString("G29", CultureInfo.InvariantCulture)
            : combined;
    }

    private static bool TryDecimals(IEnumerable<string> cells, out List<decimal> decimals)
    {
        decimals = new List<decimal>();
        foreach (var cell in cells)
        {
            if (decimal.TryParse(cell, NumberStyles.Any, CultureInfo.InvariantCulture, out var value))
                decimals.Add(value);
            else if (double.TryParse(cell, NumberStyles.Any, CultureInfo.InvariantCulture, out _))
                return false; // A number decimal cannot hold.
            else
                decimals.Add(0m);
        }
        return true;
    }

    private static bool IsOn(string? value) =>
        value?.Equals("ON", StringComparison.OrdinalIgnoreCase) == true ||
        value?.Equals("TRUE", StringComparison.OrdinalIgnoreCase) == true;

    private static bool IsOff(string? value) =>
        value?.Equals("OFF", StringComparison.OrdinalIgnoreCase) == true ||
        value?.Equals("FALSE", StringComparison.OrdinalIgnoreCase) == true;
}
