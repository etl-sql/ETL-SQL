# SUBSTRING

Returns a portion of a string starting at a given position.

## Syntax

```sql
SUBSTRING(string, start, length)
SUBSTR(string, start, length)
```

## Parameters

- **string** - Source string.
- **start** - 1-based starting position. Negative values count from the end.
- **length** - Number of characters to return.

## Returns

Returns the extracted substring. Returns an empty string if `start` is beyond the end of `string`.

## Null Behavior

Returns `NULL` when any required argument is `NULL`.

## Remarks

- An emoji such as 😀 counts as one character. Some emoji, such as flags and families, are made of several characters.
- Positions are **1-indexed** (first character = 1), matching SQL Server convention.
- [`SUBSTR`](substr.md) is the same, except that a negative start counts from the end.
- If `start + length` exceeds the string length, characters up to the end are returned without error.
- **Dialect Translation**: In pushdown queries, the engine transpiles `SUBSTRING` to `SUBSTR` for **Oracle** targets.

## Examples

```sql
SELECT SUBSTRING('Hello World', 7, 5) AS selected_text;
```

```sql
SELECT SUBSTR(product_code, 1, 3) AS prefix
FROM #products;
```

## References

- [Functions](../README.md)
- [LEFT](left.md)
- [RIGHT](right.md)
- [CHARINDEX](charindex.md)
