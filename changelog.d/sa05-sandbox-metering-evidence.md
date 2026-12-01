### Internal

- Added `DockerSandboxMeteringEvidenceTests`, a real-Docker (Standard tier) integration lane that
  interleaves two tenant sandbox attempts, simulates lost ledger acknowledgements with outbox replay
  across an Orchestrator restart, reconciles a stale running attempt, and verifies per-tenant
  isolation and payload hygiene across ledger and outbox storage.
