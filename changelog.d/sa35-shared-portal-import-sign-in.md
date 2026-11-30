### Security

- `etl-sql admin tenant import` no longer creates Portal users whose password is the text of a
  `SECRET:name` reference. Import requires each user-password binding to be a `SECRET:` reference,
  but it sent the reference itself as the password, so any reference that met the password policy
  (for example `SECRET:etl-password-1`) became that user's real password. Import now resolves the
  reference through the machine secret provider and refuses when it cannot. The Portal connector
  also refuses an unresolved `SECRET:` reference as a `CREATE USER` password in any script.
  **If you imported a tenant bundle with v0.22.0 through v0.23.1, reset the password of every user
  the import created.**

### Added

- `admin tenant import` can sign in to the target Portal with a tenant administrator's access
  token in `ETLSQL_PORTAL_IMPORT_TOKEN`. A Shared Portal refuses password sign-in, so this is how
  the Portal half of an import reaches a Shared tenant. The token's tenant must match `--tenant`;
  import refuses a mismatch before anything is read or written. Supplying both the token and
  `ETLSQL_PORTAL_IMPORT_USERNAME` is refused.

### Fixed

- `admin tenant import` no longer refuses every Portal export that carries a user password. The
  export's header describes placeholders as `${...}`, and the unresolved-placeholder check matched
  that prose.
- The Portal dry run (`SET WHAT_IF ON`, and import planning) now accepts references to groups,
  users, folders, reports and alerts that earlier statements in the same script would create.
  Before, planning a bootstrap into an empty Portal failed at the first group membership.
