# ETL-SQL User Manual: Thinking in Pipelines

ETL-SQL is a script-first, SQL-first language for data workflows and reports. Use familiar SQL
to work with data across sources and keep that work in a readable script you can review, test,
and version. If you want to run something first, start with the [5-Minute Quickstart](QUICKSTART.md).

> [!TIP]
> **Looking for exact syntax?** Use the [Syntax Index](../../syntax-index.md) (keyword map) or the [Task Index](../../task-index.md) ("how do I…" locator). For connector options and auth, see [Data Connectors](../../reference/connectors/README.md). For errors and gotchas, see the [FAQ](../patterns/faq.md).

> **Applies to:** the CLI and editor examples below. In managed deployments, configured
> connectors, permissions, and policies determine which operations are available.

## What Makes ETL-SQL Different

The Octocolee orchestration engine coordinates reads and writes across named connections. Query
supported sources directly when the query expresses the whole task. Use engine-managed
`#temp` tables when you need an intermediate result to inspect, validate, transform, or reuse.
A report and a pipeline can both use SQL for preparation, then deliver the result in different ways.

Keep quality rules and metadata beside the query where you know what the data means. Use
[`eng.lineage`](../../reference/statements/session-control/lineage.md) to inspect source columns
and transformations for supported operations. Plain-text scripts and structured diagnostics also
give developers and optional AI assistants the same material to work from. Developers review
requirements and verify the result.

## First Hour Walkthrough

Run the [5-Minute Quickstart](QUICKSTART.md) for your first result. This follow-on adds
statement profiling to a small in-memory pipeline. `MOCKDB()` needs no database server,
credentials, or network access.

Save this as `first_hour.etlsql`:

```sql
SET INTERACTIVE_MODE ON;
SET PROFILING ON;

CREATE CONNECTION demo AS MOCKDB();

-- Extract: copy mock rows into the engine workspace.
SELECT
    Region,
    Total
INTO #orders
FROM demo.Orders;

-- Validate: fail early if the source contract is not what this pipeline expects.
ASSERT (SELECT COUNT(*) FROM #orders) > 0,
    'MOCKDB Orders should contain rows';

-- Transform: create a reusable engine-side summary.
SELECT
    Region,
    COUNT(*) AS OrderCount,
    SUM(Total) AS Revenue,
    AVG(Total) AS AverageOrder
INTO #regional_summary
FROM #orders
GROUP BY Region;

-- Deliver: return the final result to the caller.
SELECT
    Region,
    OrderCount,
    Revenue,
    AverageOrder
FROM #regional_summary
ORDER BY Revenue DESC;

SELECT * FROM eng.profile;
SET PROFILING OFF;
```

