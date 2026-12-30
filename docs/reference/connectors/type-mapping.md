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
- **In a SQL database**, the table's owner chose the type of each column, and that type decides as it does for any `INSERT`
  there. A `DECIMAL(10,2)` column rounds to two digits, and a `DATETIME2(0)` column to whole seconds. The tables below show
  the type that keeps the most.
- **In a file**, a new file gets the types of the query, and added rows get the types that the file has.
- `HELP CONNECTION <name>` and the editor show the same text as the tables below.
- To choose another form yourself, use `CAST` in the query, for example `CAST(amount AS VARCHAR)`.

These connectors declare what they do with each type, and their tests check it with the largest and smallest values.
For Snowflake and BigQuery, the tests only check what the official client
libraries send, because there is no real service to test with.

<!-- BEGIN GENERATED: stored types (TypeTableTests) -->

### `AVRO`

| ETL-SQL type | Stored as | Comes back as |
| :--- | :--- | :--- |
| `BIT` | `boolean` | The same value and type. |
| `TINYINT` | `long` | The same value. Read it with `CAST(... AS TINYINT)`. |
| `SMALLINT` | `long` | The same value. Read it with `CAST(... AS SMALLINT)`. |
| `INT` | `long` | The same value. Read it with `CAST(... AS INT)`. |
| `BIGINT` | `long` | The same value and type. |
| `DECIMAL` | `decimal(38, 18 or more)` | The same value. A value that would change stops the statement. To avoid that, use `CAST(... AS DECIMAL(38,18))`. |
| `REAL` | `double` | The same value. Read it with `CAST(... AS REAL)`. |
| `FLOAT` | `double` | The same value and type. |
| `DATE` | `date` | The same value and type. |
| `TIME` | `string` | The same value. Read it with `CAST(... AS TIME)`. |
| `DATETIME` | `string` | The same value. Read it with `CAST(... AS DATETIME)`. |
| `DATETIMEOFFSET` | `string` | The same value. Read it with `CAST(... AS DATETIMEOFFSET)`. |
| `UNIQUEIDENTIFIER` | `string` | The same value. Read it with `CAST(... AS UNIQUEIDENTIFIER)`. |
| `VARCHAR` | `string` | The same value and type. |
| `VARBINARY` | `bytes` | The same value and type. |

### `BIGQUERY`

| ETL-SQL type | Stored as | Comes back as |
| :--- | :--- | :--- |
| `BIT` | `BOOL` | The same value and type. |
| `TINYINT` | `INT64` | The same value. Read it with `CAST(... AS TINYINT)`. |
| `SMALLINT` | `INT64` | The same value. Read it with `CAST(... AS SMALLINT)`. |
| `INT` | `INT64` | The same value. Read it with `CAST(... AS INT)`. |
| `BIGINT` | `INT64` | The same value and type. |
| `DECIMAL` | `NUMERIC or BIGNUMERIC` | The same value and type. |
| `REAL` | `FLOAT64` | The same value. Read it with `CAST(... AS REAL)`. |
| `FLOAT` | `FLOAT64` | The same value and type. |
| `DATE` | `DATE` | The same value. Read it with `CAST(... AS DATE)`. |
| `TIME` | `TIME` | The same value and type, to the microsecond. |
| `DATETIME` | `DATETIME` | The same value and type, to the microsecond. |
| `DATETIMEOFFSET` | `TIMESTAMP` | The value, as the moment in UTC, to the microsecond. Read it with `... AT TIME ZONE 'UTC'`. |
| `UNIQUEIDENTIFIER` | `STRING` | The same value. Read it with `CAST(... AS UNIQUEIDENTIFIER)`. |
| `VARCHAR` | `STRING` | The same value and type. |
| `VARBINARY` | `BYTES` | The same value and type. |

### `EXCEL`

