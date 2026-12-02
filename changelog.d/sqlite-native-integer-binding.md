### Fixed

- **A SQLite `EXECUTE` block or `EXEC (...) AT` binds a whole number as `INTEGER`.** ETL-SQL
  numbers are decimals, which the provider bound as `TEXT` (`'3.0'`), so `LIMIT ?1` failed and
  `id = ?1` compared an integer column with text. A fraction binds as before, and queries ETL-SQL
  compiles keep their binding (`INativeParameterBinding`, `SqliteDataSource.cs`,
  `SqliteExecuteParameterTests`).
