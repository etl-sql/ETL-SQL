# ORACLE

Connects to Oracle Database using either an **Easy Connect** host/service combination or a
pre-configured **TNS** alias. Supports full SQL pushdown, array-bound batch loading, and
connection pooling.

## Options

| Option | Description | Mandatory |
| :--- | :--- | :---: |
| `HOST` | Server name or IP | Yes (Service pattern) |
| `PORT` | Listening port (default: `1521`) | No |
| `SERVICE_NAME` | Oracle service name | Yes (Service pattern) |
| `TNS_NAME` | Oracle TNS alias | Yes (TNS pattern) |
| `USER` | Login username | Yes |
| `PASSWORD` | Login password | Yes |
| `TIMEOUT_SECONDS` | Command/query execution timeout in seconds (default: `30`) | No |
| `TABLE` | Default table context (e.g. `SCHEMA.TABLE`) | No |
| `POOLING` | Enable connection pooling (`TRUE`/`FALSE`) | No |
| `MIN_POOL_SIZE` | Minimum connections in the pool | No |
| `MAX_POOL_SIZE` | Maximum connections in the pool | No |
| `CONNECTION_LIFETIME` | Seconds a connection stays alive in the pool | No |
| `DBMS_OUTPUT` | `TRUE`/`FALSE` — log what native statements and procedures write with `DBMS_OUTPUT` (default: `FALSE`) | No |

> [!CAUTION]
> `TNS_NAME` and `SERVICE_NAME` are **mutually exclusive**. Using both in the same connection raises a
> parse error.

## Authentication

Oracle supports Easy Connect and TNS authentication:
- **Easy Connect**: Set `USER` and `PASSWORD` with `HOST`, `PORT`, and `SERVICE_NAME` (supports `'ENC:...'`, `'SECRET:...'`, or `'${ENV}'` with `Security:AllowedEnvVars`).
- **TNS Alias**: Set `TNS_NAME`, `USER`, and `PASSWORD` (or pass a raw connection string in the positional form).

## Examples

```sql
-- Service Name pattern using a secret reference (or '${ORACLE_PASSWORD}' / 'ENC:...')
CREATE CONNECTION o_dev AS ORACLE(HOST='oradb.local', PORT=1521, SERVICE_NAME='ORCL', USER='app_user', PASSWORD='SECRET:prod/oracle/app_user');

-- TNS Name pattern (traditional)
CREATE CONNECTION o_prod AS ORACLE('Data Source=MyTNS;User Id=app_user;Password=pwd;');
```

## Messages from DBMS_OUTPUT

Oracle keeps the lines that PL/SQL writes with `DBMS_OUTPUT` until the client asks for them. With `DBMS_OUTPUT = TRUE`,
the lines of an `EXECUTE` block or a procedure call appear in the output of the run and in the job history:

```sql
CREATE CONNECTION o_log AS ORACLE(HOST='oradb.local', SERVICE_NAME='ORCL', USER='app_user', PASSWORD='SECRET:prod/oracle/app_user', DBMS_OUTPUT=TRUE);

EXEC o_log.app.load_orders;
```

- The lines appear when a statement ends, not while it runs. If it fails, the lines it wrote before the failure still
  appear.
- At most 10,000 lines of a statement are shown.
- Known secrets are hidden, as in all output. Other data that a procedure prints is not.
- Each statement needs a few more round trips, so turn the option on only where you need the lines.

## Oracle SQL dialect notes

| Feature | Notes |
| :--- | :--- |
| Row capping | Uses `FETCH FIRST n ROWS ONLY` (Oracle 12c+) or `ROWNUM` |
| `DUAL` | Required in native Oracle SQL for queries without a table (e.g., `SELECT SYSDATE FROM DUAL` inside `EXECUTE ... BEGIN ... END`) |
| Identifiers | Double-quoted (`"SCHEMA"."TABLE"`); unquoted identifiers are uppercased by the connector to match Oracle's default uppercase storage, while already double-quoted names preserve case |
| `ROWNUM` / `ROWID` / `SAMPLE` | Row numbering, physical row addresses, and table sampling |
| `CONNECT BY` / `START WITH` / `PRIOR` / `NOCYCLE` / `LEVEL` / `SIBLINGS` | Hierarchical queries |
| `NVL` / `NVL2` / `DECODE` | Null-substitution and conditional expressions |
| `SYSDATE` / `TO_CHAR` / `TO_DATE` / `TO_NUMBER` / `TO_TIMESTAMP` | Date and type conversion functions |
| `MONTHS_BETWEEN` / `ADD_MONTHS` / `LAST_DAY` / `TRUNC` | Date arithmetic and truncation |
| `INSTR` / `SUBSTR` / `LPAD` / `RPAD` / `SYS_GUID` | String and identifier utility functions |
| `NULLS FIRST` / `NULLS LAST` | Supported in `ORDER BY` pushdown; table aliases omit `AS` |

