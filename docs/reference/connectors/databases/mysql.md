# MYSQL

Native connector for MySQL and MariaDB databases using the MySqlConnector driver. Supports full SQL
pushdown, schema introspection, parameterized inserts and optional bulk loading, transactions,
connection pooling, and SSL.

Aliases: `MARIADB`

## Options

| Option | Description | Mandatory |
| :--- | :--- | :---: |
| `HOST` / `SERVER` | Server name or IP address | Yes (structured) |
| `DATABASE` | Target database name | Yes (structured) |
| `USER` / `UID` | Login username | Yes (structured) |
| `PASSWORD` | Login password | Yes (structured) |
| `PORT` | Listening port (default: `3306`) | No |
| `SSL_MODE` | TLS mode: `None`, `Disabled`, `Preferred`, `Required`, `VerifyCA`, `VerifyFull` (default: `Preferred`) | No |
| `ALLOW_PUBLIC_KEY_RETRIEVAL` | Allow RSA public key retrieval from server (`TRUE`/`FALSE`, default: `FALSE`) | No |
| `ALLOW_USER_VARIABLES` | Allow user-defined variables like `@var` inside queries (`TRUE`/`FALSE`, default: `FALSE`) | No |
| `TIMEOUT_SECONDS` | Command timeout in seconds (default: `30`) | No |
| `POOLING` | Enable connection pooling (`TRUE`/`FALSE`) | No |
| `MIN_POOL_SIZE` | Minimum pool size | No |
| `MAX_POOL_SIZE` | Maximum pool size | No |
| `CONNECTION_IDLE_TIMEOUT` | Seconds before idle pooled connections are removed | No |
| `CONNECTION_LIFETIME` | Maximum age in seconds for a pooled connection | No |
| `TABLE` | Default table context | No |

> [!NOTE]
> `HOST` and `SERVER` are synonyms (`HOST` takes precedence if both are set), and `USER` and `UID`
> are synonyms (`USER` takes precedence). Use structured options or a positional connection string,
> not both.

## Authentication

MySQL supports standard user authentication and SSL:
- **Standard Authentication**: Set `USER` (or `UID`) and `PASSWORD` options (supports `'ENC:...'`, `'SECRET:...'`, or `'${ENV}'` with `Security:AllowedEnvVars`).
- **SSL / TLS**: Set `SSL_MODE` (`None`, `Disabled`, `Preferred`, `Required`, `VerifyCA`, `VerifyFull`). Case, `-` and `_` don't matter. A value that isn't one of these fails the connection and lists the valid ones. Before 0.24 it was ignored and the driver default was used. `None`, `Disabled` and `Preferred` don't check the server's certificate, and the linter notes them. Use `VerifyFull` for anything that crosses a network you don't control.

## Examples

```sql
-- Structured property connection using allow-listed environment variable (Security:AllowedEnvVars)
CREATE CONNECTION mysql_db AS MYSQL(HOST='127.0.0.1', PORT=3306, DATABASE='inventory', USER='etl_user', PASSWORD='${MYSQL_PASSWORD}', ALLOW_PUBLIC_KEY_RETRIEVAL=TRUE);

-- Traditional connection string
CREATE CONNECTION mysql_legacy AS MYSQL('Server=localhost;Database=mydb;Uid=etl;Pwd=pass;AllowUserVariables=True;');
```

## Supported MySQL-specific SQL

The connector supports native MySQL functions and constructs when pushing queries down to the remote
server.

| Feature | Notes |
| :--- | :--- |
| `LIMIT` / `OFFSET` | MySQL standard row capping |
| `ON DUPLICATE KEY UPDATE` | Upsert behavior |
| `IFNULL` / `COALESCE` | Null-substitution functions |
| `GROUP_CONCAT` | Group string concatenation |
| `JSON_OBJECT` / `JSON_ARRAY` / `JSON_EXTRACT` | Semi-structured data manipulation |
| `STR_TO_DATE` / `DATE_FORMAT` | Date string conversion and formatting |

