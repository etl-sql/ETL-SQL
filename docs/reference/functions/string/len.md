# LEN

Returns the number of characters in a string, or the number of items in a LIST.

## Syntax

```sql
LEN(string)
LENGTH(string)
```

## Parameters

- **string** - String or list value to measure.

## Returns

Returns an `INT` character count for strings or item count for lists. Spaces at the end count, so the length of a `CHAR(4)` value is 4. Use `LEN(RTRIM(v))` to leave them out.

## Null Behavior

Returns `NULL` when `string` is `NULL`.

## Remarks

- An emoji such as 😀 counts as one character. Some emoji, such as flags and families, are made of several characters.
- `LEN` and `LENGTH` are interchangeable aliases.
- For byte-level length, use [`DATALENGTH`](datalength.md) instead.
- **Dialect Translation**: In pushdown queries, the engine transpiles `LEN` to `LENGTH` for **Postgres** and **Oracle** targets, and `LENGTH` to `LEN` for **MSSQL** targets. `LEN` of SQL Server does not count spaces at the end.

## Examples

```sql
SELECT LEN('hello') AS character_count;
```

```sql
DECLARE @ids LIST = (1, 2, 3);
SELECT LEN(@ids) AS item_count;
```

## References

- [Functions](../README.md)
- [DATALENGTH](datalength.md)
- [CHAR_LENGTH](char_length.md)
