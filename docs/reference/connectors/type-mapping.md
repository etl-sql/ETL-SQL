# Database Native-to-Engine Type Mapping

How native database types land in the ETL-SQL engine when read from each database connector, and how
engine values are formatted when written back. Every entry below is verified against the connector's
`*DataSource.cs` implementation and `TypeConverter.cs`.

## Engine Runtime Types

Inside the engine (`#temp` tables, expressions, variables, `CAST`, and `TRANSFORM`), types follow
these rules:

- **Integers**: `TINYINT` stores as `byte`, `SMALLINT` as `short`, `INT` and `INTEGER` as `int`, and
  `BIGINT` as `long`. Arithmetic on them gives `decimal`.
- **Exact numeric**: `DECIMAL`, `NUMERIC`, and `MONEY` store as `decimal`.
- **Floating point**: `FLOAT` and `DOUBLE` store as `double`; `REAL` stores as `float`.
- **Boolean**: `BIT`, `BOOLEAN`, and `BOOL` store as `bool`.
- **Temporal**: `DATE` stores as `DateOnly`; `DATETIME`, `DATETIME2`, `SMALLDATETIME`, and `TIMESTAMP` store as `DateTime`;
  `DATETIMEOFFSET` stores as `DateTimeOffset`; `TIME` stores as `TimeSpan`.
- **Text and structured text**: `CHAR`, `NCHAR`, `VARCHAR`, `NVARCHAR`, `VARCHAR2`, `TEXT`, `NTEXT`,
  `STRING`, `JSON`, and `XML` store as `string`.
- **Binary and identifiers**: `BINARY`, `VARBINARY`, `BLOB`, and `LOB` store as `byte[]`;
  `UNIQUEIDENTIFIER`, `GUID`, and `UUID` store as `Guid`.

## How each connector stores a type

A connector stores a value in its system's normal format, or refuses it. It never rounds, cuts or drops anything by
itself.

- **`VALUE_NOT_STORABLE`** stops a statement at a value that would change. The message has the column, the number of the
  row in the write, and the type, but not the value.
- **`VALUES_CHECKED`** is a notice, once for each statement. It says that a column has a type of which the system holds only
  some values.
- To choose another form yourself, use `CAST` in the query, for example `CAST(amount AS VARCHAR)`.

These connectors declare what they do with each type, and their tests check it with the largest and smallest values.
The others follow.

<!-- BEGIN GENERATED: stored types (TypeTableTests) -->

### `NEO4J`

| ETL-SQL type | Stored as | Comes back as |
| :--- | :--- | :--- |
| `BIT` | `BOOLEAN` | The same value and type |
| `TINYINT` | `INTEGER` | The same value, after `CAST(... AS TINYINT)` |
| `SMALLINT` | `INTEGER` | The same value, after `CAST(... AS SMALLINT)` |
| `INT` | `INTEGER` | The same value, after `CAST(... AS INT)` |
| `BIGINT` | `INTEGER` | The same value and type |
| `DECIMAL` | `INTEGER or FLOAT` | The same value, after `CAST(... AS DECIMAL)`. A value that would change stops the statement. To store every value, use `CAST(... AS VARCHAR)`. |
| `REAL` | `FLOAT` | The same value, after `CAST(... AS REAL)` |
| `FLOAT` | `FLOAT` | The same value and type |
| `DATE` | `DATE` | The same value and type |
| `TIME` | `LOCAL TIME` | The same value and type |
| `DATETIME` | `LOCAL DATETIME` | The same value and type |
| `DATETIMEOFFSET` | `ZONED DATETIME` | The same value and type |
| `UNIQUEIDENTIFIER` | `STRING` | The same value, after `CAST(... AS UNIQUEIDENTIFIER)` |
| `VARCHAR` | `STRING` | The same value and type |
| `VARBINARY` | `BYTES` | The same value and type |

<!-- END GENERATED: stored types -->

---

## SQL Server (`MSSQL`)