With the editor focused and no text selected, press **F5** in VS Code. Interactive mode
lets `CREATE CONNECTION` update `demo` on a full rerun of this file in its editor session.
A normal CLI run starts fresh. See [editor sessions](../../administration/orchestration/sessions-and-variables.md#editor-sessions-vs-code)
for partial execution and reset.

To run it from a terminal:

```powershell
ETL-SQL run first_hour.etlsql
```

This one script shows the core workflow used throughout the rest of the manual:

| Step | What happened | Why it matters |
| :--- | :--- | :--- |
| Connect | `CREATE CONNECTION demo AS MOCKDB()` | Every source gets a named connection. |
| Stage | `SELECT ... INTO #orders` | Data enters the engine workspace before transformation. |
| Validate | `ASSERT ...` | Bad input stops the pipeline before load or delivery. |
| Transform | `GROUP BY Region` against `#orders` | Engine-side tables let ETL-SQL apply its own functions and rules. |
| Deliver | Summary `SELECT` | The regional totals are a separate result set from the profiling query. |
| Diagnose | `eng.profile` | Profiling exposes statement timing while you develop. |

Compare the regional totals with the profiling result. Then try a smaller change such as a
`WHERE` filter. When you move to a real source, configure its connection and adapt the source
columns and types as needed.

---

## The Pipeline Mental Model

Identify which engine runs each expression. Octocolee manages the workflow, and each connected
database has its own SQL execution context.

```
┌──────────────────────────────────────────────────────┐
│              Octocolee orchestration engine          │
│  - Manages session @variables and #temp tables       │
│  - Evaluates ETL-SQL syntax and functions            │
│  - Coordinates reads/writes across connections       │
└────────────┬──────────────┬──────────────┬───────────┘
             │              │              │
       MSSQL conn     FLATFILE conn   SFTP conn
       (remote SQL)   (local file)  (remote files)
```

| Context | What runs here | Key examples |
| :--- | :--- | :--- |
| **Engine** | ETL-SQL syntax, `@variables`, `#temp` tables, functions, `FOREACH`, `IF`, `MERGE` | `SELECT ... INTO #stage FROM conn.Table` |
| **Remote** | Native SQL in the target database's dialect | `EXECUTE mssql_conn BEGIN ... END` |

> [!IMPORTANT]
> Use an engine `#temp` table when the workflow needs a named boundary for engine-side
> validation, masking, or transformations before delivery. An explicit native `EXECUTE`
> block runs in its target database. The optimizer can also push eligible work from an
> ETL-SQL query to a compatible connector.

Two consequences worth internalizing early:

- Engine-only functions (`REGEXP_LIKE`, `HASHBYTES`, `FORMAT()`) work in **engine context** — on `#temp` tables and engine-side `SELECT`, not inside a remote `EXECUTE` block.
- Dialect keywords are validated against the target connection: `SELECT TOP 10` against a Postgres connection is a lint error (use `LIMIT 10`). See [Dialect awareness](#dialect-awareness) below.

---

## Your First Connection

Every data source is a named **connection**. Create one before querying it.

```sql
-- Create a connection to SQL Server using Windows auth
CREATE CONNECTION prod AS MSSQL(SERVER='sql01', DATABASE='SalesDB', TRUSTED_CONNECTION=TRUE);

-- Query it like any table
SELECT TOP 100 * FROM prod.dbo.Customers WHERE Status = 'Active';
```

Connections accept either a **structured** option list (recommended — readable and diffable) or a **traditional connection string**. Choose the connector by the *system* you are talking to — SQL databases use SQL connectors (`MSSQL`, `POSTGRES`, `ORACLE`, `ODBC`, `SNOWFLAKE`, `BIGQUERY`), local files use file connectors (`FLATFILE`, `CSV`, `EXCEL`, `JSON`, `XML`, `PARQUET`, `AVRO`), HTTP services use `API`/`REST`, and transfer endpoints use `SFTP`/`FTP`/`AZURE_BLOB`/`SMTP`.

> [!TIP]
> Use `HELP CONNECTION <type>` in the TUI (e.g. `HELP CONNECTION MSSQL`) to see every option and default for a connector.

- **All connector options, auth patterns, and mutually exclusive settings** → [Data Connectors](../../reference/connectors/README.md).
- **Encrypting credentials** — never commit plaintext passwords or keep literal `USE PASSWORD = '...'` in source control. Literal `USE PASSWORD` is for initial authoring convenience only: when `ALLOW_PLAINTEXT_SECRETS` is `OFF` (default), saving in VS Code, the TUI Editor, or Studio — or running the script from CLI/engine — automatically encrypts secrets to `ENC:...` and rewrites `USE PASSWORD` to `USE PASSWORD PROMPT;`. For headless production jobs, pass `--pass`, set `ETL_SQL_MASTER_PASSWORD`, or use `SECRET:` references. → [Secrets and Keys](../../administration/platform/secrets.md).
- **Mounting a directory as a connection** (`CREATE CONNECTION raw AS DIRECTORY('C:\Incoming\')`) so file metadata joins against other sources → [Data Connectors](../../reference/connectors/README.md).

### Running a script

Start with a local run while developing. Before moving a script to a different host, check connector
availability, credentials, file paths, and deployment policy.

```powershell
# Run once
ETL-SQL run nightly_load.etlsql

# Pass INPUT variables
ETL-SQL run monthly_report.etlsql --var @env=PROD --var @month=2026-03

# Interactive editor with result panes
ETL-SQL ui edit MyScript.etlsql
```

Use VS Code for inline diagnostics, quick fixes, and report preview; use the CLI or scheduler for repeatable automation. Every flag (`--perf`, `--log`, `--session`, …) is in the [CLI Reference](../../reference/cli/README.md).

---

## Variables & State Management

Variables are the engine's memory. Prefix all variable names with `@`.

```sql
-- Declare with an explicit type (or omit for inferred ANY type)
DECLARE @BatchDate  DATE    = '2026-04-01';
DECLARE @Threshold  DECIMAL = 5000.00;
DECLARE @ids        LIST    = (1, 2, 3, 4);

-- Set a new value, then use it in a query
SET @Threshold = @Threshold * 1.1;
SELECT * FROM prod.Sales WHERE SaleDate >= @BatchDate AND Amount > @Threshold;
```

A few concepts you will reach for quickly — each has a focused reference page:

- **`INPUT` / `OUTPUT` parameters.** `INPUT` variables are overridable from the CLI (`--var @Env=PROD`) or a parent script; `OUTPUT` variables return a value to the caller via `RUN SCRIPT ... WITH (...)`. → [DECLARE](../../reference/variables-parameters/declare.md).
- **`RELDATE` variables.** A date type expressed *relative to run time* (`'M-1'` = first day of last month, `'D-7'` = seven days ago, `'ME-1'` = last day of last month). Combine with `INPUT` so callers override at run time without editing the script; `SET WEEK_START_DAY` controls week boundaries. → [RELDATE](../../reference/functions/datetime/reldate.md).
- **Environment sets.** Define named variable groups once (`CREATE SETS !DEV BEGIN @server = '…' END`) and activate with `USE SETS !DEV` to switch DEV/QA/PROD without editing connection strings. Typically kept in a shared `_environments.etlsql` and loaded via `RUN SCRIPT`. → [CREATE](../../reference/statements/ddl/create.md) · [USE](../../reference/variables-parameters/use.md).
- **Persistent sessions & checkpoint resume.** Running with `--session` spills `#temp` tables and variables at each top-level label; `--resume` reloads the last checkpoint and skips ahead, so a late-stage failure need not restart the whole extract. (`--session` alone always starts fresh — it does not restore.) → [Sessions and variables](../../administration/orchestration/sessions-and-variables.md) · [`session` CLI](../../reference/cli/session.md).

---

## The #Temp Table Workspace

Temporary tables (prefixed with `#`) are **in-memory engine-side staging areas** — the core of every multi-step pipeline.

```sql
-- Stage data from a remote source
SELECT id, UPPER(name) AS name, email
INTO #stage
FROM pg_source.customers
WHERE updated_at > DATEADD(DAY, -1, GETDATE());

-- Transform it in engine memory
UPDATE #stage SET email = NULL WHERE email NOT LIKE '%@%';

-- Then write to the target
INSERT INTO dest_db.dbo.Customers SELECT * FROM #stage;
```

Why stage in `#temp` tables?

1. **Decoupling Connection Hold Time** — Close your connection to a busy source database immediately after the quick extraction step, then perform your downstream load/merge logic independently.
2. **Checkpoint & Resume** — Support recovery by staging data at label boundaries, enabling you to resume a failed load without re-extracting from the source.
3. **Multi-Pass Updates** — Perform multiple sequential operations (such as indexing, secondary updates, or complex multi-statement checks) on the local workspace before inserting.

> [!NOTE]
> **Staged vs. Direct Streaming:** You do **not** need a `#temp` table to apply engine-only functions (like `REGEX`, `HASHBYTES`, or date functions) or enforce data-quality rules (`EXPECT`). You can stream data directly from source to target in a single statement (e.g. `INSERT INTO dest SELECT HASHBYTES('SHA2_256', email) FROM src`), which runs in a single high-performance pass without local storage overhead. Choose `#temp` when you need connection isolation, recovery checkpoints, or multi-pass staging.

You can define a `#temp` table explicitly (`CREATE TABLE #Summary (...)`), build it with `SELECT ... INTO`, and reshape it with `ALTER TABLE`; it is auto-dropped at session end. Full DDL is in the [Statement Reference](../../reference/statements/README.md).

---

## Core SELECT Patterns

ETL-SQL's query surface is broad — full clause order, `TOP`/`LIMIT`/pagination, `ROLLUP`, CTEs, `PIVOT`, `QUALIFY`, `ASOF JOIN`, and more. Rather than restate it here, the atomic detail lives in the [Query Syntax reference](../../reference/statements/query-syntax/README.md) (see [select modifiers](../../reference/statements/query-syntax/select-modifiers.md) for row limiting/pagination and [WITH](../../reference/statements/query-syntax/with.md) for CTEs). Two patterns matter most for *pipeline* thinking:

### Cross-source joins

For a supported join with compatible keys, start by naming the sources directly.
[Academy 001](../../../samples/11_Academy/001_Cross_Source_Join/README.md) runs this pattern
with built-in data and a CSV. The [README's SQLite example](../../../README.md#join-a-csv-to-database-rows)
uses a real database and the same direct pattern.

Stage explicitly when you want to inspect or reuse a prepared result, convert keys, or
validate data before delivery. This example filters the active customers and prepares a
revenue summary before the join. Each prepared input can be inspected on its own.

```sql
SELECT CustomerId, Email, Region
INTO #customers
FROM crm_db.Customers
WHERE IsActive = 1;

SELECT CustomerId, SUM(Amount) AS Revenue
INTO #revenue
FROM finance_db.Invoices
WHERE InvoiceDate >= DATEADD(MONTH, -1, GETDATE())
GROUP BY CustomerId;

SELECT c.Region, COUNT(*) AS Customers, SUM(r.Revenue) AS Revenue
FROM #customers AS c
LEFT JOIN #revenue AS r ON c.CustomerId = r.CustomerId
GROUP BY c.Region;
```

For the same SQLite/CSV result with explicit staging, see the
[staged variant](../../cookbooks/etl/sqlite-csv-staging.md). Find incremental loads,
quality gates, and dead-letter queues in the [ETL Cookbook](../../cookbooks/etl/README.md).

### Dialect awareness

Use ETL-SQL expressions in engine context. Use the target database's dialect inside an
explicit `EXECUTE ... BEGIN ... END` block. For example, SQL Server accepts `TOP` and
PostgreSQL accepts `LIMIT`. A named engine `#temp` table is useful when you need to use a
returned result in a later engine query.

| Pattern | SQL Server | Postgres | Engine-safe alternative |
| :--- | :--- | :--- | :--- |
| Limit rows | `TOP 10` | `LIMIT 10` | Stage to `#temp`, then `LIMIT 10` |
| Current timestamp | `GETDATE()` | `NOW()` | Engine-side `GETDATE()` after staging |
| Null fallback | `ISNULL(x, y)` | `COALESCE(x, y)` | `COALESCE(x, y)` |

Use explicit `EXECUTE` when you need to choose the database execution boundary or use
native SQL. A direct query lets Octocolee coordinate the sources and may still push
eligible operations to a connector. See [execution blocks](../../reference/statements/execution-blocks.md)
for supported result capture and variants.

---

## Continue Learning

You now have the fundamentals: the engine mental model, connections, variables, temp-table workspaces, and core `SELECT`. From here, each area has a focused home:

**Language and scripting**
- [Control Flow](../../reference/control-flow/README.md) — `IF`/`WHILE`/`FOR`/`FOREACH`, `TRY...CATCH`, `WAITFOR`.
- [Statements](../../reference/statements/README.md) — error handling, transactions, execution blocks, procedures, expressions.
- [Functions](../../reference/functions/README.md) · [Data Types](../../reference/data-types.md).

**Data movement and pipelines**
- [ETL Recipes](../../cookbooks/etl/README.md) — staging, incremental load, quality gates, dead-letter queues, parallel loads.
- [File Operations](../../reference/file-operations/README.md) — copy, transfer, compress, encrypt, email.
- [Pipelines and DAGs](../feature-guides/pipelines-and-dags.md) · [Sample Guide](../patterns/sample-guide.md) — 270+ sample scripts.

**Operate and schedule**
- [Orchestration](../../administration/orchestration/README.md) — `CREATE JOB`, DAGs, sessions, CI/CD.
- [CLI Reference](../../reference/cli/README.md) — `lint`, `explain`, profiling, `doctor`, and every command.

**Security and testing**
- [Secrets and Keys](../../administration/platform/secrets.md) · [Platform Administration](../../administration/platform/README.md).
- [Testing](../feature-guides/testing.md) — `GENERATE`, `SEED`, and the MOCKDB connector · [test lanes](../../../Testing.md).

**Reports and the portal**
- [Report SQL](../feature-guides/report-sql.md) — author `.rptsql` dashboards · [Report Recipes](../../cookbooks/report/README.md).
- [Portal User Guide](../tooling/portal-user.md) · [Portal Administration](../../administration/portal/README.md).

**Find anything**
- [Task Index](../../task-index.md) — goal-oriented "how do I…" locator · [Syntax Index](../../syntax-index.md) — keyword map · [Docs map](../../../README.md) · [Security policy](../../../SECURITY.md).
