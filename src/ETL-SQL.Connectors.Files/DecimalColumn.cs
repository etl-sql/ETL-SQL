using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;

namespace ETL_SQL.Connectors.Files;

/// <summary>#636: a file format with an exact decimal type fixes the number of digits of a column. An ETL-SQL decimal has its own for each value.</summary>
internal static class DecimalColumn
{
    /// <summary>The most digits that other tools read, such as Spark.</summary>
    public const int Precision = 38;

    /// <summary>The largest decimal type of the formats, with 256 bits. A file that claims more is damaged or meant to do harm.</summary>
    private const int MostDigits = 76;

    private const int UsualScale = 18;

    /// <summary>
    /// The digits after the point for a column of a new file: 18, or more if its type or its first rows need them. Large
    /// numbers leave room for fewer.
    /// </summary>
    public static int ScaleFor(DeclaredType? declared, IEnumerable<object?> firstValues)
    {
        var scale = Math.Max(UsualScale, declared?.Scale ?? 0);
        var whole = declared is { Length: { } digits, Scale: { } after } ? digits - after : 0;
        foreach (var value in firstValues)
        {
            if (value is not decimal number) continue;
            scale = Math.Max(scale, DigitsAfterPoint(number));
            whole = Math.Max(whole, DigitsBeforePoint(number));
        }
        return Math.Min(scale, Precision - whole);
    }

    /// <summary>The size comes from a file, and a power of ten as large as it says could need all the memory.</summary>
    public static void CheckSize(int precision, int scale, string column)
    {
        if (precision is < 1 or > MostDigits || scale < 0 || scale > precision)
            throw new ExecutionException($"{column} has the size DECIMAL({precision},{scale}), which is not supported. The most is {MostDigits} digits.");
    }

    /// <summary>Whether a column of this size holds the number without changing it.</summary>
    public static bool Holds(int precision, int scale, decimal number) =>
        (number.Scale <= scale || DigitsAfterPoint(number) <= scale) && DigitsBeforePoint(number) <= precision - scale;

    /// <summary>The CAST that makes a number fit, for the message about one that does not.</summary>
    public static string Instead(int precision, int scale, decimal number) =>
        DigitsBeforePoint(number) <= precision - scale ? $"DECIMAL({precision},{scale})" : "VARCHAR";

    /// <summary>The number without its point, for a column with <paramref name="scale"/> digits after it.</summary>
    public static BigInteger Unscaled(decimal number, int scale)
    {
        Span<int> bits = stackalloc int[4];
        decimal.GetBits(number, bits);
        var digits = new BigInteger(new decimal(bits[0], bits[1], bits[2], number < 0, 0));
        return number.Scale <= scale ? digits * BigInteger.Pow(10, scale - number.Scale) : digits / BigInteger.Pow(10, number.Scale - scale);
    }

    /// <summary>The number that a file holds, if an ETL-SQL decimal has room for all its digits.</summary>
    /// <param name="problem">
    /// Why it has no room, to go after the name of the column. Null if the number is right. The caller makes the error, so
    /// that no text is built for each value.
    /// </param>
    public static decimal ToDecimal(BigInteger unscaled, int scale, out string? problem)
    {
        problem = null;
        if (unscaled.IsZero) return new decimal(0, 0, 0, isNegative: false, (byte)Math.Clamp(scale, 0, 28));
        if (scale is < -MostDigits or > MostDigits || unscaled.GetByteCount() > 256 / 8)
        {
            problem = OutOfRange;
            return 0;
        }
        if (scale < 0)
        {
            unscaled *= BigInteger.Pow(10, -scale);
            scale = 0;
        }

        // Only zeros at the end can go: more than 28 digits after the point, or more than 96 bits.
        while (scale > 0 && (scale > 28 || BigInteger.Abs(unscaled) > MaxDigits))
        {
            var (shorter, rest) = BigInteger.DivRem(unscaled, 10);
            if (!rest.IsZero)
            {
                problem = scale > 28
                    ? "has fractional precision beyond the 28-digit decimal limit and cannot be represented without precision loss."
                    : OutOfRange;
                return 0;
            }
            unscaled = shorter;
            scale--;
        }

        var digits = BigInteger.Abs(unscaled);
        if (digits > MaxDigits)
        {
            problem = OutOfRange;
            return 0;
        }

        // Extract its words without allocating shifted BigIntegers per row.
        Span<int> bits = stackalloc int[4];
        decimal.GetBits((decimal)digits, bits);
        return new decimal(bits[0], bits[1], bits[2], unscaled.Sign < 0, (byte)scale);
    }

    private const string OutOfRange = "exceeds the supported 96-bit decimal range and cannot be represented without precision loss.";

    private static readonly BigInteger MaxDigits = (BigInteger.One << 96) - 1;

    private static int DigitsAfterPoint(decimal number)
    {
        int scale = number.Scale;
        while (scale > 0 && decimal.Round(number, scale - 1) == number) scale--;
        return scale;
    }

    private static int DigitsBeforePoint(decimal number)
    {
        var size = Math.Abs(number);
        var digits = 0;
        while (digits < PowersOfTen.Length && size >= PowersOfTen[digits]) digits++;
        return digits;
    }

    private static readonly decimal[] PowersOfTen = [.. Enumerable.Range(0, 29).Select(power => (decimal)BigInteger.Pow(10, power))];
}
