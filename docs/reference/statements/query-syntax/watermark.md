# WATERMARK

Declarative incremental change tracking attached directly to table references in `SELECT` queries via `WITH (WATERMARK = ...)`. The engine automatically retrieves the previous high-water mark from persistent state, injects a filtering predicate, and commits the new maximum boundary upon successful script completion.

---

## Syntax

```sql
SELECT <columns...>
[ INTO #stage_table ]
FROM <table_reference> WITH (
    WATERMARK = 'column_name'
    [, INITIAL = 'initial_value' | number ]
    [, KEY = 'custom_state_key' ]
    [, INCLUSIVE = TRUE | FALSE ]
    [, STRICT = TRUE | FALSE ]
)
[ WHERE <additional_conditions...> ];
```

---

## Options & Watermark Semantics

- **WATERMARK = 'column_name'** — Column name (timestamp, datetime, integer sequence, or monotonic ID) used to track deltas. Write the name in the script. A variable or an expression is an error.
- **INITIAL = value** — Initial boundary, as a literal, a variable or an expression, applied on the first run when no prior state exists (e.g., `'2025-01-01'` or `0`). If omitted, all existing rows are ingested on the first run.
- **KEY = 'state_key'** — Unique identifier key for storing state in the local `.etlstate` file or the Orchestrator database. Omit it for the default `"{TableName}:{ColumnName}"`. Empty keys are invalid. Use a separate key for each source table and column in a run.
- **Key casing** — Local keys ignore case by default. Conflicting saved values for the same key stop the run. To distinguish `K` from `k`, put `SET CASE_SENSITIVE ON;` before the first state update or watermark and keep that setting for the run. This also affects string comparisons.
- **INCLUSIVE = TRUE | FALSE** — When `TRUE`, evaluates `>= [watermark]`. When `FALSE`, evaluates `> [watermark]` (default: `FALSE`).
- **STRICT = TRUE | FALSE** — When `TRUE`, enforces strict `>` comparison (default: `TRUE`).

---

## Examples

### 1. Simple Monotonic Sequence Extraction

Ingest only new events based on an auto-incrementing integer key:

```sql
SELECT event_id, event_type, payload, created_at
INTO #new_events
FROM source_db.events WITH (
    WATERMARK = 'event_id',
    INITIAL = 0,
    KEY = 'events_stream'
);
```

### 2. Production Pattern: End-to-End Incremental ETL with MERGE

Extract updated customer records, validate against business rules, and merge into target data warehouse:

```sql
CREATE CONNECTION src AS POSTGRES(HOST='crm.internal', DATABASE='production');
CREATE CONNECTION dw  AS MSSQL(SERVER='dw.internal', DATABASE='analytics');

BEGIN TRY
    -- 1. Extract only records updated since last run
    SELECT id, email, first_name, last_name, status, updated_at
    INTO #staging_customers
    FROM src.customers WITH (
        WATERMARK = 'updated_at',
        INITIAL = '2026-01-01 00:00:00',
        KEY = 'crm_customers_delta'
    );

    -- 2. Data cleansing and standardization
    UPDATE #staging_customers 
    SET email = LOWER(TRIM(email));

    -- 3. Idempotent Upsert into Data Warehouse
    MERGE INTO dw.dbo.DimCustomer AS T
    USING #staging_customers AS S ON T.CustomerId = S.id
    WHEN MATCHED AND S.updated_at > T.UpdatedAt THEN
        UPDATE SET 
            T.Email = S.email,
            T.FirstName = S.first_name,
            T.LastName = S.last_name,
            T.Status = S.status,
            T.UpdatedAt = S.updated_at
    WHEN NOT MATCHED THEN
        INSERT (CustomerId, Email, FirstName, LastName, Status, UpdatedAt)
        VALUES (S.id, S.email, S.first_name, S.last_name, S.status, S.updated_at);

    PRINT 'Incremental customer synchronization completed successfully.';
END TRY
BEGIN CATCH
    PRINT 'Sync failed: ' + ERROR_MESSAGE();
    THROW;
END CATCH
```

---

## State Persistence & Failure Semantics

