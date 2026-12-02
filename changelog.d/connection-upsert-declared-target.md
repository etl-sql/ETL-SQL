### Fixed

- **Re-running `CREATE CONNECTION db AS SQLITE(DATABASE = ...)` in an interactive session keeps
  its database.** The second run (a second F5 in VS Code or the TUI) and `CREATE OR ALTER
  CONNECTION` rebuilt the connection from its `Path`, which the database connectors fill with a
  label, so SQLite failed with "Format of the initialization string does not conform to
  specification". They now start from the target the connection was declared with, and a
  structured connection is rebuilt from its merged options, so changing `DATABASE` retargets it.
  An option-only `CREATE OR ALTER` (`SQLITE(BUSY_TIMEOUT_MS = 50)`) keeps the existing target.
  Option values in the re-run also expand `${NAME}` like a first run
  (`ConnectionDeclarations.cs`, `CreateConnectionStatementHandler.cs`,
  `ConnectionUpsertTests`, `ConnectionUpsertDatabaseTests`, and Codex's
  `SqliteConnectionDeclarationTests`).
- **`ALTER CONNECTION` keeps the connection string of BIGQUERY, MYSQL, ODBC, ORACLE, POSTGRES,
  SNOWFLAKE and SQLITE connections.** It used the same label as the new connection string
  (`AlterConnectionStatementHandler.cs`).
