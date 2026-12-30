# EVERY

EVERY tests whether all non-null inputs are true. ANY and SOME test whether at least one is true.

## Syntax

```sql
EVERY(expression)
ANY(expression)
SOME(expression)
```

## Returns

Each aggregate returns a boolean or NULL when there are no non-null inputs.

## Example

```sql
SELECT EVERY(flag) AS all_flags, ANY(flag) AS any_flag, SOME(flag) AS some_flag
FROM (VALUES (TRUE), (FALSE), (NULL)) AS v(flag);
```

The result is false, true and true. In a comparison such as `x = ANY (subquery)`, ANY compares a value with the subquery results.

## References

- [Quantified comparisons](../../statements/query-syntax/any-all.md)
- [Functions](../README.md)
