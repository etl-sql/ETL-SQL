### Fixed

- **Interrupted tenant runs are metered.** A tenant run whose Orchestrator died before the run
  finished was never metered. When its stale `RUNNING` history row is marked `INTERRUPTED`, it is
  now recorded once as `Ambiguous`, under its own identity and with no usage, since nothing about the
  lost run is known.
  - If the run's own metering was recorded before it was lost, that record stands.
  - A lost run is never charged to a later run of the same job.
  - When several Orchestrators reconcile at once, each lost run is recorded by only one of them.
