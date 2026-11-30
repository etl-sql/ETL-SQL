### Added

- `etl-sql admin promotion import` can promote an Enterprise deployment into one tenant of a
  Shared SaaS deployment. Pass `--tenant`, the Portal bootstrap with `--portal-bootstrap`, and a
  tenant administrator's access token in `ETLSQL_PORTAL_IMPORT_TOKEN`; the token's tenant must
  match `--tenant`. Both halves are checked before anything is written, including with the new
  `--dry-run`: a collision with the tenant's own objects, a Portal object the tenant already holds,
  or a binding to a `SHARED:` connection the tenant does not own refuses the import. Imported jobs
  arrive disabled.