| ETL-SQL type | Stored as | Comes back as |
| :--- | :--- | :--- |
| `BIT` | `boolean` | The same value and type. |
| `TINYINT` | `number` | The same value. Read it with `CAST(... AS TINYINT)`. |
| `SMALLINT` | `number` | The same value. Read it with `CAST(... AS SMALLINT)`. |
| `INT` | `number` | The same value. Read it with `CAST(... AS INT)`. |
| `BIGINT` | `number` | The same value. Read it with `CAST(... AS BIGINT)`. A value that would change stops the statement. To avoid that, use `CAST(... AS VARCHAR)`. |
| `DECIMAL` | `number` | The value, with 15 digits if it has a fraction. Read it with `CAST(... AS DECIMAL)`. A value that would change stops the statement. To avoid that, use `CAST(... AS VARCHAR)`. |
| `REAL` | `number` | The same value. Read it with `CAST(... AS REAL)`. |
| `FLOAT` | `number` | The same value. Read it with `CAST(... AS FLOAT)`. |
| `DATE` | `date` | The same value. Read it with `CAST(... AS DATE)`. A value that would change stops the statement. To avoid that, use `CAST(... AS VARCHAR)`. |
| `TIME` | `text` | The same value. Read it with `CAST(... AS TIME)`. |
| `DATETIME` | `date` | The value, to the millisecond. A value that would change stops the statement. To avoid that, use `CAST(... AS VARCHAR)`. |
| `DATETIMEOFFSET` | `text` | The same value. Read it with `CAST(... AS DATETIMEOFFSET)`. |
| `UNIQUEIDENTIFIER` | `text` | The same value. Read it with `CAST(... AS UNIQUEIDENTIFIER)`. |
| `VARCHAR` | `text` | The same value and type, with a line feed for each line break. An empty text is read as NULL. A text that starts like a formula gets a ' in front. |
| `VARBINARY` | `hexadecimal text` | The same value. Read it with `CAST(... AS VARBINARY)`. |

### `FLATFILE`

| ETL-SQL type | Stored as | Comes back as |
| :--- | :--- | :--- |
| `BIT` | `text` | The same value. Read it with `CAST(... AS BIT)`. |
| `TINYINT` | `text` | The same value. Read it with `CAST(... AS TINYINT)`. |
| `SMALLINT` | `text` | The same value. Read it with `CAST(... AS SMALLINT)`. |
| `INT` | `text` | The same value. Read it with `CAST(... AS INT)`. |
| `BIGINT` | `text` | The same value. Read it with `CAST(... AS BIGINT)`. |
| `DECIMAL` | `text` | The same value. Read it with `CAST(... AS DECIMAL)`. |
| `REAL` | `text` | The same value. Read it with `CAST(... AS REAL)`. |
| `FLOAT` | `text` | The same value. Read it with `CAST(... AS FLOAT)`. |
| `DATE` | `text` | The same value. Read it with `CAST(... AS DATE)`. |
| `TIME` | `text` | The same value. Read it with `CAST(... AS TIME)`. |
| `DATETIME` | `text` | The same value. Read it with `CAST(... AS DATETIME)`. |
| `DATETIMEOFFSET` | `text` | The same value. Read it with `CAST(... AS DATETIMEOFFSET)`. |
| `UNIQUEIDENTIFIER` | `text` | The same value. Read it with `CAST(... AS UNIQUEIDENTIFIER)`. |
| `VARCHAR` | `text` | The same value and type, with `TRIM = OFF`. Without it, spaces at both ends are left out. A blank text is read as NULL. |
| `VARBINARY` | `hexadecimal text` | The same value. Read it with `CAST(... AS VARBINARY)`. |

### `JSON`

| ETL-SQL type | Stored as | Comes back as |
| :--- | :--- | :--- |
| `BIT` | `true or false` | The same value and type. |
| `TINYINT` | `number` | The same value. Read it with `CAST(... AS TINYINT)`. |
| `SMALLINT` | `number` | The same value. Read it with `CAST(... AS SMALLINT)`. |
| `INT` | `number` | The same value. Read it with `CAST(... AS INT)`. |
| `BIGINT` | `number` | The same value. Read it with `CAST(... AS BIGINT)`. |
| `DECIMAL` | `number` | The same value and type. |
| `REAL` | `number` | The same value. Read it with `CAST(... AS REAL)`. |
| `FLOAT` | `number` | The same value. Read it with `CAST(... AS FLOAT)`. |
| `DATE` | `string` | The same value. Read it with `CAST(... AS DATE)`. |
| `TIME` | `string` | The same value. Read it with `CAST(... AS TIME)`. |
| `DATETIME` | `string` | The same value. Read it with `CAST(... AS DATETIME)`. |
| `DATETIMEOFFSET` | `string` | The same value. Read it with `CAST(... AS DATETIMEOFFSET)`. |
| `UNIQUEIDENTIFIER` | `string` | The same value. Read it with `CAST(... AS UNIQUEIDENTIFIER)`. |
| `VARCHAR` | `string` | The same value and type, with `TRIM = OFF`. Without it, spaces at both ends are left out. |
| `VARBINARY` | `base64 string` | The same value. Read it with `CAST(... AS VARBINARY)`. |

