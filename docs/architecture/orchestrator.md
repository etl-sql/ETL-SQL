# ETL-SQL Orchestrator Architecture & Engineering Reference

**Applies to ETL-SQL 0.25.0**

This document describes the internal mechanics of the `ETL-SQL.Orchestrator` project — the layer responsible for scheduling, executing, tracking, and governing ETL-SQL scripts in both interactive (TUI/IDE) and unattended (background job) contexts. It is the primary reference for engineers who need to understand how scripts move from a `CREATE JOB` statement to a completed run entry in `eng.job_history`.

---

## 1. Architecture Overview

```
┌────────────────────────────────────────────────────────────────────┐
│                      Host layer                                    │
│  ETL-SQL.App (CLI/TUI) ◄────────────────────────────────────────┐  │
│  ETL-SQL-OrchestratorService (background Windows Service/daemon)│  │
└──────────────────────────┬──────────────────────────────────────┘  │
                           │ triggers via                            │
                           ▼                                         │
┌────────────────────────────────────────────────────────────────────┤
│                   ETL-SQL.Orchestrator                             │
│                                                                    │
│  ┌──────────────────────────────────────────────────────────────┐  │
│  │  SchedulerService                                            │  │
│  │  • Polls SQLiteJobHistoryStore every 30 seconds              │  │
│  │  • Finds active jobs whose NextRun ≤ now                     │  │
│  │  • Acquires concurrency slot via JobThrottle                 │  │
│  │  • Delegates to IScriptExecutor                              │  │
│  └──────────────────────────────────────────────────────────────┘  │
│                           │                                        │
│            ┌──────────────┴──────────────────┐                     │
│            ▼                                 ▼                     │
│  ┌──────────────────────┐      ┌─────────────────────────────┐     │
│  │ ScriptExecutorAdapter│      │ ProcessJobExecutor          │     │
│  │ (default / in-proc)  │      │ (optional / out-of-proc)    │     │
│  │                      │      │                             │     │
│  │ wraps                │      │ spawns ETL-SQL.exe run <f>  │     │
│  │ ExecutionSession     |      │ --json as child process     │     │
│  └──────────────────────┘      └─────────────────────────────┘     │
│            │                                                       │
│            ▼                                                       │
│  ┌────────────────────────────────────────────────────────────┐    │
│  │  ExecutionSession                                          │    │
│  │  1. Lex  →  2. Parse  →  3. Lint  →  4. Evaluate           │    │
│  │  Persistent connections & variables across IDE F5 runs     │    │
│  └────────────────────────────────────────────────────────────┘    │
│            │                                                       │
│            ▼                                                       │
│  ┌────────────────────────────────────────────────────────────┐    │
│  │  ETL-SQL.Engine (Evaluator, Handlers, Connectors)          │    │
│  └────────────────────────────────────────────────────────────┘    │
└────────────────────────────────────────────────────────────────────┘

Storage:
  SQLiteJobHistoryStore  →  etlsql.db (Jobs + JobHistory tables)
  ChildProcessTracker    →  logs/child-pids.json (crash recovery)
```

### 1.1 Project dependencies

```
ETL-SQL.Orchestrator
  └── ETL-SQL.Engine
        └── ETL-SQL.Core
              └── ETL-SQL.Data (interfaces)
                  ETL-SQL.Common (ILogger, CliContext)
```

External NuGet packages:
- `Microsoft.Data.Sqlite` 9.x — job history persistence
- `Microsoft.Extensions.DependencyInjection` 10.x — service scope management
- `Microsoft.Extensions.Logging.Abstractions` 10.x — structured logging contracts

### 1.2 Caller identity and object authorization

The HTTP API has two independent trust checks. `X-Orchestrator-Key` authenticates the calling Portal instance. `X-Orchestrator-Identity` is a short-lived HMAC-SHA256 assertion issued by that Portal after local or OIDC authentication; it carries the stable user/service principal, roles, and Portal group IDs. The Orchestrator validates issuer, audience, lifetime, and signature and never treats a caller-name header as identity.

`JOB`, `SCHEDULE`, `NOTIFICATION`, and published bundles use durable owner fields plus `OrchestratorObjectAcls`. Grants target users, groups, or service accounts and form the hierarchy `READ < EXECUTE < OVERRIDE < MANAGE`. The separate `OVERRIDE` capability is deliberate: permission to run the stored job does not imply permission to replace variables and widen its data scope.

Authorization is enforced twice: minimal-API endpoints filter reads and protect mutations, while engine catalog statement handlers resolve `IOrchestratorObjectAuthorizer` from the execution host. Ad-hoc scripts receive only the cryptographically verified `ExecutionIdentity`, so submitting `CREATE OR ALTER` cannot bypass shared-name ownership. Solo/local hosts that do not register an authorizer retain script-first local administration semantics.

### 1.3 Ad-hoc report completion

An ad-hoc job submitted with `IsReport=true` stays `Running` while its report manifest and snapshot
are prepared. The status endpoint publishes terminal status and its manifest/error payload through
the same state lock after output preparation and execution-scope disposal. A successful `Completed`
report has its manifest ready; preparation failures produce `Failed`. Cancellation remains terminal
and prevents a later completion from publishing output.

In-process runs build the manifest from `ScriptExecutorAdapter.LastEvaluator`. With process spawning,
report requests use a one-shot worker even when warm runners are enabled. The parent passes an
inherited pipe handle through the worker input. The worker returns the manifest and shared connection
aliases in a single length-prefixed JSON frame (64 MiB maximum) on that pipe. A missing, truncated
or oversized result fails the request. The service never retries it in process. The status endpoint
continues to require its API key and caller authorization.

---

## 2. Session Lifecycle — `ExecutionSession`

`ExecutionSession` is the central coordination object for interactive script execution.  It is used by both the TUI (Terminal IDE) and the CLI host. Its defining feature is **state persistence across runs**: connections created in one F5 execution survive into the next, exactly as a user would expect from a REPL.

