# GOTO

Jump to a named section in the same GO batch. The engine continues from the label and skips any intervening statements.

## Syntax

```sql
GOTO Cleanup;
Cleanup:
    PRINT 'Cleanup reached';
```

- **Labels** — Write an identifier followed by a colon. Names are case-insensitive. The parser rejects duplicate labels and missing targets.
- **Scope** — Keep the jump and label in the same batch. You cannot jump into a nested `IF`, `WHILE`, `FOR`, `FOREACH`, `TRY`, `CATCH` or `PARALLEL` block.
- **Retries** — A backward jump repeats work. Set a limit and repeat only operations that are safe to run again.
- **Checkpoints** — With session persistence enabled, top-level labels can also save checkpoints. A jump alone does not restore a saved session.

## Examples

This example simulates two failed checks before the third attempt succeeds.

```sql
DECLARE @attempt INT = 0;
RetryCheck:
    SET @attempt = @attempt + 1;
    IF @attempt < 3 GOTO RetryCheck;
    GOTO Cleanup;
    PRINT 'Skipped';
Cleanup:
    SELECT @attempt AS attempts;
```

Capture the error inside `CATCH` before jumping to a shared handler. Roll back first because rollback restores variables to their pre-transaction values. The `ERROR_*()` functions lose their error context outside `CATCH`.

```sql
DECLARE @message VARCHAR = '';
BEGIN TRY
    BEGIN TRANSACTION;
    THROW 50001, 'Test failure', 1;
    COMMIT;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK;
    SET @message = ERROR_MESSAGE();
    GOTO ErrorHandler;
END CATCH;
GOTO Cleanup;
ErrorHandler:
    PRINT @message;
Cleanup:
    PRINT 'Cleanup reached';
```

The example handles the error locally. To propagate a failure to the caller, use `THROW;` inside `CATCH`.

## References

- [Control Flow Reference](README.md)
- [TRY...CATCH](try-catch.md)
- [Transactions](../statements/session-control/transaction.md)
- [Script resilience and checkpoints](../../guides/pipelines/script-resilience-and-checkpoints.md)
