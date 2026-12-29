# Orchestrator Configuration

> **Applies to:** Team · Enterprise · SaaS

Configure the Orchestrator service: job scheduling, concurrency throttles, sandbox execution, process spawning, warm runners, and the Orchestrator API.

ETL-SQL settings can be configured via `appsettings.json`, environment variables (replace `:` with `__`), or command-line parameters.

---

## Orchestrator API and Identity

`Orchestrator:IdentitySigningSecret` and `Orchestrator:RequireFederatedIdentity` together choose the authorization model: federated identity with per-object grants, or Solo legacy mode with no grants.

| Key | Type | Default | Description |
| :--- | :--- | :--- | :--- |
| `Orchestrator:ApiKey` | string | `""` | Secret token used to authenticate calls to the Orchestrator API. Configure from a protected source. |
| `Orchestrator:IdentitySigningSecret` | string | `""` | Dedicated 32+ byte secret used to verify short-lived Portal caller assertions. Required when federated identity is enabled. |
| `Orchestrator:RequireFederatedIdentity` | boolean | network-dependent | Requires a signed caller assertion in addition to the API key. Defaults to `true` for non-loopback listeners. `false` is Solo-only legacy mode: no principals, no grants, and the API key is a root key over the catalog. |
| `Orchestrator:PreviousApiKeys` | array | `[]` | Previously-valid API keys accepted temporarily during secret rotation. |
| `Orchestrator:MaxPreviousApiKeys` | integer | `1` | Maximum number of previous API keys accepted during rotation overlap. |
| `Orchestrator:TenantId` | string | `null` | Fixed canonical tenant authority for a Dedicated Orchestrator. If a signed Portal assertion also carries a tenant, both values must match. Unset, a federated host is Shared: Portal admins are tenant administrators and cannot stop the scheduler, manage host-wide secrets and connections, or see other tenants' fleet details. Set it to the Portal's tenant (`Portal:TenantId`, default `portal-host`) when one Portal owns the host. |

---

## Orchestrator Database and Storage

| Key | Type | Default | Description |
| :--- | :--- | :--- | :--- |
| `Orchestrator:Database:Provider` | string | `Sqlite` | Database backing storage: `Sqlite` or `Postgres`. Use `Postgres` for HA deployments. |
| `Orchestrator:Database:ConnectionString` | string | `""` | Connection details when `Postgres` provider is specified. |
| `Orchestrator:DatabasePath` | string | `null` | SQLite database path. `null` uses the canonical `%LocalAppData%/ETL-SQL/etlsql.db` default. |
| `Orchestrator:ScriptRoot` | string | `""` | Target folder for Orchestrator scripts and scheduling plans. |

### Metering outbox

When the tenant metering ledger refuses a scheduled attempt's counts-only event, the scheduler keeps
the event in a SQLite outbox on this node and replays it until the ledger accepts it. The first
retry is after 5 seconds, then the wait doubles up to 5 minutes, with ±20% jitter. A replay that
the ledger already holds is ignored by the ledger's unique key, so nothing is counted twice. The
outbox is never written while the ledger is healthy, and nothing here can fail, retry or change a
job.

The Portal records Gateway usage (one event per Gateway operation) and storage usage (one total of
bytes stored per tenant per UTC day, across scripts, snapshots, datasets and maps) the same way.
Its outbox is `portal-metering-outbox.db` beside the Portal database unless
`Orchestrator:MeteringOutbox:Path` is set, and the Portal replays it on the same schedule. Every
Portal replica may take the daily total; the ledger keeps one per tenant and day.