### `MONGODB`

| ETL-SQL type | Stored as | Comes back as |
| :--- | :--- | :--- |
| `BIT` | `bool` | The same value and type. |
| `TINYINT` | `int` | The same value. Read it with `CAST(... AS TINYINT)`. |
| `SMALLINT` | `int` | The same value. Read it with `CAST(... AS SMALLINT)`. |
| `INT` | `int` | The same value and type. |
| `BIGINT` | `long` | The same value and type. |
| `DECIMAL` | `decimal` | The same value and type. |
| `REAL` | `double` | The same value. Read it with `CAST(... AS REAL)`. |
| `FLOAT` | `double` | The same value and type. |
| `DATE` | `date` | The same value. Read it with `CAST(... AS DATE)`. |
| `TIME` | `string` | The same value. Read it with `CAST(... AS TIME)`. |
| `DATETIME` | `date` | The same value. Read it with `CAST(... AS DATETIME)`. A value that would change stops the statement. To avoid that, use `CAST(... AS DATETIME2(3))`. |
| `DATETIMEOFFSET` | `date` | The same value. Read it with `CAST(... AS DATETIMEOFFSET)`. A value that would change stops the statement. To avoid that, use `CAST(... AS VARCHAR)`. |
| `UNIQUEIDENTIFIER` | `binData (UUID)` | The same value and type. |
| `VARCHAR` | `string` | The same value and type. |
| `VARBINARY` | `binData` | The same value and type. |

### `MSSQL`

| ETL-SQL type | Stored as | Comes back as |
| :--- | :--- | :--- |
| `BIT` | `bit` | The same value and type. |
| `TINYINT` | `tinyint` | The same value and type. |
| `SMALLINT` | `smallint` | The same value and type. |
| `INT` | `int` | The same value and type. |
| `BIGINT` | `bigint` | The same value and type. |
| `DECIMAL` | `decimal(p, s)` | The same value and type. |
| `REAL` | `real` | The same value and type. |
| `FLOAT` | `float` | The same value and type. |
| `DATE` | `date` | The same value. Read it with `CAST(... AS DATE)`. |
| `TIME` | `time` | The same value and type. |
| `DATETIME` | `datetime2` | The same value and type. |
| `DATETIMEOFFSET` | `datetimeoffset` | The same value and type. |
| `UNIQUEIDENTIFIER` | `uniqueidentifier` | The same value and type. |
| `VARCHAR` | `nvarchar(max)` | The same value and type. |
| `VARBINARY` | `varbinary(max)` | The same value and type. |

### `MYSQL`

| ETL-SQL type | Stored as | Comes back as |
| :--- | :--- | :--- |
| `BIT` | `tinyint(1)` | The same value and type. |
| `TINYINT` | `tinyint unsigned` | The same value and type. |
| `SMALLINT` | `smallint` | The same value and type. |
| `INT` | `int` | The same value and type. |
| `BIGINT` | `bigint` | The same value and type. |
| `DECIMAL` | `decimal(p, s)` | The same value and type. |
| `REAL` | `float` | The same value and type. |
| `FLOAT` | `double` | The same value and type. |
| `DATE` | `date` | The same value. Read it with `CAST(... AS DATE)`. |
| `TIME` | `time(6)` | The same value and type, to the microsecond. |
| `DATETIME` | `datetime(6)` | The same value and type, to the microsecond. |
| `DATETIMEOFFSET` | `datetime(6)` | The value, as the moment in UTC, to the microsecond. Read it with `... AT TIME ZONE 'UTC'`. |
| `UNIQUEIDENTIFIER` | `char(36)` | The same value and type. |
| `VARCHAR` | `longtext` | The same value and type. |
| `VARBINARY` | `longblob` | The same value and type. |

### `NEO4J`

