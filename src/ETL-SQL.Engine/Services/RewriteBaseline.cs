using System;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Data;

namespace ETL_SQL.Engine.Services;

/// <summary>
/// #260: remembers the rows that an UPDATE, DELETE or MERGE read from the table it is about to write back, so that the
/// destination can prove nothing changed in between. It keeps a row count and the sum of the row hashes, because a
/// database may return the same rows in another order.
/// </summary>
internal sealed class RewriteBaseline
{
    private long _rows;
    private UInt128 _sum;
    private string? _columns;

    /// <summary>Passes the batches on. Each is hashed first, because the caller changes its rows in place.</summary>
    public async IAsyncEnumerable<DataTable> Observe(
        IAsyncEnumerable<DataTable> batches, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var batch in batches.WithCancellation(cancellationToken))
        {
            Add(batch);
            yield return batch;
        }
    }

    /// <summary>The check a destination runs on its current rows before it removes them.</summary>
    public CurrentRowsCheck CheckFor(string table) => async (currentRows, cancellationToken) =>
    {
        var current = new RewriteBaseline();
        await foreach (var batch in currentRows.WithCancellation(cancellationToken)) current.Add(batch);
        if (!Matches(current)) throw new DestinationChangedException(table);
    };

    internal void Add(DataTable batch)
    {
        // A source without rows may return an empty batch or none at all.
        if (batch.Rows.Count == 0) return;
        var columns = batch.ColumnNames;
        _columns = string.Join('\u001f', columns);
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        foreach (var row in batch.Rows)
        {
            buffer.SetLength(0);
            foreach (var column in columns) Write(writer, row[column]);
            writer.Flush();
            SHA256.HashData(buffer.GetBuffer().AsSpan(0, (int)buffer.Length), hash);
            unchecked { _sum += BinaryPrimitives.ReadUInt128LittleEndian(hash); }
            _rows++;
        }
    }

    internal bool Matches(RewriteBaseline other) =>
        _rows == other._rows && _sum == other._sum && string.Equals(_columns, other._columns, StringComparison.Ordinal);

    /// <summary>Both reads come from the same connector, so equal values have equal types. Each value is written with its type and length.</summary>
    private static void Write(BinaryWriter writer, object? value)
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
