using System;
using System.Collections;
using System.Globalization;
using ETL_SQL.Common;

namespace ETL_SQL.Core.Data;
/// <summary>
/// Registry for type conversion logic.
/// Replaces large switch statements for SQL type casting.
/// </summary>
public static class TypeConverter
{
    private static readonly Dictionary<string, Func<object, object?>> _converters = new(StringComparer.OrdinalIgnoreCase)
    {
        ["INT"] = v => (int)ToInteger(v, "INT", int.MinValue, int.MaxValue),
        ["INTEGER"] = v => (int)ToInteger(v, "INTEGER", int.MinValue, int.MaxValue),
        ["DECIMAL"] = v => { var d = NumberText.ToDecimal(v); return ((decimal.GetBits(d)[3] >> 16) & 0x7F) == 0 ? d * 1.0m : d; },
        // COMPAT_BREAK: 0.24 — MONEY kept each decimal (#462).
        ["MONEY"] = v => NumericResult.KeepPlace(Math.Round(NumberText.ToDecimal(v), 4, MidpointRounding.AwayFromZero)),
        ["NUMERIC"] = v => { var d = NumberText.ToDecimal(v); return ((decimal.GetBits(d)[3] >> 16) & 0x7F) == 0 ? d * 1.0m : d; },
        ["FLOAT"] = v => NumberText.ToDouble(v),
        ["DOUBLE"] = v => NumberText.ToDouble(v),
        ["BIT"] = v => Convert.ToBoolean(v),
        ["BOOLEAN"] = v => Convert.ToBoolean(v),
        ["BOOL"] = v => Convert.ToBoolean(v),
        ["TINYINT"] = v => (byte)ToInteger(v, "TINYINT", byte.MinValue, byte.MaxValue),
        ["SMALLINT"] = v => (short)ToInteger(v, "SMALLINT", short.MinValue, short.MaxValue),
        ["BIGINT"] = v => (long)ToInteger(v, "BIGINT", long.MinValue, long.MaxValue),
        ["REAL"] = v => NumberText.ToSingle(v),
        ["DATETIME"] = ConvertToDateTime,
        // COMPAT_BREAK: 0.24 — these two names had no rule, so CAST returned the value unchanged.
        ["DATETIME2"] = ConvertToDateTime,
        ["SMALLDATETIME"] = ConvertToDateTime,
        ["DATE"] = ConvertToDateOnly,
        ["TIMESTAMP"] = ConvertToDateTime,

        ["TIME"] = ConvertToTime,
        // COMPAT_BREAK: 0.24 — these three names had no rule, so CAST returned the value unchanged (#461).
        ["DATEONLY"] = ConvertToDateOnly,
        ["TIMESPAN"] = ConvertToTime,
        ["BYTEA"] = v => ConvertToBinary(v),
        ["STRING"] = v => ToInvariantText(v),
        ["VARCHAR"] = v => ToInvariantText(v),
        ["NVARCHAR"] = v => ToInvariantText(v),
        ["TEXT"] = v => ToInvariantText(v),
        ["NTEXT"] = v => ToInvariantText(v),
        ["CHAR"] = v => ToInvariantText(v),
        ["NCHAR"] = v => ToInvariantText(v),
        ["JSON"] = v =>
        {
            var s = v.ToString() ?? "";
            if (string.IsNullOrWhiteSpace(s)) return s;
            System.Text.Json.JsonDocument.Parse(s); // Validates JSON structure
            return s;
        },
        ["VARCHAR2"] = v => ToInvariantText(v),
        ["XML"] = v =>
        {
            var s = v.ToString() ?? "";
            if (string.IsNullOrWhiteSpace(s)) return s;
            System.Xml.Linq.XDocument.Parse(s); // Validates XML structure
            return s;
        },
        ["PATH"] = v => v.ToString(),
        ["ENCRYPTED"] = v => v.ToString(),
        ["GEOMETRY"] = v => v.ToString(),
        ["GEOGRAPHY"] = v => v.ToString(),
        ["HIERARCHYID"] = v => v.ToString(),
        ["VARBINARY"] = v => ConvertToBinary(v),
        ["BINARY"] = v => ConvertToBinary(v),
        ["IMAGE"] = v =>
        {
            if (v is byte[] b) return b;
            string s = v.ToString() ?? "";
            if (s.Contains("/") || s.Contains("\\") || s.Contains("."))
            {
                var lower = s.ToLowerInvariant();
                if (lower.EndsWith(".jpg") || lower.EndsWith(".jpeg") || lower.EndsWith(".png") || lower.EndsWith(".gif") || lower.EndsWith(".svg") || lower.EndsWith(".ico"))
                    return s;

                throw new ArgumentException("Invalid image extension. Supported types are: .jpg, .jpeg, .png, .gif, .svg, .ico");
            }
            try { return Convert.FromBase64String(s); } catch { return s; }
        },
        ["MINMAX"] = v => ConvertToMinMax(v),
        // COMPAT_BREAK: 0.20 — text assigned to a LIST is split into items instead of staying one value.
        ["LIST"] = v => ConvertToList(v),
        ["BLOB"] = v => ConvertToBinary(v),
        ["LOB"] = v => ConvertToBinary(v),
        ["UNIQUEIDENTIFIER"] = v => v is Guid g ? g : Guid.Parse(v.ToString() ?? Guid.Empty.ToString()),
        ["GUID"] = v => v is Guid g ? g : Guid.Parse(v.ToString() ?? Guid.Empty.ToString()),
        ["UUID"] = v => v is Guid g ? g : Guid.Parse(v.ToString() ?? Guid.Empty.ToString()),
        ["DATETIMEOFFSET"] = v => v is DateTimeOffset dto ? dto : (v is DateTime dt
            ? new DateTimeOffset(dt)
            : v is DateOnly dateOnly
            ? new DateTimeOffset(dateOnly.ToDateTime(TimeOnly.MinValue))
            : (!EvaluationUtils.HasTwoNumbers(v.ToString() ?? "") && EvaluationUtils.SafeTryParseDateTimeOffset(v.ToString() ?? "", out var parsed)
                ? parsed
                : throw new FormatException("The value is not a date."))),
        ["VECTOR"] = v => v.ToString(),
        ["SENSITIVE"] = v => v,
        ["SECRET"] = v => v,
        ["RELDATE"] = v => v?.ToString()
    };

