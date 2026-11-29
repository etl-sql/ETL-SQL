# ETL-SQL Development TODO List

The execution ledger for v0.24.0 development. Shipped work is recorded in [CHANGELOG.md](CHANGELOG.md)
and the release notes. Deferred work and selection rules are in [ROADMAP.md](ROADMAP.md).

## v0.24.0 Release evidence

At candidate freeze, record evidence for the exact commit using the
[release checklist](docs/releases/release-checklist.md) and the
[enterprise evidence checklist](docs/architecture/decisions/enterprise-release-evidence-checklist.md).
Publication requires the owner's explicit instruction.

### Product communication acceptance on v0.24.0

- [ ] **RC-DOC1 · README cross-source example.** Execute the exact fenced example with synthetic
  SQLite orders and CSV regions. Record the candidate SHA and rows showing two matches and one
  unmatched order with a `NULL` region. Compare the result with the README explanation.
- [ ] **RC-DOC2 · Quickstart and bundled editor.** On a fresh v0.24.0 VSIX install, run the Get Started
  walkthrough. Verify the bundled `MOCKDB()` starter returns 62 orders and 30373.67 total revenue
  for North America in the editor and released CLI. Inspect lineage, open the dashboard, and verify
  the links in the walkthrough. Run the five-minute guide's passing and failing quality checks and
  parameterized filter with the candidate CLI. This carries forward DOC10.
- [ ] **RC-DOC3 · End-to-end lineage.** Run both linked cookbook scripts on the candidate. Query the
  SQLite destination independently for five unique rows. Verify the report traces back to the CSV.
- [ ] **RC-SPEC · Specification workflows.** On the candidate CLI, compile a reviewed synthetic
  contract with date and fixed-width hints. Complete extraction and independently compare accepted
  output and quarantine rows with expected results. Verify rejection without writes for invalid
  single and multi-dataset contracts and verify that PDF trimming produces a PDF. On the installed
  VSIX, use a controlled text provider to verify the compiler handoff, sanitized errors, cancellation,
  and temporary JSON cleanup. Depends on the specification work in §1.3.
- [ ] **RC-CLAIMS · Release copy.** Compare README, onboarding, Marketplace, and release copy with
  the tested artifacts and the scoped controls in §2.7. Record the mode, inputs, output, and version
  for PDF exports and configured security and governance checks. Record support, limitations, and
  evidence for each release-facing claim. Obtain owner approval for public copy and the final package.

## Tier 1 — release reliability

### 1.0 v0.24.0 code review findings

Tracked from [v0.24.0 code review](docs/releases/v0.24.0-code-review.md). Fix P0 silent wrong-answer / data-corruption bugs and P1 security / multi-tenancy boundaries before candidate freeze.

#### P0 — Silent wrong answers & data corruption

- [x] **CR-P0-1 (`ExternalJoinEngine` / `ColumnBatchPartitioning`)** — Pass `caseSensitive` into `HashPartitionNormalized` / `HashPartitionNormalizedUtf8` so recursive columnar repartitioning (`depth >= 1`) matches depth-0 `SET CASE_SENSITIVE OFF` hashing.
- [x] **CR-P0-2 (`SelectExecutionEngine`)** — Disable `canPrunePostWhere` after `DISTINCT` or `ExternalAggregateEngine` projection so `ProjectRequiredStream` does not null out projected output columns before `WINDOW` / `ORDER BY`.
- [x] **CR-P0-3 (`SpillStore` Arrow reader)** — Add `TIME` (`TimeSpan`) decoding in `ArrowSpillReader.ConvertArray`, `ExtractValue`, `ExtractSortKey`, and `DecodeArrowString` so spilled `TIME` values do not corrupt into today's `DateTime` or `string`.
- [x] **CR-P0-4 (`ExternalWindowEngine`)** — Key partition-replay state with `CompoundKey.CreateJoinKey` (fixing case-insensitive strings, decimal scales, and `byte[]` collisions) and remove `IsIntegerValue` `AVG` truncation on Arrow `Int64` batches.
- [x] **CR-P0-5 (`Evaluator.Fork`)** — Propagate full `EvaluatorOptions`, `MasterPassword`, dataset context, `DateTextOrder`, and `ExecutionPolicy` (`Security:RequireSpillEncryption`) into `PARALLEL` / `PARALLEL FOR` forks.
- [x] **CR-P0-6 (`TransformStatementHandler`)** — Honor `context.CaseSensitiveComparison` in `BuildGroupKey`, `CompareValues`, `SCD2`, `DEDUPLICATE`, `IMPUTE MODE`, and `BY_GROUP`.
- [x] **CR-P0-7 (`ExcelDataSource`)** — Preserve untouched worksheets in multi-sheet `.xlsx` writes without synthesizing `"Column1"` / `"_2"` headers, stripping formulas/styles, or applying `NeutralizeFormula` to untouched cells.
- [x] **CR-P0-8 (`MongodbDataSource`)** — Stop coercing `{...}` / `[...]` `VARCHAR` strings into BSON documents/arrays by default, and handle `decimal` explicitly before `BsonValue.Create`.

#### P1 — Security, multi-tenant isolation & governance