### 2.1 Lifecycle phases

```
┌─────────────────────────────────────────────────────────────────┐
│  ExecutionSession lifetime (matches TUI window session)         │
│                                                                 │
│  ctor(serviceProvider, CliContext, ILogger)                     │
│    → creates _persistentConnections (ConcurrentDictionary)      │
│    → creates _persistentVariables (VariableScopeManager)        │
│                                                                 │
│  ─────────────────────────────────────────────────────────      │
│  First F5 execution:                                            │
│   ExecuteAsync(source)                                          │
│     Phase 1 — Lex                                               │
│       Lexer.Tokenize(source) → List<Token>                      │
│     Phase 2 — Parse                                             │
│       Parser.Parse(tokens, source) → Script AST                 │
│       Script.Diagnostics populated with parse errors            │
│       ← ABORT if any Severity == Error                          │
│     Phase 3 — Lint                                              │
│       LinterFactory.CreateWithAllRules().AnalyzeAsync(script)   │
│       ← ABORT if any LintSeverity == Error                      │
│     Phase 4 — Evaluate                                          │
│       Evaluator injected with _persistentConnections +          │
│         _persistentVariables                                    │
│       evaluator.Evaluate(script, cancellationToken)             │
│     → ExecutionResult populated & returned                      │
│                                                                 │
│  Subsequent F5 runs reuse the same session:                     │
│    _persistentConnections → connections from run N available    │
│    _persistentVariables   → variables from run N available      │
│                                                                 │
│  ─────────────────────────────────────────────────────────      │
│  Session end (TUI exit / IDE close):                            │
│   DisposeAsync()                                                │
│    → disposes _lastEvaluator (closes any open reader/writer)    │
│    → disposes all _persistentConnections (releases ADO.NET      │
│        connection pool slots, closes file handles)              │
└─────────────────────────────────────────────────────────────────┘
```

### 2.2 `ExecutionResult` structure

`ExecutionSession.ExecuteAsync` returns an `ExecutionResult` containing:

| Field | Type | Description |
|---|---|---|
| `Success` | `bool` | `true` only if all phases passed without error |
| `Diagnostics` | `List<Diagnostic>` | Parse errors and warnings |
| `LintResults` | `List<LintResult>` | Lint findings from all rules |
| `ResultsTables` | `List<DataTable>` | Result sets emitted by `SELECT` statements |
| `ExecutionTree` | `ExecutionTree` | Node tree of every statement's status and timing |
| `Messages` | `List<string>` | `PRINT` output and informational messages |
| `RowsProcessed` | `long` | Aggregate row count across all DML operations |
| `ActiveConnections` | `Dictionary<string, IDataSource>` | Live connection snapshot for IDE autocomplete |
| `ExecutionTimeMs` | `long` | Wall-clock time for the entire `ExecuteAsync` call |

### 2.3 Security override flags

Zero-Trust security guardrails can be overridden using session-scoped `SET` statements. These overrides are only authorized if the executing script's path is located within an approved safe zone:

| Statement override | Effect |
|---|---|
| `SET ALLOW_FILE_TYPE_ACCESS = ON` | Allows non-standard file extensions in `FLATFILE` connectors |
| `SET ALLOW_FILE_TYPE_ACCESS = '.ext'` | Whitelists a specific file extension for the session |
| `SET ALLOW_FILE_OPERATIONS = n` | Overrides the runaway file-operation count limit (default 100) |
| `SET ALLOW_RECURSIVE_LAYERS = n` | Limits directory traversal. Increases require approved safe zones for the script and local directory. |

> [!CAUTION]
> These overrides bypass safety boundaries. They must only be used in scripts stored in `ApprovedSafeZones`. See `SecurityService.cs` for zone management.

### 2.4 Live execution tree callback

The TUI uses the `OnTreeNodeAdded` callback to update the execution tree panel in real time:

```csharp
session.OnTreeNodeAdded = nodeName => treePanel.AddNode(nodeName);
```

This is wired before the first `ExecuteAsync` call and invoked each time the `Evaluator` appends a new node to its `ExecutionTree`.

---

## 3. Job Scheduling — `SchedulerService`

`SchedulerService` runs a continuous background loop that drives all `CREATE JOB` definitions registered at the engine layer.

### 3.1 Scheduler loop

```
SchedulerService.Start()
  └── Task.Run(RunAsync(CancellationToken))

RunAsync():
  1. store.InitializeAsync()          — creates Jobs + JobHistory tables if absent
  2. LOOP every 30 seconds:
       a. store.GetActiveJobsAsync()  — SELECT * FROM Jobs WHERE IsEnabled = 1
       b. For each job where NextRun ≤ DateTime.Now:
            ExecuteJobAsync(job)
       c. Task.Delay(30s, ct)         — cooperative cancellable sleep

SchedulerService.Stop()
  ├── _cts.Cancel()                   — cancels the delay; loop exits cleanly
  └── wait for queued executions     — includes final history, schedule and throttle writes
```

`StopAsync` uses a shared five-second budget for the polling loop and queued scheduled, manual and
resumed executions. Caller cancellation propagates; expiry logs that jobs may still be finishing.
The synchronous `Stop` uses the same shutdown path. A throttle slot implements `IAsyncDisposable`
as well as `IDisposable`; the scheduler awaits disposal to stop its heartbeat and release the
database slot before its execution task finishes.

### 3.2 Job execution flow

