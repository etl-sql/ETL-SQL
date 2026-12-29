using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using ETL_SQL.Core;
using ETL_SQL.Data;

namespace ETL_SQL.SqlLogicTests;

/// <summary>Where a file comes from, and so which result format it uses.</summary>
public enum SltSource { Own, Sqlite, DuckDb, DataFusion }

/// <summary>
/// Compares a result with the format of DuckDB or DataFusion (#480). They print a row on a line, DuckDB with tabs and
/// DataFusion with spaces between the columns. Only the imported files use this. Our own files stay strict.
/// </summary>
internal static class SltImportedFormat
{
    /// <summary>
    /// Null when the rows are equal, or what is wrong. When the query has an ORDER BY, only a row with a NULL may have
    /// another place than in the file: DuckDB and DataFusion put NULL at the other end.
    /// </summary>
    public static string? Compare(SltSource source, SltRecord record, DataTable actual, bool hasOrder)
    {
        var width = actual.ColumnNames.Count;
        if (!string.IsNullOrEmpty(record.ColumnTypes) && record.ColumnTypes.Length != width)
            return $"The query returns {width} column(s), but the record has {record.ColumnTypes.Length} result code(s).";

        var lines = (record.ExpectedResult ?? "").Split('\n').Select(line => line.TrimEnd('\r')).Where(line => line.Length > 0).ToList();
        var rows = actual.Rows.Select(row => Enumerable.Range(0, width).Select(c => row[c]).ToArray()).ToList();
        // The code of a DataFusion column is its type. DuckDB files use any code for any type.
        if (source == SltSource.DataFusion && record.ColumnTypes is { } codes)
            foreach (var row in rows)
                for (var c = 0; c < width; c++)
                    if (codes[c] is 'I' or 'R' && row[c] is string text)
                        return $"Column {c + 1} has result code {codes[c]}, but holds the text '{text}'.";

        // DuckDB also accepts one value on each line.
        if (source == SltSource.DuckDb && width > 1 && lines.Count == rows.Count * width && !lines.Any(line => line.Contains('\t')))
            lines = lines.Chunk(width).Select(values => string.Join('\t', values)).ToList();
        if (record.SortMode == SltSortMode.ValueSort)
        {
            lines = lines.SelectMany(line => line.Split(source == SltSource.DuckDb ? '\t' : ' ')).ToList();
            rows = rows.SelectMany(row => row.Select(value => new[] { value })).ToList();
        }
        if (lines.Count != rows.Count) return $"Expected {lines.Count} row(s), got {rows.Count}.";

        var first = Enumerable.Range(0, rows.Count).FirstOrDefault(i => !IsRow(source, lines[i], rows[i]), -1);
        if (first < 0) return null;
        var difference = $"Row {first + 1}: expected '{lines[first]}', got '{string.Join('\t', rows[first].Select(value => Print(source, value)))}'.";
        var left = new List<string>(lines);
        var rowsOfLines = new Dictionary<string, object?[]>();
        foreach (var row in rows)
        {
            var match = left.FindIndex(line => IsRow(source, line, row));
            if (match < 0) return difference;
            rowsOfLines[left[match]] = row;
            left.RemoveAt(match);
        }
        if (!hasOrder || record.SortMode is not (SltSortMode.None or SltSortMode.NoSort)) return null;

        var expected = lines.Where(line => !HasNull(rowsOfLines[line])).ToList();
        var ordered = rows.Where(row => !HasNull(row)).ToList();
        return expected.Zip(ordered).All(pair => IsRow(source, pair.First, pair.Second)) ? null : difference;

        static bool HasNull(object?[] row) => row.Any(value => value is null or DBNull);
    }

    private static bool IsRow(SltSource source, string line, object?[] row)
    {
        if (source == SltSource.DuckDb)
        {
            var cells = row.Length == 1 ? [line] : line.Split('\t');
            return cells.Length == row.Length && cells.Zip(row).All(pair => IsValue(source, pair.First, pair.Second));
        }
        // A text can hold spaces too, so each value takes as many words as it has.
        var words = Words(line);
        var next = 0;
        foreach (var value in row)
        {
            var count = Math.Max(1, Words(Print(source, value)).Length);
            if (next + count > words.Length || !IsValue(source, string.Join(' ', words[next..(next + count)]), value)) return false;
            next += count;
        }
        return next == words.Length;
    }

    private static string[] Words(string text) => text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    private static bool IsValue(SltSource source, string expected, object? value)
    {
        var culture = CultureInfo.InvariantCulture;
        var printed = Print(source, value);
        if (expected == printed) return true;
        switch (value)
        {
            case null or DBNull: return false;
            case string: return source == SltSource.DataFusion && expected == string.Join(' ', Words(printed));
            case bool flag: return expected == (flag ? "1" : "0");
            case DateTime time: return DateTime.TryParse(expected, culture, DateTimeStyles.None, out var other) && other == time;
            case DateOnly day: return DateOnly.TryParse(expected, culture, out var otherDay) && otherDay == day;
            case byte or sbyte or short or ushort or int or uint or long or ulong or decimal:
                if (decimal.TryParse(expected, NumberStyles.Float, culture, out var exact))
                {
                    var number = Convert.ToDecimal(value, culture);
                    // The file may hold a double, which has 15 to 17 digits. A whole number has to be equal.
                    return number == exact || LastDigit(expected) is { } digit && Math.Abs(number - exact) <= Math.Max(digit, Math.Abs(exact) * 1e-15m);
                }
                return false;
            case double or float:
                if (!double.TryParse(expected, NumberStyles.Float, culture, out var near)) return false;
                var real = Convert.ToDouble(value, culture);
                return real.Equals(near) || LastDigit(expected) is { } last && Math.Abs(real - near) <= (double)last || Math.Abs(real - near) <= Math.Max(Math.Abs(real), Math.Abs(near)) * (value is float ? 1e-6 : 1e-9);
            default: return false;
        }
    }

    /// <summary>The size of the last digit that the file prints, or null when it prints fewer than 6 digits after the point.</summary>
    private static decimal? LastDigit(string expected)
    {
        var point = expected.IndexOf('.');
        var digits = expected.Length - point - 1;
        if (point < 0 || digits is < 6 or > 27 || expected.Contains('e', StringComparison.OrdinalIgnoreCase)) return null;
        var size = 1m;
        while (digits-- > 0) size /= 10;
        return size;
    }

    private static string Print(SltSource source, object? value) => value switch
    {
        null or DBNull => "NULL",
        "" => "(empty)",
        bool flag => flag ? "true" : "false",
        DateTime time => time.ToString(source == SltSource.DataFusion ? "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF" : "yyyy-MM-dd HH:mm:ss.FFFFFF", CultureInfo.InvariantCulture),
        DateOnly day => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        _ => ETL_SQL.Core.Data.TypeConverter.ToInvariantText(value) ?? "NULL"
    };
}
