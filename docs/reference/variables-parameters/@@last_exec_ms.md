# @@LAST_EXEC_MS
Elapsed time in milliseconds for the most recently completed statement.

Set by: every statement execution.
Scope:  updated after each statement — read it immediately after the statement you want to time.

```sql
CREATE TABLE #slow_log (stmt VARCHAR(100), duration_ms INT);

SELECT * INTO #data FROM dbo.LargeTable;
PRINT 'Load time: ' + @@LAST_EXEC_MS + ' ms';

-- Log slow queries
IF @@LAST_EXEC_MS > 5000 BEGIN
  INSERT INTO #slow_log (stmt, duration_ms) VALUES ('LargeTable load', @@LAST_EXEC_MS);
END;
```

For aggregate timing across multiple statements, query `eng.profile` (collected unless you run `SET PROFILING OFF`).

References:
- [Standard Library](../../guides/onboarding/getting-started.md)
