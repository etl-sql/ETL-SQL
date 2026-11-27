# ETL-SQL Development TODO List

The execution ledger for v0.24.0 development. Shipped work is recorded in [CHANGELOG.md](CHANGELOG.md)
and the release notes. Deferred work and selection rules are in [ROADMAP.md](ROADMAP.md).

## v0.24.0 Release evidence

At candidate freeze, record evidence for the exact commit using the
[release checklist](docs/releases/release-checklist.md) and the
[enterprise evidence checklist](docs/architecture/decisions/enterprise-release-evidence-checklist.md).
Publication requires the owner's explicit instruction.

## Tier 1 — release reliability

### 1.0 v0.24.0 code review findings

Tracked from [v0.24.0 code review](docs/releases/v0.24.0-code-review.md). Fix P0 silent wrong-answer / data-corruption bugs and P1 security / multi-tenancy boundaries before candidate freeze.

#### P0 — Silent wrong answers & data corruption

- [ ] **CR-P0-1 (`ExternalJoinEngine` / `ColumnBatchPartitioning`)** — Pass `caseSensitive` into `HashPartitionNormalized` / `HashPartitionNormalizedUtf8` so recursive columnar repartitioning (`depth >= 1`) matches depth-0 `SET CASE_SENSITIVE OFF` hashing.
- [ ] **CR-P0-2 (`SelectExecutionEngine`)** — Disable `canPrunePostWhere` after `DISTINCT` or `ExternalAggregateEngine` projection so `ProjectRequiredStream` does not null out projected output columns before `WINDOW` / `ORDER BY`.
- [ ] **CR-P0-3 (`SpillStore` Arrow reader)** — Add `TIME` (`TimeSpan`) decoding in `ArrowSpillReader.ConvertArray`, `ExtractValue`, `ExtractSortKey`, and `DecodeArrowString` so spilled `TIME` values do not corrupt into today's `DateTime` or `string`.
- [ ] **CR-P0-4 (`ExternalWindowEngine`)** — Key partition-replay state with `CompoundKey.CreateJoinKey` (fixing case-insensitive strings, decimal scales, and `byte[]` collisions) and remove `IsIntegerValue` `AVG` truncation on Arrow `Int64` batches.
- [ ] **CR-P0-5 (`Evaluator.Fork`)** — Propagate full `EvaluatorOptions`, `MasterPassword`, dataset context, `DateTextOrder`, and `ExecutionPolicy` (`Security:RequireSpillEncryption`) into `PARALLEL` / `PARALLEL FOR` forks.
- [ ] **CR-P0-6 (`TransformStatementHandler`)** — Honor `context.CaseSensitiveComparison` in `BuildGroupKey`, `CompareValues`, `SCD2`, `DEDUPLICATE`, `IMPUTE MODE`, and `BY_GROUP`.
- [ ] **CR-P0-7 (`ExcelDataSource`)** — Preserve untouched worksheets in multi-sheet `.xlsx` writes without synthesizing `"Column1"` / `"_2"` headers, stripping formulas/styles, or applying `NeutralizeFormula` to untouched cells.
- [ ] **CR-P0-8 (`MongodbDataSource`)** — Stop coercing `{...}` / `[...]` `VARCHAR` strings into BSON documents/arrays by default, and handle `decimal` explicitly before `BsonValue.Create`.

#### P1 — Security, multi-tenant isolation & governance

