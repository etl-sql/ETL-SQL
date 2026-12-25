# Data Types

ETL-SQL's built-in data types. For converting between them, see
[Data Type Conversion](functions/conversion/data-conversion.md).

## Numeric Types

| Type | Size | Range / Precision |
| :--- | :--- | :--- |
| `TINYINT` | 1 byte | 0 to 255 |
| `SMALLINT` | 2 bytes | -32,768 to 32,767 |
| `INT` / `INTEGER` | 4 bytes | -2,147,483,648 to 2,147,483,647 |
| `BIGINT` | 8 bytes | -9.22e18 to 9.22e18 |
| `DECIMAL(P,S)` / `NUMERIC(P,S)` | 16 bytes | Up to 28-29 significant digits. P = total digits; S = digits after decimal |
| `FLOAT` / `DOUBLE` | 8 bytes | Approximate (~15-17 significant digits) |
| `REAL` | 4 bytes | Approximate (~6-9 significant digits) |
| `MONEY` | 16 bytes | Currency. A value is rounded to 4 decimals |

A `DECIMAL(P,S)` value is rounded to `S` decimals in `CAST`, in variables and in temp-table columns. A number that needs
more than `P - S` digits before the decimal point is an error. `DECIMAL` without a precision keeps the value as it is.

### Integer Precision & Sign Constraints

Integer types (`INT`, `INTEGER`, `BIGINT`, `SMALLINT`, `TINYINT`) support optional digit precision limits and sign constraints in table definitions (both `#temp` tables and `FLATFILE` fixed-width schemas):

- `INT(N)` — Constrains integer values to a maximum of $N$ digits. Values exceeding $N$ digits cause a validation error on insert.
- `INT(N,+)` — Restricts values to positive integers only (up to $N$ digits). Negative values cause a sign constraint violation error. In `FLATFILE` fixed-width files, `INT(N,+)` omits the sign character slot, making the physical width equal to $N$.
- `INT(N,-)` — Restricts values to negative integers only (up to $N$ digits). Positive values cause a sign constraint violation error.

```sql
CREATE TABLE #stage (
    id INT(5,+),     -- 1 to 5 digits, positive values only (1 to 99999)
    delta INT(3,-),  -- 1 to 3 digits, negative values only (-1 to -999)
    code INT(6)      -- Up to 6 digits, positive or negative (-999999 to 999999)
);
```

### Text as a Number

Text is a number in the format `1234.5`. This does not depend on the language of the computer. A comma can only separate
groups of three digits, as in `1,234,567.8`. Other text with a comma, such as `1,5`, is not a number: `CAST` gives an
error and `TRY_CAST` gives `NULL`. To read a file that uses a decimal comma, write `CAST(REPLACE(v, ',', '.') AS FLOAT)`.

A number that is too large for `FLOAT` or `REAL` is an error.

## Temporal Types

| Type | Precision |
| :--- | :--- |
| `DATE` | Date only (year/month/day) |
| `TIME` | Time of day (hour/min/sec/subsecond). Text has hours below 24. A longer duration is written with its days, as in `1.02:03:04` |
| `DATETIME` | Date and time |
| `DATETIME2` | High-precision date/time (100 nanoseconds) |
| `DATETIMEOFFSET` | `DATETIME2` with time zone offset |
| `TIMESTAMP` | Alias for `DATETIME` |

**System constants:** use anywhere a datetime is expected:
- `SYSDATE` / `CURRENT_TIMESTAMP` are bare identifiers (no parentheses).
- `GETDATE()` / `NOW()` are functions, so parentheses are required.

**Date arithmetic:**
```sql
DECLARE @tomorrow = SYSDATE + 1;        -- Tomorrow
DECLARE @lastWeek = GETDATE() - 7;      -- 7 days ago
DECLARE @days INT = date2 - date1;      -- Difference in days (decimal)
```

## Character & String Types

