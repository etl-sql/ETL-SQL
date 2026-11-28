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
- Guarded paths include engine DML and supported file, email, Docker, and explicit native SQL
  operations. Check the reference for the exact statement and use an isolated workspace with
  limited credentials before relying on a preview.
- Statements executed before enabling preview retain their effects. Use a supported transaction
  with rollback when the workflow requires transactional validation.

## References
- [SET Commands](README.md)