- [ ] **CR-P1-1 (`JobApiEndpoints` / `SchedulerService`)** — Enforce `history.TenantId` and `history.JobId == job.Id` on `POST /api/job-runs/{historyId}/resume` to block cross-tenant checkpoint resume.
- [ ] **CR-P1-2 (`JobApiEndpoints` / `SchedulerService`)** — Thread `CallerIdentity(ctx)` into `ResumeJobAsync` so resumed jobs retain `ToolPrincipal` for governed `EXECUTE TOOL` runs.
- [ ] **CR-P1-3 (`JobApiEndpoints` / `PortalBridge`)** — Prevent tenant-scoped `Admin` / `FleetReader` assertions on Shared Orchestrator from calling `/management/stop`, host-wide `/api/admin/secrets*` and `/api/admin/connections*` (including unscoped `/impact`), or viewing other tenants' `OpenAdmissions` on `/api/fleet/nodes-sandboxes`.
- [ ] **CR-P1-4 (`JobApiEndpoints`)** — Scope `/api/history`, `/api/data-quality/status`, and `/api/data-quality/failures` by tenant (`ITenantJobEvidenceStore` + `TenantId`/`JobId` checks in `FilterReadableJobRowsAsync`) to prevent cross-tenant leakage on job-name collision.
- [ ] **CR-P1-5 (`OrchestratorDataSource` / `OrchestratorConnector`)** — Enforce `SafePath.IsWithinRoot`, `FileSystemPolicyAuthorizer`, and `IncrementOperationCount` on `PUBLISH BUNDLE` / `VALIDATE BUNDLE` / `EXPORT SCRIPT`, and validate `PORTAL_HOST` through `ConnectorPolicyAuthorizer`.
- [ ] **CR-P1-6 (`SpecializedNativeSvgRenderer`)** — Validate data-driven and option-driven colors with `ChartPalette.IsSafePaint` and XML-escape attributes in `TREEMAP`, `SUNBURST`, `SANKEY`, `MAP`, and `MATRIX`.
- [ ] **CR-P1-7 (`FileTransferStatementHandler`)** — Enforce `IncrementOperationCount(OperationType.FileSystem, ...)` on `SEND FILE` / `RECEIVE FILE`, and stage `RECEIVE FILE ... WITH (VERIFY = ON)` to a temp `.part` file before replacing the target.
- [ ] **CR-P1-8 (`rt-layout.ts`)** — Validate the inner URL of `BACKGROUND_IMAGE = 'url(...)'` through `safeImageSrc` instead of passing `url(` strings verbatim.

#### P2 — Concurrency, reliability, cross-platform & performance

- [ ] **CR-P2-1 (`Evaluator.Fork` / `Parallel*Handler`)** — Add fork disposal (`DisposeForkAsync`) to unsubscribe `_logger.OnMessage`, unregister from `_bufferManager`, and clean up fork-private `SpillStore` instances.
- [ ] **CR-P2-2 (`DashboardService` / `rt-charts.ts` / `rt-layout.ts`)** — Synchronize `GetManifestAsync` under `_lock`, abort/revision-gate in-flight `/layout` patches on `renderManifest`, and clean up `matchMedia` listeners in `renderResponsiveLayout`.
- [ ] **CR-P2-3 (`JobDependencyGraphBuilder`)** — Paginate past 1,000 jobs and replace sequential per-job HTTP fan-out with a bulk endpoint or bounded cached fan-out.
- [ ] **CR-P2-4 (`SyncDirectoryStatementHandler`)** — Use case-sensitive `StringComparer.Ordinal` on Linux/S3/Azure/SFTP paths and pass `context.CancellationToken` to `DownloadFileAsync`.
- [ ] **CR-P2-5 (`TransformStatementHandler`)** — Handle `null` elements inside JSON object arrays in `SPLIT`, and skip `TruncateAsync()` on non-relational `IDataSource` targets in `TransformOutputSink`.

### 1.1 Post-release follow-ups

- [ ] Reconcile the v0.23.0 and v0.23.1 release timelines against the
  [release checklist](docs/releases/release-checklist.md). Record candidate, tag, publication and
  Marketplace timestamps. Separate engineering, queue, owner approval and Marketplace waits.
- [ ] **DOC10 VS Code Get Started walkthrough (owner).** On a fresh install of the v0.23.1
  Marketplace build, run `etlsql.getStarted` and verify that the steps open the sample, run it,
  preview the dashboard and open the cookbooks.

### 1.2 Release reliability and merge gates

The v0.23.0 release shipped the CI aggregator, regression routing and contributor tooling.
GitHub still requires the older per-job checks on main, and the v0.24.0 release branch has no
required status checks. [Release reliability plan](docs/architecture/roadmaps/release-reliability-plan.md)

| ID | Remaining work | Depends on | Size |
| :--- | :--- | :--- | :--- |
| RG01 | Require `Merge Gate` on `main` and `release/*` through a GitHub ruleset. Drop the per-job checks it replaces and prove that a PR which skips a required lane is blocked. | — | S |
| RG04 | Verify the first dependency and Action update PRs pass RG01. | RG01 | S |

## Tier 2 — next

### 2.1 PR regression lane

| ID | Remaining work | Depends on | Size |
| :--- | :--- | :--- | :--- |
| RG02 | Retain a hosted failure receipt for a test-only PR with one failing test outside the smoke filters, then verify that the required Merge Gate blocks it. The lane routing and local contract tests already shipped. | RG01 | S |

### 2.2 Portal catalog

Review and validate the existing `feat/st45-paged-studio-catalog` branch before integrating its
two commits. Use the local Portal and Playwright fixtures. The v0.21.0 bounded catalog proof is
the baseline. The branch expands it to visibility before paging, stale-search handling and refresh
under external changes.

