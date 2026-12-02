# EXECUTE
Sends a raw command block to an external connection, or runs administrative/portal operations.

## Syntax
```sql
-- Pass-through SQL block to a connection
EXECUTE MyDB BEGIN
  CREATE INDEX idx_tmp AS staging(id);
  UPDATE staging SET active = 1 WHERE loaded_at >= GETDATE();
END;

-- Single-statement shorthand
EXECUTE MyDB 'TRUNCATE TABLE staging';
```

## Notes
- The body uses the target connection's dialect. ETL-SQL translates the
  [parameter markers](../statements/execution-blocks.md#syntax) bound by `WITH`.
- Use for DDL, admin commands, or vendor-specific SQL that ETL-SQL does not natively support.
- Use `EXECUTE connection INTO #table` to capture the rows from a native query.
- `EXECUTE` does not open a new transaction — it runs inside any active transaction on that connection.
- For running another ETL-SQL script, see: RUN SCRIPT
- See: RUN, TRANSACTION

References:
- [Control Flow](README.md)
