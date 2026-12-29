# UPDATE

UPDATE modifies column values in existing rows. Use WHERE to limit which rows are affected; omitting it updates every row.

## Syntax

```sql
UPDATE <target>
  SET col1 = val1, col2 = val2, ...
  [OUTPUT <INSERTED.column | DELETED.column> [AS alias], ... [INTO <audit_table>]]
  [WHERE <condition>];
```

All values are computed from the row as it was before the update, so `SET a = b, b = a` swaps two columns.

`UPDATE` does not support `FROM` or `JOIN`. To derive the new values from another table, use [MERGE](merge.md).

## Examples

```sql
-- Simple update
UPDATE #orders SET status = 'complete' WHERE processed = 1;

-- Update from another table
MERGE INTO #orders AS tgt
USING #region_map AS src ON tgt.zip = src.zip
WHEN MATCHED THEN UPDATE SET region = src.region;

-- Update with expression
UPDATE #items
  SET price      = price * 1.1,
      updated_at = GETDATE()
  WHERE category = 'premium';

-- Update on a remote connection
UPDATE SalesDB.dbo.Orders
  SET shipped_at = GETDATE()
  WHERE status = 'pending' AND order_date < @cutoff;
```

## Guardrails

`OUTPUT` lists the changed rows with their old (`DELETED`) and new (`INSERTED`) values. It works on `#temp` tables. On a table of a connected database other than SQLite it is refused, because the database makes the change itself. Copy the rows into a `#temp` table before the `UPDATE` instead.

@@ROWCOUNT reflects the number of rows affected after UPDATE.

## References

- [MERGE](merge.md)
- [Statements](../README.md)
