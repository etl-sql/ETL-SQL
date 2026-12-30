# CHARINDEX

Returns the 1-based position of the first occurrence of a substring within a string. The engine accepts exactly two arguments and always searches from the beginning.

## Syntax

```sql
CHARINDEX(find, string)
```

## Parameters

- **find** - Substring to search for.
- **string** - String to search within.

## Returns

Returns the 1-based integer position of the first match, or `0` when no match is found.

## Null Behavior

Returns `NULL` when any required argument is `NULL`.

## Examples

```sql
SELECT CHARINDEX('World', 'Hello World') AS world_position;
```

```sql
SELECT email
FROM #users
WHERE CHARINDEX('@', email) = 0;
```

## References

- [Functions](../README.md)
- [PATINDEX](patindex.md)
- [POSITION](position.md)
- [INSTR](instr.md)
