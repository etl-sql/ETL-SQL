# SA30: Metering Delivery Failure and Retry Policy

- **Status:** Decided; implemented by SA04 (see §4)
- **Backlog item:** `SA30` (done in v0.24.0; recorded in the changelog)
- **Prerequisite:** [SA01: Scheduled Sandbox Metering Semantics](sa01-scheduled-sandbox-metering-semantics.md) (complete) and `SA02` (complete)
- **Implements in:** `SA04` (metering delivery failure/retry) and `SA05` (producer isolation/replay evidence)
- **Invariant:** Metering remains strictly observational. Ledger writes and outbox retries must never alter execution admission, lease/fence authority, job retry decisions, or reported workload outcome (`SharedMeteringLedgerFailureCannotChangeSuccessfulOutcome`).

---

## 1. Current Baseline & Problem Statement

After `SA02`, `SchedulerService` (`src/ETL-SQL.Orchestrator/Scheduling/SchedulerService.cs`) emits one counts-only `TenantMeteringEvent` (`Source = TenantMeteringSource.Scheduler`) per scheduled attempt into `ITenantMeteringLedger` (`RelationalTenantMeteringLedger`). Two delivery gaps remain from `SA01`:

1. **Silent drop on ledger outage:** If `_meteringLedger.AppendAsync` throws (for example, transient PostgreSQL connectivity loss or disk I/O contention), `SchedulerService` catches the exception, logs `_logger.LogError(...)`, and drops the event permanently without retry, metric counter, or backlog tracking.
2. **Missing/uncorrelated `historyId == 0` identity:** When `_store.LogJobStartAsync(job.Id)` fails before execution (`historyId == 0`), `SchedulerService` skips `_meteringLedger.AppendAsync` (`if (historyId > 0 && !string.IsNullOrWhiteSpace(job.TenantId))`), while `SandboxScheduledJobExecutor` independently mints `run-{Guid.NewGuid():N}` for `SandboxAssignmentIdentity.RunId`.

---

## 2. Policy Decisions

### 2.1 Observable Ledger-Outage Behavior

A ledger write failure must be immediately visible to operators without affecting job scheduling, admission, or reported job status:

1. **Structured error logging:** Log one `LogError` entry per failed inline delivery containing `job.Name`, `historyId`, `sourceEventId`, and sanitized exception type/message (`SecretRedactor.Redact`). Never log script text, parameters, connection strings, or row data.
2. **Telemetry counters & gauges (`SchedulerObservability`, `ETL-SQL.Orchestrator` meter):**
   - `etlsql.orchestrator.metering.append_failed` (`Counter<long>`, tags: `source`, `stage=inline|outbox|portal_pass|storage_total`, `error_type`; `portal_pass` is a Portal metering pass that failed before reaching the ledger, such as listing Shared tenants, and `storage_total` one tenant's unreadable storage total)
   - `etlsql.orchestrator.metering.outbox_enqueued` (`Counter<long>`, tags: `source`)
   - `etlsql.orchestrator.metering.outbox_delivered` (`Counter<long>`, tags: `source`)
   - `etlsql.orchestrator.metering.outbox_dropped` (`Counter<long>`, tags: `source`, `reason=expired|capacity`, and `tenant` on capacity drops)
   - `etlsql.orchestrator.metering.outbox_pending` (`ObservableGauge<long>`)
3. **Health & admission isolation:** Outbox backlog or inline append failures surface in Orchestrator diagnostics/metrics and must **not** fail `/health/live`, revoke scheduler leases, block `JobThrottle` / `ISandboxAdmissionController`, or alter `ScriptExecutionResult.RetryAllowed` / `LogJobEndAsync`.

### 2.2 Retry Ownership & Existing-Ledger Architecture

- **Owner:** The **Orchestrator scheduler host** that produced the attempt event owns retry delivery. Sandbox worker containers never hold ledger credentials and never write directly to `ITenantMeteringLedger`.
- **Fast path (healthy ledger):** `SchedulerService` continues to call `_meteringLedger.AppendAsync(tenant, usage, CancellationToken.None)` inline in the attempt `finally` block. No outbox disk write occurs when the ledger succeeds.
- **Outage path (node-local durable outbox):** When `_meteringLedger.AppendAsync` throws any non-cancellation exception (or when `ITenantMeteringLedger` is temporarily unreachable), `SchedulerService` persists the already-validated, counts-only `TenantMeteringEvent` plus `TenantId` to a **node-local SQLite outbox** (`metering-outbox.db` co-located with the Orchestrator's local state directory, separate from the shared PostgreSQL ledger so shared-DB outages do not also break the outbox).
- **Drain loop:** A background drain worker owned by the Orchestrator host (`MeteringOutboxDrainService`, or a timer loop inside `SchedulerService`) drains pending outbox rows in FIFO order in small batches (default batch size `50`), calling the **existing `ITenantMeteringLedger.AppendAsync`** with `CancellationToken.None` (or host shutdown token).
- **Backoff schedule:** Per-row exponential backoff starting at **5 seconds**, doubling per failed drain attempt (`5s, 10s, 20s, 40s, 80s, 160s`), capped at **5 minutes** (`300s`) with +/-20% jitter.
- **No new ledger write API:** `ITenantMeteringLedger` (`AppendAsync`, `ListAsync`) and `RelationalTenantMeteringLedger`'s schema (`tenant_metering_ledger` with `UNIQUE (tenant_id, source, source_event_id)` and `ON CONFLICT (tenant_id, source, source_event_id) DO NOTHING`) remain unchanged. Outbox retries rely on `AppendAsync` idempotency.

### 2.3 Retention & Bounded Backlog

To guarantee a prolonged ledger outage cannot exhaust local disk and destabilize the Orchestrator node:

| Control | Default | Config Key | Behavior on Limit |
| :--- | :--- | :--- | :--- |
| Retention TTL | `7` days (`168h`) | `Orchestrator:MeteringOutbox:RetentionDays` | Rows older than TTL are pruned during drain/enqueue; increment `outbox_dropped{reason=expired}` and log one `LogWarning` summary per prune cycle. |
| Max pending events | `100,000` rows | `Orchestrator:MeteringOutbox:MaxPendingEvents` | After inserting, and only if the insert added a row, evict the oldest pending rows of the tenant holding the most, never the event just added (SA36, amended 2026-12-01), so one busy tenant during an outage cannot push out a quiet tenant's evidence and recent evidence survives; increment `outbox_dropped{reason=capacity, tenant}` and log `LogWarning` naming the tenant. |
| Delivered cleanup | Immediate delete | — | Delete outbox row immediately after `AppendAsync` succeeds (no dual retention in the outbox). |
| Per-attempt retry cap | None inside TTL | — | Keep retrying at the 5-minute ceiling until `AppendAsync` succeeds or TTL expires. |

If enqueueing to the local outbox itself fails (e.g., disk full), `SchedulerService` logs `LogError`, increments `outbox_dropped{reason=spool_failed}`, and exits `finally` without failing or retrying the job.

### 2.4 Deterministic Delivery Identity (Including `historyId == 0`)

Every attempt must carry one deterministic `(tenant_id, source, source_event_id)` key from attempt start through outbox replay:

1. **`historyId > 0` (normal path):** `sourceEventId = $"history-{historyId}"`, matching `SandboxAssignmentIdentity.RunId` (`SandboxScheduledJobExecutor.cs:98`).
2. **`historyId == 0` (`LogJobStartAsync` failed before execution):**
   - At attempt start in `SchedulerService` (after `LogJobStartAsync` returns `0` and before calling `sandboxExecutor.ExecuteAsync`), allocate **one** canonical per-attempt identifier `fallbackRunId` matching `TenantMeteringEvent.CanonicalId()` (`^[A-Za-z0-9][A-Za-z0-9._:-]{0,127}$`), e.g.:
     `$"job-{SanitizeCanonicalSegment(job.Id.Value)}-a{attempt}-{Guid.NewGuid():N}"` (bounded to `<= 128` chars).
   - Thread that same identifier into `SandboxScheduledJobExecutor` (when `historyId == 0`, use it as `SandboxAssignmentIdentity.RunId` instead of minting a second random GUID) and use it as `TenantMeteringEvent.SourceEventId`.
   - Remove the `historyId > 0` guard on the `_meteringLedger` block (`if (!string.IsNullOrWhiteSpace(job.TenantId))` still guards unbound legacy jobs, while bound tenant jobs with `historyId == 0` still emit and outbox their `TenantMeteringEvent` under `fallbackRunId`).
3. **Replay deduplication:** Because the outbox stores the immutable `SourceEventId` and `TenantId` created for the attempt, any crash after `AppendAsync` succeeds but before local outbox deletion replays the exact same `(tenant_id, source, source_event_id)` and deduplicates cleanly on `RelationalTenantMeteringLedger`'s `ON CONFLICT (tenant_id, source, source_event_id) DO NOTHING`.
4. **Tenant validation preserved:** Before enqueueing and before replaying, reconstruct `TenantContext` via the same host/credential validation rule (`Orchestrator:TenantId` vs `job.TenantId`) and call `TenantMeteringEvent.Validate()`.

---

## 3. SA04 Implementation Plan & Estimate

Target backlog item: `SA04` (**Metering delivery failure/retry**, Size **M**).

| Work Package | Scope & Files | Estimate |
| :--- | :--- | :--- |
| **1. Deterministic attempt identity (`historyId == 0`)** | Allocate `fallbackRunId` once per attempt in `SchedulerService.cs`, pass optional `attemptRunId` into `ISandboxScheduledJobExecutor` / `SandboxScheduledJobExecutor.cs`, and emit `_meteringLedger` events when `historyId == 0` for tenant-bound jobs. | 0.5 day |
| **2. Node-local durable outbox & drain worker** | Add `MeteringOutboxStore` (SQLite, schema `tenant_metering_outbox`, TTL + `MaxPendingEvents` cap, exponential backoff) and `MeteringOutboxDrainService` calling existing `ITenantMeteringLedger.AppendAsync`. Wire `Orchestrator:MeteringOutbox` options in DI. | 1.5 days |
| **3. Observable outage & backlog telemetry** | Add `SchedulerObservability` counters/gauge (`append_failed`, `outbox_enqueued`, `outbox_delivered`, `outbox_dropped`, `outbox_pending`) and structured outage/recovery logs. | 0.5 day |
| **4. SA04 verification suite** | Add fault-injection tests for inline ledger outage -> outbox enqueue -> recovery drain -> duplicate replay idempotency -> `historyId == 0` correlation -> TTL/cap eviction -> admission/outcome invariance (`SharedMeteringLedgerFailureCannotChangeSuccessfulOutcome` extended). | 0.5–1.0 day |
| **Total** | | **3.0–3.5 days (M)** |

---

## 4. As Implemented (SA04)

- **Identity.** `SchedulerService` mints the attempt's run id once (`history-{historyId}`, or
  `job-{job id}-a{attempt}-{guid}` when `LogJobStartAsync` failed) and passes it to
  `ISandboxScheduledJobExecutor.ExecuteAsync`, which now takes `string runId` in place of
  `long historyId`. The executor no longer mints ids. Tenant jobs are metered with or without a
  history row; `tenant_usage_records` still needs one, since it is keyed by history id.
- **Delivery.** `TenantMeteringDelivery` (in `ETL-SQL.Orchestrator.Scheduling`) owns tenant
  resolution, the inline append, the outbox and replay. `SqliteMeteringOutbox` holds
  `tenant_metering_outbox` with `UNIQUE (tenant_id, source, source_event_id)`, so the same attempt
  outboxed twice is one row.
- **Drain loop.** It runs inside the scheduler's lifetime, beside the run-cancel poll, not as a
  hosted service: the CLI and the TUI start the scheduler without a .NET host, and a hosted service
  would never drain there. A pass prunes expired rows, then replays due rows oldest first and stops
  at the first refusal, since the rest would fail the same way.
- **One added drop reason.** `outbox_dropped{reason=invalid}` counts an event this host may not
  write for its tenant (for example after `Orchestrator:TenantId` changed). It can never succeed,
  so it is dropped and logged instead of retried until expiry.
- **Per-tenant capacity eviction (SA36, 2026-12-01).** The cap originally evicted the oldest rows
  regardless of tenant. It now inserts first and evicts only if a row was added, so a duplicate
  never costs anyone evidence. It then takes from the tenant with the most pending rows, oldest
  first, and never the event just added. On a tie it takes from the tenant that enqueued most
  recently. When a lowered cap removes many, it takes from the largest down to the runner-up's size
  per statement. Each capacity drop is tagged with that tenant.
- **Portal storage and Gateway usage (SA37, owner decision 2026-12-01).** Gateway usage is billed
  per operation; storage is billed as one daily per-tenant total of bytes stored, because per-read
  and per-write events would flood the outbox in an outage. Both go through `ITenantMeteringSink`,
  which `TenantMeteringDelivery` implements, with a Portal-local outbox replayed by
  `PortalTenantMeteringService`. The daily total's identity is `storage-total-yyyyMMdd`, so a
  retry or a second replica adds nothing.
- **Settings and telemetry.** The `Orchestrator:MeteringOutbox` keys and metric names are listed in
  the [Orchestrator configuration reference](../../administration/platform/config/orchestrator-configuration.md#metering-outbox).
- **Evidence.** `TenantMeteringDeliveryTests` (outage, recovery, restart, replay idempotency
  against the relational ledger, backoff schedule, TTL, capacity, spool failure, tenant refusal) and
  `SchedulerServiceTests.SharedMeteringLedgerOutage_IsOutboxedAndReplayedWithoutChangingTheOutcome`
  and `TenantAttemptWithoutAHistoryRow_IsMeteredUnderTheSandboxRunId`.
