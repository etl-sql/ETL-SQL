using System;
using System.Collections.Generic;
using System.Linq;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Functions;

namespace ETL_SQL.Engine.Functions
{
    public static partial class StandardFunctions
    {
        private static void RegisterDateFunctions(IFunctionRegistry registry)
        {
            registry.RegisterWithHelp("DATENAME", DateName, "DATENAME(datepart, date): Returns a string representing the specified date part (e.g. 'January').");
            registry.RegisterWithHelp("DATEPART", DatePart, "DATEPART(datepart, date): Returns an integer representing the specified date part.");
            registry.RegisterWithHelp("DATEDIFF", DateDiff, "DATEDIFF(datepart, start, end): Returns the count of specified datepart boundaries crossed between two dates.");
            registry.RegisterWithHelp("ISDATE", (args, ctx) => args[0] is DateOnly or DateTime || EvaluationUtils.SafeTryParseDate(TypeConverter.ToInvariantText(args[0]) ?? "", out _) ? 1 : 0, "ISDATE(expr): Returns 1 if the expression is a valid date, 0 otherwise.");
            registry.RegisterWithHelp("EOMONTH", EoMonth, "EOMONTH(date[, months_to_add]): Returns the last day of the month containing the date.");

            registry.RegisterWithHelp("YEAR", (args, ctx) => args[0] == null ? null : (EvaluationUtils.TryToDateTime(args[0], out var dt) ? (decimal)dt.Year : null), "YEAR(date): Returns the year part of a date.");
            registry.RegisterWithHelp("MONTH", (args, ctx) => args[0] == null ? null : (EvaluationUtils.TryToDateTime(args[0], out var dt) ? (decimal)dt.Month : null), "MONTH(date): Returns the month part of a date.");
            registry.RegisterWithHelp("DAY", (args, ctx) => args[0] == null ? null : (EvaluationUtils.TryToDateTime(args[0], out var dt) ? (decimal)dt.Day : null), "DAY(date): Returns the day part of a date.");
            registry.RegisterWithHelp("HOUR", (args, ctx) => TimeOf(args[0])?.Hours, "HOUR(date): Returns the hour of a date or time, from 0 to 23.");
            registry.RegisterWithHelp("MINUTE", (args, ctx) => TimeOf(args[0])?.Minutes, "MINUTE(date): Returns the minute of a date or time.");
            registry.RegisterWithHelp("SECOND", (args, ctx) => TimeOf(args[0])?.Seconds, "SECOND(date): Returns the second of a date or time.");

            registry.RegisterWithHelp("GETDATE", (args, ctx) => DateTime.Now, "GETDATE(): Returns the current system date and time.");
            registry.RegisterWithHelp("SYSDATE", (args, ctx) => DateTime.Now, "SYSDATE(): Returns the current system date and time (Oracle style).");
            registry.RegisterWithHelp("NOW", (args, ctx) => DateTime.Now, "NOW(): Alias for GETDATE.");
            registry.RegisterWithHelp("CURRENT_TIMESTAMP", (args, ctx) => DateTime.Now, "CURRENT_TIMESTAMP: Returns the current system date and time.");
            registry.RegisterWithHelp("CURRENT_DATE", (args, ctx) => DateOnly.FromDateTime(DateTime.Today), "CURRENT_DATE: Returns the current system date.");
            registry.RegisterWithHelp("CURRENT_TIME", (args, ctx) => DateTime.Now.TimeOfDay, "CURRENT_TIME: Returns the current system time.");

            registry.RegisterWithHelp("DATETIMEFROMPARTS", DateTimeFromParts, "DATETIMEFROMPARTS(y, m, d, h, mi, s, ms): Constructs a DATETIME from parts.");
            registry.RegisterWithHelp("TIMEFROMPARTS", TimeFromParts, "TIMEFROMPARTS(h, mi, s, frac, prec): Constructs a TIME from parts.");
            registry.RegisterWithHelp("DATETIMEOFFSETSFROMPARTS", DateTimeOffsetsFromParts, "DATETIMEOFFSETSFROMPARTS(...): Constructs a DATETIMEOFFSET from parts.");

            registry.RegisterWithHelp("TRUNC", Trunc, "TRUNC(val[, part]): Truncates a date to the specified part (default 'DAY') or a number to decimals.");
            registry.RegisterWithHelp("TO_DATE", ToDate, "TO_DATE(str[, fmt]): Converts a string to a date, or returns NULL when it is not one.");
            registry.RegisterWithHelp("RELDATE", (args, ctx) => args.Count == 0 ? null : RelDateResolver.ResolveValue(args[0]?.ToString() ?? "", ctx.WeekStartDay), "RELDATE(expr): Resolves a relative date expression (e.g. 'D-7', 'M-1', 'W-1').");
            registry.RegisterWithHelp("DATEADD", DateAdd, "DATEADD(datepart, number, date): Adds a value to a date.");
            registry.RegisterWithHelp("TO_TIMESTAMP", ToTimestamp, "TO_TIMESTAMP(seconds): Converts Unix epoch seconds to a DATETIME.");
            registry.RegisterWithHelp("DATE_TRUNC", DateTrunc, "DATE_TRUNC(datepart, date): Truncates a date to the specified date part boundary.");
            registry.RegisterAlias("DATETRUNC", "DATE_TRUNC", "DATETRUNC(datepart, date): Alias for DATE_TRUNC.");
            registry.RegisterWithHelp("DATE_PART", (args, ctx) => DatePartFor("DATE_PART", args), "DATE_PART(datepart, date): Returns an integer representing the specified date part.");

            registry.RegisterWithHelp("SAME_PERIOD_LAST_YEAR", SamePeriodLastYear, "SAME_PERIOD_LAST_YEAR(date): Returns the corresponding date exactly 1 year prior.");
            registry.RegisterWithHelp("START_OF_MONTH", StartOfMonth, "START_OF_MONTH(date): Returns the first day of the month for the given date.");
            registry.RegisterWithHelp("END_OF_MONTH", EoMonth, "END_OF_MONTH(date[, months_to_add]): Alias for EOMONTH.");
            registry.RegisterWithHelp("START_OF_QUARTER", StartOfQuarter, "START_OF_QUARTER(date): Returns the first day of the quarter for the given date.");
            registry.RegisterWithHelp("END_OF_QUARTER", EndOfQuarter, "END_OF_QUARTER(date): Returns the last day of the quarter for the given date.");
            registry.RegisterWithHelp("START_OF_WEEK", StartOfWeekFn, "START_OF_WEEK(date): Returns the start of the week for the given date.");
            registry.RegisterWithHelp("END_OF_WEEK", EndOfWeekFn, "END_OF_WEEK(date): Returns the last day of the week for the given date.");
        }

