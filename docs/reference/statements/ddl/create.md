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

## Notes
- Connection types: MSSQL, POSTGRES, MYSQL, SQLITE, ORACLE, FLATFILE, SFTP, S3, SMTP, API, SNOWFLAKE, BIGQUERY, REDSHIFT, ODBC.
- Supported lifecycle modifiers vary by object kind. See the [Lifecycle Capability Matrix](../lifecycle-matrix.md) before using `CREATE IF NOT EXISTS`, `CREATE OR ALTER`, or `CREATE OR REPLACE`.
- `ENC:` prefix marks an encrypted credential value decrypted at connect time.
- `CREATE OR ALTER CONNECTION`, and a re-run of `CREATE CONNECTION` in an interactive session (VS Code, the TUI), update the connection in place: options you name replace the old values, the others are kept, and the connection is reopened from the target it was declared with. A structured connection (`SQLITE(DATABASE = ...)`, `POSTGRES(HOST = ...)`) is rebuilt from the merged options, so a re-run with a new `DATABASE` points it at that database. Outside an interactive session, a second plain `CREATE CONNECTION` with the same name is an error.
- `CREATE TABLE` is optional when using `SELECT ... INTO #table`. The schema is inferred automatically.
- `CREATE VIEW` stores a query definition only; rows are evaluated when the view is selected.
- Portal administration variants require `EXECUTE <portal-connection> BEGIN ... END`.

## References

- [Statements](../README.md)
- [DROP](drop.md)
- [ALTER](alter.md)
- [Connection Wizard Guide](../../../guides/feature-guides/connection-wizard.md)