| Key | Type | Default | Description |
| :--- | :--- | :--- | :--- |
| `Orchestrator:MeteringOutbox:Path` | string | `metering-outbox.db` beside `Orchestrator:DatabasePath` (or its default) | Outbox file. Keep it on local disk: with `Postgres`, a database outage must not also take the outbox. |
| `Orchestrator:MeteringOutbox:RetentionDays` | int | `7` | Events older than this are dropped and counted as `outbox_dropped{reason=expired}`. |
| `Orchestrator:MeteringOutbox:MaxPendingEvents` | int | `100000` | At this size the tenant holding the most pending events loses its oldest first (`reason=capacity`, tagged with `tenant`), so a quiet tenant keeps its evidence and recent evidence survives. |
| `Orchestrator:MeteringOutbox:BatchSize` | int | `50` | Events replayed per pass, oldest first. A pass stops at the first refusal. |
| `Orchestrator:MeteringOutbox:PollIntervalSeconds` | int | `5` | How often the scheduler looks for due events. |

The `ETL-SQL.Orchestrator` meter reports `etlsql.orchestrator.metering.append_failed`
(`stage=inline|outbox`), `outbox_enqueued`, `outbox_delivered`, `outbox_dropped`
(`reason=expired|capacity|spool_failed|invalid`; capacity drops also carry `tenant`) and the
`outbox_pending` gauge. None of them
affects health checks, leases or admission.

### Scheduled-job activity API

For v0.21.0, `GET /api/scheduled-jobs/activity` provides tenant-scoped activity and outcome filters.
The Portal proxy is `GET /api/orchestrator/jobs/activity`. Both preserve the caller's job-read
permissions; counts include only readable scheduled jobs.

- `filter`: `all`, `active`, `queued`, `completedToday`, or `failedToday`; default `all`.
- `status`: `all`, `enabled`, or `disabled`; default `all`.
- `search`: text matched against job name, display name, description, target/script, schedule, and owner.
- `limit`: page size from 1 through 1000; default 25.
- `offset`: nonnegative number of matching jobs to skip; default 0.

“Today” starts at **00:00 UTC**, independent of the browser or service time zone. Completed and
failed counts identify distinct jobs with a persisted `SUCCESS` or `FAILURE`/`BLOCKED` outcome
ending today. A retried job may appear in both groups. Active means executing with a current lease;
queued means waiting for concurrency capacity. Retry backoff belongs to neither group.

Each response includes `asOfUtc`, `dayStartUtc`, counts over all readable jobs, the filtered `total`,
and the requested page. Counts stay independent of search and enabled-status filters. Invalid
queries return 400; unavailable evidence returns 503. Run the same scheduler version on all nodes
sharing the store so every node records the activity state.

Select a metric chip on the Portal Orchestrator page to filter its job table. Search and enabled-status
filters apply within that selection; clearing the chip preserves those criteria. Refresh keeps the
selected chip. If activity cannot be read, the page clears its rows and displays unavailable counts.
Polling reloads the table and timeline catalog when the connection recovers.

---

## Statement and History Retention

| Key | Type | Default | Description |
| :--- | :--- | :--- | :--- |
| `Orchestrator:MaxStatementsPerRun` | integer | `25` | Maximum non-failed statements retained per run; failed statements are always retained. |
| `Orchestrator:MaxStatementTextLength` | integer | `512` | Maximum normalized statement-text length carried in process envelopes and durable history. |
| `Orchestrator:SuccessfulStatementMetricsRetentionDays` | integer | `7` | Days to retain statement detail for successful runs. Set to `0` to disable early detail pruning. |
| `Orchestrator:FailedStatementMetricsRetentionDays` | integer | `30` | Days to retain failed-run statement detail. Parent history pruning still removes detail with its run. |

---

## Job Throttle

