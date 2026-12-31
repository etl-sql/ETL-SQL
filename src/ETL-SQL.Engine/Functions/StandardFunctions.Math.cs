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
        private static void RegisterMathFunctions(IFunctionRegistry registry)
        {
            registry.RegisterWithHelp("ABS", (args, ctx) =>
            {
                if (args[0].IsNull()) return null;
                return OfNumber(args[0], Math.Abs, Math.Abs);
            }, "ABS(n): Returns the absolute value of a number. Returns NULL on non-numeric input.");

            registry.RegisterWithHelp("ROUND", Round, "ROUND(numeric, decimals): Rounds a numeric value to a specified number of decimal places.");
            registry.RegisterWithHelp("CEILING", (args, ctx) => OfNumber(args[0], Math.Ceiling, Math.Ceiling), "CEILING(n): Returns the smallest integer greater than or equal to the number.");
            registry.RegisterAlias("CEIL", "CEILING", "CEIL(n): Alias for CEILING.");
            registry.RegisterWithHelp("FLOOR", (args, ctx) => OfNumber(args[0], Math.Floor, Math.Floor), "FLOOR(n): Returns the largest integer less than or equal to the number.");

            registry.RegisterWithHelp("SQRT", (args, ctx) =>
            {
                if (args[0] == null) return null;
                if (!NumberText.TryToDouble(args[0], out var d)) return null;
                if (d < 0) return null;
                return NumericResult.Float(Math.Sqrt(d));
            }, "SQRT(n): Returns the square root of a number. Returns NULL for negative inputs.");

            registry.RegisterWithHelp("POWER", (args, ctx) =>
            {
                if (args.Count < 2 || args[0] == null || args[1] == null) return null;
                if (!NumberText.TryToDouble(args[0], out var b)) return null;
                if (!NumberText.TryToDouble(args[1], out var p)) return null;
                if (b == 0 && p < 0) return null;
                return NumericResult.IsInteger(args[0]) && NumericResult.IsInteger(args[1]) ? (decimal)Math.Pow(b, p) : NumericResult.Float(Math.Pow(b, p));
            }, "POWER(base, exp): Returns the result of a base raised to an exponent.");

            registry.RegisterAlias("POW", "POWER", "POW(base, exp): Alias for POWER.");
            registry.RegisterWithHelp("QUOTIENT", Quotient, "QUOTIENT(n, d): Returns the whole number of times that d goes into n.");
            registry.RegisterWithHelp("TRUNCATE", TruncateNumber, "TRUNCATE(n, decimals): Cuts a number to a number of decimal places, without rounding.");

            registry.RegisterWithHelp("MOD", (args, ctx) => args.Count >= 2 && args[0] != null && args[1] != null ? (NumberText.TryToDecimal(args[0], out var n1) && NumberText.TryToDecimal(args[1], out var n2) && n2 != 0 ? NumericResult.Of(n1 % n2, NumericResult.IsFloat(args[0]) || NumericResult.IsFloat(args[1])) : null) : null, "MOD(n, d): Returns the remainder of a division.");

            registry.RegisterWithHelp("EXP", (args, ctx) => args[0] == null ? null : NumericResult.Float(Math.Exp(NumberText.ToDouble(args[0]))), "EXP(n): Returns e raised to the power of n.");
            registry.RegisterWithHelp("LOG", (args, ctx) => args.Count >= 2 ? NumericResult.Float(Math.Log(NumberText.ToDouble(args[0]), NumberText.ToDouble(args[1]))) : (args[0] == null ? null : NumericResult.Float(Math.Log(NumberText.ToDouble(args[0])))), "LOG(n[, base]): Returns the logarithm of n.");
            registry.RegisterWithHelp("LN", (args, ctx) => NumericResult.Float(Math.Log(NumberText.ToDouble(args[0]))), "LN(n): Returns the natural logarithm of n.");
            registry.RegisterWithHelp("LOG10", (args, ctx) => args[0] == null ? null : NumericResult.Float(Math.Log10(NumberText.ToDouble(args[0]))), "LOG10(n): Returns the base-10 logarithm of n.");
            registry.RegisterWithHelp("RAND", Rand, "RAND([seed]): Returns a random number between 0 and 1. The same seed gives the same number.");
            registry.RegisterWithHelp("RANDOM", (args, ctx) => (decimal)Random.Shared.NextDouble(), "RANDOM(): Returns a random number from 0 up to, but not including, 1.");
            registry.RegisterWithHelp("RANDOM_INT", RandomInt, "RANDOM_INT(min, max): Returns a random whole number from min to max. Both can be returned.");
            registry.RegisterWithHelp("RANDOM_DECIMAL", RandomDecimal, "RANDOM_DECIMAL(min, max): Returns a random decimal number from min to max.");

            registry.RegisterWithHelp("SAFE_DIVIDE", SafeDivide, "SAFE_DIVIDE(num, den[, fallback]): Returns num / den or fallback (default 0) if den is 0 or NULL.");
            registry.RegisterWithHelp("AGE_BUCKET", AgeBucket, "AGE_BUCKET(days): Buckets days into '0-30', '31-60', '61-90', '91-120', or '120+'.");
            registry.RegisterWithHelp("VALUE_BUCKET", ValueBucket, "VALUE_BUCKET(val, thresholds, labels): Categorizes a value into buckets defined by comma-separated thresholds and labels.");

            registry.RegisterWithHelp("SIN", (args, ctx) => args[0] == null ? null : NumericResult.Float(Math.Sin(NumberText.ToDouble(args[0]))), "SIN(f): Sine (input in radians).");
            registry.RegisterWithHelp("COS", (args, ctx) => args[0] == null ? null : NumericResult.Float(Math.Cos(NumberText.ToDouble(args[0]))), "COS(f): Cosine (input in radians).");
            registry.RegisterWithHelp("TAN", (args, ctx) => args[0] == null ? null : NumericResult.Float(Math.Tan(NumberText.ToDouble(args[0]))), "TAN(f): Tangent (input in radians).");
            registry.RegisterWithHelp("ASIN", (args, ctx) => args[0] == null ? null : NumericResult.Float(Math.Asin(NumberText.ToDouble(args[0]))), "ASIN(f): Inverse Sine (returns radians).");
            registry.RegisterWithHelp("ACOS", (args, ctx) => args[0] == null ? null : NumericResult.Float(Math.Acos(NumberText.ToDouble(args[0]))), "ACOS(f): Inverse Cosine (returns radians).");
            registry.RegisterWithHelp("ATAN", (args, ctx) => args[0] == null ? null : NumericResult.Float(Math.Atan(NumberText.ToDouble(args[0]))), "ATAN(f): Inverse Tangent (returns radians).");
            registry.RegisterWithHelp("ATAN2", (args, ctx) => args.Count >= 2 ? NumericResult.Float(Math.Atan2(NumberText.ToDouble(args[0]), NumberText.ToDouble(args[1]))) : null, "ATAN2(y, x): Returns the angle in radians between the x-axis and (x, y).");
            registry.RegisterWithHelp("SIGN", (args, ctx) => args[0] == null ? null : (decimal)Math.Sign(NumberText.ToDecimal(args[0])), "SIGN(n): Returns the sign of a number (1, -1, or 0).");

            registry.RegisterWithHelp("SUM", Sum, "SUM(expression): Returns the sum of values in a collection.");
            registry.RegisterWithHelp("AVG", Avg, "AVG(expression): Returns the average of values in a collection.");
            registry.RegisterWithHelp("MIN", Min, "MIN(expression): Returns the minimum value in a collection.");
            registry.RegisterWithHelp("MAX", Max, "MAX(expression): Returns the maximum value in a collection.");
            registry.RegisterWithHelp("STDDEV", StdDev, "STDDEV(expression): Returns the statistical deviation.");
            registry.RegisterWithHelp("VAR", Variance, "VAR(expression): Returns the statistical variance.");

            // Bitwise Functions
            registry.RegisterWithHelp("BITAND", (args, ctx) =>
            {
                if (args.Count < 2 || args[0] == null || args[1] == null) return null;
                return (decimal)(Convert.ToInt64(args[0]) & Convert.ToInt64(args[1]));
            }, "BITAND(a, b): Performs a bitwise AND operation on two integers.");

            registry.RegisterWithHelp("BITOR", (args, ctx) =>
            {
                if (args.Count < 2 || args[0] == null || args[1] == null) return null;
                return (decimal)(Convert.ToInt64(args[0]) | Convert.ToInt64(args[1]));
            }, "BITOR(a, b): Performs a bitwise OR operation on two integers.");

            registry.RegisterWithHelp("BITXOR", (args, ctx) =>
            {
                if (args.Count < 2 || args[0] == null || args[1] == null) return null;
                return (decimal)(Convert.ToInt64(args[0]) ^ Convert.ToInt64(args[1]));
            }, "BITXOR(a, b): Performs a bitwise XOR operation on two integers.");

            registry.RegisterWithHelp("BITNOT", (args, ctx) =>
            {
                if (args.Count < 1 || args[0] == null) return null;
                return (decimal)(~Convert.ToInt64(args[0]));
            }, "BITNOT(a): Performs a bitwise NOT operation on an integer.");

            registry.RegisterWithHelp("BITSHIFTLEFT", (args, ctx) =>
            {
                if (args.Count < 2 || args[0] == null || args[1] == null) return null;
                return (decimal)(Convert.ToInt64(args[0]) << Convert.ToInt32(args[1]));
            }, "BITSHIFTLEFT(a, n): Performs a bitwise left shift on 'a' by 'n' bits.");

            registry.RegisterWithHelp("BITSHIFTRIGHT", (args, ctx) =>
            {
                if (args.Count < 2 || args[0] == null || args[1] == null) return null;
                return (decimal)(Convert.ToInt64(args[0]) >> Convert.ToInt32(args[1]));
            }, "BITSHIFTRIGHT(a, n): Performs a bitwise right shift on 'a' by 'n' bits.");

            registry.RegisterWithHelp("BIT_COUNT", (args, ctx) =>
            {
                if (args.Count < 1 || args[0] == null) return null;
                long val = Convert.ToInt64(args[0]);
                return (decimal)System.Numerics.BitOperations.PopCount((ulong)val);
            }, "BIT_COUNT(a): Returns the number of set bits (popcount) in the integer.");

            // Trigonometric / Math Constants
            registry.RegisterWithHelp("PI", (args, ctx) => (decimal)Math.PI, "PI(): Returns the value of PI.");

            registry.RegisterWithHelp("DEGREES", (args, ctx) =>
            {
                if (args.Count < 1 || args[0] == null) return null;
                double rad = NumberText.ToDouble(args[0]);
                return NumericResult.Float(rad * (180.0 / Math.PI));
            }, "DEGREES(radians): Converts radians to degrees.");

            registry.RegisterWithHelp("RADIANS", (args, ctx) =>
            {
                if (args.Count < 1 || args[0] == null) return null;
                double deg = NumberText.ToDouble(args[0]);
                return NumericResult.Float(deg * (Math.PI / 180.0));
            }, "RADIANS(degrees): Converts degrees to radians.");

            registry.RegisterWithHelp("COT", (args, ctx) =>
            {
                if (args.Count < 1 || args[0] == null) return null;
                double val = NumberText.ToDouble(args[0]);
                double tan = Math.Tan(val);
                if (tan == 0) return null;
                return NumericResult.Float(1.0 / tan);
            }, "COT(n): Returns the cotangent of a number.");
        }

        // COMPAT_BREAK: 0.24.0 — the seed was ignored (#385).
        private static object? Rand(List<object?> args, IExecutionContext ctx) =>
            args.Count == 0 || args[0] is null or DBNull
                ? (decimal)_random.NextDouble()
                : (decimal)new Random(Convert.ToInt64(args[0], System.Globalization.CultureInfo.InvariantCulture).GetHashCode()).NextDouble();

        private static object? RandomInt(List<object?> args, IExecutionContext ctx)
        {
            var (min, max) = (Convert.ToInt64(args[0], System.Globalization.CultureInfo.InvariantCulture), Convert.ToInt64(args[1], System.Globalization.CultureInfo.InvariantCulture));
            if (min > max) throw new ExecutionException($"RANDOM_INT: the lower bound {min} is greater than the upper bound {max}.");
            // The upper bound of NextInt64 is never returned.
            return max == long.MaxValue ? Random.Shared.NextInt64(min, max) : Random.Shared.NextInt64(min, max + 1);
        }

        private static object? RandomDecimal(List<object?> args, IExecutionContext ctx)
        {
            var (min, max) = (NumberText.ToDecimal(args[0]), NumberText.ToDecimal(args[1]));
            if (min > max) throw new ExecutionException($"RANDOM_DECIMAL: the lower bound {TypeConverter.MessageText(min)} is greater than the upper bound {TypeConverter.MessageText(max)}.");
            return min + (decimal)Random.Shared.NextDouble() * (max - min);
        }

        private static object? Quotient(List<object?> args, IExecutionContext ctx)
        {
            var (number, divisor) = (NumberText.ToDecimal(args[0]), NumberText.ToDecimal(args[1]));
            if (divisor == 0) throw new ExecutionException("QUOTIENT: division by zero.");
            // Without the remainder first, a quotient just below a whole number would be rounded up to it.
            return Math.Truncate((number - number % divisor) / divisor);
        }

        private static object? TruncateNumber(List<object?> args, IExecutionContext ctx) =>
            ValueComparison.IsBeyondDecimal(args[0]) ? OfNumber(args[0], number => number, CutBeyondDecimal)
                : NumberText.TryToDecimal(args[0], out _) ? Trunc(args, ctx) : null;

        /// <summary>The result for a number, which can be a FLOAT that DECIMAL cannot hold. NULL for any other value.</summary>
        private static object? OfNumber(object? value, Func<decimal, decimal> exact, Func<double, double> wide) =>
            ValueComparison.IsBeyondDecimal(value) ? wide(NumberText.ToDouble(value))
            : NumberText.TryToDecimal(value, out var number) ? NumericResult.Rounded(value, exact(number)) : null;

        // Such a number has no digits after the decimal point, or it is almost 0.
        private static double CutBeyondDecimal(double number) => Math.Abs(number) < 1 ? 0 : number;

        private static object? Round(List<object?> args, IExecutionContext ctx)
        {
            if (args.Count < 1 || args[0] == null) return null;
            int decimals = args.Count >= 2 && NumberText.TryToWhole(args[1], out int d) ? d : 0;
            return OfNumber(args[0], number => RoundTo(number, decimals), CutBeyondDecimal);
        }

        // COMPAT_BREAK: 0.25 — ROUND(15, -1) is 20; negative places were an error (#535).
        private static decimal RoundTo(decimal number, int decimals)
        {
            if (decimals >= 0) return Math.Round(number, Math.Min(decimals, 28), MidpointRounding.AwayFromZero);
            if (decimals < -28) return 0;
            var unit = 1m;
            for (var i = decimals; i < 0; i++) unit *= 10;
            return Math.Round(number / unit, MidpointRounding.AwayFromZero) * unit;
        }

        private static IEnumerable<decimal> GetNumbers(object? arg)
        {
            if (arg is IEnumerable<object?> enumerable)
                return enumerable.Where(x => x != null).Select(NumericResult.Operand);
            if (arg != null)
                return new[] { NumericResult.Operand(arg) };
            return Enumerable.Empty<decimal>();
        }

        private static object? Sum(List<object?> args, IExecutionContext ctx)
        {
            var nums = GetNumbers(args.FirstOrDefault());
            return nums.Any() ? nums.Sum() : (decimal)0;
        }

        private static object? Avg(List<object?> args, IExecutionContext ctx)
        {
            var nums = GetNumbers(args.FirstOrDefault());
            return nums.Any() ? NumericResult.KeepPlace(nums.Average()) : (decimal)0;
        }

        private static object? Min(List<object?> args, IExecutionContext ctx)
        {
            var nums = GetNumbers(args.FirstOrDefault());
            return nums.Any() ? nums.Min() : null;
        }

        private static object? Max(List<object?> args, IExecutionContext ctx)
        {
            var nums = GetNumbers(args.FirstOrDefault());
            return nums.Any() ? nums.Max() : null;
        }

        private static object? StdDev(List<object?> args, IExecutionContext ctx)
        {
            var nums = GetNumbers(args.FirstOrDefault()).ToList();
            if (nums.Count < 2) return (decimal)0;
            double avg = (double)nums.Average();
            double sum = nums.Sum(d => Math.Pow((double)d - avg, 2));
            return NumericResult.Float(Math.Sqrt(sum / (nums.Count - 1)));
        }

        private static object? Variance(List<object?> args, IExecutionContext ctx)
        {
            var nums = GetNumbers(args.FirstOrDefault()).ToList();
            if (nums.Count < 2) return (decimal)0;
            double avg = (double)nums.Average();
            double sum = nums.Sum(d => Math.Pow((double)d - avg, 2));
            return NumericResult.Float(sum / (nums.Count - 1));
        }

        private static object? SafeDivide(List<object?> args, IExecutionContext ctx)
        {
            if (args.Count < 2) return null;
            decimal fallback = args.Count >= 3 && NumberText.TryToDecimal(args[2], out var fb) ? fb : 0m;
            if (args[0] == null || args[1] == null) return fallback;
            if (!NumberText.TryToDecimal(args[0], out var num) || !NumberText.TryToDecimal(args[1], out var den)) return fallback;
            if (den == 0m) return fallback;
            return NumericResult.Quotient(args[0], args[1], num / den);
        }

        private static object? AgeBucket(List<object?> args, IExecutionContext ctx)
        {
            if (args.Count < 1 || args[0] == null) return null;
            if (!NumberText.TryToDecimal(args[0], out var days)) return null;

            if (days < 0m) return "Current";
            if (days <= 30m) return "0-30";
            if (days <= 60m) return "31-60";
            if (days <= 90m) return "61-90";
            if (days <= 120m) return "91-120";
            return "120+";
        }

        private static object? ValueBucket(List<object?> args, IExecutionContext ctx)
        {
            if (args.Count < 3 || args[0] == null) return null;
            if (!NumberText.TryToDecimal(args[0], out var val)) return null;

            var thresholdStrs = args[1]?.ToString()?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? Array.Empty<string>();
            var labelStrs = args[2]?.ToString()?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? Array.Empty<string>();

            var thresholds = new List<decimal>();
            foreach (var t in thresholdStrs)
            {
                if (NumberText.TryParse(t, System.Globalization.NumberStyles.Number, out var d)) thresholds.Add(d);
            }

            if (thresholds.Count == 0 || labelStrs.Length == 0) return null;

            for (int i = 0; i < thresholds.Count; i++)
            {
                if (val <= thresholds[i])
                {
                    return i < labelStrs.Length ? labelStrs[i] : labelStrs.Last();
                }
            }

            return labelStrs.Length > thresholds.Count ? labelStrs[thresholds.Count] : labelStrs.Last();
        }
    }
}
