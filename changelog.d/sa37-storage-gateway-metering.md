### Added

- **Gateway and storage usage are metered (SA37).** The Portal now records one usage event per
  Gateway operation and, once per UTC day, each tenant's total bytes stored across scripts,
  snapshots, datasets and maps. Both go through the same delivery path as scheduled jobs: written
  to the tenant metering ledger directly, or kept in a Portal-local outbox
  (`portal-metering-outbox.db`) during a ledger outage and replayed, so an outage delays usage
  evidence instead of losing it. Storage is billed by how much a tenant keeps, not per read or
  write. A metering pass that fails, for example while the Portal database is unreachable, is
  logged and retried on the next pass and never stops the Portal.