| Key | Type | Default | Description |
| :--- | :--- | :--- | :--- |
| `Orchestration:JobThrottle:MaxConcurrentJobs` | integer | `0` | Max concurrent scheduled jobs. `0` resolves dynamically to half of logical core count (minimum 1). |
| `Orchestration:JobThrottle:ReservedShortJobSlots` | integer | `-1` (`auto`) | Execution slots held back from heavy jobs so short jobs keep moving when heavy spills fill the remaining slots. `-1` reserves 1 slot when `MaxConcurrentJobs >= 2`; `0` disables reservation. |
| `Orchestration:JobThrottle:HeavyJobSlotWeight` | integer | `1` | Default slot weight charged to heavy jobs when no per-job weight is set. |
| `Orchestration:JobThrottle:PollInitialDelayMs` | integer | `100` | Initial delay before retrying a saturated cross-process throttle slot. |
| `Orchestration:JobThrottle:PollMaxDelayMs` | integer | `2000` | Maximum throttle retry delay after exponential backoff. |
| `Orchestration:JobThrottle:PollJitterRatio` | number | `0.2` | Symmetric jitter applied to throttle retries to prevent synchronized database polling. |
| `Orchestration:JobThrottle:SlotLeaseSeconds` | integer | `60` | Expiry for an unrenewed throttle slot owned by another HA node. |
| `Orchestration:JobThrottle:SlotHeartbeatSeconds` | integer | `20` | Renewal interval for an active cross-node throttle slot. Clamped below half the lease. |

---

## Resource Management

| Key | Type | Default | Description |
| :--- | :--- | :--- | :--- |
| `Orchestration:ResourceManagement:MaxGlobalMemoryMB` | integer | `2048` | Shared global RAM ceiling (MB) across async reservations and operator leases when `Engine:TotalMemoryGrantMB` is unset or `-1` (`auto`). When both are active under `auto`, the coordinator takes `min(auto, MaxGlobalMemoryMB)`. Explicit `Engine:TotalMemoryGrantMB >= 0` takes precedence. |
| `Orchestration:ResourceManagement:MaxStreamingCursors` | integer | `50` | Max open active cursors across all jobs. |
| `Orchestration:ResourceManagement:ResourceWaitTimeoutSeconds` | integer | `600` | Duration jobs wait in queue for RAM to free before timing out. |
| `Orchestration:ResourceManagement:HysteresisMemoryMB` | integer | `256` | Memory cooldown buffer required before admission resumes after exhaustion (`safe = max(MaxGlobalMemory - Hysteresis, MaxGlobalMemory / 2)`). |
| `Orchestration:ResourceManagement:SystemMemoryFloorMB` | integer | `512` | Minimum live host/container free memory headroom (MB); new allocations wait and operators spill when live headroom drops below this floor (0 disables). Default lowered from `4096` because headroom now measures current free memory instead of total capacity. |

---

## Scheduler

| Key | Type | Default | Description |
| :--- | :--- | :--- | :--- |
| `Scheduler:DefaultTimeZone` | string | `"UTC"` | Time zone used by schedules that do not name one, and the deployment default for report rendering when a `.rptsql` script does not `SET REPORT TIME_ZONE`. Accepts IANA ids and the abbreviations the language accepts. An unknown zone fails at startup rather than falling back silently. |
| `Scheduler:MetricsIntervalSeconds` | integer | `60` | Frequency of performance metrics sweeps. |
| `Scheduler:SleepIntervalSeconds` | integer | `30` | Frequency the scheduler wakes to scan database job queues. |
| `Scheduler:SessionReapIntervalMinutes` | integer | `60` | Schedule frequency to clear stale user sessions. |
| `Scheduler:ErrorSleepMs` | integer | `5000` | Recovery pause duration when database connections throw errors. |

---

## Job Process Spawning

