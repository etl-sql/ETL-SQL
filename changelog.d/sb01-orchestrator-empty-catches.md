### Fixed

- **Connection catalog export no longer hides connections it cannot read.** The Orchestrator's
  `GET /api/admin/connections` and `/api/admin/connections/export` listed an entry whose stored
  definition could not be read (corrupt, or protected under another node's key) as an active
  connection with no type or options, so an export used as a backup silently lost it. Such entries
  now carry a `readError` field naming the failure, and the Orchestrator logs a warning with the
  alias.
- **Blocked script-hash runs leave a trace when bookkeeping fails.** If a job blocked by the `Block`
  hash policy cannot record its BLOCKED run or advance its schedule, the Orchestrator now logs an
  error instead of failing silently.
