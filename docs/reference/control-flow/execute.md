# EXECUTE
Sends a raw command block to an external connection, or runs administrative/portal operations.

## Syntax
```sql
-- Pass-through SQL block to a connection
EXECUTE MyDB BEGIN
  CREATE INDEX idx_tmp AS staging(id);
  UPDATE staging SET active = 1 WHERE loaded_at >= GETDATE();
END;

-- One statement from a string
EXEC ('TRUNCATE TABLE staging') AT MyDB;

-- A stored procedure on the connection
EXECUTE MyDB.dbo.usp_RefreshStaging @Since = '2025-01-01';
```

## Notes

- **SQLite diagnostics** — When a native SQL failure has no script coordinates, the line and column point to the enclosing `EXECUTE` statement. Use the SQLite message to locate the problem inside the block.
- The body between `BEGIN` and `END` is forwarded as written, comments included. ETL-SQL reads it only to find the closing `END`; it does not validate the native SQL.
- Use for DDL, admin commands, or vendor-specific SQL that ETL-SQL does not natively support.
- `EXECUTE MyDB INTO #t WITH (...) BEGIN ... END` binds parameter markers and captures the last rowset; see [Execution Blocks](../statements/execution-blocks.md#parameters).
- `EXECUTE` does not open a transaction. Inside an ETL-SQL `BEGIN TRANSACTION`, a block joins the transaction on its connection, `ROLLBACK` undoes it, and a native `COMMIT` or `ROLLBACK` in the block is an error; see [Execution Blocks](../statements/execution-blocks.md#security-and-behavior).
- `EXECUTE MyDB.schema.procedure @a = 1, @b = @v OUTPUT INTO #t` calls a stored procedure on the database; see [Stored Procedure Call](../statements/execution-blocks.md#stored-procedure-call).
- For running another ETL-SQL script, see: RUN SCRIPT
- See: RUN, TRANSACTION

References:
- [Control Flow](README.md)
- [Execution Blocks](../statements/execution-blocks.md)
