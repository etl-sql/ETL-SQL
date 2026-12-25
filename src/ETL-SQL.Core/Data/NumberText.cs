using System.Globalization;

namespace ETL_SQL.Core.Data;

/// <summary>
/// Reads a value as a number. All of the engine reads text here, so that the same text is the same number everywhere
/// and on each computer.
/// </summary>
public static class NumberText
{
    // COMPAT_BREAK: 0.24 — .NET ignores each comma, so 1,5 was 15 (#455).
    /// <summary>
    /// Whether each comma in the text separates groups of three digits, as in <c>1,234,567.8</c>. True for text without a comma.
    /// </summary>
    public static bool HasValidGroups(ReadOnlySpan<char> text)
    {
        if (!text.Contains(',')) return true;
        // The digits and commas, without the sign before them and the fraction after them.
        var start = text.IndexOfAnyInRange('0', '9');
        if (start < 0 || text[..start].Contains(',')) return false;
        var groups = text[start..];
        var end = groups.IndexOfAnyExcept("0123456789,");
        if (end >= 0)
        {
            if (groups[end..].Contains(',')) return false;
            groups = groups[..end];
        }
        for (var comma = groups.LastIndexOf(','); comma >= 0; comma = groups.LastIndexOf(','))
        {
            if (groups.Length - comma != 4) return false;
            groups = groups[..comma];
        }
        return groups.Length is >= 1 and <= 3;
    }

    public static bool TryParse(string? text, NumberStyles styles, out decimal number)
    {
        number = 0m;
        return text != null && HasValidGroups(text) && decimal.TryParse(text, styles, CultureInfo.InvariantCulture, out number);
    }

    /// <summary>
    /// The number a value is, or false if it is not one or DECIMAL cannot hold it. <paramref name="styles"/> applies to text only.
    /// </summary>
    public static bool TryToDecimal(object? value, out decimal number, NumberStyles styles = NumberStyles.Number)
    {
        switch (value)
        {
            case decimal exact: number = exact; return true;
            case int whole: number = whole; return true;
            case long wide: number = wide; return true;
            // The shortest text of a FLOAT has an exponent below 0.0001, as in 5E-05 (#459).
            case double or float:
                number = 0m;
                return !ValueComparison.IsBeyondDecimal(value) && decimal.TryParse(
                    Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out number);
            default:
                return TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), styles, out number);
        }
    }

    /// <summary>
    /// The whole number a value is, for a count or a position. A DECIMAL or FLOAT such as 3.0 is one: FLOOR(3.5) returns it (#467).
    /// </summary>
    public static bool TryToWhole(object? value, out long number)
    {
        number = 0;
        if (value is string or null) return long.TryParse((string?)value, NumberStyles.Integer, CultureInfo.InvariantCulture, out number);
        if (!TryToDecimal(value, out var exact) || exact != Math.Truncate(exact) || exact is < long.MinValue or > long.MaxValue) return false;
        number = (long)exact;
        return true;
    }

    /// <inheritdoc cref="TryToWhole(object?, out long)"/>
    public static bool TryToWhole(object? value, out int number)
    {
        var isWhole = TryToWhole(value, out long wide) && wide is >= int.MinValue and <= int.MaxValue;
        number = isWhole ? (int)wide : 0;
        return isWhole;
    }

    /// <summary>As <see cref="Convert.ToDecimal(object, IFormatProvider)"/>, with the rule for commas.</summary>
    public static decimal ToDecimal(object? value)
    {
        if (value is string text) RequireValidGroups(text);
        return Convert.ToDecimal(value, CultureInfo.InvariantCulture);
    }

    /// <summary>As <see cref="Convert.ToDouble(object, IFormatProvider)"/>, with the rule for commas. Too large is an error.</summary>
    public static double ToDouble(object? value)
    {
        if (value is string text) RequireValidGroups(text);
        var number = Convert.ToDouble(value, CultureInfo.InvariantCulture);
        // COMPAT_BREAK: 0.24 — 1e309 was infinity (#456). The text Infinity still is.
        if (double.IsInfinity(number) && value is string digits && digits.AsSpan().ContainsAnyInRange('0', '9'))
            throw new OverflowException($"{digits.Trim()} is too large for FLOAT.");
        return number;
    }

    public static float ToSingle(object? value)
    {
        var wide = ToDouble(value);
        var number = value is string text && double.IsFinite(wide) ? float.Parse(text, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture) : (float)wide;
        if (float.IsInfinity(number) && double.IsFinite(wide))
            throw new OverflowException($"{Convert.ToString(value, CultureInfo.InvariantCulture)} is too large for REAL.");
        return number;
    }

    public static bool TryToDouble(object? value, out double number)
    {
        if (value is double wide) { number = wide; return true; }
        number = 0;
        var text = Convert.ToString(value, CultureInfo.InvariantCulture);
        return text != null && HasValidGroups(text)
            && double.TryParse(text, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out number);
    }

    private static void RequireValidGroups(string text)
    {
        if (!HasValidGroups(text))
            throw new FormatException($"'{text}' is not a number. A comma can only separate groups of three digits, as in 1,234. Write a decimal point, as in 1.5.");
    }
}