- **Atomicity**: The new watermark is saved when the script that was started ends without an error. `RETURN` is such an end. A called script or an exported report saves nothing before that. It goes back to the previous value after a `ROLLBACK`, and after an error in a `TRY` block that did the load. The next run then reads those rows again, so use `MERGE` or a transaction if a row must not be written twice.
- **Precision**: The watermark is saved with every digit of the value, and does not depend on the language of the server.
- **Duplicate options** — Each option in a table's WITH list can appear only once. Names are case-insensitive. Repeating WATERMARK, KEY, INITIAL or another option stops parsing before any rows load.
- **Where it is saved**: A run of an Orchestrator job reads and saves the watermarks of that job in the Orchestrator database. To see them, query `eng.job_state`. Other runs append `.etlstate.json` to the full script filename. A copy in another directory starts fresh unless you also copy its state.
- **Upgrading** — If only the old `job.etlstate` exists, the run stops. Verify the owner and rename it to `job.sql.etlstate.json` for `job.sql` or `job.etlstate.json` for an extensionless `job`. If several scripts shared it, reconcile each mark against the destination first. Archiving the old file without migrating it can replay rows.
- **Pipelines run from the Portal**: The run needs `MANAGE` on the pipeline's Orchestrator job, or the script must be the version that the job stores, such as the scheduled version. Otherwise the run fails and the saved watermarks stay as they are.
- **Called scripts**: A script that `RUN SCRIPT` or `EXECUTE` starts uses the watermarks of its caller. If the caller's file doesn't have the key yet, the `.etlstate.json` file of the called script is read. If the file access rules refuse the file, the run fails, because it would load all rows again without its mark.
- **Invalid values** — For a typed in-memory table, the engine checks the saved value or, when absent, `INITIAL` against the watermark column type. Conversion failure stops the query and leaves the saved value intact.
- **State file errors**: Only a missing file starts a fresh load. The engine writes the new state to a temporary file in the same folder and replaces the previous file after the write completes. The run also fails if its `.etlstate.json` file is damaged, or if the new watermark can't be saved, for example in a read-only folder. Rows that the run has already written stay there. Correct the file or the permission before the next run. To start from the beginning, delete the file.
- **Parallel branches**: Give each branch its own `KEY`. If two branches move the same watermark, the lower value is saved and the log shows a message. The next run can then read some rows again.

With `--resume`, a successful run saves watermarks pending at the checkpoint. Resume from the original script path. Starting fresh discards pending updates.

In v0.25.0 a scheduled inline job in the Docker sandbox reads the saved watermark at the start of its run. The Orchestrator saves the new mark only after a successful run and only if the saved state has not changed meanwhile. See [Sandbox job state](../../../administration/platform/config/orchestrator-configuration.md#sandbox-job-state).

Use `MERGE` to handle repeated rows in these cases where the watermark is missing.

- The checkpoint was written before v0.25.0.
- The job last ran in a Docker sandbox before v0.25.0. Check the destination before its first run with a state-capable worker.

---

## Rules

A query that could skip rows, or that could load the same rows in each run, is an error:

- The watermark column must be in the select list. It can have an alias. `*` and `MAX(column)` are allowed too.
- `TOP` or `LIMIT` needs `ORDER BY` with the watermark column first, ascending. `OFFSET` and samples are not allowed. Rows with the same value as the last row are not read by the next run, so use a unique column or `WITH TIES`.
- `WATERMARK` works on the first table of the `FROM` clause, not on a joined table.
- `MERGE`, `UPDATE` and `DELETE` can't use it on a table. Use a query: `MERGE INTO t USING (SELECT ... FROM source WITH (WATERMARK = 'id')) AS s ...`.
- The column can't be binary.

---

## References & Related Recipes

- [Query Syntax Reference](README.md)
- [MERGE Statement](../dml/merge.md)
- [ETL Cookbook: Incremental Load With High-Water Mark](../../../cookbooks/etl/incremental-load-with-high-water-mark.md)
- [ETL Cookbook: SCD Type 2](../../../cookbooks/etl/scd-type-2.md)
- [Job Orchestration](../../../administration/orchestration/README.md)
