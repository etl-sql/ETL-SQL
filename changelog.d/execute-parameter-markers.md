### Fixed

- **`EXECUTE ... WITH` binds `?` and `?1`, `?2` on SQLite.** Only the compiler's `@p0` names
  bound: `SELECT ? + ?` failed with "Must add values for the following parameters: , " and
  `?2 - ?1` with "... ?1, ?2". Sequential, indexed, repeated, out-of-order and multi-digit
  markers now bind natively (`SqliteDataSource.cs` and `SqliteExecuteParameterTests`).
- **Parameter markers are no longer replaced inside native text.** With `WITH` values supplied,
  PostgreSQL returned `SELECT '?'` as `'@p0'`, and every connector rewrote `?` inside string
  literals, quoted identifiers, comments and PostgreSQL dollar-quoted bodies. The translator now
  reads the SQL lexically per dialect and leaves PostgreSQL's `?|`, `?&`, `@?`, `?-` and `?#`
  operators alone. `?0` and a marker past the last `WITH` value fail with an error that names the
  marker (`ParameterUtility.cs`, `ParameterMarkerTranslationTests`, and
  `ExecuteParameterContractTests` on PostgreSQL, SQL Server, Oracle and MySQL).
- **Oracle numbers bare `?` across the statements of a block.** Each statement restarted at
  `:p0`, so the second statement's `?` took the first value; and every value was bound to every
  statement. Markers are translated over the whole block, and each statement binds only the
  values it names (`OracleDataSource.cs`).
- **ODBC binds `?1`, `?2` and repeated markers.** They reached the driver as text; they now bind
  in position like the compiler's `@p0` names (`OdbcDataSource.BindPositionally`).
- **`RUN SCRIPT`, the TUI editor, `REFRESH DATASET` and local `EXEC (...)` send an
  `EXECUTE ... BEGIN ... END` body exactly as written.** They parsed without the script text, so
  the body was rebuilt from ETL-SQL tokens: comments were dropped and `[what?]` lost its
  brackets, so its `?` became a parameter (`RunScriptStatementHandler.cs`, `ConsoleEditor.cs`,
  `RefreshDatasetStatementHandler.cs`, and `ExecStatementHandler.cs`).
- **`EXECUTE 'child.etlsql'` sends a child's native blocks as written**, as `RUN SCRIPT` already
  does: it parsed the child without its source, so a block was rebuilt from ETL-SQL tokens
  (`ExecuteStatementHandler.cs`).
- **`@pN` past the last `WITH` value, and an index too large to read, are errors that name the
  marker,** like `?N`. A `?` after an escaped `]]` inside a bracketed identifier stays text. Found
  by Codex's `ParameterUtilityTests` while merging (`ParameterUtility.cs`).
