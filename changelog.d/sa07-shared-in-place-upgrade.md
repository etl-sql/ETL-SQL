### Fixed

- A Shared tenant's upgrade or deletion fence now stops schedulers that claimed the tenant's jobs
  before the fence from recording their runs. The fence disabled the jobs but left the schedulers'
  lease tokens valid, so a run that finished during the drain, or a scheduler that resumed after
  the upgrade completed, could still move the job's last and next run times. Present since v0.22.0.

### Internal

- SA07 certifies the Shared in-place upgrade (`SharedInPlaceUpgradeTests`): two tenants on a
  v0.23.1 Portal schema and a shared Orchestrator store upgrade through the lifecycle saga with
  per-tenant continuity by stable ID, count and hash; a partial migration is recovered from the
  fenced restore point in a separate store.