        private static TimeSpan? TimeOf(object? value) => value switch
        {
            null or DBNull => null,
            TimeSpan time => time,
            TimeOnly time => time.ToTimeSpan(),
            _ => EvaluationUtils.TryToDateTime(value, out var date) ? date.TimeOfDay : null,
        };

        // COMPAT_BREAK: 0.24.0 — an unknown date part gave 0, or a date without a change (#406).
        private static string DatePartOf(string function, object? part) =>
            FindDatePart(function, part?.ToString()) ?? throw UnknownDatePart(function, part?.ToString()?.ToUpperInvariant());

        /// <summary>The one name of a date part that can be written in several ways. Null if the function does not know it.</summary>
        internal static string? FindDatePart(string function, string? part) =>
            part?.ToUpperInvariant() switch
            {
                "YEAR" or "YY" or "YYYY" => "YEAR",
                "QUARTER" or "QQ" or "Q" => "QUARTER",
                "MONTH" or "MM" or "M" => "MONTH",
                "WEEK" or "WK" or "WW" => "WEEK",
                "DAYOFYEAR" or "DY" or "Y" or "DOY" => "DAYOFYEAR",
                "DAY" or "DD" or "D" => "DAY",
                "WEEKDAY" or "DW" => "WEEKDAY",
                "DOW" when function == "DATE_PART" => "DOW",
                "W" when function == "DATENAME" => "WEEKDAY",
                "HOUR" or "HH" => "HOUR",
                "MINUTE" or "MI" or "N" => "MINUTE",
                "SECOND" or "SS" or "S" => "SECOND",
                "MILLISECOND" or "MS" => "MILLISECOND",
                _ => null,
            };

