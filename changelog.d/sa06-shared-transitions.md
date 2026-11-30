### Internal

- Decided which Shared SaaS lifecycle transitions are supported (SA06). There is one two-tenant
  fixture each for in-place upgrade, promotion into Shared, portable import, tenant backup and
  restore, and customer exit. Every other route stays `NotCertified`. The record adds a
  tenant-scoped Orchestrator import prerequisite (SA32) and splits Shared backup and restore
  into capture and restore tasks.
