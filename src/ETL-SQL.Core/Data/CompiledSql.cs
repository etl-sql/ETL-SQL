using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ETL_SQL.Core.Data;
/// <summary>
/// Represents a compiled SQL statement with its associated parameters.
/// </summary>
public record CompiledSql(string Sql, Dictionary<string, object?> Parameters)
{
    public static CompiledSql Empty => new CompiledSql(string.Empty, new Dictionary<string, object?>());

    /// <summary>
    /// Converts the parameterized SQL back to a raw string by escaping parameter values.
    /// Use only for data sources that do not support native parameters (e.g., FlatFiles).
    /// </summary>
    public string ToEscapedSql(string dialect = "MSSQL")
    {
        // Once for the whole text, so that a value with @p1 in it stays as it is.
        return System.Text.RegularExpressions.Regex.Replace(Sql, @"@\w+", name =>
            Parameters.TryGetValue(name.Value, out var value) ? EscapeValue(value, dialect) : name.Value,
            System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromSeconds(5));
    }

    private static string EscapeValue(object? val, string dialect)
    {
        if (val == null || val == DBNull.Value) return "NULL";
        if (val is string s) return Dialects.SqlDialectRegistry.GetDialect(dialect).WriteText(s);
        if (val is DateTimeOffset dto) return $"'{dto:yyyy-MM-dd HH:mm:ss.ffffff zzz}'";
        if (val is DateTime dt) return $"'{dt:yyyy-MM-dd HH:mm:ss.ffffff}'";
        if (val is DateOnly d) return $"'{d:yyyy-MM-dd}'";
        if (val is bool b)
        {
            if (dialect.Equals("POSTGRES", StringComparison.OrdinalIgnoreCase) || dialect.Equals("ORACLE", StringComparison.OrdinalIgnoreCase))
                return b ? "TRUE" : "FALSE";
            return b ? "1" : "0";
        }
        if (val is decimal dec) return dec.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return val.ToString() ?? "NULL";
    }
}
