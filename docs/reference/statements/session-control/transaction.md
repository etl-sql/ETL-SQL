# TRANSACTION

Transactions group multiple DML operations into an atomic unit. If any statement fails the entire group can be rolled back.

## Syntax

```sql
BEGIN TRANSACTION;
  ...
COMMIT;     -- or ROLLBACK;
```

## Nesting

Transactions can be nested. Each `BEGIN TRANSACTION` increments `@@TRANCOUNT`; `COMMIT` decrements it. `ROLLBACK` always rolls back the outermost transaction regardless of nesting depth.

```sql
BEGIN TRANSACTION;

  INSERT INTO dbo.Orders (id, amount)
    SELECT id, amount FROM #staged;

  UPDATE dbo.Accounts SET balance = balance - @total WHERE id = @account_id;

  IF @@ERROR <> 0 BEGIN
    ROLLBACK;
    THROW 'Transaction failed; rolled back.';
  END;

COMMIT;
PRINT 'Committed ' + @@ROWCOUNT + ' rows.';
```

A table that is dropped in the transaction does not come back with `ROLLBACK`.

Use TRY/CATCH to handle errors inside transactions:

```sql
BEGIN TRY
  BEGIN TRANSACTION;
    DELETE FROM dbo.Temp WHERE expired = 1;
    INSERT INTO dbo.Archive SELECT * FROM dbo.Temp WHERE exported = 1;
  COMMIT;
END TRY
BEGIN CATCH
  ROLLBACK;
  THROW;
END CATCH;
```

References:
- [Statements](../README.md)


## When a run ends with a transaction open

A run can end with a transaction still open: it was cancelled, it failed outside `TRY`, or it never
reached `COMMIT`. A cancelled run does not run `CATCH` blocks. When the run ends, ETL-SQL rolls back
the open transaction:

- every database connection the transaction used is rolled back, which releases its locks;
- temporary tables and variables return to their values at `BEGIN TRANSACTION`;
- `@@TRANCOUNT` is 0, so the next run starts a new transaction, not one nested inside the old one;
- work committed before `BEGIN TRANSACTION` is kept.

If one connection fails to roll back, the others are still rolled back and the failure is reported
with the connection's name.

A script started with `EXEC` or `RUN SCRIPT` runs inside its caller's transaction. It does not end
that transaction when it returns, and cancelling the caller stops it too.

An application that embeds the engine and turns `AutoRollbackOnFinish` off keeps transactions open
across runs and owns them. A cancelled run then leaves the transaction open for it to commit or roll back.
## References

- [Statements](../README.md)

## Examples

```sql
BEGIN TRANSACTION;
INSERT INTO db.Orders SELECT * FROM #new_orders;
COMMIT TRANSACTION;
```
