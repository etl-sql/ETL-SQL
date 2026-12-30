using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using ETL_SQL.Data;
using MongoDB.Bson;

namespace ETL_SQL.Connectors.Mongodb;

/// <summary>#636: how a value is stored in a document. A value that MongoDB can't hold is refused.</summary>
internal static class MongodbValues
{
    public static readonly IReadOnlyDictionary<string, TypeAnswer> Types = TypeAnswers.Of(
        ("BIT", new(TypeFit.Exact, "bool")),
        ("TINYINT", new(TypeFit.Converted, "int")),
        ("SMALLINT", new(TypeFit.Converted, "int")),
        ("INT", new(TypeFit.Exact, "int")),
        ("BIGINT", new(TypeFit.Exact, "long")),
        ("DECIMAL", new(TypeFit.Exact, "decimal")),
        ("REAL", new(TypeFit.Converted, "double")),
        ("FLOAT", new(TypeFit.Exact, "double")),
        ("DATE", new(TypeFit.Converted, "date")),
        ("TIME", new(TypeFit.Converted, "string")),
        ("DATETIME", new(TypeFit.Checked, "date", Milliseconds)),
        ("DATETIMEOFFSET", new(TypeFit.Checked, "date", "VARCHAR")),
        ("UNIQUEIDENTIFIER", new(TypeFit.Exact, "binData (UUID)")),
        ("VARCHAR", new(TypeFit.Exact, "string")),
        ("VARBINARY", new(TypeFit.Exact, "binData")));

    private const string Milliseconds = "DATETIME2(3)";

    /// <summary>The value for a field.</summary>
    /// <param name="row">The place of the row in this write, from 1.</param>
    // COMPAT_BREAK: 0.25 — a DATETIME was moved from the local time zone to UTC, and parts of a millisecond and offsets were dropped (#636)
    public static BsonValue ToField(object? value, string column, long row) => value switch
    {
        null or DBNull => BsonNull.Value,
        BsonValue own => own,
        string text => new BsonString(text),
        decimal number => new BsonDecimal128(number),
        ulong number => number <= long.MaxValue ? new BsonInt64((long)number) : new BsonDecimal128((decimal)number),
        DateOnly date => Date(date.ToDateTime(TimeOnly.MinValue)),
        // MongoDB counts milliseconds and shows every date in UTC, so the clock time stays the same.
        DateTime moment => moment.Ticks % TimeSpan.TicksPerMillisecond == 0
            ? Date(moment) : throw TypeAnswers.NotStorable("MONGODB", column, row, value, Milliseconds),
        DateTimeOffset moment => moment.Offset == TimeSpan.Zero && moment.Ticks % TimeSpan.TicksPerMillisecond == 0
            ? Date(moment.DateTime) : throw TypeAnswers.NotStorable("MONGODB", column, row, value, "VARCHAR"),
        TimeSpan or TimeOnly or char or Enum => new BsonString($"{value}"),
        Guid id => new BsonBinaryData(id, GuidRepresentation.Standard),
        byte[] bytes => new BsonBinaryData(bytes),
        IDictionary map => new BsonDocument(map.Keys.Cast<object>().Select(key => new BsonElement($"{key}", ToField(map[key], column, row)))),
        IEnumerable items => new BsonArray(items.Cast<object?>().Select(item => ToField(item, column, row))),
        _ => BsonValue.Create(value)
    };

    /// <summary>What a field is in ETL-SQL. A document or an array is JSON text.</summary>
    public static object? FromField(BsonValue? value)
    {
        switch (value)
        {
            case null or BsonNull:
                return null;
            case BsonDocument or BsonArray:
                return value.ToJson();
            case BsonBinaryData { SubType: BsonBinarySubType.UuidStandard, Bytes.Length: 16 } id:
                return id.ToGuid();
            // Outside the years 1 to 9999, or more digits than a decimal has. It is read as text, and written back only as that.
            case BsonDateTime { IsValidDateTime: false }:
                return value.ToString();
            case BsonDecimal128 number:
                return FitsDecimal(number.Value) ? Decimal128.ToDecimal(number.Value) : value.ToString();
            default:
                return BsonTypeMapper.MapToDotNetValue(value);
        }
    }

    private static bool FitsDecimal(Decimal128 number)
    {
        try
        {
            return new BsonDecimal128(Decimal128.ToDecimal(number)).Value == number;
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    private static BsonDateTime Date(DateTime moment) => new(DateTime.SpecifyKind(moment, DateTimeKind.Utc));
}
