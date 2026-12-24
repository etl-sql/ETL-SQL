using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using ETL_SQL.Data;

namespace ETL_SQL.Core.Data;
/// <summary>
/// Represents the cached result of a subquery. 
/// Supports both scalar values and large row-streams (with optional spill-to-disk).
/// </summary>
public sealed class SubqueryResult : IAsyncDisposable
{
    /// <summary>The scalar value of the subquery (for SELECT list or WHERE comparison).</summary>
    public object? ScalarValue { get; }

    /// <summary>A hash set of values for optimized IN-clause lookups.</summary>
    public HashSet<object?>? InSet { get; }

    /// <summary>The full row-set of the subquery (for complex stream processing).</summary>
    public InMemoryDataSource? StreamData { get; }

    /// <summary>True if this result represents a single scalar value.</summary>
    public bool IsScalar => StreamData == null && InSet == null;

    public long MemoryUsageBytes
    {
        get
        {
            if (ScalarValue != null) return 128; // fixed overhead
            if (InSet != null) return InSet.Count * 64L; // rough estimate per entry
            if (StreamData != null) return StreamData.MemoryUsageBytes;
            return 0;
        }
    }

    public SubqueryResult(object? scalarValue)
    {
        ScalarValue = scalarValue;
    }

    public SubqueryResult(HashSet<object?> inSet)
    {
        InSet = inSet;
    }

    public SubqueryResult(InMemoryDataSource streamData)
    {
        StreamData = streamData;
    }

    public async ValueTask DisposeAsync()
    {
        if (StreamData != null)
        {
            await StreamData.DisposeAsync();
        }
    }
}

/// <summary>
/// Comparer for subquery result sets that follows "soft equality" rules 
/// (e.g., 1 == 1.0 == "1") for stable hashing in cached sets.
/// </summary>
public class CanonicalEqualityComparer : IEqualityComparer<object?>
{
    public static readonly CanonicalEqualityComparer Instance = new();

    public new bool Equals(object? x, object? y)
    {
        return EvaluationUtils.IsSoftEqual(x, y);
    }

    public int GetHashCode(object? obj)
    {
        obj = ProtectedValue.Reveal(obj, RevealCapability.Computation);
        if (obj == null || obj == DBNull.Value) return 0;

        // Normalize to a canonical form for stable hashing
        if (ListValue.Of(obj) is { } list)
        {
            var hash = new HashCode();
            foreach (var item in list) hash.Add(GetHashCode(item));
            return hash.ToHashCode();
        }
        if (obj is decimal d) return d.GetHashCode();
        if (obj is int i) return ((decimal)i).GetHashCode();
        if (obj is long l) return ((decimal)l).GetHashCode();
        if (obj is double dbl) return ValueComparison.TryToDecimal(dbl, out var wide) ? wide.GetHashCode() : dbl.GetHashCode();
        if (obj is float f) return ValueComparison.TryToDecimal(f, out var narrow) ? narrow.GetHashCode() : ((double)f).GetHashCode();
        if (obj is bool b) return (b ? 1m : 0m).GetHashCode();

        if (decimal.TryParse(Convert.ToString(obj, System.Globalization.CultureInfo.InvariantCulture), System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var m)) return m.GetHashCode();

        if (obj is DateTime dt) return dt.GetHashCode();
        if (ValueComparison.TryToInstant(obj, out var dt2)) return dt2.GetHashCode();

        // Text that equals a BIT must land where the BIT does.
        return obj.ToString()?.ToLowerInvariant() switch
        {
            null => 0,
            "on" or "true" => 1m.GetHashCode(),
            "off" or "false" => 0m.GetHashCode(),
            var text => text.GetHashCode()
        };
    }
}