- [x] **CR-P1-1 (`JobApiEndpoints` / `SchedulerService`)** — Enforce `history.TenantId` and `history.JobId == job.Id` on `POST /api/job-runs/{historyId}/resume` to block cross-tenant checkpoint resume.
- [x] **CR-P1-2 (`JobApiEndpoints` / `SchedulerService`)** — Thread `CallerIdentity(ctx)` into `ResumeJobAsync` so resumed jobs retain `ToolPrincipal` for governed `EXECUTE TOOL` runs.
- [x] **CR-P1-3 (`JobApiEndpoints` / `PortalBridge`)** — Prevent tenant-scoped `Admin` / `FleetReader` assertions on Shared Orchestrator from calling `/management/stop`, host-wide `/api/admin/secrets*` and `/api/admin/connections*` (including unscoped `/impact`), or viewing other tenants' `OpenAdmissions` on `/api/fleet/nodes-sandboxes`.
- [x] **CR-P1-4 (`JobApiEndpoints`)** — Scope `/api/history`, `/api/data-quality/status`, and `/api/data-quality/failures` by tenant (`ITenantJobEvidenceStore` + `TenantId`/`JobId` checks in `FilterReadableJobRowsAsync`) to prevent cross-tenant leakage on job-name collision.
- [x] **CR-P1-5 (`OrchestratorDataSource` / `OrchestratorConnector`)** — Enforce `SafePath.IsWithinRoot`, `FileSystemPolicyAuthorizer`, and `IncrementOperationCount` on `PUBLISH BUNDLE` / `VALIDATE BUNDLE` / `EXPORT SCRIPT`, and validate `PORTAL_HOST` through `ConnectorPolicyAuthorizer`.
- [x] **CR-P1-6 (`SpecializedNativeSvgRenderer`)** — Validate data-driven and option-driven colors with `ChartPalette.IsSafePaint` and XML-escape attributes in `TREEMAP`, `SUNBURST`, `SANKEY`, `MAP`, and `MATRIX`.
- [x] **CR-P1-7 (`FileTransferStatementHandler`)** — Enforce `IncrementOperationCount(OperationType.FileSystem, ...)` on `SEND FILE` / `RECEIVE FILE`, and stage `RECEIVE FILE ... WITH (VERIFY = ON)` to a temp `.part` file before replacing the target.
- [x] **CR-P1-8 (`rt-layout.ts`)** — Validate the inner URL of `BACKGROUND_IMAGE = 'url(...)'` through `safeImageSrc` instead of passing `url(` strings verbatim.

#### P2 — Concurrency, reliability, cross-platform & performance

- [x] **CR-P2-1 (`Evaluator.Fork` / `Parallel*Handler`)** — Add fork disposal (`DisposeForkAsync`) to unsubscribe `_logger.OnMessage`, unregister from `_bufferManager`, and clean up fork-private `SpillStore` instances.
- [x] **CR-P2-2 (`DashboardService` / `rt-charts.ts` / `rt-layout.ts`)** — Synchronize `GetManifestAsync` under `_lock`, abort/revision-gate in-flight `/layout` patches on `renderManifest`, and clean up `matchMedia` listeners in `renderResponsiveLayout`.
- [x] **CR-P2-3 (`JobDependencyGraphBuilder`)** — Paginate past 1,000 jobs and replace sequential per-job HTTP fan-out with a bulk endpoint or bounded cached fan-out.
- [x] **CR-P2-4 (`SyncDirectoryStatementHandler`)** — Use case-sensitive `StringComparer.Ordinal` on Linux/S3/Azure/SFTP paths and pass `context.CancellationToken` to `DownloadFileAsync`.
- [x] **CR-P2-5 (`TransformStatementHandler`)** — Handle `null` elements inside JSON object arrays in `SPLIT`, and skip `TruncateAsync()` on non-relational `IDataSource` targets in `TransformOutputSink`.

### 1.1 Post-release follow-ups

- [x] Reconcile the v0.23.0 and v0.23.1 release timelines against the
  [release checklist](docs/releases/release-checklist.md). Recorded candidate, tag, publication,
  and Marketplace timestamps with separate engineering, queue, owner approval, and Marketplace wait
  breakdowns in
  [v0.23.0 and v0.23.1 Release Timeline Reconciliation](docs/releases/v0.23-release-timeline-reconciliation.md).
