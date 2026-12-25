# INSERT

INSERT adds new rows to a target table from a SELECT result or a literal VALUES list.

## Syntax

```sql
INSERT INTO <target> [(col1, col2, ...)]
  SELECT ...;

INSERT INTO <target> [(col1, col2, ...)]
  VALUES (<val1>, <val2>, ...);
```

INSERT ... SELECT is the preferred form for bulk inserts from another table or query.
The columns of the query are matched by position, never by name: the first column of the query goes into the first
target column. Without a column list, the target columns are the columns of the table in their own order.
Every row needs one value for each target column. A column that the list leaves out gets its `DEFAULT`, its next
[`IDENTITY`](../ddl/create.md#generated-numbers) number, or `NULL`.

- A temp table must exist. An `INSERT` into an unknown `#table` is an error, so that a misspelt name does not take the
  rows. Create the table with `CREATE TABLE`, or use [`SELECT ... INTO`](select.md) to create it from a query.
- Each name in the column list must be a column of the table, and can occur once. Another name is an error, and nothing
  is written.
- The query must return as many columns as the target list has. Another number is an error, and nothing is written.
- If the query has the same names as the target in another order, the statement runs and gives a warning.
- An `INSERT` into a temp table that fails adds no rows.
- The query can read the target table. It sees the rows from before the statement.
- A document store has no column order. Without a column list, it keeps the names of the query.

## Examples

```sql
-- Insert from a query
INSERT INTO dbo.Archive (id, name, archived_at)
  SELECT id, name, GETDATE() FROM #staging;

-- Insert literal values
CREATE TABLE #lookup (code VARCHAR(1), label VARCHAR(20));
INSERT INTO #lookup (code, label) VALUES
  ('A', 'Active'),
  ('I', 'Inactive'),
  ('P', 'Pending');

-- Insert into a temp table for downstream use
CREATE TABLE #summary (region VARCHAR(50), total DECIMAL(18, 2));
INSERT INTO #summary (region, total)
  SELECT region, SUM(amount) FROM #sales GROUP BY region;
```

## Notes

To insert into a remote connection table, the connection must be specified via AT or via a qualified table name.
To replace all rows, use TRUNCATE followed by INSERT, or use MERGE for upsert semantics.

## References

- [Statements](../README.md)
- [SELECT](select.md)