The linter's `DialectKeyword` rule warns on `TOP`, `LIMIT`, and `ISNULL` in Oracle pushdown queries. Use `FETCH FIRST` (or `ROWNUM`) and `NVL` / `COALESCE` instead.

## What the database answers differently

Which queries are sent, and what follows the database, is in [Queries that the database runs](README.md#queries-that-the-database-runs). In addition:

- An empty text is `NULL` in Oracle, so `CONCAT` and `SUBSTRING` can give `NULL` where ETL-SQL gives an empty text.
- `LIKE` looks at the case of letters.
- `timestamp_column - date_column` gives a length of time in Oracle, such as `13:45:30`, not a number of days. Use `DATEDIFF`.
- Dividing one column by another runs in ETL-SQL, because the translation does not know if both are whole numbers. With `CAST(a AS DECIMAL(18,4)) / b`, Oracle runs it.
- Comparing a column with a date written as text, such as `order_date > '2024-01-31'`, runs in ETL-SQL. With `CAST('2024-01-31' AS DATE)`, Oracle runs it.
- A `FLOAT` column arrives as a `DECIMAL`: the driver does not tell it from a `NUMBER`. So `f / 2` with whole numbers in `f` gives a whole number if ETL-SQL runs it. Use `f / 2.0`.

## Write Path & Transactions

- **Bulk / write path** — Cross-source `INSERT INTO` writes each batch with one array-bound `INSERT`. A value that is too long for its column is an error. Same-connection `INSERT INTO ... SELECT` pushes down as native Oracle SQL. ETL-SQL has no `COPY INTO` statement: to reload a table, use `SELECT ... INTO`, or run `TRUNCATE TABLE` and then `INSERT INTO`.
- **Replacement** — Statements such as `SELECT ... INTO` save the result first, then lock the table, run `DELETE` and insert the rows in one transaction, so a failure or cancellation keeps the previous rows. The login needs the `DELETE` privilege, and the undo tablespace must hold the deleted rows. Delete triggers run. See [Transactional writes](../files/transactional-writes.md).
- **`MERGE` behavior** — Engine-emulated. `MERGE` against an `ORACLE` target evaluates in bounded engine memory and then changes only the matching rows, found by the primary key. A table without a usable key is rewritten through the replacement path. See [Changing single rows](../files/transactional-writes.md#merge-update-and-delete-that-change-single-rows). For large tables, bulk-load `#delta` into an Oracle staging table and run native Oracle `MERGE INTO target USING stage ON (...) WHEN MATCHED ... WHEN NOT MATCHED ...` inside `EXECUTE o_prod BEGIN ... END`.
- **Transactions** — **Not enlisted** (`OracleDataSource` does not implement `ITransactionalDataSource`). Each `WriteBatches` call and `ExecuteRawSql` statement opens its own connection and auto-commits; `BEGIN TRANSACTION` / `ROLLBACK` in ETL-SQL does not roll back Oracle writes, including `EXECUTE` blocks and `EXEC ... AT`, and a script that sends native SQL to Oracle inside a transaction is warned. For multi-statement atomicity, place the statements (with `COMMIT` / exception handling) in an explicit PL/SQL block inside `EXECUTE o_prod BEGIN ... END`.
- **`WHAT_IF` behavior** — Under `SET WHAT_IF ON`, `WriteBatches` and `TruncateAsync` return without connecting to Oracle. Pushed-down DML and `EXECUTE` blocks log the compiled SQL without executing it.
- **Idempotent-load pattern** — Truncate and bulk-load a staging table (`TRUNCATE TABLE o_prod.STAGE_ORDERS;` then `INSERT INTO o_prod.STAGE_ORDERS SELECT * FROM #delta;`), then run native Oracle `MERGE` in `EXECUTE o_prod BEGIN ... END`. Re-running after failure safely overwrites staging and reapplies the merge.

## Troubleshooting

- **ORA-12154 (TNS could not resolve service name)**: Verify `SERVICE_NAME` or EZConnect string.
- **ORA-01017 (invalid username/password)**: Confirm case-sensitivity of credentials.
- **Character Encoding**: Ensure UTF-8 or national charset compatibility on NVARCHAR columns.

## References

- [Database Connectors](README.md)
- [Connectors](../README.md)
- [SQL Server](mssql.md) · [ODBC](odbc.md)
