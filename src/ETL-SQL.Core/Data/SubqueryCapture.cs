using System;
using System.Collections.Generic;

namespace ETL_SQL.Core.Data;

/// <summary>
/// What a cached subquery answer depends on: the outer values it read, and the CTEs that were visible. The values must
/// be the same in type and content. A <see cref="ETL_SQL.Data.CompoundKey"/> treats '1.0' and '1' as equal, and they gave
/// each other's answer (#362).
/// </summary>
public sealed class SubqueryCapture(long cteScopeId, IReadOnlyList<string> names, IReadOnlyList<object?> values) : IEquatable<SubqueryCapture>
{
    private readonly long _cteScopeId = cteScopeId;
    private readonly IReadOnlyList<string> _names = names;
    private readonly IReadOnlyList<object?> _values = values;

    public bool Equals(SubqueryCapture? other)
    {
        if (other is null || _cteScopeId != other._cteScopeId || _names.Count != other._names.Count) return false;
        for (int i = 0; i < _names.Count; i++)
        {
            if (!string.Equals(_names[i], other._names[i], StringComparison.OrdinalIgnoreCase) || !Same(_values[i], other._values[i]))
                return false;
        }
        return true;
    }

    public override bool Equals(object? obj) => Equals(obj as SubqueryCapture);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(_cteScopeId);
        // By index: this runs for every outer row, and foreach makes an object for each list.
        for (int i = 0; i < _names.Count; i++)
        {
            hash.Add(_names[i], StringComparer.OrdinalIgnoreCase);
            var value = _values[i];
            if (value is byte[] bytes) hash.AddBytes(bytes);
            else hash.Add(value);
        }
        return hash.ToHashCode();
    }

    /// <summary>A type this does not know compares by its own rule, or by reference, which only costs a cache miss.</summary>
    private static bool Same(object? left, object? right) => (left, right) switch
    {
        (null, null) => true,
        (null, _) or (_, null) => false,
        (byte[] a, byte[] b) => a.AsSpan().SequenceEqual(b),
        // 1.0 and 1.00, and 0.0 and -0.0, are equal but print differently.
        (decimal a, decimal b) => a == b && a.Scale == b.Scale,
        (double a, double b) => BitConverter.DoubleToInt64Bits(a) == BitConverter.DoubleToInt64Bits(b),
        (float a, float b) => BitConverter.SingleToInt32Bits(a) == BitConverter.SingleToInt32Bits(b),
        (DateTimeOffset a, DateTimeOffset b) => a.EqualsExact(b),
        (DateTime a, DateTime b) => a == b && a.Kind == b.Kind,
        _ => left.GetType() == right.GetType() && left.Equals(right),
    };
}
