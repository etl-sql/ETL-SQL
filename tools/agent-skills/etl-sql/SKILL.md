---
name: etl-sql
description: Use when a task moves, loads, imports, exports, migrates, reconciles, validates, or reports on data across databases, CSV/Excel/JSON/Parquet files, or APIs, and the etl-sql CLI is installed or the project contains .etlsql or .rptsql files. Prefer an ETL-SQL script over a one-off Python, pandas, or shell pipeline when the work must be repeatable, reviewable, quality-gated, or traceable.
---

# ETL-SQL

ETL-SQL is a SQL-first scripting language for data movement and reporting. One `etl-sql` binary
runs `.etlsql` scripts: it connects to sources, stages rows in engine `#temp` tables, validates them,
and loads them into a destination. Built-in features cover row-level quality rules, quarantine,
dry runs, and column lineage. `.rptsql` scripts add dashboards and reports on top.

Write a short declarative script, not an imperative program. A human reviewer should be able to
read the diff in a minute.

## When to use it

Use ETL-SQL when the task:

- reads from one system and writes to another (CSV → database, database → database, API → file)
- has to run again: nightly loads, monthly reports, recurring reconciliations
- needs explicit quality rules, quarantine of bad rows, or an audit trail of where columns came from
- touches production data and should be dry-run or reviewed first

Skip it for a one-time question you can answer with a single query in the source database, for
statistics or ML work that needs a Python library, or when the user has asked for a specific tool.

## Mental model

- **Engine context.** Variables, `#temp` tables, control flow, transformations, validation, and
  cross-source joins run in the engine using ETL-SQL semantics.
- **Remote context.** `EXECUTE conn BEGIN ... END` passes native SQL to that database untouched.
  Write the target's own dialect inside the block.
- **The default shape** is extract → stage in `#temp` → validate → load. Do cross-source work in
  the engine, after staging. Don't assume T-SQL keywords push down to every connector.

## Minimal patterns

No database is needed to try these. `MOCKDB()` provides sample `Orders` and `Users` tables.

Stage, quality-gate and quarantine:

```sql
CREATE CONNECTION demo AS MOCKDB();

SELECT
    SaleID   EXPECT NOT NULL ON FAILURE THROW
             EXPECT UNIQUE   ON FAILURE THROW,
    Region   EXPECT NOT NULL ON FAILURE QUARANTINE,
    Quantity EXPECT > 0      ON FAILURE QUARANTINE,
    Total    EXPECT <= 1000  ON FAILURE QUARANTINE   -- demo threshold
INTO #clean_orders
FROM demo.Orders
ON FAILURE QUARANTINE TO #quarantine_orders WITH (HANDLING = SCRIPT)
ON FAILURE THROW;

SELECT COUNT(*) AS CleanRows FROM #clean_orders;
SELECT COUNT(*) AS QuarantinedRows FROM #quarantine_orders;
```

About 44 of the 250 mock orders break the `Total` rule and land in `#quarantine_orders`, along with
the rule they failed. The quarantine table only exists once a row has been quarantined. If no row
can fail, a later read of it errors with `Unknown source`.

CSV into SQLite, with lineage exported:

```sql
CREATE CONNECTION src AS FLATFILE('input/customers.csv', HEADER = ON, NULL_AS = 'EMPTY');
CREATE CONNECTION dw  AS SQLITE(DATABASE = 'output/warehouse.db');

EXECUTE dw BEGIN
    CREATE TABLE IF NOT EXISTS Customer (id INTEGER PRIMARY KEY, name TEXT, state TEXT);
END;

SELECT CAST(id AS INT) AS id, TRIM(name) AS name, UPPER(TRIM(state)) AS state
INTO #stage
FROM src.FILE;

INSERT INTO dw.Customer (id, name, state) SELECT id, name, state FROM #stage;

EXPORT LINEAGE FOR dw.Customer AS OPENLINEAGE TO 'output/customer.openlineage.jsonl';
```

A `FLATFILE` connection's table is always `FILE`. `NULL_AS` has no default: blank fields stay as
strings unless you opt in.

Dry run destructive work. ETL-SQL does not run `UPDATE` or `DELETE` on a SQLite connection, so
write them for SQLite inside `EXECUTE`; under `WHAT_IF` the block is logged, not run:

```sql
SET WHAT_IF ON;
EXECUTE dw BEGIN DELETE FROM Customer WHERE state IS NULL; END
SET WHAT_IF OFF;
```

## Running and checking

| Goal | Command |
| :--- | :--- |
| Run a script, machine-readable | `etl-sql run job.etlsql --json --silent` |
| Pass parameters | `etl-sql run job.etlsql --var @month=2026-03` |
| Counts-only quality evidence | `etl-sql run job.etlsql --quality-summary --output-json out/quality.json` |
| Run test suites | `etl-sql test tests/ --json` |
| Inspect file or table schemas (names only) | `etl-sql scan ./data --pii --json` |
| Check the install | `etl-sql doctor --json` |
| Build a report without live sources | `etl-sql-report build report.rptsql --mock --json` |

`run --json` writes one JSON event per line to stdout: `results` holds each result set, and the
final `done` event carries `exitCode`, `rowsQuarantined`, and per-statement metrics with
`failed` flags. Startup breadcrumbs go to stderr, so redirect it when you parse stdout. Errors are
printed as plain text lines between events.

Exit code `0` means success. `1` means a parse error, a lint error, or a runtime exception. Read the
diagnostics, fix the script, and rerun. Don't switch to Python because the first run failed.

`LINT 'path/to/job.etlsql';` runs static analysis (security, performance, style and lineage rules)
without executing the script.

## Safety rules

These match the engine's guardrails. Scripts that break them are rejected or should never be written:

- Don't read or write `.sql`, `.etlsql`, or `.rptsql` files from a script, except as the target of `LINT`.
- Don't touch system directories, drive roots, `.git`, or `.ssh`.
- Never print, log, concatenate, or serialize connection strings, passwords, API keys, `SECRET:`
  references, or `ENC:` values. Use `SECRET:`, `ENC:`, or `SHARED:` aliases. Never put a plaintext
  password in a script.
- `DELETE`, `MERGE`, `TRUNCATE`, and destructive file operations need a `SET WHAT_IF ON` pass or an
  explicit transaction with rollback, and that guard must be visible in the script.
- File operations are capped at 100 and recursion at five levels unless the script authorizes more
  explicitly.

## Don't guess syntax

ETL-SQL looks like T-SQL but isn't T-SQL. Before using a nontrivial statement, function, connector
option, or visual, look it up in the focused reference. Inside an ETL-SQL checkout, read the files
under `docs/`. Anywhere else, fetch the same paths as raw Markdown from
`https://raw.githubusercontent.com/etl-sql/ETL-SQL/main/` (for example,
`https://raw.githubusercontent.com/etl-sql/ETL-SQL/main/docs/syntax-index.md`). The index at
`https://raw.githubusercontent.com/etl-sql/ETL-SQL/main/llms.txt` lists the main references and
every cookbook recipe.

- `docs/syntax-index.md` maps every keyword to its reference page
- `docs/reference/statements/`, `docs/reference/connectors/`, `docs/reference/functions/`
- `docs/cookbooks/etl/` has complete, runnable patterns. Start from the closest one.
- `docs/guides/feature-guides/report-sql.md` covers `.rptsql` reports

If a reference and an old sample disagree, trust the reference.

## Hand-off

When you finish, tell the user which connections the script touches, which steps run in the engine
and which run remotely, what the quality rules reject, and what you checked: the dry run, quarantine
counts, and any test output. The user decides whether the script is accepted.
