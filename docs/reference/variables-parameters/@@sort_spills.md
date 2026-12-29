# @@SORT_SPILLS
Count of external sort runs that have spilled to disk in the current session. Spills occur when an ORDER BY or window function sort fills a sort chunk (`EXTERNAL_SORT_CHUNK_SIZE` rows) or the memory budget.

```sql
SELECT * INTO #sorted FROM dbo.BigTable ORDER BY created_at DESC;

IF @@SORT_SPILLS > 0 BEGIN
  PRINT 'Sort spilled ' + @@SORT_SPILLS + ' time(s) — consider raising EXTERNAL_SORT_CHUNK_SIZE.';
END;
```

Spills increase latency significantly. To reduce them:
- Pre-filter the result set before sorting.
- Raise the chunk size via SET EXTERNAL_SORT_CHUNK_SIZE = n or in appsettings.json (Engine:ExternalSortChunkSize); the memory budget still applies.
- Add an INTO #temp before a large ORDER BY to reduce the sort input size.

References:
- [Standard Library](../../guides/onboarding/getting-started.md)
