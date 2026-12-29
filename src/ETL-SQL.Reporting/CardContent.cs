using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace ETL_SQL.Reporting
{
    /// <summary>
    /// What a CARD shows, resolved from its manifest the way the browser runtime's
    /// <c>renderCard</c> does: the MAPPINGS (VALUE = ...) column, its LABEL, FORMAT, PREFIX and
    /// SUFFIX, DELTA and GOAL. The static exporters (PDF, Markdown) render from this, so a card
    /// never shows column 0 in place of the mapped one (GitHub #184).
    /// </summary>
    internal sealed record CardDisplay(
        string? Value,
        string ValueColumn,
        string? Label,
        string? Delta,
        bool DeltaFavourable,
        string? DeltaLabel,
        string? Goal,
        string? PercentOfGoal,
        string? Error);

    internal static class CardContent
    {
        private static readonly CultureInfo Display = CultureInfo.GetCultureInfo("en-US");

        private static readonly string[] MappedColumnRoles = ["value", "delta", "goal"];

        public static CardDisplay Resolve(VisualManifest v)
        {
            var columns = v.Columns ?? [];
            var row = v.Rows?.FirstOrDefault();

            // A mapped column the source does not have is an authoring error to report, never a
            // reason to show some other column.
            if (columns.Count > 0)
            {
                foreach (var role in MappedColumnRoles)
                {
                    var mapped = Option(v, "mapping:" + role);
                    if (mapped != null && IndexOf(columns, mapped) < 0)
                    {
                        return new CardDisplay(null, mapped, null, null, true, null, null, null,
                            $"CARD '{v.Name}' maps {role.ToUpperInvariant()} to column '{mapped}', which its source does not have. " +
                            $"Columns: {string.Join(", ", columns)}.");
                    }
                }
            }

            var valueColumnName = Option(v, "mapping:value");
            var valueIndex = valueColumnName != null ? IndexOf(columns, valueColumnName) : 0;
            var valueColumn = valueColumnName ?? (columns.Count > 0 ? columns[0] : v.Name);
            var rawCell = row != null && valueIndex >= 0 && valueIndex < row.Count ? row[valueIndex] : null;
            var number = ParseNumber(rawCell);

            var format = Option(v, "format");
            var prefix = Option(v, "prefix") ?? string.Empty;
            var suffix = Option(v, "suffix") ?? string.Empty;
            string? value = rawCell == null
                ? null
                : number is null ? prefix + rawCell + suffix
                : IsOn(Option(v, "abbreviate")) ? prefix + Abbreviate(number.Value, format) + suffix
                : format != null ? prefix + FormatNumber(number.Value, format, rawCell) + suffix
                : prefix + rawCell + suffix;

            // LABEL names a caption column or is the caption itself, as in LABEL = 'Total Orders'.
            var labelMapping = Option(v, "mapping:label");
            var label = labelMapping != null && IndexOf(columns, labelMapping) < 0
                ? labelMapping
                : Cell(v, row, labelMapping);

            // DELTA: the change from the prior-period column, shown unsigned with an explicit sign.
            string? delta = null;
            var favourable = true;
            var prior = ParseNumber(Cell(v, row, Option(v, "mapping:delta")));
            if (prior.HasValue && number.HasValue)
            {
                var change = number.Value - prior.Value;
                var positive = change >= 0;
                favourable = !string.Equals(Option(v, "trend_dir"), "POSITIVE_DOWN", StringComparison.OrdinalIgnoreCase) ? positive : !positive;
                var deltaFormat = Option(v, "delta_format") ?? format;
                var magnitude = Math.Abs(change);
                var text = deltaFormat != null
                    ? FormatNumber(magnitude, deltaFormat, magnitude.ToString(CultureInfo.InvariantCulture))
                    : magnitude.ToString(CultureInfo.InvariantCulture);
                delta = (positive ? "+" : "-") + text;
            }

            var deltaLabel = Cell(v, row, Option(v, "mapping:delta_label"));
            if (deltaLabel == null && Option(v, "delta_label") is { } deltaLabelOption)
                deltaLabel = Cell(v, row, deltaLabelOption) ?? deltaLabelOption;

            // GOAL: a mapped column, else the literal option.
            var goal = ParseNumber(Cell(v, row, Option(v, "mapping:goal"))) ?? ParseNumber(Option(v, "goal"));
            string? goalText = null;
            string? percentOfGoal = null;
            if (goal.HasValue)
            {
                if (IsOn(Option(v, "show_goal")))
                {
                    var shown = IsOn(Option(v, "abbreviate")) ? Abbreviate(goal.Value, format)
                        : format != null ? FormatNumber(goal.Value, format, goal.Value.ToString(CultureInfo.InvariantCulture))
                        : goal.Value.ToString(CultureInfo.InvariantCulture);
                    goalText = "Target: " + shown;
                }
                if (number.HasValue && goal.Value != 0 && IsOn(Option(v, "show_percent_of_goal")))
                    percentOfGoal = Math.Round(number.Value / goal.Value * 100, MidpointRounding.AwayFromZero).ToString(CultureInfo.InvariantCulture) + "% of target";
            }

            return new CardDisplay(value, valueColumn, label, delta, favourable, string.IsNullOrEmpty(deltaLabel) ? null : deltaLabel, goalText, percentOfGoal, null);
        }

        private static string? Option(VisualManifest v, string key)
        {
            if (v.Options == null) return null;
            foreach (var (k, value) in v.Options)
            {
                if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase))
                    return string.IsNullOrEmpty(value) ? null : value;
            }
            return null;
        }

        private static int IndexOf(List<string> columns, string name)
            => columns.FindIndex(c => string.Equals(c, name, StringComparison.OrdinalIgnoreCase));

        private static string? Cell(VisualManifest v, List<string?>? row, string? column)
        {
            if (row == null || column == null) return null;
            var index = IndexOf(v.Columns ?? [], column);
            return index >= 0 && index < row.Count ? row[index] : null;
        }

        private static bool IsOn(string? value)
            => value != null && (value.Equals("ON", StringComparison.OrdinalIgnoreCase)
                || value.Equals("TRUE", StringComparison.OrdinalIgnoreCase)
                || value == "1");

        private static decimal? ParseNumber(string? text)
            => !string.IsNullOrWhiteSpace(text)
               && decimal.TryParse(text, NumberStyles.Number | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out var number)
                ? number
                : null;

        /// <summary>
        /// FORMAT is a .NET numeric format string (card.md), applied in en-US like the browser
        /// runtime. A format .NET rejects leaves the stored value as it is.
        /// </summary>
        private static string FormatNumber(decimal number, string format, string fallback)
        {
            try
            {
                return number.ToString(format, Display);
            }
            catch (FormatException)
            {
                return fallback;
            }
        }

        /// <summary>Mirrors the runtime's abbreviateNumber: K, M, B with two decimals.</summary>
        private static string Abbreviate(decimal number, string? formatHint)
        {
            var abs = Math.Abs(number);
            var (divisor, suffix) = abs >= 1_000_000_000m ? (1_000_000_000m, "B")
                : abs >= 1_000_000m ? (1_000_000m, "M")
                : abs >= 1_000m ? (1_000m, "K")
                : (1m, string.Empty);
            var currency = formatHint is { Length: > 0 } && char.ToUpperInvariant(formatHint[0]) == 'C' ? "$" : string.Empty;
            var scaled = Math.Abs(number) / divisor;
            var digits = suffix.Length > 0 ? 2 : 0;
            return (number < 0 ? "-" : string.Empty) + currency
                + Math.Round(scaled, digits, MidpointRounding.AwayFromZero).ToString("F" + digits, CultureInfo.InvariantCulture) + suffix;
        }
    }
}