```
ExecuteJobAsync(job):
  0. capacityMonitor.Capture()
       → overloaded node = skip this cycle without claiming the lease

  1. store.TryAcquireJobLeaseAsync(job.Name, ownerId, leaseDuration)
       → single atomic UPDATE: claim succeeds only if the lease is free or expired
       → not acquired = another scheduler instance owns this occurrence → skip
       → a heartbeat task renews the lease at leaseDuration/3 for the whole run;
         losing the lease cancels the run; the lease is released after completion

  2. store.LogJobStartAsync(job.Name)
       → INSERT INTO JobHistory (JobName, StartTime, Status='RUNNING')
       → returns historyId (autoincrement primary key)

  3. throttle.AcquireAsync(job.Name)
       → waits on SemaphoreSlim if MaxConcurrentJobs cap is reached
       → returns IDisposable slot (auto-releases on dispose)

  4. serviceProvider.CreateScope()
       → creates DI child scope for full resource isolation

  5. scope.GetRequiredService<IScriptExecutor>()
       → resolves ScriptExecutorAdapter (default) or ProcessJobExecutor
          depending on ProcessJobExecutorOptions.UseProcessSpawning

  6. executor.ExecuteTextAsync(job.Script)
       → ScriptExecutionResult { Success, RowsProcessed, ErrorMessage }

  7. store.LogJobEndAsync(historyId, status, errorMessage, rowsProcessed)
       → UPDATE JobHistory SET EndTime, Status, ErrorMessage, RowsProcessed

  8. store.UpdateJobLastRunAsync(job.Name, now, nextRun)
       → CalculateNextRun(job) based on Interval + Unit + AtTime
       → UPDATE Jobs SET LastRun, NextRun

  9. quarantine policy
       → if the most recent Scheduler:QuarantineFailureThreshold history rows are failures,
         disable the job and write a QUARANTINED history row
```

### 3.3 `NextRun` calculation

| `Unit` | Calculation |
|-------|-------------|
| `SECOND` | `now + Interval seconds` |
| `MINUTE` | `now + Interval minutes` |
| `HOUR` | `now + Interval hours` |
| `DAY` | `now + Interval days`, then snapped to `AtTime` if specified |
| *(unrecognized)* | `now + 1 hour` (safe fallback) |

When `AtTime` is set (e.g., `'22:00'`) and `Unit = DAY`, the next run is calculated as midnight of the next day + the AtTime offset, ensuring daily jobs always fire at the correct wall-clock time even if the previous run ended late.

### 3.4 Execution lease (duplicate-run prevention)

Every run — scheduled or manually triggered — first claims a per-job lease stored in the `Jobs` row (`LeaseOwner`, `LeaseExpiresAt`, UTC ISO-8601). The claim is one atomic `UPDATE ... WHERE` lease-free-or-expired, riding the configured relational job store's write guarantees, so **two scheduler processes sharing one job DB produce exactly one execution per due occurrence**. The owner id is `machine:pid:guid`, unique per process start. A heartbeat renews the lease at one-third of `Scheduler:JobLeaseSeconds` (default 600s; floor 30s); if renewal fails because the lease expired and was reclaimed, the run cancels itself rather than risk a duplicate. A lease abandoned by a crash self-heals at expiry and the occurrence reruns — at-least-once semantics. For multi-node HA posture and failure certification, see [HA Topology Failure Certification](decisions/ha-topology-failure-certification.md).

### 3.5 Node capacity and quarantine

`NodeHeartbeatService` writes CPU and memory capacity metadata into the shared `Nodes.Metadata`
JSON on every heartbeat: process working set, GC heap bytes, available memory, memory load percent,
process CPU percent, processor count, and `IsOverloaded`. The scheduler uses the same
`INodeCapacityMonitor` locally before it claims a job lease. If the node is overloaded, it skips
the claim for that cycle so another healthy node can acquire the work.

A manual trigger or checkpoint resume has no later cycle and no peer: it exists only in the request
that asked for it. An overloaded node therefore refuses it with `503` and `Retry-After` instead of
accepting it. Once a trigger is accepted it runs even if a later sample shows the node overloaded.

Process CPU percent is a rate over the time since the previous sample. A sample taken less than
half a second after the last one reports the previous reading: processor time is accounted in
clock ticks, so a shorter window reads a couple of busy threads as every core saturated.

Concurrent `NodeHeartbeatService.StopAsync` calls share one shutdown task. Each caller waits for
the heartbeat loop and the same node deregistration write before the host's store is disposed.

After each execution cycle, `SchedulerService` reads the latest history rows for the job. If the
latest `Scheduler:QuarantineFailureThreshold` rows are all failures, the scheduler saves the job as
disabled and appends a `QUARANTINED` history row. Set `Scheduler:QuarantineFailureThreshold` to `0`
to disable automatic quarantine; the default is `5`.

### 3.6 Concurrency metrics

```csharp
JobThrottleMetrics metrics = schedulerService.GetMetrics();
// metrics.ActiveJobs    — currently executing jobs
// metrics.QueuedJobs    — waiting for a slot
// metrics.MaxJobs       — configured cap (0 = auto)
// metrics.AvailableSlots — remaining semaphore count
```

### 3.7 Scheduled-job activity projection

`GET /api/scheduled-jobs/activity` reads current jobs and their outcome history from the shared
relational store in one query. The Portal relays it at `GET /api/orchestrator/jobs/activity` with
the signed caller assertion. The Portal's four metric chips use this projection for both counts
and filtered table membership.

- `RunState` is stored on the job row. The scheduler records `Queued` before waiting for a throttle
  slot and `Running` after acquiring it. It records `Idle` between attempts and on lease release.
  Lease claim resets the state to `Idle`; retry backoff does not count as queued or active.
- State writes require the current owner, fence token, and unexpired lease. A refused or failed
  state write before execution cancels that cycle. A cleanup write failure preserves completed
  execution outcomes and cannot replay external writes. Expired leases project as `Idle`.
- Completed-today membership requires a `SUCCESS` history outcome. Failed-today membership
  requires `FAILURE` or `BLOCKED`. Both use the history end instant in the inclusive range from
  UTC midnight through `AsOfUtc`. Stored offsets are converted to UTC; timestamps without an
  offset are interpreted as UTC. Future outcomes are excluded.
- Counts identify distinct current jobs. Retries do not multiply counts, and a job with both
  outcomes can belong to both chips. Matching by immutable `JobId` prevents a recreated name
  from inheriting the old job's outcomes. Ad-hoc jobs are outside this scheduled-job projection.
