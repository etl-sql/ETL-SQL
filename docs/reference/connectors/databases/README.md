# DATABASES Reference

[« Back to parent](../README.md)

| Page | Description |
| :--- | :--- |
| [BIGQUERY](bigquery.md) | Native connector for Google BigQuery. Uses the BigQuery REST API (not ADO.NET). Supports full Standard |
| [MONGODB](mongodb.md) | Connects to a MongoDB document database using the official MongoDB.Driver. Querying a `MONGODB` |
| [MSSQL](mssql.md) | Connects to Microsoft SQL Server or Azure SQL Database. Supports full SQL pushdown, transactions, |
| [MYSQL](mysql.md) | Native connector for MySQL and MariaDB databases using the MySqlConnector driver. Supports full SQL |
| [NEO4J](neo4j.md) | Graph database connector supporting property-graph ingestion and Cypher pass-through querying via the |
| [ODBC](odbc.md) | Universal bridge for any source with a local ODBC driver. Supports both DSN-based and DSN-less |
| [ORACLE](oracle.md) | Connects to Oracle Database using either an **Easy Connect** host/service combination or a |
| [POSTGRES](postgres.md) | Connects to PostgreSQL databases using the Npgsql driver. Supports full SQL pushdown, schema |
| [SNOWFLAKE](snowflake.md) | Native connector for the Snowflake Cloud Data Platform. Supports full SQL pushdown, schema |
| [SQLITE](sqlite.md) | Connects to local or in-memory SQLite databases using the lightweight Microsoft.Data.Sqlite driver. |

## Capability Matrix

Every cell below is verified against the connector's `IDataSource` implementation. See each connector's **Write Path & Transactions** section for full details.

