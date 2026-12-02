### Fixed

- **Native `EXECUTE` blocks accept the database's own quoting.** ETL-SQL lexed the body as
  ETL-SQL before running anything, so PostgreSQL `E'it\'s'`, MySQL `'it\'s'` and a quote inside
  Oracle `q'[it's]'` failed with "Unterminated string". The lexer now finds the block's `END`
  the way the database quotes text (`$$`, `E''`, `q''`, backslash escapes, `#` comments, and
  bracket, backtick and double-quoted identifiers) and passes the body as written
  (`NativeBlockScanner.cs`, `Lexer.cs`, `NativeBlockQuotingTests`, `NativeQuotingContractTests`
  on PostgreSQL, SQL Server, Oracle and MySQL).
- **`BEGIN TRANSACTION` inside a native block no longer leaves the block open.** A `BEGIN` that
  starts a transaction (`BEGIN TRANSACTION`, `BEGIN TRAN`, `BEGIN;`, `BEGIN WORK`,
  `BEGIN IMMEDIATE`) counted as a nested block, so the script failed with "Mismatched BEGIN and
  END blocks in native SQL pushdown" (`Parser.RawBlockDepthDelta`).
