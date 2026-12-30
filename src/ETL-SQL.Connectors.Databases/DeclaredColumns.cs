using System;
using System.Data;
using System.Data.Common;
using System.Globalization;
using ETL_SQL.Core.Data;

namespace ETL_SQL.Connectors;

/// <summary>
/// The declared type of each column that a database returns (#634). The database's own name for the type counts only if
/// the driver also returns that kind of value. A connector translates the names that mean something else in its database.
/// </summary>
internal static class DeclaredColumns
{
    /// <summary>A translation that says that the column has no type of the catalog.</summary>
    public const string None = "";

    /// <param name="translate">
    /// The declaration for a type name of this database, such as DATETIME for Oracle's DATE. Null to use the general rule.
    /// </param>
    /// <param name="sizesInName">The type name already has the length, and the driver would run a query to find it.</param>
    public static DeclaredType?[] Of(DbDataReader reader, Func<string, DataRow?, string?>? translate = null, bool sizesInName = false)
    {
        var columns = sizesInName || reader.FieldCount == 0 ? null : SchemaOf(reader)?.Rows;
        var types = new DeclaredType?[reader.FieldCount];
        for (var i = 0; i < types.Length; i++)
        {
            var name = reader.GetDataTypeName(i);
            if (string.IsNullOrEmpty(name)) continue;
            var column = columns?.Count == types.Length ? columns[i] : null;
            types[i] = DeclaredType.Of(translate?.Invoke(name, column) ?? General(reader, i, name, column));
        }
        return types;
    }

    private static string? General(DbDataReader reader, int ordinal, string name, DataRow? column)
    {
        var value = FieldTypeOf(reader, ordinal);
        var named = TypeCatalog.Find(name)?.ValueType;
        if (named is null || named != value && !(named == typeof(DateOnly) && value == typeof(DateTime)))
            // The name means something else here, as MySQL's FLOAT does. A TimeSpan is then an interval, which is no time of day.
            return value is null || value == typeof(TimeSpan) ? null : TypeCatalog.OfClass(value)?.Name;
        return name.Contains('(') ? name : name + SizeOf(name.Trim().ToUpperInvariant(), column);
    }

    private static string? SizeOf(string name, DataRow? column) => name switch
    {
        "DECIMAL" or "NUMERIC" when Number(column, SchemaTableColumn.NumericPrecision) is >= 1 and <= 38 and var digits
            && Number(column, SchemaTableColumn.NumericScale) is >= 0 and var scale && scale <= digits
            => $"({digits},{scale})",
        "DATETIME2" or "DATETIMEOFFSET" or "TIME" when Number(column, SchemaTableColumn.NumericScale) is >= 0 and < 7 and var fraction => $"({fraction})",
        // NVARCHAR(MAX) reports the largest number there is.
        "VARCHAR" or "NVARCHAR" or "VARCHAR2" or "CHAR" or "NCHAR" or "BINARY" or "VARBINARY" when Number(column, SchemaTableColumn.ColumnSize) is > 0 and <= 65535 and var length
            => $"({length})",
        _ => null
    };

    private static int? Number(DataRow? column, string property) =>
        column?.Table.Columns.Contains(property) == true && column[property] is IConvertible and not DBNull and var value
            ? Convert.ToInt32(value, CultureInfo.InvariantCulture) : null;

    private static System.Data.DataTable? SchemaOf(DbDataReader reader)
    {
        // Without the sizes a column still has its type, so a driver that can't describe its result is no error.
        try { return reader.GetSchemaTable(); }
        catch (Exception ex) when (ex is NotSupportedException or NotImplementedException or ArgumentException) { return null; }
    }

    internal static Type? FieldTypeOf(DbDataReader reader, int ordinal)
    {
        // The SQL Server drivers throw for a type that .NET has no class for, such as GEOGRAPHY or TIME through ODBC.
        try { return reader.GetFieldType(ordinal); }
        catch (Exception ex) when (ex is NotSupportedException or ArgumentException or InvalidOperationException or System.IO.FileNotFoundException) { return null; }
    }
}
