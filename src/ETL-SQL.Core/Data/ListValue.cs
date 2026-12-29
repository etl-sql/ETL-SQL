using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using ETL_SQL.Data;

namespace ETL_SQL.Core.Data;

/// <summary>
/// A list as a value: <c>[1, 2]</c> or <c>(a, b)</c>. A plain .NET list compares by reference and has its type name as
/// text, so any two lists looked equal in a condition, and never were in a group (#371, #372).
/// </summary>
public sealed class ListValue : List<object?>, IEquatable<ListValue>, IComparable
{
    private static readonly JsonWriterOptions s_json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public ListValue(IEnumerable<object?> items) : base(items) { }

    /// <summary>The value as a list, also when it is an array from a database, or null when it is not a list.</summary>
    public static ListValue? Of(object? value) => value switch
    {
        ListValue list => list,
        byte[] => null,
        IList items => new ListValue(items.Cast<object?>()),
        _ => null
    };

    /// <summary>Whether two lists hold the same items, or null when a NULL item leaves that open.</summary>
    public static bool? AreEqual(IList left, IList right, Func<object?, object?, bool> equal)
    {
        if (left.Count != right.Count) return false;
        bool? result = true;
        for (var i = 0; i < left.Count; i++)
        {
            var (a, b) = (left[i], right[i]);
            bool? same = a.IsNull() || b.IsNull() ? null
                : Of(a) is { } innerLeft && Of(b) is { } innerRight ? AreEqual(innerLeft, innerRight, equal)
                : equal(a, b);
            if (same == false) return false;
            result = same == null ? null : result;
        }
        return result;
    }

    /// <summary>
    /// The order of two lists, which the first different item decides. Null when that item is NULL and
    /// <paramref name="nullIsUnknown"/>; otherwise NULL comes first.
    /// </summary>
    public static int? Compare(IList left, IList right, Func<object?, object?, int> compare, bool nullIsUnknown = false)
    {
        for (var i = 0; i < Math.Min(left.Count, right.Count); i++)
        {
            var (a, b) = (left[i], right[i]);
            if (nullIsUnknown && (a.IsNull() || b.IsNull())) return null;
            var order = Of(a) is { } innerLeft && Of(b) is { } innerRight
                ? Compare(innerLeft, innerRight, compare, nullIsUnknown)
                : compare(a, b);
            if (order != 0) return order;
        }
        return left.Count.CompareTo(right.Count);
    }

    /// <summary>The list as a key: equal items of different number types are the same key.</summary>
    public ListValue Normalized() => new(this.Select(CompoundKey.NormalizeValue));

    public bool SameItems(ListValue other, bool caseSensitive)
    {
        if (Count != other.Count) return false;
        for (var i = 0; i < Count; i++)
        {
            var same = (this[i], other[i]) switch
            {
                (byte[] a, byte[] b) => a.AsSpan().SequenceEqual(b),
                (string a, string b) => string.Equals(a, b, caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase),
                (ListValue a, ListValue b) => a.SameItems(b, caseSensitive),
                var (a, b) => Equals(a, b)
            };
            if (!same) return false;
        }
        return true;
    }

    public int HashOf(bool caseSensitive)
    {
        var hash = new HashCode();
        hash.Add(Count);
        foreach (var item in this)
        {
            if (item is byte[] bytes) CompoundKey.AddBinaryToHash(ref hash, bytes);
            else if (item is string text) hash.Add(text, caseSensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
            else if (item is ListValue list) hash.Add(list.HashOf(caseSensitive));
            else hash.Add(item);
        }
        return hash.ToHashCode();
    }

    public bool Equals(ListValue? other) => other != null && SameItems(other, caseSensitive: true);

    public override bool Equals(object? obj) => Equals(obj as ListValue);

    public override int GetHashCode() => HashOf(caseSensitive: true);

    public int CompareTo(object? obj) => EvaluationUtils.CompareConstants(this, obj);

    /// <summary>The list as JSON, which <c>CAST(... AS LIST)</c> reads back.</summary>
    public override string ToString()
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, s_json)) Write(writer, this);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void Write(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case null or DBNull: writer.WriteNullValue(); break;
            case bool flag: writer.WriteBooleanValue(flag); break;
            case double.NaN or double.PositiveInfinity or double.NegativeInfinity or float.NaN or float.PositiveInfinity or float.NegativeInfinity:
                writer.WriteStringValue(TypeConverter.ToInvariantText(value));
                break;
            case byte or sbyte or short or ushort or int or uint or long or ulong or decimal or double or float:
                writer.WriteRawValue(TypeConverter.ToInvariantText(value)!);
                break;
            case JsonElement json: json.WriteTo(writer); break;
            case IDictionary map:
                writer.WriteStartObject();
                foreach (DictionaryEntry entry in map)
                {
                    writer.WritePropertyName(entry.Key.ToString()!);
                    Write(writer, entry.Value);
                }
                writer.WriteEndObject();
                break;
            default:
                if (Of(value) is { } list)
                {
                    writer.WriteStartArray();
                    foreach (var item in list) Write(writer, item);
                    writer.WriteEndArray();
                }
                else
                {
                    writer.WriteStringValue(TypeConverter.ToInvariantText(value));
                }
                break;
        }
    }
}
