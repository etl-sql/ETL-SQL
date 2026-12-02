### Changed

- **Breaking: native SQL joins an open ETL-SQL transaction.** Inside `BEGIN TRANSACTION`, an
  `EXECUTE conn BEGIN ... END` block and `EXEC (...) AT conn` join the transaction on their
  connection, so `COMMIT` keeps and `ROLLBACK` undoes them, as for an ETL-SQL write. They used to
  join only when an earlier ETL-SQL write had enlisted the connection. A native `COMMIT` or
  `ROLLBACK` in such SQL is now an error while the transaction is open (`ROLLBACK TO` a savepoint
  is allowed). Oracle connections do not take part and the script is warned
  (`NativeTransaction.cs`, `IExecutionContext.EnlistInTransaction`,
  `NativeBlockScanner.FindTransactionControl`, `SqliteExecuteTransactionTests`, and
  `NativeTransactionContractTests` on PostgreSQL, SQL Server, MySQL and Oracle; see
  `BREAKING_CHANGES.md`).
