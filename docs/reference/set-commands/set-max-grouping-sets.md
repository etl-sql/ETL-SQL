# SET MAX_GROUPING_SETS

Limits how many grouping sets one CUBE, ROLLUP or GROUPING SETS operation can produce in the engine. The session default is 1,024.

## Syntax

```sql
SET MAX_GROUPING_SETS = 64;
```

- **CUBE** — Generates two raised to the number of grouping expressions.
- **ROLLUP** — Generates one more set than the number of expressions.
- **GROUPING SETS** — Counts the listed sets, including the empty set.
- **SET SET_CUBE_LIMIT = 64** — Compatibility alias for the same setting. The last assignment wins.

## Example

The query generates two sets, one per grouping level. A limit of one would reject it.

```sql
CREATE TABLE #orders (region VARCHAR, amount INT);
INSERT INTO #orders VALUES ('East', 5), ('West', 7);
SET MAX_GROUPING_SETS = 2;
SELECT region, SUM(amount) AS total FROM #orders GROUP BY ROLLUP(region);
SET MAX_GROUPING_SETS = 1024;
```

## References

- [SET commands](README.md)
- [SELECT](../statements/dml/select.md)