The keywords `TOP`, `ROWNUM`, and `PERCENT` are excluded. The T-SQL 2-argument `ISNULL` function is
excluded (use MySQL's `IFNULL` or `COALESCE`).

## What the database answers differently

Which queries are sent, and what follows the database, is in [Queries that the database runs](README.md#queries-that-the-database-runs). In addition:

- `date_column + 1` is sent as a date calculation, because MySQL alone would read the date as a number such as `20240131`. For a query that adds or subtracts, ETL-SQL first asks MySQL for the types of the columns. If a value could be a date and its type is not clear, the query runs in ETL-SQL.
- `date_column * 2` and `SUM(date_column)` give a number in MySQL. In ETL-SQL they are errors.
- A division of two columns runs in ETL-SQL. MySQL gives a fraction for whole numbers, and `NULL` for a division by 0. With a fraction in it and a divisor that is not 0, such as `amount / 2.0` or `amount * 1.0 / NULLIF(quantity, 0)`, MySQL runs it.
- `CAST(column AS INT)` and other casts to a number run in ETL-SQL, because MySQL turns text that is not a number into 0.

## Warnings

A MySQL warning, such as `Truncated incorrect INTEGER value`, appears in the output of the run and in the job history.
This covers `EXECUTE` blocks, procedure calls and queries that ETL-SQL sends to the server as a whole:

```text
MySQL warning 1292: Truncated incorrect INTEGER value: (value not shown)
```

- MySQL keeps the warnings of the last statement only. To see them for each statement, use one `EXECUTE` block for each.
- At most 20 warnings are shown, followed by the number of the others.
- Notes, such as `Unknown table` from `DROP TABLE IF EXISTS`, are not shown.
- Values in the text are masked, because more people can read the output of a run than the table. To see them, put
  `SHOW WARNINGS;` as the last statement in the `EXECUTE` block.

## Write Path & Transactions

- **Writes** — Cross-source writes use batched, parameterized `INSERT` by default. Same-connection queries can use native MySQL pushdown.
- **Bulk loading** — `MySqlBulkCopy` requires explicit `AllowLoadLocalInfile=true` in the connection string, server `local_infile` enabled and either a loopback IP address or `SslMode=VerifyFull`. ETL-SQL never enables these settings. If the server capability is unavailable or access to the variable is denied, a healthy connection uses parameterized inserts.
- **LOCAL INFILE security** — Leave local loading disabled unless you trust the server and need bulk loading. A compromised server can request files readable by the client process. Verify the identity of remote servers and keep client file permissions narrow. See [MySQL security considerations for LOAD DATA LOCAL](https://dev.mysql.com/doc/refman/8.0/en/load-data-local-security.html).
- **Write failures** — The connector chooses the route before clearing a table and never retries a failed batch through another route. If you see `MYSQL_WRITE_PARTIAL`, inspect the destination and transaction before retrying. Earlier batches may have been written.
- **Replacement** — Statements such as `SELECT … INTO` save the result first, then run `DELETE` and the inserts in one transaction, so a failure or cancellation keeps the previous rows (`MYSQL_REPLACE_FAILED`). `DELETE` runs the table's delete triggers and does not restart `AUTO_INCREMENT`; run `TRUNCATE TABLE` first if you need that. The login needs the `DELETE` privilege. Inside `BEGIN TRANSACTION`, `ROLLBACK` also brings the previous rows back. The connector refuses the replacement (`MYSQL_REPLACE_TRANSACTION`) when an earlier `CREATE TABLE` or similar statement already committed the transaction. A table whose storage engine has no transactions, such as MyISAM, is refused (`MYSQL_REPLACE_UNSAFE`), also for `MERGE`. Convert it to InnoDB, or use `TRUNCATE TABLE` and then `INSERT INTO`. See [Transactional writes](../files/transactional-writes.md).
- **Deadlocks** — MySQL rolls back the whole transaction when it ends a deadlock. Later statements in the script's transaction then fail until `ROLLBACK`.
- **`MERGE` behavior** — Engine-emulated. `MERGE` against a `MYSQL` target evaluates in bounded engine memory and then changes only the matching rows, found by the primary key. If MySQL refuses a change, all rows stay as they were (`MYSQL_CHANGE_FAILED`). A table without a usable key is rewritten through the replacement path. See [Changing single rows](../files/transactional-writes.md#merge-update-and-delete-that-change-single-rows). For large tables, load `#delta` into a staging table on the same MySQL connection and run native `INSERT INTO target ... SELECT ... FROM stage ON DUPLICATE KEY UPDATE ...` inside `EXECUTE mysql_db BEGIN ... END`.
- **Transactions** — Full `ITransactionalDataSource` support. `BEGIN TRANSACTION` enlists parameterized appends, bulk appends, pushed-down DML, and `EXECUTE ... BEGIN ... END` on the same `MySqlTransaction` (note that MySQL `TRUNCATE TABLE` and other DDL, such as `CREATE TABLE` or `DROP TABLE` in an `EXECUTE` block, cause an implicit commit on the server, so `ROLLBACK` cannot undo what ran before them).
- **`WHAT_IF` behavior** — Under `SET WHAT_IF ON`, `WriteBatches` and `TruncateAsync` are no-ops. Pushed-down DML and `EXECUTE` blocks log the compiled SQL without executing it.
- **Idempotent-load pattern** — Load `#delta` into a staging table via `INSERT INTO mysql_db.stage_items SELECT * FROM #delta`, then run `INSERT ... ON DUPLICATE KEY UPDATE` inside `EXECUTE mysql_db BEGIN ... END` within a `BEGIN TRANSACTION ... COMMIT` block (using `DELETE FROM stage_items` rather than `TRUNCATE` if you need rollback across the whole unit).

## Troubleshooting

- **Access Denied**: Confirm user grants include remote host wildcard or explicit IP permissions (`'user'@'%' or 'user'@'host'`).
- **Packet Too Large**: For large batch inserts, increase `max_allowed_packet` on the MySQL server.
- **Unknown Database**: Verify `DATABASE` exists and user has `SELECT`/`INSERT` privileges.

## References

- [Database Connectors](README.md)
- [Connectors](../README.md)
- [PostgreSQL](postgres.md) · [SQL Server](mssql.md)
