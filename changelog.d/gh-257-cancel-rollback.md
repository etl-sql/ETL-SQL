### Fixed

- **A cancelled run rolls back its open transaction (#257).** Cancelling a run inside
  `BEGIN TRANSACTION` used to leave the database transaction open: on PostgreSQL the session stayed
  "idle in transaction" holding the destination's lock until the process exited, so in a REPL, Studio,
  `serve` or worker session other readers blocked. The run now rolls back on every connection the
  transaction used, restores temporary tables and variables, and resets `@@TRANCOUNT` to 0. A connection
  that fails to roll back no longer stops the others; the failure is reported with its name.
- **`EXEC` and `RUN SCRIPT` no longer end their caller's transaction (#257).** A script run with
  `EXEC (...)` or `RUN SCRIPT` inside `BEGIN TRANSACTION` rolled back the caller's transaction when it
  returned, so the caller's later `COMMIT` committed nothing. Cancelling the caller now also stops a
  script it is running; before, cancellation did not reach statements inside `EXEC` or `RUN SCRIPT`.
- **Rolling back after a cancelled run works (#257).** The REPL's rollback command and session reset
  failed right away after a cancelled run instead of rolling back.