        private static ExecutionException UnknownDatePart(string function, string? part) =>
            new($"{function} does not know the date part '{part ?? "NULL"}'. See the date parts in the reference, such as YEAR, MONTH, DAY and HOUR.");

        private static object? DateName(List<object?> args, IExecutionContext ctx)
        {
            if (args.Count < 2 || args[1] == null) return null;
            string part = DatePartOf("DATENAME", args[0]);
            if (!EvaluationUtils.TryToDateTime(args[1], out var dt)) throw new ExecutionException($"Invalid date format for DATENAME: {args[1]}");
            // English names on every host; FORMAT gives names in a chosen culture.
            var invariant = System.Globalization.CultureInfo.InvariantCulture;
            return part switch
            {
                "MONTH" => dt.ToString("MMMM", invariant),
                "WEEKDAY" => dt.ToString("dddd", invariant),
                "QUARTER" => "Q" + ((dt.Month - 1) / 3 + 1).ToString(invariant),
                _ => PartOf(dt, part).ToString(invariant)
            };
        }

        private static object? DatePart(List<object?> args, IExecutionContext ctx) => DatePartFor("DATEPART", args);

        private static object? DatePartFor(string function, List<object?> args)
        {
            if (args.Count < 2 || args[1] == null) return null;
            string part = DatePartOf(function, args[0]);
            if (!EvaluationUtils.TryToDateTime(args[1], out var dt)) throw new ExecutionException($"Invalid date format for {function}: {args[1]}");
            return PartOf(dt, part);
        }

        private static decimal PartOf(DateTime dt, string part) => part switch
        {
            "YEAR" => dt.Year,
            "QUARTER" => (dt.Month - 1) / 3 + 1,
            "MONTH" => dt.Month,
            "WEEK" => System.Globalization.ISOWeek.GetWeekOfYear(dt),
            "DAYOFYEAR" => dt.DayOfYear,
            "DAY" => dt.Day,
            "WEEKDAY" => (int)dt.DayOfWeek + 1,
            "DOW" => (int)dt.DayOfWeek,
            "HOUR" => dt.Hour,
            "MINUTE" => dt.Minute,
            "SECOND" => dt.Second,
            "MILLISECOND" => dt.Millisecond,
            _ => throw UnknownDatePart("DATEPART", part),
        };

        private static object? DateDiff(List<object?> args, IExecutionContext ctx)
        {
            if (args.Count < 3 || args[1] == null || args[2] == null) return null;
            string part = DatePartOf("DATEDIFF", args[0]);
            if (!EvaluationUtils.TryToDateTime(args[1], out var dt1)) return null;
            if (!EvaluationUtils.TryToDateTime(args[2], out var dt2)) return null;

