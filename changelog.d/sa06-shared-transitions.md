### Changed

- `etl-sql admin tenant import` now refuses, before anything is applied (dry runs included), when
  the bundle's Orchestrator objects span more than one tenant or when the target Orchestrator
  store already holds another tenant. Import cannot yet place objects under the target tenant, so
  this stops them landing under the source tenant's ID in a shared store. The guard is temporary
  and goes away when tenant-scoped import (SA32) ships.

### Internal

- Decided which Shared SaaS lifecycle transitions are supported (SA06). There is one two-tenant
  fixture each for in-place upgrade, promotion into Shared, portable import, tenant backup and
  restore, and customer exit. Every other route stays `NotCertified`. The record adds a
  tenant-scoped Orchestrator import prerequisite (SA32) and splits Shared backup and restore
  into capture and restore tasks.
