using System.Linq;
using System.Text;

namespace ETL_SQL.Core.Common;
/// <summary>
/// Neutralises user-controlled values before they are written to a log or a terminal.
/// Removing line breaks prevents log forging (CWE-117), where an attacker embeds newlines to
/// inject forged entries; replacing the other control and format characters prevents terminal
/// escape injection (CWE-150) and visually reordered text.
/// </summary>
public static class LogSanitizer
{
    /// <summary>
    /// Returns <paramref name="value"/> made safe for one log or console line: CR and LF are
    /// removed, a tab becomes a space, and every other control character (C0, DEL and C1,
    /// including ESC), the Unicode line and paragraph separators, and bidirectional marks,
    /// overrides and isolates become a visible <c>?</c>. Null is passed through unchanged.
    /// </summary>
    public static string? Clean(string? value)
    {
        if (string.IsNullOrEmpty(value)) return value;
        if (!value.Any(NeedsCleaning)) return value;

        var builder = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            if (c is '\r' or '\n') continue;
            builder.Append(c == '\t' ? ' ' : NeedsCleaning(c) ? '?' : c);
        }
        return builder.ToString();
    }

    /// <summary>Convenience overload that renders any value to a sanitised string.</summary>
    public static string? Clean(object? value) =>
        value is null ? null : Clean(value.ToString());

    private static bool NeedsCleaning(char c) =>
        char.IsControl(c)
        || c is '\u2028' or '\u2029'                  // line and paragraph separators
        || c is '\u200E' or '\u200F' or '\u061C'      // directional marks
        || c is >= '\u202A' and <= '\u202E'          // bidi embeddings and overrides
        || c is >= '\u2066' and <= '\u2069';         // bidi isolates
}
