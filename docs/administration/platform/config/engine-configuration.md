# Engine Configuration

> **Applies to:** Solo · Team · Enterprise · SaaS

Configure query execution behavior: batch sizes, memory governor, spill thresholds, caching, and execution policy controls.

ETL-SQL settings can be configured via `appsettings.json`, environment variables (replace `:` with `__`), or command-line parameters. Many keys can also be overridden per-session using the `SET` command.

---

## Batch and Processing Settings

| Key | Type | Default | Ad-Hoc SET Command | Description |
| :--- | :--- | :--- | :--- | :--- |
| `Engine:BatchSize` | integer | `10000` | `SET BATCH_SIZE = n` | Number of rows processed per batch in streaming operations. |
| `Engine:BatchTargetBytes` | integer (bytes) | `4194304` (4 MiB) | — | Target byte footprint per batch before flushing or splitting (minimum flush size 64 KiB). |
| `Engine:MaxRecursiveDepth` | integer | `10000` | `SET MAX_RECURSIVE_DEPTH = n` | Maximum recursion iterations allowed for CTEs and hierarchical nodes. |
| `Engine:ForeachPageSize` | integer | `10000` | `SET FOREACH_PAGE_SIZE = n` | Number of iterations per segment processed during parallel `FOREACH` loops. |

---

## Memory Governor

| Key | Type | Default | Ad-Hoc SET Command | Description |
| :--- | :--- | :--- | :--- | :--- |
| `Engine:TotalMemoryGrantMB` | integer | `-1` (auto) | — | Global coordinator RAM ceiling for in-memory operator state across queries. `-1` = auto (~80% of physical/container RAM, floored at 512 MB, capped by `Orchestration:ResourceManagement:MaxGlobalMemoryMB` when positive). `0` disables the ceiling (unbounded — can consume all RAM, subject to the OS headroom floor). Explicit `>= 0` takes precedence over `MaxGlobalMemoryMB`. |
| `Engine:MemoryGovernorPolicy` | string | `SpillOrFail` | — | Behavior when an operator hits the ceiling: `SpillOrFail` aborts with a clear error; `SpillOnly` churns to completion (slower, higher RAM). |
| `Engine:OperatorMemoryGrantMB` | integer | `256` | `SET OPERATOR_MEMORY_GRANT = n` | Per-operator RAM limit in MB (`min(OperatorMemoryGrantMB, coordinatorCeiling)`). |

---

## Spill Thresholds

| Key | Type | Default | Ad-Hoc SET Command | Description |
| :--- | :--- | :--- | :--- | :--- |
| `Engine:JoinSpillThreshold` | integer | `10000` | `SET JOIN_SPILL_THRESHOLD = n` | Row threshold at which memory-intensive JOINs spill buffers to disk. |
| `Engine:ExternalHashPartitions` | integer | `32` | `SET EXTERNAL_HASH_PARTITIONS = n` | Number of hash buckets created during out-of-core partition operations. |
| `Engine:ExternalSortChunkSize` | integer | `10000` | `SET EXTERNAL_SORT_CHUNK_SIZE = n` | Run size in rows for sorting buffers spilled to disk. |
| `Engine:WindowSpillThreshold` | integer | `10000` | `SET WINDOW_SPILL_THRESHOLD = n` | Rows in a partition before window functions spill to disk. |
| `Engine:TempTableSpillThresholdRows` | integer | `1000000` | `SET TEMP_TABLE_SPILL_THRESHOLD = n` | Rows stored in `#temp` tables before shifting from memory to disk. |
| `Engine:SpillMinimumFreeDiskMB` | integer | `256` | — | Free space the spill volume keeps in reserve. A new spill extent is refused below it, so a filling disk fails one statement with a low-space error before writing, rather than failing every writer on the host. `0` disables the check. |

---

## Resource Ceilings