            var diff = dt2 - dt1;
            return part switch
            {
                "YEAR" => (decimal)(dt2.Year - dt1.Year),
                "QUARTER" => (decimal)((dt2.Year - dt1.Year) * 4 + ((dt2.Month - 1) / 3) - ((dt1.Month - 1) / 3)),
                "MONTH" => (decimal)((dt2.Year - dt1.Year) * 12 + dt2.Month - dt1.Month),
                "WEEK" => (decimal)Math.Truncate((GetStartOfWeek(dt2) - GetStartOfWeek(dt1)).TotalDays / 7),
                "DAY" or "DAYOFYEAR" or "WEEKDAY" => (decimal)(dt2.Date - dt1.Date).TotalDays,
                "HOUR" => (decimal)(dt2.Date.AddHours(dt2.Hour) - dt1.Date.AddHours(dt1.Hour)).TotalHours,
                "MINUTE" => (decimal)(dt2.Date.AddHours(dt2.Hour).AddMinutes(dt2.Minute) - dt1.Date.AddHours(dt1.Hour).AddMinutes(dt1.Minute)).TotalMinutes,
                "SECOND" => (decimal)(new DateTime(dt2.Year, dt2.Month, dt2.Day, dt2.Hour, dt2.Minute, dt2.Second) - new DateTime(dt1.Year, dt1.Month, dt1.Day, dt1.Hour, dt1.Minute, dt1.Second)).TotalSeconds,
                "MILLISECOND" => (decimal)(new DateTime(dt2.Year, dt2.Month, dt2.Day, dt2.Hour, dt2.Minute, dt2.Second, dt2.Millisecond) - new DateTime(dt1.Year, dt1.Month, dt1.Day, dt1.Hour, dt1.Minute, dt1.Second, dt1.Millisecond)).TotalMilliseconds,
                _ => throw UnknownDatePart("DATEDIFF", part)
            };
        }

        private static DateTime GetStartOfWeek(DateTime dt)
        {
            int diff = (7 + (dt.DayOfWeek - DayOfWeek.Sunday)) % 7;
            return dt.Date.AddDays(-1 * diff);
        }

        private static object? EoMonth(List<object?> args, IExecutionContext ctx)
        {
            if (args[0] == null) return null;
            if (!EvaluationUtils.TryToDateTime(args[0], out var dt)) return null;
            var monthsToAdd = args.Count >= 2 && NumberText.TryToWhole(args[1], out int m) ? m : 0;
            var target = dt.AddMonths(monthsToAdd);
            var firstOfNextMonth = new DateTime(target.Year, target.Month, 1).AddMonths(1);
            return PreserveDateType(args[0], firstOfNextMonth.AddDays(-1), dateGranular: true);
        }

        private static object? DateTimeFromParts(List<object?> args, IExecutionContext ctx)
        {
            if (args.Count < 7) throw new ExecutionException("DATETIMEFROMPARTS requires 7 arguments");
            return new DateTime(Convert.ToInt32(args[0]), Convert.ToInt32(args[1]), Convert.ToInt32(args[2]), Convert.ToInt32(args[3]), Convert.ToInt32(args[4]), Convert.ToInt32(args[5]), Convert.ToInt32(args[6]));
        }

        private static object? TimeFromParts(List<object?> args, IExecutionContext ctx)
        {
            if (args.Count < 5) throw new ExecutionException("TIMEFROMPARTS requires 5 arguments");
            var (hour, minute, second) = (Convert.ToInt32(args[0]), Convert.ToInt32(args[1]), Convert.ToInt32(args[2]));
            var (fraction, precision) = (Convert.ToInt64(args[3]), Convert.ToInt32(args[4]));
            // COMPAT_BREAK: 0.24.0 — the fraction was always milliseconds, whatever the precision (#385).
            long units = 1;
            for (var i = 0; i < precision && i < 7; i++) units *= 10;
            if (hour is < 0 or > 23 || minute is < 0 or > 59 || second is < 0 or > 59 || precision is < 0 or > 7 || fraction < 0 || fraction >= units)
                throw new ExecutionException($"TIMEFROMPARTS({hour}, {minute}, {second}, {fraction}, {precision}) is not a time: a part is out of range.");
            return new TimeSpan(hour, minute, second) + TimeSpan.FromTicks(fraction * (TimeSpan.TicksPerSecond / units));
        }

