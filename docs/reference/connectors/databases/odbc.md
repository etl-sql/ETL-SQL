# ODBC

Universal bridge for any source with a local ODBC driver. Supports both DSN-based and DSN-less
connections. SQL pushdown depends on the underlying provider. Use for databases and warehouses without
a native ETL-SQL connector.

## Options

| Option | Description | Mandatory |
| :--- | :--- | :---: |
| `DSN` | Pre-configured Data Source Name | No |
| `DRIVER` | ODBC driver name in curly braces (e.g. `{SQLite3 ODBC Driver}`) | No |
| `SERVER` | Server name or IP | No |
| `PORT` | Listening port | No |
| `DATABASE` | Database name or file path | No |
| `UID` / `USER` | Login username (`UID` and `USER` are synonyms) | No |
| `PASSWORD` / `PWD` | Login password (`PWD` is the ODBC-native pass-through keyword) | No |
| `CONNECT_TIMEOUT` | Login timeout in seconds | No |
| `TIMEOUT_SECONDS` | Command/query execution timeout in seconds (default: `30`) | No |
| `TABLE` | Default table context | No |
| `HTTPPATH` | HTTP endpoint path (used by Spark/Databricks ODBC drivers) | No |
| `AUTHMECH` | Driver-native authentication mechanism (e.g. `3` for PAT auth) | No |
| `SSL` | Driver-native TLS setting (e.g. `1`) | No |

> [!NOTE]
> `DSN` and `DRIVER` are mutually exclusive connection modes: use `DSN` for pre-configured system
> or user DSNs, or use `DRIVER` with at least one identifying property (`SERVER` or `DATABASE`) for
> DSN-less connections. `UID`/`USER` and `PASSWORD`/`PWD` are synonym pairs (`PWD` is kept for
> ODBC driver pass-through compatibility).

## Authentication

ODBC authentication depends on the underlying driver and DSN:
- **DSN Connection**: References a system or user DSN with configured credentials or prompt.
- **Driver-Native Pass-Through**: Supply `UID`/`USER` and `PASSWORD`/`PWD` (supports `'ENC:...'`, `'SECRET:...'`, or `'${ENV}'` with `Security:AllowedEnvVars`), plus driver-specific keys such as `AUTHMECH`.

## Examples

```sql
-- DSN pattern using a secret reference
CREATE CONNECTION odbc_prod AS ODBC(DSN='ProdSales', UID='etl', PASSWORD='SECRET:prod/odbc/password');

-- DSN-less SQLite
CREATE CONNECTION my_sqlite AS ODBC(DRIVER='{SQLite3 ODBC Driver}', DATABASE='C:\Data\local.db');
```

## Data warehouses via ODBC

The following platforms are supported through the ODBC bridge. Each requires the vendor's ODBC driver
installed on the machine running ETL-SQL.

| Platform | Native connector available? | Recommended ODBC driver |
| :--- | :---: | :--- |
| Amazon Redshift | No — use ODBC | Amazon Redshift ODBC Driver 2.x |
| Azure Synapse Analytics | No — use ODBC | ODBC Driver 18 for SQL Server |
| Databricks | No — use ODBC | Simba/Databricks ODBC Driver |
| Trino / Starburst | No — use ODBC | Starburst ODBC Driver |
| Dremio | No — use ODBC | Dremio ODBC Driver |
| Snowflake | **Yes** — use [`SNOWFLAKE`](snowflake.md) | n/a |
| BigQuery | **Yes** — use [`BIGQUERY`](bigquery.md) | n/a |

`${NAME}` placeholders read host environment variables. Each name must be listed in
`Security:AllowedEnvVars`.

```sql
-- Amazon Redshift (DSN-less)
CREATE CONNECTION redshift AS ODBC(DRIVER='{Amazon Redshift ODBC Driver (x64)}',
         SERVER='mycluster.abc123.us-east-1.redshift.amazonaws.com',
         PORT='5439', DATABASE='analytics',
         UID='etl_user', PASSWORD='${REDSHIFT_PASSWORD}',
         TIMEOUT_SECONDS='1800');

-- Azure Synapse Analytics (uses SQL Server ODBC driver)
CREATE CONNECTION synapse AS ODBC(DRIVER='{ODBC Driver 18 for SQL Server}',
         SERVER='myworkspace.sql.azuresynapse.net',
         DATABASE='AnalyticsDB',
         UID='sqladmin', PASSWORD='${SYNAPSE_PASSWORD}',
         TIMEOUT_SECONDS='1800');

-- Databricks (personal access token auth)
CREATE CONNECTION databricks AS ODBC(DRIVER='{Simba Spark ODBC Driver}',
         SERVER='adb-1234567890.1.azuredatabricks.net',
         PORT='443',
         HTTPPATH='/sql/1.0/warehouses/abcdef123456',
         AUTHMECH='3', UID='token', PASSWORD='${DATABRICKS_PAT}',
         SSL='1', TIMEOUT_SECONDS='1800');

-- Trino / Starburst
CREATE CONNECTION trino AS ODBC(DRIVER='{Starburst ODBC Driver}',
         SERVER='trino.internal.example.com', PORT='8443',
         DATABASE='analytics', UID='etl', PASSWORD='${TRINO_PASSWORD}',
         TIMEOUT_SECONDS='1800');

-- Dremio
CREATE CONNECTION dremio AS ODBC(DRIVER='{Dremio ODBC Driver 64-bit}',
         SERVER='dremio.internal.example.com', PORT='31010',
         UID='etl', PASSWORD='${DREMIO_PASSWORD}',
         TIMEOUT_SECONDS='1800');
```

