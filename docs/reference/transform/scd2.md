# SCD2

Merges an incoming snapshot (`FROM #source`) into a Type-2 Slowly Changing Dimension table (`#target`), managing `EffectiveFrom`, `EffectiveTo`, and `IsCurrent` across initial loads, unchanged rows, changed tracked attributes, and new keys.

## Syntax

```sql
TRANSFORM #dim_target
FROM #incoming_snapshot
USING SCD2 (
    KEY_COLS = '<key_col1, key_col2>',
    TRACK_COLS = '<track_col1, track_col2>',
    [EFFECTIVE_DATE = '<yyyy-MM-dd>',]
    [EFFECTIVE_FROM_COL = 'EffectiveFrom',]
    [EFFECTIVE_TO_COL = 'EffectiveTo',]
    [IS_CURRENT_COL = 'IsCurrent']
);
```

## Options

- **KEY_COLS** — Comma-separated business key columns (required). A key must be unique within `#incoming_snapshot`, and may have only one current row in the target.
- **TRACK_COLS** — Comma-separated tracked attribute columns whose changes close the prior version (`EffectiveTo = EFFECTIVE_DATE`, `IsCurrent = 0`) and open a new current version (`EffectiveFrom = EFFECTIVE_DATE`, `EffectiveTo = NULL`, `IsCurrent = 1`).
- **EFFECTIVE_DATE** — Date for newly opened and closed versions (defaults to current UTC date). A time is kept if the target's date columns can hold one, such as `DATETIME`. For `DATE` columns, which a new target gets, a time is refused: use `CAST(... AS DATE)`.
- **EFFECTIVE_FROM_COL / EFFECTIVE_TO_COL / IS_CURRENT_COL** — Optional custom SCD2 metadata column names (defaults: `EffectiveFrom`, `EffectiveTo`, `IsCurrent`).

## Before the first load

- **Temporary table** — SCD2 can create a new temporary dimension.
- **File or database** — Provide a readable target before the first load. For PostgreSQL, create the table with the snapshot columns, two effective date columns (the end date must allow NULL) and a current flag. A surrogate key or audit column absent from the snapshot prevents a safe rewrite.
- **Existing history** — Match custom column names with `EFFECTIVE_FROM_COL`, `EFFECTIVE_TO_COL` and `IS_CURRENT_COL`. New open versions use NULL even when older rows use a sentinel date.
- **Column lists** — Supply KEY_COLS and TRACK_COLS as string literals or identifiers. EFFECTIVE_DATE can use a variable.

## Rules

The target is the only copy of its history, so a load that can't keep it exact fails and changes nothing.

- **An existing target keeps its column names and types.** Snapshot values are converted to them, as `INSERT` does. A value that can't be converted is an error that names the column. Stored versions keep their exact values.
- **The snapshot needs every column of the target,** apart from the three date and status columns. A column that only the snapshot has is added to a temporary table or file. A database table must already have it.
- **Load snapshots in the order of their dates.** If a key changes and `EFFECTIVE_DATE` is before the latest date in its history, the load fails.
- **A second change on the same day** closes the first version with `EffectiveTo` equal to `EffectiveFrom`. That version stays in the table, but a query for a date does not find it.
- **`EffectiveTo` is exclusive.** It equals the `EffectiveFrom` of the next version, and is `NULL` for the current one. For a date `@d`, use `EffectiveFrom <= @d AND (EffectiveTo > @d OR EffectiveTo IS NULL)`.
- **Only `TRACK_COLS` open a new version.** A change in another column alone is not stored.
- **A key that is missing from the snapshot stays current.**
- **The whole target is written back.** If another session changed a database table meanwhile, the load fails with [`DESTINATION_CHANGED`](../connectors/files/transactional-writes.md#merge-update-delete-and-transform-that-rewrite-the-whole-table). Run it again.

## Find the rows behind an error

The duplicate count is the number of distinct business keys with multiple incoming rows. Errors name the table and the key columns, but not the key, because logs and the job history keep the text. These queries find the rows:

```sql
-- "more than one row for a key" in the snapshot
SELECT CustomerId, COUNT(*) AS n FROM #incoming_snapshot GROUP BY CustomerId HAVING COUNT(*) > 1;

-- "more than one current row for a key" in the target
SELECT CustomerId, COUNT(*) AS n FROM #dim_customer WHERE IsCurrent = 1 GROUP BY CustomerId HAVING COUNT(*) > 1;

-- "before the latest date in the history": keys with a later version than the load's date
SELECT CustomerId, EffectiveFrom, EffectiveTo FROM #dim_customer WHERE EffectiveFrom > '2026-01-01' OR EffectiveTo > '2026-01-01';

-- "cannot store a value": values that don't fit the type of the target column
SELECT CustomerId, Amount FROM #incoming_snapshot WHERE Amount IS NOT NULL AND TRY_CAST(Amount AS DECIMAL(18,4)) IS NULL;
```

## Examples

```sql
-- Initial load
TRANSFORM #dim_customer
FROM #day1_customers
USING SCD2 (
    KEY_COLS = 'CustomerId',
    TRACK_COLS = 'Tier, City',
    EFFECTIVE_DATE = '2026-01-01'
);

-- Subsequent incremental snapshot
TRANSFORM #dim_customer
FROM #day2_customers
USING SCD2 (
    KEY_COLS = 'CustomerId',
    TRACK_COLS = 'Tier, City',
    EFFECTIVE_DATE = '2026-02-01'
);
```

## References

- [TRANSFORM Reference](README.md)
- [TRANSFORM Statement](../statements/dml/transform.md)
- [Syntax Index](../../syntax-index.md)