        // COMPAT_BREAK: 0.24.0 — the format was ignored, so TO_DATE('03-04-2024', 'DD-MM-YYYY') was 4 March (#385).
        private static object? ToDate(List<object?> args, IExecutionContext ctx)
        {
            if (args.Count < 1 || args[0] is null or DBNull || args.Count > 1 && args[1] is null or DBNull) return null;
            if (args.Count > 1 && args[0] is not (DateTime or DateOnly or DateTimeOffset))
                return DateFormat.Parse(Convert.ToString(args[0], System.Globalization.CultureInfo.InvariantCulture)!, args[1]!.ToString()!);
            try { return EvaluationUtils.CastToType(args[0], "DATE"); }
            catch (ExecutionException) { return null; }
        }

        private static object? DateTimeOffsetsFromParts(List<object?> args, IExecutionContext ctx)
        {
            if (args.Count < 10) throw new ExecutionException("DATETIMEOFFSETSFROMPARTS requires 10 arguments");
            return new DateTimeOffset(Convert.ToInt32(args[0]), Convert.ToInt32(args[1]), Convert.ToInt32(args[2]), Convert.ToInt32(args[3]), Convert.ToInt32(args[4]), Convert.ToInt32(args[5]), Convert.ToInt32(args[6]), new TimeSpan(Convert.ToInt32(args[7]), Convert.ToInt32(args[8]), 0));
        }

        private static object? Trunc(List<object?> args, IExecutionContext ctx)
        {
            if (args.Count < 1 || args[0] == null) return null;

            if (NumberText.TryToDecimal(args[0], out var n))
            {
                int decimals = args.Count >= 2 && NumberText.TryToWhole(args[1], out int d) ? d : 0;
                var factor = (decimal)Math.Pow(10, decimals);
                return NumericResult.Rounded(args[0], Math.Truncate(n * factor) / factor);
            }

            if (EvaluationUtils.TryToDateTime(args[0], out var dt))
            {
                return TruncateDate("TRUNC", args[0], dt, args.Count >= 2 ? args[1] ?? "DAY" : "DAY");
            }

            return null;
        }

        private static object? DateAdd(List<object?> args, IExecutionContext ctx)
        {
            if (args.Count < 3 || args[2] == null) return null;
            string part = DatePartOf("DATEADD", args[0]);
            if (!NumberText.TryToDouble(args[1], out var val)) return null;
            if (!EvaluationUtils.TryToDateTime(args[2], out var dt)) return null;

            DateTime result = part switch
            {
                "YEAR" => dt.AddYears((int)val),
                "QUARTER" => dt.AddMonths((int)val * 3),
                "MONTH" => dt.AddMonths((int)val),
                "WEEK" => dt.AddDays(val * 7),
                "DAY" or "DAYOFYEAR" or "WEEKDAY" => dt.AddDays(val),
                "HOUR" => dt.AddHours(val),
                "MINUTE" => dt.AddMinutes(val),
                "SECOND" => dt.AddSeconds(val),
                "MILLISECOND" => dt.AddMilliseconds(val),
                _ => throw UnknownDatePart("DATEADD", part)
            };
            bool dateGranular = part switch
            {
                "YEAR" or "QUARTER" or "MONTH" => true,
                "WEEK" or "DAY" or "DAYOFYEAR" or "WEEKDAY" => val == Math.Truncate(val),
                _ => false
            };
            return PreserveDateType(args[2], result, dateGranular);
        }

        private static object? ToTimestamp(List<object?> args, IExecutionContext ctx)
        {
            if (args.Count < 1 || args[0] == null) return null;

            try
            {
                double seconds = NumberText.ToDouble(args[0]);
                var epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                return epoch.AddSeconds(seconds);
            }
            catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
            {
                throw new ExecutionException($"TO_TIMESTAMP needs a number of seconds, and {TypeConverter.KindOf(args[0])} value is not one.");
            }
            catch (ArgumentOutOfRangeException)
            {
                throw new ExecutionException("The number of seconds is out of range for TO_TIMESTAMP.");
            }
        }