> [!TIP]
> All ODBC data-warehouse connections benefit from `TIMEOUT_SECONDS = 1800` (30 minutes) since
> analytical queries routinely take minutes. Without it, the default 30-second command timeout causes
> premature cancellations on large scans.

## What the database answers differently

Which queries are sent, and what follows the database, is in [Queries that the database runs](README.md#queries-that-the-database-runs). In addition:

- ETL-SQL does not know which database the driver reaches, so only common SQL is sent: columns, comparisons, `AND`, `OR`, `NOT`, `CASE`, `COALESCE`, joins, groups and the usual totals.
- For a query with a calculation, ETL-SQL first asks the database for the types of the columns. A calculation with a text or a date runs in ETL-SQL, because some databases, such as MySQL, read them as a number.
- Sorting and `TOP` or `LIMIT` run in ETL-SQL. To let the database do that, use an `EXECUTE` block.

## Write Path & Transactions

- **Bulk / write path** — Cross-source `INSERT INTO` runs a single prepared parameterized `INSERT INTO ... VALUES (?, ...)` per row inside one transaction (the active engine transaction, or a local `OdbcTransaction` started for the write). Same-connection `INSERT INTO ... SELECT` pushes down as SQL to the underlying ODBC driver. When the engine replaces a table's contents instead of appending, it saves the result first, then runs `DELETE` and the inserts in one transaction, so a failure keeps the previous rows. This needs a table that is known to support rollback: SQL Server, Oracle, an ordinary PostgreSQL table, or a MySQL or MariaDB table that uses InnoDB. Any other database or table is refused before a change (`ODBC_REPLACE_UNSAFE`). See [Transactional writes](../files/transactional-writes.md). ETL-SQL has no `COPY INTO` statement: to reload a table, run `TRUNCATE TABLE` and then `INSERT INTO`.
- **`MERGE` behavior** — Engine-emulated. `MERGE` against an `ODBC` target evaluates in bounded engine memory and then changes only the matching rows, found by the primary key. A table without a usable key is rewritten via `DELETE` + row-by-row parameterized `INSERT`. Both work for the same databases and tables as a replacement. See [Changing single rows](../files/transactional-writes.md#merge-update-and-delete-that-change-single-rows). For large warehouse targets (Redshift, Databricks, Synapse), stage files to object storage and invoke the warehouse's native bulk-load and `MERGE` statements via `EXECUTE ... BEGIN ... END`.
- **Transactions** — Implements `ITransactionalDataSource`. `BEGIN TRANSACTION` enlists writes, pushed-down DML, and `EXECUTE ... BEGIN ... END` on an `OdbcTransaction` — actual rollback guarantees depend on whether the target driver and database support transactions. ODBC has no savepoints: after a failed replacement or row change inside a transaction, only `ROLLBACK` is possible.
- **`WHAT_IF` behavior** — Under `SET WHAT_IF ON`, `WriteBatches` and `TruncateAsync` return without touching the target. Pushed-down DML and `EXECUTE` blocks log the compiled SQL without executing it.
- **Idempotent-load pattern** — Stage into a target staging table (or cloud object storage for warehouses), then run the target database's native upsert/merge inside `EXECUTE odbc_conn BEGIN ... END` within `BEGIN TRANSACTION ... COMMIT` when supported by the driver.

## Troubleshooting

- **SQL Server TIME** — Query and table reads preserve fractional seconds and nulls with ODBC Driver 17. If the driver cannot return the time, use the SQL Server connector or cast the column to varchar(16) in the source query.

- **Driver Not Found**: Ensure 64-bit ODBC driver matching the ETL-SQL runtime architecture is installed.
- **Architecture Mismatch**: 32-bit drivers cannot be loaded by a 64-bit .NET runtime.
- **Timeout**: Set `TIMEOUT_SECONDS` in connection options to override the 30-second default.

## References

- [Database Connectors](README.md)
- [Connectors](../README.md)
- [Snowflake](snowflake.md) · [BigQuery](bigquery.md)