- The store applies the tenant predicate. Object-read authorization then runs before counts,
  filtering, or pagination. An administrator still reads only the request tenant. An unreadable
  job contributes neither a row nor a count.
- Counts cover all readable jobs, independent of search, enabled status, or selected chip.
  `Total` covers the filtered result before pagination. Ordering is case-insensitive job name,
  then immutable ID. `Limit` is 1–1000 and `Offset` is nonnegative; a page beyond the result is empty.
- Invalid queries return 400. Unavailable or invalid stored evidence returns 503, never invented
  zero counts. Cancellation propagates through the store and proxy.

The response contract is `ScheduledJobActivityPage` in `IScheduledJobActivityStore.cs`. Its
browser declaration is generated from that C# type, including the string-valued run-state enum.

Portal's strict TypeScript activity loader validates the response and pagination metadata. The view
controller preserves the selected chip across refresh, resets pagination when criteria change, and
keeps search and enabled-status criteria when clearing a chip. Counts remain independent of those
criteria. Superseded requests are cancelled and cannot overwrite the latest page.

The activity coordinator loads the complete readable catalog in pages of 1,000 for timeline and
deep-link use. Table pages retain server pagination. Activity refresh continues after a failed health
request. Unavailable activity clears stale rows and counts; successful polling restores the table
and catalog. Background refresh keeps the current table visible while loading and restores keyboard
focus to the same job action after
rendering. Page disposal aborts pending loads and removes controller listeners.

---

### 3.8 Revision runs and runs addressed by ID