Reads pass directly through `Microsoft.Data.SqlClient` (`reader.GetValue(i)`).

| Native Type | Engine CLR Type | Notes |
| :--- | :--- | :--- |
| `tinyint`, `smallint`, `int`, `bigint` | `byte`, `short`, `int`, `long` | Arithmetic gives `decimal` |
| `decimal`, `numeric`, `money`, `smallmoney` | `decimal` | Exact precision preserved |
| `float`, `real` | `double`, `float` | IEEE 754 |
| `bit` | `bool` | — |
| `datetimeoffset` | `DateTimeOffset` | Offset preserved end-to-end |
| `date`, `datetime`, `datetime2`, `smalldatetime` | `DateTime` | Engine `DateOnly` writes serialize as `yyyy-MM-dd` in `SqlBulkCopy` |
| `time` | `TimeSpan` | — |
| `uniqueidentifier` | `Guid` | — |
| `binary`, `varbinary`, `rowversion`, `timestamp` | `byte[]` | Use `CAST(rv AS BIGINT)` in SQL Server pushdown for numeric watermarks |
| `char`, `varchar`, `nchar`, `nvarchar`, `xml` | `string` | — |

---

## PostgreSQL (`POSTGRES`)

Reads run through `MapPostgresValue(reader, i)` over `NpgsqlDataReader.GetValue(i)`.

| Native Type | Engine CLR Type | Notes |
| :--- | :--- | :--- |
| `smallint`, `integer`, `bigint` | `short`, `int`, `long` | Arithmetic gives `decimal` |
| `numeric`, `decimal`, `money` | `decimal` | Exact precision preserved |
| `real`, `double precision` | `float`, `double` | — |
| `boolean` | `bool` | — |
| `timestamp with time zone` (`timestamptz`) | `DateTimeOffset` (UTC) | `MapPostgresValue` normalizes to UTC; writes format `yyyy-MM-dd HH:mm:ss.ffffff+00` in `COPY` and bind `NpgsqlDbType.TimestampTz` |
| `timestamp without time zone` | `DateTime` | — |
| `date` | `DateOnly` | Npgsql 6+ default |
| `interval` | `TimeSpan` | — |
| `json`, `jsonb` | `string` | Returned as JSON text; query with `JSON_VALUE` or `TRANSFORM ... USING SPLIT` |
| Arrays (`integer[]`, `text[]`, etc.) | CLR typed array (`int[]`, `string[]`, ...) | Use `ARRAY_TO_STRING(col, ',')` or `TO_JSON(col)::text` in pushdown for scalar staging |
| `uuid` | `Guid` | — |
| `bytea` | `byte[]` | — |
| `text`, `varchar`, `char` | `string` | Text-mode `COPY` writes replace embedded `\t`, `\n`, `\r` with spaces |

---

## Oracle (`ORACLE`)

Reads run through `MapOracleValue(reader.GetValue(i))` over ODP.NET.

| Native Type | Engine CLR Type | Notes |
| :--- | :--- | :--- |
| `NUMBER` (`OracleDecimal`) | `decimal` | Explicit cast in `MapOracleValue`. Values with >28–29 significant digits overflow CLR `decimal`; cast with `TO_CHAR` or `CAST(... AS BINARY_DOUBLE)` in pushdown |
| `BINARY_FLOAT`, `BINARY_DOUBLE` | `float`, `double` | — |
| `DATE` (`OracleDate`) | `DateTime` | Includes time component |
| `TIMESTAMP` (`OracleTimeStamp`) | `DateTime` | — |
| `TIMESTAMP WITH TIME ZONE` (`OracleTimeStampTZ`) | `DateTimeOffset` | Original offset preserved; writes bind `OracleDbType.TimeStampTZ` |
| `TIMESTAMP WITH LOCAL TIME ZONE` (`OracleTimeStampLTZ`) | `DateTimeOffset` | Converted using local time-zone offset |
| `INTERVAL DAY TO SECOND` (`OracleIntervalDS`) | `TimeSpan` | — |
| `VARCHAR2`, `NVARCHAR2`, `CHAR`, `CLOB` | `string` | — |
| `RAW`, `BLOB` | `byte[]` | — |

