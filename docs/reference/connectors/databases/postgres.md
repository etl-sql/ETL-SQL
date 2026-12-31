# POSTGRES

Connects to PostgreSQL databases using the Npgsql driver. Supports full SQL pushdown, schema
introspection, PostgreSQL-specific types, transactions, connection pooling, and SSL.

Aliases: `NPSQL`, `PG`

## Options

| Option | Description | Mandatory |
| :--- | :--- | :---: |
| `HOST` | Server name or IP address | Yes (structured) |
| `DATABASE` | Target database name | Yes (structured) |
| `USER` | Login username | Yes |
| `PASSWORD` | Login password | Yes |
| `PORT` | Listening port (default: `5432`) | No |
| `TIMEOUT_SECONDS` | Command/query execution timeout in seconds (default: `30`) | No |
| `TABLE` | Default table context | No |
| `POOLING` | Enable connection pooling (`TRUE`/`FALSE`) | No |
| `MIN_POOL_SIZE` | Minimum pool size | No |
| `MAX_POOL_SIZE` | Maximum pool size | No |
| `CONNECTION_IDLE_LIFETIME` | Seconds before an idle connection is pruned | No |
| `SSL_MODE` | `Disable`, `Allow`, `Prefer`, `Require`, `VerifyCA`, `VerifyFull` | No |
| `TRUST_SERVER_CERTIFICATE` | Bypass certificate validation (`TRUE`/`FALSE`) | No |
| `SEARCH_PATH` | Comma-separated PostgreSQL schema search path (e.g. `'analytics, public'` or `'"$user", public'`). Each entry must be a valid unquoted or double-quoted SQL identifier | No |

> [!NOTE]
> Use either structured options (`HOST`, `DATABASE`, `USER`, `PASSWORD`, ...) or a positional
> provider connection string, not both.

## Authentication

PostgreSQL supports standard credentials and SSL authentication:
- **Standard Authentication**: Set `USER` and `PASSWORD` options with `HOST` and `DATABASE` (supports `'ENC:...'`, `'SECRET:...'`, or `'${ENV}'` with `Security:AllowedEnvVars`).
- **SSL / TLS**: Set `SSL_MODE` (`Disable`, `Allow`, `Prefer`, `Require`, `VerifyCA`, `VerifyFull`) and optional `TRUST_SERVER_CERTIFICATE`. Case, `-` and `_` don't matter, so `verify-full` and `VERIFY_FULL` both mean `VerifyFull`. A value that isn't one of these fails the connection and lists the valid ones. Before 0.24 it was ignored and the driver default was used. `Disable`, `Allow` and `Prefer` don't check the server's certificate, and the linter notes them. Use `VerifyFull` for anything that crosses a network you don't control.

## Examples

```sql
-- Structured options using an allow-listed environment variable (Security:AllowedEnvVars)
CREATE CONNECTION pg_db AS POSTGRES(HOST='10.0.0.5', PORT=5432, DATABASE='inventory', USER='admin', PASSWORD='${PG_PASSWORD}');

-- Explicit schema search path (applied on every pooled connection)
CREATE CONNECTION pg_analytics AS POSTGRES(HOST='10.0.0.5', DATABASE='warehouse', USER='etl', PASSWORD='${PG_PASSWORD}', SEARCH_PATH='analytics, public');

-- Traditional string
CREATE CONNECTION pg_legacy AS POSTGRES('Host=localhost;Database=mydb;Username=etl;Password=pass');
```

## PostgreSQL SQL dialect notes

| Feature | Notes |
| :--- | :--- |
| Row capping | Uses `LIMIT` and `OFFSET` |
| `DUAL` | Not required — `SELECT 1;` runs without a `FROM` clause |
| Identifiers | Double-quoted (`"schema"."table"`); unquoted identifiers fold to lowercase. The connector leaves plain alphanumeric/underscore names unquoted and double-quotes names with special characters or explicit quotes |
| `ILIKE` / `SIMILAR` | Case-insensitive `LIKE` and SQL regex matching |
| `ON CONFLICT` / `RETURNING` | Native upsert (`DO NOTHING`, `DO UPDATE`) and DML row return clauses |
| `LATERAL` / `TABLESAMPLE` / `FILTER` | Lateral joins, table sampling, and aggregate `FILTER` / `WITHIN GROUP` clauses |
| `NOW()` / `DATE_TRUNC` / `DATE_PART` / `AGE` / `EXTRACT` | Native date/time functions |
| `STRING_AGG` / `ARRAY_AGG` / `ARRAY_TO_STRING` / `GENERATE_SERIES` | Aggregation, array, and set-returning functions |
| `JSON_BUILD_OBJECT` / `JSON_BUILD_ARRAY` / `JSONB_SET` / `JSON_ARRAY_ELEMENTS` | JSON and JSONB construction and extraction |
| `NULLS FIRST` / `NULLS LAST` | Supported in `ORDER BY` pushdown |

The linter's `DialectKeyword` rule warns on `TOP`, `PERCENT`, `ISNULL`, `CONVERT`, `ROWNUM`, `GETDATE`, and `SYSDATE` in PostgreSQL pushdown queries. Use `LIMIT`, `COALESCE`, `CAST`, and `NOW()` instead.

## What the database answers differently