    /// <summary>
    /// GitHub #233 (C1-a): the integer types' documented ranges (data-types.md: TINYINT 0..255,
    /// SMALLINT, INT and BIGINT their 1-, 2-, 4- and 8-byte ranges). The value is truncated toward zero
    /// first (expression-evaluation.md §15, CAST Truncation), then checked, so CAST(255.9 AS TINYINT) is
    /// 255 and CAST(256 AS TINYINT) is an error. A value outside the range is a conversion failure: CAST
    /// raises it, TRY_CAST returns NULL. The caller narrows the checked value to the type's own integer
    /// (#233, item 3): byte, short, int or long, so a typed output such as a Parquet schema sees the
    /// integer the script asked for. Arithmetic still widens to decimal (BinaryOperatorFactory), and
    /// keys normalize every integer width (CompoundKey), so results and comparisons are unchanged.
    /// </summary>
    private static decimal ToInteger(object value, string type, decimal min, decimal max)
    {
        // COMPAT_BREAK: 0.25 — a FLOAT becomes a decimal with 15 digits, so a whole number with 16 lost its last one (#636).
        var truncated = value is double wide && Math.Abs(wide) is >= 1e15 and < 1e28
            ? (decimal)(Int128)wide
            : Math.Truncate(NumberText.ToDecimal(value));
        // COMPAT_BREAK: 0.24 — an out-of-range value used to pass through unchanged.
        if (truncated < min || truncated > max)
            throw new OverflowException(
                $"The value is outside the {type} range "
                + $"{min.ToString(CultureInfo.InvariantCulture)} to {max.ToString(CultureInfo.InvariantCulture)}.");
        return truncated;
    }

