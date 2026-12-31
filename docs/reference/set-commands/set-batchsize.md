# SET BATCH_SIZE
Sets the number of rows per remote fetch batch for `SELECT ... FROM connection`.

## Syntax
```sql
SET BATCH_SIZE = <n>;
```

## Parameters
- **n** — Number of rows per batch. Default: 10,000.

## Example
```sql
-- Increase batch size for a large remote fetch
SET BATCH_SIZE = 50000;
SELECT * INTO #orders FROM SalesDB.dbo.Orders;

-- Reset to default
SET BATCH_SIZE = 10000;
```

## Notes
- `SET BATCHSIZE` remains accepted. Both HELP spellings open this page.
- The [API connector](../connectors/services/api.md) uses its own `BATCH_SIZE` for array writes (default 500).
- Larger batch sizes can improve throughput for large result sets but increase memory pressure.
- Smaller batch sizes reduce memory usage but increase round-trip overhead.
- Default: 10,000.

## References
- [SET Commands](README.md)
