# Script Resilience, WHAT_IF Validation, and Checkpoints

Production data pipelines must guard against accidental data loss and recover gracefully from midway failures. ETL-SQL provides built-in mechanisms for **WHAT_IF dry-run validation**, **transaction boundaries**, and **label-based checkpoint resume**.

---

> **Applies to:** every deployment profile (Solo, Team, Enterprise, SaaS).

## 1. Dry-Run Validation (`SET WHAT_IF ON`)

Use [SET WHAT_IF](../../reference/set-commands/set-what-if.md) to preview guarded operations. Output varies by statement. A delete can describe its target, a native SQL block can print its SQL, and a file export can describe the proposed write. Exact row and file counts are not guaranteed.

```sql
CREATE TABLE #visits (wait_minutes INT);
INSERT INTO #visits VALUES (8), (15);
SET WHAT_IF ON;
DELETE FROM #visits WHERE wait_minutes > 10;
SET WHAT_IF OFF;
SELECT COUNT(*) AS remaining FROM #visits;
```

The engine previews the delete. The final query returns `2` because both rows remain.

---

## 2. Transaction Boundaries (`BEGIN TRANSACTION`)

Wrap multi-statement writes in a transaction to guarantee atomicity.

```sql
BEGIN TRY
    BEGIN TRANSACTION;

    INSERT INTO edw.dbo.FactOrders SELECT * FROM #staged_orders;
    UPDATE edw.dbo.DimCustomers SET LastOrderDate = GETDATE() WHERE CustomerId IN (SELECT CustomerId FROM #staged_orders);

    COMMIT;
    PRINT 'Transaction committed successfully.';
END TRY
BEGIN CATCH
    ROLLBACK;
    PRINT 'Transaction rolled back due to error: ' + ERROR_MESSAGE();
    THROW;
END CATCH
```

---

## 3. Long-Running Checkpoints and Resume (`--session` & `--resume`)

For batch jobs that run for hours across multiple stages (e.g., massive extraction followed by transformation and loading), restarting from the beginning after a late-stage failure wastes time and resources.

By placing **top-level section labels** in your script and running with `--session`, the engine checkpoints `#temp` tables and variable state to disk at every label boundary.

```sql
-- etl_pipeline.etlsql

Extract:
    PRINT 'Extracting 50 million rows from source...';
    SELECT * INTO #staged_records FROM source_db.Transactions;

Transform:
    PRINT 'Applying transformation rules...';
    UPDATE #staged_records SET NormalizedStatus = UPPER(Status);

Load:
    PRINT 'Loading into data warehouse...';
    INSERT INTO edw.dbo.Transactions SELECT * FROM #staged_records;

Cleanup:
    CLEAR SESSION;
```

### Running with Checkpoint Persistence

1. **Initial Run**:
   ```bash
   etl-sql run etl_pipeline.etlsql --session nightly_etl_session
   ```
   If a network failure occurs during the `Load:` step, state from `Extract:` and `Transform:` remains persisted on disk.

2. **Resuming after Fixing the Failure**:
   ```bash
   etl-sql run etl_pipeline.etlsql --session nightly_etl_session --resume
   ```
   The engine detects the last successful checkpoint (`Transform:`), skips re-extracting 50 million rows, and resumes execution directly at `Load:`.

---

## Common Pitfalls

- **Missing `CLEAR SESSION`**: Always invoke `CLEAR SESSION` in your final cleanup step when using `--session`. This purges temporary checkpoint files from disk once the job completes successfully.
- **What a checkpoint keeps of a `#temp` table**: its rows, column types, keys and other rules, indexes, and the next `IDENTITY` number.
- **Session without `--resume`**: Running `etl-sql run script.etlsql --session my_session` without the `--resume` flag always initializes a fresh session from the beginning.
- **Resuming a different script**: `--resume` skips to the saved checkpoint label, so that label must exist in the script you resume. A session does not carry connections or variables from one script into another.
- **Resuming after an edit**: `--resume` continues only with the scripts the interrupted run started with. If the script, or a child script it names with a literal path, has changed, the run stops with `PREFLIGHT_PIN_MISMATCH` before it produces any output. Start a new run after editing. Resume suits failures outside the script, such as a lost connection. Sessions saved before v0.24.0 can't be resumed.
- **Resuming with protected values**: without a key provider, a checkpoint doesn't hold protected values or undeclared inputs. The run stops with `PROTECTED_VALUE_NOT_SAVED` and names them. Pass them again with `--var`.
- **Resuming with connections that use credentials**: without a key provider, a checkpoint doesn't hold their settings either. A resumed run makes each connection again by running the `CREATE CONNECTION` and `ALTER CONNECTION` statements that built it, so credentials come from `ENV()`, `SECRET:` or `--var` as they did the first time. Put those statements at the top level of the script, not inside `IF`, a loop or a child script. The run stops with `PROTECTED_VALUE_NOT_SAVED` before it uses a connection that it can't make again, or whose other settings came out different because a variable in them changed later. `DOCKER.CONNECTION_STRING` isn't saved: run `USE DOCKER` again after the label.

### Moving from v0.23: failed jobs you used to edit and resume

Before v0.24.0 you could fix a script and resume it from its last label. Now an edit needs a new run, because the saved state was made by the old text and may not match the new one.

1. Finish or restart interrupted sessions before you upgrade. Older sessions can't be resumed.
2. Keep the expensive stages in their own scripts, and write their results to a staging table or file. You can then fix and rerun a later stage alone.
3. Put values you expect to change, such as dates and batch sizes, in `INPUT` variables instead of editing the script.
- **Editor runs**: VS Code keeps one session per file between F5 runs without `--session`. See [editor sessions](../../administration/orchestration/sessions-and-variables.md#editor-sessions-vs-code) for repeat runs with `SET INTERACTIVE_MODE ON;`.

---

## Related Topics

- [Staged vs. Streaming Ingestion](staged-vs-streaming-ingestion.md) — Ingestion mechanics.
- [Error Handling and Retries](error-handling-and-retries.md) — Structured `TRY...CATCH` logic.
- [CLI Reference](../../reference/cli/README.md) — `--session` and `--resume` flag specifications.
