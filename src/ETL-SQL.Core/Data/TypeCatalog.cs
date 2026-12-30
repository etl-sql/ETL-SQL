using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Collections.Immutable;

namespace ETL_SQL.Core.Data;

/// <summary>One ETL-SQL type: its name, and how the engine holds it.</summary>
/// <param name="Name">The name used where the engine records a type, such as a spill file.</param>
/// <param name="ValueType">The CLR type of a value in a row.</param>
/// <param name="BufferType">The CLR type of a value in a native column buffer.</param>
/// <param name="OtherNames">Names in a script or a stored schema that mean the same type.</param>
public sealed record CatalogType(string Name, Type ValueType, Type BufferType, ImmutableArray<string> OtherNames);

/// <summary>
/// The one definition of every ETL-SQL type (docs/architecture/decisions/type-catalog.md). Code that needs to know
/// how a type is held asks here. It must not keep a type list of its own.
/// </summary>
public static class TypeCatalog
{
    /// <summary>
    /// The recorded type of a column whose values have different types, or that holds only NULL so far. Each value keeps
    /// its own type (<see cref="Spill.SpillCell"/>).
    /// </summary>
    public const string Mixed = "MIXED";

    public static ImmutableArray<CatalogType> All { get; } =
    [
        // A column buffer holds BIT as a byte, so it must be restored by type and not by what the buffer contains.
        Define("BIT", typeof(bool), typeof(byte), "BOOL", "BOOLEAN"),
        Define("TINYINT", typeof(byte), typeof(byte)),
        Define("SMALLINT", typeof(short), typeof(short)),
        Define("INT", typeof(int), typeof(int), "INTEGER"),
        Define("BIGINT", typeof(long), typeof(long)),
        Define("DECIMAL", typeof(decimal), typeof(decimal), "NUMERIC", "MONEY"),
        Define("REAL", typeof(float), typeof(double)),
        Define("FLOAT", typeof(double), typeof(double), "DOUBLE"),
        Define("DATE", typeof(DateOnly), typeof(DateOnly), "DATEONLY"),
        Define("TIME", typeof(TimeSpan), typeof(TimeSpan), "TIMESPAN"),
        Define("DATETIME", typeof(DateTime), typeof(DateTime), "DATETIME2", "SMALLDATETIME", "TIMESTAMP"),
        Define("DATETIMEOFFSET", typeof(DateTimeOffset), typeof(DateTimeOffset)),
        Define("UNIQUEIDENTIFIER", typeof(Guid), typeof(Guid), "GUID", "UUID"),
        Define("VARCHAR", typeof(string), typeof(string), "STRING", "NVARCHAR", "TEXT", "NTEXT", "CHAR", "NCHAR",
            "VARCHAR2", "JSON", "XML", "PATH"),
        Define("VARBINARY", typeof(byte[]), typeof(byte[]), "BINARY", "BLOB", "LOB", "BYTEA"),
    ];

    private static readonly FrozenDictionary<string, CatalogType> s_byName = NamesToTypes();
    private static readonly FrozenDictionary<Type, CatalogType> s_byValueType =
        All.ToFrozenDictionary(type => type.ValueType);

    /// <summary>The type a name means, with or without a length: <c>DECIMAL(10,2)</c> is DECIMAL. Null if unknown.</summary>
    public static CatalogType? Find(string? typeName)
    {
        if (string.IsNullOrWhiteSpace(typeName)) return null;
        var length = typeName.IndexOf('(');
        var name = (length < 0 ? typeName : typeName[..length]).Trim();
        return s_byName.GetValueOrDefault(name);
    }

    /// <summary>Whether a declaration with this name keeps the value as it is.</summary>
    public static bool IsUntyped(string name) => s_untyped.Contains(name);

    private static readonly FrozenSet<string> s_untyped =
        new[] { "ANY", "VARIANT", "SQL_VARIANT", "UNKNOWN", "OBJECT", "MARKDOWN", "TABLE", Mixed }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>The type of a value the engine holds. Null for NULL and for values outside the catalog, such as a list.</summary>
    public static CatalogType? OfValue(object? value) =>
        value is null ? null : OfClass(value.GetType());

    /// <summary>The type whose values are of this .NET class. Null for a class outside the catalog.</summary>
    public static CatalogType? OfClass(Type valueType) => s_byValueType.GetValueOrDefault(valueType);

    /// <summary>
    /// The engine's value for one read from a column buffer: a BIT held as a byte is a bool again, and a REAL held as a
    /// double is a float again. A value that is already of its type is returned as it is.
    /// </summary>
    public static object? FromBuffer(object? value, CatalogType? type)
    {
        if (value is null || type is null || value.GetType() == type.ValueType) return value;
        if (value is byte bit && type.ValueType == typeof(bool)) return bit != 0;
        if (value is double wide && type.ValueType == typeof(float)) return (float)wide;
        // A session saved by an older version holds every whole number as a long.
        return value is long number ? FromWhole(number, type) : value;
    }

    /// <summary>A whole number held as a long, in the type of its column. It stays a long if the type can't hold it.</summary>
    public static object FromWhole(long number, CatalogType type)
    {
        if (type.ValueType == typeof(int) && number is >= int.MinValue and <= int.MaxValue) return (int)number;
        if (type.ValueType == typeof(short) && number is >= short.MinValue and <= short.MaxValue) return (short)number;
        if (type.ValueType == typeof(byte) && number is >= byte.MinValue and <= byte.MaxValue) return (byte)number;
        return number;
    }

    private static CatalogType Define(string name, Type value, Type buffer, params string[] otherNames) =>
        new(name, value, buffer, [.. otherNames]);

    private static FrozenDictionary<string, CatalogType> NamesToTypes()
    {
        var names = new Dictionary<string, CatalogType>(StringComparer.OrdinalIgnoreCase);
        foreach (var type in All)
        {
            names.Add(type.Name, type);
            foreach (var other in type.OtherNames) names.Add(other, type);
        }
        return names.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }
}
