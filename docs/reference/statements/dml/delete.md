# DELETE

DELETE removes rows from a target table. Without WHERE, all rows are removed; prefer TRUNCATE in that case, as it is faster.

## Syntax

```sql
DELETE FROM <target>
  [OUTPUT <DELETED.column> [AS alias], ... [INTO <audit_table>]]
  [WHERE <condition>];
```

## Examples

```sql
-- Remove specific rows
DELETE FROM #staging WHERE status = 'failed';

-- Remove old rows
DELETE FROM dbo.EventLog
  WHERE created_at < DATEADD(DAY, -90, GETDATE());

-- Conditional delete inside a loop
FOREACH @id IN (SELECT id FROM #orphans) BEGIN
  DELETE FROM dbo.Orders WHERE order_id = @id.id;
END;
```

## Guardrails

`OUTPUT` lists the deleted rows. It works on `#temp` tables. On a table of a connected database other than SQLite it is refused, because the database deletes the rows itself. Copy the rows into a `#temp` table before the `DELETE` instead.

DELETE on a connection table issues the DELETE on the remote database. DELETE on a #temp table removes rows from the in-memory working set. To remove all rows and reset identity, use TRUNCATE TABLE.

## References

- [TRUNCATE](truncate.md)
- [Statements](../README.md)
