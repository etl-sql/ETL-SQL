# ETL-SQL Lineage & Governance Architecture

**Applies to ETL-SQL 0.24.0**

This document covers the lineage and governance subsystem: what is tracked automatically, how to query it during and after a run, how to export it, and how it connects to Orchestrator execution history.

---

## 1. What is tracked

When tracking is enabled, supported statement handlers record lineage in the session's
`LineageTracker`. Coverage depends on the operation and execution context. An explicit native
`EXECUTE … BEGIN … END` can record its captured `INTO` result, with inferred source hints.
It does not observe database-internal transformations, triggers, or other side effects.

### 1.1 Operations that generate lineage entries

| Operation | Operation label recorded |
| :--- | :--- |
| `INSERT INTO` | `INSERT` |
| `SELECT … INTO` | `SELECT` |
| `UPDATE` | `UPDATE` |
| `MERGE` | `MERGE` |
| `CREATE TABLE AS` / `CTAS` | `CTAS` |
| File import / `BULK INSERT` | `FILE_IMPORT` |
| Database catalog discovery | `DB_CATALOG` |
| Column-level tag annotation | `TABLE_TAGS` / `COLUMN_TAGS` |
| Script `/* @d: … */` inline annotations | propagated via metadata inheritance |

### 1.2 Fields captured per entry

| Field | Description |
| :--- | :--- |
| `TargetTable` | Destination table or virtual table name |
| `TargetColumn` | Destination column (column-level lineage only) |
| `SourceTables` | List of source table names |
| `SourceColumns` | List of corresponding source column names |
| `Operation` | Operation label (see table above) |
| `Metadata` | Tag dictionary (`@owner`, `@d`, `@tags`, custom keys) |
| `DerivedFromDescriptions` | Inherited `@d` descriptions from source columns |
| `TransformationKind` | `Unknown`, `PassThrough`, `Cast`, `FunctionCall`, `CaseExpression`, `Arithmetic`, `StringOperation`, `Aggregation`, `WindowFunction`, `Conditional`, `Literal`, or `Subquery` |
| `TransformationExpression` | Raw SQL expression for computed columns |
| `FunctionsApplied` | List of SQL functions used in the expression |
| `SourceFile` | Script file name |
| `Line` / `Column` | Source location of the statement |
| `Timestamp` | UTC timestamp of the record |

### 1.3 Global metadata

The `LineageTracker` automatically populates `GlobalMetadata` from the script's header comment tags (`/* @owner: … */`, `/* @tags: … */`, etc.) and adds it to every entry recorded during that run, together with `engine_version`. Script author metadata is present only when the script declares it with `@author`; it is not filled in from the account the process runs as. Script author, owner, job identity and the account a run executes under are separate: none stands in for another.

---

## 2. Enabling and configuring lineage

Lineage tracking is on by default. The relevant settings in `src/appsettings.json`:

```json
{
  "Engine": {
    "LineageEnabled": true
  },
  "Lineage": {
    "OpenLineageFile": null,
    "OpenLineageEndpoint": null
  }
}
```

`SET LINEAGE = OFF;` disables tracking for the current script execution without touching `appsettings.json`.

Auto-export to an OpenLineage endpoint (e.g., Marquez) can be configured by setting `Lineage:OpenLineageEndpoint` — the evaluator POSTs the catalog after each script completes.

---

## 3. Querying lineage in a script

### 3.1 Current-run lineage (in-session)

```sql
-- Lineage recorded in this run
SELECT * FROM eng.lineage;

-- Recorded operations that produced #CustomerSummary
SELECT * FROM eng.lineage WHERE target_table = '#CustomerSummary';

-- Column-level trace: how was the Revenue column derived?
SELECT * FROM eng.lineage
WHERE target_table = '#CustomerSummary' AND target_column = 'Revenue';

-- Report and dataset targets
SELECT * FROM eng.lineage WHERE target_table = 'report:SalesDashboard';
SELECT * FROM eng.lineage WHERE target_table = 'dataset:&CustomerDS';
```

`eng.lineage` is a normal virtual table, so it supports filtering, joins, ordering, and `INTO`:

```sql
-- Capture lineage into a temp table for further analysis
SELECT * INTO #LineageResult
FROM eng.lineage
WHERE target_table = '#CustomerSummary';
SELECT * FROM #LineageResult WHERE operation = 'SELECT';
```