        private static object? DateTrunc(List<object?> args, IExecutionContext ctx)
        {
            if (args.Count < 2 || args[1] == null) return null;
            if (!EvaluationUtils.TryToDateTime(args[1], out var dt)) return null;
            return TruncateDate("DATE_TRUNC", args[1], dt, args[0]);
        }

        private static object? SamePeriodLastYear(List<object?> args, IExecutionContext ctx)
        {
            if (args.Count < 1 || args[0] == null) return null;
            if (!EvaluationUtils.TryToDateTime(args[0], out var dt)) return null;
            try
            {
                return PreserveDateType(args[0], dt.AddYears(-1), dateGranular: true);
            }
            catch
            {
                return null;
            }
        }

        private static object? StartOfMonth(List<object?> args, IExecutionContext ctx)
        {
            if (args.Count < 1 || args[0] == null) return null;
            if (!EvaluationUtils.TryToDateTime(args[0], out var dt)) return null;
            return PreserveDateType(args[0], new DateTime(dt.Year, dt.Month, 1), dateGranular: true);
        }

        private static object? StartOfQuarter(List<object?> args, IExecutionContext ctx)
        {
            if (args.Count < 1 || args[0] == null) return null;
            if (!EvaluationUtils.TryToDateTime(args[0], out var dt)) return null;
            int qMonth = ((dt.Month - 1) / 3) * 3 + 1;
            return PreserveDateType(args[0], new DateTime(dt.Year, qMonth, 1), dateGranular: true);
        }

        private static object? EndOfQuarter(List<object?> args, IExecutionContext ctx)
        {
            if (args.Count < 1 || args[0] == null) return null;
            if (!EvaluationUtils.TryToDateTime(args[0], out var dt)) return null;
            int qEndMonth = ((dt.Month - 1) / 3) * 3 + 3;
            int daysInMonth = DateTime.DaysInMonth(dt.Year, qEndMonth);
            return PreserveDateType(args[0], new DateTime(dt.Year, qEndMonth, daysInMonth), dateGranular: true);
        }

        private static object? StartOfWeekFn(List<object?> args, IExecutionContext ctx)
        {
            if (args.Count < 1 || args[0] == null) return null;
            if (!EvaluationUtils.TryToDateTime(args[0], out var dt)) return null;
            return PreserveDateType(args[0], GetStartOfWeek(dt), dateGranular: true);
        }

        private static object? EndOfWeekFn(List<object?> args, IExecutionContext ctx)
        {
            if (args.Count < 1 || args[0] == null) return null;
            if (!EvaluationUtils.TryToDateTime(args[0], out var dt)) return null;
            return PreserveDateType(args[0], GetStartOfWeek(dt).AddDays(6), dateGranular: true);
        }

        private static object TruncateDate(string function, object? source, DateTime dt, object? datePart)
        {
            string part = DatePartOf(function, datePart);
            DateTime truncated = part switch
            {
                "YEAR" => new DateTime(dt.Year, 1, 1),
                "QUARTER" => new DateTime(dt.Year, ((dt.Month - 1) / 3) * 3 + 1, 1),
                "MONTH" => new DateTime(dt.Year, dt.Month, 1),
                "WEEK" => GetStartOfWeek(dt),
                "DAY" => dt.Date,
                "HOUR" => new DateTime(dt.Year, dt.Month, dt.Day, dt.Hour, 0, 0),
                "MINUTE" => new DateTime(dt.Year, dt.Month, dt.Day, dt.Hour, dt.Minute, 0),
                "SECOND" => new DateTime(dt.Year, dt.Month, dt.Day, dt.Hour, dt.Minute, dt.Second),
                _ => throw UnknownDatePart(function, part)
            };
            bool dateGranular = part is not ("HOUR" or "MINUTE" or "SECOND");
            return PreserveDateType(source, truncated, dateGranular);
        }

        private static object PreserveDateType(object? source, DateTime result, bool dateGranular)
            => source is DateOnly && dateGranular ? DateOnly.FromDateTime(result) : result;
    }
}
