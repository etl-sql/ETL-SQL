# CREATE
Creates connections, temporary tables, indexes, or named sets.

## Variants

- **CREATE CONNECTION** - register a named alias to an external system.
- **CREATE TABLE** - define a persistent or in-session schema.
- **CREATE INDEX** - add an index to a #temp table for join/filter performance.
- **CREATE VIEW** - define a session-scoped query alias.
- **CREATE SETS** - define a named, reusable list of values (see also: USE SETS).
- **CREATE SHARE LINK** - create a portal report share link.
- **CREATE EMBED TOKEN** - create a portal embed token.
- **CREATE SAVED VIEW** - save portal report parameter values.
- **CREATE ALERT** - create a portal report alert.
- **CREATE SUBSCRIPTION** - schedule report delivery through the portal.

## Syntax
```sql
-- Connection
CREATE CONNECTION MyDB AS MSSQL (
  SERVER = 'sql01', DATABASE = 'Sales',
  USER = 'sa', PASSWORD = 'ENC:abc123=='
);

-- Temp table (explicit schema)
CREATE TABLE #staging (
  id INT, name STRING, loaded_at DATE
);

-- Index on temp table
CREATE INDEX idx_id ON #staging (id);

-- Named set
CREATE SETS !Regions BEGIN
  @North = 'North', @South = 'South', @East = 'East', @West = 'West'
END;

-- Query view
CREATE VIEW ActiveOrders AS
SELECT order_id, customer_id, amount
FROM #orders
WHERE status = 'Active';

EXECUTE portal BEGIN
  CREATE SHARE LINK 'External Review' FOR REPORT 'Daily Sales' EXPIRES '2026-12-31T23:59:59Z' INTO #link;
  CREATE EMBED TOKEN 'Ops wallboard' FOR REPORT 'Operations' INTO #embed;
  CREATE SAVED VIEW 'EMEA' FOR REPORT 'Daily Sales' PARAMETERS (@region = 'EMEA');
  CREATE ALERT HighFailures FOR REPORT 'Operations' WHEN VISUAL Failures > 10;
END;
```

## Examples

See syntax above for connections, tables, indexes, sets, and views.

## Generated Numbers

`IDENTITY` gives each new row the next number. `IDENTITY(100, 5)` starts at 100 and counts in steps of 5; the default is `IDENTITY(1, 1)`.

```sql
CREATE TABLE #orders (id INT IDENTITY, item VARCHAR(20));
INSERT INTO #orders VALUES ('pen'), ('ink');        -- ids 1 and 2
INSERT INTO #orders (id, item) VALUES (10, 'pad');  -- the next id is 11
```

- A table can have one `IDENTITY` column, with a whole-number type. The column is `NOT NULL`, and it can't have a `DEFAULT`.
- `INSERT`, `MERGE` and `BULK INSERT` can leave the column out, also without a column list.
- `DELETE` and `ROLLBACK` don't give numbers back. `TRUNCATE TABLE` starts again at the first number, except in a transaction.
- On a database connection, the database generates the numbers. MSSQL, Snowflake, PostgreSQL and Oracle support a start and a step, and MySQL only `IDENTITY(1, 1)`. Other databases refuse `IDENTITY`.

## Table Rules

The session checks the rules of its own tables when a statement writes rows. A statement that breaks a rule fails, and the table keeps the rows it had.

- `UNIQUE` and `CREATE UNIQUE INDEX` allow more than one `NULL`. An index of several columns makes their combination unique, and `DROP INDEX` ends that rule.
- `CHECK` accepts a row when its condition is unknown because of a `NULL`. Add `NOT NULL` to refuse the `NULL`.
- `REFERENCES` and `FOREIGN KEY` need the value in the other table, which must be a table of the session. A `NULL` in one of the columns is enough to pass. A table can refer to its own `PRIMARY KEY` or `UNIQUE` columns, and the rows of one statement can be in any order.
- A foreign key is only checked when rows are written to the table that has it. `DELETE`, `UPDATE` and `DROP TABLE` on the other table don't look for rows that refer to it.

## Notes
- `CREATE TABLE` on a database connection sends every rule of the table: keys, `NOT NULL`, `UNIQUE`, `CHECK` and `REFERENCES`. A database that does not support a rule returns an error.
- `CREATE TABLE` on a connection that is not a database, such as a file, is an error. Write rows to it with `SELECT ... INTO` or `INSERT INTO`.
- `CREATE TABLE` is an error if the session already has the table. Use `DROP TABLE` first, or `CREATE OR REPLACE TABLE` to replace the table and its rows. Temp tables are not private to a procedure or function, so use `CREATE OR REPLACE TABLE` in code that runs more than once.
- `CREATE TABLE IF NOT EXISTS` keeps an existing table and its rows. Oracle connections refuse it.
- Connection types: MSSQL, POSTGRES, MYSQL, SQLITE, ORACLE, FLATFILE, SFTP, S3, SMTP, API, SNOWFLAKE, BIGQUERY, REDSHIFT, ODBC.
- Supported lifecycle modifiers vary by object kind. See the [Lifecycle Capability Matrix](../lifecycle-matrix.md) before using `CREATE IF NOT EXISTS`, `CREATE OR ALTER`, or `CREATE OR REPLACE`.
- `ENC:` prefix marks an encrypted credential value decrypted at connect time.
- `CREATE OR ALTER CONNECTION`, and a re-run of `CREATE CONNECTION` in an interactive session (VS Code, the TUI), update the connection in place: options you name replace the old values, the others are kept, and the connection is reopened from the target it was declared with. A structured connection (`SQLITE(DATABASE = ...)`, `POSTGRES(HOST = ...)`) is rebuilt from the merged options, so a re-run with a new `DATABASE` points it at that database. Outside an interactive session, a second plain `CREATE CONNECTION` with the same name is an error.
- Every connection type accepts [`LINEAGE_NAME`](lineage-name.md), the name that lineage shows instead of the server and database.
- `CREATE TABLE` is optional when using `SELECT ... INTO #table`. The schema is inferred automatically.
- `CREATE VIEW` stores a query definition only; rows are evaluated when the view is selected.
- Portal administration variants require `EXECUTE <portal-connection> BEGIN ... END`.

## References

- [Statements](../README.md)
- [DROP](drop.md)
- [ALTER](alter.md)
- [LINEAGE_NAME](lineage-name.md)
- [Connection Wizard Guide](../../../guides/feature-guides/connection-wizard.md)
