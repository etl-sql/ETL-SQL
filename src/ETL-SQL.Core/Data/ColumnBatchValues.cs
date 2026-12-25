using System;
using ETL_SQL.Core.Spill;

namespace ETL_SQL.Core.Data;

/// <summary>Reads single values out of native columns as the engine holds them in a row.</summary>
public static class ColumnBatchValues
{
    /// <summary>
    /// Stands for a column whose values have different types, held as text (<see cref="SpillCell.ToText"/>).
    /// </summary>
    public static CatalogType MixedType { get; } = new(TypeCatalog.Mixed, typeof(object), typeof(string), []);

    /// <summary>The type of a column by its recorded name. Null when the catalog doesn't know the name.</summary>
    public static CatalogType? TypeOf(string logicalType) =>
        logicalType == TypeCatalog.Mixed ? MixedType : TypeCatalog.Find(logicalType);

    /// <summary>The value of one cell, with the type it had when the column was built.</summary>
    public static object? Read(ColumnBatch batch, int column, int row) =>
        Read(batch.Columns[column], batch.Schema.TypeOf(column), row);

    /// <inheritdoc cref="Read(ColumnBatch, int, int)"/>
    public static object? Read(IColumnBuffer column, CatalogType? type, int row)
    {
        // A spill holds every whole number as a long. This makes one object for the value, not two.
        if (column is ColumnBuffer<long> whole && type != null)
            return whole.IsNull(row) ? null : TypeCatalog.FromWhole(whole.Values.Span[row], type);
        var value = column.GetBoxedValue(row);
        return type == MixedType && value is string text ? SpillCell.FromText(text) : TypeCatalog.FromBuffer(value, type);
    }
}