See [`eng.lineage`](../reference/statements/session-control/lineage.md#columns) for its columns.

### 3.2 Exporting from a script

```sql
-- Export in OpenLineage JSON format
EXPORT LINEAGE FOR #Orders AS OPENLINEAGE TO 'exports/orders.openlineage.jsonl';
```

---

## 4. Cross-run history (lineage catalog)

In-session lineage covers the current run. For cross-run history, Orchestrator and Portal can
persist entries in a configured catalog. Orchestrator uses SQLite by default for a single node
and supports the PostgreSQL-backed `RelationalJobHistoryStore` in HA deployments. A standalone
CLI run can be recorded via `Engine:AuditAdHocRuns` or the CLI recording option, subject to its
configuration. An explicit lineage export is another way to retain evidence.

Use [stewardship queries](../guides/data-quality/data-stewardship-and-impact.md) to inspect
recorded metadata. Enforcement occurs at specific boundaries. Workspace lint checks authoring
requirements. Portal publication can deny missing required report or dataset metadata under an
active signed organization policy, within the policy's configured scope.

### 4.1 Querying the catalog

```sql
-- Catalog entries whose recorded target is FactSales
SELECT * FROM eng.lineage_history WHERE target_table = 'FactSales';

-- Runs tagged @owner = 'finance'
SELECT * FROM eng.lineage_history WHERE JSON_VALUE(tags, '$.owner') = 'finance';

-- All lineage recorded by job DailyLoad
SELECT * FROM eng.lineage_history WHERE job_name = 'DailyLoad';

-- Limit results
SELECT * FROM eng.lineage_history WHERE target_table = 'FactSales' LIMIT 50;

-- Capture into a temp table
SELECT * INTO #OwnerHistory
FROM eng.lineage_history
WHERE JSON_VALUE(tags, '$.owner') IS NOT NULL;
```

Catalog query results return these columns: `id`, `run_at`, `job_name`, `target_table`, `target_column`, `source_tables`, `operation`, `tags`, `source_file`, `line`. The catalog doesn't keep `target_physical` or `source_physical`. It stores a table on a connection with a [`LINEAGE_NAME`](../reference/statements/ddl/lineage-name.md) with that name instead of the alias, so scripts with different aliases share one history. See [Lineage names for connections](decisions/lineage-names.md).

### 4.2 Remote catalog queries

When the Orchestrator is deployed as a service, qualify the `eng` schema with its connection:

```sql
SELECT * FROM OrchestratorConn.eng.lineage_history WHERE target_table = 'FactSales';
```

`OrchestratorConn` must be a registered Orchestrator administration connection.

---

## 5. Metadata inheritance

When the engine records a lineage entry for a derived column, it calls `LineageTracker.InheritMetadata()` to forward tags from the source columns to the destination. The inheritance rules:

1. Table-level metadata (lower priority) is merged first.
2. Column-level metadata (higher priority) overrides table-level keys.
3. When multiple sources contribute a `@d` (description) tag, the last non-null value wins and all individual descriptions are joined into `DerivedFromDescriptions` for audit purposes.
4. Keys from `GlobalMetadata` (script header tags) are added to every new entry but never override per-column values.

This means a column annotated `/* @pii: true */` in a source table will automatically propagate `pii: true` into all downstream derived columns without any explicit script changes.

---

## 6. Integration with Orchestrator execution history

`RelationalJobHistoryStore` implements both `IJobHistoryStore` (job run records) and `ILineageCatalogStore` (lineage catalog). `SQLiteJobHistoryStore` is now a thin SQLite wrapper over that relational store, while HA deployments use the PostgreSQL dialect through `NpgsqlOrchestratorDialect`.

```
Orchestrator state store
├── Jobs              (CREATE JOB schedule definitions)
├── JobHistory        (per-run start/end/status/rows)
└── LineageHistory    (cross-run lineage entries)
```

After each Orchestrator job run, the evaluator's full lineage is flushed via `ILineageCatalogStore.SaveLineageAsync()`. The `JobName` column in `LineageHistory` is populated from the Orchestrator job name, enabling filtered `eng.lineage_history` queries.

---

## 7. OpenLineage export

ETL-SQL supports emitting lineage in the [OpenLineage](https://openlineage.io/) specification for integration with Marquez, DataHub, or any OpenLineage-compatible catalog.

**File export** (one-shot from a script):
```sql
EXPORT LINEAGE AS OPENLINEAGE TO 'lineage/run.json';
```

**HTTP push** (automatic after every run):
```json
{
  "Lineage": {
    "OpenLineageEndpoint": "http://marquez:5000/api/v1/lineage"
  }
}
```

The exporter (`OpenLineageExporter`) builds a `RunEvent` per lineage entry. `job.namespace` is the configured lineage namespace (`SET LINEAGE_NAMESPACE`), or `etl-sql`. `job.name` is the first of:

1. the run's job name (a scheduled or named run);
2. the script's declared `@job`;
3. the script's declared `@name`;
4. the script file's name without its folder or extension;
5. `etl-sql-script`.

`job.name` is never taken from `@author` or from the account the process runs as, and a run event carries no runtime execution identity.

File-name stems and `etl-sql-script` are not unique: scripts with the same file name in different folders, and scripts run without a file, share a job name. Declare `@job` in the script header where downstream lineage tools need a distinct job.

**Changing from earlier versions:** a script without `@author` no longer has an `author` tag, and its OpenLineage `job.name` no longer defaults to the account that ran it. Add `@author` to the header where you relied on the tag, and `@job` where you relied on the job name.

---

## 8. Architecture summary

```
Script execution
      │
      ▼
  Evaluator
      │  calls LineageTracker.Record() for each DML
      ▼
  LineageTracker (in-memory, per-run)
      │
      ├─► eng.lineage ───────────────► SELECT / INTO #table
      │
      ├─► EXPORT LINEAGE ────────────► OpenLineage .json/.jsonl file
      │
      └─► ILineageCatalogStore ──────► Orchestrator state store
                                             (SQLite or PostgreSQL LineageHistory)
               │                             │
               └──────────────────────────────►  eng.lineage_history
                                              │  (cross-run, normal filters)
                                              └►  OrchestratorConn.eng.* (remote)
```
