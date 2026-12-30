# ETL-SQL Connector Upgrade Notes

> [!NOTE]
> This is an implemented modernization note for the 0.7.0 connector work. Current connector syntax belongs in `docs/administration/platform/README.md`; current implementation contracts belong in `Docs/Architecture/Connectors.md` and `docs/architecture/standards/Connectors_Standards.md`.

**Status:** Implemented for ETL-SQL 0.7.0

This document records the connector modernization standards used for ETL-SQL 0.7.0. The connector library is treated as production-grade, pattern-centric, and secure.

---

## 1. Technical Standards Reference

To maintain absolute technical consistency, all implementation work MUST adhere to the permanent architectural and engineering standards:

- **[Connectors Architecture](../connectors.md)**: Details on the `IConnector`/`IDataSource` interfaces, operational **Archetypes** (Expansion vs. Creation), and the **IDatabaseSource** pushdown bridge.
- **[Connectors Engineering Standards](../standards/connectors-standards.md)**: Mandatory rules for **Credential Masking**, **`ENC:` Support**, and **Pushdown Compliance**.

---

### 2.1 Implemented Connectors (Cloud & Modern)
- **Snowflake Connector** [v0.7.0]
    - **Patterns**: Standard (`ACCOUNT`, `WAREHOUSE`, `DATABASE`, `SCHEMA`, `USER`, `PASS`) vs. OAuth.
    - **Syntax**: `SELECT * FROM snowflake_conn.FactSales;`
- **BigQuery Connector** [v0.7.0]
    - **Patterns**: `PROJECT_ID`, `DATASET_ID`, `KEY_FILE`.
    - **Syntax**: `SELECT * FROM bq_conn.Events;`

## 6. Pushdown Optimization Contract

To ensure high-performance execution, SQL-like connectors SHOULD NOT rely solely on row-by-row iteration. They must enable the engine to "Push Down" logic to the target.

### 6.1 The `IDatabaseSource` Interface
Every relational or query-capable connector (Snowflake, Databricks, BigQuery, SQL Server) MUST implement the `IDatabaseSource` interface in its Data Source class.
- **Flag**: Set `SupportsSqlPushdown = true`.
- **Primary Goal**: This informs the engine's optimizer that it can generate a native SQL block and send it to the source instead of extracting raw rows.

### 6.2 Dialect-Aware Translation (The Optimizer Hint)
The engine translates standard ETL-SQL statements (e.g., `INSERT`, `MERGE`, `SELECT`) into native dialects.
- **Contract**: The connector has a class derived from `SqlDialect`, next to its data source, and returns it from `IDatabaseSource.SqlDialect`. Without one, only SQL that every database reads in the same way is sent.
- **Effect**: If a user writes `SELECT TOP 10 * FROM x` on a Postgres connection, the engine's pushdown logic will automatically translate it to `SELECT * FROM x LIMIT 10` before sending it to the provider.

### 6.3 Explicit "Pass-Through" Execution
Connectors must handle the `EXECUTE PUSHDOWN` statement.
- **Command**: `ExecuteRawSql(string sql)`.
- **Requirement**: The connector must execute the provided string exactly as received (the "Execute-as-is" pattern). This allows users to utilize target-specific features (e.g., Snowflake's `QUALIFY` or Oracle's `PARTITION` hints) that aren't natively in the ETL-SQL grammar.

### 6.4 Batch & Bulk Acceleration
Where a target supports high-speed bulk ingestion (e.g., Snowflake `COPY INTO` or MSSQL `BCP`), the connector SHOULD intercept standard `INSERT` operations.
- **Auto-Upgrade**: If the engine detects a massive multi-row `INSERT`, the connector's `IDataSource` can internally upgrade this to a bulk-load API call rather than executing individual `INSERT` commands.
- **Lineage**: The connector remains responsible for tracking the count of rows successfully committed during these bulk operations.

---

## 5. Security Hardening Guardrails

Every connector implementation MUST adhere to these "Zero-Trust" security standards.

### 5.1 Credential Masking (The diagnostic "Blackbox")
Connectors are responsible for sanitizing their own metadata when queried for status or diagnostics.
- **Rule**: Properties identified as secrets (`PASS`, `KEY`, `TOKEN`, `SECRET`, `PASSWORD`) MUST be masked with `***` in `GetHelp()`, `GetOptionValues()`, and especially when displayed via `SHOW CONNECTION`.
- **Implementation**: Use the `Common.Security.MaskSecret()` utility when returning configuration maps for display.

### 5.2 Encrypted String Handling
To ensure portable security, connectors must support the `ENC:` prefix for all sensitive fields.
- **Logic**: The `CreateDataSource()` factory method MUST check for the `ENC:` prefix.
- **Workflow**: If a prefix is found, the connector must utilize the `SecurityService` (provided via DI) to decrypt the value before instantiating the underlying driver.
- **Safety**: Plain-text passwords should only be used as a fallback for local development environments.

### 5.3 Non-Bypassable Path Resolution
For connectors that interact with the local filesystem (e.g., `FLATFILE`, `PARQUET`, `SQLITE`, `JSON`), the global sandbox must remain airtight.
- **Enforcement**: All file paths provided in `CREATE CONNECTION` options (e.g., `PATH=...`) MUST be passed through the engine's `SecurityService.ResolvePath()` method.
- **Goal**: This prevents "Sandbox Escapes" (e.g., using `../` to access system files) and ensures that script-level operations are confined to the approved workspace.

### 5.4 Secure-by-Default Transport
Connectors must prioritize encrypted transit for all production-grade data sources.
- **SQL Sources**: Default to `ENCRYPT=True` and `TRUST_SERVER_CERTIFICATE=False`.
- **Remote Transfers**: For SFTP/FTP, default to mandatory SSH/TLS.
- **Requirement**: Any "Insecure" override (e.g., forcing no encryption) MUST be explicitly defined by the user and should trigger a `SecurityWarning` in the audit log.

### 5.5 Managed Identity Primacy
Where supported by the target (Azure, AWS, GCP), connectors SHOULD provide a dedicated path for **Passwordless Authentication**.
- **Pattern**: Provide an `AUTHENTICATION` option that accepts `ManagedIdentity` or `ServicePrincipal`, eliminating the need for hardcoded credentials in connection strings.