| Type | Notes |
| :--- | :--- |
| `STRING` | Unicode text, arbitrary length |
| `VARCHAR(N)` | Unicode text, max N characters |
| `NVARCHAR(N)` | Synonym for `VARCHAR(N)` |
| `MARKDOWN` | Specialized string type that enables automatic Markdown rendering in reports |
| `CHAR(N)` / `NCHAR(N)` | Always N characters, at most 8000. A shorter value gets spaces at the end. [Comparisons ignore them](#spaces-at-the-end-of-a-text). `CHAR` without a length does not add spaces |
| `TEXT` | Alias for `STRING`; unbounded |

## Logical Types

| Type | Values | Notes |
| :--- | :--- | :--- |
| `BIT` / `BOOLEAN` / `BOOL` | `TRUE`/`FALSE`, `1`/`0` | Interchangeable |

## Binary Types

| Type | Notes |
| :--- | :--- |
| `VARBINARY(N)` / `BINARY(N)` | Raw byte sequences. A column refuses a value of more than N bytes, and `CAST` cuts it |
| `BLOB` / `IMAGE` | Alias for `VARBINARY`; typically from file connectors |

Casts to string yield Base64 or hex (e.g. `0x48656C6C6F`).

## Structured Types

| Type | Notes |
| :--- | :--- |
| `JSON` | Valid JSON string; manipulated with `JSON_*` functions |
| `XML` | Valid XML string; manipulated with `XML*` functions |
| `VECTOR` | Numeric array (e.g. `CAST('[0.1, 0.2]' AS VECTOR)`) |

## Collection & Specialized Types

| Type | Notes |
| :--- | :--- |
| `LIST` | Ordered collection. Construct with `(v1, v2, ...)` or `[v1, v2, ...]`. Used with `IN`, `FOREACH`, collection functions. Lists compare item by item. As text, a list is JSON |
| `PATH` | File system path; normalizes separators cross-platform |
| `ENCRYPTED` | A protected value: encrypted to `ENC:` in the saved script, decrypted when declared, masked on display, encrypted in checkpoints. `SECRET` and `SENSITIVE` are aliases. See [DECLARE](variables-parameters/declare.md#protected-variables) |
| `UNIQUEIDENTIFIER` / `UUID` / `GUID` | 128-bit globally unique identifier |
| `ANY` | Default when no type is declared; inferred from the assigned value |

## Numbers in a Script

- `100` and `1.5` are `DECIMAL` values, so `0.1 + 0.2` is exactly `0.3`. `1_000_000` is the same as `1000000`.
- `1e3`, `1.5E2` and `2e-1` are `FLOAT` values.
- `0xFF` is the number 255.

## How Values Compare

The same rules apply to `=`, `<`, `IN`, `BETWEEN`, `ORDER BY`, `GROUP BY`, `DISTINCT`, `JOIN` and set operations.

- **`BIT` and numbers:** `TRUE` equals `1` and `FALSE` equals `0`.
- **`DATETIMEOFFSET`:** two values are equal when they are the same moment, whatever their offsets. `10:00 -06:00` equals
  `16:00 +00:00`, and does not equal `10:00 +01:00`. A value without an offset, such as a `DATETIME`, is compared as if
  its offset were `+00:00`. `GROUP BY` returns one of the original values, with its offset.
- **`FLOAT`:** values that `DECIMAL` can't hold, such as `1e-40` or `1e300`, are compared as `FLOAT`. They are not
  rounded to 0.

### Spaces at the End of a Text

Spaces at the end of a text do not count when it is compared, as in SQL Server and MySQL: `'ab  ' = 'ab'` is true. This holds
for `=`, `<`, `IN`, `LIKE`, `ORDER BY`, `GROUP BY`, `DISTINCT`, joins, `UNIQUE` and foreign keys. The text keeps its spaces.

- Spaces at the start, tabs and line ends count.
- A group returns the first of its texts, with the spaces of that text.
- In `LIKE`, spaces at the end of the pattern count.
- `COMPARE DATASETS` and `ASSERT TABLE` report a difference of only these spaces in a value. They do not count in a key of
  `COMPARE DATASETS`.
- A query that runs in a database follows the rule of that database. PostgreSQL, Oracle and SQLite count these spaces in
  `VARCHAR`.

## Statements That Need More Memory

A statement that needs more memory than it may use stores part of its data on disk. This never changes a value or its
type. If a value has a type that can't be stored without changing it, the statement stops with
`SPILL_TYPE_NOT_SUPPORTED` and names the column. Use `CAST` to give that column a type from this page.

## References

- [Data Type Conversion](functions/conversion/data-conversion.md)
- [Functions](functions/README.md)
- [Syntax Index](../syntax-index.md)
