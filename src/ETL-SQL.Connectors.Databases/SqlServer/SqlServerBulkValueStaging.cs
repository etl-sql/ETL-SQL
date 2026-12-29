using System;
using System.Globalization;

namespace ETL_SQL.Connectors.SqlServer
{
    /// <summary>
    /// Decides how an engine value reaches <see cref="Microsoft.Data.SqlClient.SqlBulkCopy"/> for one destination column.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A value whose CLR kind matches the destination column's kind is passed typed, so SqlBulkCopy converts it
    /// without a text round trip. That keeps exact decimals of any scale, integral decimals bound for integer columns,
    /// full date/time precision, binary values and Guids intact.
    /// </para>
    /// <para>
    /// Every other value and destination combination keeps the text staging this writer has always used, so its
    /// existing outcome does not change. In particular, a fractional value bound for an integer or BIT column is still
    /// rejected rather than rounded by SqlBulkCopy's client-side coercion, and text destinations receive the same text
    /// as before.
    /// </para>
    /// </remarks>
    internal static class SqlServerBulkValueStaging
    {
        internal enum DestinationKind
        {
            /// <summary>Text, unresolved or other types: the existing text staging applies to every value.</summary>
            Text,
            Integer,
            Bit,
            ExactNumeric,
            Floating,
            DateTime,
            DateTimeOffset,
            Time,
            UniqueIdentifier,
            Binary,
        }

        /// <summary>Maps a SQL Server system type name (as <c>TYPE_NAME(system_type_id)</c> returns it) to a kind.</summary>
        internal static DestinationKind KindOf(string? systemTypeName) => systemTypeName?.ToLowerInvariant() switch
        {
            "tinyint" or "smallint" or "int" or "bigint" => DestinationKind.Integer,
            "bit" => DestinationKind.Bit,
            "decimal" or "numeric" or "money" or "smallmoney" => DestinationKind.ExactNumeric,
            "float" or "real" => DestinationKind.Floating,
            "date" or "datetime" or "datetime2" or "smalldatetime" => DestinationKind.DateTime,
            "datetimeoffset" => DestinationKind.DateTimeOffset,
            "time" => DestinationKind.Time,
            "uniqueidentifier" => DestinationKind.UniqueIdentifier,
            "binary" or "varbinary" or "image" => DestinationKind.Binary,
            _ => DestinationKind.Text,
        };

        /// <summary>The existing text staging: what the writer's string-typed staging column stored for the value.</summary>
        internal static object StageAsText(object? value) => value switch
        {
            null or DBNull => DBNull.Value,
            DateOnly date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            _ => value,
        };

        /// <summary>The staged value for a destination column of the given kind (an object-typed staging column).</summary>
        internal static object Stage(object? value, DestinationKind kind)
        {
            if (value is null or DBNull) return DBNull.Value;
            if (value is not DateOnly && TypedValue(value, kind) is { } typed) return typed;

            var text = StageAsText(value);
            return text is string ? text : Convert.ToString(text, CultureInfo.CurrentCulture) ?? string.Empty;
        }

        private static object? TypedValue(object value, DestinationKind kind) => kind switch
        {
            DestinationKind.Integer when IsIntegral(value) => value,
            DestinationKind.Integer when value is decimal d && d == decimal.Truncate(d) => d,
            DestinationKind.Bit when value is bool || IsIntegral(value) => value,
            DestinationKind.ExactNumeric when value is decimal || IsIntegral(value) => value,
            DestinationKind.Floating when value is double or float => value,
            DestinationKind.DateTime when value is System.DateTime => value,
            DestinationKind.DateTimeOffset when value is System.DateTimeOffset => value,
            DestinationKind.Time when value is TimeSpan or TimeOnly => value,
            DestinationKind.UniqueIdentifier when value is Guid => value,
            DestinationKind.Binary when value is byte[] => value,
            DestinationKind.Binary when value is ReadOnlyMemory<byte> memory => memory.ToArray(),
            _ => null,
        };

        private static bool IsIntegral(object value) =>
            value is sbyte or byte or short or ushort or int or uint or long or ulong;
    }
}