- **DOC10 VS Code Get Started walkthrough (owner).** The v0.23.1 follow-up is covered by
  [RC-DOC2](#product-communication-acceptance-on-v0240) for the v0.24.0 candidate.
- [ ] **README demo GIFs (owner).** Replace or re-record `docs/assets/report-demo.gif`,
  `tui-demo.gif` and `vscode-demo.gif` at README-friendly size with smooth, scripted navigation.
  The current captures are hard to size and read as choppy. Tutorial videos are tracked separately in
  the `ETL-SQL-Media` workspace.
- [x] **Triage six pre-existing Reporting unit failures.** Fixed `DashboardService.CloneManifest` (preserving `[JsonIgnore]` `PlotPlan`/`ResolvedMapFile`/`GeographicGeometry`, `RowDetailKeys` CLR types, and case-insensitive `Options`) and seeded `NativeChartLayoutTests` via `RebuildAsync` (32/32 tests pass). Originally failing on `release/v0.24.0` since before
  the 2.5 work (reproduced at `b1210e30f`): `RowDetailTests.RowDetail_BuildsIndexAndRetainsMetadata`,
  `TableRowAlignmentTests.DefaultSortKeepsRowDetailKeysWithTheirRows`,
  `VisualMappingTests.Card_SparklineColorAndReferenceLine_GeneratesExpectedLayers`,
  `VisualMappingTests.Card_ConditionalValueColor_And_ValueColorOption`,
  `VisualMappingTests.NativeMicroCharts_BuildOneSemanticPlanPerCardAndTableCell`, and
  `NativeChartLayoutTests.DashboardService_CachesByReportVisualTier_AndPreservesInteractionState`.

- [ ] **DOC-ACADEMY-SESSION · Align introductory examples and session guidance.** Document
  when repeatable introductory scripts should opt in with `SET INTERACTIVE_MODE ON;` and
  when explicit resource lifecycle statements are useful. Verify consecutive same-file F5
  in the [Quickstart](docs/guides/onboarding/QUICKSTART.md) and bundled walkthrough.
  Reconcile the [session guide](docs/administration/orchestration/sessions-and-variables.md)
  with the [checkpoint guide](docs/guides/pipelines/script-resilience-and-checkpoints.md)
  on `--session` and explicit `--resume`. Propose editor coverage for full and selected runs
  sharing a session, scoped reset, and opt-in repeat execution. Preserve the engine and
  extension session contracts. The [Academy sample](samples/11_Academy/001_Cross_Source_Join/)
  demonstrates the opt-in workflow.

### 1.2 Release reliability and merge gates

The v0.23.0 release shipped the CI aggregator, regression routing and contributor tooling.
GitHub still requires the older per-job checks on main, and the v0.24.0 release branch has no
required status checks. [Release reliability plan](docs/architecture/roadmaps/release-reliability-plan.md)

| ID | Remaining work | Depends on | Size |
| :--- | :--- | :--- | :--- |
| RG01 | Require `Merge Gate` on `main` and `release/*` through a GitHub ruleset. Drop the per-job checks it replaces and prove that a PR which skips a required lane is blocked. | — | S |
| RG04 | Verify the first dependency and Action update PRs pass RG01. | RG01 | S |

### 1.3 Specification-driven development — v0.24.0

- [x] **SDD1 · Generator correctness.** Date and fixed-width hints remain in source layout comments.
  [PipelineGeneratorTests](tests/ETL-SQL.Tests/App/PipelineGeneratorTests.cs) generated a starter,
  added the extraction query, and independently checked accepted record 101 in the CSV and rejected
  record 202 in `#rejected_data`. The local generator and PDF test selection passed 33/33.
- [x] **SDD2 · Contract parity and compatibility.** Aligned required nullability, single versus multiple
  datasets, enum values, supported connector fields, and evidence objects. The schema and local CLI
  agreed on four accepted and seven rejected fixtures. Regression tests confirmed rejected inputs
  leave new and existing outputs untouched, including a syntax failure in a later module. Recorded canonical
  JSON, tolerated CLI syntax, and migration expectations in the [guide](docs/spec-import/spec-driven-development.md)
  and [Breaking Changes](BREAKING_CHANGES.md).
- [x] **SDD3 · Editor privacy and cleanup.** Per-invocation temporary JSON is removed after the
  compiler closes. [Controlled-provider tests](src/etl-sql-vscode/src/test/generateScriptFromSpec.test.ts)
  passed 16/16 and covered success, failure, cancellation, and sanitized diagnostics. A compiled
  command with bundled instructions also invoked the local CLI against a synthetic provider reply.
  It validated three rows, quarantined two, and produced the expected CSV row. Fresh VSIX installation
  remains part of RC-SPEC.
- [x] **SDD4 · Specification documentation.** The [guide](docs/spec-import/spec-driven-development.md)
  requires developer review, lists editor formats, and describes the provider and sensitive-data
  boundary. It and the [historical release notes](docs/releases/v0.10.0.md) identify `extract-spec`
  output as a best-effort trimmed PDF.
- [x] **SDD5 · Capability wording.** The [README](README.md) and [guide](docs/spec-import/spec-driven-development.md)
  use “Specification-driven development with AI assistance” for the supported workflow. They explain
  best-effort PDF trimming and developer review of AI interpretation. Historical beta changelog entries
  remain. RC-SPEC and RC-CLAIMS own candidate and publication acceptance.

## Tier 2 — next

### 2.1 PR regression lane

| ID | Remaining work | Depends on | Size |
| :--- | :--- | :--- | :--- |
| RG02 | Retain a hosted failure receipt for a test-only PR with one failing test outside the smoke filters, then verify that the required Merge Gate blocks it. The lane routing and local contract tests already shipped. | RG01 | S |

### 2.2 Portal catalog — verified on `release/v0.24.0`

Integrated via PR #140 (`bddc11d7c`) and verified on `release/v0.24.0`:

- [x] **ST45** — `StudioCatalogPagingTests` and 2,500-document `StudioCatalogScaleJourneyTests` passed (4/4 Playwright journeys).
- [x] **ST46** — External create/rename/move/delete refresh and stale-open recovery verified in `StudioCatalogScaleJourneyTests`.

### 2.3 Hosted client execution — verified on `release/v0.24.0`

Integrated via PR #140 (`bddc11d7c`) and verified on `release/v0.24.0`:

- [x] **ST55** — [Sign-in and execution decisions](docs/architecture/decisions/hosted-client-sign-in-and-execution.md) matched to v0.24.0.
- [x] **ST56** — `NativeClientAuthTests`, `St56HostedAcceptanceFixtureTests`, and the Windows Electron hosted smoke passed.
- [x] **ST57** — `HostedClientTests` and live `St57TuiHostedLiveTests` (`ETLSQL_ST57_LIVE=1`) passed.
- [x] **ST58** — `WorkstationHostedTests` passed.
- [x] **ST59** — `St59HostedJobsTreeTests` and the Windows Electron sidebar smoke passed.

### 2.4 Paginated report authoring

- [x] **R15 — Guided parameter binding for Portal paginated reports.**
  Implemented and verified in [R15 guided paginated parameter binding](docs/architecture/decisions/r15-guided-paginated-parameter-binding.md):
  Step 2 filter-column binding onto `&filtered_<table>`, Step 3 data-source selector, same-offset
  `DECLARE`-before-`CREATE DATASET` ordering in `DesignerScriptPatcher`, and ordinary-author
  Playwright proof (`StudioPaginatedJourneyTests`, zero `editor.setValue` rewrites).

- [x] **R16 — Verify paginated detail rows and totals after reopening.** Depends on R15.
  Extended `StudioPaginatedJourneyTests` with both a Portal `Publisher` (with explicit connection
  grant) and Desktop Studio (`WorkstationEditorApp` + disposable `StudioTempWorkspace`) running
  against the same seeded SQLite `Products` fixture (2 categories, 5 rows, known prices: `Hardware`
  = 105, `Electronics` = 180, grand total = 285). Fixed `MatrixPivotBuilder` so row-only group
  summaries (`ROW = Category, VALUE = Price`) aggregate into a single summary column instead of
  falling back to positional column 1 as a `COL` pivot (`MatrixPivotBuilderTests`). Verified
  pre-save/saved/reopened text parity, bindings, every detail row, each group total, and the grand
  total for `All` and `Hardware` after reopening on both hosts.

### 2.5 Kitchen-sink dashboard layout

Use the [kitchen-sink report](samples/10_Kitchen_Sinks/report_kitchen_sink.rptsql) as the v0.24.0
acceptance fixture. Start with Overview and use the rest of the report to check for regressions.

- [x] **Arrange the Overview page in Studio.** Extended
  [FitPageSizingTests.cs](tests/ETL-SQL.Portal.BrowserTests/FitPageSizingTests.cs) with
  `KitchenSinkOverviewStudioLayoutTests` against `samples/10_Kitchen_Sinks/report_kitchen_sink.rptsql`.
  Fixed two `DesignerScriptGenerationService` bugs uncovered by arranging Overview in Studio:
  `GeneratePage` now excludes container children (`KpiRevenue`..`KpiAvgTxn`) from top-level page
  slots, and `BuildStructure` now collapses columns only when identical across all rows so multi-row
  slots (`RegionSlicer`) keep rectangular CSS `grid-template-areas` (`DesignerScriptPatcherTests`).
  Verified save/reopen persistence, screen-fit geometry and internal `TxnTable` scrolling at both
  1440 × 900 and 1280 × 800, live `RegionSlicer` filtering, `BarByRegion` drill-down/cross-filter,
  and non-Overview page regression check (`Trends`).
- [x] **Pilot the 1:1 painter on BarByRegion and LineTrend.** Implemented on branch
  `feat/chart-painter-1to1-pilot` via `ChartRenderPlan` (`ChartRenderPlan.cs`) + `rt-chart-painter.ts`
  and benchmarked in [ChartPainterPilotTests.cs](tests/ETL-SQL.Portal.BrowserTests/ChartPainterPilotTests.cs)
  ([pilot report](docs/benchmarks/chart-painter-1to1-pilot-2026-11-28.md)). Across `1440 × 900` and
  `1280 × 800`, unused tile space dropped from `71.5% / 66.4%` (`BarByRegion`) and `52.9% / 44.0%`
  (`LineTrend`) to **`0.3%`**, effective tick font rose from `3.0–3.5 px` to **`11.0 px`**, resize
  `/layout` requests dropped from `4` to **`0`**, and gzipped payloads shrank by **`41.7%`**
  (`968 B → 564 B`) and **`43.3%`** (`1,674 B → 949 B`). Dark theme, live `BarByRegion` drill-down,
  `RegionSlicer`, and static `PlotPlanSvgRenderer` export output all verified intact.
- [x] **Review of the Overview layout and 1:1 painter.** Fixed:
  `DesignerScriptGenerationService.BuildStructure` collapsed full-width rows to one token
  (`'A / B B C / E D C / F'`), which the runtime pads with `.`, so after a Studio save the KPI strip
  and detail table spanned one column of three. Every row now keeps every surviving column.
  `ChartRenderPlanBuilder` now falls back to `nativeSvg` for encodings the painter does not draw
  (SIZE, SHAPE, OPACITY, X/Y offsets, range channels, JITTER/NUDGE positions, confidence areas), and
  for transposed charts with reference rules, several bar layers or reversed axes. Before this, a
  SCATTER with SIZE lost its bubble sizes and an HBAR lost its GOAL line. Axis titles now follow the
  server precedence (`axis:x:label`). The painter no longer replays the entry fade on every resize
  repaint. It draws data labels on line and point marks, compacts unformatted linear ticks
  (`562834.05` → `563K`), drops the Y spine for a zero line, sizes overlay callouts to their text,
  picks label ink by fill contrast, inherits the report font, and uses the slate theme scale
  (`ChartRenderPlanBuilderTests`). The browser payload budget was re-blessed for the painter
  module (`report-runtime.js` +8.2% raw / +7.9% gzip).
- [x] **Stop shipping both `nativeSvg` and `renderPlan`.** `BrowserDeliveryProjection` now omits `nativeSvg` on the wire whenever `renderPlan` is present (both `Serialize` and `ProjectStoredJson`, fixing camelCase `SemanticFallback` deserialization too); Studio (`studio-data.ts` + Portal `pages/studio.ts`), VS Code (`ReportTab.tsx`), and `ManifestBuilder.ClearHighlightRows` updated while `PdfExporter` and `DesignerSnapshotService` continue using server `PlotPlan`/`NativeSvg` (52/52 unit, 3/3 Chromium, VS Code UI lint/build, browser type/lint/sync clean). Originally: Painted charts still carry the server SVG,
  so the pilot's payload reduction is per chart field, not per manifest. Studio snapshots, the VS Code
  `ReportTab`, `PdfExporter` and the `/layout` patch still read `nativeSvg`; move them off it before
  dropping it for painted charts.

- [ ] **RPT-CHART-FONT-PARITY · Investigate authored label sizes in the offline BAR view.**
  On the Media development build `0.24.0+490fab18429d683b77663e33e3f26d737fb8f521`, add
  AXIS_FONT_SIZE = 44 and DATA_LABELS = ON WITH (POSITION = INSIDE_TOP, FONT_SIZE = 44, COLOR = '#FFFFFF')
  to the onboarding Quickstart RegionalSalesChart OPTIONS. Run
  `ETL-SQL-Report build sales.rptsql --format json --output sales.report.json --strict` and
  `ETL-SQL-Report offline sales.rptsql --output sales.offline.html`. Load the HTML in
  Edge 158.0.4370.45 at a 1760 by 750 CSS-pixel viewport. Inspect computed font sizes under
  `.native-chart-wrapper svg[role=img] text`. The manifest contained both 44 settings,
  while the axis and in-bar value labels measured 11 CSS px. The Media video enlarged the
  generated labels during capture. See the media sibling repository's
  Phase 2C review record (`episodes/phase-2c-product-introduction/REVIEW.md`, section "Code and chart refinement 2026-11-29").
  Reproduce on the release candidate and compare with the server SVG path. Check the documented
  units and precedence. A supported explicit size should take effect in the relevant host,
  or the docs should identify that host's behavior and limitations. Record the finding before
  deciding whether a renderer change is needed.

### 2.6 Reporting & presentation polish (from roadmap)

- [ ] **Remove the headless-browser PDF exporter (S).** v0.24.0 deprecates `PDF_MODE = AUTO |
  HOSTED | BROWSER`, `HOST` and `BROWSER_PATH` and moved the ReportPlayer to `STATIC`: its AUTO
  path printed a blank page. In the next release remove those options from the parser, grammar and
  docs, and delete `BrowserReportPdfExporter` with its DevTools client and process handling.
- [ ] **Static PDF layout flaws (S).** Seen on samples: the tallest bar's value label is dropped
  (`first_dashboard`, East $18,500), and a visual's heading can be left at the bottom of a page
  while its chart starts the next (`custom_statistical_financial_layers`, DistributionAndMean).

- [x] **Composable Visual Card Shell — Slice 1: semantic header & CSS token cascade (S).** Grouped title, subtitle, and in-flow toolbar inside `.visual-header` and content inside `.visual-body` (`rt-visual.ts`, `report-runtime.css`); exposed `HEADER_POSITION = 'TOP' | 'LEFT' | 'BOTTOM' | 'NONE'` (`data-header-position`), `HEADER_BACKGROUND`/`HEADER_BORDER` -> `--visual-header-*`, scoped `--visual-*` card/title/subtitle custom properties, and `--etl-chart-*` SVG tokens with static fallbacks (`rt-chart-painter.ts`, `rt-theme.ts`). Verified in Chromium (`VisualCardShell_HeaderPositionsAndCssTokenCascade_WorkInChromium`, `FitPageSizingTests`, `KitchenSinkOverviewStudioLayoutTests`, `ChartPainterPilotTests`: 6/6 passed), VS Code UI lint/build, and browser asset sync/type/lint gates. Originally: Group
  title, subtitle and in-flow toolbar inside `.visual-header` and content inside `.visual-body`;
  expose `HEADER_POSITION = 'TOP' | 'LEFT' | 'BOTTOM' | 'NONE'` and scoped `--visual-*` /
  `--etl-chart-*` CSS variables with static `#hex` fallbacks for PDF/Markdown exports.
  [Card shell backlog](ROADMAP.md#reporting--presentation--composable-visual-card-shell-css-token-cascade--bookshelf-collapse)
- [x] **Composable Visual Card Shell — Slice 2: bookshelf horizontal collapse (S).** Added `COLLAPSE_DIRECTION = 'AUTO' | 'HORIZONTAL' | 'VERTICAL'` (defaulting `HEADER_POSITION = 'LEFT'` cards to horizontal collapse) in `rt-visual.ts`, `syncGridCollapsedColumns` in `rt-layout.ts` (switching collapsed single-column grid tracks to `auto` so neighboring visuals expand across the freed width without collapsing rows), and `.visual-collapsed-horizontal` vertical spine (`writing-mode: vertical-rl` + expand button) in `report-runtime.css`. Verified in Chromium (`CardShellSlices2And3_BookshelfHorizontalCollapse_AndContainerQueryKpiDensity_WorkInChromium`, 4/4 `FitPageSizingTests` passed). Originally: Allow
  left-header or side-column cards to collapse horizontally into a vertical spine
  (`writing-mode: vertical-rl` title + expand toggle), switching that grid column to `auto` so
  neighboring visuals expand across the freed width.
- [x] **Composable Visual Card Shell — Slice 3: `@container` responsive KPI cards (S).** Tagged `CARD`/`KPI` visuals with `.visual-card-kpi` (`container-type: inline-size` by default, `container-type: size` when authored with explicit `HEIGHT` via `data-fixed-height="true"` + `flex: 0 0 auto`) and added `@container kpi-card` Full (`>= 180×120`), Compact (`<= 179w` or `<= 109h`), and Micro (`<= 119w` or `<= 69h`) density rules with fluid `clamp()` typography in `report-runtime.css`. Verified in Chromium (`CardShellSlices2And3_BookshelfHorizontalCollapse_AndContainerQueryKpiDensity_WorkInChromium`), VS Code UI lint/build, and browser sync/type/lint gates. Originally: Add
  `@container` size breakpoints on `.visual-card` with fluid `clamp()` typography for Full
  (`>= 180×120`), Compact (`< 180w` or `< 110h`), and Micro (`< 120w` or `< 70h`) KPI density
  steps with zero clipping.
- [x] **1:1 Chart Painter — Phase 2 & host parity (M).** Extended `ChartRenderPlan` / `ChartRenderPlanBuilder` (`ChartRenderPlan.cs`) and `rt-chart-painter.ts` to paint `WATERFALL`, `BOXPLOT`, `HEATMAP`, and `FUNNEL` 1:1 in CSS pixels with pre-resolved server colors, connectors, quartile/mean geometry, and funnel/pyramid percentages while keeping unsupported variants (horizontal waterfall/boxplot, notched/violin boxplots, stacked/faceted/geographic charts) on server `nativeSvg`. All four hosts (Portal, ReportPlayer, Studio Preview, VS Code `ReportTab`) share `rt-chart-painter.ts` via synced assets. Verified: 36/36 reporting unit tests (`ChartRenderPlanBuilderTests`, `BrowserDeliveryCompatBreakTests`, `ChartInteractionContractTests`), 5/5 Chromium tests (`FitPageSizingTests`, `ChartPainterPilotTests`), VS Code UI lint/build, and browser sync/type/lint gates. Originally: Verify 1:1 painter parity across Portal,
  ReportPlayer, Studio Preview and VS Code, and extend `ChartRenderPlan` + `rt-chart-painter.ts`
  to the next chart types (`WATERFALL`, `BOXPLOT`, `HEATMAP`, `FUNNEL`).
  [1:1 painter backlog](ROADMAP.md#reporting--presentation--client-side-11-gog-chart-painter-fluid-resize-without-letterboxing)

### 2.7 Product communication and technical documentation — v0.24.0

- [x] **DOC11 · Pass 1 alignment.** [GOALS.md](GOALS.md) owns the eight pillars and engineering
  priorities. [README.md](README.md) leads with familiar SQL and retains the cross-source example,
  `MOCKDB()` quickstart, and lineage recipe. [AGENTS.md](AGENTS.md) describes shared human and AI
  review, developer accountability, and execution boundaries. Candidate reruns are tracked above.
- [x] **DOC12 · Onboarding and Marketplace copy.** Updated the five-minute guide, Getting Started,
  samples, and editor walkthrough and description. Preserved `Octocolee.etl-sql-vscode` and
  command routing. The local CLI confirmed regional aggregates, the deliberate quality failure,
  lineage, profiling, and the parameter override. Walkthrough and spec tests passed. The owner
  approved the copy. RC-DOC2 still covers installed verification.
- [x] **DOC13 · Brand and GitHub About copy.** Added descriptive identities to `TRADEMARK.md` and
  `NOTICE.md` with the existing legal protections intact. The owner approved the About text:
  “A script-first, SQL-first language for data integration, quality, lineage and reporting.
  Human-friendly by design. AI-friendly by design. Powered by Octocolee.” Updating GitHub
  settings requires separate authorization.
- [x] **DOC14 · Counts and scoped claims.** Removed unstable counts from the root and extension
  introductions. Retained test categories and the connector evidence matrix. Scoped claims about
  script deployment, connector operations, AI assistance, and the sandbox. Final copy is RC-CLAIMS.
- [x] **DOC15 · Spill encryption.** Updated the security and setting references. Verified
  `SpillEncryptionTests.SetSpillEncryptionOff_BlockedByDeploymentAndEnterprisePolicy`. Compression
  has a separate setting.
- [ ] **DOC16 · Reporting and PDF.** Corrected the reporting architecture and CLI reference.
  Local static export produced a PDF and mode-routing and option tests passed. Fixed
  `BrowserReportPdfExporter` failure handling and added `BrowserReportPdfExporterTests` (9/9 passed):
  inspects `Page.navigate` `errorText`, `Network.responseReceived` (`status >= 400`),
  `Network.loadingFailed`, `chrome-error://` frame navigation, and `Runtime.evaluate`
  `exceptionDetails` / export readiness state before `Page.printToPDF`; cleans up the temporary
  profile directory on failed launch and premature browser exit; and sanitizes diagnostics/URLs/headers.
  Remaining on candidate: exercise `STATIC`, `AUTO` (including fallback), `BROWSER`, and `HOSTED`
  with a known report and approved installed browser, verify expected content, and record the error
  and cancellation paths.
- [x] **DOC17 · `WHAT_IF` boundaries.** Scoped the docs to guarded operations and live reads.
  Ran the reference's guarded delete and confirmed the following read still returns two rows.
  `WhatIfTests` passed. The independent engine follow-up below remains open.
- [x] **DOC18 · PII identification and masking.** Separated schema suggestions, recorded tags, and
  explicit value masking in the guides and reference. `PiiSchemaScannerTests` and
  `TransformTr09Tests` passed with synthetic inputs.
- [x] **DOC19 · Lineage and governance.** Documented supported capture, remote boundaries,
  session and catalog persistence, and scoped enforcement. Local examples returned expected
  source columns. `ReportPublishingPolicyTests` passed the signed-policy denial and acceptance.
  RC-DOC3 remains open for the exact candidate cross-run recipe.
- [ ] **DOC20 · Media strategy handoff.** Prepared the handoff for owner review. After approval,
  align the separate Media strategy with [GOALS.md](GOALS.md), the [README](README.md), and the
  verified onboarding examples. Media production has a separate approval gate.
- [x] **Preview result loading (P1, v0.24.0).** Guarded destination loading under `WHAT_IF` in
  `ExecStatementHandler` (local dynamic `EXEC ... INTO`) and `ExecuteRemoteBlockStatementHandler`
  (remote-block `IntoTable`, including defense-in-depth inside `LoadIntoTable` / `LoadIntoTableAsync`).
  Verified in `StmtWhatIfTests` (`TestWhatIfLocalExecIntoLeavesExistingTargetUnchanged_AndNormalLoadsRows`,
  `TestWhatIfExecuteRemoteBlockIntoLeavesExistingTargetUnchanged_AndNormalLoadsRows`): existing targets
  and uncreated `#temp` targets remain untouched under `SET WHAT_IF ON`, and normal execution loads
  fresh result rows.

## Tier 3 — if time allows

### 3.1 Performance watch

- [x] **Unexplained allocation noise — root causes identified.** Recorded in
  [Scale Allocation Noise Investigation](docs/benchmarks/scale-allocation-noise-investigation-2026-11-27.md):
  1. Standard `CubeGroupingSets` bimodal allocation (~1,150 vs. ~2,010 MB) is a .NET 10 Server GC
     DATAS (`DOTNET_GCDynamicAdaptationMode=1`) under-count in `GC.GetTotalAllocatedBytes()` when
     heap count scales mid-run (`977–2,058 MB` reported vs. `2,033–2,059 MB` actual via
     `GCAllocationTick`; disappears completely at `DATAS=0`).
  2. Smoke/Standard `ExternalJoin` bimodal jump (~2.9 MB / ~22.3 MB) is `PackedBuildTable`'s
     `ArrayPool<KeyEntry>.Shared` warm-up carryover surviving or getting trimmed on Gen2 GC.
  3. Residual `ExternalAggregate` (~1.4 MB) and `CubeGroupingSets` (~36 MB) spread comes from
     per-process randomized `CompoundKey.GetHashCode()` partition routing (`ReadPartitionForSet`
     re-reading partition 3).
- [x] **Engine-side allocation-noise fixes shipped.** Deterministic FNV-1a/SplitMix64 partition hash +
  schema-backed `__SET_IDX` in `ExternalAggregateEngine` (Smoke `ExternalAggregate` 51.9–52.7 MB,
  -28%; Standard `CubeGroupingSets` 1,441.4–1,442.2 MB, -29%, 0.05% spread, byte-identical
  `spillReadBytes`) and operator-scoped `PackedBuildTable.Pools` in `ExternalJoinEngine` (Smoke
  `ExternalJoin` 76.9–77.6 MB, 0.7 MB spread).
- [ ] **Hosted scale baseline recalibration (after push).** `DOTNET_GCDynamicAdaptationMode=0` is
  now set in `scripts/Test-ScaleCertification.ps1`; run `perf-calibration.yml` after push to capture
  matching hosted baselines for the DATAS fix and the -28%/-29% aggregate/cube allocation reductions.

### 3.2 Conditioned LINE EM nudge

- [x] Extend the single-layer Cartesian LINE report fixture in `ConnectedDecorationTests` and run
  its browser counterpart in `ConnectedMarkSvgTests` with Chromium. Added guarded ChartSpec v14 /
  PlotPlan v17 support for `POSITION = NUDGE (..., UNIT = EM)` on one unstacked Cartesian
  conditioned LINE with linear quantitative primary X/Y scales, `GAP` and `LINEAR` interpolation
  (excluding AREA, BAND/DATA/JITTER, transposition, CONNECT/ZERO, non-linear interpolation,
  categorical COLOR series, facets and multi-layer compositions). Verified path, symbol and caption
  co-movement across resize and axis reversal with raw values, domains and source ownership intact,
  plus missing-coordinate handling, invalid-target rejection, authoring/designer/lineage, PDF,
  Markdown, terminal, conformance and Chromium checks.
  [Connected placement backlog](ROADMAP.md#connected-placement--one-mark-and-one-unit-per-increment)
- [x] **Zero-baseline AREA EM nudge (S).** Added guarded ChartSpec v15 / PlotPlan v18 support (`ChartContractVersions.cs`, `ChartSpec.cs`, `PlotPlan.cs`, `AdvancedChartSemanticValidator.cs`, `ConnectedMarkResolver.cs`, `PlotPlanSvgRenderer.cs`, `PlotPlanTerminalRenderer.cs`) for `POSITION = NUDGE (..., UNIT = EM)` on single-layer unstacked Cartesian conditioned zero-baseline `AREA` (`AREA_BASELINE = ZERO`, linear quantitative primary X/Y, `GAP`, `LINEAR`). Translates upper boundary, baseline, and decorations together across resize and axis reversal while keeping raw values, domains, and source ownership intact; rejects excluded forms. Verified in `ConnectedDecorationTests` (287/287 passed) and Chromium `ConnectedMarkSvgTests`. Originally: Extend single-layer unstacked Cartesian conditioned
  zero-baseline `AREA` (`AREA_BASELINE = ZERO`, linear quantitative primary X/Y, `GAP`, `LINEAR`)
  with `POSITION = NUDGE (..., UNIT = EM)`. Translate upper boundary, baseline and decorations
  together across resize and axis reversal while keeping raw values, domains and source ownership
  intact; reject excluded forms.
- [x] **Ribbon AREA EM nudge (S).** Added guarded ChartSpec v16 / PlotPlan v19 support (`ChartContractVersions.cs`, `ChartSpec.cs`, `PlotPlan.cs`, `AdvancedChartSemanticValidator.cs`, `ConnectedMarkResolver.cs`, `PlotPlanSvgRenderer.cs`, `PlotPlanTerminalRenderer.cs`) for `POSITION = NUDGE (..., UNIT = EM)` on single-layer unstacked Cartesian conditioned ribbon `AREA` (`Y_START`/`Y_END`, no baseline, linear quantitative primary X/Y, `GAP`, `LINEAR`). Translates both authored bounds and decorations together across resize and axis reversal while keeping raw values, domains, and source ownership intact; rejects excluded forms. Verified in `ConnectedDecorationTests` (287/287 passed) and Chromium `ConnectedMarkSvgTests`. Originally: Extend single-layer unstacked Cartesian conditioned ribbon
  `AREA` (`Y_START`/`Y_END`, no baseline, linear quantitative primary X/Y, `GAP`, `LINEAR`) with
  `POSITION = NUDGE (..., UNIT = EM)`. Translate both authored bounds and decorations together
  across resize and axis reversal while keeping raw values, domains and source ownership intact;
  reject excluded forms.

### 3.3 Sandbox metering semantics

- [x] **SA01 — Pin the meaning of scheduled sandbox counters.** Traced one scheduled sandboxed
  attempt end-to-end from the CLI `done` envelope (`EngineRunner.cs`) through
  `DockerSandboxExecutionProvider` / `ProcessJobExecutor.ParseResult` / `SandboxExecutionCoordinator`
  / `SandboxScheduledJobExecutor` to `SchedulerService` and `RelationalTenantMeteringLedger`,
  verified locally against `SchedulerServiceTests.SandboxedTenantJob_AppendsTypedSharedFleetMetering`.
  Recorded attempt identity, status mapping, CPU/peak-memory/spill counter semantics, unavailable-counter
  behavior on timeout/OOM/cancel/missing-envelope paths, and bounded gap proposals with estimates for
  SA02/SA03/SA30 in
  [SA01 Scheduled Sandbox Metering Semantics](docs/architecture/decisions/sa01-scheduled-sandbox-metering-semantics.md).
  [Sandbox metering backlog](ROADMAP.md#sandbox-metering-producer)
- [x] **SA02 — Completed-attempt sandbox metering evidence (M).** Fixed SA01 gaps G1–G5 on the
  existing single-event `TenantMeteringSource.Scheduler` path without adding a duplicate producer:
  uncapped `totalSpillReadBytes`/`totalSpilledBytes` emitted in `EngineRunner.SerializeDoneEnvelope`
  and parsed in `ProcessJobExecutor.ParseResult`; `DockerSandboxAttempt.RunAsync` inspects
  `OOMKilled` on missing-envelope exit and marks `CountersAvailable = false` on OOM/timeout/cancel;
  `SandboxScheduledJobExecutor` preserves `WasCancelled`/`IsAmbiguous`/`RetryAllowed`; and
  `SchedulerService` maps provider cancellations to `Cancelled`, teardown/unavailable-counter runs to
  `Ambiguous`, and pre-start failures to `ConcurrencyUnits = 0` with `usedSandbox = false`. Verified
  on declared `runsc` runtime wiring into `RelationalTenantMeteringLedger` (`SchedulerServiceTests`,
  `DockerSandboxExecutionProviderTests`, `SandboxScheduledJobExecutorTests`, `SandboxExecutionCoordinatorTests`
  77/77 passed; `ProcessJobExecutor` tests 15/15 passed).
- [x] **SA30 — Decide metering delivery failure/retry policy (D).** Recorded in
  [SA30: Metering Delivery Failure and Retry Policy](docs/architecture/decisions/sa30-metering-delivery-failure-and-retry-policy.md):
  pinned observable outage logging and `SchedulerObservability` counters, Orchestrator-owned
  node-local SQLite outbox + exponential-backoff drain replaying through existing `ITenantMeteringLedger.AppendAsync`
  (unchanged ledger schema/API), 7-day / 100k-row retention bounds, unified `historyId == 0`
  deterministic attempt `SourceEventId` across `SandboxAssignmentIdentity` and ledger replay, and
  a 3.0–3.5 day (M) estimate for SA04 with execution admission/authority/outcome invariance.
- [ ] **SA05 — Host-measured sandbox counters (M).** Sandbox CPU and peak memory are still the
  engine's own `done` envelope inside the container. `ParseResult` now discards an envelope that
  contradicts the exit code, but a consistent envelope is still self-reported. Sample the
  container's cgroup CPU and memory from the host (`docker stats` or the cgroup files) and meter
  the host value, keeping the envelope only for engine-internal counters such as spill bytes.

### 3.4 Slopwatch baseline burn-down

Slopwatch 0.5.0 is pinned and gates CI (Build Verification, "Check for new Slopwatch findings"), so
new findings fail the Merge Gate. `.slopwatch/baseline.json` holds the 807 findings that existed when
it was adopted; burn them down here. For each finding, either fix it or keep it with
`[SlopwatchSuppress("SWxxx", "reason")]`. Then refresh the baseline with
`dotnet slopwatch analyze --update-baseline` and the exclusions from
[AGENTS.md §9](AGENTS.md#9-build-test--run), and record the new count. The baseline tolerates line
shifts, but a copied finding fails as new.

- [ ] **SB01 — Production empty catches (286 SW003 in `src/`) (L).** Highest risk: a swallowed
  exception can hide a wrong answer (AGENTS.md §18). Handle, log, or narrow the exception type; keep
  genuine best-effort cleanup with a suppression that says why. Batch by project.
- [x] **SB02 — `dynamic` in production (3 SW021) (S).** Replaced `(decimal)(dynamic)value` / `(TimeSpan)(dynamic)value` in `OracleDataSource.cs` with typed `OracleDecimal` / `OracleIntervalDS` pattern matching and replaced `List<object>` / `((dynamic)v).name` in `TextDocumentHandler.cs` with `ScriptVariableNotification` (updated reflection test in `SystemIntegrationTests.cs`). Refreshed `.slopwatch/baseline.json` (`807 -> 800`, 0 new findings). Verified: `ETL-SQL.LanguageServer.Tests` 476/476 passed, Oracle unit tests 30/30 passed, `dotnet slopwatch analyze --fail-on warning` clean. Originally: `OracleDataSource.cs:448`, `:452` and
  `LanguageServer/TextDocumentHandler.cs:277`. Replace with typed access or document why the
  provider API forces it.
- [ ] **SB03 — Test delays (148 SW004 in `tests/`) (M).** Fixed `Task.Delay`/`Thread.Sleep` waits
  often hide timing bugs. Replace with awaited conditions, `TimeProvider`, or polling with a deadline.
- [ ] **SB04 — Test empty catches (360 SW003 in `tests/`, 4 in `review/`) (M).** Mostly teardown
  cleanup; suppress with a reason or assert the expected exception.
- [x] **SB05 — Test project warning suppression (6 SW005) (S).** Enabled `<Nullable>enable</Nullable>`
  across `ETL-SQL.Tests`, `ETL-SQL.LanguageServer.Tests`, `ETL-SQL.PerfTests`, and `ETL-SQL.Scale.Tests`,
  removed `<NoWarn>CS8632;CS0105</NoWarn>` / `<NoWarn>CS8632</NoWarn>`, and fixed all surfaced
  nullable errors (26 in `ETL-SQL.LanguageServer.Tests`, 206 in `ETL-SQL.Tests`). Refreshed
  `.slopwatch/baseline.json` (`800 -> 789`, including prior `EngineRunner.cs` / `BrowserReportPdfExporter.cs`
  SW003 removals, 0 new findings). Verified: `ETL-SQL.Scale.Tests` and `ETL-SQL.PerfTests` build 0
  warnings/errors, `ETL-SQL.LanguageServer.Tests` 476/476 passed, `ETL-SQL.Tests` builds 0 warnings/errors
  and 287/287 targeted tests passed, `dotnet slopwatch analyze --fail-on warning` clean.