| ETL-SQL type | Stored as | Comes back as |
| :--- | :--- | :--- |
| `BIT` | `BOOLEAN` | The same value and type. |
| `TINYINT` | `INTEGER` | The same value. Read it with `CAST(... AS TINYINT)`. |
| `SMALLINT` | `INTEGER` | The same value. Read it with `CAST(... AS SMALLINT)`. |
| `INT` | `INTEGER` | The same value. Read it with `CAST(... AS INT)`. |
| `BIGINT` | `INTEGER` | The same value and type. |
| `DECIMAL` | `INTEGER or FLOAT` | The same value. Read it with `CAST(... AS DECIMAL)`. A value that would change stops the statement. To avoid that, use `CAST(... AS VARCHAR)`. |
| `REAL` | `FLOAT` | The same value. Read it with `CAST(... AS REAL)`. |
| `FLOAT` | `FLOAT` | The same value and type. |
| `DATE` | `DATE` | The same value and type. |
| `TIME` | `LOCAL TIME` | The same value and type. |
| `DATETIME` | `LOCAL DATETIME` | The same value and type. |
| `DATETIMEOFFSET` | `ZONED DATETIME` | The same value and type. |
| `UNIQUEIDENTIFIER` | `STRING` | The same value. Read it with `CAST(... AS UNIQUEIDENTIFIER)`. |
| `VARCHAR` | `STRING` | The same value and type. |
| `VARBINARY` | `BYTES` | The same value and type. |

### `ODBC`

| ETL-SQL type | Stored as | Comes back as |
| :--- | :--- | :--- |
| `BIT` | `bit` | The same value and type. |
| `TINYINT` | `tinyint` | The same value and type. |
| `SMALLINT` | `smallint` | The same value and type. |
| `INT` | `int` | The same value and type. |
| `BIGINT` | `bigint` | The same value and type. |
| `DECIMAL` | `decimal(p, s)` | The same value and type. |
| `REAL` | `real` | The same value and type. |
| `FLOAT` | `float` | The same value and type. |
| `DATE` | `date` | The same value. Read it with `CAST(... AS DATE)`. |
| `TIME` | `time` | The same value and type. |
| `DATETIME` | `datetime2` | The same value and type. |
| `DATETIMEOFFSET` | `datetimeoffset` | The same value and type. |
| `UNIQUEIDENTIFIER` | `uniqueidentifier` | The same value and type. |
| `VARCHAR` | `nvarchar(max)` | The same value and type. |
| `VARBINARY` | `varbinary(max)` | The same value and type. |

### `ORACLE`

| ETL-SQL type | Stored as | Comes back as |
| :--- | :--- | :--- |
| `BIT` | `NUMBER(1)` | The same value. Read it with `CAST(... AS BIT)`. |
| `TINYINT` | `NUMBER(3)` | The same value. Read it with `CAST(... AS TINYINT)`. |
| `SMALLINT` | `NUMBER(5)` | The same value. Read it with `CAST(... AS SMALLINT)`. |
| `INT` | `NUMBER(10)` | The same value. Read it with `CAST(... AS INT)`. |
| `BIGINT` | `NUMBER(19)` | The same value. Read it with `CAST(... AS BIGINT)`. |
| `DECIMAL` | `NUMBER` | The same value and type. |
| `REAL` | `BINARY_FLOAT` | The same value and type. |
| `FLOAT` | `BINARY_DOUBLE` | The same value and type. |
| `DATE` | `DATE` | The same value. Read it with `CAST(... AS DATE)`. |
| `TIME` | `INTERVAL DAY TO SECOND(7)` | The same value and type. |
| `DATETIME` | `TIMESTAMP(7)` | The same value and type. |
| `DATETIMEOFFSET` | `TIMESTAMP(7) WITH TIME ZONE` | The same value and type. |
| `UNIQUEIDENTIFIER` | `VARCHAR2(36)` | The same value. Read it with `CAST(... AS UNIQUEIDENTIFIER)`. |
| `VARCHAR` | `CLOB` | The same value and type, but Oracle has no empty text: it becomes NULL. |
| `VARBINARY` | `BLOB` | The same value and type. |

### `PARQUET`

| ETL-SQL type | Stored as | Comes back as |
| :--- | :--- | :--- |
| `BIT` | `BOOLEAN` | The same value and type. |
| `TINYINT` | `UINT_8` | The same value and type. |
| `SMALLINT` | `INT_16` | The same value and type. |
| `INT` | `INT32` | The same value and type. |
| `BIGINT` | `INT64` | The same value and type. |
| `DECIMAL` | `DECIMAL(38, 18 or more)` | The same value. A value that would change stops the statement. To avoid that, use `CAST(... AS DECIMAL(38,18))`. |
| `REAL` | `DOUBLE` | The same value. Read it with `CAST(... AS REAL)`. |
| `FLOAT` | `DOUBLE` | The same value and type. |
| `DATE` | `DATE` | The same value and type. |
| `TIME` | `STRING` | The same value. Read it with `CAST(... AS TIME)`. |
| `DATETIME` | `INT96` | The same value and type. |
| `DATETIMEOFFSET` | `STRING` | The same value. Read it with `CAST(... AS DATETIMEOFFSET)`. |
| `UNIQUEIDENTIFIER` | `STRING` | The same value. Read it with `CAST(... AS UNIQUEIDENTIFIER)`. |
| `VARCHAR` | `STRING` | The same value and type. |
| `VARBINARY` | `BYTE_ARRAY` | The same value and type. |

