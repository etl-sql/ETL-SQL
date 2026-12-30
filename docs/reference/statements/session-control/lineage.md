# LINEAGE

Records provenance for supported operations, including engine-side staging and writes.
Column-level entries can describe the source columns, applied expression, and metadata tags.
Query `eng.lineage` during the same run to inspect the entries that were captured.

## Syntax

```sql
-- Query lineage for all tables in the session
SELECT * FROM eng.lineage;

-- Query lineage for a specific table
SELECT * FROM eng.lineage WHERE target_table = '#target_table';

-- Query lineage for a specific column
SELECT * FROM eng.lineage
WHERE target_table = '#target_table' AND target_column = 'revenue';

-- Store lineage rows in a temp table
SELECT * INTO #lineage FROM eng.lineage;
```

## Semantics

The engine automatically records provenance edges during script evaluation:
- **Engine context** — Supported transformations across `#temp` tables and file sources can capture column lineage and applied expressions.
- **Database context** — Explicit native SQL runs in the connected database. Octocolee can record the
  captured output of supported native execution paths. The database's internal transformations and
  side effects are outside engine lineage coverage.
- **Node prefixes** — Tables appear as `#temp` or `db.table`, datasets as `dataset:&name`, and visuals as `report:Name`.
- **Persistence** — Standalone lineage is available within the run. Use explicit export or a configured
  catalog for cross-run history. See the [lineage architecture](../../../architecture/lineage.md#4-cross-run-history-lineage-catalog).

## Columns

The `eng.lineage` virtual table exposes recorded provenance events:

| Column | Description |
| :--- | :--- |
| `step` | Position in the chain, starting at 1. A step reads from the steps before it. |
| `timestamp` | When the lineage event was recorded |
| `operation` | SELECT, UPDATE COLUMN, MERGE UPDATE, MERGE INSERT, BULK INSERT, etc. |
| `target_table` | Destination table or temp table |
| `target_physical` | Where the destination really is, such as `localhost:EDW.dbo.Patient` (see below) |
| `target_column` | Destination column (null for table-level entries) |
| `source_tables` | Comma-separated list of source tables |
| `source_physical` | Where the sources really are, such as `FLATFILE C:\feeds\patients.csv` (see below) |
| `source_columns` | Comma-separated list of source columns |
| `description` | Value of the `@d` tag if set |
| `metadata` | JSON of all tags on the column |
| `derived_from_descriptions` | `@d` values inherited from source columns |
| `source_file` | Script file name |
| `line` / `column` | Source location |
| `transformation_kind` | Classification of the expression (PassThrough, Cast, Aggregation, etc.) |
| `transformation_expression` | Raw SQL of the expression (omitted for PassThrough) |
| `functions_applied` | Distinct function names in encounter order, including calls inside predicates, filters and window clauses. Nested queries have their own scope. |

`target_physical` and `source_physical` replace a connection's name with a location that still means something outside the
script. They never contain credentials. They are filled in for SQL Server, PostgreSQL, MySQL and file connections, and are
usually null for other connections, such as SQLite. They are always null for `#temp` tables, datasets and visuals.
A connection with a [`LINEAGE_NAME`](../ddl/lineage-name.md) shows that name instead, for every connection type.
`SET NO_SAVE_CONNECTION = ON` shows the alias instead of the server and database.

## Transformation Kinds

| Value | Meaning |
| :--- | :--- |
| `PassThrough` | Direct column reference with no transformation |
| `Literal` | Constant value |
| `Cast` | CAST, CONVERT, TRY_CAST, TO_DATE, etc. |
| `FunctionCall` | Any scalar function |
| `Aggregation` | SUM, COUNT, AVG, MIN, MAX, STRING_AGG, etc. |
| `WindowFunction` | ROW_NUMBER, RANK, LAG, LEAD, etc. (OVER clause) |
| `CaseExpression` | CASE WHEN ... END |
| `Conditional` | COALESCE, ISNULL, IIF, NVL, NULLIF, etc. |
| `Arithmetic` | +, -, *, /, % operators |
| `StringOperation` | String concatenation (+ or \|\|) |
| `Subquery` | Scalar subquery |
| `Unknown` | Expression type not classified |

## Examples

```sql
-- Find all PII-carrying columns across the session
SELECT target_table, target_column, metadata
FROM eng.lineage
WHERE JSON_VALUE(metadata, '$.pii') = 'true';

-- Find all aggregations applied
SELECT target_table, target_column, transformation_kind, functions_applied
FROM eng.lineage
WHERE transformation_kind = 'Aggregation';
```

## References

- [EXPORT LINEAGE](export-lineage.md)
- [IMPORT LINEAGE](import-lineage.md)
- [Governance Tags](governance-tags.md)
- [Configuration Settings](config.md)
- [`eng.lineage` Table](../../eng/lineage.md)
- [Statement Reference](../README.md)
