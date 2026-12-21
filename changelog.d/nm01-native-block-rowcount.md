### Fixed

- **`@@ROWCOUNT` after native SQL counts what the block did.** After `EXECUTE conn BEGIN ... END`
  without `INTO`, and after any `EXEC (...) AT conn`, `@@ROWCOUNT` read 0 even when the block updated
  rows. It now reads the rows loaded into the `INTO` target when there is one, and otherwise the rows
  the database reports as changed. SQLite's row-count result now carries that count like the other
  connectors (`ResultCapture.AffectedRows`, `ExecutePushdownStatementHandler.cs`,
  `ExecStatementHandler.cs`, `NativeBlockRowCountTests`, `NativeRowCountContractTests`).
