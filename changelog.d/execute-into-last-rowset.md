### Fixed

- **`EXECUTE conn INTO #t BEGIN ... END` captures the last result-producing rowset.** SQLite read
  only the first rowset, so `SELECT 11; SELECT 22;` captured 11. Oracle loaded every statement's
  rows under the first statement's columns. SQL Server and ODBC dropped an empty rowset after the
  first, so `INTO` kept an earlier result instead of the empty one. Now the last statement that
  returns columns wins, empty or not; statements without a rowset (`INSERT`, DDL) never replace
  it; and a block whose statements return no rowset at all keeps its row-count result. A failure
  later in the block still leaves `#t` as it was (`SqliteDataSource.cs`, `OracleDataSource.cs`,
  `SqlServerDataSource.cs`, `OdbcDataSource.cs`, `ExecutePushdownStatementHandler.cs`,
  `SqliteExecuteCaptureTests`, and `ExecuteCaptureContractTests` on PostgreSQL, SQL Server,
  Oracle and MySQL).
- **A SQL Server or ODBC rowset of exactly 10,000 rows no longer absorbs the next rowset.** Its
  index advanced only when a final partial batch was sent, so the following rowset joined it.
- **`EXEC (...) AT conn` counts rowsets, not 10,000-row batches.** `@@RESULTSETS` counted each
  batch of a large rowset as a result set, and `LastResult` held only the final batch
  (`ExecStatementHandler.cs`).

### Changed

- **Breaking: `EXEC (...) AT conn INTO #t` loads only the last result-producing rowset**, the
  same rule as an `EXECUTE` block. It used to load every rowset under the first rowset's
  columns. Every form of `INTO` from native SQL now warns when earlier rowsets are left out
  (`ResultCapture.cs`, `ExecuteIntoLastRowsetCompatTests`; see `BREAKING_CHANGES.md`).
