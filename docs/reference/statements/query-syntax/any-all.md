# ANY, SOME and ALL
Compares a value with every row of a subquery that returns one column.

## Syntax
```sql
<expression> <operator> ANY (<subquery>)
<expression> <operator> SOME (<subquery>)
<expression> <operator> ALL (<subquery>)
```

- **operator** - `=`, `<>`, `!=`, `<`, `<=`, `>` or `>=`.
- **subquery** - A query with one column. It can read columns of the outer query.

`SOME` is another word for `ANY`.

## Semantics
- `ANY` is `TRUE` when the comparison is true for at least one row. `= ANY` is the same as `IN`.
- `ALL` is `TRUE` when the comparison is true for every row. `<> ALL` is the same as `NOT IN`.

| Rows of the subquery | `x > ANY (...)` | `x > ALL (...)` |
| :-- | :--: | :--: |
| None | `FALSE` | `TRUE` |
| `3`, `5` with `x = 4` | `TRUE` | `FALSE` |
| `3`, `NULL` with `x = 4` | `TRUE` | `NULL` |
| `5`, `NULL` with `x = 4` | `NULL` | `FALSE` |

When `x` is `NULL` and the subquery has rows, the result is `NULL`. To leave out missing values, add `WHERE column IS NOT NULL` to the subquery.

## Example
Products that cost more than every product of a competitor:
```sql
SELECT name, price
FROM #products
WHERE price > ALL (SELECT price FROM #competitor_prices WHERE price IS NOT NULL);
```

## References

- [Expressions and Operators](../expressions-and-operators.md)
- [Statements](../README.md)
