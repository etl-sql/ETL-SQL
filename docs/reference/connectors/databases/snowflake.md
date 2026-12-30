# SNOWFLAKE

Native connector for the Snowflake Cloud Data Platform. Supports full SQL pushdown, schema
introspection, batch reads/writes, and transactions. Two authentication modes are supported: username +
password, and private-key JWT (recommended for production).

## Options

| Option | Description | Mandatory |
| :--- | :--- | :---: |
| `HOST` | Account identifier — plain (`myorg-myaccount`) or full FQDN (`myorg-myaccount.snowflakecomputing.com`). The `.snowflakecomputing.com` suffix is stripped automatically. | Yes |
| `ACCOUNT` | Snowflake account name override (useful with local emulators) | No |
| `PORT` | Optional Snowflake service port (useful with local emulators) | No |
| `PROTOCOL` | Optional protocol (`https` or `http`, useful with local emulators) | No |
| `USERNAME` | Snowflake login name | Yes |
| `PASSWORD` | Password (for username/password auth) | Cond. |
| `PRIVATE_KEY_FILE` | Path to RSA private key PEM file (enables JWT auth; takes precedence over `PASSWORD`) | Cond. |
| `PRIVATE_KEY_PASSPHRASE` | Passphrase for an encrypted PKCS#8 `PRIVATE_KEY_FILE` (requires `PRIVATE_KEY_FILE`; supports `'SECRET:...'`, `'ENC:...'`, or `'${ENV}'`) | No |
| `WAREHOUSE` | Virtual warehouse for query execution (e.g. `COMPUTE_WH`) | No |
| `ROLE` | Snowflake role to assume for the session (e.g. `ETL_LOADER_ROLE`); must not contain `;` or `=` | No |
| `DATABASE` | Target database | No |
| `SCHEMA` | Target schema (defaults to `PUBLIC`) | No |
| `TIMEOUT_SECONDS` | Command/query execution timeout in seconds (default: `1800`, or `Connectors:DataWarehouse:DefaultCommandTimeoutSeconds`) | No |

> [!NOTE]
> `PASSWORD` and `PRIVATE_KEY_FILE` are mutually exclusive authentication modes. If both are
> present, `PRIVATE_KEY_FILE` wins and `PASSWORD` is ignored.

> [!TIP]
> For production workloads, use key-pair authentication. Generate an RSA key pair, upload the public
> key to Snowflake (`ALTER USER … SET RSA_PUBLIC_KEY = '…'`), and store the private key path in
> `PRIVATE_KEY_FILE`.

## Authentication

