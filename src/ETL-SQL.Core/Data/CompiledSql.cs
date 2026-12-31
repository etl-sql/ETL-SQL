using System;
using System.Collections.Generic;
using System.Globalization;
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
    public string ToEscapedSql(Dialects.SqlDialect dialect)
    {
        // Once for the whole text, so that a value with @p1 in it stays as it is.
        return System.Text.RegularExpressions.Regex.Replace(Sql, @"@\w+", name =>
            Parameters.TryGetValue(name.Value, out var value) ? EscapeValue(value, dialect) : name.Value,
            System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromSeconds(5));
    }

    private static string EscapeValue(object? value, Dialects.SqlDialect dialect) => value switch
    {
        null or DBNull => "NULL",
        string text => dialect.WriteText(text),
        bool truth => dialect.WriteBoolean(truth, isResult: false) ?? (truth ? "1" : "0"),
        DateTimeOffset time => Quoted(time, "yyyy-MM-dd HH:mm:ss.ffffff zzz"),
        DateTime time => Quoted(time, "yyyy-MM-dd HH:mm:ss.ffffff"),
        DateOnly day => Quoted(day, "yyyy-MM-dd"),
        Guid or TimeSpan or TimeOnly => Quoted((IFormattable)value, null),
        byte[] bytes => "0x" + Convert.ToHexString(bytes),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "NULL"
    };

    private static string Quoted(IFormattable value, string? format) => $"'{value.ToString(format, CultureInfo.InvariantCulture)}'";
}
