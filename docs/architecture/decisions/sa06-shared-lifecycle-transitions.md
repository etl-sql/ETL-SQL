# SA06: Supported Shared SaaS Lifecycle Transitions

- **Status:** Decided (ready for SA07–SA11 selection)
- **Backlog item:** `SA06` in [TODO.md](../../../TODO.md#35-shared-lifecycle-transitions)
- **Decided:** 2026-11-29 at `f76c2388a`, from the current source and tests. No code was changed.
- **Implements in:** `SA07`–`SA11`, the new prerequisite `SA32`, the SA09 follow-ups `SA33`–`SA35`, and `SA13` (runner registration)
- **Invariant:** A Shared transition is supported only for the one route and fixture named here.
  Managed Dedicated evidence never certifies a Shared route, and every route not listed stays
  `NotCertified` in the certification report.

---

## 1. Baseline

Shared SaaS keeps many tenants in one Portal and one Orchestrator, with tenant-partitioned stores
([SaaS tenant isolation §1](../saas-tenant-isolation.md#1-decision)). What exists today:

| Capability | State | Evidence |
| :--- | :--- | :--- |
| Shared tenant lifecycle saga: Provision, Upgrade (release and capacity assignment) and Delete | Built | `SharedTenantLifecycleService`, `SharedTenantLifecycleStore`, `POST /api/platform/shared-tenants/lifecycle`; drains, fences leases and cancels queued admissions per tenant |
| Tenant-scoped Orchestrator package **export** | Built | `OrchestratorPromotionPackageService.ExportAsync(TenantContext, …)`; `SharedPortabilityIsolationTests` exports one verified tenant from a hostile two-tenant catalog |
| Tenant bundle v2: sign, recipient-encrypt, validate offline, preflight | Built | `admin tenant export/validate/preflight`, `ETL-SQL.TenantValidator`, `TenantExitJourneyTests` (Managed Dedicated source) |
| Orchestrator package **import** into a chosen tenant | **Missing** | `OrchestratorPromotionPackageService.ImportAsync` has no target `TenantContext`. Every job, schedule, notification and run is written under the `TenantId` carried in the package. In a Shared store that is the *source* tenant's ID, not the target tenant's |
| Shared tenant backup and restore | **Inventory only** (at decision time; SA10a and SA10b since built) | `SharedBackupSurfaceInventory`: 107 surfaces (66 Portal, 33 Orchestrator, 8 artifact); 54 required and 8 optional for backup; 62 rebind and 45 excluded on restore. No capture or restore code. Since 2026-11-30 the metering ledger is host-owned: 53 required, 61 rebind, 46 excluded |
| Backward promotion refusal | Built | `DeploymentPromotionPreflightService` finding `DP001`; `SaasFleetRolloutPlanner` refuses a backward fleet rollout |
| Certification lanes | Shared is `NotCertified` on every transition lane | `DeploymentCertification.Contracts.ps1`: `SaaSToEnterpriseExit` and `Upgrade` name Managed Dedicated only |

The CLI's tenant portability commands accept a single `SaaS` profile. Which topology a route
targets is a property of the fixture and the claim row, not of a new profile value.

## 2. Supported routes and fixtures

Each route has one fixture. Store provider is **SQLite** for the first instance of each route; a
PostgreSQL instance (Testcontainers) is a separate, later selection of the same task. Release N is
**v0.23.1** (last Portal migration `TenantQualifyReportAlertNames`); N+1 is the v0.24.0 candidate
(adds `AddNativeClientAuth` and `AddStudioRunIdempotency`).

Every Shared fixture holds two tenants, **A** (the subject) and **B** (the bystander), each
seeded with one job, schedule, notification, report, folder ACL, `SHARED:` connection alias,
quality run and lineage entry carrying a unique marker string. Every route ends by proving B's
rows, markers and counts are byte-for-byte unchanged and that no B marker appears in A's output.

| Route | Task | Source | Target | Positive proof | Hostile negatives |
| :--- | :--- | :--- | :--- | :--- | :--- |
| In-place upgrade | SA07 | Shared Portal + Orchestrator at v0.23.1 schema, tenants A and B | Same stores migrated to N+1 | A and B continuity by stable ID, count and hash; new schema applied; jobs re-enabled only where the upgrade fenced them | A scheduler holding an N-epoch lease for A cannot commit after the fence; a partial migration is recovered by restoring the pre-upgrade restore point into a separate fenced store, never by a down-migration |
| Promotion into Shared | SA08 | Enterprise single-tenant promotion package and Portal bootstrap (the `TeamToEnterprise` lane output) | New Shared tenant A, provisioned by the saga and still disabled, beside active tenant B | Every portable artifact and catalog object lands in A, disabled; ownership and bindings resolve to A | A stable-ID or name collision in A; a binding that names B's `SHARED:` alias; an activation request naming B. Each refuses with no rows written |
| Portable import | SA09 | Tenant bundle v2 exported from tenant A on Shared store 1 (signed, recipient-encrypted) | New disabled tenant A′ on Shared store 2, beside B | Round trip of every declared item by stable ID, hash, owner and ACL intent; exclusions listed | Tampered chunk; replayed or reordered delta; post-final delta; a bundle whose bindings name B. Each refuses before activation with no partial authority |
| Tenant backup and restore | SA10a, SA10b | Tenant A in a Shared store beside B | An empty, fenced tenant partition for A on a clean Shared store | Every `Required` surface restored or rebound; restored A runs one job; leases advanced and queued admissions cancelled before activation | Restore into a non-empty partition; an archive naming A restored into B; a tampered archive half; mismatched data and key halves. None writes |
| Customer exit | SA11 | Tenant A exported from a Shared two-tenant store | Self-hosted Enterprise reference target, preflight only | The bundle verifies and decrypts with `ETL-SQL.TenantValidator` and the customer key, with no source contact; preflight lists every binding Enterprise must supply before any mutation | No B marker in the bundle; `DP001` still refuses Shared → Team and Shared → Solo |

## 3. Unsupported routes

These stay `NotCertified`. Each needs its own decision before anyone estimates it.

- Shared → Solo or Team. `DP001` refuses it. The supported way out is SA11 to Enterprise.
- Shared ↔ Managed Dedicated, in either direction.
- Promotion into Shared from Solo or Team. SA08 accepts only an Enterprise source.
- N → N+2 or skip-version upgrades, rolling upgrades across a multi-node Shared fleet, and any
  database down-migration.
- Point-in-time recovery, whole-platform disaster recovery, and restoring more than one tenant at once.
- Restoring or importing over a non-empty tenant partition, or into a different tenant's partition.
- Import that enables schedules. Every route leaves imported work disabled.
- PostgreSQL instances, until a separate selection runs the same task on PostgreSQL.
- Any hosted region, provider or hardened runtime. Those claims belong to SA12–SA29.

## 4. Portable and host-owned boundary

The boundary follows [tenant portability §4](../tenant-portability.md#4-state-classification)
and the dispositions in `SharedBackupSurfaceInventory`:

| Moves with the tenant (portable or exportable) | Stays with the host (rebind, rebuild or exclude) |
| :--- | :--- |
| `.etlsql` and `.rptsql` source, rules, tags, lineage declarations | Tenant identity and canonical ID: assigned by the target host, never taken from the package |
| Folders, jobs, schedules, notifications, reports, ACL intent, connection aliases, `SECRET:name` references | Resolved secrets, private and signing keys, Data Protection key rings, refresh tokens |
| Selected history, quality and lineage evidence, with original provenance | Leases, fence epochs, sandbox admissions, checkpoints, sessions, caches, spill |
| | Lifecycle and audit tombstones, cutover records, metering ledger rows |
| | Capacity and release assignment: set by the target host or a signed grant |

**The rule that makes SA32 necessary:** the target host assigns the tenant ID. Package or bundle
tenant IDs are source provenance only. An import must rewrite every row to the target's
server-derived `TenantContext`, and refuse a package that contains more than one source tenant.

## 5. Tasks and estimates

| ID | Task | Depends on | Size |
| :--- | :--- | :--- | :--- |
| SA32 | **Tenant-scoped Orchestrator import (new prerequisite).** Add a target `TenantContext` to `OrchestratorPromotionPackageService.ImportAsync`. Rewrite every imported row to that tenant, refuse a package carrying more than one source tenant ID, and keep collision checks inside the target tenant. Wire `OrchestratorPackageTarget` to pass it. Unit fixture: a two-tenant store where importing into B must not create, read or collide with A's rows. | — | S (2 days) |
| SA07 | In-place upgrade, as in §2. Build the v0.23.1 two-tenant SQLite fixture on the `UpgradePathDrillTests` pattern, pinned at `TenantQualifyReportAlertNames`. **Done 2026-11-30:** `SharedInPlaceUpgradeTests`; found and fixed a fence that left pre-fence lease tokens valid. | SA06 | M (done) |
| SA08 | Promotion into Shared, as in §2. **Done 2026-11-30:** `admin promotion import --tenant`; tenant A's connection list comes from the Portal with A's token, and activation is the existing tenant-scoped job API. | SA32 | M (done) |
| SA09 | Portable import, as in §2. | SA32 | M (3–4 days) |
| SA10a | **Shared tenant backup capture.** Capture tenant A's required and optional surfaces (53 and 8 since the metering ledger became host-owned) into the split-custody archive format, partitioned by the inventory's authoritative tenant column or root. Prove no B row or marker is captured. | SA06 | M (4–5 days) |
| SA10b | **Shared tenant restore.** Restore SA10a's archive into an empty fenced partition, applying the rebind dispositions (61), with the hostile negatives in §2. Re-estimate after SA10a; split again if it exceeds five days. **Done 2026-11-30:** `SharedTenantRestoreService`, `admin tenant backup` and `admin tenant restore`; see the open question below for the restore rules. | SA10a | M (done) |
| SA11 | Customer exit, as in §2. Extend `TenantExitJourneyTests` with a Shared two-tenant source. Import is out of scope, so SA32 is not needed. | SA06 | S (2 days) |
| SA33 | **Durable applied-delta record** (found by SA09). The target records each tenant's applied consistency points and the final cutover delta, and import refuses replayed, out-of-order and post-final deltas against that record. Schema migration. | SA09 | M (3 days) |
| SA34 | **Chunked content in tenant import** (found by SA09). Import and verify `ChunkedContent` before the Portal half; a tampered chunk refuses with nothing written. | SA09 | M (3–4 days) |
| SA35 | **Tenant-scoped Portal sign-in for import** (found by SA09). A Shared Portal refuses password sign-in, so the importer cannot apply the Portal half there. Add a tenant-bound credential and rerun SA09 against an in-process Shared Portal. **Done 2026-11-30:** a tenant administrator's access token (`ETLSQL_PORTAL_IMPORT_TOKEN`), not a service account, since service tokens stay off mutating Admin routes. | SA09 | S (done) |

All tasks run locally: SQLite stores and in-process Portal and Orchestrator test hosts. They need no
Docker and no external access until a PostgreSQL instance is selected. SA13 registers each
completed route as one claim row, naming topology `Shared SaaS`, provider `SQLite`, the route
and the fixture. Uncovered routes from §3 stay listed as `NotCertified`.

**Recommended order:** SA11 first (smallest, reuses the existing exit lane), then SA32 → SA09 → SA08,
then SA07, then SA10a → SA10b. This fills the ROADMAP's "establish one Shared transition" pickup with
the cheapest route and puts the shared import prerequisite in front of the two routes that need it.

## 6. Open questions

- ~~Should `admin tenant import` refuse today when the configured Orchestrator store is
  tenant-partitioned?~~ **Resolved (owner, 2026-11-29): yes, as a temporary guard.** Before
  anything mutates, including on a dry run, tenant import refuses a package whose Orchestrator
  objects span more than one tenant, or a target store that already holds a tenant the package
  does not name (`OrchestratorPackageTarget.CheckTargetAsync`, `TenantImportSharedStoreGuardTests`).
  The refusal never names the other tenant. **Superseded by SA32 (2026-11-29):** import now takes
  an explicit target (`OrchestratorPromotionPackageService.ImportTarget`, `admin tenant import
  --tenant`) and rewrites every row to it; the guard and its tests are gone, and
  `CheckTargetAsync` runs the import's own validation against the target tenant instead.
- ~~Can SA09 prove every hostile negative in §2 with the existing importer?~~ **Resolved (owner,
  2026-11-30): no; split.** SA09 (`SharedPortableImportTests`) proves the Orchestrator round trip
  into A′ beside B, a tampered component payload, a manifest edited after signing to name B's
  alias, and replayed and out-of-order deltas. Three gaps became tasks: the importer reads no
  chunked content (SA34), the target keeps no record of applied deltas so a post-final delta is
  not refused (SA33), and a Shared Portal refuses the importer's password sign-in, so the Portal
  half is proved only up to the target adapter (SA35, since done: `SharedPortalTenantImportTests`
  applies it to a live Shared Portal with A′'s token).
- ~~Does SA10's archive reuse the Managed Dedicated split-custody format unchanged, or add a
  partitioned-surface manifest?~~ **Resolved (SA10a, 2026-11-30): a new format with a
  partitioned-surface manifest, keeping the split-custody principle.** The Managed Dedicated
  archive copies whole databases and the host's key ring, and a Shared store holds other tenants
  and host-owned keys, so neither can be reused. `SharedTenantBackupService` writes
  `etl-sql-shared-tenant-backup/1`:
  - **Data half.** A plaintext manifest listing each surface's id, disposition, item count and
    ciphertext hash, plus one encrypted blob per backed-up inventory surface. Database surfaces are
    the tenant's rows as JSON lines, selected by the surface's tenant column or parent join.
    Artifact surfaces are a zip of `<root>/<tenant>`; links are refused.
  - **Keys half.** The per-backup random key, each surface's plaintext hash and the data manifest's
    hash. No host key is ever captured.
  - **Encryption.** AES-256-GCM in 1 MiB frames under a per-surface HKDF key. The associated data
    binds backup, surface, frame index and the final-frame flag.
  - **Checks before decrypting.** A mismatched or altered half is refused before anything is
    decrypted.

  Each store is read in one transaction. The Portal and Orchestrator stores are two separate
  snapshots, not one point in time across both.
- ~~How does SA10b restore rows whose keys and user references belong to the source host?~~
  **Resolved (owner, 2026-11-30): keep every key and require the users.**
  - Every row is inserted with its captured primary key. A key already used in the target refuses
    the whole restore. Remapping ids is not supported; it would be a new task.
  - Users are not backed up. A reference to a user missing from the target, or to another tenant's
    user, refuses the restore. A missing user is named by id; another tenant's row never is.
  - The tenant must be provisioned and `Active` on the target. Restore advances its fence epoch.
    The target's own `shared_tenant_resources` and `shared_identity_authorities` rows are kept, and
    the archive's are not applied.
  - Restored jobs are disabled, unleased and `Idle`, with an advanced lease fence token. Pending or
    running Portal executions are cancelled, and service-account security stamps are rotated.
  - Both stores are written in immediate transactions. The partition, foreign-key and
    cross-tenant checks run before either commits. The Orchestrator commits first, so a failed
    Portal commit can leave only disabled jobs behind.
- ~~The inventory marked the tenant metering ledger Required and Rebind, but §4 lists metering
  ledger rows as host-owned. Which wins?~~ **Resolved (owner, 2026-11-30): §4.** The ledger records
  work the host ran. Restored on another host, it would claim work that host never ran, and a
  billing export could charge it twice. Its duplicate key holds only within one store. The ledger is
  now `Excluded` for backup, `Exclude` on restore and `Retain` on deletion. That matches the Shared
  delete path, which already kept it. A tenant's per-run usage (`tenant_usage_records`) still moves
  with its job history.
