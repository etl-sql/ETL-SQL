using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using ETL_SQL.Common;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Data;

namespace ETL_SQL.Core.Spill;

/// <summary>
/// One spilled value together with its type, so that reading it returns exactly what was written. Used where a column has
/// no single type: the JSON format, columns of mixed types, and packed rows that hold an unusual value.
/// </summary>
public sealed record SpillCell(string Type, JsonElement Value)
{
    private static readonly JsonSerializerOptions s_options = new()
    {
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    // A control character that no ordinary text starts with. Text that does is stored as a cell.
    private const char Mark = '\x1E';
    private const string TextPrefix = "\x1Ev:";

    /// <summary>The code of the error for a value that can't be stored on disk without changing it.</summary>
    public const string NotSupportedCode = "[SPILL_TYPE_NOT_SUPPORTED]";

    /// <summary>The value as text for a column of mixed types. Ordinary text is stored as it is.</summary>
    public static string ToText(object value) =>
        value is string text && !text.StartsWith(Mark) ? text : TextPrefix + ToJson(value);

    /// <summary>The value that <see cref="ToText"/> stored.</summary>
    public static object? FromText(string text) =>
        text.StartsWith(TextPrefix, StringComparison.Ordinal) ? FromJson(text[TextPrefix.Length..]) : text;

    public static string ToJson(object? value) => JsonSerializer.Serialize(Of(value), s_options);

    public static object? FromJson(string json) => Read(() =>
        (JsonSerializer.Deserialize<SpillCell>(json, s_options) ?? throw new JsonException()).ToValue());

    /// <summary>One row as a line of JSON.</summary>
    public static string RowToJson(IReadOnlyDictionary<string, object?> columns) =>
        JsonSerializer.Serialize(columns.ToDictionary(column => column.Key, column => Of(column.Value)), s_options);

    public static Dictionary<string, object?> RowFromJson(string line) => Read(() =>
        (JsonSerializer.Deserialize<Dictionary<string, SpillCell?>>(line, s_options) ?? throw new JsonException())
            .ToDictionary(cell => cell.Key, cell => (cell.Value ?? throw new JsonException()).ToValue()));

    private static T Read<T>(Func<T> read)
    {
        try
        {
            return read();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or ArgumentException or OverflowException)
        {
            // Do not include file contents or provider exception text in diagnostics.
            throw new ExecutionException("Unsupported or invalid JSON spill data. Rerun the statement or recreate the saved session.");
        }
    }

    private static SpillCell Of(object? value) => value switch
    {
        null or DBNull => Cell("null", null),
        string => Cell("string", value),
        bool => Cell("bool", value),
        decimal => Cell("decimal", value),
        double => Cell("double", value),
        float => Cell("float", value),
        byte => Cell("byte", value),
        sbyte => Cell("sbyte", value),
        short => Cell("short", value),
        ushort => Cell("ushort", value),
        int => Cell("int", value),
        uint => Cell("uint", value),
        long => Cell("long", value),
        ulong => Cell("ulong", value),
        char => Cell("char", value),
        // DateTime's binary representation retains its kind and ambiguous local-time bit.
        DateTime date => Cell("datetime", date.ToBinary()),
        DateTimeOffset => Cell("datetimeoffset", value),
        TimeSpan => Cell("timespan", value),
        DateOnly => Cell("dateonly", value),
        TimeOnly => Cell("timeonly", value),
        Guid => Cell("guid", value),
        byte[] => Cell("binary", value),
        JsonElement => Cell("json", value),
        MinMaxValue range => Cell("minmax", new[] { Of(range.Min), Of(range.Max) }),
        List<object?> list => Cell("list", list.Select(Of)),
        Array { Rank: 1 } array when ElementName(array.GetType().GetElementType()!) is { } element =>
            Cell(element + "[]", array.Cast<object?>().Select(Of)),
        IDictionary<string, object?> map => Cell("map", map.ToDictionary(entry => entry.Key, entry => Of(entry.Value))),
        ProtectedValue => Of(ProtectionBoundary.ForSpill(value)),
        _ => throw new ExecutionException(
            $"{NotSupportedCode} The statement needs more memory than it may use, and a value of type '{value.GetType().Name}' "
            + "can't be stored on disk without changing it. Use CAST to give the column a type such as VARCHAR.")
    };

    private object? ToValue() => Type switch
    {
        "null" when Value.ValueKind == JsonValueKind.Null => null,
        "string" => Value.GetString(),
        "bool" => Value.GetBoolean(),
        "decimal" => Value.GetDecimal(),
        "double" => Value.Deserialize<double>(s_options),
        "float" => Value.Deserialize<float>(s_options),
        "byte" => Value.GetByte(),
        "sbyte" => Value.GetSByte(),
        "short" => Value.GetInt16(),
        "ushort" => Value.GetUInt16(),
        "int" => Value.GetInt32(),
        "uint" => Value.GetUInt32(),
        "long" => Value.GetInt64(),
        "ulong" => Value.GetUInt64(),
        "char" => Value.Deserialize<char>(s_options),
        "datetime" => DateTime.FromBinary(Value.GetInt64()),
        "datetimeoffset" => Value.GetDateTimeOffset(),
        "timespan" => Value.Deserialize<TimeSpan>(s_options),
        "dateonly" => Value.Deserialize<DateOnly>(s_options),
        "timeonly" => Value.Deserialize<TimeOnly>(s_options),
        "guid" => Value.GetGuid(),
        "binary" => Value.GetBytesFromBase64(),
        "json" => Value,
        "minmax" when Items() is [var min, var max] => new MinMaxValue(min, max),
        "list" => new ListValue(Items()),
        "map" => (Value.Deserialize<Dictionary<string, SpillCell?>>(s_options) ?? throw new JsonException())
            .ToDictionary(cell => cell.Key, cell => (cell.Value ?? throw new JsonException()).ToValue()),
        _ when Type.EndsWith("[]", StringComparison.Ordinal) && s_elements.TryGetValue(Type[..^2], out var element) => ToArray(element),
        _ => throw new JsonException()
    };

    private List<object?> Items() => (Value.Deserialize<List<SpillCell?>>(s_options) ?? throw new JsonException())
        .Select(cell => (cell ?? throw new JsonException()).ToValue()).ToList();

    private Array ToArray(Type element)
    {
        var items = Items();
        var array = Array.CreateInstance(element, items.Count);
        ((ICollection)items).CopyTo(array, 0);
        return array;
    }

    // Arrays that a database can return, such as int[] from PostgreSQL.
    private static readonly Dictionary<string, Type> s_elements = new(StringComparer.Ordinal)
    {
        ["object"] = typeof(object),
        ["string"] = typeof(string),
        ["bool"] = typeof(bool),
        ["short"] = typeof(short),
        ["int"] = typeof(int),
        ["long"] = typeof(long),
        ["float"] = typeof(float),
        ["double"] = typeof(double),
        ["decimal"] = typeof(decimal),
        ["datetime"] = typeof(DateTime),
        ["datetimeoffset"] = typeof(DateTimeOffset),
        ["dateonly"] = typeof(DateOnly),
        ["timespan"] = typeof(TimeSpan),
        ["guid"] = typeof(Guid),
    };

    private static string? ElementName(Type element) =>
        s_elements.FirstOrDefault(entry => entry.Value == element).Key;

    private static SpillCell Cell(string type, object? value) => new(type, JsonSerializer.SerializeToElement(value, s_options));
}