### `POSTGRES`

| ETL-SQL type | Stored as | Comes back as |
| :--- | :--- | :--- |
| `BIT` | `boolean` | The same value and type. |
| `TINYINT` | `smallint` | The same value. Read it with `CAST(... AS TINYINT)`. |
| `SMALLINT` | `smallint` | The same value and type. |
| `INT` | `integer` | The same value and type. |
| `BIGINT` | `bigint` | The same value and type. |
| `DECIMAL` | `numeric` | The same value and type. |
| `REAL` | `real` | The same value and type. |
| `FLOAT` | `double precision` | The same value and type. |
| `DATE` | `date` | The same value and type. |
| `TIME` | `time` | The same value and type, to the microsecond. |
| `DATETIME` | `timestamp` | The same value and type, to the microsecond. |
| `DATETIMEOFFSET` | `timestamptz` | The value, as the moment in UTC, to the microsecond. Read it with `CAST(... AS DATETIMEOFFSET)`. |
| `UNIQUEIDENTIFIER` | `uuid` | The same value and type. |
| `VARCHAR` | `text` | The same value and type. |
| `VARBINARY` | `bytea` | The same value and type. |

### `SNOWFLAKE`

| ETL-SQL type | Stored as | Comes back as |
| :--- | :--- | :--- |
| `BIT` | `BOOLEAN` | The same value and type. |
| `TINYINT` | `NUMBER` | The same value. Read it with `CAST(... AS TINYINT)`. |
| `SMALLINT` | `NUMBER` | The same value. Read it with `CAST(... AS SMALLINT)`. |
| `INT` | `NUMBER` | The same value. Read it with `CAST(... AS INT)`. |
| `BIGINT` | `NUMBER` | The same value and type. |
| `DECIMAL` | `NUMBER(p, s)` | The same value and type. |
| `REAL` | `FLOAT` | The same value. Read it with `CAST(... AS REAL)`. |
| `FLOAT` | `FLOAT` | The same value and type. |
| `DATE` | `DATE` | The same value. Read it with `CAST(... AS DATE)`. |
| `TIME` | `TIME` | The same value. Read it with `CAST(... AS TIME)`. |
| `DATETIME` | `TIMESTAMP_NTZ` | The same value and type. |
| `DATETIMEOFFSET` | `TIMESTAMP_TZ` | The same value and type. |
| `UNIQUEIDENTIFIER` | `VARCHAR` | The same value. Read it with `CAST(... AS UNIQUEIDENTIFIER)`. |
| `VARCHAR` | `VARCHAR` | The same value and type. |
| `VARBINARY` | `BINARY` | The same value and type. |

### `SQLITE`

| ETL-SQL type | Stored as | Comes back as |
| :--- | :--- | :--- |
| `BIT` | `INTEGER` | The same value. Read it with `CAST(... AS BIT)`. |
| `TINYINT` | `INTEGER` | The same value. Read it with `CAST(... AS TINYINT)`. |
| `SMALLINT` | `INTEGER` | The same value. Read it with `CAST(... AS SMALLINT)`. |
| `INT` | `INTEGER` | The same value. Read it with `CAST(... AS INT)`. |
| `BIGINT` | `INTEGER` | The same value and type. |
| `DECIMAL` | `TEXT` | The same value. Read it with `CAST(... AS DECIMAL)`. |
| `REAL` | `REAL` | The same value. Read it with `CAST(... AS REAL)`. |
| `FLOAT` | `REAL` | The same value and type. |
| `DATE` | `TEXT` | The same value. Read it with `CAST(... AS DATE)`. |
| `TIME` | `TEXT` | The same value. Read it with `CAST(... AS TIME)`. |
| `DATETIME` | `TEXT` | The same value. Read it with `CAST(... AS DATETIME)`. |
| `DATETIMEOFFSET` | `TEXT` | The same value. Read it with `CAST(... AS DATETIMEOFFSET)`. |
| `UNIQUEIDENTIFIER` | `TEXT` | The same value. Read it with `CAST(... AS UNIQUEIDENTIFIER)`. |
| `VARCHAR` | `TEXT` | The same value and type. |
| `VARBINARY` | `BLOB` | The same value and type. |

