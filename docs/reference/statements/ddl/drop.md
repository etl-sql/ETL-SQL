# DROP
<!-- DropCatalogObjectStatement -->
Removes a table, connection, index, or named set from the current session.

Place `IF EXISTS` immediately after the object kind. Keep the full target, including qualifiers, identifier quotes and any `ON` clause.

## Variants

- **DROP TABLE** - remove a #temp table and release its memory/disk resources.
- **DROP CONNECTION** - deregister a named connection alias.
- **DROP INDEX** - remove an index from a #temp table.
- **DROP VIEW** - remove a session-scoped query view.
- **DROP SETS** - delete a named set defined with CREATE SETS.
- **DROP SUBSCRIPTION** - delete a portal subscription.
- **DROP SAVED VIEW** - delete a portal saved report view.
- **DROP ALERT** - delete a portal report alert.

## Syntax
```sql
DROP TABLE #staging;

DROP CONNECTION MyDB;

DROP INDEX idx_id ON #staging;

DROP VIEW IF EXISTS ActiveOrders;

DROP SETS !Regions;

EXECUTE portal BEGIN
  DROP SUBSCRIPTION 12;
  DROP SAVED VIEW 'EMEA' FOR REPORT 'Daily Sales';
  DROP ALERT IF EXISTS HighFailures;
END;
```

## Examples

See syntax above.

## Notes
- Use `DROP <kind> IF EXISTS <name>` where supported; the post-name form `DROP <kind> <name> IF EXISTS` is retired. See the [Lifecycle Capability Matrix](../lifecycle-matrix.md).
- Dropping a #temp table that does not exist raises a runtime error; guard with `IF` checks if needed.
- Connections are session-scoped by default; they are automatically released when the script ends.
- Dropping an index does not drop the table.
- Portal variants require a PORTAL connection and admin/manage permissions as enforced by the portal.

## References

- [Statements](../README.md)
- [CREATE](create.md)
- [ALTER](alter.md)

References:
- [Statements](../README.md)
