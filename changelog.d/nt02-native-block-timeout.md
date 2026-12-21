### Added

- Per-block `OPTION (TIMEOUT_SECONDS = n)` syntax on `EXECUTE ... BEGIN ... END` and
  `EXEC (...) AT conn` (placed after `INTO` / `WITH` and before `BEGIN`), with canonical formatter
  round-trip support (`Ast.cs`, `ExtensionParser.cs`, `AstSerializer.cs`).
- Per-call `RawSqlExecutionOptions` default interface overload on `IDatabaseSource.ExecuteRawSql`,
  applied to command timeouts on SQLite, SQL Server, PostgreSQL, MySQL, Oracle, ODBC, and Snowflake
  and job result timeouts on BigQuery.
- Governance ceiling `Engine:MaxNativeBlockTimeoutSeconds` (default `3600`), enforced before any
  SQL is sent (`DefaultThresholds.cs`, `NativeBlockOptionResolver.cs`). Documented in
  `docs/reference/statements/execution-blocks.md` and
  `docs/administration/platform/config/engine-configuration.md`.