On write, `DateOnly` values are written to `DATE` and `TIMESTAMP` columns as dates, and to text columns as `yyyy-MM-dd`.

---

## MySQL / MariaDB (`MYSQL`)

Reads pass directly through `MySqlConnector` (`reader.GetValue(i)`).

| Native Type | Engine CLR Type | Notes |
| :--- | :--- | :--- |
| `TINYINT(1)` | `bool` | `MySqlConnector` default (`TreatTinyAsBoolean=true`) |
| `TINYINT`, `SMALLINT`, `INT`, `BIGINT` (signed/unsigned) | CLR integer | Arithmetic gives `decimal` |
| `DECIMAL`, `NUMERIC` | `decimal` | — |
| `FLOAT`, `DOUBLE` | `float`, `double` | — |
| `DATE`, `DATETIME`, `TIMESTAMP` | `DateTime` | Engine `DateOnly` writes serialize as `yyyy-MM-dd` for both MySQL write paths |
| `TIME` | `TimeSpan` | — |
| `JSON`, `VARCHAR`, `CHAR`, `TEXT`, `ENUM`, `SET` | `string` | `JSON` lands as JSON text |
| `BINARY`, `VARBINARY`, `BLOB` | `byte[]` | — |

---

## Snowflake (`SNOWFLAKE`)

Reads pass directly through `Snowflake.Data` (`reader.GetValue(i)`).

| Native Type | Engine CLR Type | Notes |
| :--- | :--- | :--- |
| `NUMBER(p, 0)`, `INT`, `BIGINT` | `long` / `decimal` | Arithmetic gives `decimal` |
| `NUMBER(p, s)`, `DECIMAL` | `decimal` | — |
| `FLOAT`, `DOUBLE` | `double` | — |
| `BOOLEAN` | `bool` | — |
| `VARIANT`, `OBJECT`, `ARRAY` | `string` | Returned as JSON text; parse with `JSON_VALUE` / `TRANSFORM ... USING SPLIT` or flatten in pushdown with `LATERAL FLATTEN` |
| `DATE`, `TIMESTAMP_NTZ` | `DateTime` | — |
| `TIMESTAMP_LTZ`, `TIMESTAMP_TZ` | `DateTimeOffset` | — |
| `TIME` | `TimeSpan` | — |
| `VARCHAR`, `STRING`, `TEXT` | `string` | — |
| `BINARY` | `byte[]` | — |

---

## BigQuery (`BIGQUERY`)

Reads pass directly through `Google.Cloud.BigQuery.V2` (`row[fieldName]`).

| Native Type | Engine CLR Type | Notes |
| :--- | :--- | :--- |
| `INT64` | `long` | Arithmetic gives `decimal` |
| `FLOAT64` | `double` | — |
| `NUMERIC`, `BIGNUMERIC` | `BigQueryNumeric`, `BigQueryBigNumeric` | Cast to `STRING` or `FLOAT64` in pushdown when using engine arithmetic |
| `BOOL` | `bool` | — |
| `STRING` | `string` | — |
| `BYTES` | `byte[]` | — |
| `DATE`, `DATETIME`, `TIMESTAMP` | `DateTime` | `TIMESTAMP` values are UTC |
| `TIME` | `TimeSpan` | — |
| `STRUCT` / `RECORD` | `Dictionary<string, object>` | Use `TO_JSON_STRING(col)` in SQL pushdown to land portable JSON text |
| `ARRAY<T>` | CLR array (`T[]`) | Use `UNNEST(col)` or `TO_JSON_STRING(col)` in pushdown for flat staging |

On write (`InsertRowsAsync`), engine `decimal` values serialize as invariant numeric strings because
the BigQuery REST streaming SDK does not accept CLR `decimal` directly.

---

## SQLite (`SQLITE`)

