### Fixed

- The editor and linter grammar now knows `OPTION (TIMEOUT_SECONDS = n, RETRY = n)` on native
  blocks. `EXEC (...) AT conn OPTION (...)` was flagged as a syntax error, and the keyword was never
  suggested. The EBNF grammar documents the clause too.
- The `RETRY` docs now warn that a retry runs the whole block again, so statements that already
  committed in autocommit mode run twice unless the block is wrapped in a database transaction.