| ID | Remaining work and completion evidence | Depends on | Size |
| :--- | :--- | :--- | :--- |
| ST45 | Integrate bounded Studio Home search and paging. Run `StudioCatalogPagingTests` and the 2,500-document `StudioCatalogScaleJourneyTests`. Verify folder and tenant visibility across pages, stale-search rejection and keyboard focus. | — | S review and integration |
| ST46 | Integrate refresh and stale-open recovery. The Portal browser journey covers external create, rename, move and delete and verifies that a stale selection fails clearly while dirty buffers survive. | ST45 | S review and integration |

### 2.3 Hosted client execution

Review the existing branches in dependency order. Run the named fixtures on the combined code
before marking each item done. ST56 has separately reviewable auth, run-recovery and VS Code slices.

| ID | Existing branch | Remaining work and completion evidence | Depends on |
| :--- | :--- | :--- | :--- |
| ST55 | `design/st55-hosted-client-execution` | Review the proposed sign-in and execution contract against the existing implementation. Record decisions on saved revisions, scopes, session storage and sign-out, and lost-response recovery. | Existing Portal and federated Orchestrator identity |
| ST56 | `feat/st56-slice1-portal-native-auth` | Review Portal native-client auth, idempotent run recovery and VS Code integration. Run `NativeClientAuthTests`, `St56HostedAcceptanceFixtureTests` and the Electron hosted smoke. Verify granted and denied runs, expiry, Stop, a single run after response loss, and offline startup. | ST55 |
| ST57 | `feat/st57-tui-hosted-execution` | Review the shared .NET client and TUI integration. Run `HostedClientTests` and `St57TuiHostedLiveTests` for host selection, session reuse and expiry, and granted and denied runs. | ST56 runner contract |
| ST58 | `feat/st58-studio-hosted-execution` | Review desktop Studio integration with `WorkstationHostedTests`. Verify hosted result ownership, session recovery and offline local editing and execution. | ST56 runner contract and ST57 shared .NET client |
| ST59 | `feat/st59-vscode-hosted-jobs-tree` | Review the VS Code jobs and recent-runs tree. Run `St59HostedJobsTreeTests` and the Electron hosted smoke. Verify authorized listings, status, logs, permitted Run and Stop, and Open in Portal. | ST56 and the current stacked branch base |

### 2.4 Paginated report authoring

- [ ] **R15 — Size guided parameter binding for one Portal paginated report (D, 1–2 days).**
  Use the seeded Products report in `StudioPaginatedJourneyTests` in the local Portal browser
  fixture. Locate the two editor rewrites the test uses to connect the category prompt to staged
  data and the report bands. Record the smallest helper change that would make the prompt affect
  rows and totals through Studio, with an estimate and a proposed acceptance test under an ordinary
  author identity. This is one prerequisite for ST03.
  [Beginner acceptance gaps](docs/architecture/decisions/studio-beginner-acceptance-assessment.md#remaining-gaps)

### 2.5 Kitchen-sink dashboard layout

Use the [kitchen-sink report](samples/10_Kitchen_Sinks/report_kitchen_sink.rptsql) as the v0.24.0
acceptance fixture. Start with Overview and use the rest of the report to check for regressions.

- [ ] **Arrange the Overview page in Studio.** Use the KPI strip, region slicer, bar and line
  charts, drill-down and transaction table to test chart placement, row sizing and even spacing.
  Keep the table scrolling inside its tile on a screen-fit page. Preview the layout at
  1440 × 900 and 1280 × 800, then save and reopen the report to verify the arrangement survives
  and the slicer, cross-filter and drill-down still work. Extend the existing
  [screen-fit browser fixture](tests/ETL-SQL.Portal.BrowserTests/FitPageSizingTests.cs).
- [ ] **Pilot the 1:1 painter on BarByRegion and LineTrend.** Once the layout is verified,
  compare the pilot with the current SVGs across those same layouts. Measure unused tile space,
  label readability, resize requests and compressed payload size. Check interactions and dark
  theme in the browser and preserve the existing static export output.
  [Chart painter roadmap](ROADMAP.md#reporting--presentation--client-side-11-gog-chart-painter-fluid-resize-without-letterboxing)

## Tier 3 — if time allows

### 3.1 Performance watch

- [ ] **Unexplained allocation noise.** Smoke join and aggregate allocations vary by 2–3 MB
  between runs and can trip the 2% warning. Standard cube allocation is bimodal, at about
  1,150 or 2,010 MB per sample. Identify the cause.