    /// <summary>
    /// Converts the real value and keeps it protected: the wrapper's own text is the mask, which would replace
    /// the data. A separate method, because a lambda inside <see cref="Cast"/> would allocate its closure on every call.
    /// </summary>
    private static object? CastProtected(object value, string typeName) =>
        ProtectedValue.Lift(value, inner => Cast(inner!, typeName));

    /// <summary>Casts a value to the specified SQL type name.</summary>
    public static object? Cast(object value, string? typeName)
    {
        if (string.IsNullOrEmpty(typeName)) return value;
        if (value is ProtectedValue) return CastProtected(value, typeName);
        var parameterStart = typeName.IndexOf('(');
        var baseType = parameterStart < 0 ? typeName : typeName[..parameterStart].ToUpperInvariant();
        if (_converters.TryGetValue(baseType, out var converter))
        {
            try
            {
                var converted = converter(value);
                if (converted != null)
                {
                    if (parameterStart >= 0 && converted is decimal number) return DecimalLimits.Of(typeName).Apply(number, typeName);
                    if (parameterStart >= 0 && converted is string text && baseType is "CHAR" or "NCHAR" && LengthOf(typeName) is { } size)
                        return FixedLength(text, size);
                    if (baseType is "DATETIME" or "DATETIME2" or "DATETIMEOFFSET" or "TIMESTAMP" or "TIME" or "TIMESPAN" && typeName.Contains('('))
                    {
                        var idx = typeName.IndexOf('(');
                        var endIdx = typeName.IndexOf(')', idx);
                        if (endIdx > idx && int.TryParse(typeName.Substring(idx + 1, endIdx - idx - 1), out var precision))
                        {
                            if (precision is < 0 or > 7)
                                throw new ArgumentOutOfRangeException(nameof(typeName),
                                    "Temporal precision must be between 0 and 7.");
                            if (converted is DateTime dt)
                            {
                                long ticksPerUnit = (long)Math.Pow(10, 7 - precision);
                                long truncatedTicks = (dt.Ticks / ticksPerUnit) * ticksPerUnit;
                                return new DateTime(truncatedTicks, dt.Kind);
                            }
                            else if (converted is DateTimeOffset dto)
                            {
                                long ticksPerUnit = (long)Math.Pow(10, 7 - precision);
                                long truncatedTicks = (dto.Ticks / ticksPerUnit) * ticksPerUnit;
                                return new DateTimeOffset(truncatedTicks, dto.Offset);
                            }
                            else if (converted is TimeSpan time)
                            {
                                return new TimeSpan(time.Ticks - time.Ticks % (long)Math.Pow(10, 7 - precision));
                            }
                        }
                    }
                }
                return converted;
            }
            catch (Exception ex)
            {
                throw CastFailed(value, typeName, ex);
            }
        }
        return value;
    }

    /// <summary>
    /// CAST as a script writes it: text and binary values are cut to the length of the type, as in SQL Server and PostgreSQL.
    /// A column refuses such a value instead, so <see cref="Cast"/> does not cut it.
    /// </summary>
    // COMPAT_BREAK: 0.24.0 — CAST ignored the length, and returned the value unchanged for an unknown type (#375).
    public static object? CastExplicit(object value, string typeName)
    {
        RequireKnown(typeName);
        if (value is ProtectedValue) return CastProtectedExplicit(value, typeName);
        var converted = Cast(value, typeName);
        if (!typeName.Contains('(')) return converted;
        return converted switch
        {
            string text when LengthOf(typeName) is { } length => Characters.First(text, length),
            byte[] bytes when LengthOf(typeName) is { } length && bytes.Length > length => bytes[..length],
            int or long or short or byte when ETL_SQL.Data.IntegerConstraint.For(typeName) is { } limit => limit.Check(converted, typeName),
            _ => converted,
        };
    }

