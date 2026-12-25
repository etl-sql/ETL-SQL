using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Apache.Arrow;
using Apache.Arrow.Arrays;
using Apache.Arrow.Ipc;
using Apache.Arrow.Types;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Spill;
using ETL_SQL.Data;
using ETL_SQL.Engine.Engines;

namespace ETL_SQL.Engine.Spill;

/// <summary>
/// The Arrow spill format. A file is one or more Arrow streams ("sections") with the same columns. Within a section every
/// column has one type of the <see cref="TypeCatalog"/>, so nothing is converted. When the values stop having that
/// type, the writer starts a new section.
/// </summary>
public partial class SpillStore
{
    private static class ArrowFormat
    {
        public const string VersionKey = "etlsql.spill.schema_version";
        // Version 1 stored DATETIME in microseconds, and the type of the first value for a whole column.
        public const string Version = "2";
        public const string Version1 = "1";
        public const char AliasSeparator = '\x1F';
        public const byte NextSection = 1;

        public static string TypeKey(int column) => $"etlsql.spill.column.{column}.logical_type";
        public static string AliasesKey(int column) => $"etlsql.spill.column.{column}.aliases";
    }

    private class ArrowSpillWriter : ISpillWriter, IColumnarSpillWriter, IFaultableSpillWriter
    {
        // The 16 bytes of a decimal, which keep its scale. Arrow's own decimal has one scale for the whole column.
        private static readonly FixedSizeBinaryType BinaryDecimalType = new(16);
        private static readonly DictionaryType StringDictionaryType = new(Int32Type.Default, StringType.Default, ordered: false);
        private const int DictionaryMinNonNullRows = 64;
        private const int DictionaryMaxCardinality = 1024;
        private const double DictionaryMaxDistinctRatio = 0.25;
        private readonly FileStream _fileStream;
        private readonly AuthenticatedSpillEncryption.FramedEncryptionWriter? _encryptionWriter;
        private bool _disposed;
        private bool _faulted;
        public void MarkFaulted() => _faulted = true;
        private readonly GZipStream? _gzipStream;
        private readonly Stream _payloadStream;
        private readonly IExecutionContext _context;
        private readonly string _chunkName;
        private readonly int _flushBatchSize;
        private readonly long _flushBatchBytes;

        // Set by the first row or batch.
        private string[]? _names;
        private string[]?[] _aliases = [];

        // The open section.
        private ArrowStreamWriter? _arrowWriter;
        private Schema? _schema;
        private string[] _types = [];
        // A column that held only NULL so far. It has no type yet, so it may still get one.
        private bool[] _onlyNull = [];

        private readonly List<object?[]> _buffer = new();
        private readonly Stack<object?[]> _slotPool = new();
        private long _bufferedBytes;

        public string ChunkName => _chunkName;
        public long BytesWritten { get; private set; }

        public ArrowSpillWriter(
            string path,
            string chunkName,
            byte[] key,
            IExecutionContext context,
            bool encrypt,
            bool compress,
            int flushBatchSize,
            CompressionLevel compressionLevel = CompressionLevel.Optimal,
            long flushBatchBytes = SpillFanOut.DefaultTargetBatchBytes)
        {
            _chunkName = chunkName;
            _context = context;
            _flushBatchSize = Math.Max(1, flushBatchSize);
            _flushBatchBytes = flushBatchBytes > 0 ? Math.Max(4096L, flushBatchBytes) : 0;
            _fileStream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 4096, useAsync: true);

            try
            {
                Stream current = _fileStream;

                if (encrypt)
                {
                    int maxFrameBytes = _flushBatchBytes > 0
                        ? (int)Math.Clamp(_flushBatchBytes, 16 * 1024L, AuthenticatedSpillEncryption.DefaultMaxFramePlaintextBytes)
                        : AuthenticatedSpillEncryption.DefaultMaxFramePlaintextBytes;
                    _encryptionWriter = AuthenticatedSpillEncryption.CreateWriter(_fileStream, key, chunkName, 2, compress, context.CancellationToken, maxFrameBytes);
                    current = _encryptionWriter;
                }

                if (compress)
                {
                    _gzipStream = new GZipStream(current, compressionLevel, leaveOpen: true);
                    current = _gzipStream;
                }

                _payloadStream = current;
            }
            catch
            {
                _gzipStream?.Dispose();
                _encryptionWriter?.Dispose();
                _fileStream.Dispose();
                throw;
            }
        }

        public async Task WriteRowAsync(Row row)
        {
            try
            {
                // Snapshot values immediately into a pooled slot — callers may mutate the row after
                // WriteRowAsync returns (e.g. PartitionStreamMultiSet stamps __SET_IDX across iterations).
                if (_names == null) SetColumns(SnapshotRow(row));

                _buffer.Add(CaptureRowSlot(row));
                _bufferedBytes += row.EstimateHeapBytes();

                if (_context.Telemetry != null)
                {
                    // Row.ColumnCount, not Row.Columns.Count — the Columns property materializes a
                    // fresh dictionary per access, which on this per-row path was measurable churn.
                    long inc = row.ColumnCount * 16L;
                    _context.Telemetry.TotalSpilledBytes += inc;
                    BytesWritten += inc;
                    ETL_SQL.Core.Governance.OperationPolicyBoundary.EnforceSpillCeiling(
                        _context, _context.Telemetry.TotalSpilledBytes);
                }

                if (_buffer.Count >= _flushBatchSize || (_flushBatchBytes > 0 && _bufferedBytes >= _flushBatchBytes))
                    await FlushBatchAsync();
            }
            catch
            {
                _faulted = true;
                throw;
            }
        }

        private object?[] CaptureRowSlot(Row row)
        {
            int width = _names!.Length;
            var slot = _slotPool.Count > 0 ? _slotPool.Pop() : new object?[width];
            var schema = row.Schema;
            if (schema != null
                && ReferenceEquals(schema, _snapshotSourceSchema)
                && !row.HasDynamicColumns
                && _snapshotDynamicNames.Length == 0
                && schema.ColumnCount == width)
            {
                for (int i = 0; i < width; i++) slot[i] = row[i];
                return slot;
            }

            for (int c = 0; c < width; c++)
                slot[c] = row.TryGetValue(_names[c], out var v) ? v : null;
            return slot;
        }

