### Changed

- **Metering outbox capacity is fair across tenants (SA36).** When the Orchestrator's node-local
  metering outbox reaches `Orchestrator:MeteringOutbox:MaxPendingEvents`, it now drops the oldest
  events of the tenant holding the most, instead of the oldest events of any tenant. A busy tenant
  during a ledger outage can no longer push out a quiet tenant's pending usage evidence.
  `outbox_dropped{reason=capacity}` now carries a `tenant` tag, and the warning names the tenant.
