using System;
using System.Collections.Concurrent;
using System.Globalization;
using ETL_SQL.Core.Common;

namespace ETL_SQL.Core.Data;

/// <summary>
/// The type that a column was declared with, by its table, its CAST or its source (#634). It says what the column holds
/// and never converts a value. A column without one is a column whose type nobody declared: look at its values.
/// </summary>
/// <param name="Type">The catalog entry.</param>
/// <param name="Text">The declaration, in one spelling: <c>DECIMAL(10,2)</c>.</param>
/// <param name="Length">The 50 of VARCHAR(50), the 10 of DECIMAL(10,2) or the 3 of DATETIME2(3). Null for no limit.</param>
/// <param name="Scale">The 2 of DECIMAL(10,2).</param>
public sealed record DeclaredType(CatalogType Type, string Text, int? Length, int? Scale)
{
    private static readonly ConcurrentDictionary<string, DeclaredType?> s_byName = new(StringComparer.OrdinalIgnoreCase);

    // A digit limit such as INT(5,+) is a rule of the table, not a type, so it is left out.
    private bool HasLimit => Length != null;

    /// <summary>The declared type that a name means. Null for a name such as ANY, and for one the catalog does not have.</summary>
    public static DeclaredType? Of(string? name) => string.IsNullOrWhiteSpace(name) ? null : s_byName.GetOrAdd(name, Parse);

    /// <summary>The same type when both sides have it. Null otherwise, because one name would be wrong for some values.</summary>
    public static DeclaredType? Common(DeclaredType? left, DeclaredType? right) => left is not null && left == right ? left : null;

    /// <summary>
    /// Whether the value is one that this type has. A protected value of a type with a limit is not: its length can't be
    /// seen without opening it.
    /// </summary>
    public bool Holds(object? value)
    {
        if (value is null or DBNull) return true;
        // SQL Server and MySQL return a DATE as a moment at midnight, which is the same day.
        if (value is DateTime day && Type.ValueType == typeof(DateOnly)) return day.TimeOfDay == TimeSpan.Zero;
        if (ProtectedValue.TypeOf(value) != Type.ValueType) return false;
        if (!HasLimit) return true;
        return value switch
        {
            decimal number => Fits(number),
            string text => text.Length <= Length || Characters.Count(text) <= Length,
            byte[] bytes => bytes.Length <= Length,
            DateTime moment => HasPrecision(moment.Ticks),
            DateTimeOffset moment => HasPrecision(moment.Ticks),
            TimeSpan time => HasPrecision(time.Ticks),
            _ => false
        };
    }

    public bool Equals(DeclaredType? other) => other is not null && Text == other.Text;

    public override int GetHashCode() => Text.GetHashCode(StringComparison.Ordinal);

    public override string ToString() => Text;

    private bool Fits(decimal number)
    {
        var scale = Scale ?? 0;
        if (scale < 28 && decimal.Round(number, scale) != number) return false;
        var whole = Length!.Value - scale;
        return whole >= 29 || decimal.Truncate(Math.Abs(number)) is 0m
            || decimal.Truncate(Math.Abs(number)).ToString(CultureInfo.InvariantCulture).Length <= whole;
    }

    private bool HasPrecision(long ticks)
    {
        for (var digits = Length!.Value; digits < 7; digits++)
        {
            if (ticks % 10 != 0) return false;
            ticks /= 10;
        }
        return true;
    }

    private static DeclaredType? Parse(string name)
    {
        if (TypeCatalog.Find(name) is not { } type) return null;
        var start = name.IndexOf('(');
        var plain = (start < 0 ? name : name[..start]).Trim().ToUpperInvariant();
        if (start < 0 || !TakesLimit(type)) return new DeclaredType(type, plain, null, null);

        var parts = name[(start + 1)..].TrimEnd(' ', ')').Split(',');
        // VARCHAR(MAX) has no limit.
        if (!Number(parts[0], out var length)) return new DeclaredType(type, plain, null, null);
        if (type.ValueType != typeof(decimal)) return new DeclaredType(type, $"{plain}({length})", length, null);
        var scale = parts.Length > 1 && Number(parts[1], out var digits) ? digits : 0;
        return new DeclaredType(type, $"{plain}({length},{scale})", length, scale);
    }

    private static bool TakesLimit(CatalogType type) =>
        type.ValueType == typeof(decimal) || type.ValueType == typeof(string) || type.ValueType == typeof(byte[])
        || type.ValueType == typeof(DateTime) || type.ValueType == typeof(DateTimeOffset) || type.ValueType == typeof(TimeSpan);

    private static bool Number(string text, out int number) =>
        int.TryParse(text, NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite, CultureInfo.InvariantCulture, out number);
}
