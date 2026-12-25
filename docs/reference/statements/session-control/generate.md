# GENERATE
Creates synthetic or mock data rows and loads them into a #temp table. Useful for testing, seeding, and load simulation.

## Syntax
```sql
GENERATE <n> ROWS INTO #table [WITH (SEED = <number>)] AS (
  <column> = '<generator>' [, ...]
);
```

## Generators
| Generator | Description |
|---|---|
| `SEQUENCE` | Auto-incrementing integer starting at 1 |
| `SEQUENCE(<start>[, <step>[, <unit>]])` | Counts from `<start>` by `<step>` (default 1). If `<start>` is a date, `<unit>` is `DAY` (default), `MONTH`, `YEAR`, `HOUR`, `MINUTE` or `SECOND` |
| `RANDOM(<len>)` | Random text of `<len>` letters and digits |
| `RANDOM(<a>, <b>, ...)` | Random pick from a list, the same as `CHOICE`. Repeat a value to pick it more often |
| `RANDOM_INT(<min>, <max>)` | Random whole number from `<min>` to `<max>` |
| `RANDOM_DECIMAL(<min>, <max>)` | Random decimal number from `<min>` to `<max>` |
| `RANDOM_DATE(<from>, <to>)` | Random day from `<from>` to `<to>`. If one of them has a time, a random second |
| `CHOICE('a','b','c')` | Random pick from a fixed list |
| `VALUE(<literal>)` | Constant value for every row |

Any other text without this form, such as `'open'`, is a constant value for every row. An unknown generator or a wrong
argument is an error, and the target keeps its rows.

## Example
```sql
GENERATE 10000 ROWS INTO #mock AS (
  id = 'SEQUENCE(1,1)',
  name = 'RANDOM(12)',
  region = 'RANDOM(North,South,East,West)',
  sale_amount = 'RANDOM_DECIMAL(10.00,9999.99)',
  active = 'RANDOM_INT(0,1)'
);
```

## Notes
- With the same `SEED`, the rules give the same rows again.
- Row count can be a variable: `GENERATE @batchSize ROWS INTO #data AS (...)`.
- Generated tables behave identically to any other #temp table.
- See: CREATE TABLE, INSERT, DECLARE

References:
- [Statements](../README.md)


## References

- [Statements](../README.md)
