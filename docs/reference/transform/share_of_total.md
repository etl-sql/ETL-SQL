# SHARE_OF_TOTAL

Computes the fractional share (for example, `0.25` for 25%) of each row's numeric value relative to the group or grand total. Non-null rows divide by the sum of non-null values in the group; `NULL` input values produce `NULL` outputs.

```sql
TRANSFORM #target
FROM #source
USING SHARE_OF_TOTAL (
  VALUE_COL = 'value_column',
  BY_GROUP = 'group_column[, ...]',
  SHARE_COL = 'share_column_name'
);
```

- **VALUE_COL = 'value_column'** — The numeric column containing values to compute shares for.
- **BY_GROUP = 'group_column[, ...]'** — Optional comma-separated list of columns to partition/group by. If specified, shares are computed relative to the total of the corresponding partition group. If omitted, shares are computed relative to the grand total.
- **SHARE_COL = 'share_column_name'** — Output column name. Defaults to `'{VALUE_COL}_share'`. It can't be the name of a source column.

Negative values can put a share below zero or above one. When the total is zero, each non-null input gets a share of zero.

## Examples

Calculates sales share of each category relative to its regional total:

```sql
TRANSFORM #category_regional_shares
FROM #category_sales
USING SHARE_OF_TOTAL (
  VALUE_COL = 'Sales',
  BY_GROUP = 'Region',
  SHARE_COL = 'RegionalSalesShare'
);
```

## References

- [TRANSFORM](../statements/dml/transform.md)
- [Data Prep Helpers](../statements/data-prep.md)
- [Syntax Index](../../syntax-index.md)
