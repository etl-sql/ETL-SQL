using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using ETL_SQL.Data;

namespace ETL_SQL.Core.Data;

/// <summary>
/// Compatibility boundary between boxed row batches and native column batches. Column-capable
/// operators should exchange <see cref="ColumnBatch"/> directly and avoid this adapter internally.
/// </summary>
public static class ColumnBatchAdapter
{
    /// <summary>
    /// Creates an independently owned native batch containing the selected rows and columns.
    /// Values stay in typed buffers; no <see cref="Row"/> or <see cref="DataTable"/> is created.
    /// </summary>
    public static ColumnBatch Compact(
        ColumnBatch batch,
        IReadOnlyList<string> columns,
        SelectionVector? selection = null,
        CancellationToken cancellationToken = default,
        IReadOnlyList<string>? outputColumns = null)
    {
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentNullException.ThrowIfNull(columns);
        if (columns.Count == 0) throw new ArgumentException("At least one column is required.", nameof(columns));
        if (outputColumns != null && outputColumns.Count != columns.Count)
            throw new ArgumentException("Output column count must match projected column count.", nameof(outputColumns));

        var ordinals = columns.Select(batch.Schema.GetOrdinal).ToArray();
        if (ordinals.Distinct().Count() != ordinals.Length)
            throw new ArgumentException("A compacted batch cannot contain duplicate columns.", nameof(columns));
        var selectedRows = selection?.Indices ?? default;
        var rowCount = selection?.Count ?? batch.RowCount;
        var output = new List<IColumnBuffer>(ordinals.Length);
        try
        {
            foreach (var ordinal in ordinals)
            {
                cancellationToken.ThrowIfCancellationRequested();
                output.Add(CopyColumn(batch.Columns[ordinal], batch.RowCount, selectedRows, selection != null, cancellationToken));
            }
            var schema = new ColumnBatchSchema(ordinals.Select((ordinal, index) =>
            {
                var field = batch.Schema.Fields[ordinal];
                return outputColumns == null ? field : field with { Name = outputColumns[index] };
            }));
            return new ColumnBatch(schema, output, rowCount);
        }
        catch
        {
            foreach (var column in output) column.Dispose();
            throw;
        }
    }

    public static Type GetPhysicalType(string logicalType) =>
        logicalType == TypeCatalog.Mixed ? typeof(string) : Known(logicalType).BufferType;

    private static CatalogType Known(string logicalType) => TypeCatalog.Find(logicalType)
        ?? throw new NotSupportedException($"Logical type '{logicalType}' does not yet have a native column buffer.");

