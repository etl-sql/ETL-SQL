### Added

- Opt-in `OPTION (RETRY = n)` on `EXECUTE ... BEGIN ... END` and `EXEC (...) AT conn` for
  classified transient errors: SQL Server deadlock (`1205`), PostgreSQL serialization failure
  (`SQLSTATE 40001`), and lost connections before the first row arrives (`NativeBlockOptionResolver.cs`,
  `ConnectorExceptionWrapper.cs`, `SqlServerDataSource.cs`, `PostgresDataSource.cs`,
  `MySqlDataSource.cs`).
- Refuses `OPTION (RETRY > 0)` inside `BEGIN TRANSACTION` before any SQL is sent, refuses retry
  once any row has been received, and enforces `Engine:MaxNativeBlockRetries` (default `3`).
  Documented in `docs/reference/statements/execution-blocks.md`.