        private void SetColumns(Row row)
        {
            _names = row.Columns.Keys.ToArray();
            _aliases = _names
                .Select(name => row.Schema?.EnumerateAliasesOf(name).ToArray() is { Length: > 0 } aliases ? aliases : null)
                .ToArray();
        }

        // Snapshot plan, rebuilt when the incoming schema or dynamic-column layout changes.
        // Canonical columns and stable dynamic marker columns are written physically; schema
        // aliases (e.g. "l.id" → slot 0) travel in Arrow schema metadata rather than duplicating
        // column payloads on disk.
        private ETL_SQL.Data.TableSchema? _snapshotSourceSchema;
        private ETL_SQL.Data.TableSchema? _snapshotExpandedSchema;
        private string[] _snapshotDynamicNames = System.Array.Empty<string>();

        private Row SnapshotRow(Row row)
        {
            var schema = row.Schema;
            if (schema == null) return SnapshotRowDynamic(row);

            if (!ReferenceEquals(schema, _snapshotSourceSchema) || !HasSameDynamicLayout(row, schema))
            {
                var names = new List<string>(row.ColumnCount);
                var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < schema.ColumnCount; i++)
                {
                    var name = schema.GetName(i);
                    names.Add(name);
                    seenNames.Add(name);
                }

                var dynamicNames = row.GetColumnNames()
                    .Skip(schema.ColumnCount)
                    .Where(seenNames.Add)
                    .ToArray();
                names.AddRange(dynamicNames);
                var expanded = new ETL_SQL.Data.TableSchema(names);
                schema.CopyAliasesTo(expanded);
                _snapshotExpandedSchema = expanded;
                _snapshotDynamicNames = dynamicNames;
                _snapshotSourceSchema = schema;
            }

