# SET WHAT_IF
Sets the session's operation preview flag. Each statement handler determines what is previewed
and what still runs.

## Syntax
```text
SET WHAT_IF ON|OFF;
```

## Parameters
- **ON** — Suppress guarded side effects and report the proposed actions.
- **OFF** — Disable dry-run mode (default). Operations execute normally.

## Example
```sql
CREATE TABLE #orders (id INT);
INSERT INTO #orders (id) VALUES (1), (2);

SET WHAT_IF ON;
DELETE FROM #orders WHERE id = 1;
SELECT COUNT(*) AS remaining_orders FROM #orders;
SET WHAT_IF OFF;
```

The delete reports the proposed action. The query still runs and returns `2`.

## Notes
- Ordinary reads, `PRINT`, `DECLARE`, and `SET` still run. Reads may contact a source.
- A new direct `CREATE CONNECTION` declaration can supply a destination for a preview of
  `SELECT … INTO`, `GENERATE`, `GENERATE CALENDAR`, `COMPARE DATASETS … INTO`, or `TRANSFORM`.
  `SELECT … INTO` also checks that declared source files are readable. The engine keeps these
  declarations separate from live connections. Ordinary reads cannot use them. `SET WHAT_IF OFF`
  discards them. Declare the connections again before running the script with writes enabled.
  This preview lookup excludes shared catalog and Gateway connections.
- Guarded paths include engine DML and supported file, email, Docker, and explicit native SQL
  operations. Check the reference for the exact statement and use an isolated workspace with
  limited credentials before relying on a preview.
- Statements that replace a destination (`SELECT … INTO`, `GENERATE`, `GENERATE CALENDAR`,
  `COMPARE DATASETS … INTO`, `TRANSFORM`, `EXEC`/`EXECUTE … INTO`) run their checks and report the
  replacement they would make. The destination is left as it was, and a temp table that does not exist
  yet is not created, so a later statement in the same preview that reads it sees no new rows.
- Before a write, the connector is asked about the real table, and its [refusals and notices](../connectors/files/transactional-writes.md#notices-before-a-write)
  are shown. For that, the preview connects to the destination.
- [`ASSERT JOB`](../statements/session-control/assert-job.md) is still evaluated, and
  `ON FAILURE THROW` still fails the run. `ON FAILURE NOTIFY` sends nothing.
- `KILL JOB`, `REPLAY QUARANTINE`, `CREATE`/`ALTER SUBSCRIPTION`, `EXPORT LINEAGE`, and
  `CREATE`/`REFRESH`/`EXPORT`/`PUBLISH DATASET` check permissions and inputs, report the action, and
  change nothing outside the session.
- Report themes and templates still change in the session so later report statements can use them.
  Their files are not written or deleted.
- Statements executed before enabling preview retain their effects. Use a supported transaction
  with rollback when the workflow requires transactional validation.

## References
- [SET Commands](README.md)
