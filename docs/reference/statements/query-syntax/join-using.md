# JOIN USING and NATURAL JOIN
Joins two tables on columns that have the same name in both.

## Syntax
```sql
<table> [INNER | LEFT | RIGHT | FULL] JOIN <table> USING (<column> [, ...])
<table> NATURAL [INNER | LEFT | RIGHT | FULL] JOIN <table>
```

- **USING** - Joins on the columns in the list. Every table must have them. `SEMI JOIN` and `ANTI JOIN` accept it too.
- **NATURAL** - Joins on every column name that both tables have. Without such a column, the query fails.

`NATURAL JOIN` changes its meaning when a table gets a new column. Use `USING` in scripts that you keep.

## The Shared Column
The result has the shared column once. Write its name without a table:

| Join | Value of `k` |
| :-- | :-- |
| `INNER`, `LEFT` | The left table |
| `RIGHT` | The right table |
| `FULL` | `COALESCE(left.k, right.k)` |

`SELECT *` returns the shared columns first, then the other columns of each table. `left.k` and `right.k` still give the value of one table.

## Limits
- The engine must know the columns of both tables. If it does not, the query fails and asks for `ON`.
- A subquery cannot read the shared column by its name alone. Name the table there, as in `right.k`.
- `UPDATE ... FROM` does not accept `USING` or `NATURAL`.
- The engine does these joins itself. It does not send them to the database.

## Example
```sql
SELECT id, budget, actual
FROM #budget FULL JOIN #actual USING (id)
ORDER BY id;
```

## References

- [SELECT](../dml/select.md)
- [Statements](../README.md)
