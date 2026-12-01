### Changed

- **Tenant import keeps its own record of applied bundles (SA33).** The target now records, per
  tenant, every bundle it applied and whether it was the final cutover delta. `admin tenant import`
  checks each bundle against that record before changing anything: a delta must continue from the
  last applied consistency point and come from the same source tenant, a replayed bundle is
  refused, and nothing imports after the final cutover delta. Two imports of the same tenant can no
  longer both run, and a failed import must be re-run before any other bundle. `--base-consistency-point` is now optional; when given, it must match the record.
