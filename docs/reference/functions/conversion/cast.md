# CAST

Converts an expression to a target ETL-SQL data type and raises an error when the value cannot be converted.

## Syntax

```sql
CAST(expression AS type)
```

## Parameters

- **expression** - The value or expression to convert.
- **type** - The target ETL-SQL data type, such as `INT`, `BIGINT`, `DECIMAL(p,s)`, `VARCHAR(n)`, `DATE`, `DATETIME`, `BOOLEAN`, or `VARBINARY`.

## Returns

Returns the converted value using the requested target type.

## Null Behavior

`CAST(NULL AS type)` returns `NULL` with the requested type. Non-null values that cannot be converted raise an execution error.

## Remarks

- Use `CAST` when invalid data should stop the script.
- Casting to `TINYINT`, `SMALLINT`, `INT`/`INTEGER` or `BIGINT` drops any fraction toward zero (`CAST(3.9 AS INT)` is `3`, `CAST(-3.9 AS INT)` is `-3`). The result must then fit the type's range in [Data Types](../../data-types.md): `CAST(256 AS TINYINT)` and `CAST(2147483648 AS INT)` raise an error. The result has the requested integer type, which typed destinations keep: a Parquet file stores `CAST(x AS INT)` as a 32-bit integer column, not a decimal. Arithmetic on the result is still exact: `CAST(2147483647 AS INT) + 1` is `2147483648`, and dividing two integers drops the fraction (`CAST(7 AS INT) / CAST(2 AS INT)` is `3`).
- Casting to a string type gives the same text on every server, whatever its locale: `DATE` values are ISO `yyyy-MM-dd` (`2024-01-08`), `DATETIME` and `TIMESTAMP` values are ISO `yyyy-MM-dd HH:mm:ss` (`2024-01-08 00:00:00`; fractional seconds only when present, then the offset for a `DATETIMEOFFSET`), and numbers use `.` as the decimal point. Use [`FORMAT`](../string/format.md) for a locale-specific layout.
- Text cast to a date type reads the same on every server: ISO first (`2024-01-08`, `2024-01-08 09:30:05`), then slash dates month first as in SQL Server and PostgreSQL (`08/01/2024` is 1 August). A slash date whose first number cannot be a month (`25/01/2024`) reads day first. [`SET DATEFORMAT DMY`](../../set-commands/set-dateformat.md) reads slash dates day first. Month names are English only. Two numbers, such as `2026-05` or `1/2`, cannot be cast to a date, because the day or the year is missing. Every engine path that reads text as a date (`DATEPART`, `DATENAME`, `EXTRACT`, `DATEDIFF`, comparisons) uses the same order.
- `DECIMAL(p,s)` rounds to `s` decimals, with halves away from zero. A number with more than `p - s` digits before the decimal point raises an error.
- `VARCHAR(n)`, `CHAR(n)` and `VARBINARY(n)` cut a longer value to `n` characters or bytes. A table column with the same type refuses a longer text instead.
- `CHAR(n)` and `NCHAR(n)` add spaces at the end of a shorter value: `CAST('ab' AS CHAR(4))` is `'ab  '`. [Comparisons ignore these spaces](../../data-types.md#spaces-at-the-end-of-a-text).
- Text cast to `TIME` needs hours and minutes, such as `11:30`. Text without a colon, such as `11`, is an error.
- An unknown type name is an error, also with `TRY_CAST`.
- Use [`TRY_CAST`](try_cast.md) when dirty source data should produce `NULL` instead of an error.
- In engine-context queries, `CAST` uses ETL-SQL conversion behavior. Inside `EXECUTE connection BEGIN ... END`, use the target database's native conversion syntax.
- SQLite has no exact decimal type. Every query on a SQLite connection runs in the engine rather than in SQLite, so the cast keeps every digit the stored value has. A value SQLite already stores as `REAL` is a double before the cast reads it. Inside an `EXECUTE` block on SQLite, `CAST(x AS DECIMAL)` is SQLite's own and yields an integer or a double. See [SQLite: Minimal Execution Profile](../../connectors/databases/sqlite.md#minimal-execution-profile).

## Examples

```sql
SELECT CAST('1' AS INT) AS customer_id;

SELECT CAST('2026-07-16' AS DATE) AS business_date;

SELECT amount_text, CAST(amount_text AS DECIMAL(18, 2)) AS amount
FROM #staging
WHERE amount_text IS NOT NULL;
```

## References

- [Functions](../README.md)
- [TRY_CAST](try_cast.md)
- [CONVERT](convert.md)