            // One values-array copy per row (the snapshot must survive caller mutation) and no
            // per-row dictionaries — this was ~20% of the Gate F round-trip's total allocation
            // (a dynamic-dictionary copy per spilled row; see certification-results/README.md#spill-allocation).
            int canonical = schema.ColumnCount;
            var values = new object?[canonical + _snapshotDynamicNames.Length];
            for (int i = 0; i < canonical; i++) values[i] = row[i];
            for (int i = 0; i < _snapshotDynamicNames.Length; i++)
            {
                row.TryGetValue(_snapshotDynamicNames[i], out var value);
                values[canonical + i] = value;
            }
            return new Row(_snapshotExpandedSchema!, values);
        }

        private bool HasSameDynamicLayout(Row row, ETL_SQL.Data.TableSchema schema)
            => row.ColumnCount - schema.ColumnCount == _snapshotDynamicNames.Length
                && row.HasDynamicColumnLayout(_snapshotDynamicNames);

        private static Row SnapshotRowDynamic(Row row)
        {
            var copy = new Row();
            foreach (var kvp in row.Columns) copy[kvp.Key] = kvp.Value;
            // Expand schema aliases (e.g. "R.Id" → slot 0) into real dynamic entries so they
            // survive Arrow serialization. row.Columns only returns canonical names; aliases are
            // lost on round-trip, breaking join conditions that reference qualified names.
            if (row.Schema != null)
            {
                for (int i = 0; i < row.Schema.ColumnCount; i++)
                {
                    var canon = row.Schema.GetName(i);
                    foreach (var alias in row.Schema.EnumerateAliasesOf(canon))
                        if (!copy.HasColumn(alias))
                            copy[alias] = row[i];
                }
            }
            return copy;
        }

        public async Task WriteRowsAsync(IEnumerable<Row> rows)
        {
            try
            {
                long telemetryBytes = 0;
                foreach (var row in rows)
                {
                    if (_names == null) SetColumns(SnapshotRow(row));

                    _buffer.Add(CaptureRowSlot(row));
                    _bufferedBytes += row.EstimateHeapBytes();
                    telemetryBytes += row.ColumnCount * 16L; // allocation-free; see WriteRowAsync
                    if (_buffer.Count >= _flushBatchSize || (_flushBatchBytes > 0 && _bufferedBytes >= _flushBatchBytes))
                        await FlushBatchAsync();
                }

                if (_context.Telemetry != null && telemetryBytes > 0)
                {
                    _context.Telemetry.TotalSpilledBytes += telemetryBytes;
                    BytesWritten += telemetryBytes;
                    ETL_SQL.Core.Governance.OperationPolicyBoundary.EnforceSpillCeiling(
                        _context, _context.Telemetry.TotalSpilledBytes);
                }
            }
            catch
            {
                _faulted = true;
                throw;
            }
        }

        public async Task WriteBatchAsync(ColumnBatch batch)
        {
            ArgumentNullException.ThrowIfNull(batch);
            try
            {
                await FlushBatchAsync();
                await EnsureSectionAsync(batch);

                if (_flushBatchBytes > 0 && batch.RowCount > 1 && batch.AllocatedBytes > _flushBatchBytes)
                {
                    int sliceRows = (int)Math.Clamp(
                        (long)batch.RowCount * _flushBatchBytes / Math.Max(1L, batch.AllocatedBytes),
                        1L,
                        _flushBatchSize);
                    for (int offset = 0; offset < batch.RowCount; offset += sliceRows)
                    {
                        int count = Math.Min(sliceRows, batch.RowCount - offset);
                        using var recordBatch = BuildBatch(batch.Columns, offset, count);
                        await _arrowWriter!.WriteRecordBatchAsync(recordBatch);
                    }
                }
                else
                {
                    using var recordBatch = BuildBatch(batch.Columns, 0, batch.RowCount);
                    await _arrowWriter!.WriteRecordBatchAsync(recordBatch);
                }
                if (_context.Telemetry != null)
                {
                    var increment = batch.AllocatedBytes;
                    _context.Telemetry.TotalSpilledBytes += increment;
                    BytesWritten += increment;
                    ETL_SQL.Core.Governance.OperationPolicyBoundary.EnforceSpillCeiling(
                        _context, _context.Telemetry.TotalSpilledBytes);
                }
            }
            catch
            {
                _faulted = true;
                throw;
            }
        }

        private async Task FlushBatchAsync(bool isFinalFlush = false)
        {
            if (_buffer.Count == 0) return;
            await EnsureSectionAsync(isFinalFlush);

            var columns = new List<IColumnBuffer>(_types.Length);
            try
            {
                for (var i = 0; i < _types.Length; i++)
                {
                    var column = i;
                    try
                    {
                        columns.Add(ColumnBatchAdapter.BuildColumn(_buffer.Count, row => _buffer[row][column], _types[column]));
                    }
                    catch (ExecutionException ex) when (ex.Message.StartsWith(SpillCell.NotSupportedCode, StringComparison.Ordinal))
                    {
                        throw new ExecutionException($"{ex.Message} Column: '{_names![column]}'.", ex);
                    }
                }
                using var batch = BuildBatch(columns, 0, _buffer.Count);
                await _arrowWriter!.WriteRecordBatchAsync(batch);
            }
            finally
            {
                foreach (var column in columns) column.Dispose();
            }
            for (int i = 0; i < _buffer.Count; i++)
            {
                var slot = _buffer[i];
                System.Array.Clear(slot);
                if (_slotPool.Count < _flushBatchSize)
                    _slotPool.Push(slot);
            }
            _buffer.Clear();
            _bufferedBytes = 0;
        }

        /// <summary>Makes sure that the open section fits the buffered rows.</summary>
        private async Task EnsureSectionAsync(bool isFinalFlush)
        {
            var isFirst = _arrowWriter == null;
            var types = new string[_names!.Length];
            var changed = isFirst;
            if (isFirst) _onlyNull = new bool[types.Length];
            for (var i = 0; i < types.Length; i++)
            {
                var column = i;
                var type = ColumnBatchAdapter.InferLogicalType(_buffer.Count, row => _buffer[row][column], out var hasEvidence);
                if (!isFirst)
                {
                    if (!hasEvidence) type = _types[column];
                    // After its second type a column stays mixed. A column that alternates can't start a section each time.
                    else if (!_onlyNull[column] && type != _types[column]) type = TypeCatalog.Mixed;
                    changed |= type != _types[column];
                }
                _onlyNull[column] = !hasEvidence && (isFirst || _onlyNull[column]);
                types[column] = type;
            }
            if (!changed) return;

            // Apache.Arrow 23 writes the dictionary of a column only with its first batch, so a dictionary can be used
            // only when all rows are here.
            var arrowTypes = types.Select((type, column) =>
                isFirst && isFinalFlush && type == "VARCHAR" && ShouldDictionaryEncodeColumn(_buffer, column)
                    ? StringDictionaryType
                    : GetArrowType(ColumnBatchAdapter.GetPhysicalType(type), type)).ToArray();
            await StartSectionAsync(types, arrowTypes, nullable: null);
        }

        /// <summary>Makes sure that the open section fits a native batch.</summary>
        private async Task EnsureSectionAsync(ColumnBatch batch)
        {
            var fields = batch.Schema.Fields;
            if (_names == null)
            {
                _names = fields.Select(field => field.Name).ToArray();
                _aliases = fields.Select(field => field.Aliases is { Count: > 0 } aliases ? aliases.ToArray() : null).ToArray();
            }
            if (!_names.SequenceEqual(fields.Select(field => field.Name), StringComparer.OrdinalIgnoreCase))
                throw new InvalidOperationException("The columns of the batch do not match the columns of the spill file.");

            var arrowTypes = fields.Select(field => GetArrowType(field.ElementType, field.LogicalType)).ToArray();
            if (_arrowWriter != null
                && _types.SequenceEqual(fields.Select(field => field.LogicalType), StringComparer.OrdinalIgnoreCase)
                && _schema!.FieldsList.Select(field => field.DataType.TypeId).SequenceEqual(arrowTypes.Select(type => type.TypeId)))
                return;

            _onlyNull = new bool[fields.Count];
            await StartSectionAsync(
                fields.Select(field => field.LogicalType).ToArray(), arrowTypes, fields.Select(field => field.IsNullable).ToArray());
        }

        private async Task StartSectionAsync(string[] types, IArrowType[] arrowTypes, bool[]? nullable)
        {
            if (_arrowWriter != null)
            {
                await _arrowWriter.WriteEndAsync(CancellationToken.None);
                _arrowWriter.Dispose();
                await _payloadStream.WriteAsync(new[] { ArrowFormat.NextSection });
            }

            var metadata = new Dictionary<string, string> { [ArrowFormat.VersionKey] = ArrowFormat.Version };
            for (var i = 0; i < types.Length; i++)
            {
                metadata[ArrowFormat.TypeKey(i)] = types[i];
                if (_aliases[i] is { } aliases)
                    metadata[ArrowFormat.AliasesKey(i)] = string.Join(ArrowFormat.AliasSeparator, aliases);
            }
            _types = types;
            _schema = new Schema(arrowTypes.Select((type, i) => new Field(_names![i], type, nullable?[i] ?? true)).ToList(), metadata);
            _arrowWriter = new ArrowStreamWriter(_payloadStream, _schema, leaveOpen: true);
            await _arrowWriter.WriteStartAsync(CancellationToken.None);
        }

        private static bool ShouldDictionaryEncodeColumn(List<object?[]> rows, int columnIndex)
        {
            var distinct = new HashSet<string>(StringComparer.Ordinal);
            int nonNull = 0;
            for (int i = 0; i < rows.Count; i++)
            {
                var v = rows[i][columnIndex];
                if (v is null or DBNull) continue;
                if (v is not string s) return false;
                nonNull++;
                if (distinct.Add(s) && distinct.Count > DictionaryMaxCardinality)
                    return false;
            }
            return nonNull >= DictionaryMinNonNullRows
                && distinct.Count > 0
                && distinct.Count <= (int)(nonNull * DictionaryMaxDistinctRatio);
        }

        private static IArrowType GetArrowType(Type elementType, string logicalType)
        {
            if (elementType == typeof(byte) && TypeCatalog.Find(logicalType)?.Name == "BIT") return BooleanType.Default;
            if (elementType == typeof(byte) || elementType == typeof(short)
                || elementType == typeof(int) || elementType == typeof(long)) return Int64Type.Default;
            // The 8 bytes of a DateTime. An Arrow timestamp loses the last digit and the kind.
            if (elementType == typeof(DateTime)) return Int64Type.Default;
            if (elementType == typeof(decimal)) return BinaryDecimalType;
            if (elementType == typeof(double)) return DoubleType.Default;
            if (elementType == typeof(bool)) return BooleanType.Default;
            if (elementType == typeof(byte[])) return BinaryType.Default;
            // As text, because Arrow has no type that keeps the offset of a DATETIMEOFFSET, or a TIME that is
            // negative or longer than a day.
            if (elementType == typeof(string) || elementType == typeof(DateOnly) || elementType == typeof(DateTimeOffset)
                || elementType == typeof(Guid) || elementType == typeof(TimeSpan)) return StringType.Default;
            throw new NotSupportedException($"Native spill writing does not support '{elementType.Name}' columns.");
        }

        private RecordBatch BuildBatch(IReadOnlyList<IColumnBuffer> columns, int startRow, int length)
        {
            var arrays = new List<IArrowArray>(columns.Count);
            for (var i = 0; i < columns.Count; i++)
                arrays.Add(BuildArray(columns[i], startRow, length, _schema!.FieldsList[i].DataType));
            return new RecordBatch(_schema!, arrays, length);
        }

        private static IArrowArray BuildArray(IColumnBuffer column, int startRow, int length, IArrowType type) => column switch
        {
            ColumnBuffer<byte> bits when type is BooleanType => BuildBoolean(bits, startRow, length, bit => bit != 0),
            ColumnBuffer<bool> flags => BuildBoolean(flags, startRow, length, flag => flag),
            ColumnBuffer<byte> bytes => BuildInt64(bytes, startRow, length),
            ColumnBuffer<short> shorts => BuildInt64(shorts, startRow, length),
            ColumnBuffer<int> integers => BuildInt64(integers, startRow, length),
            ColumnBuffer<long> longs => CopyFixed(longs, startRow, length, type),
            ColumnBuffer<DateTime> dates => CopyFixed(dates, startRow, length, type),
            ColumnBuffer<decimal> decimals => CopyFixed(decimals, startRow, length, type),
            ColumnBuffer<double> doubles => CopyFixed(doubles, startRow, length, type),
            ColumnBuffer<DateOnly> days => BuildText(days, startRow, length, "yyyy-MM-dd"),
            ColumnBuffer<DateTimeOffset> moments => BuildText(moments, startRow, length, "O"),
            ColumnBuffer<Guid> ids => BuildText(ids, startRow, length, "D"),
            ColumnBuffer<TimeSpan> times => BuildText(times, startRow, length, "c"),
            Utf8ColumnBuffer text when type is DictionaryType dictionary => BuildUtf8DictionaryArray(text, startRow, length, dictionary),
            Utf8ColumnBuffer text => CopyVariable(text, text.Offsets.Span, text.Utf8Data.Span, startRow, length, type),
            BinaryColumnBuffer binary => CopyVariable(binary, binary.Offsets.Span, binary.BinaryData.Span, startRow, length, type),
            _ => throw new NotSupportedException($"Native spill writing does not support '{column.ElementType.Name}' columns.")
        };

        private static IArrowArray CopyFixed<T>(ColumnBuffer<T> column, int startRow, int length, IArrowType type) where T : unmanaged
        {
            var values = Copy(MemoryMarshal.AsBytes(column.Values.Span.Slice(startRow, length)));
            var validity = BuildValidity(column, startRow, length, out var nullCount);
            return ArrowArrayFactory.BuildArray(new ArrayData(type, length, nullCount, 0, [validity, values]));
        }

        private static IArrowArray CopyVariable(
            IColumnBuffer column, ReadOnlySpan<int> offsets, ReadOnlySpan<byte> data, int startRow, int length, IArrowType type)
        {
            var first = offsets[startRow];
            var offsetBuilder = new ArrowBuffer.Builder<int>();
            offsetBuilder.Reserve(length + 1);
            for (var i = 0; i <= length; i++) offsetBuilder.Append(offsets[startRow + i] - first);
            var values = Copy(data[first..offsets[startRow + length]]);
            var validity = BuildValidity(column, startRow, length, out var nullCount);
            return ArrowArrayFactory.BuildArray(new ArrayData(type, length, nullCount, 0, [validity, offsetBuilder.Build(), values]));
        }

        private static ArrowBuffer Copy(ReadOnlySpan<byte> bytes)
        {
            if (bytes.IsEmpty) return ArrowBuffer.Empty;
            var builder = new ArrowBuffer.Builder<byte>();
            builder.Reserve(bytes.Length);
            builder.Append(bytes);
            return builder.Build();
        }

        private static ArrowBuffer BuildValidity(IColumnBuffer column, int startRow, int length, out int nullCount)
        {
            nullCount = 0;
            if (column.NullBitmap.Span.IndexOfAnyExcept((byte)0) < 0) return ArrowBuffer.Empty;
            var builder = new ArrowBuffer.BitmapBuilder(length);
            for (var i = 0; i < length; i++)
            {
                var valid = !column.IsNull(startRow + i);
                builder.Append(valid);
                if (!valid) nullCount++;
            }
            return nullCount == 0 ? ArrowBuffer.Empty : builder.Build();
        }

        private static BooleanArray BuildBoolean<T>(ColumnBuffer<T> column, int startRow, int length, Func<T, bool> isSet)
            where T : unmanaged
        {
            var builder = new BooleanArray.Builder();
            builder.Reserve(length);
            var values = column.Values.Span;
            for (var row = startRow; row < startRow + length; row++)
            {
                if (column.IsNull(row)) builder.AppendNull(); else builder.Append(isSet(values[row]));
            }
            return builder.Build();
        }

        // The formats keep every digit: these are the round-trip formats of each type.
        private static StringArray BuildText<T>(ColumnBuffer<T> column, int startRow, int length, string format)
            where T : unmanaged, IFormattable
        {
            var builder = new StringArray.Builder();
            builder.Reserve(length);
            var values = column.Values.Span;
            for (var row = startRow; row < startRow + length; row++)
            {
                if (column.IsNull(row)) builder.AppendNull();
                else builder.Append(values[row].ToString(format, System.Globalization.CultureInfo.InvariantCulture));
            }
            return builder.Build();
        }

        private static DictionaryArray BuildUtf8DictionaryArray(
            Utf8ColumnBuffer strings,
            int startRow,
            int length,
            DictionaryType dictType)
        {
            var dict = new Dictionary<string, int>(StringComparer.Ordinal);
            var dictBuilder = new StringArray.Builder();
            var idxBuilder = new Int32Array.Builder();
            idxBuilder.Reserve(length);
            for (var i = 0; i < length; i++)
            {
                var idx = startRow + i;
                if (strings.IsNull(idx))
                {
                    idxBuilder.AppendNull();
                    continue;
                }
                var text = Encoding.UTF8.GetString(strings.GetUtf8Bytes(idx));
                if (!dict.TryGetValue(text, out var dictIndex))
                {
                    dictIndex = dict.Count;
                    dict[text] = dictIndex;
                    dictBuilder.Append(text);
                }
                idxBuilder.Append(dictIndex);
            }
            return new DictionaryArray(dictType, idxBuilder.Build(), dictBuilder.Build());
        }

        private static Int64Array BuildInt64<T>(ColumnBuffer<T> column, int startRow, int length)
            where T : unmanaged, System.Numerics.IBinaryInteger<T>
        {
            var builder = new Int64Array.Builder().Reserve(length);
            var span = column.Values.Span;
            for (var i = 0; i < length; i++)
            {
                var idx = startRow + i;
                if (column.IsNull(idx)) builder.AppendNull(); else builder.Append(long.CreateChecked(span[idx]));
            }
            return builder.Build();
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                if (!_faulted)
                {
                    await FlushBatchAsync(isFinalFlush: true);
                    if (_arrowWriter == null)
                    {
                        _schema = new Schema.Builder().Build();
                        _arrowWriter = new ArrowStreamWriter(_payloadStream, _schema, leaveOpen: true);
                        await _arrowWriter.WriteStartAsync(_context.CancellationToken);
                    }
                    if (_arrowWriter != null)
                        await _arrowWriter.WriteEndAsync(CancellationToken.None);
                    _arrowWriter?.Dispose();
                    _arrowWriter = null;
                    if (_gzipStream != null) await _gzipStream.DisposeAsync();
                    if (_encryptionWriter != null) await _encryptionWriter.CompleteAsync();
                }
            }
            finally
            {
                for (int i = 0; i < _buffer.Count; i++)
                    System.Array.Clear(_buffer[i]);
                _buffer.Clear();
                while (_slotPool.TryPop(out var pooledSlot))
                    System.Array.Clear(pooledSlot);
                _bufferedBytes = 0;
                _arrowWriter?.Dispose();
                try
                {
                    if (_gzipStream != null) await _gzipStream.DisposeAsync();
                }
                finally
                {
                    try { if (_encryptionWriter != null) await _encryptionWriter.DisposeAsync(); }
                    finally
                    {
                        await _fileStream.DisposeAsync();
                    }
                }
            }

        }
    }

    private class ArrowSpillReader : ISortSpillReader, IColumnarSpillReader
    {
        private readonly string _path;
        private readonly byte[] _key;
        private readonly bool _encrypt;
        private readonly bool _compress;
        private readonly CancellationToken _cancellationToken;
        private readonly string _chunkName;
        private FileStream? _fileStream;
        private Stream? _cryptoStream;
        private GZipStream? _gzipStream;
        private Stream? _payloadStream;
        private ArrowStreamReader? _arrowReader;

        private SectionBatch? _currentBatch;
        private int _currentBatchRow;
        private SpillReadMode _readMode;

        // All sections have the same columns, so the rows of a file share one schema.
        private ETL_SQL.Data.TableSchema? _rowSchema;

        // Sort-merge extraction plan, built once per stream to read _SYS_SK_* keys directly into
        // unboxed SortKey slots and optionally omit sentinel columns from rehydrated Row instances.
        private bool _sortPlanInitialized;
        private int[]? _sortKeyColumnIndices;
        private int[]? _strippedKeptIndices;
        private ETL_SQL.Data.TableSchema? _strippedRowSchema;

        public string ChunkName => _chunkName;
        public bool SupportsSortFastPath => true;

        public ArrowSpillReader(string path, string chunkName, byte[] key, bool encrypt, bool compress, CancellationToken cancellationToken)
        {
            _path = path;
            _chunkName = chunkName;
            _key = key;
            _encrypt = encrypt;
            _compress = compress;
            _cancellationToken = cancellationToken;
        }

        public async Task InitializeAsync()
        {
            if (!File.Exists(_path))
            {
                // COMPAT_BREAK: 0.22 — empty partitions have files; absence is data loss.
                throw new ExecutionException("Spill chunk is missing. Rerun the statement or recreate the saved session.");
            }

            _fileStream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
            try
            {
                Stream current = _fileStream;

                if (_encrypt)
                {
                    _cryptoStream = await AuthenticatedSpillEncryption.CreateReaderAsync(_fileStream, _key, _chunkName, 2, _compress, _cancellationToken);
                    current = _cryptoStream;
                }

                if (_compress)
                {
                    _gzipStream = new GZipStream(current, CompressionMode.Decompress);
                    current = _gzipStream;
                }

                _payloadStream = current;
                _arrowReader = new ArrowStreamReader(current, leaveOpen: true);
            }
            catch
            {
                _arrowReader?.Dispose();
                _arrowReader = null;
                if (_gzipStream != null) { await _gzipStream.DisposeAsync(); _gzipStream = null; }
                if (_cryptoStream != null) { await _cryptoStream.DisposeAsync(); _cryptoStream = null; }
                if (_fileStream != null) { await _fileStream.DisposeAsync(); _fileStream = null; }
                throw;
            }
        }

        public Task<Row?> ReadRowAsync() => ReadRowValueTaskAsync().AsTask();

        public ValueTask<Row?> ReadRowValueTaskAsync()
        {
            EnterReadMode(SpillReadMode.Rows);
            if (_arrowReader == null) return ValueTask.FromResult<Row?>(null);

            if (_currentBatch != null && _currentBatchRow < _currentBatch.Length)
                return new ValueTask<Row?>(ExtractRow(_currentBatch, _currentBatchRow++));

            return ReadRowSlowAsync();
        }

        private async ValueTask<Row?> ReadRowSlowAsync()
        {
            while (true)
            {
                if (_currentBatch != null && _currentBatchRow < _currentBatch.Length)
                    return ExtractRow(_currentBatch, _currentBatchRow++);

                _currentBatch?.Dispose();
                _currentBatch = await ReadNextBatchAsync();
                if (_currentBatch == null) return null;
                _currentBatchRow = 0;
            }
        }

        public bool TryReadBufferedSortRow(
            string[] keyColumnNames,
            string[]? sentinelColumnNames,
            bool stripSentinelColumns,
            [NotNullWhen(true)] out Row? row,
            out SortKey key0,
            Span<SortKey> extraKeys)
        {
            EnterReadMode(SpillReadMode.Rows);
            if (_currentBatch == null || _currentBatchRow >= _currentBatch.Length)
            {
                row = null;
                key0 = default;
                return false;
            }

            var batch = _currentBatch;
            int rowIndex = _currentBatchRow++;
            EnsureSortPlan(batch, keyColumnNames, sentinelColumnNames, stripSentinelColumns);

            var keyIndices = _sortKeyColumnIndices!;
            key0 = keyIndices.Length > 0 ? batch.SortKeyAt(keyIndices[0], rowIndex) : default;
            for (int k = 1; k < keyIndices.Length; k++)
                extraKeys[k - 1] = batch.SortKeyAt(keyIndices[k], rowIndex);

            if (stripSentinelColumns && _strippedRowSchema != null)
            {
                var kept = _strippedKeptIndices!;
                var values = new object?[kept.Length];
                for (int i = 0; i < kept.Length; i++)
                    values[i] = batch.ValueAt(kept[i], rowIndex);
                row = new Row(_strippedRowSchema, values);
            }
            else
            {
                row = ExtractRow(batch, rowIndex);
            }

            return true;
        }

        public async ValueTask<bool> MoveToNextBatchAsync()
        {
            EnterReadMode(SpillReadMode.Rows);
            if (_arrowReader == null) return false;

            while (true)
            {
                if (_currentBatch != null && _currentBatchRow < _currentBatch.Length)
                    return true;

                _currentBatch?.Dispose();
                _currentBatch = await ReadNextBatchAsync();
                if (_currentBatch == null) return false;
                _currentBatchRow = 0;
            }
        }

        public async IAsyncEnumerable<Row> AsEnumerableAsync()
        {
            EnterReadMode(SpillReadMode.Rows);
            if (_arrowReader == null) yield break;

            while (true)
            {
                if (_currentBatch != null)
                {
                    while (_currentBatchRow < _currentBatch.Length)
                        yield return ExtractRow(_currentBatch, _currentBatchRow++);
                    _currentBatch.Dispose();
                    _currentBatch = null;
                }

                _currentBatch = await ReadNextBatchAsync();
                if (_currentBatch == null) yield break;
                _currentBatchRow = 0;
            }
        }

        /// <summary>The next Arrow batch, which can be in the next section of the file.</summary>
        private async ValueTask<RecordBatch?> ReadNextRecordBatchAsync()
        {
            while (true)
            {
                if (await _arrowReader!.ReadNextRecordBatchAsync() is { } batch) return batch;

                var mark = new byte[1];
                if (await _payloadStream!.ReadAsync(mark, _cancellationToken) == 0) return null;
                if (mark[0] != ArrowFormat.NextSection)
                    throw new ExecutionException("Invalid spill data. Rerun the statement or recreate the saved session.");
                _arrowReader.Dispose();
                _arrowReader = new ArrowStreamReader(_payloadStream, leaveOpen: true);
            }
        }

        private async ValueTask<SectionBatch?> ReadNextBatchAsync() =>
            await ReadNextRecordBatchAsync() is { } batch ? new SectionBatch(batch) : null;

        /// <summary>One Arrow batch that is read row by row.</summary>
        private sealed class SectionBatch : IDisposable
        {
            private readonly RecordBatch _batch;
            private readonly List<IColumnBuffer> _columns;
            private readonly CatalogType?[] _types;
            // The rows of a dictionary column share its strings.
            private readonly string?[]?[] _sharedText;

            public SectionBatch(RecordBatch batch)
            {
                _batch = batch;
                _columns = ConvertColumns(batch, out var types);
                _types = types.Select(ColumnBatchValues.TypeOf).ToArray();
                _sharedText = new string?[]?[_columns.Count];
                for (var i = 0; i < _columns.Count; i++)
                    if (batch.Column(i) is DictionaryArray { Dictionary: StringArray texts } && _types[i]?.Name == "VARCHAR")
                        _sharedText[i] = ReadDictionary(texts);
            }

            public int Length => _batch.Length;
            public int ColumnCount => _columns.Count;
            public Schema Schema => _batch.Schema;

            public object? ValueAt(int column, int row)
            {
                if (_sharedText[column] is { } texts)
                    return ((Int32Array)((DictionaryArray)_batch.Column(column)).Indices).GetValue(row) is { } index ? texts[index] : null;
                return ColumnBatchValues.Read(_columns[column], _types[column], row);
            }

            public SortKey SortKeyAt(int column, int row) =>
                column < 0 ? SortKey.Null
                : _sharedText[column] != null ? SortKey.FromValue(ValueAt(column, row))
                : SortKey.FromColumn(_columns[column], _types[column], row);

            public void Dispose()
            {
                foreach (var column in _columns) column.Dispose();
                ClearAndDisposeRecordBatch(_batch);
            }
        }

        private void EnsureRowSchema(SectionBatch batch)
        {
            if (_rowSchema != null) return;

            var rowSchema = new ETL_SQL.Data.TableSchema(batch.Schema.FieldsList.Select(field => field.Name).ToArray());
            for (int i = 0; i < batch.ColumnCount; i++)
            {
                foreach (var alias in GetColumnAliases(batch.Schema, i) ?? [])
                    rowSchema.AddAlias(alias, i);
            }
            _rowSchema = rowSchema;
        }

        private void EnsureSortPlan(
            SectionBatch batch,
            string[] keyColumnNames,
            string[]? sentinelColumnNames,
            bool stripSentinelColumns)
        {
            EnsureRowSchema(batch);
            if (_sortPlanInitialized) return;

            var schema = _rowSchema!;
            var keyIndices = new int[keyColumnNames.Length];
            for (int k = 0; k < keyColumnNames.Length; k++)
            {
                int idx = -1;
                if (sentinelColumnNames is { Length: > 0 })
                {
                    string sentinelName = $"{ExternalSortEngine.SortKeyPrefix}{k}";
                    for (int s = 0; s < sentinelColumnNames.Length; s++)
                    {
                        if (string.Equals(sentinelColumnNames[s], sentinelName, StringComparison.OrdinalIgnoreCase))
                        {
                            idx = schema.GetIndex(sentinelName);
                            break;
                        }
                    }
                }
                if (idx < 0)
                    idx = schema.GetIndex(keyColumnNames[k]);
                keyIndices[k] = idx;
            }
            _sortKeyColumnIndices = keyIndices;

            if (stripSentinelColumns && sentinelColumnNames is { Length: > 0 })
            {
                var kept = new List<int>(schema.ColumnCount);
                var keptNames = new List<string>(schema.ColumnCount);
                for (int i = 0; i < schema.ColumnCount; i++)
                {
                    string name = schema.GetName(i);
                    bool isSentinel = false;
                    for (int k = 0; k < sentinelColumnNames.Length; k++)
                    {
                        if (string.Equals(name, sentinelColumnNames[k], StringComparison.OrdinalIgnoreCase))
                        {
                            isSentinel = true;
                            break;
                        }
                    }
                    if (!isSentinel)
                    {
                        kept.Add(i);
                        keptNames.Add(name);
                    }
                }

                if (kept.Count < schema.ColumnCount)
                {
                    _strippedRowSchema = new ETL_SQL.Data.TableSchema(keptNames);
                    schema.CopyAliasesTo(_strippedRowSchema);
                    _strippedKeptIndices = kept.ToArray();
                }
            }

            _sortPlanInitialized = true;
        }

        private Row ExtractRow(SectionBatch batch, int rowIndex)
        {
            EnsureRowSchema(batch);
            var values = new object?[batch.ColumnCount];
            for (int i = 0; i < values.Length; i++)
                values[i] = batch.ValueAt(i, rowIndex);
            return new Row(_rowSchema!, values);
        }

        public async IAsyncEnumerable<ColumnBatch> AsColumnBatchesAsync()
        {
            EnterReadMode(SpillReadMode.Columns);
            if (_arrowReader == null) yield break;

            while (await ReadNextRecordBatchAsync() is { } batch)
            {
                ColumnBatch? columnBatch = null;
                try
                {
                    columnBatch = ConvertBatch(batch);
                    columnBatch.OnFinalRelease(() => ClearAndDisposeRecordBatch(batch));
                }
                catch
                {
                    columnBatch?.Dispose();
                    ClearAndDisposeRecordBatch(batch);
                    throw;
                }
                yield return columnBatch;
            }
        }

        private static void ClearAndDisposeRecordBatch(RecordBatch batch)
        {
            try
            {
                for (var i = 0; i < batch.ColumnCount; i++)
                {
                    var column = batch.Column(i);
                    ZeroArrayDataBuffers(column.Data);
                    if (column is DictionaryArray dictArray && dictArray.Dictionary != null)
                        ZeroArrayDataBuffers(dictArray.Dictionary.Data);
                }
            }
            finally
            {
                batch.Dispose();
            }
        }

        private static void ZeroArrayDataBuffers(ArrayData? data)
        {
            if (data?.Buffers == null) return;
            foreach (var buf in data.Buffers)
            {
                if (!buf.IsEmpty)
                    CryptographicOperations.ZeroMemory(MemoryMarshal.AsMemory(buf.Memory).Span);
            }
        }

        private void EnterReadMode(SpillReadMode mode)
        {
            if (_readMode != SpillReadMode.None && _readMode != mode)
                throw new InvalidOperationException("A spill reader cannot mix row and column-batch consumption.");
            _readMode = mode;
        }

        private static ColumnBatch ConvertBatch(RecordBatch batch)
        {
            var columns = ConvertColumns(batch, out var types);
            try
            {
                var fields = columns.Select((column, i) =>
                {
                    var field = batch.Schema.FieldsList[i];
                    return new ColumnBatchField(field.Name, column.ElementType, types[i], field.IsNullable, GetColumnAliases(batch.Schema, i));
                }).ToList();
                return new ColumnBatch(new ColumnBatchSchema(fields), columns, batch.Length);
            }
            catch
            {
                foreach (var column in columns) column.Dispose();
                throw;
            }
        }

        private static List<IColumnBuffer> ConvertColumns(RecordBatch batch, out string[] types)
        {
            types = new string[batch.ColumnCount];
            var columns = new List<IColumnBuffer>(batch.ColumnCount);
            try
            {
                var version = batch.Schema.Metadata?.GetValueOrDefault(ArrowFormat.VersionKey);
                if (batch.ColumnCount > 0 && version is not (ArrowFormat.Version or ArrowFormat.Version1))
                    throw new ExecutionException("Unsupported spill format. Rerun the statement or recreate the saved session.");
                for (var i = 0; i < types.Length; i++)
                {
                    var type = batch.Schema.Metadata!.GetValueOrDefault(ArrowFormat.TypeKey(i));
                    // Version 1 wrote other names for a column without a type.
                    types[i] = type is null or "Dynamic" or "Json" ? TypeCatalog.Mixed : type;
                    columns.Add(version == ArrowFormat.Version1 && types[i] == TypeCatalog.Mixed
                        ? ConvertVersion1Text(batch.Column(i), batch.Length)
                        : ConvertArray(batch.Column(i), batch.Length, TypeCatalog.Find(types[i])?.Name));
                }
                return columns;
            }
            catch
            {
                foreach (var column in columns) column.Dispose();
                throw;
            }
        }

        // Version 1 marked the values that were not text, but kept the exact type of a DATE only.
        private static Utf8ColumnBuffer ConvertVersion1Text(IArrowArray array, int count)
        {
            const string json = "\x1Ejson:";
            const string date = "\x1Edateonly:";
            using var texts = (Utf8ColumnBuffer)ConvertArray(array, count, null);
            var converted = new string?[count];
            for (var row = 0; row < count; row++)
            {
                if (texts.GetBoxedValue(row) is not string text) continue;
                object? value = text.StartsWith(date, StringComparison.Ordinal)
                    ? DateOnly.ParseExact(text[date.Length..], "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)
                    : text.StartsWith(json, StringComparison.Ordinal)
                        ? SpillSerializationHelper.UnwrapJsonElement(JsonSerializer.Deserialize<JsonElement>(text.AsSpan(json.Length)))
                        : text;
                converted[row] = value is null ? null : SpillCell.ToText(value);
            }
            return Utf8ColumnBuffer.FromStrings(converted);
        }

        private static IColumnBuffer ConvertArray(IArrowArray array, int count, string? type) => array switch
        {
            Int64Array values when type == "DATETIME"
                => WrapFixed<DateTime>(values.ValueBuffer.Memory, values.Offset, count, values.NullBitmapBuffer.Memory, values.NullCount),
            Int64Array values => WrapFixed<long>(values.ValueBuffer.Memory, values.Offset, count, values.NullBitmapBuffer.Memory, values.NullCount),
            FixedSizeBinaryArray values when type == "DECIMAL"
                => WrapFixed<decimal>(values.ValueBuffer.Memory, values.Offset, count, values.NullBitmapBuffer.Memory, values.NullCount),
            DoubleArray values => WrapFixed<double>(values.ValueBuffer.Memory, values.Offset, count, values.NullBitmapBuffer.Memory, values.NullCount),
            BooleanArray values => CopyFixed(count, values.IsNull, i => values.GetValue(i)!.Value ? (byte)1 : (byte)0),
            // Version 1.
            TimestampArray values => CopyFixed(count, values.IsNull, i => values.GetTimestamp(i)!.Value.UtcDateTime),
            StringArray values when type == "DATE" => CopyFixed(count, values.IsNull, i => Parse(values, i,
                text => DateOnly.ParseExact(text, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture))),
            StringArray values when type == "DATETIMEOFFSET" => CopyFixed(count, values.IsNull, i => Parse(values, i,
                text => DateTimeOffset.ParseExact(text, "O", System.Globalization.CultureInfo.InvariantCulture))),
            StringArray values when type == "UNIQUEIDENTIFIER" => CopyFixed(count, values.IsNull, i => Parse(values, i, Guid.Parse)),
            StringArray values when type == "TIME" => CopyFixed(count, values.IsNull, i => Parse(values, i,
                text => TimeSpan.ParseExact(text, "c", System.Globalization.CultureInfo.InvariantCulture))),
            StringArray values when values.Offset == 0
                && count > 0
                && values.ValueOffsets[0] == 0
                && values.ValueOffsetsBuffer.Memory.Length >= (count + 1) * sizeof(int)
                && values.ValueOffsets[count] <= values.Values.Length
                => Utf8ColumnBuffer.WrapExternal(
                    values.ValueOffsetsBuffer.Memory,
                    values.ValueBuffer.Memory,
                    count,
                    values.ValueOffsets[count],
                    values.NullBitmapBuffer.Memory,
                    values.Offset,
                    values.NullCount),
            StringArray values => Utf8ColumnBuffer.CopyEncoded(
                values.ValueOffsets,
                values.Values,
                values.NullBitmapBuffer.Span,
                values.Offset),
            // Version 1.
            DictionaryArray { Dictionary: StringArray texts, Indices: Int32Array indices } values when type == "UNIQUEIDENTIFIER"
                => CopyFixed(count, values.IsNull, i => Guid.Parse(texts.GetString(indices.GetValue(i)!.Value))),
            DictionaryArray values when values.Dictionary is StringArray dictValues && values.Indices is Int32Array indices
                => ConvertDictionaryStrings(dictValues, indices, count),
            BinaryArray values when values.Offset == 0
                && count > 0
                && values.ValueOffsets[0] == 0
                && values.ValueOffsetsBuffer.Memory.Length >= (count + 1) * sizeof(int)
                && values.ValueOffsets[count] <= values.Values.Length
                => BinaryColumnBuffer.WrapExternal(
                    values.ValueOffsetsBuffer.Memory,
                    values.ValueBuffer.Memory,
                    count,
                    values.ValueOffsets[count],
                    values.NullBitmapBuffer.Memory,
                    values.Offset,
                    values.NullCount),
            BinaryArray values => BinaryColumnBuffer.CopyEncoded(
                values.ValueOffsets,
                values.Values,
                values.NullBitmapBuffer.Span,
                values.Offset),
            _ => throw new NotSupportedException($"Arrow spill column type '{array.Data.DataType.Name}' is not supported by native batches.")
        };

        private static T Parse<T>(StringArray values, int row, Func<string, T> parse)
        {
            const string version1Date = "\x1Edateonly:";
            var text = values.GetString(row);
            return parse(text.StartsWith(version1Date, StringComparison.Ordinal) ? text[version1Date.Length..] : text);
        }

        private static string?[] ReadDictionary(StringArray values)
        {
            var texts = new string?[values.Length];
            for (int i = 0; i < texts.Length; i++) texts[i] = values.IsNull(i) ? null : values.GetString(i);
            return texts;
        }

        private static Utf8ColumnBuffer ConvertDictionaryStrings(StringArray dictValues, Int32Array indices, int count)
        {
            var decodedDict = ReadDictionary(dictValues);

            var expanded = new string?[count];
            for (int i = 0; i < count; i++)
            {
                if (indices.IsNull(i)) continue;
                int dictIdx = indices.GetValue(i)!.Value;
                expanded[i] = (uint)dictIdx < (uint)decodedDict.Length ? decodedDict[dictIdx] : null;
            }
            return Utf8ColumnBuffer.FromStrings(expanded);
        }

        private static ColumnBuffer<T> WrapFixed<T>(
            ReadOnlyMemory<byte> rawBuffer,
            int offset,
            int count,
            ReadOnlyMemory<byte> validityBitmap,
            int nullCount) where T : unmanaged
        {
            if (count == 0) return ColumnBuffer<T>.Rent(0);
            var byteOffset = checked(offset * Unsafe.SizeOf<T>());
            var byteCount = checked(count * Unsafe.SizeOf<T>());
            return ColumnBuffer<T>.WrapExternal(
                rawBuffer.Slice(byteOffset, byteCount),
                count,
                validityBitmap,
                offset,
                nullCount);
        }

        private static ColumnBuffer<T> CopyFixed<T>(
            int count,
            Func<int, bool> isNull,
            Func<int, T> getValue) where T : unmanaged
        {
            var buffer = ColumnBuffer<T>.Rent(count);
            try
            {
                var values = buffer.Values.Span;
                for (var i = 0; i < count; i++)
                {
                    if (isNull(i)) buffer.SetNull(i);
                    else values[i] = getValue(i);
                }
                return buffer;
            }
            catch
            {
                buffer.Dispose();
                throw;
            }
        }

        private static string[]? GetColumnAliases(Schema schema, int columnIndex) =>
            schema.Metadata?.GetValueOrDefault(ArrowFormat.AliasesKey(columnIndex)) is { Length: > 0 } aliases
                ? aliases.Split(ArrowFormat.AliasSeparator, StringSplitOptions.RemoveEmptyEntries)
                : null;

        public async ValueTask DisposeAsync()
        {
            _currentBatch?.Dispose();
            _arrowReader?.Dispose();
            if (_gzipStream != null) await _gzipStream.DisposeAsync();
            if (_cryptoStream != null) await _cryptoStream.DisposeAsync();
            if (_fileStream != null) await _fileStream.DisposeAsync();
        }

        private enum SpillReadMode { None, Rows, Columns }
    }
}


