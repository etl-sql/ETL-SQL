### Security

- **Subscriptions have an owner and follow job permissions.** `CREATE SUBSCRIPTION` and `ALTER SUBSCRIPTION` check the author's permission before they change a job or a script file, and work only in the author's tenant. See `BREAKING_CHANGES.md`.

### Fixed

- `ALTER SUBSCRIPTION` keeps the job's owner, tenant and other settings.