    /// <summary>
    /// Captures a batch's logical schema so later batches of the same stream can be built against
    /// it instead of re-inferring their own.
    ///
    /// <para>Inference reads the first non-null value in the batch it is given, so a column that
    /// happens to be entirely NULL in one batch yields no evidence and would otherwise default to
    /// a string column — a different physical type from the batch before it. Every consumer that
    /// requires a stable schema across batches (the columnar spill writers do; they lock their
    /// Arrow schema on the first batch and reject the rest) must carry this forward.</para>
    /// </summary>
    public static Dictionary<string, ColumnDefinition> LogicalSchemaOf(ColumnBatch batch)
    {
        ArgumentNullException.ThrowIfNull(batch);
        var schema = new Dictionary<string, ColumnDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in batch.Schema.Fields)
            schema[field.Name] = new ColumnDefinition(field.Name, field.LogicalType, isIdentity: false);
        return schema;
    }

    /// <param name="noEvidenceFallback">
    /// Types to adopt only for columns this batch has no evidence for — every value NULL. Distinct
    /// from <paramref name="logicalSchema"/>, which is authoritative for every column: a batch that
    /// *does* carry values must keep inferring from them, or a column whose contents genuinely
    /// differ from an earlier batch would be forced into a type its values do not fit.
    /// </param>
    public static ColumnBatch FromDataTable(
        DataTable table,
        IReadOnlyDictionary<string, ColumnDefinition>? logicalSchema = null,
        IReadOnlyDictionary<string, ColumnDefinition>? noEvidenceFallback = null)
    {
        ArgumentNullException.ThrowIfNull(table);
        if (table.Schema.ColumnCount == 0)
            throw new ArgumentException("Cannot create a column batch from a table with no columns.", nameof(table));

        var fields = new List<ColumnBatchField>(table.Schema.ColumnCount);
        var columns = new List<IColumnBuffer>(table.Schema.ColumnCount);
        try
        {
            for (var ordinal = 0; ordinal < table.Schema.ColumnCount; ordinal++)
            {
                var column = ordinal;
                var name = table.Schema.GetName(ordinal);
                string logicalType;
                if (logicalSchema != null && logicalSchema.TryGetValue(name, out var definition))
                {
                    logicalType = definition.DataType;
                }
                else
                {
                    logicalType = InferLogicalType(table.Rows.Count, row => table.Rows[row][column], out var hasEvidence);
                    // No non-NULL value in this batch means no evidence, not "it is a string".
                    if (!hasEvidence
                        && noEvidenceFallback != null
                        && noEvidenceFallback.TryGetValue(name, out var established))
                    {
                        logicalType = established.DataType;
                    }
                }
                columns.Add(BuildColumn(table.Rows.Count, row => table.Rows[row][column], logicalType));
                fields.Add(new ColumnBatchField(name, GetPhysicalType(logicalType), logicalType, IsNullable(table.Rows, ordinal)));
            }

            return new ColumnBatch(new ColumnBatchSchema(fields), columns, table.Rows.Count);
        }
        catch
        {
            foreach (var column in columns) column.Dispose();
            throw;
        }
    }

    public static DataTable ToDataTable(ColumnBatch batch)
    {
        ArgumentNullException.ThrowIfNull(batch);
        var table = new DataTable();
        table.SetColumns(batch.Schema.Fields.Select(field => field.Name));

        for (var rowIndex = 0; rowIndex < batch.RowCount; rowIndex++)
        {
            var row = table.NewRow();
            for (var columnIndex = 0; columnIndex < batch.Schema.Count; columnIndex++)
            {
                var field = batch.Schema.Fields[columnIndex];
                var value = batch.Columns[columnIndex].GetBoxedValue(rowIndex);
                row[columnIndex] = RestoreEngineValue(value, field.LogicalType);
            }
            table.Rows.Add(row);
        }
        return table;
    }

    public static DataTable ToDataTable(
        ColumnBatch batch,
        IReadOnlyList<string> sourceColumns,
        IReadOnlyList<string> outputColumns,
        SelectionVector? selection = null)
    {
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentNullException.ThrowIfNull(sourceColumns);
        ArgumentNullException.ThrowIfNull(outputColumns);
        if (sourceColumns.Count == 0 || sourceColumns.Count != outputColumns.Count)
            throw new ArgumentException("Projected source and output columns must have the same non-zero count.");

        var sourceOrdinals = sourceColumns.Select(batch.Schema.GetOrdinal).ToArray();
        var table = new DataTable();
        table.SetColumns(outputColumns);
        void MaterializeRow(int rowIndex)
        {
            if ((uint)rowIndex >= (uint)batch.RowCount)
                throw new ArgumentOutOfRangeException(nameof(selection), "Selection vector contains an invalid row ordinal.");
            var row = table.NewRow();
            for (var outputOrdinal = 0; outputOrdinal < sourceOrdinals.Length; outputOrdinal++)
            {
                var sourceOrdinal = sourceOrdinals[outputOrdinal];
                var field = batch.Schema.Fields[sourceOrdinal];
                row[outputOrdinal] = RestoreEngineValue(
                    batch.Columns[sourceOrdinal].GetBoxedValue(rowIndex), field.LogicalType);
            }
            table.Rows.Add(row);
        }
        if (selection == null)
        {
            for (var rowIndex = 0; rowIndex < batch.RowCount; rowIndex++) MaterializeRow(rowIndex);
        }
        else
        {
            foreach (var rowIndex in selection.Indices.Span) MaterializeRow(rowIndex);
        }
        return table;
    }

    /// <summary>
    /// Builds one typed column. Values must already have the type, except in a table that declares its columns, where
    /// storing a value converts it.
    /// </summary>
    public static IColumnBuffer BuildColumn(int count, Func<int, object?> valueAt, string logicalType)
    {
        // A typed column has no room for protection: the value would lose it or turn into the mask.
        object? At(int row) => ProtectionBoundary.ForSpill(valueAt(row)) is { } value and not DBNull ? value : null;

        if (logicalType == TypeCatalog.Mixed) return Text(Spill.SpillCell.ToText);
        return Known(logicalType).Name switch
        {
            "BIT" => BuildFixed(count, At, value => Convert.ToBoolean(value) ? (byte)1 : (byte)0),
            "TINYINT" => BuildFixed(count, At, Convert.ToByte),
            "SMALLINT" => BuildFixed(count, At, Convert.ToInt16),
            "INT" => BuildFixed(count, At, Convert.ToInt32),
            "BIGINT" => BuildFixed(count, At, Convert.ToInt64),
            "DECIMAL" => BuildFixed(count, At, Convert.ToDecimal),
            "REAL" or "FLOAT" => BuildFixed(count, At, Convert.ToDouble),
            "DATE" => BuildFixed(count, At, value => value is DateOnly day ? day : DateOnly.FromDateTime(CoerceDateTime(value))),
            "TIME" => BuildFixed(count, At, value => value is TimeSpan time ? time : TimeSpan.Parse(value.ToString()!)),
            "DATETIME" => BuildFixed(count, At, CoerceDateTime),
            "DATETIMEOFFSET" => BuildFixed(count, At, value => value is DateTimeOffset moment ? moment
                : EvaluationUtils.TryToDateTimeOffset(value, out var parsed) ? parsed
                : DateTimeOffset.Parse(value.ToString()!, System.Globalization.CultureInfo.InvariantCulture)),
            "UNIQUEIDENTIFIER" => BuildFixed(count, At, value => value is Guid id ? id : Guid.Parse(value.ToString()!)),
            "VARCHAR" => Text(TypeConverter.ToInvariantText),
            "VARBINARY" => BuildBinary(),
            var name => throw new NotSupportedException($"Logical type '{name}' does not yet have a native column buffer.")
        };

        Utf8ColumnBuffer Text(Func<object, string?> toText)
        {
            var texts = new string?[count];
            for (var row = 0; row < count; row++) texts[row] = At(row) is { } value ? toText(value) : null;
            return Utf8ColumnBuffer.FromStrings(texts);
        }

        BinaryColumnBuffer BuildBinary()
        {
            var values = new byte[]?[count];
            for (var row = 0; row < count; row++)
                values[row] = At(row) is { } value ? value as byte[] ?? TypeConverter.Cast(value, "VARBINARY") as byte[] : null;
            return BinaryColumnBuffer.FromByteArrays(values);
        }
    }

    internal static IColumnBuffer CopyColumn(
        IColumnBuffer source,
        int sourceRowCount,
        ReadOnlyMemory<int> selectedRows,
        bool hasSelection,
        CancellationToken cancellationToken)
    {
        if (source is Utf8ColumnBuffer utf8)
        {
            return hasSelection
                ? utf8.Compact(selectedRows.Span, sourceRowCount, cancellationToken)
                : utf8.Clone(cancellationToken);
        }
        if (source is BinaryColumnBuffer binary)
        {
            return hasSelection
                ? binary.Compact(selectedRows.Span, sourceRowCount, cancellationToken)
                : binary.Clone(cancellationToken);
        }

        if (source is ColumnBuffer<byte> bytes) return CopyFixed(bytes, sourceRowCount, selectedRows, hasSelection, cancellationToken);
        if (source is ColumnBuffer<short> shorts) return CopyFixed(shorts, sourceRowCount, selectedRows, hasSelection, cancellationToken);
        if (source is ColumnBuffer<int> ints) return CopyFixed(ints, sourceRowCount, selectedRows, hasSelection, cancellationToken);
        if (source is ColumnBuffer<long> longs) return CopyFixed(longs, sourceRowCount, selectedRows, hasSelection, cancellationToken);
        if (source is ColumnBuffer<double> doubles) return CopyFixed(doubles, sourceRowCount, selectedRows, hasSelection, cancellationToken);
        if (source is ColumnBuffer<decimal> decimals) return CopyFixed(decimals, sourceRowCount, selectedRows, hasSelection, cancellationToken);
        if (source is ColumnBuffer<bool> booleans) return CopyFixed(booleans, sourceRowCount, selectedRows, hasSelection, cancellationToken);
        if (source is ColumnBuffer<DateOnly> dateOnlyValues) return CopyFixed(dateOnlyValues, sourceRowCount, selectedRows, hasSelection, cancellationToken);
        if (source is ColumnBuffer<DateTime> dates) return CopyFixed(dates, sourceRowCount, selectedRows, hasSelection, cancellationToken);
        if (source is ColumnBuffer<DateTimeOffset> offsets) return CopyFixed(offsets, sourceRowCount, selectedRows, hasSelection, cancellationToken);
        if (source is ColumnBuffer<TimeSpan> times) return CopyFixed(times, sourceRowCount, selectedRows, hasSelection, cancellationToken);
        if (source is ColumnBuffer<Guid> guids) return CopyFixed(guids, sourceRowCount, selectedRows, hasSelection, cancellationToken);
        throw new NotSupportedException($"Physical type '{source.ElementType.Name}' cannot be compacted.");
    }

    internal static IColumnBuffer GatherColumn(
        IColumnBuffer source,
        int sourceRowCount,
        ReadOnlyMemory<int> rows,
        CancellationToken cancellationToken)
    {
        if (source is Utf8ColumnBuffer utf8)
            return utf8.Gather(rows.Span, sourceRowCount, cancellationToken);
        if (source is BinaryColumnBuffer binary)
            return binary.Gather(rows.Span, sourceRowCount, cancellationToken);
        if (source is ColumnBuffer<byte> bytes) return GatherFixed(bytes, sourceRowCount, rows, cancellationToken);
        if (source is ColumnBuffer<short> shorts) return GatherFixed(shorts, sourceRowCount, rows, cancellationToken);
        if (source is ColumnBuffer<int> ints) return GatherFixed(ints, sourceRowCount, rows, cancellationToken);
        if (source is ColumnBuffer<long> longs) return GatherFixed(longs, sourceRowCount, rows, cancellationToken);
        if (source is ColumnBuffer<double> doubles) return GatherFixed(doubles, sourceRowCount, rows, cancellationToken);
        if (source is ColumnBuffer<decimal> decimals) return GatherFixed(decimals, sourceRowCount, rows, cancellationToken);
        if (source is ColumnBuffer<bool> booleans) return GatherFixed(booleans, sourceRowCount, rows, cancellationToken);
        if (source is ColumnBuffer<DateOnly> dateOnlyValues) return GatherFixed(dateOnlyValues, sourceRowCount, rows, cancellationToken);
        if (source is ColumnBuffer<DateTime> dates) return GatherFixed(dates, sourceRowCount, rows, cancellationToken);
        if (source is ColumnBuffer<DateTimeOffset> offsets) return GatherFixed(offsets, sourceRowCount, rows, cancellationToken);
        if (source is ColumnBuffer<TimeSpan> times) return GatherFixed(times, sourceRowCount, rows, cancellationToken);
        if (source is ColumnBuffer<Guid> guids) return GatherFixed(guids, sourceRowCount, rows, cancellationToken);
        throw new NotSupportedException($"Physical type '{source.ElementType.Name}' cannot be gathered.");
    }

    private static ColumnBuffer<T> GatherFixed<T>(
        ColumnBuffer<T> source,
        int sourceRowCount,
        ReadOnlyMemory<int> rows,
        CancellationToken cancellationToken) where T : unmanaged
    {
        var result = ColumnBuffer<T>.Rent(rows.Length);
        try
        {
            for (var output = 0; output < rows.Length; output++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var input = rows.Span[output];
                if (input == -1)
                {
                    result.SetNull(output);
                    continue;
                }
                ValidateSelectedRow(input, sourceRowCount);
                if (source.IsNull(input)) result.SetNull(output);
                else result.Values.Span[output] = source.Values.Span[input];
            }
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    private static ColumnBuffer<T> CopyFixed<T>(
        ColumnBuffer<T> source,
        int sourceRowCount,
        ReadOnlyMemory<int> selectedRows,
        bool hasSelection,
        CancellationToken cancellationToken) where T : unmanaged
    {
        var count = hasSelection ? selectedRows.Length : sourceRowCount;
        var result = ColumnBuffer<T>.Rent(count);
        try
        {
            var sourceValues = source.Values.Span;
            var outputValues = result.Values.Span;
            for (var output = 0; output < count; output++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var input = hasSelection ? ValidateSelectedRow(selectedRows.Span[output], sourceRowCount) : output;
                if (source.IsNull(input)) result.SetNull(output);
                else outputValues[output] = sourceValues[input];
            }
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    private static int ValidateSelectedRow(int row, int rowCount)
        => (uint)row < (uint)rowCount
            ? row
            : throw new ArgumentOutOfRangeException(nameof(row), "Selection vector contains an invalid row ordinal.");

    private static ColumnBuffer<T> BuildFixed<T>(int count, Func<int, object?> valueAt, Func<object, T> convert) where T : unmanaged
    {
        var buffer = ColumnBuffer<T>.Rent(count);
        try
        {
            var values = buffer.Values.Span;
            for (var row = 0; row < count; row++)
            {
                if (valueAt(row) is { } value)
                {
                    values[row] = convert(value);
                    continue;
                }
                // A rented buffer still holds old values, and a spill writes the whole buffer.
                values[row] = default;
                buffer.SetNull(row);
            }
            return buffer;
        }
        catch
        {
            buffer.Dispose();
            throw;
        }
    }

    /// <summary>The value of a column in a table that declares its type.</summary>
    public static object? RestoreEngineValue(object? value, string logicalType)
    {
        if (value == null) return null;
        return TypeCatalog.Find(logicalType)?.Name == "BIT"
            ? Convert.ToByte(value) != 0
            : TypeConverter.Cast(value, logicalType);
    }

    /// <summary>
    /// The one type that all values of a column have. <see cref="TypeCatalog.Mixed"/> if they have several, or one that
    /// the catalog doesn't know. Looking at the first value only used to convert the others to its type, so that 2.5
    /// became 2 in a column that starts with a whole number.
    /// </summary>
    /// <param name="hasEvidence">
    /// False when every value is NULL. The returned type is then a default, not a conclusion.
    /// </param>
    public static string InferLogicalType(int count, Func<int, object?> valueAt, out bool hasEvidence)
    {
        CatalogType? seen = null;
        hasEvidence = false;
        for (var row = 0; row < count; row++)
        {
            var value = valueAt(row);
            if (value is null or DBNull) continue;
            var type = TypeCatalog.OfValue(value);
            if (type is null || (hasEvidence && type != seen))
            {
                hasEvidence = true;
                return TypeCatalog.Mixed;
            }
            hasEvidence = true;
            seen = type;
        }
        return seen?.Name ?? TypeCatalog.Mixed;
    }

    private static bool IsNullable(IReadOnlyList<Row> rows, int ordinal)
        => rows.Any(row => row[ordinal] == null || row[ordinal] == DBNull.Value);

    private static DateTime CoerceDateTime(object value) => value switch
    {
        DateTime dt => dt,
        DateOnly d => d.ToDateTime(TimeOnly.MinValue),
        DateTimeOffset dto => dto.DateTime,
        _ => EvaluationUtils.TryToDateTime(value, out var parsed) ? parsed : Convert.ToDateTime(value)
    };
}