| Key | Type | Default | Ad-Hoc SET Command | Description |
| :--- | :--- | :--- | :--- | :--- |
| `Engine:SubqueryCacheSize` | integer | `5000` | — | Unique subquery results stored in the evaluator cache. |
| `Engine:MaxLastResultRows` | integer | `5000` | `SET MAX_LAST_RESULT_ROWS = n` | Cap on visual rows kept in memory for client preview fetches. |
| `Engine:MaxInMemoryBatches` | integer | `100` | `SET MAX_IN_MEMORY_BATCHES = n` | Limit on queue batch counts stored concurrently in memory. |
| `Engine:MaxMessages` | integer | `1000` | `SET MAX_MESSAGES = n` | Max console print lines or warning messages buffered for a script. |
| `Engine:MaxInternalOperations` | integer | `100000` | — | Limit on internal loop execution steps. |
| `Engine:MaxConnectionsPerScript` | integer | `100` | — | Maximum live non-temporary connections in one script. `0` disables the ceiling. |
| `Engine:MaxRowsProcessed` | integer | `0` (unlimited) | — | Rows one execution may process before being aborted. Enforced across all statement handlers. A sandboxed attempt receives this from its server-owned execution profile. |
| `Engine:MaxTempTablesPerScript` | integer | `100` | — | Maximum live `#temp` tables in one script. Dropping a table releases capacity. `0` disables the ceiling. |
| `Engine:MaxVariablesPerScript` | integer | `100` | — | Maximum variables in the active script scope. Redeclaration does not consume additional capacity. `0` disables the ceiling. |
| `Engine:MaxVisualsPerScript` | integer | `100` | — | Maximum live visual definitions in one report script. `0` disables the ceiling. |
| `Engine:MaxNativeBlockTimeoutSeconds` | integer | `3600` | — | Governance ceiling in seconds for `OPTION (TIMEOUT_SECONDS = n)` on `EXECUTE` and `EXEC ... AT` blocks. Values above this fail before any SQL is sent. |
| `Engine:MaxNativeBlockRetries` | integer | `3` | — | Governance ceiling for `OPTION (RETRY = n)` on `EXECUTE` and `EXEC ... AT` blocks. |

---

## Execution Policy Controls