| Key | Type | Default | Description |
| :--- | :--- | :--- | :--- |
| `Jobs:UseProcessSpawning` | boolean | `false` | When true, runs jobs in isolated OS sub-processes instead of thread tasks. When false, a job runs inside the service only on a host declared one trusted domain (`Execution:TrustDomain=SingleTrusted` with a custodian, scope and expiry, verified for the job's tenant partition); otherwise it fails without starting. See [Governance](../governance.md#entries-without-an-access-list-in-scheduled-jobs). Identity-bound runs (ad-hoc `POST /jobs`, revision runs, and scheduled runs of owned jobs, which run as their owner) cross into the child as a signed, single-use envelope verified with a key minted for that run; no shared secret is needed, and the child never receives `Orchestrator:IdentitySigningSecret` (it is removed from the inherited environment). |
| `Jobs:UseWarmRunner` | boolean | `false` | When true with process spawning, keeps `ETL-SQL runner` child processes started ahead of time. Each runner process runs one job and is then replaced, and runners are kept separately per tenant. Falls back to one-shot spawning if a runner fails. |
| `Jobs:ExecutablePath` | string | `""` | Absolute path to `ETL-SQL.exe` when process spawning is active. |
| `Jobs:ArgumentsTemplate` | string | `""` | Overrides arguments passed to a spawned job. Supports `{ScriptFile}` and `{SessionId}`. **A custom template must keep `--json`** — see below. |
| `Jobs:TimeoutSeconds` | integer | `3600` | Maximum runtime per job before termination (1 hour). |
| `Jobs:WarmRunnerPoolSize` | integer | `2` | Maximum number of runner processes, per tenant, for concurrent job execution. |
| `Jobs:WarmRunnerStartupTimeoutSeconds` | integer | `10` | Time allowed for a newly spawned warm runner to publish its ready handshake. |
| `Jobs:WarmRunnerBatchSize` | integer | `10000` | Batch size passed into warm runner execution sessions. |
| `Jobs:MaxConcurrentJobs` | integer | `0` | Process scale throttle. `0` = auto (half of logical core count, minimum 1). |
| `Jobs:WorkerMemoryGrantMB` | integer | `0` (`auto`) | Memory grant (MB) reserved in the host coordinator and passed into each spawned child process as its ceiling. `0` sizes a fair share from the host global ceiling and worker concurrency so workers cannot oversubscribe the host. |

### What a spawned job inherits

- **Run inputs** — variable values and the run's identity key are written to the child's standard input, never to its command line or environment. When a run has inputs, the Orchestrator adds the internal flag `--inputs-stdin` after the template's arguments, so a custom template must still start the ETL-SQL executable.
- **Service secrets** — the child does not inherit `ETL_SQL_MASTER_PASSWORD`, the identity-signing secrets, the viewer-context key or the tenant recipient passphrase, even when the service has them in its environment. Nor does it read any secret setting under `Portal:*`, `Orchestrator:*` or `SaaS:*` — API keys, JWT secrets, the first-run password, the OIDC client secret, the Portal database connection string, the dataset at-rest keys, storage and LDAP credentials and similar — from any source: environment variables, `appsettings*.json` or `appsettings.secrets.json`. The one exception is `Orchestrator:Database:ConnectionString`, which a job needs to look itself up. `Connectors:*` and `Governance:Secrets:*` settings (for `SECRET:` references), `ETLSQL_DATASET_ATREST_KEY` (for `ENCRYPT = PORTAL`) and the machine-key path are still available to jobs.
- **Same account** — the child runs under the service account. Keeping settings out of its configuration does not stop it reading files that account can open; scripts are kept out of the application's own settings files separately. Run the Orchestrator under a dedicated account and keep unrelated secrets out of the files and environment it can reach.
- **Scripts sealed with a password** — because the master password is not inherited, a job whose script holds `ENC:` values sealed with a script password stops with a message saying what to do. Publish the script as a bundle (its secrets are re-sealed for the host), read credentials through `SECRET:` or `SHARED:` references, or run it from the CLI with `--pass` / `ETL_SQL_MASTER_PASSWORD`. A per-job password source is planned.
- **Sessions** — a run that carries a tenant saves and resumes sessions under `Session:TenantRoot/<tenant>`. The default `Session:TenantRoot` is the `Session:Root` folder name followed by `-tenants`, beside it (never inside it). Runs without a tenant keep using `Session:Root`. A tenant run never resumes a session saved before v0.24.0 in the shared root; it fails with a message and the old session is left unchanged.

| Key | Type | Default | Description |
| :--- | :--- | :--- | :--- |
| `Session:TenantRoot` | string | `<Session:Root>-tenants` | Parent folder of the per-tenant session folders for spawned jobs. Must not be the same as, inside, or above `Session:Root`. |

### A custom `Jobs:ArgumentsTemplate` must keep `--json`

`--json` is how a spawned job reports what it did — row count, data-quality column metrics, and rule failures. If a custom template omits it, a successful run records **success with zero rows and no data-quality metrics**. The Orchestrator logs a warning at startup when it detects this.

```jsonc
// Correct — keeps the reporting envelope
"ArgumentsTemplate": "run {ScriptFile} --json --session {SessionId}"

// Broken — row counts and quality metrics silently become zero
"ArgumentsTemplate": "run {ScriptFile} --session {SessionId}"
```

---

## Sandbox Admission and Execution

Sandbox execution routes scheduled jobs through a hardened Docker provider. It requires `SandboxAdmission` to be enabled first.

Workspace allocation writes a server-owned recovery record under `WorkspaceRoot/.recovery` before creating input, scratch, or output content. After a host restart, admission reconciliation deletes the recorded workspace only after the runtime confirms detachment. It checks tenant and assignment ownership and refuses paths through links. Failed ownership checks or deletion retain the admission and log the tenant, run, and attempt for operator follow-up. A different machine cannot acknowledge removal from an unavailable node's local disk. Workspace age alone never authorizes deletion.

| Key | Type | Description |
| :--- | :--- | :--- |
| `Orchestration:SandboxAdmission:Enabled` | boolean | Enables ledger-backed sandbox admission. Requires a runtime-provider `ISandboxRuntimeReconciler` binding. |
| `Orchestration:SandboxAdmission:LeaseSeconds` | number | Durable admission ownership lease duration. |
| `Orchestration:SandboxAdmission:AbandonedQueueSeconds` | number | How long a queued admission may go unclaimed before reconciliation cancels it. |
| `Orchestration:SandboxExecution:Enabled` | boolean | Routes scheduled jobs through the hardened Docker provider. |
| `Orchestration:SandboxExecution:Image` | string | Full OCI image reference ending in `@sha256:...`; tags alone are refused. |
| `Orchestration:SandboxExecution:Runtime` | string | Registered `runsc`, containerd-runsc, or Kata runtime. `runc`/`crun` are never Hardened. |
| `Orchestration:SandboxExecution:WorkspaceRoot` | path | Single-use assignment roots. Must be writable by the Orchestrator and never shared with another worker. |
| `Orchestration:SandboxExecution:Profiles:{name}:MaxDurationSeconds` | number | Per-attempt wall-clock ceiling. |
| `Orchestration:SandboxExecution:Profiles:{name}:MaxMemoryBytes` | integer | Hard memory and memory+swap ceiling. A `Hardened` or `Dedicated` profile needs at least `268435456` (256 MB); startup refuses a smaller value. |
| `Orchestration:SandboxExecution:Profiles:{name}:MaxCpuCores` | number | CPU cores the attempt may consume per wall-clock second. Required; an unbounded workload starves co-tenants. |

> [!NOTE]
> See [SaaS Tenant Isolation Architecture](../../../architecture/saas-tenant-isolation.md) for the full sandbox profile and tenant entitlement model.

### Which jobs the sandbox can run

The sandbox receives only the job's own body. No host script folder and no bundle store is reachable from inside it. As a result:

- A job whose body is inline statements, such as one saved through the API or the Portal, runs in the sandbox.
- A job created with `CREATE JOB ... SCRIPT '<target>'` does **not**. Its body is `RUN SCRIPT '<target>'`, and the target cannot be reached from inside the sandbox, whether it is a host file, a relative path or a pinned `orch://` bundle. A script that includes another script with `RUN SCRIPT` fails the same way.

Run script jobs on an executor that is not sandboxed. Support for script jobs in the sandbox is tracked in [#294](https://github.com/etl-sql/ETL-SQL/issues/294).

### Sandbox job state

From v0.25.0, scheduled inline jobs that use `WATERMARK`, `GET_JOB_STATE` or `SET_JOB_STATE` require a saved job, a verified execution identity for its tenant and a sandbox worker image with the `etl-sql.sandbox.job-state=1` label. Update the configured image to the new pinned digest before running those jobs. Other jobs can continue using the previous image.

The Orchestrator sends the job's state and revision with the read-only assignment. The worker returns its changes through a private directory that is removed with the assignment workspace. The container needs no database connection to the Orchestrator.

The Orchestrator accepts changes only from the matching successful run. If another writer advanced the revision, the job fails and the newer values stay in place. Check rows already written before retrying. On upgrade, reconcile the first watermark with the destination because older sandbox runs did not save it.

### Sandbox memory

The memory ceiling covers the whole container: the job's data, the engine, the hardened runtime, and
files the job writes to its scratch space. The Orchestrator gives the job's managed memory 75% of the
ceiling, and less in a container under 512 MB so that 128 MB stays free for the rest. A job that needs
more fails with an out-of-memory error.

A job can still reach the container ceiling by other means, such as large scratch files. The container
is then stopped without a result from the engine, and the run is reported as an out-of-memory kill.

### Sandbox CPU and memory metering

Tenant metering takes a sandbox's CPU time and peak memory from the host, not from the engine
inside it. While a sandbox runs, the Orchestrator reads the container's cgroup v2 counters about
once a second (`docker exec <container> cat /sys/fs/cgroup/cpu.stat …`). The counters are
cumulative, so a missed read in the middle of a run loses nothing.

Measuring fails closed. If no read covered the end of a run, the unread time beyond a 5-second grace
period is charged at the profile's limits: `MaxCpuCores` for each unread second, and `MaxMemoryBytes`
as the peak. The job's own outcome does not change. A run shorter than the grace period is charged
only what was read, which may be nothing.

Nothing has to be enabled in Docker, but the host must use **cgroup v2**. Otherwise no read ever
succeeds and every run that lasts more than about 5 seconds is charged at its limits. Check
before enabling sandbox execution:

```bash
docker info --format '{{.CgroupVersion}}'     # must print 2
docker run --rm --entrypoint cat <worker image> /sys/fs/cgroup/cpu.stat   # must print usage_usec
```

Current Linux distributions and Docker Desktop use cgroup v2 by default. Hardened runtimes (gVisor,
Kata) may not show these files inside the sandbox. Check them with the second command, adding
`--runtime <runtime>`.

The `ETL-SQL.Orchestrator` meter reports how measuring is going:

| Metric | Meaning |
| :--- | :--- |
| `etlsql.orchestrator.sandbox.counter_samples{outcome=measured\|failed}` | Counter reads. A few `failed` reads at the end of each run are normal: the container exited mid-read. |
| `etlsql.orchestrator.sandbox.unread_charged` | Attempts charged at their limits because reads stopped. Should stay at 0. |
| `etlsql.orchestrator.sandbox.unread_ms` | Total unread time those attempts were charged for. |

If `unread_charged` rises, check the cgroup version and runtime as above. A non-zero count on a
correctly set up host means a workload blocked the reads (for example by using its whole process
limit) or the host was too slow to answer them. A charged attempt is also logged as a trace warning
naming its container.

---

## Related

- [Configuration Settings Reference](../appsettings-reference.md) — full config hub
- [Engine Configuration](engine-configuration.md) — query execution settings
- [Portal Configuration](portal-configuration.md) — Portal-to-Orchestrator integration keys
- [Job Orchestration](../../orchestration/README.md)
- [Platform Administration](../README.md)