| Connector | Transactions | SQL Pushdown | Write / Bulk Path | Schema Introspection | `WHAT_IF` | Default Timeout | Auth Modes |
| :--- | :--- | :--- | :--- | :--- | :--- | :---: | :--- |
| [BIGQUERY](bigquery.md) | No (auto-commit per statement) | Yes (Standard SQL) | Streaming inserts (`InsertRowsAsync`, no replay) | Yes (`ListTables` + `INFORMATION_SCHEMA`, needs `DATASET`) | Skips writes, truncates & pushed DML | `1800s` | Service-account JSON (`CREDENTIAL_FILE`), ADC |
| [MONGODB](mongodb.md) | No | No (read-only JSON filter/pipeline via `EXECUTE ... BEGIN ... END`) | Batch `InsertManyAsync`, or `BulkWriteAsync` `ReplaceOneModel` upsert with `KEY_COLUMNS` (`APPEND=FALSE` drops collection) | Sampled (`ListCollectionNames` + first document) | Skips writes, drops & `EXECUTE` | `30s` | Username/password (`USER`/`PASSWORD` or URI, SCRAM) |
| [MSSQL](mssql.md) | Yes (`SqlTransaction`) | Yes (T-SQL; native same-conn `MERGE`) | `SqlBulkCopy` | Yes (catalog provider + `INFORMATION_SCHEMA`) | Skips writes, truncates & pushed DML | `30s` | `AUTH_MODE`: `SQL`, `WINDOWS` (`TRUSTED_CONNECTION`), `ENTRA_DEFAULT`, `ENTRA_MANAGED_IDENTITY`, `ENTRA_SERVICE_PRINCIPAL` |
| [MYSQL](mysql.md) | Yes (`MySqlTransaction`) | Yes (MySQL) | Parameterized inserts or opt-in `MySqlBulkCopy` | Yes (catalog provider + `INFORMATION_SCHEMA`) | Skips writes, truncates & pushed DML | `30s` | Username/password (`USER`/`PASSWORD`), SSL (`SSL_MODE`) |
| [NEO4J](neo4j.md) | Yes (enlisted session tx / `ExecuteWriteAsync`) | No (Cypher via `EXECUTE ... BEGIN ... END`) | Batched Cypher `UNWIND` (`CREATE`, or `MERGE` with `KEY_COLUMNS`) | Sampled (`db.labels` + `SCHEMA_SAMPLE_SIZE=1000`) | Skips writes, truncates & mutating Cypher | `30s` | Basic auth (`USER`/`PASSWORD`), URI TLS (`+s`/`+ssc`) |
| [ODBC](odbc.md) | Yes (`OdbcTransaction`, driver-dependent) | Yes (driver-dependent) | Parameterized row-by-row `INSERT` in tx | Driver-dependent (`GetSchema`) | Skips writes, truncates & pushed DML | `30s` | DSN, `UID`/`USER` + `PASSWORD`/`PWD`, driver `AUTHMECH` |
| [ORACLE](oracle.md) | No (auto-commit; use PL/SQL in `EXECUTE`) | Yes (Oracle SQL) | Array-bound inserts | Yes (`all_tables` / `all_views` + `ROWNUM = 0`) | Skips writes, truncates & pushed DML | `30s` | Easy Connect or TNS (`USER`/`PASSWORD`) |
| [POSTGRES](postgres.md) | Yes (`NpgsqlTransaction`) | Yes (PostgreSQL) | Text-mode `COPY ... FROM STDIN` | Yes (catalog provider + `INFORMATION_SCHEMA`) | Skips writes, truncates & pushed DML | `30s` | Username/password (`USER`/`PASSWORD`), SSL (`SSL_MODE`) |
| [SNOWFLAKE](snowflake.md) | Yes (shared session tx) | Yes (Snowflake SQL) | Parameterized row-by-row `INSERT` | Yes (`INFORMATION_SCHEMA`) | Skips writes, truncates & pushed DML | `1800s` | Username/password, RSA key-pair JWT (`PRIVATE_KEY_FILE` + optional `PRIVATE_KEY_PASSPHRASE`) |
| [SQLITE](sqlite.md) | Yes (`SqliteTransaction`, single-writer) | No: [minimal execution profile](sqlite.md#minimal-execution-profile); `EXECUTE` runs SQLite SQL | Parameterized row-by-row `INSERT` in tx (`DELETE` on `APPEND=FALSE`); `UPDATE`/`DELETE` refused | Yes (catalog provider + `PRAGMA table_info`) | Skips writes and truncates; refusals still reported | `30s` | File-system permissions (no DB password; `Mode=ReadOnly` via conn string) |

## Queries that the database runs

If all tables of a query are in one connection with SQL pushdown, ETL-SQL translates the query and the database runs it.
The same goes for `INSERT`, `UPDATE`, `DELETE` and `MERGE`. The rule is: **what is sent means the same as the script.** If a
part of the query has no such form in the database, the query is not sent. ETL-SQL then reads the rows and runs it.

- **Which part was it?** [`EXPLAIN`](../../statements/session-control/explain.md) names it, such as "This part is not sent to
  sales: QUALIFY." The debug log of the run does too.
- **Calculations and the order of `NULL`** follow the script: `7 / 2` is `3`, and `NULL` sorts first in every database.
- **`+` and `-` are sent for numbers, and for a date plus or minus whole days.** ETL-SQL first asks the database for the types
  of the columns. With text, `+` runs in ETL-SQL: it adds texts that look like numbers and joins all others, and no database
  does that. To join texts in the database, use `||` or `CONCAT`, such as `first_name || ' ' || last_name`.
- **Comparing and sorting text** follows the database. ETL-SQL ignores case. SQL Server and MySQL usually do too, and
  PostgreSQL and Oracle do not. Use `UPPER(...)` on both sides if the case must not matter.
- **Text made from a number or a date without a format**, such as `CAST(order_date AS VARCHAR(20))` of a column, and the number
  of digits in a division follow the database too.
- **Functions that ETL-SQL does not know** are sent as they are, because they can only be the database's own. The same goes for a
  known name with a number of arguments that ETL-SQL does not have, such as `ROUND(x)`.
- **Always run by ETL-SQL:** `QUALIFY`, `TRY_CAST`, regular expressions, JSON functions, `HASHBYTES`, `RAND`, `IGNORE NULLS`,
  and `TRUNC(column)` without a format, because the column can be a number or a date.
- To use a feature that only the database has, write the query in an
  [`EXECUTE` block](../../statements/execution-blocks.md). It is sent as written. `EXEC (SELECT ...) AT connection` is
  translated, and stops with an error that names the part if the database does not have it.

The page of each connector lists what is different there.

## Transient Retries

Database connectors use a global Polly retry policy configured in `appsettings.json` under `Connectors:Retry` (not per-connection options). Retries use exponential backoff with jitter on transient driver errors and timeouts.

```json
{
  "Connectors": {
    "Retry": {
      "MaxAttempts": 3,
      "BaseDelaySeconds": 1.0
    }
  }
}
```

- **`MaxAttempts`** — Maximum retry attempts after the initial failure (default: `3`; values `< 1` fall back to `3`).
- **`BaseDelaySeconds`** — Base delay in seconds for exponential backoff with jitter (default: `1.0`; negative values fall back to `1.0`).

**Connector coverage:**
- **Uses `Connectors:Retry`:** `BIGQUERY`, `MSSQL`, `MYSQL`, `ODBC`, `ORACLE`, `POSTGRES`, `SNOWFLAKE`.
- **Does not use `Connectors:Retry`:** `MONGODB` (relies on MongoDB driver server selection / retryable reads), `NEO4J` (relies on Neo4j driver transaction retries), and `SQLITE` (local file database; use `BUSY_TIMEOUT_MS` for lock contention).

## Related References

- [Database Native-to-Engine Type Mapping](../type-mapping.md) — how native types (`NUMBER`, `jsonb`, arrays, `VARIANT`, `datetimeoffset`, `STRUCT`, BSON, Cypher properties) land in the engine.