Which queries are sent, and what follows the database, is in [Queries that the database runs](README.md#queries-that-the-database-runs). In addition:

- `LIKE` looks at the case of letters. Use `ILIKE` if it must not matter.
- `timestamp_column - 1` is an error in PostgreSQL. Use `DATEADD(day, -1, timestamp_column)`.
- `timestamp_column - date_column` gives an interval in PostgreSQL, not a number of days, and can stop with an error. Use `DATEDIFF`.
- A number can't be a condition: write `WHERE active <> 0`, not `WHERE active`.
- `SUM(a) / COUNT(*)` runs in ETL-SQL, because PostgreSQL gives a fraction for some types and a whole number for others. With `CAST(SUM(a) AS DECIMAL(18,4)) / COUNT(*)`, PostgreSQL runs it.

## Verified Gateway viewer context

PostgreSQL is the first Gateway connector that can consume verified application viewer context.
PostgreSQL authenticates the Gateway-local service credential, not the viewer. The Portal signs the
viewer envelope, the Gateway verifies it, and the connector installs only allowlisted values with
parameterized transaction-local `set_config` calls.

- **Role safety** — OIDC roles and groups never cause `SET ROLE` and cannot be custom claim keys.
- **Lifetime** — Settings exist only in the transaction that runs the operation.
- **Pool cleanup** — Commit, rollback, or disposal clears settings before pool reuse.
- **Fail closed** — Missing, forged, expired, replayed, cross-boundary, or unlisted context denies
  the operation.
- **Database policy** — Read `current_setting('etlsql.viewer_id', true)` and deny null or empty
  values.

See [Verified Viewer Context](../../../architecture/decisions/verified-viewer-context.md) for the
assurance boundary, envelope, reserved keys, audit contract, and resource setup.

## Write Path & Transactions

- **TRANSFORM** — Output columns use the exact target name when available. Otherwise, a single case-insensitive match uses the spelling stored by PostgreSQL. A missing or ambiguous match stops the write. The same check runs in `WHAT_IF` for connected tables.

- **Bulk / write path** — Cross-source `INSERT INTO` streams rows through Npgsql's text-mode `COPY ... FROM STDIN` (`BeginTextImportAsync`, tab-delimited, `\N` for nulls; backslashes, tabs and line breaks inside values are escaped, so they arrive unchanged; `bytea` values are sent in hex format). PostgreSQL's own input functions parse each value, so enum, `inet`, array and domain columns load from their text form. If the source or a value fails partway, the `COPY` is cancelled and none of its rows are committed; a rejected row's error names the rule, the `COPY` line and, if PostgreSQL gives it, the column. Same-connection `INSERT INTO ... SELECT` pushes down as native PostgreSQL SQL. When the engine replaces a table's contents instead of appending, it saves the new rows first, then runs `TRUNCATE TABLE` and the `COPY` in one transaction, so a failure keeps the previous rows. ETL-SQL has no `COPY INTO` statement: to reload a table, run `TRUNCATE TABLE` and then `INSERT INTO`.
- **`MERGE` behavior** — Engine-emulated. `MERGE` against a `POSTGRES` target reads both sides into bounded engine memory and then changes only the matching rows, found by the primary key. A table without a usable key is rewritten via `TRUNCATE TABLE` + `COPY ... FROM STDIN`. See [Changing single rows](../files/transactional-writes.md#merge-update-and-delete-that-change-single-rows). For large tables, stage `#delta` into a PostgreSQL staging table and run native `INSERT ... ON CONFLICT DO UPDATE` (or PostgreSQL 15+ `MERGE`) inside `EXECUTE pg_db BEGIN ... END`.
- **Transactions** — Full `ITransactionalDataSource` support. `BEGIN TRANSACTION` enlists `COPY`, pushed-down DML, `TRUNCATE`, and `EXECUTE ... BEGIN ... END` on the same `NpgsqlTransaction`; `COMMIT` persists and `ROLLBACK` discards.
- **Unsupported reads** — The connector stops and names the column for `infinity` or `-infinity` dates and timestamps, non-null arrays, intervals containing months, negative intervals or durations of a day or more, and `numeric` values such as `NaN` or numbers outside the .NET decimal range. Choose an explicit conversion in the source query, or use native SQL in `EXECUTE ... BEGIN ... END` to keep PostgreSQL values intact. A finite date such as `9999-12-31` remains valid.
- **`WHAT_IF` behavior** — Under `SET WHAT_IF ON`, `WriteBatches` and `TruncateAsync` are no-ops. Pushed-down DML and `EXECUTE` blocks log the compiled SQL without executing it.
- **Idempotent-load pattern** — Wrap `TRUNCATE` + `INSERT INTO pg_db.stage_orders SELECT * FROM #delta` and an `EXECUTE pg_db BEGIN INSERT INTO orders ... ON CONFLICT (id) DO UPDATE SET ...; END;` block inside `BEGIN TRANSACTION ... COMMIT`.

## Troubleshooting

- **Password Authentication Failed**: Verify credentials and `pg_hba.conf` rules on the PostgreSQL server.
- **SSL Connection Error**: For self-signed certificates in isolated test environments, set `TRUST_SERVER_CERTIFICATE=TRUE`.
- **Connection Refused**: Check PostgreSQL port (default 5432) and `listen_addresses`.

## References

- [Database Connectors](README.md)
- [Verified Viewer Context](../../../architecture/decisions/verified-viewer-context.md)
- [Connectors](../README.md)
- [SQL Server](mssql.md) · [MySQL & MariaDB](mysql.md)