### `XML`

| ETL-SQL type | Stored as | Comes back as |
| :--- | :--- | :--- |
| `BIT` | `text` | The same value. Read it with `CAST(... AS BIT)`. |
| `TINYINT` | `text` | The same value. Read it with `CAST(... AS TINYINT)`. |
| `SMALLINT` | `text` | The same value. Read it with `CAST(... AS SMALLINT)`. |
| `INT` | `text` | The same value. Read it with `CAST(... AS INT)`. |
| `BIGINT` | `text` | The same value. Read it with `CAST(... AS BIGINT)`. |
| `DECIMAL` | `text` | The same value. Read it with `CAST(... AS DECIMAL)`. |
| `REAL` | `text` | The same value. Read it with `CAST(... AS REAL)`. |
| `FLOAT` | `text` | The same value. Read it with `CAST(... AS FLOAT)`. |
| `DATE` | `text` | The same value. Read it with `CAST(... AS DATE)`. |
| `TIME` | `text` | The same value. Read it with `CAST(... AS TIME)`. |
| `DATETIME` | `text` | The same value. Read it with `CAST(... AS DATETIME)`. |
| `DATETIMEOFFSET` | `text` | The same value. Read it with `CAST(... AS DATETIMEOFFSET)`. |
| `UNIQUEIDENTIFIER` | `text` | The same value. Read it with `CAST(... AS UNIQUEIDENTIFIER)`. |
| `VARCHAR` | `text` | The same value and type, with `TRIM = OFF`. Without it, spaces at both ends are left out. |
| `VARBINARY` | `base64 text` | The same value. Read it with `CAST(... AS VARBINARY)`. |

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
| `text`, `varchar`, `char` | `string` | Tabs and line breaks are kept |

---

## Oracle (`ORACLE`)

Reads use ODP.NET. Numbers are read as `OracleDecimal`, with the places of their column.

| Native Type | Engine CLR Type | Notes |
| :--- | :--- | :--- |
| `NUMBER` (`OracleDecimal`) | `decimal` | `NUMBER(10,2)` is `DECIMAL(10,2)`, so `10.5` is `10.50`. A fraction is rounded to 28 digits. A whole number with more digits than `DECIMAL` holds is an error: use `TO_CHAR` or `CAST(... AS BINARY_DOUBLE)` in the query that Oracle runs. `FLOAT` is a `NUMBER` for the driver |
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
| `FLOAT`, `DOUBLE` | `float`, `double` | Read with all digits, although MySQL's own tools show a `FLOAT` with six |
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
| `NUMERIC`, `BIGNUMERIC` | `decimal` | A number with more digits than `DECIMAL` holds is an error. Use `CAST(n AS STRING)` in the query that BigQuery runs |
| `BOOL` | `bool` | — |
| `STRING` | `string` | — |
| `BYTES` | `byte[]` | — |
| `DATE`, `DATETIME`, `TIMESTAMP` | `DateTime` | `TIMESTAMP` values are UTC |
| `TIME` | `TimeSpan` | — |
| `STRUCT` / `RECORD` | `Dictionary<string, object>` | Use `TO_JSON_STRING(col)` in SQL pushdown to land portable JSON text |
| `ARRAY<T>` | CLR array (`T[]`) | Use `UNNEST(col)` or `TO_JSON_STRING(col)` in pushdown for flat staging |

On write, numbers, days and GUIDs are sent as text, and BigQuery reads them as the column's type.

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
`DateTime`, `string`, and `byte[]`. SQL Server's `time` and `datetimeoffset` arrive as `TimeSpan` and `DateTimeOffset`.
ETL-SQL sends a `DATETIMEOFFSET`, and a `TIME` with a fraction, as text, because .NET has no ODBC type for them. The table
above was tested with the SQL Server driver. For semi-structured warehouse columns (Databricks `STRUCT`/`ARRAY`,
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
| `Boolean`, `String`, `DateTime` | `bool`, `string`, `DateTime` | A date is in UTC |
| `UUID` (binary subtype 4), other binary | `Guid`, `byte[]` | — |
| A date outside the years 1 to 9999, or a `Decimal128` with more digits than `DECIMAL` | `string` | — |
| `ObjectId`, other BSON types | `ObjectId` or `string` | Fallback calls `val.ToString()` |

With `PARSE_JSON_STRINGS = ON`, a string wrapped in `{...}` or `[...]` is written as a document or an array.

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