    // Separate, because a lambda in CastExplicit would allocate its closure on every call.
    private static object? CastProtectedExplicit(object value, string typeName) =>
        ProtectedValue.Lift(value, inner => CastExplicit(inner!, typeName));

    /// <summary>Refuses a type name that a script wrote and that the engine does not have.</summary>
    public static void RequireKnown(string? typeName)
    {
        if (string.IsNullOrWhiteSpace(typeName)) return;
        var length = typeName.IndexOf('(');
        var name = (length < 0 ? typeName : typeName[..length]).Trim();
        if (length >= 0 && (name.Equals("CHAR", StringComparison.OrdinalIgnoreCase) || name.Equals("NCHAR", StringComparison.OrdinalIgnoreCase))
            && LengthOf(typeName) is { } size)
            RequireFixedLength(size);
        if (_converters.ContainsKey(name) || TypeCatalog.Find(name) != null || TypeCatalog.IsUntyped(name)) return;
        throw new ETL_SQL.Core.Common.Exceptions.ExecutionException($"Unknown type '{typeName}'.");
    }

    /// <summary>
    /// The text of a CHAR(n): a shorter one gets spaces, and one that is too long by spaces only loses them. The caller
    /// cuts or refuses any other text that is too long, as for VARCHAR(n).
    /// </summary>
    // COMPAT_BREAK: 0.24 — CHAR(n) was the same as VARCHAR(n) (#463).
    private static string FixedLength(string text, int size)
    {
        RequireFixedLength(size);
        var length = Characters.Count(text);
        if (length < size) return text + new string(' ', size - length);
        return length > size && Characters.Count(ValueComparison.Comparable(text)) <= size ? Characters.First(text, size) : text;
    }

    /// <summary>The spaces of a CHAR(n) take memory in each value, so n has the maximum of SQL Server.</summary>
    private static void RequireFixedLength(int size)
    {
        if (size > 8000)
            throw new ETL_SQL.Core.Common.Exceptions.ExecutionException($"CHAR and NCHAR hold at most 8000 characters, not {size}. Use VARCHAR.");
    }

    /// <summary>The 3 of VARCHAR(3). Null for VARCHAR(MAX).</summary>
    private static int? LengthOf(string typeName)
    {
        var start = typeName.IndexOf('(');
        var end = typeName.IndexOf(')', start + 1);
        return end > start && int.TryParse(typeName.AsSpan(start + 1, end - start - 1), NumberStyles.None, CultureInfo.InvariantCulture, out var length)
            ? length : null;
    }

    /// <summary>The precision and scale of DECIMAL(p, s).</summary>
    private sealed record DecimalLimits(int Precision, int Scale)
    {
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DecimalLimits> s_byType = new();

