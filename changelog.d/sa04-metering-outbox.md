### Added

- **Tenant metering survives a ledger outage.** A scheduled attempt's counts-only metering event is
  no longer lost when the ledger refuses it. The Orchestrator keeps it in a SQLite outbox on its own
  node (`metering-outbox.db` beside its database) and replays it in order, first after 5 seconds
  and then backing off to every 5 minutes. A replay is never counted twice.
  - Events older than 7 days, or beyond 100,000 waiting, are dropped and counted.
  - `Orchestrator:MeteringOutbox` changes these limits.
  - New `etlsql.orchestrator.metering.*` metrics report failed appends, outbox traffic, drops and the
    backlog.
  - None of this can fail, retry or change a job.

### Fixed

- **Attempts without a history row are metered.** When the scheduler could not write a run's
  history row, the run was not metered, and a sandboxed run used an id no other record shared. The
  scheduler now gives each attempt one id, and the sandbox run and its metering event both use it.
