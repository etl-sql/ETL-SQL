### Internal

- SA10a adds Shared tenant backup capture (`SharedTenantBackupService`). It captures one tenant's
  rows and artifact files from a Shared Portal store, a Shared Orchestrator store and the shared
  artifact roots. The output is a split-custody pair: an encrypted data archive and a separate keys
  archive. Every backed-up inventory surface is captured, no other tenant's rows or files are
  included, and no host key is captured. A mismatched or altered archive half is refused before
  anything is decrypted. Restore and the `admin` commands follow in SA10b.
- The Shared backup surface inventory now records the correct tenant partition for 13 Portal
  tables that belong to a tenant through a parent row, not a tenant column. `admin_service_runs`
  is recorded as host-global. A test checks every declared table and partition column against the
  Portal model.
