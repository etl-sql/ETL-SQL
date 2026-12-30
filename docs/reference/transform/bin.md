# BIN

Buckets numeric values into equal-width, quantile, or explicit threshold intervals and emits `bin_start`, `bin_end`, and `bin_label` columns ready for ranged-rect histograms. `BUCKETIZE` is a synonym for `BIN`.

## Syntax

```sql
TRANSFORM #target [FROM #source]
USING BIN (
    VALUE_COL = 'column_name',
    [METHOD = 'EQUAL_WIDTH' | 'QUANTILE' | 'THRESHOLDS',]
    [BINS = 5,]
    [THRESHOLDS = '0, 50, 100',]
    [BY_GROUP = 'group_col1, group_col2',]
    [BIN_START_COL = 'bin_start',]
    [BIN_END_COL = 'bin_end',]
    [BIN_LABEL_COL = 'bin_label']
);
```

## Options

- **VALUE_COL** — Numeric column to bucketize (required).
- **METHOD** — `'EQUAL_WIDTH'` (default), `'QUANTILE'`, or `'THRESHOLDS'`.
- **BINS** — Positive integer number of bins for `'EQUAL_WIDTH'` / `'QUANTILE'` (default: `5`), or comma-separated ascending numeric cutpoints when `METHOD = 'THRESHOLDS'`.
- **THRESHOLDS** — Comma-separated strictly ascending numeric edges for `METHOD = 'THRESHOLDS'` (at least two values).
- **BY_GROUP** — Optional comma-separated grouping columns; bin edges are computed per group.
- **BIN_START_COL / BIN_END_COL / BIN_LABEL_COL** — Optional output column names (defaults: `bin_start`, `bin_end`, `bin_label`). `NULL` inputs emit `NULL` in all three columns. They can't be names of source columns.

QUANTILE can produce fewer occupied bins than BINS when repeated values share a boundary.

## Examples

```sql
TRANSFORM #binned
FROM #orders
USING BIN (
    VALUE_COL = 'Amount',
    METHOD = 'EQUAL_WIDTH',
    BINS = 4
);

TRANSFORM #tiers
FROM #orders
USING BUCKETIZE (
    VALUE_COL = 'Amount',
    METHOD = 'THRESHOLDS',
    THRESHOLDS = '0, 100, 500, 1000'
);
```

## References

- [TRANSFORM Reference](README.md)
- [TRANSFORM Statement](../statements/dml/transform.md)
- [Syntax Index](../../syntax-index.md)