Snowflake supports two mutually exclusive authentication modes:
- **Username / Password**: Supply `USERNAME` and `PASSWORD` (supports `'ENC:...'`, `'SECRET:...'`, or `'${ENV}'` with `Security:AllowedEnvVars`).
- **Key-Pair Authentication**: Supply `USERNAME` and `PRIVATE_KEY_FILE` (PKCS#8 PEM private key path), plus optional `PRIVATE_KEY_PASSPHRASE` for encrypted private keys, for automated non-interactive pipelines.

## Examples

```sql
-- Username + password using a secret reference (or '${SNOWFLAKE_PASSWORD}' / 'ENC:...')
CREATE CONNECTION sf AS SNOWFLAKE(HOST='myorg-myaccount', USERNAME='etl_user', PASSWORD='SECRET:prod/snowflake/password',
         DATABASE='PROD', SCHEMA='STAGING', WAREHOUSE='LOAD_WH', TIMEOUT_SECONDS=1800);

-- Private-key JWT with encrypted key passphrase and explicit role (recommended for production)
CREATE CONNECTION sf_jwt AS SNOWFLAKE(HOST='myorg-myaccount.snowflakecomputing.com',
         USERNAME='etl_user',
         PRIVATE_KEY_FILE='/etc/certs/snowflake_rsa_key.p8',
         PRIVATE_KEY_PASSPHRASE='SECRET:prod/snowflake/key_passphrase',
         ROLE='ETL_LOADER_ROLE',
         DATABASE='ANALYTICS', WAREHOUSE='TRANSFORM_WH');

-- Query with full SQL pushdown
SELECT account_id, SUM(revenue) AS total
FROM   sf.ORDERS
GROUP  BY account_id
HAVING total > 100000
QUALIFY ROW_NUMBER() OVER (PARTITION BY region ORDER BY total DESC) = 1;

-- Stage rows in an engine temp table
SELECT * INTO #top_accounts FROM sf.ORDERS WHERE status = 'CLOSED';
```

## Supported Snowflake-specific SQL

| Feature | Notes |
| :--- | :--- |
| `QUALIFY` | Filter on window functions without a sub-query |
| `ILIKE` / `RLIKE` | Case-insensitive `LIKE`; regex `LIKE` |
| `IFF(cond, t, f)` | Inline conditional (equivalent to `CASE WHEN`) |
| `NVL` / `NVL2` / `ZEROIFNULL` / `NULLIFZERO` | Null-substitution functions |
| `TRY_CAST` / `TRY_TO_DATE` / `TRY_TO_NUMBER` | Safe type casts that return `NULL` on failure |
| `ARRAY_AGG` / `OBJECT_CONSTRUCT` | Semi-structured aggregation |
| `FLATTEN` / `LATERAL` | Lateral flattening of arrays/variants |
| `PARSE_JSON` / `GET_PATH` | JSON access |
| `SAMPLE` / `TABLESAMPLE` | Statistical sampling |
| `APPROX_COUNT_DISTINCT` / `APPROX_PERCENTILE` | Approximate aggregates |

The keywords `TOP` and `NOLOCK` are excluded (T-SQL only). Use `LIMIT` for row capping.

## What the database answers differently

Which queries are sent, and what follows the database, is in [Queries that the database runs](README.md#queries-that-the-database-runs). In addition:

- The functions in the table above are for `EXECUTE` blocks. In a translated query, `QUALIFY` and `TRY_CAST` run in ETL-SQL.
- The translation follows Snowflake's documentation. It has not been compared with a real account.

## Write Path & Transactions

- **Bulk / write path** — Cross-source `INSERT INTO` executes parameterized row-by-row `INSERT INTO ... VALUES (:0, :1, ...)` statements (there is no `PUT`/`COPY INTO` stage bulk loader in the connector). Same-connection `INSERT INTO ... SELECT` pushes down as native Snowflake SQL. Replacing a table, for example with `SELECT … INTO`, is refused with `REPLACE_UNSAFE`, because a failure could lose the old rows. ETL-SQL has no `COPY INTO` statement of its own: to reload a table, run `TRUNCATE TABLE` and then `INSERT INTO`; Snowflake's native `COPY INTO` runs only inside `EXECUTE`.
- **`MERGE` behavior** — Refused with `REPLACE_UNSAFE`: the engine would have to empty the table and write every row back. Load the changes into a Snowflake staging table with `INSERT INTO` and run Snowflake's native `MERGE` inside `EXECUTE sf BEGIN ... END`. For large datasets, stage files to cloud storage and run Snowflake's native `COPY INTO` and `MERGE` inside `EXECUTE sf BEGIN ... END`.
- **Transactions** — Full `ITransactionalDataSource` support. `BEGIN TRANSACTION` enlists `INSERT`, pushed-down DML, `TRUNCATE`, and `EXECUTE ... BEGIN ... END` on the shared Snowflake connection and transaction; `COMMIT` persists and `ROLLBACK` discards.
- **`WHAT_IF` behavior** — Under `SET WHAT_IF ON`, `WriteBatches` and `TruncateAsync` are no-ops. Pushed-down DML and `EXECUTE` blocks log the compiled SQL without executing it.
- **Idempotent-load pattern** — For small deltas, stage into a Snowflake staging table and run native Snowflake `MERGE` inside `EXECUTE sf BEGIN ... END` within `BEGIN TRANSACTION ... COMMIT`. For high-volume loads, export Parquet/CSV to an external stage and run `COPY INTO` + `MERGE` via `EXECUTE sf BEGIN ... END`.

## Troubleshooting

- **JWT Token Expired / Invalid Key**: Verify private key format (PKCS#8 PEM) and matching public key registered on Snowflake user.
- **Warehouse Not Found**: Confirm `WAREHOUSE` exists and user has usage permissions.
- **Case Sensitivity**: Object identifiers in Snowflake default to uppercase unless quoted.

## References

- [Database Connectors](README.md)
- [Connectors](../README.md)
- [BigQuery](bigquery.md) · [ODBC](odbc.md)
