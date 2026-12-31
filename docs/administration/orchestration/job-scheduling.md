# Job Scheduling

Jobs are declared in `.etlsql` scripts with `CREATE JOB`, linked to named cron schedules, and executed
by the Orchestrator. Single-node deployments use SQLite by default; HA deployments use shared
PostgreSQL state. No operating-system cron or Windows Task Scheduler entry is required.

## By deployment profile

| Profile | How work is scheduled |
| :--- | :--- |
| **Solo / Workstation** | Either the OS scheduler calling `etl-sql run`, or a local SQLite Orchestrator if you have several inter-dependent recurring jobs. Both are supported; the OS scheduler is simpler and keeps running when nothing else is. |
| **Team / SME** | The shared Orchestrator with durable schedules, retry policies and job history. This is the point at which "what ran last night, and did it work?" needs an answer that is not a log file. |
| **Enterprise / Corporate** | As Team, with **lease-fenced distributed scheduling**: several schedulers may be live, and a database-backed lease guarantees one winner per due job. Do not replace this with a process-local lock. |
| **SaaS / Departmental** | As Enterprise, with a **separate Orchestrator store per environment**. A shared schedule store means one department's job pressure becomes another's outage. |

## Live Files vs Published Bundles

Orchestrator jobs support two script management models:

| Model | Syntax | Behavior |
|---|---|---|
| Live file | `RUN SCRIPT 'C:\ETL\main.etlsql'` | Reads the file from disk each time the job runs. File edits affect the next run. Use this for development or dynamic script dispatch. |
| Published bundle | `RUN SCRIPT 'orch://finance-load@3/main.etlsql'` | Runs an immutable script version stored in the Orchestrator lockbox. Use this for production jobs that must not change until republished. |

Unversioned published paths such as `orch://finance-load/main.etlsql` resolve to the latest published version for manual runs. When used in `CREATE JOB` or `ALTER JOB`, the Orchestrator resolves the latest version once and stores the pinned path, for example `orch://finance-load@3/main.etlsql`.

## Publishing Scripts

```sql
PUBLISH BUNDLE 'finance-load'
FROM 'C:\ETL\finance'
ENTRY 'main.etlsql'
WITH (PASSWORD = 'publish-password', ENCRYPT = MACHINE);
```

`PUBLISH BUNDLE` stores an immutable bundle version. When `FROM` points at a directory, every `.etlsql` and `.rptsql` file under that directory is included, and literal relative `RUN SCRIPT 'child.etlsql'` dependencies are validated recursively. When `FROM` points at a single file, the bundle contains that entry file and its literal dependency closure. If the bundle content is unchanged from the latest version, the existing version is reused. If any file changed, the version increments.

Dynamic paths cannot be published:

```sql
RUN SCRIPT @nextScript;                 -- publish-time failure
RUN SCRIPT @folder + '\load.etlsql';    -- publish-time failure
```

Use live file mode for scripts that intentionally choose sub-scripts at runtime.

## Who Can Publish A New Version

The first publisher owns the bundle, or names a group they belong to with `OWNER_GROUP = 'Finance'`. Use a group for everything a team maintains, so the bundle still has an owner when a person leaves. Only the owner, someone with the `MANAGE` right and administrators can publish a new version. Each version records the person who published it.

