namespace ETL_SQL.Core.Data;

/// <summary>
/// The type of a calculated number (#467). A division drops the fraction only if both sides are integers, and a DECIMAL without
/// a decimal place counts as an integer, because a whole number in a script is one. So a result that is whole must show that it
/// is not an integer: a calculation with FLOAT or REAL gives FLOAT, and one with DECIMAL or MONEY keeps a decimal place.
/// </summary>
// COMPAT_BREAK: 0.24 — such a result was an integer, so SUM(money) / 7 dropped the fraction when the sum was whole.
public static class NumericResult
{
    public static bool IsFloat(object? value) => value is double or float;

    /// <summary>True for a whole number, and for a DECIMAL without a decimal place.</summary>
    public static bool IsInteger(object? value) =>
        value is int or long or short or byte or sbyte or uint or ulong or ushort || value is decimal { Scale: 0 };

    /// <summary>A DECIMAL that is not an integer, such as 10.0.</summary>
    public static decimal KeepPlace(decimal value) => value.Scale == 0 ? value * 1.0m : value;

    /// <summary>The FLOAT result of a function such as SQRT, with the 15 digits that are exact.</summary>
    public static object Float(double value) => ToFloat((decimal)value);

    /// <summary>A value to add up. Text is no integer, whatever number it holds.</summary>
    public static decimal Operand(object? value)
    {
        var number = NumberText.ToDecimal(value);
        return value is string ? KeepPlace(number) : number;
    }

    /// <summary>The result of rounding: an integer stays one, and FLOAT stays FLOAT.</summary>
    public static object Rounded(object? input, decimal result) =>
        IsFloat(input) ? ToFloat(result) : IsInteger(input) ? result : KeepPlace(result);

    /// <summary>A sum, or another result that has the type of its input.</summary>
    public static object Of(decimal value, bool isFloat) => isFloat ? ToFloat(value) : value;

    /// <summary>A division that never drops the fraction, as in SAFE_DIVIDE. Its result is no integer.</summary>
    public static object Quotient(object? left, object? right, decimal quotient) =>
        IsFloat(left) || IsFloat(right) ? ToFloat(quotient) : KeepPlace(quotient);

    // DECIMAL and FLOAT can both hold -0, which would print as "-0".
    private static double ToFloat(decimal value) => value == 0m ? 0d : (double)value;

    public static object Average(decimal sum, long count, bool isFloat)
    {
        var average = sum / count;
        return isFloat ? ToFloat(average) : KeepPlace(average);
    }
}
