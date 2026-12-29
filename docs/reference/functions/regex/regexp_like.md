# REGEXP_LIKE

Returns 1 if a string matches a PCRE regular expression pattern, 0 otherwise.

## Syntax

```sql
REGEXP_LIKE(string, pattern)
REGEXP_LIKE(string, pattern, flags)
```

## Parameters

- **string** - String to test.
- **pattern** - PCRE regular expression.
- **flags** - Optional modifier flags: `i` ignores case, `m` lets `^` and `$` match at each line, and `s` lets `.` match a line break. Without `i`, the pattern matches case.

## Returns

Returns `1` when `string` matches `pattern`; otherwise returns `0`.

## Null Behavior

Returns `NULL` when `string` or `pattern` is `NULL`.

## Examples

```sql
SELECT REGEXP_LIKE('hello@example.com', '^[^@]+@[^@]+\.[^@]+$') AS is_email;
```

```sql
SELECT *
FROM #emails
WHERE REGEXP_LIKE(email, '@gmail\.com$', 'i') = 0;
```

## References

- [Functions](../README.md)
- [REGEXP_SUBSTR](regexp_substr.md)
- [REGEXP_REPLACE](regexp_replace.md)
- [REGEXP_INSTR](regexp_instr.md)
