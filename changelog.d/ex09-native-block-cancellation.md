### Fixed

- **Cancelling a run stops a native `EXECUTE conn BEGIN ... END` block on every connector.** The
  block handler called `ExecuteRawSql` without the run's cancellation token, and loaded `INTO`
  without it, unlike `EXEC (...) AT`. The built-in database connectors already stopped, because
  they fall back to the run's token when none is passed. A connector without that fallback ran
  the block to the end. The handler now passes the token to both calls
  (`ExecutePushdownStatementHandler.cs`, `NativeBlockCancellationTests`).
