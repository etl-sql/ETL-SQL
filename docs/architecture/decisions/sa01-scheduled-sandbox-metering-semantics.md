# SA01: Scheduled Sandbox Metering Semantics

- **Status:** Reviewed (local code & fixture trace complete)
- **Backlog item:** `SA01` in [TODO.md](../../../TODO.md#33-sandbox-metering-semantics)
- **Prerequisite for:** `SA02` (direct sandbox metering producer), `SA03` (operator-side metering inspection), `SA30` (durable metering outbox/replay)
- **Out of scope:** Billing, authorization, quota/admission policy, hosted certification. Metering stays observational only (`ITenantMeteringLedger` has no execution-policy dependents).

## 1. Local Fixture & Scope

Traced one scheduled sandboxed attempt end-to-end against the live implementation and verified locally with:

```powershell
dotnet test tests\ETL-SQL.Tests\ETL-SQL.Tests.csproj --filter "FullyQualifiedName~SandboxedTenantJob_AppendsTypedSharedFleetMetering" --no-restore
```

Result: **Passed (1/1, 281 ms)**.

Execution path traced:

1. **CLI completion envelope:** `src/ETL-SQL.App/App/EngineRunner.cs`
2. **Container runtime & stdout parsing:** `src/ETL-SQL.Orchestrator/Execution/DockerSandboxExecutionProvider.cs` and `ProcessJobExecutor.ParseResult` (`src/ETL-SQL.Orchestrator/Execution/ProcessJobExecutor.cs`)
3. **Provider-neutral lifecycle:** `src/ETL-SQL.Orchestrator/Execution/SandboxExecutionCoordinator.cs`
4. **Scheduled-job bridge:** `src/ETL-SQL.Orchestrator/Execution/SandboxScheduledJobExecutor.cs`
5. **Scheduler attempt loop & ledger write:** `src/ETL-SQL.Orchestrator/Scheduling/SchedulerService.cs`
6. **Ledger contract & SQL store:** `src/ETL-SQL.Core/Multitenancy/TenantMeteringLedger.cs` and `src/ETL-SQL.Orchestrator/Storage/RelationalTenantMeteringLedger.cs`

---

## 2. Attempt Identity & Deduplication

| Field | Current Value | Source | Notes |
| :--- | :--- | :--- | :--- |
| `historyId` | New `long` per attempt (`_store.LogJobStartAsync(job.Id)`) | `SchedulerService.cs:1012-1018` | Allocated inside the `for (attempt = 1..maxAttempts)` loop. Retries get distinct `historyId` values. |
| `SandboxAssignmentIdentity.RunId` | `historyId > 0 ? $"history-{historyId}" : $"run-{Guid.NewGuid():N}"` | `SandboxScheduledJobExecutor.cs:98-101` | Because `historyId` is per-attempt, `RunId` actually identifies the attempt's history row rather than the multi-attempt job run. |
| `SandboxAssignmentIdentity.AttemptId` | `$"attempt-{attempt}"` | `SandboxScheduledJobExecutor.cs:101` | 1-based retry counter. |
| `TenantMeteringEvent.Source` | `TenantMeteringSource.Scheduler` | `SchedulerService.cs:1218` | Always `Scheduler`, even when `usedSandbox == true`. `TenantMeteringSource.Sandbox` is currently unused. |
| `TenantMeteringEvent.SourceEventId` | `historyId > 0 ? $"history-{historyId}" : $"job-{job.Id}-attempt-{attempt}-{Guid.NewGuid():N}"` | `SchedulerService.cs:1217` | Deterministic when `historyId > 0`; random GUID when `LogJobStartAsync` fails. |
| Ledger uniqueness key | `UNIQUE (tenant_id, source, source_event_id)` with `ON CONFLICT DO NOTHING` | `RelationalTenantMeteringLedger.cs:34, 122` | Idempotent for replays of the same `(tenant_id, source, source_event_id)`. |

**Identity findings:**

- When `LogJobStartAsync` fails (`historyId == 0`), `SandboxScheduledJobExecutor` mints `run-{Guid1}` while `SchedulerService` mints `job-{job.Id}-attempt-{attempt}-{Guid2}`. The sandbox assignment ID and ledger `SourceEventId` cannot be correlated, and a retry would not deduplicate.
- Because `SchedulerService` already writes sandbox counters under `Source = Scheduler`, adding a `Source = Sandbox` producer in SA02 will produce two ledger rows per attempt under different `source` values unless ownership or correlation is explicitly defined. Naive `SUM(sandbox_cpu_milliseconds)` across all sources would double-count.

---

## 3. Status Mapping Across Layers

| Terminal Path | CLI `done` Envelope (`EngineRunner.cs`) | `DockerSandboxAttempt.RunAsync` | `SandboxScheduledJobExecutor` | `SchedulerService` `attemptStatus` | `TenantMeteringStatus` |
| :--- | :--- | :--- | :--- | :--- | :--- |
| Script succeeds | `exitCode = 0`, full counters (`:829-851`) | `Succeeded`, `ExitCode = 0` | `Success = true` | `"SUCCESS"` | `Succeeded` |
| Script `ExecutionException` / `Exception` | `exitCode = 1`, full counters, `runFailed: true` (`:896-916`, `:976-993`) | `Failed`, `ExitCode = 1` | `Success = false` | `UnsuccessfulStatus(historyId)` (`"FAILURE"` unless user cancel) | `Failed` |
| Parse / lint error | `exitCode = 1`, CPU + peak mem only; no `rowsProcessed` / `statementMetrics` (`:343-350`, `:405-412`) | `Failed`, `ExitCode = 1` | `Success = false` | `"FAILURE"` | `Failed` |
| Container OOM (exit 137) or SIGKILL | None | `Failed`, `ExitCode = 137` | `Success = false` | `"FAILURE"` | `Failed` |
| Duration limit exceeded (`maxDuration` or `attemptCts`) | None (`docker start --attach` cancelled, `DestroyAsync` runs `docker rm --force`) | `Failed`, `ExitCode = null` (`:679-692`) | `Success = false` | `"FAILURE"` | `Failed` |
| Explicit user cancel (`_cancelRequested` contains `historyId`) | None | `Cancelled`, `ExitCode = null` | `Success = false` | `"CANCELLED"` | `Cancelled` |
| Lease loss or host shutdown (`cycleCts` cancelled, not in `_cancelRequested`) | None | `Cancelled`, `ExitCode = null` | `Success = false` | `"FAILURE"` | **`Failed`** (misclassified) |
| Teardown failure (`SandboxTeardownException`) or prepare teardown failure | Possibly emitted before teardown, then discarded on throw | Throws from `Coordinator.ExecuteAsync:277` | Propagates exception | Caught at `:1143` -> `"FAILURE"` | **`Failed`** (`Ambiguous` never used) |
| Prepare / admission failure (before container start) | None | Throws before `RunAsync` | Propagates exception | Caught at `:1143` -> `"FAILURE"` | `Failed` (`ConcurrencyUnits = 1`) |

**Status findings:**

- `SandboxScheduledJobExecutor.cs:122` returns `outcome.Result` directly and discards `outcome.Status` (`SandboxTerminalStatus`) and `outcome.ExitCode`.
- `SchedulerService.UnsuccessfulStatus(historyId)` (`:782-783`) only returns `"CANCELLED"` if `_cancelRequested.ContainsKey(historyId)`. Provider-reported `SandboxTerminalStatus.Cancelled` from lease loss or host shutdown therefore degrades to `TenantMeteringStatus.Failed`.
- `TenantMeteringStatus.Ambiguous` (`TenantMeteringLedger.cs:49`) is never emitted by `SchedulerService`, even on `SandboxTeardownException` where container detachment could not be proven.

---

## 4. Counter Definitions, Sources, and Units

All four sandbox counters are written by `SchedulerService.cs:1229-1237` only when `usedSandbox == true`; non-sandboxed runs write `0` for all four.

| Ledger Field | Unit | Origin in CLI (`EngineRunner.cs`) | Transport & Conversion | Exact Meaning Today |
| :--- | :--- | :--- | :--- | :--- |
| `SandboxCpuMilliseconds` | ms (`long`) | `Process.GetCurrentProcess().TotalProcessorTime.TotalSeconds` | `ProcessJobExecutor.ParseResult` (`Math.Max(0, envelopeCpu)`) -> `SchedulerService.ToMilliseconds` (`Math.Round(s * 1000d)`) | Worker .NET process user+kernel CPU time self-reported at clean exit. Excludes child processes and OCI runtime overhead. |
| `SandboxPeakMemoryBytes` | bytes (`long`) | `Process.GetCurrentProcess().PeakWorkingSet64` | `ProcessJobExecutor.ParseResult` (`Math.Max(0, envelopeMemory)`) -> `Math.Max(0, attemptPeakMemory)` | Worker process peak working set (`VmHWM` on Linux) self-reported at clean exit. **Not** cgroup `memory.peak` (excludes page cache, tmpfs scratch, and child processes). |
| `SandboxIoReadBytes` | bytes (`long`) | Sum of `statementMetrics[].SpillReadBytes` | `SchedulerService.cs:1232-1234` sums `lastResult.StatementMetrics` | **Engine external-operator spill read bytes only.** Not container block I/O, not connector/file reads, and truncated if statements exceed `Orchestrator:MaxStatementsPerRun`. |
| `SandboxIoWriteBytes` | bytes (`long`) | Sum of `statementMetrics[].SpilledBytes` | `SchedulerService.cs:1235-1237` sums `lastResult.StatementMetrics` | **Engine external-operator spill write bytes only.** Same cap (`Orchestrator:MaxStatementsPerRun`) and scope limits as read bytes. |

**Superseded for CPU and memory by SA31.** The two rows above describe the original
self-reported design. For a Docker sandbox, `DockerSandboxAttempt` now replaces both values with
what the host sampled while the container ran. About once a second
(`DockerSandboxExecutionOptions.HostCounterSampleInterval`), it runs `docker exec <container> cat
/sys/fs/cgroup/cpu.stat /sys/fs/cgroup/memory.current /sys/fs/cgroup/memory.peak` and keeps the
largest values it sees:

- `SandboxCpuMilliseconds` is cgroup `usage_usec`: CPU used by every process in the container,
  not only the .NET worker.
- `SandboxPeakMemoryBytes` is cgroup `memory.peak` (or the largest `memory.current` sampled on a
  kernel without it), so it includes page cache and tmpfs scratch.
- Reads are counted in `etlsql.orchestrator.sandbox.counter_samples{outcome}`; attempts charged
  for unread time in `etlsql.orchestrator.sandbox.unread_charged` and `unread_ms`.

The envelope's `cpuTimeSeconds` and `peakMemoryBytes` are ignored for these two fields.

Measuring fails closed. Both counters are cumulative, so a gap between two successful reads loses
nothing, and the only usage reads can miss is the end of the run after the last successful read.
That unread tail, less `HostCounterGracePeriod` (default 5 s), is charged at the profile's limits:
`MaxCpuCores` per unread second, and `MaxMemoryBytes` as the peak. A run with no successful read is
unread from its start. The attempt's status is unchanged. This applies to cancelled and timed-out
attempts too.

Limits and consequences:

- A run shorter than the grace period is charged only what was read, which may be 0.
- Only cgroup v2 files are read. On a cgroup v1 host, or a runtime with no cgroup v2 files inside
  the sandbox (not verified for gVisor or Kata), every run longer than the grace period is charged
  at its limits. The operator checks are in
  [Orchestrator configuration](../../administration/platform/config/orchestrator-configuration.md#sandbox-cpu-and-memory-metering).
- Reads run inside the container. A workload that blocks them (by using its whole pids limit) is
  charged at its limits for the blocked tail rather than escaping it. A same-uid tenant process able
  to ptrace the reader could still falsify a read.
- Up to the grace period of usage at the end of a run can go unmetered.

Other fields on the same `Scheduler` ledger event:

- `Rows`: CLI `rowsProcessed` (`evaluator?.Telemetry.RowsProcessed ?? 0`).
- `BytesRead` / `BytesWritten`: always `0` (not populated by `SchedulerService`).
- `DurationMilliseconds`: `attemptSw.ElapsedMilliseconds` — full attempt wall-clock time including throttle queue wait, sandbox preparation (`docker create`), container execution, and teardown (`docker rm`).
- `ConcurrencyUnits`: hardcoded `1`, even when prepare/admission fails before a container starts (`usedSandbox` is set `true` at `SchedulerService.cs:1084` prior to `ExecuteAsync`).
- `WorkloadClass` / `ConnectorClass`: always `TenantWorkloadClass.Script` and `TenantConnectorClass.None`.

---

## 5. Unavailable Counter Behavior

`DockerSandboxAttempt.RunAsync` passes `0, 0` for host-measured `(peakMemory, cpuSeconds)` into `ProcessJobExecutor.ParseResult` (`DockerSandboxExecutionProvider.cs:671-672`), because the host only spawns `docker start --attach`, not the worker process. As a result, **every counter depends on the CLI writing a valid `type = "done"` JSON line to stdout before exiting**.

| Path | `SandboxCpuMilliseconds` | `SandboxPeakMemoryBytes` | `SandboxIoReadBytes` / `WriteBytes` | Indistinguishable from Genuine Zero? |
| :--- | :--- | :--- | :--- | :--- |
| Clean success (`exitCode = 0`) | Populated | Populated | Populated (capped by `MaxStatementsPerRun`) | No |
| Caught script error (`exitCode = 1`) | Populated | Populated | Populated (`runFailed: true`, capped) | No |
| Parse / lint error (`exitCode = 1`) | Populated | Populated | `0` (no `statementMetrics` emitted) | No (no execution occurred) |
| Missing/malformed envelope or >1 MB final JSON line truncated by `ReadBoundedAsync` | `0` | `0` | `0` | **Yes** |
| Container OOM kill (`exitCode = 137`) or SIGKILL | `0` | `0` | `0` | **Yes** (misleading: memory hit `MaxMemoryBytes`) |
| Duration timeout (`maxDuration` or `attemptCts`) | `0` | `0` | `0` | **Yes** |
| User cancel / lease loss / host shutdown | `0` | `0` | `0` | **Yes** |
| Prepare / admission / teardown exception | `0` | `0` | `0` | **Yes** |

`TenantMeteringEvent` uses non-nullable `long` fields defaulting to `0` (`TenantMeteringLedger.cs:64-75`) and has no counter-availability flag, so any consumer reading `0` cannot tell whether the attempt used zero resources or died before reporting them.

Also note ledger write failures: `SchedulerService.cs:1243-1248` catches and logs exceptions from `_meteringLedger.AppendAsync` and drops the event without retry or dead-lettering (covered by `SchedulerServiceTests.SharedMeteringLedgerFailureCannotChangeSuccessfulOutcome`).

---

## 6. Bounded Gap Proposal & Estimates (Pre-SA02 / Pre-SA30)

Keep all items below strictly inside the observational metering boundary. No billing, authorization, or hosted certification work is included.

| Gap | Proposed Change | Target Item | Estimate |
| :--- | :--- | :--- | :--- |
| **G1: Source ownership & double-count prevention** | Pin a clean split: `Source = Scheduler` records scheduled-attempt outcome, wall-clock duration, and rows; `Source = Sandbox` (SA02) records container/sandbox lifecycle and resource counters keyed by `assignment-{admissionId}` (or stop duplicating `Sandbox*` counters on the `Scheduler` row once SA02 ships). Document the rollup rule so `SA03` queries never sum both sources for the same attempt. | SA02 / SA03 | 1–2 days (part of SA02) |
| **G2: Status fidelity (`Cancelled` and `Ambiguous`)** | Preserve `SandboxTerminalStatus` across `SandboxScheduledJobExecutor` -> `SchedulerService` (or emit it directly from `SandboxExecutionCoordinator` in SA02). Map lease-loss/shutdown cancels to `TenantMeteringStatus.Cancelled`, and map `SandboxTerminalStatus.Ambiguous`, `SandboxTeardownException`, and `SandboxPrepareTeardownException` to `TenantMeteringStatus.Ambiguous`. | SA02 | 0.5–1 day |
| **G3: Unavailable counters on OOM / timeout / kill** | In `DockerSandboxAttempt`, sample container cgroup/runtime counters (or record OOM/killed state from `docker inspect` before `DestroyAsync` runs `docker rm --force`) when no CLI `done` envelope arrives. Where counters remain unavailable, emit `Status = Ambiguous` or an explicit availability marker instead of silent `0` indistinguishable from measured zero. | SA02 | 1–2 days |
| **G4: Uncapped spill totals & counter naming clarity** | Emit scalar `totalSpillReadBytes` and `totalSpilledBytes` directly on the CLI `done` envelope in `EngineRunner.cs` so `SandboxIoReadBytes`/`SandboxIoWriteBytes` are not truncated by `Orchestrator:MaxStatementsPerRun`. Keep docs explicit that these measure engine spill I/O (not general block I/O) and `SandboxPeakMemoryBytes` is process working set unless upgraded to cgroup `memory.peak`. | SA02 | 0.5 day |
| **G5: Pre-start failure attribution** | Do not set `usedSandbox = true` (or emit `ConcurrencyUnits = 1` on a `Sandbox` event) when admission or preparation fails before a container starts. | SA02 | 0.25 day |
| **G6: Deterministic `SourceEventId` for durable replay** | Keep `history-{historyId}` as the replay key when `historyId > 0`. When `historyId == 0`, mint one stable `SourceEventId` up front and pass it to both `SandboxAssignmentIdentity` and the SA30 durable outbox so retries deduplicate cleanly against `UNIQUE (tenant_id, source, source_event_id)`. | SA30 | 2–3 days (full SA30 outbox + replay) |

### Recommended Next Step

Proceed to **SA02** using G1–G5 as the contract boundary, then **SA30** for durable outbox/replay (G6), and **SA03** for read-only operator inspection over the pinned semantics.
