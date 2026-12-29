using System;
using System.Globalization;

namespace ETL_SQL.Core.Data;

/// <summary>
/// The rules for when two values of the type catalog count as the same, for the types whose values can't be compared as
/// they are held (docs/architecture/decisions/type-catalog.md). <c>=</c>, <c>ORDER BY</c> and the keys of <c>GROUP BY</c>,
/// <c>JOIN</c> and <c>DISTINCT</c> all ask here, so that they agree.
/// </summary>
public static class ValueComparison
{
    /// <summary>
    /// The part of a text that counts when it is compared. Spaces at the end don't, so that a CHAR(4) 'ab  ' equals 'ab'
    /// (#463). Spaces at the start, tabs and line ends do.
    /// </summary>
    // COMPAT_BREAK: 0.24 — '=' and joins used to count spaces at the end; GROUP BY ignored white space on both sides.
    public static string Comparable(string text) => text.Length > 0 && text[^1] == ' ' ? text.TrimEnd(' ') : text;

    /// <inheritdoc cref="Comparable(string)"/>
    public static ReadOnlySpan<byte> Comparable(ReadOnlySpan<byte> utf8) => utf8.TrimEnd((byte)' ');

    /// <summary>The value as a key of its own type: a text without its spaces at the end.</summary>
    public static object? ComparableKey(object? value) => value is string text ? Comparable(text) : value;

    /// <summary>Compares two texts without their spaces at the end.</summary>
    public static int CompareText(string? left, string? right, bool caseSensitive) =>
        left.AsSpan().TrimEnd(' ').CompareTo(right.AsSpan().TrimEnd(' '), caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);

    /// <summary>True when two texts are the same without their spaces at the end.</summary>
    public static bool TextEquals(string? left, string? right, bool caseSensitive) =>
        left.AsSpan().TrimEnd(' ').Equals(right.AsSpan().TrimEnd(' '), caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);

    // Decimal has 28 decimal places. A FLOAT below this loses some of its 15 digits there, and far below it becomes 0.
    private const double SmallestExact = 1e-13;
    private const double LargestDecimal = 7.9228162514264e28;

    /// <summary>
    /// The decimal that a FLOAT is compared as. False when decimal can't hold it: a very small or very large value, an
    /// infinity or NaN. Such a value is compared as a FLOAT.
    /// </summary>
    public static bool TryToDecimal(double value, out decimal number)
    {
        number = 0m;
        var size = Math.Abs(value);
        if (size == 0d) return true;
        if (!(size < LargestDecimal)) return false;
        number = (decimal)value;
        return size >= SmallestExact || Math.Abs((double)number - value) <= size * 1e-14;
    }

    /// <summary>
    /// The decimal that a REAL is compared as. It has 7 digits, so that a REAL 0.1 equals 0.1, and not
    /// 0.100000001490116.
    /// </summary>
    public static bool TryToDecimal(float value, out decimal number)
    {
        number = 0m;
        var size = Math.Abs(value);
        if (size == 0f) return true;
        if (!(size < LargestDecimal)) return false;
        number = (decimal)value;
        return size >= 1e-21f || Math.Abs((double)number - value) <= size * 1e-6;
    }

    /// <summary>True for a FLOAT or REAL that decimal can't hold. NaN is not a number, so it is not one of them.</summary>
    public static bool IsBeyondDecimal(object? value) => value switch
    {
        double number => !double.IsNaN(number) && !TryToDecimal(number, out _),
        float number => !float.IsNaN(number) && !TryToDecimal(number, out _),
        _ => false
    };

    /// <summary>
    /// Compares two numbers as FLOAT when decimal can't hold one of them. False when neither needs it, or when one of
    /// them is not a number.
    /// </summary>
    public static bool TryCompareBeyondDecimal(object? left, object? right, out int order)
    {
        order = 0;
        if (left is not (double or float) && right is not (double or float)) return false;
        if (!IsBeyondDecimal(left) && !IsBeyondDecimal(right)) return false;
        if (!TryToDouble(left, out var a) || !TryToDouble(right, out var b)) return false;
        order = a.CompareTo(b);
        return true;
    }

    /// <summary>
    /// The moment that a date value is compared as. A value with an offset counts as its moment in UTC. A value without
    /// one counts as if its offset were +00:00, as in SQL Server.
    /// </summary>
    public static bool TryToInstant(object? value, out DateTime instant)
    {
        switch (value)
        {
            case DateTimeOffset withOffset:
                instant = withOffset.UtcDateTime;
                return true;
            case string text when TryParseWithOffset(text, out var parsed):
                instant = parsed.UtcDateTime;
                return true;
            default:
                return EvaluationUtils.TryToDateTime(value, out instant);
        }
    }

    /// <summary>
    /// Text with a time and an offset or Z, such as 2026-12-23T10:00:00-06:00. Parsing such text as a plain date and
    /// time would convert it to the time zone of the computer.
    /// </summary>
    public static bool TryParseWithOffset(string text, out DateTimeOffset value)
    {
        value = default;
        var trimmed = text.AsSpan().Trim();
        return EndsWithOffset(trimmed)
            && DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.None, out value);
    }

    // Cheap enough for every text value in a sort: it looks at the last characters only.
    private static bool EndsWithOffset(ReadOnlySpan<char> text)
    {
        // The shortest form is 2026-12-23T10:00Z.
        if (text.Length < 17) return false;
        if (text[^1] is 'Z' or 'z') return text[..^1].Contains(':');
        if (!char.IsAsciiDigit(text[^1]) || !char.IsAsciiDigit(text[^2])) return false;
        var sign = text[^3] == ':' ? text.Length - 6 : text.Length - 5;
        return text[sign] is '+' or '-'
            && char.IsAsciiDigit(text[sign + 1])
            && char.IsAsciiDigit(text[sign + 2])
            && text[..sign].Contains(':');
    }

    private static bool TryToDouble(object? value, out double number)
    {
        switch (value)
        {
            case double wide:
                number = wide;
                return !double.IsNaN(wide);
            case float narrow:
                number = narrow;
                return !float.IsNaN(narrow);
            case null or DateTime or DateOnly or DateTimeOffset or TimeSpan or Guid or byte[]:
                number = 0;
                return false;
            default:
                return double.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture),
                    NumberStyles.Float, CultureInfo.InvariantCulture, out number) && !double.IsNaN(number);
        }
    }
}
