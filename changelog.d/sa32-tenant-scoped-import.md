### Added

- `etl-sql admin tenant import --tenant <id>` names the tenant the bundle's Orchestrator objects
  land in. Every job, schedule, notification, run and lineage row is placed in that tenant,
  whatever tenant it was exported from. Omit `--tenant` on a single-tenant (Solo, Team or
  Enterprise) target to import into that deployment's own scope.

### Changed

- `admin tenant import` checks Orchestrator collisions only inside the target tenant, and refuses
  a bundle carrying objects from more than one source tenant. Both checks now run before anything
  is applied, dry runs included, so an Orchestrator conflict no longer leaves the Portal half
  imported on its own. This replaces the temporary refusal to import into a store that already
  holds another tenant.
- Without `--tenant`, `admin tenant import` refuses a target store that already holds objects for
  named tenants. Access grants carried in the bundle attach only to objects the import creates,
  never to a matching object the target tenant already had.
