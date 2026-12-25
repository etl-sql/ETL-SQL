# THROW / RAISEERROR
Raises a runtime error, terminating execution or transferring control to the nearest CATCH block.

## THROW Syntax
```sql
THROW 'Something went wrong.';

THROW 50001, 'Invalid region code: ' + @region, 1;
```

## RAISEERROR Syntax (compatibility alias)
```sql
RAISEERROR('Record not found for ID ' + @id, 16);
```

## Inside a TRY/CATCH block
```sql
BEGIN TRY
  RUN SCRIPT 'load_data.etlsql';
END TRY
BEGIN CATCH
  PRINT 'Load failed: ' + ERROR_MESSAGE();
  THROW;  -- re-raise the original error
END CATCH;
```

## Notes
- `THROW` with no arguments inside a `CATCH` block re-raises the error that block is handling, with its original message, error number and state, however many statements run before it. In a nested `CATCH` it re-raises the inner error; after the inner `CATCH` ends, it re-raises the outer one again. Outside a `CATCH` block it raises a generic error (number 50000).
- `THROW <number>, <message>, <severity>` mirrors T-SQL THROW; the number and severity are recorded in execution logs.
- `RAISEERROR(<message>, <severity>)` raises an error if the severity is 4 or higher. With a lower severity it only prints the message, and the script continues.
- Uncaught errors abort the script and mark the execution session as FAILED in Orchestrator history.
- See: TRY, ASSERT, TRANSACTION

References:
- [Control Flow](README.md)
