### Added

- `etl-sql admin tenant backup` and `etl-sql admin tenant restore` back up and restore one tenant
  of a Shared deployment.
  - **Backup** writes a split-custody pair: an encrypted data archive and a separate keys archive.
    It holds only that tenant's rows and files and no host key.
  - **Restore** puts the backup into the same tenant's empty partition on a Shared store where the
    tenant is already provisioned and its users exist. Restored jobs arrive disabled and unleased,
    and queued Portal executions are cancelled. `--dry-run` runs every check and changes nothing.
  - **Restore writes nothing and refuses when:**
    - a half is altered, or the halves come from different backups;
    - the backup is of another tenant, or the partition is not empty;
    - the target is at a different Portal schema;
    - a row's id is already used in the target;
    - a row refers to a missing user or to another tenant's row.
  - The tenant metering ledger stays with the host that ran the work. It is not backed up or
    restored, and deleting a Shared tenant keeps it.
  - This is not whole-platform disaster recovery.
