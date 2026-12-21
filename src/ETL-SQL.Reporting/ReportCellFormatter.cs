#nullable enable
using System;
using System.Globalization;

namespace ETL_SQL.Reporting
{
    /// <summary>
    /// Tidies a raw table cell for static export (PDF/Markdown): trims midnight time
    /// noise and applies the column's FORMAT. Without a FORMAT the stored value is shown
    /// as it is, with its full scale, like the CSV export (GitHub #185). PDF can additionally
    /// request a hard length cap because narrow cells otherwise overflow and overlap neighbours.
    /// </summary>
    internal static class ReportCellFormatter
    {
        private static readonly CultureInfo Display = CultureInfo.GetCultureInfo("en-US");

        public static string FormatCell(string? raw, string? format = null)
            => FormatCell(raw, format, maxLength: null);

        public static string FormatCellForPdf(string? raw, string? format = null)
            => FormatCell(raw, format, maxLength: 40);

        /// <summary>The FORMAT a TABLE mapping gave column <paramref name="index"/>, if any.</summary>
        public static string? ColumnFormat(VisualManifest v, int index)
            => v.ColumnMeta != null && index >= 0 && index < v.ColumnMeta.Count
                ? v.ColumnMeta[index]?.Format
                : null;

        private static string FormatCell(string? raw, string? format, int? maxLength)
        {
            var text = raw ?? "";
            if (text.Length == 0) return text;

            if (text.EndsWith(" 00:00:00", StringComparison.Ordinal))
                text = text.Substring(0, text.Length - 9);

            if (!string.IsNullOrEmpty(format)
                && decimal.TryParse(text, NumberStyles.Number | NumberStyles.AllowExponent,
                                    CultureInfo.InvariantCulture, out var d)
                && TryFormat(d, format, out var formatted))
            {
                text = formatted;
            }

            return maxLength is > 0 && text.Length > maxLength.Value
                ? text.Substring(0, maxLength.Value - 1) + "…"
                : text;
        }

        /// <summary>
        /// FORMAT is a .NET numeric format string ('N4', 'F4', 'G', 'C2', ...), applied in en-US
        /// like the browser runtime. A string .NET rejects leaves the stored value unchanged.
        /// </summary>
        private static bool TryFormat(decimal value, string format, out string formatted)
        {
            try
            {
                formatted = value.ToString(format, Display);
                return true;
            }
            catch (FormatException)
            {
                formatted = string.Empty;
                return false;
            }
        }
    }
}