        public static DecimalLimits Of(string typeName) => s_byType.GetOrAdd(typeName, static name =>
        {
            var parts = name[(name.IndexOf('(') + 1)..].TrimEnd(' ', ')').Split(',');
            var scale = 0;
            if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var precision) || precision < 1
                || parts.Length > 1 && !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out scale)
                || scale < 0 || scale > precision)
                throw new ArgumentException("The precision must be at least 1, and the scale between 0 and the precision.");
            return new DecimalLimits(precision, scale);
        });

        // Null when the limit always holds: a decimal never has more than 29 digits.
        private readonly decimal? _limit = Precision - Scale < 29 ? PowerOfTen(Precision - Scale) : null;

        // COMPAT_BREAK: 0.24.0 — precision and scale were ignored (#375).
        public decimal Apply(decimal value, string typeName)
        {
            var rounded = Scale >= 28 ? value : Math.Round(value, Scale, MidpointRounding.AwayFromZero);
            if (_limit is { } limit && Math.Abs(rounded) >= limit)
                throw new OverflowException($"The value has more than {Precision - Scale} digit(s) before the decimal point, which {typeName} cannot hold.");
            return rounded;
        }

        private static decimal PowerOfTen(int digits)
        {
            var result = 1m;
            for (var i = 0; i < digits; i++) result *= 10m;
            return result;
        }
    }

    /// <summary>
    /// The text a value becomes when cast to a string type. It never depends on the server's
    /// locale, so the same query returns the same text on every host: DATE values are ISO
    /// <c>yyyy-MM-dd</c>, DATETIME/TIMESTAMP values are <c>yyyy-MM-dd HH:mm:ss</c> (fractional
    /// seconds only when present, then the offset for a DATETIMEOFFSET), and numbers use
    /// invariant digits. Locale-aware text is FORMAT's job.
    /// </summary>
    public static string? ToInvariantText(object? value) => value switch
    {
        null => null,
        // A database NULL is NULL, not an empty string: `5 + NULL` concatenated to '5'.
        DBNull => null,
        string text => text,
        byte[] bytes => "0x" + Convert.ToHexStringLower(bytes),
        DateOnly dateOnly => dateOnly.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        // Its default text has no seconds.
        TimeOnly time => ToInvariantText(time.ToTimeSpan()),
        DateTime dateTime => FormatDateTime(dateTime),
        DateTimeOffset offset => FormatDateTime(offset.DateTime) + offset.ToString(" zzz", CultureInfo.InvariantCulture),
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => (ListValue.Of(value) ?? value).ToString()
    };

    // COMPAT_BREAK: 0.25 — the message showed the value, and so did the error inside it (#619)
    /// <summary>The error for a value that a type can't take. It says why, without the value.</summary>
    internal static Exception CastFailed(object? value, string? type, Exception reason)
    {
        if (reason is ETL_SQL.Core.Common.Exceptions.ExecutionException) return reason;
        // .NET quotes the value in the messages of its own conversions.
        var why = ETL_SQL.Core.Common.ErrorText.WithoutValues(reason.Message) == reason.Message ? reason.Message : "The value does not have the form of this type.";
        return new ETL_SQL.Core.Common.Exceptions.ExecutionException($"Failed to cast {KindOf(value)} value to type '{type}': {why}");
    }

    /// <summary>What an error message says instead of a value: "a DECIMAL".</summary>
    public static string KindOf(object? value)
    {
        var name = TypeCatalog.OfValue(value)?.Name ?? "unknown";
        return (name[0] is 'I' or 'u' ? "an " : "a ") + name;
    }

    /// <summary>A value that the script's author gave, such as an option, as an error message shows it: as the script writes it, never in the format of the server's locale.</summary>
    public static string MessageText(object? value) =>
        (value is IFormattable ? ToInvariantText(value) : value?.ToString()) ?? "";

    private static byte[] ConvertToBinary(object v)
    {
        if (v is byte[] b) return b;
        var s = v.ToString() ?? "";
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return Convert.FromHexString(s.AsSpan(2));
        return Convert.FromBase64String(s);
    }

    private static object ConvertToDateTime(object v) => v switch
    {
        DateTime dt => dt,
        DateOnly d => d.ToDateTime(TimeOnly.MinValue),
        DateTimeOffset dto => dto.DateTime,
        _ => ParseDate(v)
    };

    // COMPAT_BREAK: 0.24.0 — 2026-05 was the first of May, and 1-2 was a day of the current year (#399).
    private static DateTime ParseDate(object v) =>
        v.ToString() is { } text && !EvaluationUtils.HasTwoNumbers(text) && EvaluationUtils.SafeTryParseDate(text, out var date)
        ? date
        : throw new FormatException("The value is not a date.");

    private static object ConvertToDateOnly(object v) => v switch
    {
        DateOnly d => d,
        DateTime dt => DateOnly.FromDateTime(dt),
        DateTimeOffset dto => DateOnly.FromDateTime(dto.DateTime),
        _ => DateOnly.FromDateTime(ParseDate(v))
    };

    private static object ConvertToTime(object v)
    {
        switch (v)
        {
            case TimeSpan time: return time;
            case TimeOnly time: return time.ToTimeSpan();
            case DateOnly: return TimeSpan.Zero;
            case DateTime value: return value.TimeOfDay;
            case DateTimeOffset value: return value.TimeOfDay;
        }
        var text = ToInvariantText(v) ?? "";
        // COMPAT_BREAK: 0.24.0 — .NET reads '11' as 11 days (#394).
        if (!text.Contains(':')) throw new FormatException("The value is not a time. Write hours and minutes, such as 11:30.");
        // COMPAT_BREAK: 0.24 — .NET reads 24:00:00 as 24 days (#457). A longer time is written as 1.02:03:04.
        var hours = text.AsSpan().Trim().TrimStart('-');
        hours = hours[..hours.IndexOf(':')];
        if (int.TryParse(hours, NumberStyles.None, CultureInfo.InvariantCulture, out var count) && count > 23)
            throw new FormatException("The value is not a time. The hours must be below 24.");
        return TimeSpan.Parse(text, CultureInfo.InvariantCulture);
    }

    private static string FormatDateTime(DateTime value)
    {
        var text = value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        var fraction = value.Ticks % TimeSpan.TicksPerSecond;
        return fraction == 0 ? text : text + "." + fraction.ToString("D7", CultureInfo.InvariantCulture).TrimEnd('0');
    }

    /// <summary>Registers a custom type converter.</summary>
    public static void Register(string typeName, Func<object, object?> converter) => _converters[typeName] = converter;

    /// <summary>
    /// True when a converter is registered for the type's base name, so <see cref="Cast"/> will
    /// actually convert rather than return the value unchanged. Callers that treat a failed cast as
    /// a verdict — the <c>CASTABLE AS</c> quality rule — need this: an unrecognized type name is
    /// silently a no-op, which would make such a rule pass every row.
    /// </summary>
    public static bool IsRegistered(string? typeName) =>
        !string.IsNullOrWhiteSpace(typeName) && _converters.ContainsKey(typeName.Split('(')[0].Trim());

    private static MinMaxValue ConvertToMinMax(object value)
    {
        if (value is MinMaxValue mm) return mm;
        if (value is IList list && list.Count >= 2)
            return new MinMaxValue(list[0], list[1]);

        return new MinMaxValue(value, value);
    }

    /// <summary>
    /// A LIST written as text: a JSON array (what report controls send, and the only form whose
    /// items may contain commas), otherwise comma-separated items. A list stays as it is; any
    /// other value becomes a one-item list.
    /// </summary>
    private static List<object?> ConvertToList(object value)
    {
        if (ListValue.Of(value) is { } list) return list;
        if (value is IEnumerable items and not (string or byte[]))
            return new ListValue(items.Cast<object?>());

        var text = value as string;
        if (text is null) return new ListValue([value]);
        text = text.Trim();
        if (text.Length == 0) return new ListValue([]);

        if (text.StartsWith('[') && JsonArrayItems(text) is { } jsonItems)
            return new ListValue(jsonItems);

        return new ListValue(text.Split(',').Select(item => (object?)item.Trim()));
    }

    // The items of a JSON array literal, or null when the text is not one, so the caller reads it as
    // comma-separated text instead.
    private static List<object?>? JsonArrayItems(string text)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(text);
            return document.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array
                ? document.RootElement.EnumerateArray().Select(JsonItem).ToList()
                : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private static object? JsonItem(System.Text.Json.JsonElement item) => item.ValueKind switch
    {
        System.Text.Json.JsonValueKind.String => item.GetString(),
        System.Text.Json.JsonValueKind.Number => item.GetDecimal(),
        System.Text.Json.JsonValueKind.True => true,
        System.Text.Json.JsonValueKind.False => false,
        System.Text.Json.JsonValueKind.Null => null,
        _ => item.GetRawText()
    };
}
