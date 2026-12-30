using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;

namespace ETL_SQL.Data;

/// <summary>Tells whether a row still has the values that a statement read (#260, #342).</summary>
public static class RowFingerprint
{
    /// <summary>The fingerprint of named values, in any order.</summary>
    public static string Of(IEnumerable<KeyValuePair<string, object?>> values)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        foreach (var (name, value) in values.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            writer.Write(name);
            Write(writer, value);
        }
        writer.Flush();
        return Convert.ToHexString(SHA256.HashData(buffer.GetBuffer().AsSpan(0, (int)buffer.Length)));
    }

    /// <summary>Both reads come from the same connector, so equal values have equal types. Each value is written with its type and length.</summary>
    public static void Write(BinaryWriter writer, object? value)
    {
        if (value is null or DBNull)
        {
            writer.Write((byte)0);
            return;
        }

        writer.Write((byte)1);
        writer.Write(value.GetType().Name);
        switch (value)
        {
            case string text: writer.Write(text); break;
            case byte[] bytes: writer.Write(bytes.Length); writer.Write(bytes); break;
            case double number: writer.Write(number); break;
            case float number: writer.Write(number); break;
            // Their default text drops fractions of a second.
            case DateTime or DateTimeOffset or TimeOnly: writer.Write(((IFormattable)value).ToString("O", CultureInfo.InvariantCulture)); break;
            case IDictionary map:
                writer.Write(map.Count);
                foreach (var key in map.Keys.Cast<object>().OrderBy(k => k.ToString(), StringComparer.Ordinal))
                {
                    Write(writer, key);
                    Write(writer, map[key]);
                }
                break;
            case IFormattable formattable: writer.Write(formattable.ToString(null, CultureInfo.InvariantCulture)); break;
            case IEnumerable items:
                foreach (var item in items) Write(writer, item);
                writer.Write((byte)2);
                break;
            default:
                var plain = value.ToString();
                // The type has no text of its own, which would make every value look the same.
                writer.Write(plain is null || plain == value.GetType().ToString() ? JsonSerializer.Serialize(value, value.GetType()) : plain);
                break;
        }
    }
}