| Key | Type | Default | Ad-Hoc SET Command | Description |
| :--- | :--- | :--- | :--- | :--- |
| `Engine:ScriptHashPolicy` | string | `Warn` | — | Behavior when running scripts with modified hashes: `Warn`, `Block`, or `Ignore`. |
| `Engine:CaseSensitiveComparison` | boolean | `false` | `SET CASE_SENSITIVE = ON\|OFF` | Controls case sensitivity inside in-memory engine expressions. |
| `Engine:AllowPlaintextSecrets` | boolean | `false` | `SET ALLOW_PLAINTEXT_SECRETS = ON\|OFF` | When `true`, allows literal `USE PASSWORD = '...'` to stay in saved source while still encrypting connection secrets (`ENC:...`). |
| `Engine:NoSaveSensitive` | boolean | `false` | `SET NO_SAVE_SENSITIVE = ON\|OFF` | Replaces sensitive credential options and `SENSITIVE`/`ENCRYPTED` variable literals with `<secret>` placeholders on save. |
| `Engine:NoSaveConnection` | boolean | `false` | `SET NO_SAVE_CONNECTION = ON\|OFF` | Superset of `NoSaveSensitive`; replaces `CREATE CONNECTION` targets, quoted options, and sensitive literals with placeholders on save. |
| `Engine:ConnectionEncryption` | boolean | `false` | `SET CONNECTION_ENCRYPTION = ON\|OFF` | Encrypts all `CREATE CONNECTION` targets and quoted options on save using the script/master password. |
| `Governance:Docker:AllowedImages` | string array | empty | — | Docker images a standalone host approves for `USE DOCKER`, `START_DOCKER` and `RESUME_DOCKER` (container tools are also checked against it when set). Empty approves nothing. Entries are `repository[:tag][@sha256:digest]`, `registry/*`, or `*`. See [Image Approval](../../../reference/statements/use-docker.md#image-approval). |
| `Governance:Docker:RequirePinnedDigest` | boolean | `false` | — | Accept only Docker images given by `@sha256:` digest. |

---

## Observability and History

| Key | Type | Default | Ad-Hoc SET Command | Description |
| :--- | :--- | :--- | :--- | :--- |
| `Engine:TelemetryEnabled` | boolean | `true` | `SET TELEMETRY = ON\|OFF` | Transmits anonymous execution metrics to help refine optimization. |
| `Engine:LineageEnabled` | boolean | `true` | `SET LINEAGE = ON\|OFF` | Automatically parses sources/targets to construct lineage maps. |
| `Engine:AuditAdHocRuns` | boolean | `false` | `--record` / `--no-record` | When true, ad-hoc CLI runs are recorded in the local job history store and lineage catalog. Use `--record`/`--no-record` per invocation to decide. |
| `Engine:ConnectionPreviewLimit` | integer | `10` | `SET CONNECTION_PREVIEW_LIMIT = n` | Rows previewed when validating connector definitions. Set to `0` to skip schema/data access during declaration and keep connections lazy until first use. |
| `Engine:DefaultHistoryLimit` | integer | `100` | — | Script run histories preserved in database storage. |

---

## Miscellaneous

| Key | Type | Default | Ad-Hoc SET Command | Description |
| :--- | :--- | :--- | :--- | :--- |
| `Engine:DateFormat` | string | `MDY` | `SET DATEFORMAT = 'DMY'` | How slash dates in text are read: `MDY` (08/01/2026 is 1 August, as in SQL Server and PostgreSQL) or `DMY` (8 January). ISO text reads the same either way. Any other value stops the engine from starting. |
| `Engine:StartOfWeek` | string | `Monday` | `SET WEEK_START_DAY = 'day'` | Start day used by date calculations (e.g., `DATEPART(WEEK, ...)`). |

---

## Report Formatting

Report formatting is resolved on the server. Nothing is inferred from the viewer's browser, so one report renders identically in the browser, a PDF, an email, and the terminal.

| Key | Type | Default | Ad-Hoc SET Command | Description |
| :--- | :--- | :--- | :--- | :--- |
| `Reporting:DefaultLocale` | string | `""` | `SET REPORT LOCALE = 'culture'` | Culture used to format dates, times, and computed numbers in reports. The empty string is the invariant culture. Validated with `CultureInfo.GetCultureInfo`; an unknown culture fails rather than falling back silently. |
| `Reporting:DefaultNullLabel` | string | `"-"` | `SET REPORT NULL_LABEL = 'text'` | Text rendered in place of a NULL value. An explicitly empty string renders nothing. |
| `Scheduler:DefaultTimeZone` | string | `"UTC"` | `SET REPORT TIME_ZONE = 'zone'` | Time zone every date and time in a report is rendered in. Documented with the scheduler keys in [Orchestrator Configuration](orchestrator-configuration.md). |

Precedence, most specific first:

- **Time zone** — `SET REPORT TIME_ZONE`, then `Scheduler:DefaultTimeZone`, then `UTC`.
- **Locale** — `SET REPORT LOCALE`, then `Reporting:DefaultLocale`, then the invariant culture.
- **NULL label** — a visual's `OPTIONS (NULL_LABEL = '...')`, then `SET REPORT NULL_LABEL`, then `Reporting:DefaultNullLabel`, then `-`.

---

## Tool Execution Limits

Tool execution observes the enclosing run's cancellation token and the registered tool's `TIMEOUT` in seconds. Cancellation stops the process and waits for it to exit. Container tools receive a server-generated name; teardown force-removes that container and checks the daemon for its absence. If removal cannot be verified, execution fails and logs the container name for operator cleanup.

| Key | Type | Default | Description |
| :--- | :--- | :--- | :--- |
| `Tools:Limits:MaxBytes` | long | `104857600` | Maximum UTF-8 stdout bytes, including discarded output and whitespace. |
| `Tools:Limits:MaxRows` | int | `1000000` | Maximum parsed output rows. |
| `Tools:Limits:MaxLineChars` | int | `1048576` | Maximum characters in a stdout line; enforced while reading. |
| `Tools:Limits:MaxStderrChars` | int | `65536` | Captured stderr characters, split between its head and tail. Excess output is drained; one truncation warning includes tool and run correlation. |
| `Tools:Limits:CleanupTimeoutSeconds` | int | `30` | Deadline for each process teardown or Docker removal/query phase. Cleanup uses its own token so run cancellation cannot skip it. |

Container `CAPABILITY_SECRETS` are forwarded by environment variable name. Their values are placed in the Docker client's child environment and excluded from its command-line arguments. Secret parameters cannot be substituted into `ARGS`.

## Related

- [Configuration Settings Reference](../appsettings-reference.md) — full config hub
- [Security Configuration](security-configuration.md) — sandbox limits and egress fence
- [SET REPORT](../../../reference/set-commands/set-report.md) — per-script formatting overrides
- [Orchestrator Configuration](orchestrator-configuration.md) — job scheduling and concurrency
- [Platform Administration](../README.md)
