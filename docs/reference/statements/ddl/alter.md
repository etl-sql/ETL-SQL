# ALTER
<!-- AlterCatalogObjectStatement -->
Modifies an existing object.

## Syntax
```sql
-- Add a column
ALTER TABLE #staging ADD region STRING;

-- Add a column with a default value
ALTER TABLE #staging ADD loaded_at DATE DEFAULT TODAY();

-- Drop a column
ALTER TABLE #staging DROP region;

-- Rename a column
ALTER TABLE #staging RENAME COLUMN loaded_at TO loaded_on;

-- Replace a session-scoped query view definition
ALTER VIEW ActiveOrders AS
SELECT order_id, amount
FROM #orders
WHERE status = 'Active';
```

## Examples

See syntax above.

## Notes
- Supported `ALTER` forms vary by object kind. See the [Lifecycle Capability Matrix](../lifecycle-matrix.md).
- The column actions are `ADD`, `DROP` and `RENAME COLUMN`.
- `ADD` with a `DEFAULT` fills the existing rows with that value. Without a `DEFAULT` they get `NULL`.
- Dropping a column permanently removes it and all its data from the in-memory table. Its own rules go with it.
- A column that another rule uses can't be dropped, such as a `CHECK` of another column or a key of two columns.
- A renamed column keeps its rules, and the rules that use it follow the new name.
- `ROLLBACK` undoes a column change on a temp table that was made in the transaction.
- Column names are case-insensitive.
- The linter checks INSERT and UPDATE targets against the columns in effect after each ADD, DROP or RENAME COLUMN on a declared temporary table.
- ALTER TABLE applies only to #temp tables, not external connection tables.
- `ALTER CONNECTION name WITH (OPTION = value)` changes options of an existing connection and reopens it from the target it was declared with; `ALTER CONNECTION name AS TYPE(...)` replaces the definition.
- `ALTER VIEW` requires the view to exist. Use `CREATE OR ALTER VIEW` for idempotent scripts.
- See: CREATE TABLE, CREATE VIEW, SELECT INTO

## References
- [Statements](../README.md)
