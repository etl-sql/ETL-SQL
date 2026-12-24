# CHAR

Returns the character corresponding to an ASCII or Unicode code point.

## Syntax

```sql
CHAR(code)
```

## Parameters

- **code** - Numeric code point.

## Returns

Returns a single-character string for the given code point.

## Null Behavior

Returns `NULL` when `code` is `NULL`.

## Remarks

- Takes any Unicode code point. `CHAR(128512)` returns 😀.
- A code that has no character, such as `-1` or `55357`, is an error.

## Examples

```sql
SELECT CHAR(65) AS upper_a;
```

```sql
UPDATE #raw
SET notes = REPLACE(notes, CHAR(13), '');
```

## References

- [Functions](../README.md)
- [ASCII](ascii.md)
- [UNICODE](unicode.md)
