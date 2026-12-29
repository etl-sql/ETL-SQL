# Set Operations


## Syntax

```sql
SELECT region FROM #east_sales
UNION
SELECT region FROM #west_sales;

SELECT id FROM #batch_a
UNION ALL
SELECT id FROM #batch_b;

SELECT id FROM #full_list
EXCEPT
SELECT id FROM #processed;

SELECT id FROM #active
INTERSECT
SELECT id FROM #eligible;

-- MINUS is an alias for EXCEPT
SELECT id FROM #full_list
MINUS
SELECT id FROM #processed;

-- EXCEPT ALL and INTERSECT ALL keep duplicates
SELECT id FROM #full_list
EXCEPT ALL
SELECT id FROM #processed;

-- UNION [ALL] BY NAME aligns inputs by column name (not position); missing columns become NULL
SELECT 1 AS a, 2 AS b
UNION BY NAME
SELECT 20 AS b, 10 AS a;          -- columns a, b -> (1,2), (10,20)

SELECT 1 AS a, 2 AS b
UNION ALL BY NAME
SELECT 3 AS a;                    -- (1,2), (3, NULL)
```

`UNION`, `UNION ALL`, `EXCEPT` and `INTERSECT` match columns by position, and the result has the names of the first
query. Each query must return the same number of columns. `BY NAME` matches by name instead.

`UNION`, `EXCEPT` and `INTERSECT` return each row once. With `ALL` they count the rows. For a row that is `m` times in the
first query and `n` times in the second:

| Operation | Times in the result |
| :--- | :--- |
| `UNION ALL` | `m + n` |
| `EXCEPT ALL` | `m - n`, or 0 when `n` is larger |
| `INTERSECT ALL` | the smaller of `m` and `n` |

`DISTINCT` after the operation is the default and can be written: `UNION DISTINCT`. Two `NULL` values are equal here.

## Order of Evaluation

`INTERSECT` runs before `UNION`, `EXCEPT` and `MINUS`, which run from left to right. Use parentheses for another order.

```sql
-- #a, and the rows that are in both #b and #c
SELECT id FROM #a UNION SELECT id FROM #b INTERSECT SELECT id FROM #c;

-- The rows of #a and #b that are also in #c
(SELECT id FROM #a UNION SELECT id FROM #b) INTERSECT SELECT id FROM #c;
```

## Sort and Limit

`ORDER BY`, `LIMIT`, `OFFSET` and `FETCH` after the last query apply to the whole result. Use the column names of the
first query, or a position. A name of a later query works too when the first has no such name. Parentheses keep the clauses
with one query.

```sql
-- The 10 newest rows of both tables
SELECT id, created FROM #orders
UNION ALL
SELECT id, created FROM #returns
ORDER BY created DESC
LIMIT 10;

-- All orders, and the newest return
SELECT id, created FROM #orders
UNION ALL
(SELECT id, created FROM #returns ORDER BY created DESC LIMIT 1);
```

## References

- [Statement Reference](../README.md)
- [Syntax Index](../../../syntax-index.md)


## Examples

```sql
SELECT id FROM #src1
UNION ALL
SELECT id FROM #src2;
```
