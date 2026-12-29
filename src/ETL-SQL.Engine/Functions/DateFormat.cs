using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using ETL_SQL.Core.Common.Exceptions;

namespace ETL_SQL.Engine.Functions;

/// <summary>
/// The format argument of TO_DATE. It takes the letters of .NET (<c>yyyy-MM-dd</c>) and of Oracle and PostgreSQL
/// (<c>DD-MON-YYYY HH24:MI:SS</c>).
/// </summary>
internal static class DateFormat
{
    private static readonly ConcurrentDictionary<string, string[]> s_formats = new(StringComparer.Ordinal);

    // Longer names first, because MM would match the start of MMMM.
    private static readonly (string Name, string Format)[] s_parts =
    [
        ("YYYY", "yyyy"), ("YY", "yy"), ("MONTH", "MMMM"), ("MMMM", "MMMM"), ("MON", "MMM"), ("MMM", "MMM"), ("MM", "MM"), ("MI", "mm"), ("M", "M"),
        ("DAY", "dddd"), ("DDDD", "dddd"), ("DY", "ddd"), ("DD", "dd"), ("D", "d"), ("HH24", "HH"), ("HH12", "hh"), ("HH", "HH"), ("H", "H"),
        ("SS", "ss"), ("S", "s"), ("AM", "tt"), ("PM", "tt"), ("TT", "tt"), ("T", "'T'"),
    ];

    /// <summary>The date, or null when <paramref name="text"/> doesn't have the format.</summary>
    public static DateOnly? Parse(string text, string format) =>
        DateTime.TryParseExact(text.Trim(), s_formats.GetOrAdd(format, Translate), CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? DateOnly.FromDateTime(date) : null;

    private static string[] Translate(string format)
    {
        var exact = new StringBuilder();
        // Also takes 3 for DD, unless the digits of two parts touch.
        var loose = new StringBuilder();
        var (afterDigits, touching, afterHour) = (false, false, false);
        for (var i = 0; i < format.Length;)
        {
            if (!char.IsLetter(format[i]))
            {
                exact.Append('\\').Append(format[i]);
                loose.Append('\\').Append(format[i++]);
                afterDigits = false;
                continue;
            }
            var rest = format.AsSpan(i);
            var part = "";
            foreach (var (name, dotnet) in s_parts)
            {
                if (!rest.StartsWith(name, StringComparison.OrdinalIgnoreCase)) continue;
                i += name.Length;
                // In .NET, mm after the hour means minutes.
                part = afterHour && rest.StartsWith("mm", StringComparison.Ordinal) ? "mm" : dotnet;
                break;
            }
            if (part.Length == 0 || rest.StartsWith("DDD", StringComparison.OrdinalIgnoreCase) && !rest.StartsWith("DDDD", StringComparison.OrdinalIgnoreCase))
                throw new ExecutionException($"TO_DATE does not know '{rest}' in the format '{format}'. Use YYYY, MM, MON, DD, HH24, MI and SS.");
            if (part is "HH" or "H" && (format.Contains("AM", StringComparison.OrdinalIgnoreCase) || format.Contains("PM", StringComparison.OrdinalIgnoreCase)
                || format.Contains("tt", StringComparison.Ordinal))) part = part.ToLowerInvariant();
            afterHour = part is "HH" or "hh" or "H" or "h";
            var digits = part is "yyyy" or "yy" or "MM" or "M" or "dd" or "d" or "HH" or "hh" or "H" or "h" or "mm" or "ss" or "s";
            touching |= digits && afterDigits;
            afterDigits = digits;
            exact.Append(part);
            loose.Append(part is "MM" or "dd" or "HH" or "hh" or "mm" or "ss" ? part[..1] : part);
        }
        if (exact.ToString() is not { Length: > 1 } whole) throw new ExecutionException($"TO_DATE needs a format such as 'YYYY-MM-DD', not '{format}'.");
        return touching ? [whole] : [whole, loose.ToString()];
    }
}
