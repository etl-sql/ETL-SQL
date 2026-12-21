### Fixed

- **`SELECT … INTO` a database table inside `BEGIN TRANSACTION` commits instead of timing out (#234).**
  On PostgreSQL and SQL Server the connector emptied the table on the transaction's connection, then read
  the table's columns on a second connection. That read waited on the transaction's own lock until the
  command timed out after 30 seconds, so the documented `BEGIN TRY` / `BEGIN TRANSACTION` / `ROLLBACK` in
  `CATCH` pattern never committed, and a failing load reached `CATCH` with the timeout instead of its real
  error. Reads of columns, tables and views now use the transaction's connection on PostgreSQL, SQL Server
  and MySQL. On PostgreSQL a failed read no longer aborts the transaction.
- **A PostgreSQL load that fails part way reports its own error (#234).** When the source failed during a
  `COPY`, cleaning up the `COPY` raised "The COPY operation has already ended", and that replaced the
  original error in `ERROR_MESSAGE()` and in the run's output.