If the owner leaves or the group is deleted, jobs that use the bundle keep running, and an administrator names a new owner. See [Object ownership and grants](orchestrator-portal.md#object-ownership-and-grants).

## Passwords And Secrets

Publish-time passwords unlock existing `ENC:` values. Published copies are stored without `USE PASSWORD` statements, and secrets are re-encrypted for the Orchestrator lockbox. Plaintext credentials of connections and protected variables are encrypted too. Source files are not modified.

`USE PASSWORD = 'literal'` is accepted for local/testing convenience, but it stores the password in source. Prefer `USE PASSWORD PROMPT` interactively, or provide the password on the publish command. Published scheduled jobs must not rely on runtime password prompts.

File encryption/decryption operations in published scripts must use explicit encrypted passwords or key references. They cannot rely on an implicit session password fallback.

## Export And Recovery

```sql
EXPORT SCRIPT 'orch://finance-load@3/main.etlsql'
TO 'C:\Recovered\finance-load';
```

`EXPORT SCRIPT` recovers the bundled script files and relative folder structure. It does not decrypt or reveal secrets; recovered scripts may require secrets to be re-entered before use.

## Bundle Inspection

```sql
SELECT * FROM eng.bundles;
SELECT * FROM eng.bundles WHERE bundle_name = 'finance-load';
SELECT bundle_name, version, virtual_path FROM eng.bundle_files WHERE bundle_name = 'finance-load' AND version = 3;
SELECT * FROM eng.bundle_dependencies WHERE bundle_name = 'finance-load' AND version = 3;
VALIDATE BUNDLE 'finance-load' FROM 'C:\ETL\finance' ENTRY 'main.etlsql';
```

## `CREATE JOB` — Schedule a Job

`eng.jobs.schedule` and the scheduled jobs API field `scheduleLabel` show linked cron expressions and time zones in schedule name order. Jobs without links keep their manual or interval label.

```sql
CREATE SCHEDULE EveryThirtyMinutes
  ON '*/30 * * * *'
  AT TIME ZONE 'UTC';

CREATE JOB CleanupJob
  FOR SCRIPT 'C:\ETL\Scripts\cleanup.etlsql';

ALTER JOB CleanupJob ADD SCHEDULE EveryThirtyMinutes;

CREATE SCHEDULE NightlyAtTwo
  ON '0 2 * * *'
  AT TIME ZONE 'America/Chicago';

CREATE JOB NightlyArchive
  FOR SCRIPT 'C:\ETL\Scripts\archive.etlsql'
  WITH (MAX_RETRIES = 3, RETRY_DELAY = 30);

ALTER JOB NightlyArchive ADD SCHEDULE NightlyAtTwo;
```

**Syntax:**

```sql
CREATE [OR ALTER|OR REPLACE] JOB <name>
  FOR SCRIPT|REPORT '<target-path>'
  [WITH (MAX_RETRIES = <n>, RETRY_DELAY = <seconds>)];

ALTER JOB <name> ADD SCHEDULE <schedule-name>;
```

Cron and time zone belong to `CREATE SCHEDULE`. This lets several jobs share one trigger and lets
one job run on several independent schedules. Cron is minute-granularity; seconds schedules are not
supported.

## Retry Policies & Resilience

Jobs can be configured with a retry policy to handle transient failures (e.g., network glitches, database timeouts).

| Option | Default | Description |
|--------|---------|-------------|
| `MAX_RETRIES` | `0` | Number of times to retry an attempt that failed before its script started (for example, when the run could not be queued or its identity could not be resolved). |
| `RETRY_DELAY` | `30` | Initial delay in seconds between retries. |

**What is retried:** An attempt that started its script is **not** retried automatically, because some of its writes or sends may already have happened. Check what it did, then rerun the job yourself. If the Orchestrator stops while a job is running, the run is
marked `INTERRUPTED` and that occurrence is not run again automatically; the job runs at its next
scheduled time.

**Exponential Backoff:**
The scheduler employs an exponential backoff strategy. The delay doubles with each subsequent attempt: $delay \times 2^{(attempt-1)}$, capped at 1 hour.

**Session Persistence:**
Retries automatically preserve the `SessionId` from the first attempt. This ensures that any persisted state (connections, variables, `#temp` tables) remains available to the retried script if the environment is configured for session persistence.

## `eng.jobs` — List Registered Jobs

Displays all registered jobs with their schedule, last run time, and next scheduled run.

```sql
SELECT * FROM eng.jobs;

-- Or capture into a temp table for further processing
SELECT * INTO #job_list FROM eng.jobs;
SELECT name, next_run FROM #job_list ORDER BY next_run;
```

**Result columns:** `name`, `schedule`, `last_run`, `next_run`, `script`, `enabled`

## `eng.job_history` — View Execution History

Returns the execution log for all jobs or a specific job.

```sql
-- All job history (last 100 entries)
SELECT * FROM eng.job_history;

-- History for a specific job
SELECT * FROM eng.job_history WHERE job_name = 'NightlyArchive';

-- Capture for analysis
SELECT * INTO #history FROM eng.job_history;
SELECT
    job_name,
    start_time,
    end_time,
    status,
    rows_processed,
    error_message
FROM #history
WHERE status = 'FAILURE'
ORDER BY start_time DESC;
```

**Result columns:** `id`, `job_name`, `start_time`, `end_time`, `status`, `rows_processed`, `rows_warned`, `rows_quarantined`,
`failed_rule_counts`, `peak_ram_mb`, `cpu_time_s`, `error_message`

Each run also records its data-quality outcomes, so quality can be trended alongside volume and
duration:

| Column | Contents |
| :--- | :--- |
| `rows_quarantined` | Rows removed from output by an `EXPECT … ON FAILURE QUARANTINE` rule. |
| `rows_warned` | Rows that failed a `WARN` rule but still reached the target. |
| `failed_rule_counts` | Compact per-rule failure counts (`column:rule=count;…`). Counts only — sample values are never persisted here. |

These columns are added by an additive migration on both the SQLite and PostgreSQL providers, so an
existing history table is upgraded in place and pre-existing rows read back with zeroes. They are
also what `ASSERT JOB … WITHIN … OF HISTORICAL` reads to build its baseline — see
[ASSERT JOB](../../reference/statements/session-control/assert-job.md).

**Status values:** `RUNNING` (in-flight), `SUCCESS`, `FAILURE`, `BLOCKED` (script-hash mismatch),
`QUARANTINED`, and `INTERRUPTED` (a job whose completion was never recorded — the orchestrator
restarted or the job was killed; reconciled from a stale `RUNNING` row). A failure digest should treat
everything except `SUCCESS` and `RUNNING` as a problem.

A `RUNNING` row becomes `INTERRUPTED` once it is older than `Orchestrator:MaxJobRuntimeHours`
(default 24), at startup or during history maintenance. For a tenant job, the run is then metered
as `Ambiguous` with no usage, because nothing about the lost run is known. If the run's own metering
was recorded before it was lost, that record stands.

## `eng.host_metrics` — Host Utilization (Capacity Planning)

Returns the host-utilization time series — per node, the last 24 hours of memory-load %, CPU %, and
free disk on the state and spill volumes. This is the signal for *"am I outgrowing this server"*,
distinct from the per-job cost in `eng.job_history`. Samples are recorded on the node heartbeat and
pruned per `Orchestrator:HostMetricsRetentionDays` (default 14).

```sql
-- All nodes, or filter to one node id
SELECT * FROM eng.host_metrics;
SELECT * FROM eng.host_metrics WHERE node_id = 'app-server-01:1234:abcdef';

-- Capacity check: lowest free disk and peak memory per node in the last 24h
SELECT * INTO #hm FROM eng.host_metrics;
SELECT node_id,
       MIN(state_disk_free_mb) AS MinStateFreeMB,
       MIN(spill_disk_free_mb) AS MinSpillFreeMB,
       MAX(memory_load_percent) AS PeakMemPct
FROM #hm
GROUP BY node_id;
```

**Result columns:** `node_id`, `captured_at`, `memory_load_percent`, `process_cpu_percent`, `host_cpu_percent`
(null until a whole-host CPU probe is enabled), `state_disk_free_mb`, `spill_disk_free_mb`

## `DROP JOB` — Unschedule a Job

Removes a job definition and its full history from the store.

```sql
DROP JOB IF EXISTS CleanupJob;
DROP JOB NightlyArchive;
```

> [!CAUTION]
> `DROP JOB` permanently deletes the job and all its history entries. There is no undo. If you just want to pause a job temporarily, update it through the Portal or call `PUT /api/scheduled-jobs/{name}` with `IsEnabled = false`.

## Cancelling a Running Job

To request cancellation of a currently-executing scheduled job, use the Orchestrator REST API:

```bash
curl -X POST http://localhost:5001/api/scheduled-jobs/{name}/kill \
  -H "X-Orchestrator-Key: your-shared-secret"
```

To stop one specific run and have it recorded as `CANCELLED`, address it by its history id. This
needs `MANAGE` on the job, or `EXECUTE` if you submitted that run yourself:

```bash
curl -X POST http://localhost:5001/api/job-runs/{historyId}/cancel \
  -H "X-Orchestrator-Key: your-shared-secret"
```

`202` means the request was accepted. Read `GET /api/job-runs/{historyId}` for the outcome.

For ad-hoc jobs submitted directly to `POST /jobs`, cancel by job id. Like submission, the ad-hoc job routes require the `X-Orchestrator-Key` header when an API key is configured:

```bash
curl -X DELETE http://localhost:5001/jobs/{id} \
  -H "X-Orchestrator-Key: your-shared-secret"
```

From within a script or TUI session, the in-engine scheduler will also automatically stop a job's execution if its `CancellationToken` is triggered (e.g. via `Ctrl+C` or process shutdown).

## Paging Scheduled Jobs and History

The management APIs bound catalog responses so large installations do not materialize every job or
history row in one request. Job pages are ordered by name and accept `limit` (1–1,000, default 100)
and `offset`. History endpoints accept `limit` (1–1,000).

```text
GET /api/scheduled-jobs?limit=100&offset=200
GET /api/scheduled-jobs/NightlyArchive/history?limit=100
GET /api/history?jobName=NightlyArchive&limit=100
```

Scheduler due-job reads are not paged because every due job must be considered in a scheduling pass;
they use the `(IsEnabled, NextRun)` index. Portal completion polling uses bounded 1,000-row,
completion-time pages internally.

---
