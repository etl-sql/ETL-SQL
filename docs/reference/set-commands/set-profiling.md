# SET PROFILING
Enables or disables per-statement timing collection. View results through `eng.profile`.

## Syntax
```text
SET PROFILING ON|OFF;
```

## Parameters
- **ON** — Collect statement-level timings (default).
- **OFF** — Stop collecting. Metrics already collected stay in `eng.profile`.

## Example
```sql
-- Profile a slow query sequence
SET PROFILING ON;
SELECT region, SUM(amount) AS amount INTO #summary FROM prod.Sales GROUP BY region;
SELECT * FROM #summary WHERE amount > 100000;
SELECT * INTO #timing FROM eng.profile;
SET PROFILING OFF;

SELECT statement, duration_ms, rows_processed FROM #timing ORDER BY duration_ms DESC;
```

## Notes
- Only statements executed while profiling is ON are included in the profile.
- Each row shows the statement text, duration in milliseconds, and rows processed.
- Results are queried from `eng.profile` with ordinary `SELECT` and optional `INTO`.
- Default: ON.
- `SET PROFILE` is an accepted alias.

## References
- [SET Commands](README.md)
