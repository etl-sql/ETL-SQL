# LISTAGG

Concatenates grouped values into a single string with a separator. `LISTAGG` is an alias for [`STRING_AGG`](../aggregate/string_agg.md).

## Syntax

```sql
LISTAGG(expression, separator)
LIST_AGG(expression, separator)
GROUP_CONCAT(expression [, separator])
```

## Parameters

- **expression** - Value to concatenate.
- **separator** - String placed between non-null values.

## Returns

Returns a `STRING`.

## Null Behavior

`NULL` values are ignored. If all values are `NULL`, the result is `NULL`.

## Remarks

- Use `LISTAGG` for SQL-standard or Oracle-style aggregate naming.
- Use [`STRING_AGG`](../aggregate/string_agg.md) for the T-SQL/Postgres-style name.

## Examples

In the engine, GROUP_CONCAT uses a comma when the separator is omitted. Both calls return a string.

```sql
SELECT LIST_AGG(name, '/') AS names, GROUP_CONCAT(name) AS csv_names
FROM #employees;
```

```sql
SELECT LISTAGG(name, ', ') AS names
FROM #employees;
```

```sql
SELECT department, LISTAGG(name, ', ') AS employees
FROM #employees
GROUP BY department;
```

## References

- [Functions](../README.md)
- [STRING_AGG](../aggregate/string_agg.md)
