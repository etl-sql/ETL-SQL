using System.Globalization;

namespace ETL_SQL.Connectors.FlatFile;

/// <summary>Reads the numbers and moments of a file that has the CULTURE option (#735).</summary>
internal sealed class CultureText(CultureInfo culture)
{
    private static readonly string[] s_moments = ["G", "g", "d"];
    private readonly NumberFormatInfo _format = culture.NumberFormat;

    /// <summary>
    /// A number becomes the text that a file without CULTURE has, such as 1234.5 for 1.234,5. All other fields of such a
    /// file are text too, so a column does not mix types. A date becomes a <see cref="DateTime"/>, as with DATE_FORMAT.
    /// </summary>
    public object Read(string text)
    {
        if (text.All(char.IsAsciiDigit)) return text;
        if (ReadNumber(text) is { } number) return number;
        return char.IsAsciiDigit(text[0]) && DateTime.TryParseExact(text, s_moments, culture, DateTimeStyles.None, out var moment) ? moment : text;
    }

    private string? ReadNumber(string text)
    {
        var sign = "";
        if (text.StartsWith('-') || text.StartsWith('\u2212') || text.StartsWith('+')) (sign, text) = (text[0] == '+' ? "+" : "-", text[1..]);
        else if (_format.NegativeSign.Length > 0 && text.StartsWith(_format.NegativeSign, StringComparison.Ordinal)) (sign, text) = ("-", text[_format.NegativeSign.Length..]);

        var exponent = "";
        if (text.IndexOfAny(['e', 'E']) is >= 0 and var e)
        {
            (text, exponent) = (text[..e], text[e..].Replace('\u2212', '-'));
            if (!IsDigits(exponent[1..].TrimStart('+', '-'))) return null;
        }

        var point = text.IndexOf(_format.NumberDecimalSeparator, StringComparison.Ordinal);
        var places = "";
        if (point >= 0)
        {
            (text, places) = (text[..point], text[(point + _format.NumberDecimalSeparator.Length)..]);
            if (!IsDigits(places)) return null;
            if (text.Length == 0) text = "0";
        }

        var whole = IsDigits(text) ? text : WithoutGroups(text, point >= 0);
        return whole == null ? null : sign + whole + (places.Length > 0 ? "." + places : "") + exponent;
    }

    private string? WithoutGroups(string text, bool hasPlaces)
    {
        var separator = _format.NumberGroupSeparator;
        if (separator.Length == 0) return null;
        // French has a narrow no-break space here, but most files have another kind of space.
        if (string.IsNullOrWhiteSpace(separator)) (text, separator) = (text.Replace('\u00A0', ' ').Replace('\u202F', ' '), " ");

        var groups = text.Split(separator);
        if (groups.Length < 2 || !groups.All(IsDigits) || groups[0][0] == '0') return null;
        for (var i = groups.Length - 1; i >= 0; i--)
        {
            var size = _format.NumberGroupSizes[Math.Min(groups.Length - 1 - i, _format.NumberGroupSizes.Length - 1)];
            if (i > 0 ? groups[i].Length != size : groups[i].Length > size) return null;
        }
        // 192.168.100.200 is an address.
        return !hasPlaces && separator == "." && groups.Length == 4 && groups.All(g => int.Parse(g, CultureInfo.InvariantCulture) <= 255) ? null : string.Concat(groups);
    }

    private static bool IsDigits(string text) => text.Length > 0 && text.All(char.IsAsciiDigit);
}