Reads pass directly through `Microsoft.Data.Sqlite` (`reader.GetValue(i)`). SQLite types values by
their stored **storage class**, not declared column affinity. A value that doesn't fit the declared type gives the notice
[`SQLITE_TYPE_MISMATCH`](databases/sqlite.md#values-that-dont-fit-their-column).

| Storage Class | Engine CLR Type | Notes |
| :--- | :--- | :--- |
| `INTEGER` | `long` | Arithmetic gives `decimal` |
| `REAL` | `double` | — |
| `TEXT` | `string` | Dates, decimals, and GUIDs stored as ISO text arrive as `string` until cast |
| `BLOB` | `byte[]` | — |
| `NULL` | `null` | — |

On write, `DateOnly` values serialize as `yyyy-MM-dd`.

---

## ODBC (`ODBC`)

Reads pass directly through `System.Data.Odbc` (`reader.GetValue(i)`), so exact CLR types depend on
the installed vendor driver. Standard SQL types map to `int`/`long`, `decimal`, `double`, `bool`,
`DateTime`, `string`, and `byte[]`. For semi-structured warehouse columns (Databricks `STRUCT`/`ARRAY`,
Redshift `SUPER`, Trino `ROW`/`JSON`), cast to `VARCHAR` or JSON text inside SQL pushdown for
predictable staging.

---

## MongoDB (`MONGODB`)

Reads run through `ConvertBsonValue(BsonValue)`.

| BSON Type | Engine CLR Type | Notes |
| :--- | :--- | :--- |
| `BsonDocument`, `BsonArray` | `string` (JSON) | Serialized via `val.ToJson()` |
| `Int32`, `Int64` | `int`, `long` | Mapped via `BsonTypeMapper.MapToDotNetValue`. Arithmetic gives `decimal` |
| `Double`, `Decimal128` | `double`, `decimal` | — |
| `Boolean`, `String`, `DateTime` | `bool`, `string`, `DateTime` | — |
| `ObjectId`, other BSON types | `ObjectId` or `string` | Fallback calls `val.ToString()` |

On write (`ConvertToBsonValue`), strings wrapped in `{...}` or `[...]` are parsed back into
`BsonDocument` / `BsonArray`.

---

## Neo4j (`NEO4J`)

For `NODE_<LABEL>`, `EDGE_<TYPE>` and `EXECUTE ... BEGIN ... END`:

| Cypher Type | Engine CLR Type | Notes |
| :--- | :--- | :--- |
| `INTEGER` | `long` | Arithmetic gives `decimal` |
| `FLOAT` | `double` | — |
| `BOOLEAN`, `STRING`, `BYTES` | `bool`, `string`, `byte[]` | — |
| `DATE` | `DateOnly` | — |
| `LOCAL TIME` | `TimeSpan` | — |
| `LOCAL DATETIME` | `DateTime` | — |
| `ZONED DATETIME` | `DateTimeOffset` | The moment and its offset. The name of a zone, such as `Europe/Paris`, is not kept |
| `DURATION`, `ZONED TIME`, `POINT` | Neo4j's own value | ETL-SQL has no such type. The value can be copied to another node. For other uses, convert it in Cypher, for example with `toString(n.span)` |
| A time with single nanoseconds, or a year outside 1 to 9999 | Neo4j's own value | ETL-SQL counts in steps of 100 nanoseconds. Use for example `datetime.truncate('microsecond', n.at)` in Cypher |
| `INode`, `IRelationship`, maps, lists (in `EXECUTE`) | `string` (JSON) | Dates and durations are ISO text. A point has `srid`, `x`, `y` and, in 3D, `z` |
| System columns (`_id`, `_labels`, `_from_id`, `_to_id`, `_from_label`, `_to_label`) | `string` | `_labels` is comma-separated |

[How each connector stores a type](#how-each-connector-stores-a-type) has the types that Neo4j gets on a write. A map or a
row is written as JSON text.

## References

- [Database Connectors](databases/README.md)
- [Connectors](README.md)
- [Data Types](../functions/README.md)
