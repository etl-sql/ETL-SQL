using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Data;
using Neo4j.Driver;

namespace ETL_SQL.Connectors.Neo4j;

/// <summary>
/// #636: how a value is stored in a property, and what a property is in ETL-SQL. A value that Neo4j can't hold is refused.
/// A property that ETL-SQL has no type for, such as a point, stays the driver's own value, so that it can go back as it is.
/// </summary>
internal static class Neo4jValues
{
    public static readonly IReadOnlyDictionary<string, TypeAnswer> Types = TypeAnswers.Of(
        ("BIT", new(TypeFit.Exact, "BOOLEAN")),
        ("TINYINT", new(TypeFit.Converted, "INTEGER")),
        ("SMALLINT", new(TypeFit.Converted, "INTEGER")),
        ("INT", new(TypeFit.Converted, "INTEGER")),
        ("BIGINT", new(TypeFit.Exact, "INTEGER")),
        ("DECIMAL", new(TypeFit.Checked, "INTEGER or FLOAT", "VARCHAR")),
        ("REAL", new(TypeFit.Converted, "FLOAT")),
        ("FLOAT", new(TypeFit.Exact, "FLOAT")),
        ("DATE", new(TypeFit.Exact, "DATE")),
        ("TIME", new(TypeFit.Exact, "LOCAL TIME")),
        ("DATETIME", new(TypeFit.Exact, "LOCAL DATETIME")),
        ("DATETIMEOFFSET", new(TypeFit.Exact, "ZONED DATETIME")),
        ("UNIQUEIDENTIFIER", new(TypeFit.Converted, "STRING")),
        ("VARCHAR", new(TypeFit.Exact, "STRING")),
        ("VARBINARY", new(TypeFit.Exact, "BYTES")));

    /// <summary>The value for a property.</summary>
    /// <param name="row">The place of the row in this write, from 1.</param>
    // COMPAT_BREAK: 0.25 — dates and times were stored as text, bytes as quoted base64, and a decimal was rounded (#636)
    public static object? ToProperty(object? value, string column, long row) => value switch
    {
        null or DBNull => null,
        string or bool or int or long or float or double or byte[] => value,
        TemporalValue or Point => value, // read from Neo4j
        short or byte or sbyte or uint or ushort => Convert.ToInt64(value, CultureInfo.InvariantCulture),
        ulong number => number <= long.MaxValue ? (long)number : throw NotStorable(column, row, value),
        decimal number => Number(number) ?? throw NotStorable(column, row, value),
        DateOnly date => new LocalDate(date),
        DateTime moment => new LocalDateTime(moment),
        DateTimeOffset moment => new ZonedDateTime(moment),
        TimeOnly time => new LocalTime(time),
        TimeSpan time => time >= TimeSpan.Zero && time < TimeSpan.FromDays(1) ? new LocalTime(time) : throw NotStorable(column, row, value),
        char or Guid or Enum => value.ToString(),
        JsonElement json => json.GetRawText(),
        Row or IDictionary => ToJson(value, column),
        IEnumerable items => new ListValue(items.Cast<object?>().Select(item => ToProperty(item, column, row))),
        _ => ToJson(value, column)
    };

    /// <summary>A query parameter. Unlike a property it can be a map, so that UNWIND can take it apart.</summary>
    public static object? ToParameter(object? value, string name) => value switch
    {
        IDictionary map => Entries(map).ToDictionary(entry => entry.Key, entry => ToParameter(entry.Value, name)),
        IEnumerable items and not (string or byte[]) => items.Cast<object?>().Select(item => ToParameter(item, name)).ToList(),
        _ => ToProperty(value, name, row: 1)
    };

