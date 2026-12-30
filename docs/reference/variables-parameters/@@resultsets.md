# @@RESULTSETS
Returns the number of rowsets from the latest result-producing statement or native call. An empty `SELECT` with columns counts once. Update counts, including the `rows_affected` table SQLite supplies for a write-only block, count as zero. Use `FOREACH @rs IN @@RESULTSETS` to iterate over the same rowsets in order.

Read `@@RESULTSETS` immediately after `SELECT`, `EXECUTE`, or `EXEC ... AT`. A rowset delivered in several batches still counts once.

```sql
-- Check how many result sets a procedure returned
EXECUTE src BEGIN
  EXEC dbo.usp_GetReports;
END;
PRINT 'Result sets returned: ' + @@RESULTSETS;

-- Branch on multi-result-set output
IF @@RESULTSETS > 1
BEGIN
  PRINT 'Warning: unexpected multiple result sets — EXECUTE ... INTO keeps only the last.';
END;
```

### References
- [Variables and Parameters](README.md)
- [@@ROWCOUNT](@@rowcount.md)