A job can act as a grantable run slot. A caller with `EXECUTE` on it submits script text for one
run, then follows or cancels that run by its history ID. Portal Studio uses this to run a saved
catalog pipeline ([Portal routes](portal.md#studio-pipeline-runs)).

| Method | Path | Requires | Description |
| :--- | :--- | :--- | :--- |
| POST | `/api/scheduled-jobs/{name}/runs` | `EXECUTE` on a run slot (`PIPELINE:<id>`) | Run the submitted `ScriptText` once through the job. `202` returns `RunId`, `JobName` and `ScriptHash` |
| GET | `/api/job-runs/{historyId}` | `READ` on the job | Status, error, rows and up to 200 normalized statements of that run |
| POST | `/api/job-runs/{historyId}/cancel` | `MANAGE`, or `EXECUTE` and being the submitter | Signal that run to stop. `202` is an accepted request, not an outcome |

`SchedulerService.RunRevisionAsync` reuses the scheduled path: the start guard, capacity check,
execution lease, throttle, history and metering. It differs from a trigger in these ways:

- The stored job definition is never changed. The submitted text runs; the stored script stays.
- The hash recorded on the run is the hash of the submitted text. The stored hash policy is skipped.
- The run is never retried and does not count toward quarantine.
- It neither consumes a scheduled occurrence nor re-arms `NextRun`.
- It runs under the submitting caller's `ExecutionIdentity`.
- Only a run slot, a job named `PIPELINE:<id>`, accepts submitted text. Any other name answers
  `403 not_a_run_slot` before the job is looked up, so `EXECUTE` on an operator's hash-pinned job
  still means "start the pinned script".
- Saved job state decides which rows later runs load, so `EXECUTE` alone does not reach it with own text. The run may
  use it if the caller holds `MANAGE` on the job, or if the text is exactly the script that the job stores. Otherwise
  `WATERMARK`, `GET_JOB_STATE`, `SET_JOB_STATE` and `eng.job_state` fail the run. The decision is made at submission
  and travels with the job ID to the engine, also in one-shot and warm workers. Sandbox runs have no saved state.
- On a node that executes jobs in the sandbox, the request carries the caller's identity in a
  read-only envelope ([design](decisions/studio-sandbox-submitter-identity.md)). A sandbox executor
  that does not advertise identity support refuses with `501 sandbox_identity_unsupported`, since
  the text would otherwise run past the submitter's row-level security.

`ProvisionIfMissing` creates the slot when the caller passes
`OrchestratorObjectAuthorizationService.CanCreate`. The slot is an enabled job with no schedule and
`NextRun` parked at `SchedulerService.ManualOnlyNextRun`. It cannot be a disabled job: the execution
lease refuses one, and disabling the job is how an operator stops it being run at all.

Cancel by run ID records `CANCELLED`. The older `POST /api/scheduled-jobs/{name}/kill` still
records `FAILURE` with a cancellation message when this node runs the job. Who submitted a run is
held in memory on the node running it, so after a restart, or through another node, only `MANAGE`
can cancel it.

A cancel can land on any node behind the load balancer. When this node does not run the job, it
records the request in the shared `job_run_cancel_requests` table and answers `202 Accepted`. Each
node polls that table for the runs it holds every `Scheduler:CancelPollSeconds` (default 5, range
1–300), stops a requested run, and records it as `CANCELLED`. The row is deleted when the run ends;
an unmatched request is pruned after a day. `409 not_running_here` remains only for a store that
cannot record the request.

Refusals return `{ Code, Error }`: `not_a_run_slot`, `sandbox_identity_unsupported`,
`job_not_provisioned`, `run_grant_denied`, `already_running`,
`node_overloaded`, `not_started`, `cancel_denied`, `run_already_finished`, `not_running_here`,
`schedule_grant_denied`, `invalid_schedule`, `job_changed`.

**Scheduling a revision.** `PUT /api/scheduled-jobs/{name}/revision-schedule` takes `ScriptText`,
`Cron` and an optional `TimeZone`. It needs `MANAGE` on the job, because it changes what runs
unattended. It pins the text as the job's stored script with hash policy `Block`, creates or updates
one schedule named after the job, and attaches it armed at the next occurrence. `GET` on the same
path returns the cadence, next and last run, and the pinned hash; `DELETE` detaches and drops the
schedule and parks `NextRun` again, so the job cannot fall back to its interval.

`SchedulerService` takes an optional `TimeProvider`. It decides when a schedule link is due and
where a link is armed next. Leases, history timestamps and the legacy interval path stay on the
system clock.

## 4. Concurrency — `JobThrottle`

`JobThrottle` enforces a configurable cap on concurrently executing jobs using a `SemaphoreSlim`. Jobs that exceed the cap are **queued**, not rejected.

### 4.1 Slot lifecycle

```
throttle.AcquireAsync(jobName):
  1. Interlocked.Increment(_queuedJobs)
  2. await _semaphore.WaitAsync(ct)      — blocks here if cap reached
  3. Interlocked.Decrement(_queuedJobs)
  4. Interlocked.Increment(_activeJobs)
  5. returns Slot (IDisposable)

Slot.Dispose():
  1. Interlocked.Decrement(_activeJobs)
  2. _semaphore.Release()                — unblocks next waiting AcquireAsync
```

### 4.2 Configuration

`JobThrottle` is configured via `JobThrottleOptions`, bound from `appsettings.json`:

```json
{
  "Jobs": {
    "MaxConcurrentJobs": 4
  }
}
```

When `MaxConcurrentJobs` is `0` (the default), the cap auto-sizes to `Math.Max(1, ProcessorCount / 2)`.

---

## 5. Script Execution Adapters

The scheduler dispatches through the `IScriptExecutor` interface, allowing two concrete strategies:

```csharp
public interface IScriptExecutor
{
    Task<ScriptExecutionResult> ExecuteTextAsync(string scriptText,
        CancellationToken cancellationToken = default);
}

public record ScriptExecutionResult(bool Success, long RowsProcessed, string? ErrorMessage);
```

### 5.1 `ScriptExecutorAdapter` — in-process (default)

Used when `ProcessJobExecutorOptions.UseProcessSpawning = false` (the default).

```
ScriptExecutorAdapter.ExecuteTextAsync(script):
  0. refuses the run unless the host is a verified single trust domain for its partition
  1. new ExecutionSession(serviceProvider, cliContext, logger)
  2. session.ExecuteAsync(script) → ExecutionResult
  3. maps to ScriptExecutionResult:
       Success      = result.Success
       RowsProcessed = result.RowsProcessed
       ErrorMessage  = joined Diagnostics if !Success
```

**Characteristics:** lowest overhead; shares the orchestrator process heap; connections and engine state are isolated per DI scope.

**Eligibility:** a run inside the service shares the service's memory, configuration and credentials, so it is
allowed only for trusted local use. Every run is checked when it starts: the host must be declared one
trusted domain (`Execution:TrustDomain=SingleTrusted`), verified for that run's tenant partition (see
[Entries without an access list in scheduled jobs](../administration/platform/governance.md#entries-without-an-access-list-in-scheduled-jobs)).
Otherwise the run fails without starting. The check is in the adapter itself, so every host that
selects it (the Orchestrator service, the Portal without a remote Orchestrator, the TUI) is covered.

### 5.2 `ProcessJobExecutor` — out-of-process (optional)

Used when `ProcessJobExecutorOptions.UseProcessSpawning = true`.

```
ProcessJobExecutor.ExecuteTextAsync(script):
  1. Write script to a temp .etlsql file in %TEMP%
  2. Spawn: ETL-SQL.exe run "<tempfile>" --json
  3. Capture stdout + stderr asynchronously
  4. Enforce per-job timeout (default 3600 seconds)
     → on timeout: Process.Kill(entireProcessTree: true)
  5. Parse JSON envelope from last line of stdout:
       { "success": bool, "rowsProcessed": long, "error": string }
  6. Fallback to exit code 0/non-zero if no JSON found
  7. Delete temp file (best-effort)
```

**Characteristics:** full memory isolation; orphaned child processes are tracked by `ChildProcessTracker` and killed on Orchestrator restart; supports jobs compiled against a different engine version.

### 5.3 What a hosted worker asks its parent

A hosted worker has no orchestration store. It asks its parent over a service channel instead, one request at a time.
No production path starts such a worker yet.

| Requests | Worker side | What the parent decides |
|---|---|---|
| Create, alter, drop, enable, disable and start jobs | `IJobLifecycle` | Permission, owner and tenant, by the same rules as a local statement |
| Read jobs, runs, job state and data-quality records | `IJobHistoryStore` | Tenant. A job's options and people are not sent |
| Read published bundles | `IBundleStore` | Tenant, and one newest version for the whole run |
| Save and read lineage | `ILineageCatalogStore` | Tenant, and the job, script and time that saved lineage is filed under |
| Compare with earlier runs; keep alert memory and quarantine records | `IJobMetricsProvider` | Tenant. A run changes only its own job's records |
| Look up a shared connection | `IConnectionCatalogProvider` | The entry's access list, and whether the host admits entries without one. The answer holds references to secrets, not their values, and not who else may use the entry |
| Get a secret | `ISecretProvider` | Whether a shared connection that the run has looked up refers to it and is still open to the run. This is checked for every request. An administrator's run may ask for any secret |

The parent uses the identity it admitted the run for. A request that names a tenant, or has any other field it should not
have, is refused. A run starts only with an identity: the job's owner, or the submitter of a submitted revision. A job
without an owner is refused, whoever starts it, until an administrator assigns one (`admin orchestrator set-owner` or
`adopt`). A host that has no owners, and is verified as one trusted domain, can name one service principal for such jobs
in `Execution:OwnerlessJobIdentity`, for example `service:jobs`. It never is an administrator.

Secret values are not kept in the parent's record of requests. Host metrics, `KILL JOB`, schedules, notifications and Portal subscriptions are refused in such a worker.

`ColdJobDispatcher` starts a job in such a worker. No command, schedule or endpoint uses it yet. For each start it:

1. holds the job's lease, and renews it until the run ends;
2. admits the job's stored script, and refuses the start if the job is edited meanwhile;
3. reads the scripts that it includes once, and refuses the start if one cannot be read. The worker runs those texts and no others;
4. decides the identity, as above;
5. writes the script and the identity into a protected folder for the attempt, and launches one worker once;
6. records the result and the new job state together, or holds the job if a failed run may have had an effect;
7. deletes the script and the identity when the worker has ended. The run's audit stays until it is imported.

A start that is refused after step 2 leaves a closed attempt with the reason. If no worker was reached, the start is
tried again while the job's `MaxRetries` lasts. After a host stop, the next due start continues an interrupted one. The job's own
`TimeoutSeconds` limits the run. An operator's cancellation is recorded first and then stops the worker.

A report job has an empty script, and a worker's assignment cannot carry one. Such a job is refused and not tried again.

A script that belongs to no job runs the same way as its caller, but only once: a start that reached no worker is not tried
again. It has no job state, and cannot write alert memory or quarantine records. If it fails after it may have had an
effect, only that run is held.

A held job does not run again until an operator has said how the held run ended, every worker of that run is known to be
gone, and the job is released. `HoldOperations` does this within the operator's own tenant. It needs the permission
`dispatch.reconcile`. Vouching that a worker is gone needs `dispatch.reconcile.attest` as well, and is refused while the
host sees the worker or the run still holds its lease. Each change keeps the operator's name and reason, and is a security
event. No command or endpoint offers it yet.

### 5.4 Choosing between adapters

| Scenario | Recommended adapter |
|---|---|
| Single-server deployment, normal jobs | `ScriptExecutorAdapter` (default) |
| Jobs that may exhaust memory or leak handles | `ProcessJobExecutor` |
| Multi-version engine support | `ProcessJobExecutor` |
| Local development / testing | `ScriptExecutorAdapter` |

---

## 6. Job History Store — `SQLiteJobHistoryStore`

`SQLiteJobHistoryStore` implements `IJobHistoryStore` using a local SQLite database (`etlsql.db` by default).

### 6.1 Schema

```sql
CREATE TABLE IF NOT EXISTS Jobs (
    Name               TEXT PRIMARY KEY,
    Script             TEXT NOT NULL,
    Interval           INTEGER NOT NULL,    -- numeric magnitude
    Unit               TEXT NOT NULL,       -- 'SECOND'|'MINUTE'|'HOUR'|'DAY'
    AtTime             TEXT,                -- optional wall-clock anchor, e.g. '22:00'
    LastRun            TEXT,                -- ISO-8601 or NULL
    NextRun            TEXT,                -- ISO-8601 or NULL (NULL = run immediately)
    IsEnabled          INTEGER NOT NULL DEFAULT 1,
    MaxRetries         INTEGER NOT NULL DEFAULT 0,
    RetryDelaySeconds  INTEGER NOT NULL DEFAULT 30,
    ScriptHash         TEXT,                -- 'sha256:<hex>' of Script bytes at CREATE JOB time
    HashPolicy         TEXT NOT NULL DEFAULT 'Warn',  -- 'Warn'|'Block'
    LeaseOwner         TEXT,                -- execution lease holder ('machine:pid:guid') or NULL
    LeaseExpiresAt     TEXT                 -- UTC ISO-8601 lease expiry; reclaimable when past
);

CREATE TABLE IF NOT EXISTS JobHistory (
    Id                  INTEGER PRIMARY KEY AUTOINCREMENT,
    JobName             TEXT NOT NULL,
    StartTime           TEXT NOT NULL,   -- ISO-8601
    EndTime             TEXT,            -- NULL while RUNNING
    Status              TEXT NOT NULL,   -- 'RUNNING'|'SUCCESS'|'FAILURE'|'BLOCKED'
    ErrorMessage        TEXT,
    RowsProcessed       INTEGER DEFAULT 0,
    PeakMemoryBytes     INTEGER DEFAULT 0,
    CpuTimeSeconds      REAL DEFAULT 0,
    ScriptHashAtRunTime TEXT,            -- hash computed at execution time
    HashMatched         INTEGER          -- 1=match, 0=mismatch, NULL=no pinned hash
);
```

### 6.2 `IJobHistoryStore` interface

```csharp
public interface IJobHistoryStore
{
    Task InitializeAsync();
    Task SaveJobAsync(JobDefinition job);
    Task<JobDefinition?> GetJobAsync(string name);
    Task<IEnumerable<JobDefinition>> GetActiveJobsAsync();
    Task<IEnumerable<JobDefinition>> GetAllJobsAsync();
    Task DeleteJobAsync(string name);
    Task UpdateJobLastRunAsync(string name, DateTime lastRun, DateTime? nextRun);
    Task<bool> TryAcquireJobLeaseAsync(string jobName, string owner, TimeSpan duration);
    Task<bool> TryRenewJobLeaseAsync(string jobName, string owner, TimeSpan duration);
    Task ReleaseJobLeaseAsync(string jobName, string owner);
    Task<long> LogJobStartAsync(string jobName);
    Task LogJobEndAsync(long entryId, string status, string? errorMessage = null,
        long rowsProcessed = 0, long peakMemoryBytes = 0, double cpuTimeSeconds = 0,
        string? scriptHashAtRunTime = null, bool? hashMatched = null);
    Task<IEnumerable<JobHistoryEntry>> GetHistoryAsync(string? jobName = null, int limit = 100);
}
```

`JobDefinition` and `JobHistoryEntry` are positional record types defined in `ETL-SQL.Core/Data/IJobHistoryStore.cs`.

`JobDefinition` carries two hash-pinning fields: `ScriptHash` (stored at `CREATE JOB` time as `"sha256:<hex>"`) and `HashPolicy` (`"Warn"` or `"Block"`). `JobHistoryEntry` carries `ScriptHashAtRunTime` and `HashMatched` so every execution is auditable regardless of whether the hash matched.

### 6.3 Script hash integrity

When a job is created via `CREATE JOB`, `CreateJobStatementHandler` computes a SHA-256 hash of the script text and stores it as `ScriptHash` in the `Jobs` table. At execution time, `SchedulerService.ExecuteJobAsync` recomputes the hash and compares it:

- **Match**: execution proceeds; `HashMatched = 1` is recorded in `JobHistory`.
- **Mismatch + `HashPolicy = 'Warn'`** (default): a warning is logged and execution continues; `HashMatched = 0` is recorded.
- **Mismatch + `HashPolicy = 'Block'`**: a `BLOCKED` history entry is written and the job is skipped for this run cycle.

The default policy is controlled by `Engine:ScriptHashPolicy` in `appsettings.json` and may be overridden per-session with:

```sql
SET SCRIPT_HASH_POLICY = 'Block';
```

This guards against out-of-band modifications to the `Script` column in `etlsql.db` (e.g., direct SQLite edits). It does not provide cryptographic key management or signing — the hash is advisory, not a trust anchor.

### 6.4 Engine integration

`CREATE JOB` and `DROP JOB` statements in `ETL-SQL.Engine` call `IJobHistoryStore` directly through the `IExecutionContext`. `eng.jobs` and `eng.job_history` read from the same store. This means the engine language layer and the Orchestrator share the same SQLite database and the same `IJobHistoryStore` abstraction — there is no separate API or message bus between them.

---

## 7. Channel API — `IJobChannel`

The `IJobChannel` interface provides a transport-agnostic way to submit ad-hoc scripts for immediate execution (i.e., not via the scheduler). Two implementations exist:

### 7.1 `InProcessJobChannel`

Used for local development or when the Orchestrator Service is not running as a separate process. Jobs execute directly via `IScriptExecutor` in the current process.

```
InProcessJobChannel.SubmitJobAsync(request):
  1. Generates a short job ID (8-char hex)
  2. Stores a JobEntry { Status=Queued, CancellationTokenSource }
  3. Fires-and-forgets RunJobAsync() on a background task
  4. Returns jobId immediately

RunJobAsync():
  entry.Status = Running
  result = await executor.ExecuteTextAsync(scriptText, ct)
  entry.Status = Completed | Failed | Cancelled
  entry.RowsProcessed, ErrorMessage captured
```

### 7.2 `HttpJobChannelClient`

Used in production when ETL-SQL-OrchestratorService runs as a separate process or on a different host. Sends requests to the Orchestrator's REST API. See `Channels/HttpJobChannelClient.cs` for the endpoint contract.

### 7.3 Status model

```
JobRunStatus:  Queued → Running → Completed
                                → Failed
                                → Cancelled
```

---

## 8. Child Process Safety — `ChildProcessTracker`

When `ProcessJobExecutor` is in use, `ChildProcessTracker` ensures that no orphaned child processes survive an Orchestrator crash.

### 8.1 Normal operation

```
ProcessJobExecutor spawns process (PID = N):
  tracker.Register(N, scriptPath)
    → _active[N] = scriptPath
    → Persist() — writes logs/child-pids.json

Process exits normally:
  tracker.Unregister(N)
    → _active.TryRemove(N)
    → Persist()
```

### 8.2 Crash recovery

```
Orchestrator restarts:
  tracker.CleanupOrphans()
    → reads logs/child-pids.json
    → for each recorded PID:
         if process still alive → Process.Kill(entireProcessTree: true)
    → deletes child-pids.json
```

The PID file uses JSON format and is written atomically via `File.WriteAllText` after every register/unregister operation. If the PID file cannot be written (e.g., permissions), a warning is logged but execution continues — the tracker degrades gracefully.

---

## 9. `RUN SCRIPT` Nesting

`RUN SCRIPT` is handled at the **engine** layer (`RunScriptStatementHandler`) rather than the Orchestrator. It runs the sub-script **in-process**, within the same `Evaluator` context, using a new variable scope pushed onto the scope stack.

```
RUN SCRIPT 'C:\ETL\Transforms\normalize.etlsql' WITH (@region = @region_var);

1. Resolve @region_var value in calling scope
2. Lex + Parse normalize.etlsql
3. context.PushScope(localVars, metadata)
4. context.Evaluate(subscript)         ← recursive evaluator call
5. On completion:
     a. Map back parameter variables by identifier reference
     b. Map back any variables declared DECLARE @x ... OUTPUT
     c. context.PopScope()
```

**Recursion limit:** The evaluator enforces `MaxRecursiveDepth` (default 5). Scripts that call themselves (directly or transitively) beyond this depth receive a `SecurityException`. `SET ALLOW_RECURSIVE_LAYERS` applies only to directory traversal.

**Scope isolation:** Variables declared inside the sub-script (without explicit `OUTPUT`) are invisible to the caller after it returns. Only parameters and explicitly `OUTPUT`-marked variables are returned.

### 9.1 Published Bundle VFS

`RUN SCRIPT` also resolves Orchestrator virtual paths:

```sql
RUN SCRIPT 'orch://finance-load@3/main.etlsql';
```

The VFS is backed by SQLite lockbox tables:

| Table | Purpose |
|---|---|
| `BundleVersions` | One row per immutable bundle version, including entry path, content hash, publish metadata, and encryption metadata |
| `BundleFiles` | Script/config file content for each bundle version, keyed by normalized virtual path |
| `BundleDependencies` | Literal `RUN SCRIPT` dependency edges discovered during publish |

Relative `RUN SCRIPT` calls inside an `orch://` script resolve within the same bundle version. Unversioned `orch://bundle/path` resolves to the latest version for manual runs. `CREATE JOB` and `ALTER JOB` pin unversioned paths to the current latest version before storing the job definition.

Dynamic `RUN SCRIPT` expressions cannot be published because the dependency graph cannot be sealed. They fail during `PUBLISH BUNDLE` or `VALIDATE BUNDLE` and must use live file mode.

Publish-time passwords are used only to unwrap existing `ENC:` values. Published copies remove `USE PASSWORD` statements and store secrets re-encrypted for the Orchestrator lockbox.

---

## 10. `PARALLEL` Block Scheduling

`PARALLEL` is also handled at the **engine** layer (`ParallelStatementHandler`). Each branch gets a **forked** execution context and runs as a concurrent `Task`:

```
PARALLEL [ WITH (CONCURRENCY = N) ]
BEGIN
    SELECT ...;       -- branch 1
    INSERT INTO ...;  -- branch 2
    RUN SCRIPT ...;   -- branch 3
END;

1. ConcurrencyLimit = N (or all branches if N=0)
2. SemaphoreSlim(ConcurrencyLimit) created for this block
3. For each statement S in body:
     a. await semaphore.WaitAsync()
     b. fork = context.Fork()   ← isolated copy of variables, #temp refs
     c. Task: fork.EvaluateStatement(S) → fork
     d. semaphore.Release()
4. await Task.WhenAll(all tasks)
5. for each fork in completion order: context.Merge(fork)
```

**Memory isolation:** Each fork gets its own copy of the variable dictionary and a reference-copy of shared `#temp` tables. Writes to shared `#temp` tables inside a `PARALLEL` branch are **not thread-safe** by default — the script author is responsible for ensuring no two branches write to the same `#temp` table simultaneously, or for using a `CONCURRENCY = 1` guard.

**Result merge:** After `Task.WhenAll`, forks are merged back into the parent context sequentially. Row counts, messages, and `ExecutionTree` nodes from each fork are appended to the parent in task-completion order.

---

## 11. Configuration Reference

All Orchestrator configuration is bound from `appsettings.json` in the host application:

```json
{
  "Jobs": {
    "MaxConcurrentJobs": 4,
    "ExecutablePath": "",
    "TimeoutSeconds": 3600,
    "UseProcessSpawning": false
  },
  "JobStore": {
    "DatabasePath": "etlsql.db"
  }
}
```

| Key | Default | Description |
|---|---|---|
| `Jobs:MaxConcurrentJobs` | `0` (auto) | Semaphore cap. `0` = `max(1, CPUCount/2)` |
| `Jobs:ExecutablePath` | `""` (auto-discover) | Full path to `ETL-SQL.exe` for `ProcessJobExecutor` |
| `Jobs:TimeoutSeconds` | `3600` | Per-job timeout before `Process.Kill`. `0` = unlimited |
| `Jobs:UseProcessSpawning` | `false` | `true` = use `ProcessJobExecutor`; `false` = use `ScriptExecutorAdapter` |
| `JobStore:DatabasePath` | `etlsql.db` | Path to the SQLite database file |

---

## 12. Troubleshooting Guide

### 12.1 A scheduled job is not firing

**Check 1:** Is `IsEnabled = 1` in the `Jobs` table? `DROP JOB` sets it to `0`, not `DELETE`.

**Check 2:** Is `NextRun` set to a later scheduled time? Query `SELECT Name, NextRun, LastRun FROM Jobs` directly against `etlsql.db` to inspect.

**Check 3:** Is the `SchedulerService` started? It must be called explicitly via `SchedulerService.Start()` at application boot. The DI container does not start it automatically.

**Check 4:** Is the scheduler loop throwing an exception? Check `SchedulerService` logs at `Error` level — unhandled exceptions in `RunAsync` are caught and logged, but the loop continues.

### 12.2 Job history shows `FAILURE` with no error message

**Cause:** `store.LogJobEndAsync` was called but `errorMessage` was `null` — the job threw an unhandled exception that was not surfaced to the result.

**Fix:** Check `ProcessJobExecutor` stderr output in application logs. If using in-process mode, check `ExecutionSession` logs at `Error` level for the failing session.

### 12.3 Orchestrator restart kills running jobs

**Cause:** `ChildProcessTracker.CleanupOrphans()` is killing processes from a previous run. If a job was still running when the Orchestrator was stopped, its PID survives in `child-pids.json` and is cleaned up on restart.

**Fix (operational):** Use `WAITFOR DELAY` within the job script to ensure short, bounded execution windows. For long-running jobs, consider breaking them into smaller scheduled segments.

**Fix (architectural):** Implement graceful shutdown — call `ChildProcessTracker.Unregister` for all active PIDs before the Orchestrator process exits, so they are not treated as orphans on the next start.

### 12.4 `RUN SCRIPT` triggers a "Maximum recursion depth exceeded" error

**Cause:** A chain of `RUN SCRIPT` calls has exceeded 5 levels of nesting.

**Fix:** Reduce the nesting depth or refactor the script into a flat structure using `#temp` tables to pass data between logical steps.

### 12.5 `PARALLEL` branches produce non-deterministic `#temp` table results

**Cause:** Two branches are writing to the same `#temp` table concurrently. The `Fork()` mechanism shares `#temp` table references, not copies.

**Fix:** Give each parallel branch its own uniquely-named `#temp` table. Merge results after the `PARALLEL` block using a `SELECT ... UNION ALL ...` or `SELECT * INTO #merged FROM #branch1; INSERT INTO #merged SELECT * FROM #branch2;` pattern.

---

*For the engine internals (Evaluator, Lexer, Parser, AST), see [Engine.md](engine.md).*
*For connector implementation details, see [Connectors.md](connectors.md).*
*For the language scheduling syntax (`CREATE JOB`, `RUN SCRIPT`, `PARALLEL`), see [Orchestrator Jobs](../reference/orchestrator-jobs/README.md) and [Control Flow](../reference/control-flow/README.md).*

---

## 13. Related Subsystem Architecture

For detailed information about adjacent subsystems, refer to the following architecture references:
- **Portal:** [Portal.md](portal.md) explains REST APIs, authentication policies, and portal-proxied scheduler endpoints.
- **Reporting Engine:** [Reporting.md](reporting.md) covers visual manifest structures and report file generation layers.
- **Portal UI & Designer:** [PortalUI.md](portal-ui.md) documents visual script editing, designer parsing, and DAG graph modeling.