    /// <summary>
    /// What a property is in ETL-SQL. Neo4j counts nanoseconds and ETL-SQL counts 100 of them, so a time that is more
    /// exact stays as it is. So does a duration, a time with an offset, or a point.
    /// </summary>
    public static object? FromProperty(object? value)
    {
        switch (value)
        {
            case LocalDate { Year: >= 1 and <= 9999 } date:
                return date.ToDateOnly();
            case LocalTime time when time.Nanosecond % 100 == 0:
                return new TimeSpan(0, time.Hour, time.Minute, time.Second) + TimeSpan.FromTicks(time.Nanosecond / 100);
            case LocalDateTime { Year: >= 1 and <= 9999 } moment when moment.Nanosecond % 100 == 0:
                return Moment(moment.Year, moment.Month, moment.Day, moment.Hour, moment.Minute, moment.Second, moment.Nanosecond);
            case ZonedDateTime moment:
                return Moment(moment) ?? value;
            case IList items and not byte[] when items.Cast<object?>().Any(item => item is TemporalValue):
                return new ListValue(items.Cast<object?>().Select(FromProperty));
            default:
                return value;
        }
    }

    /// <summary>A node, a map or a list as JSON.</summary>
    public static string ToJson(object value, string column)
    {
        try
        {
            return JsonSerializer.Serialize(JsonValue(value));
        }
        catch (Exception ex) when (ex is NotSupportedException or JsonException or ArgumentException)
        {
            throw new ExecutionException($"Neo4j property '{column}' contains a value that JSON can't hold.");
        }
    }

    private static object? JsonValue(object? value) => FromProperty(value) switch
    {
        null or DBNull => null,
        TemporalValue own => own.ToString(),
        Point point => double.IsNaN(point.Z)
            ? new { srid = point.SrId, x = point.X, y = point.Y }
            : new { srid = point.SrId, x = point.X, y = point.Y, z = point.Z },
        Enum name => name.ToString(),
        Row row => JsonValue(row.Columns),
        IDictionary<string, object?> map => map.ToDictionary(entry => entry.Key, entry => JsonValue(entry.Value)),
        IDictionary map => Entries(map).ToDictionary(entry => entry.Key, entry => JsonValue(entry.Value)),
        IEnumerable items and not (string or byte[]) => items.Cast<object?>().Select(JsonValue).ToList(),
        var plain => plain
    };

    private static IEnumerable<KeyValuePair<string, object?>> Entries(IDictionary map) =>
        map.Keys.Cast<object>().Select(key => KeyValuePair.Create($"{key}", map[key]));

    private static ExecutionException NotStorable(string column, long row, object value) => TypeAnswers.NotStorable("NEO4J", column, row, value, "VARCHAR");

    /// <summary>
    /// Neo4j has no decimal type. A whole number is an INTEGER, so that it keeps all its digits. Any other number is a
    /// FLOAT if that gives the same digits back.
    /// </summary>
    private static object? Number(decimal number)
    {
        if (number == decimal.Truncate(number) && number is >= long.MinValue and <= long.MaxValue) return decimal.ToInt64(number);
        var near = (double)number;
        return decimal.TryParse(near.ToString("R", CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out var back)
            && back == number ? near : null;
    }

    private static DateTime Moment(int year, int month, int day, int hour, int minute, int second, int nanosecond) =>
        new DateTime(year, month, day, hour, minute, second).AddTicks(nanosecond / 100);

    /// <summary>Null if ETL-SQL can't hold it. The name of a zone, such as Europe/Paris, is left out: the moment and its offset stay.</summary>
    private static DateTimeOffset? Moment(ZonedDateTime moment)
    {
        try
        {
            if (moment.Nanosecond % 100 != 0 || moment.Year is < 1 or > 9999) return null;
            var local = Moment(moment.Year, moment.Month, moment.Day, moment.Hour, moment.Minute, moment.Second, moment.Nanosecond);
            return new DateTimeOffset(local, TimeSpan.FromSeconds(moment.OffsetSeconds));
        }
        // The offset has seconds or is over 14 hours, the moment is outside the years 1 to 9999 in UTC, or this computer doesn't know the zone.
        catch (Exception ex) when (ex is ArgumentException or TimeZoneNotFoundException)
        {
            return null;
        }
    }
}
