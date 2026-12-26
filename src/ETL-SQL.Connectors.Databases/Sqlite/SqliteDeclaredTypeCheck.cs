using System;
using System.Globalization;
using System.Linq;
using ETL_SQL.Common;
using ETL_SQL.Core.Data;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace ETL_SQL.Connectors.Sqlite
{
    /// <summary>
    /// GitHub #350. SQLite's declared types are a preference: an INTEGER column can hold text or a fraction. This
    /// counts the values of one result that don't fit the declared type of their column, and gives one notice that names
    /// those columns. The values are not changed, and the notice never contains one. A connector doesn't know which
    /// columns a query uses, so the notice can name one that it doesn't.
    /// <para>Only types with one clear meaning are checked. Length, digits and the range of a small integer type are
    /// not, because SQLite ignores them for every table.</para>
    /// </summary>
    internal sealed class SqliteDeclaredTypeCheck
    {
        internal enum DeclaredKind { Unchecked, Integer, Float, Decimal, Boolean, Date, Time, Text }

        private enum Found { Text, Fraction, BeyondInteger, Number, Binary }

        private static readonly string[] FoundNames =
            ["text", "numbers with a fraction", "numbers beyond 64 bits", "numbers", "binary data"];

        private const int MaxColumns = 10;

        private readonly string? _tableName;
        private readonly string[] _names;
        private readonly string[] _declared;
        private readonly DeclaredKind[] _kinds;
        private readonly long[]?[] _found;
        private long _rows;

        private SqliteDeclaredTypeCheck(string? tableName, string[] names, string[] declared, DeclaredKind[] kinds)
        {
            _tableName = tableName;
            _names = names;
            _declared = declared;
            _kinds = kinds;
            _found = new long[]?[names.Length];
        }

        /// <summary>The check for the reader's current result, or null when no column has a type to check.</summary>
        public static SqliteDeclaredTypeCheck? For(SqliteDataReader reader, string? tableName)
        {
            if (reader.Handle is not { } statement) return null;

            // GetDataTypeName would give the type of the first value for a column without a declared type.
            var declared = Enumerable.Range(0, reader.FieldCount)
                .Select(i => raw.sqlite3_column_decltype(statement, i).utf8_to_string() ?? string.Empty)
                .ToArray();
            var kinds = declared.Select(KindOf).ToArray();
            return kinds.All(k => k == DeclaredKind.Unchecked)
                ? null
                : new SqliteDeclaredTypeCheck(tableName, declared.Select((_, i) => reader.GetName(i)).ToArray(), declared, kinds);
        }

        public void Check(int column, object? value)
        {
            var kind = _kinds[column];
            if (kind == DeclaredKind.Unchecked || value is null) return;
            if (Misfit(kind, value) is { } found)
                (_found[column] ??= new long[FoundNames.Length])[(int)found]++;
        }

        public void EndRow() => _rows++;

        public void Report(IExecutionContext? context)
        {
            if (context == null || _found.All(f => f == null)) return;

            var columns = Enumerable.Range(0, _names.Length).Where(i => _found[i] != null).ToList();
            var parts = columns.Take(MaxColumns).Select(i =>
                $"{_names[i]} ({_declared[i]}) has "
                + string.Join(", ", _found[i]!.Select((n, k) => (n, k)).Where(f => f.n > 0).Select(f => $"{FoundNames[f.k]} ({f.n})")));
            var more = columns.Count > MaxColumns ? $"; and {columns.Count - MaxColumns} more columns" : string.Empty;
            var fraction = columns.Any(i => _found[i]![(int)Found.Fraction] > 0) ? " An INT column or CAST drops a fraction." : string.Empty;

            context.LogOncePerStatement(
                $"sqlite-type:{_tableName ?? string.Join(",", _names)}",
                $"SQLITE_TYPE_MISMATCH: {(_tableName == null ? "The result" : $"Table {_tableName}")} holds values that don't fit their column. "
                + $"In {_rows} row(s) read: {string.Join("; ", parts)}{more}. The values are kept as they are. "
                + "Use TRY_CAST or CAST before you compare or write them." + fraction);
        }

        /// <summary>What a declared type promises about its values. A type that has no meaning in ETL-SQL is not checked.</summary>
        internal static DeclaredKind KindOf(string declaredType)
        {
            // By whole words, such as DOUBLE PRECISION or UNSIGNED BIG INT. SQLite's own rule would make POINT an
            // integer, because it contains INT.
            var end = declaredType.IndexOf('(');
            foreach (var word in (end < 0 ? declaredType : declaredType[..end]).Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (TypeCatalog.Find(word) is { } type) return KindOf(type.ValueType);
                switch (word.ToUpperInvariant())
                {
                    // Names that SQLite tables use and ETL-SQL doesn't have.
                    case "MEDIUMINT" or "INT2" or "INT4" or "INT8": return DeclaredKind.Integer;
                    case "CLOB" or "CHARACTER": return DeclaredKind.Text;
                }
            }
            return DeclaredKind.Unchecked;
        }

        private static DeclaredKind KindOf(Type valueType)
        {
            if (valueType == typeof(byte) || valueType == typeof(short) || valueType == typeof(int) || valueType == typeof(long))
                return DeclaredKind.Integer;
            if (valueType == typeof(float) || valueType == typeof(double)) return DeclaredKind.Float;
            if (valueType == typeof(decimal)) return DeclaredKind.Decimal;
            if (valueType == typeof(bool)) return DeclaredKind.Boolean;
            if (valueType == typeof(DateOnly) || valueType == typeof(DateTime) || valueType == typeof(DateTimeOffset)) return DeclaredKind.Date;
            if (valueType == typeof(TimeSpan)) return DeclaredKind.Time;
            return valueType == typeof(string) ? DeclaredKind.Text : DeclaredKind.Unchecked;
        }

        // The provider returns long, double, string or byte[], after SQLite has already turned text such as '5' in a
        // number column into a number.
        private static Found? Misfit(DeclaredKind kind, object value)
        {
            if (value is byte[]) return Found.Binary;
            return kind switch
            {
                DeclaredKind.Integer => value switch
                {
                    long => null,
                    double d => d == Math.Floor(d) ? Found.BeyondInteger : Found.Fraction,
                    _ => Found.Text
                },
                DeclaredKind.Float => value is string ? Found.Text : null,
                DeclaredKind.Decimal => value is string s && !NumberText.TryToDecimal(s, out _) ? Found.Text : null,
                DeclaredKind.Boolean => value switch
                {
                    0L or 1L => null,
                    string s => bool.TryParse(s, out _) ? null : Found.Text,
                    _ => Found.Number
                },
                DeclaredKind.Date => value is not string s ? Found.Number : IsDate(s) ? null : Found.Text,
                DeclaredKind.Time => value is not string s ? Found.Number : IsTime(s) ? null : Found.Text,
                _ => null
            };
        }

        // The usual ISO text first: the engine's own reading, which decides, tries many formats.
        private static bool IsDate(string text) =>
            DateTime.TryParseExact(text, IsoFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
            || EvaluationUtils.SafeTryParseDate(text, out _)
            || EvaluationUtils.SafeTryParseDateTimeOffset(text, out _);

        private static readonly string[] IsoFormats = ["yyyy-MM-dd", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm:ss.FFFFFFF"];

        private static bool IsTime(string text) =>
            TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out _) || IsDate(text);
    }
}
