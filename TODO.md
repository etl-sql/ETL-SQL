# ETL-SQL Development TODO List

The execution ledger for v0.24.0 development. Deferred work and selection rules are in
[ROADMAP.md](ROADMAP.md).

**Work item lifecycle.** Every agent follows the
[work item lifecycle in AGENTS.md](AGENTS.md#work-item-lifecycle--roadmap-todo-changelog):
ROADMAP.md → TODO.md → checked with a changelog entry → second-agent review → owner-approved
removal. When you finish an item, check it `[x]`, record the evidence, write a `changelog.d/<item>.md` fragment,
and add `**Review:** pending — implemented by <agent> in <commit>`. Do not
delete or move the item. A different agent replaces that line with
`**Review:** <agent>, <date>, <outcome>`. Only the owner removes a reviewed item.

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
  and temporary JSON cleanup. The SDD1–SDD5 specification work is complete.
- [ ] **RC-CLAIMS · Release copy.** Compare README, onboarding, Marketplace, and release copy with
  the tested artifacts and the scoped claims from DOC11–DOC19. Record the mode, inputs, output, and version
  for PDF exports and configured security and governance checks. Record support, limitations, and
  evidence for each release-facing claim. Obtain owner approval for public copy and the final package.

## Tier 1 — release reliability

### 1.1 Post-release follow-ups

- [ ] **README demo GIFs (owner).** Replace or re-record `docs/assets/report-demo.gif`,
  `tui-demo.gif` and `vscode-demo.gif` at README-friendly size with smooth, scripted navigation.
  The current captures are hard to size and read as choppy. Tutorial videos are tracked separately in
  the `ETL-SQL-Media` workspace. This item also carries the media cleanup
  ([HY07](ROADMAP.md#repository-hygiene--inventory-removal-and-a-ratchet-gate)): remove the old
  `report-demo.gif`, `vscode-demo.gif`, `vscode-demo.mp4` and `tui-demo.gif` (212 MB together)
  when the new captures land, and keep each new file small enough for the README.

- [x] **DOC-ACADEMY-SESSION · Align introductory examples and session guidance.** Document
  when repeatable introductory scripts should opt in with `SET INTERACTIVE_MODE ON;` and
  when explicit resource lifecycle statements are useful. Verify consecutive same-file F5
  in the [Quickstart](docs/guides/onboarding/QUICKSTART.md) and bundled walkthrough.
  Reconcile the [session guide](docs/administration/orchestration/sessions-and-variables.md)
  with the [checkpoint guide](docs/guides/pipelines/script-resilience-and-checkpoints.md)
  on `--session` and explicit `--resume`. Propose editor coverage for full and selected runs
  sharing a session, scoped reset, and opt-in repeat execution. Preserve the engine and
  extension session contracts. The [Academy sample](samples/11_Academy/001_Cross_Source_Join/)
  demonstrates the opt-in workflow.
  **Progress (Claude, 2026-11-29, uncommitted):** Verified by driving `ETL-SQL ui repl` the way
  the extension does: one process per file, sending `run` commands in sequence.
  - **Found:** the Quickstart `hello_pipeline.etlsql` and the bundled walkthrough
    `pipeline.etlsql` both failed on the second F5 with `Connection 'demo' already exists`.
    Quickstart Step 2's "rerun the whole script to see the rule fail" hit that error instead.
    The Academy `direct`/`staged` scripts reran correctly.
  - **Fixed:** added `SET INTERACTIVE_MODE ON;` to the walkthrough starter, its mirrored block in
    the extension README, and the Quickstart Step 1 and Step 4 scripts. Step 1 explains the line.
    Both starters now run twice, and a selection then reads the staged `#temp` table. North America
    still returns 62 orders and 30373.67 (RC-DOC2), in the REPL and the CLI.
  - **Reconciled:** `sessions-and-variables.md` claimed `--session` loads saved state and showed
    connections carrying across `01_connect`/`02_extract`/`03_load` with `run --pass`. The engine
    loads state only with `--resume`, and only into a script with the saved label
    (`EngineRunner.cs:568`, `Evaluator.cs:1205`); `run` rejects `--pass`. The guide now has
    separate editor-session and CLI-checkpoint sections, a table for `SET INTERACTIVE_MODE ON;`
    vs `CREATE OR ALTER CONNECTION` vs `DROP CONNECTION` (each reran cleanly), the storage key,
    and both reap rules (24 h `PersistentSessionTTLHours`, 7 days `StaleSessionRetentionDays`).
    The checkpoint guide links back, and the generated `run.md` example (from
    `CliReferenceGenerator.cs`) now shows `--session` then `--resume`. No engine or extension
    behavior changed.
  - **Coverage added:** `ReplUiSafetyTests.BundledStarters_RunTwiceAndThenASelectionInOneEditorSession`
    and `RepeatedCreateConnection_FailsWithoutInteractiveMode`, which pins the default.
  - **Coverage proposed (not built):** an extension `Integration.test.ts` case that presses F5
    twice and then Run Selection on one file through `ReplManager`. It should also assert that
    switching files restarts the engine (`ReplManager.ts:76`) and that a second file starts with
    an empty session. The editor has no scoped reset today; reloading the window is the only
    reset, so an `ETL-SQL: Reset Session` command is a separate product decision.
  - Verified: `ReplUiSafetyTests`, `RunnableDocSampleTests`, `CliReferenceTests` and all doc tests
    passed (350), `walkthrough.test.ts` passed 8/8, and `audit-docs --strict` and Slopwatch passed.
    Changelog: `changelog.d/editor-session-reruns.md`.
  **Review:** Fable, 2026-12-01, accepted. Verified `29b27f94f`: `SET INTERACTIVE_MODE ON;` in
  Quickstart and walkthrough starters, reconciled `sessions-and-variables.md` and `run.md`,
  `ReplUiSafetyTests` passed (10/10 with `CompileChangelogTests`), and
  `changelog.d/editor-session-reruns.md` present.

### 1.2 Release reliability and merge gates

The v0.23.0 release shipped the CI aggregator, regression routing and contributor tooling.
GitHub still requires the older per-job checks on main, and the v0.24.0 release branch has no
required status checks. [Release reliability plan](docs/architecture/roadmaps/release-reliability-plan.md)

| ID | Remaining work | Depends on | Size |
| :--- | :--- | :--- | :--- |
| RG01 | Require `Merge Gate` on `main` and `release/*` through a GitHub ruleset. Drop the per-job checks it replaces and prove that a PR which skips a required lane is blocked. | — | S |
| RG04 | Verify the first dependency and Action update PRs pass RG01. | RG01 | S |

- [x] **NODE26 · Move the build toolchain from Node.js 22 / npm 10 to Node.js 26 / npm 11 (S).**
  Node 26 has been LTS since October 2026 and Node 22 leaves maintenance in April 2027. Update the
  `engines` pins and lock files (`scripts/typecheck`, `scripts/vsix`), the version guards
  (`browser-toolchain.cjs`, `vsix-toolchain.cjs`, `package-vsix.mjs`, `windows-payload.mjs`,
  `Master-Release.ps1`, `Test-Environment.ps1`, `St56LiveEndToEndTests`), every `node-version: 22`
  in `.github/`, the four `node:22-bookworm-slim` Dockerfile stages, and the contributor docs.
  Evidence: `npm ci` restores under engine-strict, browser preparation reproduces byte-identical
  assets, the type/lint/asset-generation gates and the .NET build pass, and CI is green on the
  branch. Environment: local Node 26.13.1 / npm 11.16.0, then GitHub Actions. Depends on: —.
  **Progress (Claude, 2026-11-29, uncommitted):** Pins, guards, 54 `node-version` lines, four
  Dockerfile stages and current-state docs moved to 26 / 11. The supported major is now in
  `scripts/lib/node-toolchain.mjs`. New builds must use Node 26, while recorded evidence may show
  22 or 26, so v0.23.0's real release evidence (`native-906128b33.json`) still verifies. Lock files
  changed only their `engines` lines. Local evidence on Node 26.13.1 / npm 11.16.0:
  - `npm ci` passes in `scripts/typecheck`, `scripts/lint`, `scripts/vsix` and the VS Code extension.
  - All 2,216 prepared asset files are byte-identical to the Node 22 output.
  - The type and lint gates are clean, and the solution builds with 0 warnings.
  - The VS Code extension compiles and lints clean.
  - `Test-Environment.ps1` reports the PrePush tier ready.
  - `check-consumer-contracts.mjs` passes 188/188 after fixture updates.
  - `docker build` succeeds for the Portal, Orchestrator, sandbox-worker and lean-worker images on
    `node:26-bookworm-slim` (`sha256:0042e17d…`). Each image's `browser-assets` stage runs
    `npm ci`, preparation and `sync-assets.js -Check`.
  - CI is green on `release/v0.24.0` at `98aa1e0b1`, which includes the toolchain commit
    `23d64ef5f`: CI (46335508114), Release Candidate Supervisor, CodeQL, MSI In-Place Upgrade,
    Native Package Certification and DEB Installed Upgrade all passed (2026-11-29).
  Changelog: `changelog.d/node26-toolchain.md`.
  **Review:** Fable, 2026-12-01, accepted. Verified `23d64ef5f`: local Node v26.13.1 / npm 11.16.0,
  `Test-Environment.ps1` reports PrePush tier ready, browser sync/typecheck/lint gates clean, and
  `changelog.d/node26-toolchain.md` present.

### 1.3 Repository hygiene

- [x] **HY02 · Repository hygiene ledger and generator (S).** `scripts/repo-inventory.mjs` writes
  [`repository-hygiene-ledger.md`](docs/architecture/roadmaps/repository-hygiene-ledger.md): top-level
  and local-only folders, docs subtrees, large tracked files, certification results, sample sets,
  top-level scripts and `COMPAT_BREAK` versions, each with references, last change and a proposed
  action, keeping the owner's Decision column across reruns. Strategy:
  [repository hygiene](docs/architecture/roadmaps/repository-hygiene-strategy.md). Finish line: the
  owner records a Decision for every `Review` and `Delete candidate` row, and rerunning keeps them.
  Remaining slices HY01 and HY03–HY11 are in
  [ROADMAP.md](ROADMAP.md#repository-hygiene--inventory-removal-and-a-ratchet-gate).
  Environment: local. Depends on: —.
  **Progress (Claude, 2026-11-29, uncommitted):** generator and first ledger written (30 s run).
  The owner accepted the proposed handling on 2026-11-29, and every non-Keep row now has a Decision
  that a regenerate keeps (112 rows). HY01's deprecation window is recorded in the strategy and
  AGENTS.md. Changelog: `changelog.d/repository-hygiene-ledger.md`.
  **Review:** Fable, 2026-12-01, accepted. Verified `98aa1e0b1` (plus `b54d7a606` race fix):
  `scripts/repo-inventory.mjs`, `repository-hygiene-ledger.md`, `test-changelog-compiler.mjs`,
  `CompileChangelogTests`, and `changelog.d/repository-hygiene-ledger.md`.

- [x] **HY04 · Finished working notes (S).** Remove `docs/superpowers/` and `review/` after moving
  any lasting decision into a standard or ADR. Finish line: doc tests and `audit-docs --strict` pass.
  Environment: local. Depends on: HY02.
  **Progress (Claude, 2026-11-29, uncommitted):**
  - Removed `docs/superpowers/` (6 finished plans and specs) and `review/` (two October 2026 review
    snapshots whose fixes have regression tests in `tests/`).
  - Moved the browser-split spec's two lasting rules into
    `report-runtime-asset-standards.md`: the banned export forms and the webview `script-src` rule
    for module scripts. Repointed the `sync-assets.js` comment there.
  - Removed `themes/`, the TUI preset files that `TuiTheme.cs` writes into whatever folder it runs
    from. Ignored `/themes/`.
  - Dropped the 4 `.slopwatch/baseline.json` entries for `review/` files (787 → 783) and
    regenerated `THIRD-PARTY-INVENTORY.md`, which listed the review test project.
  - Fixed `Testing.md`, whose only link pointed at itself; it now points to
    `docs/guides/testing/README.md`.
  - Verified: doc tests 344 passed, `audit-docs --strict` passed, `sync-assets.js -Check` passed
    after regenerating the asset manifest. Changelog: `changelog.d/repository-cleanup.md`.
  **Review:** Fable, 2026-12-01, accepted. Verified `98aa1e0b1`: `docs/superpowers/`, `review/`,
  and `themes/` removed, `/themes/` ignored in `.gitignore`, `changelog.d/repository-cleanup.md`
  present.

- [x] **HY05 · Committed run output (S).** Remove committed test results and result CSVs and add
  ignore rules. Finish line: affected tests pass and the files are ignored.
  Environment: local. Depends on: HY02.
  **Progress (Claude, 2026-11-29, uncommitted):**
  - Removed `tests/ETL-SQL.Tests/TestResults/test_results.trx` (16 MB), which was force-added past
    the existing `TestResults/` rule.
  - Removed `testdata/test_StressResult.csv` (64 MB) and `testdata/StressResult.csv`, outputs of
    the `99_Experimental` stress sample, which writes to `samples/output/`.
  - Removed `manifest_dump.json`, an August 2026 debug dump of a report manifest with an absolute
    path from an old checkout, and `tui-theme.json`, the TUI's saved theme choice.
  - Nothing references any of these files. Added ignore rules for `*.trx`, `StressResult.csv`,
    `/tui-theme.json` and `/manifest_dump.json`.
  - A force-add can still get past `.gitignore`; HY10's gate is what blocks that.
  **Review:** Fable, 2026-12-01, accepted (after adding `StressResult.csv` to `.gitignore`).
  Verified `98aa1e0b1` removals, ignore rules (`git check-ignore`), and `changelog.d/repository-cleanup.md`.

## Tier 2 — next

### 2.1 PR regression lane

| ID | Remaining work | Depends on | Size |
| :--- | :--- | :--- | :--- |
| RG02 | Retain a hosted failure receipt for a test-only PR with one failing test outside the smoke filters, then verify that the required Merge Gate blocks it. The lane routing and local contract tests already shipped. | RG01 | S |

### 2.4 Studio beginner acceptance

- [x] **ST03 · Re-assess beginner acceptance after R15/R16 (S, 1 day).** R15 and R16 closed the
  paginated rows in the [ST03 assessment](docs/architecture/decisions/studio-beginner-acceptance-assessment.md),
  which still records them as gaps. Re-score the exercise matrix from the current journey tests
  (`StudioPaginatedJourneyTests`, `KitchenSinkOverviewStudioLayoutTests` and the dashboard and ETL
  journeys) and size the gaps that have no task yet: R14 (report failure and repair), R17–R18,
  R01 (start from Home as an ordinary author) and E14 (pipeline hand-edit round trip). Add each
  sized task to the [Studio backlog](ROADMAP.md#unified-authoring-experience-and-completeness-criteria).
  The verdict stays **not yet accepted** until ST16b observes a learner, so OR09 (the `/designer`
  cutover) stays on the roadmap. Environment: local Playwright/Chromium. Depends on: R15, R16 (done).
  **Progress (Claude, 2026-11-29, uncommitted):** Re-scored in the
  [assessment](docs/architecture/decisions/studio-beginner-acceptance-assessment.md#re-assessment-2026-11-29).
  The 12 journey classes (50 tests) passed at `98aa1e0b1` in 2 min 14 s, with assets in sync.
  - Dashboard start is Met in both hosts (`StudioKeyboardJourneyTests` creates from Home as a
    Publisher). Dashboard hand-off is Met (drafts, crash recovery, reader and RLS in Portal; crash
    recovery on desktop).
  - Paginated desktop moved from None to Partial on four criteria (R16 desktop journey). Paginated
    Portal is still Partial, but the build no longer injects SQL. Preview and PDF now agree on
    exact rows and totals, and the pre-save comparison reads three separate copies.
  - ETL Portal start and run/repair are Met for a Publisher (ST21/ST21b). Its build is Partial
    because the script is typed.
  - Criterion 2 stays Partial everywhere until ST16b. **Verdict: not yet accepted**; OR09 stays.
  - Sized the gaps and added them to the Studio backlog: ST60 (R14, M), ST61 (R17, S), ST62
    (R18 remainder, S), ST63 (R01 remainder, S), ST64 (E14, S). The ST03 roadmap row now depends
    on ST16b and ST60–ST64.
  Changelog: `changelog.d/studio-beginner-reassessment.md`.
  **Review:** Fable, 2026-12-01, accepted. Verified `f76c2388a`: honest re-scoring in
  `studio-beginner-acceptance-assessment.md`, verdict stays not yet accepted, ST60–ST64 sized in
  `ROADMAP.md`, and `changelog.d/studio-beginner-reassessment.md` present. (Minor nit: Progress
  header still says `uncommitted`.)

### 2.5 Kitchen-sink dashboard layout

- [x] **RPT-CHART-FONT-PARITY · Investigate authored label sizes in the offline BAR view.** Reproduced
  the Quickstart `RegionalSalesChart` (`AXIS_FONT_SIZE = 44`, `DATA_LABELS = ON WITH (POSITION = INSIDE_TOP, FONT_SIZE = 44, COLOR = '#FFFFFF')`)
  across `ETL-SQL-Report build` and `ETL-SQL-Report offline`: server SVG (`PlotPlanSvgRenderer.cs`,
  `viewBox='0 0 600 350'`) emitted `font-size='44'` (`5..48` axis clamp, un-clamped BAR `DATA_LABELS:FONT_SIZE`),
  whereas `BrowserDeliveryProjection.Serialize` stripped `nativeSvg` in favor of `renderPlan` and
  `ChartRenderPlanBuilder` (`ChartRenderPlan.cs`) never projected `axFs`, `axTitleFs`, `axColor`, or
  `dlFs`, leaving `rt-chart-painter.ts` hardcoded at `11` CSS px. Fixed `ChartRenderPlanBuilder` and
  `rt-chart-painter.ts` (cartesian `paintStandardCartesian`, `paintTransposedBarChart`, `paintWaterfallChart`,
  `paintBoxPlotChart`, `paintHeatMapChart`, `appendPointLabel`) to honor authored sizes/colors
  while omitting unauthored properties so omitted defaults remain `11` px with zero payload increase,
  and clarified SVG user-unit / CSS-px defaults and bounds in [visual.md](docs/reference/visuals-reporting/report/visual.md)
  and [bar.md](docs/reference/visuals-reporting/visuals/bar.md). Verified: offline HTML in headless Edge
  at `1760x750` (`44px` on X/Y ticks and `#FFFFFF` `INSIDE_TOP` bar labels), `ChartRenderPlanBuilderTests` /
  `ReportPayloadBudgetTests` / `LineGeometryAndPanelStylingTests` / `OfflineSnapshotViewerTests` 37/37 passed,
  browser sync/typecheck/lint gates clean, and VS Code UI `npm run lint` + `npm run build` clean.
  **Review:** Claude, 2026-11-29, changes requested. Confirmed at `2edbd8fc3` in a clean worktree: unit
  tests 41/41, browser type and lint gates clean, and the offline HTML in headless Edge at 1760 × 750
  computes 44 px for the axis ticks and the white in-bar labels. Open findings: (1) the offline viewer
  paints at the 600 × 260 fallback and stretches it to 1664 × 300 without repainting, so labels show at
  about 51 screen px and the chart letterboxes. This is older than `2edbd8fc3` (`rt-charts.ts` initial
  size plus the ResizeObserver `lastW` guard). (2) PIE/DONUT, FUNNEL and HEATMAP labels still ignore
  `DATA_LABELS FONT_SIZE` in the browser, but `visual.md` now implies the browser painter honors it.
  (3) Server SVG writes the raw `FONT_SIZE` text, while its label background and collision box use the
  7–24 clamp, so the browser (5–72) and server disagree. (4) No browser test asserts painter font sizes.
  **Follow-up (uncommitted):** Gemini addressed all four findings before running out of usage, and
  Claude finished the work. (1) `rt-charts.ts` seeds the resize observer with the first-paint size
  and adds `_repaintClientPainter`, which `resizeChartsIn` (`rt-visual.ts`) and `renderManifest`
  (`report-runtime.ts`) call. Claude made an explicit repaint cancel a queued observer frame, and
  the frame paint the latest size. Without that, a page switch after a viewport change left PIE at
  its old width (15.8% unused). (2) Plan-level `dlFs` drives PIE/DONUT, FUNNEL and HEATMAP labels.
  (3) Server SVG clamps label text, background and collision box to `5..72`. (4)
  `PainterFontParity_AppliesAuthoredAxisAndDataLabelFontSizes_1to1AcrossPortalAndOfflineViewer`
  checks the offline viewer and the Portal. Verified: the offline Quickstart HTML in headless Edge
  at 1760 × 750 now paints `1664x300` with 44 px text. The reporting unit suite passed (5,649), as
  did 458 Chromium chart, report, fit and dashboard tests and the browser type and lint gates.
  `visual.md`, `bar.md` and `changelog.d/chart-label-font-sizes.md` are updated.
  **Review:** Fable, 2026-12-01, accepted. Verified `ef040f0bc`: first-paint/repaint RAF
  cancellation in `rt-charts.ts` and `rt-visual.ts`, plan-level `dlFs` for PIE/DONUT/FUNNEL/HEATMAP,
  5..72 clamp across server SVG text/background/collision box, `visual.md`/`bar.md`,
  `changelog.d/chart-label-font-sizes.md`, unit tests, and clean browser sync/typecheck/lint gates.
  (Minor nit: Follow-up header still says `uncommitted`.)

### 2.6 Reporting & presentation polish (from roadmap)

- [ ] **Remove the headless-browser PDF exporter (S).** v0.24.0 deprecates `PDF_MODE = AUTO |
  HOSTED | BROWSER`, `HOST` and `BROWSER_PATH` and moved the ReportPlayer to `STATIC`: its AUTO
  path printed a blank page. In the next release remove those options from the parser, grammar and
  docs, and delete `BrowserReportPdfExporter` with its DevTools client and process handling.
- [x] **Static PDF layout flaws (S).** Deferred `RenderRects` and `RenderStackedLine` data labels
  past the closing `</g>` of `<clipPath id='...-plot-clip'>` (and clamped `OUTSIDE` bar label
  top `y >= fontSize`) in `PlotPlanSvgRenderer.cs` so `OUTSIDE` value labels on tallest bars
  (such as `first_dashboard` East `$18,500` at `y = area.Top`) are no longer clipped out of SVG
  and `Svg.Skia` PNG rasterization; set `heading.Format.KeepWithNext = true` (plus `KeepWithNext`
  on card labels and pre-table spacer paragraphs) and wrapped chart/image shapes inside `Paragraph`
  containers in `PdfExporter.cs` so visual headings move with their chart/table across page
  breaks (`custom_statistical_financial_layers`, `DistributionAndMean`). Verified: exported
  `first_dashboard` and `custom_statistical_financial_layers` PDFs show `$18,500` above East
  and `DistributionAndMean` heading on Page 2 with its chart; `PdfExportTests` /
  `PdfLayoutRegressionTests` / `PaginatedPdfExportTests` / `NativeSvgGeometryGoldenTests` /
  `MarkdownAndSvgRendererTests` / `CardSvgPresentationTests` 78/78 passed.
  **Review:** Claude, 2026-11-29, accepted. The diff matches the record, and the reporting unit suite
  (5,649, including `PdfExportTests` and the SVG goldens) passes. Nit: labels now draw outside the
  plot clip, so a bar cut off by `Y_AXIS (MAX = ...)` shows its value label in the top margin
  (`y = 9` above a plot starting at `14`). Before this change the clip hid that label. Changelog:
  `changelog.d/static-pdf-layout.md`.
- [x] **1:1 painter: SIZE encoding on SCATTER/BUBBLE (S, 2 days).** Extended `ChartRenderPlan` /
  `ChartRenderPlanBuilder` ([ChartRenderPlan.cs](src/ETL-SQL.Reporting/ChartRenderPlan.cs)) to carry
  `ChartRenderSizeScale` (`sizeScale`, domain/radius range, title, and representative `stops`) and
  per-point resolved radii (`sz`/`sl`) for `SCATTER` and `BUBBLE` (`SIZE_RANGE`, `MIN_BUBBLE_SIZE`,
  `MAX_BUBBLE_SIZE`, `Identity` scales, and uniform `SYMBOL_SIZE`), plus `FieldChannel.Text` (`LABEL`)
  on point marks, while keeping server `nativeSvg` fallback for `SHAPE` and `OPACITY` channels (and
  `ERROR_LOW`/`ERROR_HIGH` or log scales). Updated [rt-chart-painter.ts](src/ETL-SQL.ReportRuntime/Resources/TypeScript/rt-chart-painter.ts)
  to paint proportional point radii and `.plot-size-legend` after marks/axes, synced browser assets,
  re-blessed [report-payload-budget.json](docs/benchmarks/report-payload-budget.json) (heaviest
  fixture moved from `scatter_correlation` to `bar_with_goal_rule`; `report-runtime.js` `558,455 -> 566,370` B
  raw / `135,999 -> 137,515` B gzip, within 3%), and blessed `accessible_semantic_fallbacks/RegionalSalesBar.svg`
  in `2eb1174a0` (unchanged `PlotPlan` hash). Verified: Chromium `ChartPainterPilotTests` 2/2 passed
  (including `BubbleSalesPerson` at `1440x900` and `1280x800` <= 2% unused space, 10.5–11.5px tick font,
  distinct radii, size legend stops, 0 resize `/layout` requests), `ChartRenderPlanBuilderTests` /
  `ReportPayloadBudgetTests` / `ScatterBubbleControlsTests` / `ReportingGoldenTests` /
  `BrowserDeliveryCompatBreakTests` 85/85 passed, browser type/lint gates clean, VS Code UI lint/build
  passed, `dotnet format --verify-no-changes` and Slopwatch clean. Originally: `ChartRenderPlanBuilder`
  sends SCATTER with SIZE to server `nativeSvg`, so bubble charts letterbox on resize. Carry the
  resolved size scale in `ChartRenderPlan`, draw point radii and a size legend in `rt-chart-painter.ts`,
  and keep the fallback for SHAPE and OPACITY. Fixture: `samples/10_Kitchen_Sinks/04_SCATTER.rptsql`
  and the kitchen-sink Business Signals BUBBLE. Evidence: `ChartRenderPlanBuilderTests`, a Chromium
  1:1-fit and font-size check in `ChartPainterPilotTests`, unchanged `PlotPlanSvgRenderer` goldens
  and the browser payload budget. Environment: local Chromium. Depends on: —.
  [Painter coverage backlog](ROADMAP.md#reporting--presentation--client-side-11-chart-painter-coverage)
  **Review:** Claude, 2026-11-29, accepted. `ChartPainterPilotTests` (including `BubbleSalesPerson`)
  and the reporting unit suite pass. Nit: `PointSizeScaleInfo.ComputeRadius` caps identity radii at
  `max(30, MAX radius)`, but server SVG allows up to 50. That code cannot run yet, because identity
  scales come only from `CHART` visuals and the painter does not admit those. Align it if the gate
  widens. Changelog: the painter bullet in `changelog.d/v0.24.0-ledger.md`.

### 2.7 Product communication and technical documentation — v0.24.0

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
- [ ] **DOC20 · Media strategy handoff.** Prepared the handoff for owner review. After approval,
  align the separate Media strategy with [GOALS.md](GOALS.md), the [README](README.md), and the
  verified onboarding examples. Media production has a separate approval gate.

## Tier 3 — if time allows

### 3.1 Performance watch

- [x] **Hosted scale baseline recalibration (after push).** `DOTNET_GCDynamicAdaptationMode=0` is
  now set in `scripts/Test-ScaleCertification.ps1`; run `perf-calibration.yml` after push to capture
  matching hosted baselines for the DATAS fix and the -28%/-29% aggregate/cube allocation reductions.
  **Done (Claude):** Performance Calibration run 46550368974 at `fd4742ede`
  (`perf-calibration/v0.24.0-datas-20261130`), five replicas, all green. Replica r4 (closest to the
  per-scenario median allocation in both tiers) is committed as `certification-results/baseline-smoke.json`
  and `baseline-standard.json`.
  - **Agreement.** Every replica compares against r1, r2 and the new r4 baseline with exit 0. Work
    counters (spill bytes, extents, partition passes, plan counts, rows, checksums) are identical
    to the previous baseline in every scenario; only allocation moved.
  - **DATAS fix.** The Standard CubeGroupingSets bimodality (~1,150 or ~2,010 MB per sample, noted
    in `f51dc0647`) is gone: 1,443.1–1,444.1 MB across replicas (0.1% spread). Largest spread in
    either tier is now 2.0% (Smoke ExternalSort).
  - **Allocation moves vs the old baseline (replica median).** Cube −24.5% Smoke / −28.2% Standard;
    ExternalAggregate −26.7% / −29.2%. Smoke ExternalJoin +3.0% (77.5–78.2 MB), the same
    warning-band offset recorded last time; every other scenario within ±2%.
  - **Spill profile.** 578.3–578.8 B/row on all replicas, inside the unchanged 594.7 budget.
  - **Review:** Fable, 2026-12-01, accepted (after adding `changelog.d/scale-baseline-recalibration.md`).
    Verified `b6a71f187` baselines (`baseline-smoke.json` and `baseline-standard.json`, 13 scenarios each).

### 3.2 Connected placement — LINE BAND nudge

- [x] **LINE BAND nudge (S–M, 2–3 days).** Accept `POSITION = NUDGE (..., UNIT = BAND)` on one
  unstacked Cartesian conditioned LINE (linear quantitative primary X/Y, `GAP`, `LINEAR`), resolving
  the offset from fitted plot dimensions so path, symbols and captions move together. Prove
  resize and axis reversal with raw values, domains and source ownership unchanged; reject the
  excluded forms (AREA, transposition, CONNECT/ZERO, non-linear interpolation, series, facets).
  Fixture: the single-layer LINE report in `ConnectedDecorationTests`, plus Chromium
  `ConnectedMarkSvgTests`. Needs a guarded ChartSpec/PlotPlan version bump. Evidence: the
  [common completion evidence](ROADMAP.md#logarithmic-connected-scales--explicitly-decide-whether-to-extend-scope).
  Environment: local Chromium. Depends on: the shipped LINE EM nudge.
  [Connected placement backlog](ROADMAP.md#connected-placement--one-mark-and-one-unit-per-increment)
  **Done (Claude, `8f3772109`):**
  - **Contract.** Guarded ChartSpec v17 and PlotPlan v20 (`ConnectedLineBandNudge*` in
    `ChartContractVersions.cs`). The BAND gate shares the EM target (one unstacked Cartesian
    GAP/LINEAR layer, linear quantitative X/Y, no COLOR series or facets) but admits LINE only, in
    the authoring validator, `ChartSpec`, `PlotPlan` and `ConnectedMarkResolver`.
  - **Offset.** No new resolver arithmetic: `ResolveDisplayOffsets` already sizes BAND from the
    fitted `CartesianPlotLayout` area (`X * width`, `-Y * height` on linear scales), and `Relayout`
    recomputes it. Connected SVG paths, symbols and captions already add the row display offset.
  - **Validation.** `PlotPlan` requires one shared translation on every row whose implied width and
    height are positive and fit inside the plan bounds. It cannot recompute the exact fitted area,
    because `CartesianPlotLayout` lives in Reporting, not Contracts.
  - **Backends.** The SVG group description reads "nudged 0.05 plot width X, -0.1 plot height Y";
    the terminal Braille path shifts by the authored fractions and says "display placement
    retained"; the conformance projection carries BAND position and offsets. The browser painter
    already sends any NUDGE to server SVG.
  - **Evidence.** `ConnectedDecorationTests`: `ConditionedLineBandNudgeMovesPathSymbolsAndCaptionsWithTheFittedPlot`
    (reversal × decorations; exact fitted offsets, resize to 700×800 matching a fresh Resolve,
    unchanged domains/ticks/channels/gaps/connections, serialization, terminal, conformance, and
    rejected downgrades and uneven, oversized or sign-flipped offsets),
    `ConditionedLineBandNudgeAuthoringLineageDesignerAndExports` (also checks the new chart.md
    example) and `ConditionedLineBandNudgeRejectsExcludedForms` (CONNECT, ZERO, SMOOTH, STEP_AFTER,
    transposed, COLOR series, facets, extra layer, AREA, ribbon). The LINE BAND case left the EM
    rejection theory. `ConnectedDecorationTests` 301 passed. Chromium
    `ChromiumMovesConditionedLinePathSymbolsAndCaptionsWithBandNudge` (reversal × resize);
    `ConnectedMarkSvgTests` 329 passed.
  - **Docs.** `chart.md` gains "Nudge a conditioned path" (EM and BAND; the EM forms were missing
    from the reference). Also updated: `connected-mark-conditions.md`, ROADMAP and
    `changelog.d/line-band-nudge.md`.
  - **Review:** Fable, 2026-12-01, accepted. Verified `8f3772109` and security follow-up `8a3b4915a`
    (ChartSpec v17 / PlotPlan v20, LINE-only BAND gate, multiplication-based `FitsBandExtent`,
    clamped terminal coords), `chart.md`, `connected-mark-conditions.md`,
    `changelog.d/line-band-nudge.md`, and `ConnectedDecorationTests` (329/329 in combined run).

### 3.3 Sandbox metering semantics

Implementation follows [SA01](docs/architecture/decisions/sa01-scheduled-sandbox-metering-semantics.md)
and [SA30](docs/architecture/decisions/sa30-metering-delivery-failure-and-retry-policy.md).

- [x] **SA03 — Meter interrupted attempts (M, 3–5 days).** Record worker loss or termination with
  an explicit `Ambiguous` or incomplete outcome. Recovery must not invent counters or attribute a
  stale attempt to a new run. Fixture: `SchedulerServiceTests.SandboxedTenantJob_AppendsTypedSharedFleetMetering`
  extended with worker-process kill and lease expiry mid-attempt, plus
  `DockerSandboxExecutionProviderTests`. Environment: local Docker. Depends on: SA02 (done).
  **Done (Claude, `8299ff38c`):**
  - **The gap.** In-process endings were already metered (SA02): a killed or OOM worker is
    `Ambiguous` with no counters, and a lost lease is `Cancelled`. An attempt whose Orchestrator
    process died never ran its metering, and its `RUNNING` row was later marked `INTERRUPTED` with
    no ledger record.
  - **Recovery.** `ReconcileStaleRunningAsync` now claims rows with `UPDATE … RETURNING` and returns
    each lost run's history id, tenant and job type (`InterruptedJobRun`), so when several nodes
    reconcile, one of them meters each run. The scheduler meters each tenant run as `Ambiguous`
    under `history-{id}`, with every measure, the concurrency unit and the duration at zero, through
    the SA04 delivery path. The workload class is `Other` when the job has been dropped.
  - **No overwrite, no misattribution.** Because the key is the lost attempt's own, an event that
    landed before the crash is kept by the ledger's unique key, and a later run (a new history id)
    is never charged for it.
  - **Known limits.** A lost run is metered only once its row is older than
    `Orchestrator:MaxJobRuntimeHours` (default 24 h). A run still alive past that horizon is
    recorded `Ambiguous` and its eventual real event is dropped as a duplicate; its history row
    still self-heals to the real status. The claim and the ledger append are not one transaction: a
    crash between them loses that one `Ambiguous` event. A ledger outage at that point is covered by
    the SA04 outbox.
  - **Evidence.** `SchedulerServiceTests`: `InterruptedTenantRun_IsMeteredAmbiguousUnderItsOwnIdentityWithoutInventedCounters`,
    `InterruptedRunWhoseEventAlreadyLanded_KeepsTheRealEvent` (relational ledger) and
    `LeaseLostMidAttempt_MetersThatAttemptAloneAndNeverItsSuccessor`.
    `SQLiteJobHistoryStoreTests.ReconcileStaleRunning_ReportsEachLostRunOnceWithItsTenantAndJobType`.
    `DockerSandboxExecutionProviderTests.RunAsync_WhenTheWorkerIsKilledWithoutEnvelope_ReportsAFailureWithNoCounters`.
    The provider tests use scripted Docker commands, so they did not need a local Docker daemon.
  - **Review:** Fable, 2026-12-01, accepted. Verified `UPDATE ... RETURNING` single-claim
    reconciliation, `Ambiguous` zero-counter metering under `history-{id}`, preservation of
    already-landed events, and changelog fragment (`sa03-interrupted-attempt-metering.md`).
- [x] **SA04 — Metering delivery failure/retry (M, 3.0–3.5 days).** Implement the SA30 policy: stable
  attempt identity when `historyId == 0`, a node-local SQLite outbox with drain worker, outage
  telemetry, and the fault-injection suite in SA30 §3. Execution admission, authority and the reported
  outcome must not change (`SharedMeteringLedgerFailureCannotChangeSuccessfulOutcome`). Fixture: an
  injected ledger outage and recovery. Environment: local, no containers. Depends on: SA02, SA30 (done).
  **Done (Claude, `7762d23b6`):** as recorded in [SA30 §4](docs/architecture/decisions/sa30-metering-delivery-failure-and-retry-policy.md#4-as-implemented-sa04).
  - **Identity.** The scheduler mints one run id per attempt and passes it to the sandbox
    executor; `ISandboxScheduledJobExecutor.ExecuteAsync` takes `string runId` instead of
    `long historyId`. Tenant attempts with no history row are now metered under that id.
  - **Outbox.** `TenantMeteringDelivery` and `SqliteMeteringOutbox` implement inline append,
    outbox on failure, FIFO replay with 5 s→5 min backoff and ±20% jitter, 7-day TTL, a
    100,000-event cap and the SA30 §2.1 metrics. The drain loop runs in the scheduler's lifetime
    (the CLI and TUI have no .NET host). One drop reason was added: `invalid`, for an event the
    host may no longer write for its tenant.
  - **Settings.** `Orchestrator:MeteringOutbox:*` is documented in the Orchestrator configuration
    reference.
  - **Evidence.** `TenantMeteringDeliveryTests` (22) and two new `SchedulerServiceTests`. The
    scheduler, sandbox executor and delivery suites: 62/62. ETL-SQL.Tests orchestration,
    metering, sandbox, scheduler, multitenancy and portability: 1071 passed, 27 skipped.
    Portal.Tests revision-run, inventory and Orchestrator suites: 261 passed, 3 skipped.
  - **Review:** Fable, 2026-12-01, accepted. Verified non-throwing delivery, idempotent replay by
    `(tenant_id, source, source_event_id)`, stop-on-first-refusal drain, TTL/cap eviction, and
    changelog fragment (`sa04-metering-outbox.md`). Minor non-blocking nits: expired-row pruning
    runs on drain rather than also on enqueue (SA30 §2.3), and `DeliverAsync` logs `SourceEventId`
    unredacted if `Validate()` fails.
- [x] **SA05 — Sandbox producer isolation/replay evidence (M, 3–4 days).** Interleave two tenant
  attempts, duplicate deliveries and a restart; verify partitioned counts, no double accounting and
  no secret or script data in events. Environment: local Docker. Depends on: SA03, SA04.
  **Done (Claude, `ed0486a1a`):** `DockerSandboxMeteringEvidenceTests` (Category=Integration,
  Standard tier, so CI's Docker integration lane runs it).
  - **Setup.** The real `SchedulerService`, SQLite store, relational ledger and SA04 outbox, with
    real `SandboxScheduledJobExecutor` and Docker provider on `etlsql-sandbox-worker-test:local`.
    The plain script executor is a strict mock, so only the sandbox path can run.
  - **Interleaving.** Tenant A (2 rows) and tenant B (7 rows) are triggered together; the test
    asserts both succeeded and that their history intervals overlap.
  - **Duplicate delivery.** Phase 1's ledger commits each append and then throws, as if the
    acknowledgement was lost, so every event is also outboxed and not drained.
  - **Restart.** A second scheduler over the same files replays both events and reconciles a
    `RUNNING` row a "crashed" third attempt left behind (aged past `MaxJobRuntimeHours`).
  - **Assertions.** Each tenant's ledger view holds exactly its own attempts, once each, though both
    completed attempts were delivered twice. Metered rows equal each run's own history rows and
    differ between tenants. The lost attempt is `Ambiguous` with zero usage. The outbox empties.
    The canary value, variable and table names, `WAITFOR` and job names appear nowhere in the
    ledger or outbox files, including their WAL files.
  - **Result.** Passed 3 of 3 locally on Docker 29.6.2 (about 5 s); no sandbox containers left
    behind. No product change was needed.
  - **Not covered.** Hardened (gVisor/Kata) runtime evidence, and host-measured counters (SA31).
  - **Review:** Fable, 2026-12-01, accepted (after adding `changelog.d/sa05-sandbox-metering-evidence.md`).
    Test implementation and real-Docker run (1/1 passed on Docker 29.6.2, cgroup v2) verified.
- [x] **SA31 — Host-measured sandbox counters (M).** Sandbox CPU and peak memory are still the
  engine's own `done` envelope inside the container. `ParseResult` now discards an envelope that
  contradicts the exit code, but a consistent envelope is still self-reported. Sample the
  container's cgroup CPU and memory from the host (`docker stats` or the cgroup files) and meter
  the host value, keeping the envelope only for engine-internal counters such as spill bytes.
  **Done (Claude, `5a946471a`, `fd4742ede`).** Owner chose `docker exec` sampling. After a security review
  finding, the owner chose fail-closed charging over metering 0 when reads are missing.
  - **Change.** `DockerSandboxAttempt.RunAsync` samples while `docker start --attach` runs, every
    `HostCounterSampleInterval` (default 1 s): `docker exec <container> cat cpu.stat memory.current
    memory.peak` under `/sys/fs/cgroup`. `HostCounters` keeps the largest `usage_usec` and memory
    value. The result's `CpuTimeSeconds` and `PeakMemoryBytes` are replaced by them, so metering
    and job history both show host values. Rows and spill bytes still come from the envelope.
  - **Fail closed.** The counters are cumulative, so only the unread tail can hide usage. The time
    from the last successful read (or the start) to the end, less `HostCounterGracePeriod` (5 s),
    is charged at `MaxCpuCores` per second with `MaxMemoryBytes` as the peak. Status is kept.
    Cancelled and timed-out attempts are measured the same way. Metrics:
    `etlsql.orchestrator.sandbox.counter_samples{outcome}`, `unread_charged`, `unread_ms`.
    Operator checks (cgroup v2) are in `orchestrator-configuration.md`.
  - **Tests.** Provider: an envelope claiming tiny usage is metered at the sampled values; a failed
    sample contributes nothing; an instant run meters 0; parsing ignores malformed, negative and
    overflowing values; a non-positive interval or a grace shorter than it is rejected; a run whose
    reads never succeed, or stop, is charged at the limits; the unread-tail arithmetic. The real-Docker SA05 lane now asserts
    host-measured CPU and peak memory above 0 for both tenants.
  - **Known limits.** Up to the 5 s grace of usage at the end of a run can go unmetered, and a run
    shorter than that is charged only what was read. A cgroup v1 host, or a runtime with no cgroup
    v2 files inside the sandbox (not verified on gVisor or Kata here), charges every longer run at
    its limits. A same-uid tenant process able to ptrace the reader could falsify a read.
  - **Follow-up after the security review of `5a946471a`.** A counter read that fails in any way is
    only a missed read and can no longer replace the job's outcome; a read counts as covering the
    run only when it returned both CPU and memory. The per-tenant outbox eviction finding against
    SA04 went to ROADMAP.md as SA36.
  - **Review:** Fable, 2026-12-01, accepted. Verified envelope CPU/memory overwrite, fail-closed
    unread-tail charging, cancelled/timed-out measurement, strict parsing, `fd4742ede` follow-up
    (any sampler exception is a missed read; both CPU and memory required), documented trade-offs,
    and changelog fragment (`sa31-host-measured-sandbox-counters.md`). Minor non-blocking doc nits:
    `TODO.md` Done line still says `uncommitted`, and `saas-tenant-isolation.md` line 949 retains
    the pre-SA31 sentence about envelope CPU/memory just above the SA31 paragraph.

### 3.4 Slopwatch baseline burn-down

Slopwatch 0.5.0 is pinned and gates CI (Build Verification, "Check for new Slopwatch findings"), so
new findings fail the Merge Gate. `.slopwatch/baseline.json` held 807 findings when it was adopted
(789 after SB02 and SB05); burn them down here. For each finding, either fix it or keep it. Slopwatch
0.5.0 has no per-finding suppression (its config only suppresses whole files, and a comment-only
`catch` still counts as empty), so a kept finding stays in the baseline with a one-line reason in
[`.slopwatch/kept-findings.md`](.slopwatch/kept-findings.md) (owner decision, 2026-11-30). Then
refresh the baseline with `dotnet slopwatch analyze --update-baseline` and the exclusions from
[AGENTS.md §9](AGENTS.md#9-build-test--run), and record the new count. The baseline tolerates line
shifts, but a copied finding fails as new.

- [x] **SB01 — Production empty catches (286 SW003 in `src/`) (L).** Highest risk: a swallowed
  exception can hide a wrong answer (AGENTS.md §18). Handle, log, or narrow the exception type; keep
  genuine best-effort cleanup with a reason in the ledger. Batch by project.
  - **`ETL-SQL.Core` (Claude, `bd53cc073`, `8a3b4915a` and the Review follow-up):** 58 reviewed;
    20 baseline entries fixed (baseline 783 → 763), 38 kept with reasons. Fixes: `LanguageService` completion sources log the failed
    source at debug level; hosted error and refusal readers return explicit fallbacks and narrow to
    read and JSON errors (a cancelled read now propagates instead of reading as an error string);
    `TypeConverter` and `SqlFormatter` return explicit fallbacks; SKIP_ERROR row drops in
    `DataSources` are counted and reported in one warning per batch instead of disappearing. Four
    kept sites are marked **Review** in the ledger because they hide something from the user:
    undecryptable `ENC:` config values, unreadable snippet files, a throwing property in the
    variable scan, and dropped storage-metering appends in `TenantScopedArtifactStorage` (usage that
    is never billed). Owner approved behavior changes for all four: an undecryptable `ENC:` value
    now stops startup naming only the key (`SecureConfigurationTests`); `HELP SNIPPETS` lists
    unreadable or malformed user snippet files; the variable scan no longer swallows errors. The
    storage-metering catch stays: no production host wires a storage metering ledger, so storage
    usage is not metered at all, and wiring it through the SA04 outbox is ROADMAP SA37. A
    security review of the batch also moved row values and connector messages out of the new log
    lines (`8a3b4915a`).
  - **`ETL-SQL.TUI` (Claude):** 45 reviewed; 16 fixed (baseline 763 → 747), 29 kept with reasons
    in the ledger. Real bug found: Publish reported "no folders, you need Manage permission" when
    the folder list simply could not be fetched; and Reset Portal Connection claimed success when
    the stored login could not be deleted. New tests in `PortalTests` and `WorkspaceStoreTests`;
    `ETL_SQL.Tests.UI` 384 passed.
  - **`ETL-SQL.Orchestrator` and `.Orchestrator.Service` (Claude):** 35 reviewed; 4 fixed (baseline
    747 → 742), 30 kept with reasons. The Review item (bundle lineage extraction) was fixed after owner
    approval: skipped scripts come back in `BundleVersionInfo.LineageSkipped` and PUBLISH BUNDLE
    names them (`PublishBundle_ReportsScriptsWhoseLineageCouldNotBeExtracted`). Real bug
    found: the connection catalog export listed an entry it could not read (corrupt, or protected
    under another node's key) as an empty active connection, so a backup silently lost it; it now
    carries `readError` (`ListAndExport_FlagAnEntryWhoseDefinitionCannotBeRead`). Hash-Block
    bookkeeping failures are logged. Portal catalog tests 49 passed, scheduler and hash-policy 65
    passed.
  - **`ETL-SQL.Engine` (Claude):** 31 reviewed; 7 fixed (baseline 742 → 735), 24 kept with reasons.
    View lineage skips and local-source/cache disposal failures now log at debug level;
    `JsonFunctions` narrows to `JsonException`. No behavior change beyond log lines, so no new
    tests; JSON, lineage, view, subquery and reset tests 794 passed.
  - **`ETL-SQL.Portal` (Claude):** 32 reviewed; 4 fixed (baseline 735 → 731), 28 kept with reasons.
    The Data Quality "all rules" view logs a warning naming a job whose script could not be read
    (its rules used to vanish silently); pipeline refusal parsing has an explicit fallback. Portal
    Data Quality and pipeline-run tests 53 passed.
  - **`ETL-SQL.App` (Claude):** 15 reviewed; 5 fixed (baseline 731 → 726), 10 kept with reasons.
    Support bundles list log files they could not copy in `logs/SKIPPED.txt`; `doctor` write
    probes name the error type. A security review of the Portal batch also moved user-supplied job
    names in the new Data Quality and hash-Block log lines through `LogSanitizer.Clean`, and
    `LogSanitizer.Clean` now neutralises every control and bidi character, not only CR/LF
    (`bb2f83838`, `LogSanitizerTests`).
  - **`ETL-SQL.Connectors.Databases` (Claude):** 13 reviewed; 3 fixed (baseline 726 → 723), 10 kept.
    ODBC procedure discovery raised no error on a broken connection (empty list); it now throws the
    wrapped connector error like the other database connectors. Connector tests 164 passed;
    `OdbcTransactionCloneTests` fails with or without this change because it needs a local ODBC
    DSN. A security review then widened the ODBC wrap to every non-cancellation exception, so no
    raw provider message escapes the sanitizing wrapper.
  - **Gateway, LanguageServer, Reporting, Connectors.Files (Claude):** 24 reviewed; 3 fixed
    (baseline 723 → 720), 21 kept. The report manifest warns when a dataset's row count is
    unavailable instead of silently recording 0; LSP formatting narrows the URI parse. The Gateway
    metering catch is the same gap as storage (no ledger wired), so ROADMAP SA37 now covers both.
    Manifest and Gateway tests 225 passed, LanguageServer 476.
  - **Remaining `src/` projects (Claude):** 22 reviewed; 3 fixed (baseline 720 → 717), 19 kept. Log
    retention no longer stops at the first undeletable file (`LogRetentionTests`, which fails
    without the fix); Docker re-attach failures are logged; the grammar regex scan narrows to
    timeouts.
  - **Done (Claude, 2026-12-01):** every `src/` project reviewed. Baseline 783 → 717 over SB01;
    `src/` now holds 209 entries, each kept with a reason in `.slopwatch/kept-findings.md`. Real
    bugs found and fixed along the way: silent SKIP_ERROR row drops, the TUI Publish permission
    message and false logout, the connection catalog export losing unreadable entries, ODBC
    procedure discovery hiding a broken connection, and the log purge stalling. Open follow-up:
    ROADMAP SA37 (storage and Gateway metering are not wired, and their append failures would be
    dropped).
  - **Review:** Fable, 2026-12-01, accepted. Verified all `src/` batches (`bd53cc073`–`ab370f5f5`
    and security follow-ups `8a3b4915a`, `c36fede7f`, `1fbff15a5`, `049522e26`, `bb2f83838`),
    baseline burn-down (783 → 717), `.slopwatch/kept-findings.md`, 9 `changelog.d/sb01-*.md`
    fragments, Slopwatch (0 issues), and targeted tests.
- [x] **SB03 — Test delays (148 SW004 in `tests/`) (M).** Fixed `Task.Delay`/`Thread.Sleep` waits
  often hide timing bugs. Replace with awaited conditions, `TimeProvider`, or polling with a deadline.
  - **Done (Claude, 2026-12-01):** all 148 reviewed; 12 fixed (baseline 717 → 705), 136 kept by kind
    in `.slopwatch/kept-findings.md`. Two scheduler "nothing runs" tests could pass without the
    scheduler having looked at the job; they now wait for one full tick. A Workstation test's wait
    for a running operation gave up silently, which let a later "not cancelled" check hold
    trivially. Sleeps were replaced with real signals for the Gateway connection, LDAP readiness
    and the job start guard (the run API's `isTerminal` already covers it). Ran: the affected
    ETL-SQL.Tests classes (103 passed, including the Docker LDAP fixture), Portal schedule and LDAP
    tests (3), and the Studio pipeline run browser journey (3).
  - **Review:** Fable, 2026-12-01, accepted (after adding `changelog.d/sb03-test-delays.md`).
    Verified `1ff7fc57e` (12 fixed, baseline 717 → 705, 136 kept by kind) and targeted tests.
- [x] **SB04 — Test empty catches (360 SW003 in `tests/`, 4 in `review/`) (M).** Mostly teardown
  cleanup; suppress with a reason or assert the expected exception.
  - **Done (Claude, 2026-12-01):** all 360 reviewed (`review/` no longer exists); 4 baseline entries
    fixed (705 → 701), 356 kept by kind in `.slopwatch/kept-findings.md`. One test was passing without
    testing anything: `TestCanonicalSendCommandsParsing` swallowed the syntax error its own
    `SEND EMAIL` line had produced since `FROM` became required. It now parses only and asserts no
    diagnostics. While checking, confirmed that `Evaluator.Evaluate` refuses any script with parse
    errors, so `RUN SCRIPT`, `EXECUTE` and the other callers that skip their own check do not drop
    statements silently. Ran: `ConnectionTests` and `SecurityTests` (145 passed).
  - **Review:** Fable, 2026-12-01, accepted (after adding `changelog.d/sb04-test-empty-catches.md`).
    Verified `6250dbe05` (4 fixed, baseline 705 → 701, 356 kept by kind) and targeted tests.

### 3.5 Shared lifecycle transitions

- [x] **SA06 — Select supported Shared transitions (D, 1–2 days).** Name one source/target/version
  fixture for each supported upgrade, promotion/import, restore and exit journey, and record the
  unsupported routes and the portable/host-owned boundary. Output: a decision record with
  estimates for SA07–SA11. Environment: none. Depends on: —.
  [Shared lifecycle backlog](ROADMAP.md#shared-lifecycle-transitions--one-journey-per-task)
  **Progress (Claude, 2026-11-29, `9db35b7d0`, guard widened in `461c55ffb`):**
  [SA06 decision record](docs/architecture/decisions/sa06-shared-lifecycle-transitions.md).
  - One fixture per route. Each holds two tenants (subject A, bystander B) in SQLite stores, with
    release N = v0.23.1 (`TenantQualifyReportAlertNames`) and N+1 = the v0.24.0 candidate.
    PostgreSQL is a separate later instance.
  - Lists the unsupported routes and the portable/host-owned boundary: the target host assigns the
    tenant ID, and package tenant IDs are provenance only.
  - **Found:** `OrchestratorPromotionPackageService.ImportAsync` has no target tenant and writes
    rows under the package's own `TenantId`. Export is already tenant-scoped. Added prerequisite
    **SA32** (S, 2 days) in front of SA08 and SA09. The owner approved an interim guard:
    `admin tenant import` now refuses, before any mutation and on dry runs too, a package spanning
    tenants or a target store holding another tenant (`OrchestratorPackageTarget.CheckTargetAsync`,
    `TenantImportSharedStoreGuardTests`, 10 tests). SA32's finish line says to remove it.
  - **Found:** Shared backup is an inventory only (107 surfaces, 62 to rebind on restore), so SA10
    is split into SA10a (capture, M 4–5 days) and SA10b (restore, M 5 days, provisional).
  - Estimates: SA07 M (4), SA08 M (4), SA09 M (3–4), SA11 S (2). Recommended order: SA11, SA32,
    SA09, SA08, SA07, SA10a, SA10b. ROADMAP rows and the sprint pickup row are updated.
  Changelog: `changelog.d/sa06-shared-transitions.md`.
  **Review:** Fable, 2026-12-01, accepted. Verified `sa06-shared-lifecycle-transitions.md`
  decision record, fixture contracts, unsupported routes, and `changelog.d/sa06-shared-transitions.md`.
- [x] **SA11 — Shared customer exit (S, 2 days).** Tenant A exported from a two-tenant Shared store
  verifies and decrypts with `ETL-SQL.TenantValidator` and the customer key without source contact,
  and preflight lists every Enterprise binding before mutation. No B marker in the bundle; `DP001`
  still refuses Shared → Team/Solo. Depends on: SA06.
  **Progress (Claude, 2026-11-29, `10d08d98b`):**
  - `SharedTenantExitJourneyTests` seeds tenants A and B with unique markers in one Shared Portal
    store and one Shared Orchestrator store (SQLite). It composes A's bundle from the real
    tenant-scoped `ConfigurationExportService` and `OrchestratorPromotionPackageService.ExportAsync`,
    encrypted to the customer key and signed by the operator.
  - The bundle moves to cold storage and the shipped `etl-sql-tenant-validator` runs as a separate
    process with only the operator public key and the customer private key: valid. Every component
    decrypts and matches its plaintext hash. A's folder, report, job and artifact are present; no B
    marker or tenant ID appears in any plaintext or the manifest.
  - Enterprise preflight returns `BindingsRequired` with A's bindings (including the notification
    SMTP secret) and none of B's, then `Ok` once they are supplied; the bundle is byte-identical
    afterwards. Export leaves the source row count unchanged. `DP001` refuses SaaS → Team and
    SaaS → Solo.
  - **Found and fixed:** the validator's `PRIVATE KEY` marker matched case-insensitively, and every
    real Portal export lists "...thumbprints and private keys..." as runtime-only in `skipped`, so
    any bundle composed from a real Portal failed validation (`bundle.manifest.secret-material`).
    The fake Portal in `TenantExitJourneyTests` never hit it. The marker is now case-sensitive (PEM
    headers are uppercase) and the Portal note says "key material", so bundles also pass
    validators already shipped. Pinned by `PrivateKeyMarkerMatchesPemHeadersButNotProse`.
  - **Also:** the security review of `461c55ffb` noted that `"portal-host"` is a real tenant ID
    outside lineage. The SA32 guard now treats it as untenanted only for lineage rows
    (`APortalHostJobIsARealTenantOutsideLineage`).
  - The test writes `SharedSaaSToEnterpriseExit` scenario evidence; registering it in the runner
    is SA13.
  - Verified: portability, promotion and transition suites 107/107; Portal export suites 7/7.
  Changelog: `changelog.d/sa11-shared-exit.md`.
  **Review:** Fable, 2026-12-01, accepted. Verified `10d08d98b`: `SharedTenantExitJourneyTests`
  passed, case-sensitive PEM `PRIVATE KEY` fix, and `changelog.d/sa11-shared-exit.md`.
- [x] **SA32 — Tenant-scoped Orchestrator import (S, 2 days).** `OrchestratorPromotionPackageService.ImportAsync`
  takes the target tenant, rewrites every imported row to it, refuses a package carrying more than
  one source tenant, and keeps collision checks inside the target tenant. Remove the temporary
  SA06 guard. Depends on: SA06.
  **Progress (Claude, 2026-11-29, `3f00b7f8e`):**
  - New `OrchestratorPromotionPackageService.ImportTarget` (`For(TenantContext)` or `Unbound`), an
    optional parameter on `ImportAsync` and `ValidateAsync`. With a target, jobs, schedules,
    notifications, runs and lineage are rewritten to it before validation, so name lookups,
    collision checks (OP003), link and run re-pointing all happen inside the target tenant. A
    package with more than one source tenant is refused (OP007, naming neither). Without a
    target, deployment promotion keeps its existing behaviour.
  - `admin tenant import --tenant <id>` names the target; omitted, objects land in the unbound
    single-tenant scope. `OrchestratorPackageTarget.CheckTargetAsync` now runs the import's own
    validation against that target before the Portal half is applied (dry runs included), so an
    Orchestrator collision no longer leaves a half-applied import.
  - Removed the guard (`SharedStoreRefusalAsync`, `TenantImportSharedStoreGuardTests`). Fixture:
    `TenantScopedOrchestratorImportTests` (7 tests). A package exported from A, using A's names,
    imports into B beside A's own rows; A's job, links, runs and lineage are byte-for-byte
    unchanged.
  - Security follow-up (2026-11-30): an unbound import into a store that already holds named
    tenant rows is refused (OP008), so omitting `--tenant` on a Shared target fails closed. With
    a target, ACL grants attach only to objects the import created; an identical object the
    target tenant already held keeps its own ACL. Two more tests (9 in total).
  - Fixed the stale `--package`/`--rebind` example in `saas-operations-faq.md`.
  - Not changed: `admin promotion import` and SaaS onboarding still call import without a target.
    Onboarding writes into the tenant's own store; promotion is between deployments.
  Changelog: `changelog.d/sa32-tenant-scoped-import.md`.
  **Review:** Fable, 2026-12-01, accepted. Verified `3f00b7f8e` and `54fdc4b4a`: target-tenant
  rewriting, OP007/OP008 fail-closed checks, created-only grant scoping,
  `TenantScopedOrchestratorImportTests` passed, and `changelog.d/sa32-tenant-scoped-import.md`.
- [x] **SA09 — Shared portable import (M, 3–4 days).** A tenant bundle v2 from tenant A on Shared
  store 1 round-trips into a new, disabled tenant A′ on Shared store 2 beside B. Hostile bundles
  refuse before activation with no partial authority; no new package format. Depends on: SA32.
  Scope split by the owner (2026-11-30) into SA33, SA34 and SA35 (see below and ROADMAP).
  **Progress (Claude, 2026-11-30, uncommitted):**
  - `SharedPortableImportTests` (5 tests). Store 1 holds A and B in one Shared Portal store and one
    Shared Orchestrator store, each seeded per SA06 (job, schedule, notification, both links, an
    ACL, a run, lineage, folder ACL, report, `SHARED:` alias). A's bundle is composed from the real
    tenant-scoped exports, encrypted to the customer key and signed by the operator.
  - Positive: preflight lists A's bindings and none of B's, and `TenantBundleImporter` applies into
    target tenant A′ (what `--tenant` selects). Every package job, schedule and notification lands
    in A′ with the source definition, the inventory owner and the inventory ACL entries; links,
    run and lineage resolve inside A′. The Portal script handed to the target matches its
    component plaintext hash and inventory hash and carries no B marker. Every exclusion has a
    reason. A′ jobs are disabled and A′ has no execution-authority record. B's rows on store 2 are
    byte-for-byte unchanged.
  - Negatives, each with no A′ row, no authority record, no Portal apply and B unchanged: a
    tampered component (`BundleInvalid`); a required binding naming B's `SHARED:` alias added to
    the manifest after export (`SignatureUnverified`); a replayed delta after its first
    application and an out-of-order delta (both `BundleInvalid`, from the base-point check).
  - Writes `SharedSaaSPortableImport` scenario evidence with its limits; runner registration is
    SA13. Seeding shared with SA11 moved to `SharedTenantSeed`.
  - **Found, split out:** the importer reads no chunked content (SA34); the target keeps no record
    of applied deltas, so a delta after the final one is not refused (SA33); and a Shared Portal
    refuses the importer's password sign-in, so the Portal half cannot be applied to a Shared
    target yet (SA35). The test proves the Portal half up to the target adapter only.
  - Verified: portability, promotion and onboarding suites 170/170; format, slopwatch, docs audit
    and changelog coverage clean.
  Changelog: `changelog.d/sa09-shared-portable-import.md`.
  **Review:** Fable, 2026-12-01, accepted. Verified `08b6a065a`: `SharedPortableImportTests`
  passed, follow-up gaps cleanly split to SA33–SA35, and `changelog.d/sa09-shared-portable-import.md`.
- [x] **SA35 — Tenant-scoped Portal sign-in for tenant import (M, 3–4 days; done in about 1).** A
  Shared Portal refuses password sign-in, so `admin tenant import` could not apply the Portal half
  there. Add a tenant-bound credential and rerun SA09's round trip against an in-process Shared
  Portal beside B. Depends on: SA09. Taken before SA08 by the owner (2026-11-30).
  **Progress (Claude, 2026-11-30, uncommitted):**
  - Credential: a tenant administrator's access token (`ETLSQL_PORTAL_IMPORT_TOKEN`,
    `PortalDataSource.WithAccessToken`), not a service account. Service tokens are barred from
    mutating `/api/admin` routes by design (`AdminIdentityRoutes`), and tenant-portability.md
    already says no mutating service-account scope exists. The token's `tenant_id` must equal
    `--tenant`, checked before the bundle is read; token plus username is refused.
  - `SharedPortalTenantImportTests` (Portal.Tests): A's real export and Orchestrator package,
    composed, encrypted and signed, import through the real engine target into A′ on an in-process
    Shared Portal and Shared Orchestrator store that already serve B. A's group, user and folder
    land in A′ only; the Orchestrator job lands in A′ disabled; B's Portal rows are unchanged.
  - **Found and fixed (security, shipped since v0.22.0):** import required user-password bindings
    to be `SECRET:name` references but sent the reference text as the password, so a
    policy-compliant reference became the user's real, guessable password. Import now resolves
    quoted password placeholders through the secret provider (`ResolveQuotedSecretsAsync`;
    header comments keep the reference), and the connector refuses an unresolved `SECRET:`
    password in any script. The live test checks the stored password is the resolved value, not
    the reference.
  - **Found and fixed:** the unresolved-placeholder check matched the export header's `${...}`
    prose, so every real export with a user password was refused; it now matches placeholder
    names only. Planning (`WHAT_IF`) checked each statement against live state only, so a
    bootstrap into an empty Portal failed at its first group membership; the connector now
    remembers what earlier statements of the plan would create.
  - Tests: `SharedPortalTenantImportTests` (1), `ScriptedPortalImportTests` (+2: unresolved
    `SECRET:` password refused and not stored; whole-script dry run), `TenantPortabilityTargetsTests`
    (+2: header prose; quoted resolution, escaping, no provider), `TenantPortabilityAdminServiceTests`
    (+7: token tenant claim; token/`--tenant` agreement).
  - Not changed: report script content is still copied to the target separately, as the export
    header says; the test places it the way an operator would.
  Changelog: `changelog.d/sa35-shared-portal-import-sign-in.md`.
  **Review:** Fable, 2026-12-01, accepted. Verified `2442ea20c`: token/`--tenant` check before
  bundle read, `SECRET:` user-password resolution and connector refusal, `WHAT_IF` planned-object
  tracking, `SharedPortalTenantImportTests` + `ScriptedPortalImportTests` +
  `TenantPortability*Tests` passed, and `changelog.d/sa35-shared-portal-import-sign-in.md`.
- [x] **SA08 — Promotion into Shared (M, 4 days; done in about 1).** An Enterprise promotion
  package and Portal bootstrap import into a saga-provisioned, disabled tenant A beside active B.
  Collisions, bindings that name B's `SHARED:` alias, and activation naming B refuse with no rows
  written. No other source topology. Depends on: SA32 (and SA35 for the Portal sign-in).
  **Progress (Claude, 2026-11-30, uncommitted):** design choices by the owner (2026-11-30): alias
  ownership is checked against the target Portal, activation is proved on the existing API, and
  `admin promotion import` is extended rather than routing through a tenant bundle.
  - `SharedPromotionImporter` (App/Portability): Orchestrator validation inside A (OP003 etc.), the
    Portal bootstrap plan (collisions refuse), then alias ownership, all before any write and on
    `--dry-run`. A's connections = the Portal's list for A's token (`PortalTenantConnectionAliases`,
    `GET /api/admin/connections`, already tenant-scoped) plus the bootstrap's `CREATE CONNECTION`s.
    Checked: every `SHARED:` binding target, each notification's connection and each `SHARED:` job
    target, after binding. The refusal names the alias, never the tenant that owns it.
  - CLI: `admin promotion import` gains `--tenant`, `--portal-url`, `--portal-bootstrap` and
    `--dry-run`. With `--tenant`, sign-in is only `ETLSQL_PORTAL_IMPORT_TOKEN`, and the token must
    name that tenant (`ResolveSharedPromotionPortalAsync`). Without `--tenant` the command is
    unchanged, and `--portal-bootstrap`/`--dry-run` are refused. CLI reference regenerated.
  - `SharedPromotionIntoTenantTests` (Portal.Tests): a real Enterprise Portal export and
    Orchestrator package; tenant A provisioned by `SharedTenantLifecycleService` against the real
    Orchestrator lifecycle endpoint; the import into A on a live Shared Portal and Orchestrator API
    that already serve B. Everything lands in A disabled; B's administrator gets 404 enabling A's
    job and the job stays disabled; A's administrator enables it; B unchanged on both planes. A
    binding to B's real connection refuses with neither store changed.
  - `SharedPromotionImporterTests` (8): landing in A, Orchestrator and Portal collisions, two
    foreign-binding shapes, an unowned notification connection, a bootstrap-created connection,
    dry run. `TenantPortabilityAdminServiceTests` (+1): token required, must name a tenant, must
    name `--tenant`.
  - Not enforced: "Enterprise source only". The promotion package does not record its source
    profile, so a Solo or Team package is indistinguishable; documented as unsupported in
    deployment-promotion.md. Aliases named inside job script text are not checked at import; they
    resolve in the job's own tenant at run time.
  Changelog: `changelog.d/sa08-promotion-into-shared.md`.
  **Review:** Fable, 2026-12-01, accepted. Verified `bbd2b55fe`: `SharedPromotionImporter`
  validates Orchestrator, Portal plan, and `SHARED:` alias ownership pre-write without naming
  other tenants, `SharedPromotionIntoTenantTests` + `SharedPromotionImporterTests` passed,
  `deployment-promotion.md` updated, and `changelog.d/sa08-promotion-into-shared.md`.
- [x] **SA07 — Shared in-place upgrade (M, 4 days; done in about half a day).** Tenants A and B at
  v0.23.1 (`TenantQualifyReportAlertNames`) migrate to the v0.24.0 candidate with continuity by
  stable ID, count and hash. An N-epoch lease cannot commit after the fence, and a partial migration
  recovers from the restore point in a separate fenced store. Depends on: SA06.
  **Progress (Claude, 2026-11-30, uncommitted):**
  - **Found and fixed (shipped since v0.22.0):** the Shared lifecycle fence (upgrade and delete)
    disabled the tenant's jobs but left lease fence tokens unchanged, so a scheduler that claimed a
    job before the fence could still record its run (`TryUpdateJobLastRunFenced`) during the drain
    or after the upgrade completed. `SharedTenantLifecycleStore.FenceJobsAsync` now advances every
    lease token of the tenant; the holder keeps its lease, so the drain still waits for it.
  - `SharedInPlaceUpgradeTests` (ETL-SQL.Tests, 4): a pre-fence lease on A cannot commit while
    draining or after completion, B's lease still commits, and an N+1 lease does; the upgrade
    re-enables only the jobs it fenced and leaves B's jobs and release alone; A and B on a real
    v0.23.1 Portal schema and a shared Orchestrator store, provisioned and upgraded through
    `SharedTenantLifecycleService` with its Orchestrator half on the real store, migrate to HEAD
    with identical per-tenant continuity (Portal users, groups, folders, ACLs, reports, connections;
    Orchestrator jobs, schedules, notifications, by stable ID, count and SHA-256) and the new
    tables; a migration stopped after `AddNativeClientAuth` is recovered by restoring the fenced
    restore point (SQLite online backup) into a separate store, which is at release N, still
    `Upgrading` and unclaimable, while the partial store is left as evidence.
  - The Orchestrator schema is unchanged between v0.23.1 and v0.24.0, so its "N store" is the
    current schema reopened by N+1 code. Post-N Portal migrations: `AddSnapshotSharedConnectionDependencies`
    (one column on `report_snapshots`), `AddNativeClientAuth`, `AddStudioRunIdempotency`.
  - Not covered: the restore point here is an SQLite online backup, not `admin backup`'s
    split-custody archive (SA10a/SA10b cover tenant backup); PostgreSQL is a later instance.
  - Docs: Shared paragraph in report-versioning-and-promotion.md §In-Place Upgrades.
  Changelog: `changelog.d/sa07-shared-in-place-upgrade.md`.
  **Review:** Fable, 2026-12-01, accepted. Verified `43092db35`: `FenceJobsAsync` advances
  `lease_fence_token`, `SharedInPlaceUpgradeTests` passed, and
  `changelog.d/sa07-shared-in-place-upgrade.md`.
- [x] **SA10a — Shared tenant backup capture (M, 4–5 days).** Capture tenant A's 54 required and 8
  optional `SharedBackupSurfaceInventory` surfaces into the split-custody archive, partitioned by
  the inventory's authoritative tenant column or root; no B row or marker is captured.
  Depends on: SA06.
  **Progress (Claude, 2026-11-30, uncommitted):**
  - New `SharedTenantBackupService` (ETL-SQL.App), format `etl-sql-shared-tenant-backup/1`:
    - **Data half:** a manifest and one encrypted blob per surface.
    - **Keys half:** the per-backup key plus the plaintext and manifest hashes. It holds no host key.
    - **Encryption:** AES-256-GCM in 1 MiB frames under a per-surface HKDF key, with associated data
      binding backup, surface, frame index and the final flag.
    - **What is captured:** Portal and Orchestrator rows (each store read in one transaction) and
      the tenant's `<root>/<tenant>` area of the script, dataset, snapshot and map roots; links are
      refused.
    - **Reading back:** `ReadAsync` checks that the halves belong together, plus every blob and
      plaintext hash, before returning plaintext. That is the input SA10b restores from.
    - The format decision is recorded in the
      [SA06 record](docs/architecture/decisions/sa06-shared-lifecycle-transitions.md) open questions.
  - `SharedTenantBackupCaptureTests` (ETL-SQL.Tests, 6; one is `[SymlinkFact]`, skipped where
    links cannot be made), with A and B in one Portal store, one Orchestrator store and shared
    artifact roots:
    - A's capture holds exactly the 62 backed-up surfaces (54 required, 8 optional). Since the
      SA10b follow-up that makes the metering ledger host-owned, it is 61 (53 required).
    - Every row with a tenant column is A's, and join surfaces carry A's ACLs, schedules,
      notifications and object grants.
    - No B marker, tenant ID or file name appears in any plaintext.
    - The data half alone holds no tenant content.
    - Mismatched halves (another backup, B's keys) and an altered blob or manifest are refused
      before decryption.
    - A missing backed-up table is refused with no archive left behind.
  - **Found and fixed (inventory, unreleased):**
    - 13 Portal surfaces were declared `DirectTenantColumn` on `tenant_id`, which their tables do
      not have. Examples: `report_favorites`, `subscriptions`, `subscription_deliveries`,
      `group_studio_capabilities`. They are now `TenantRootJoin` on their real parent column.
    - `admin_service_runs` carries no tenant and is now `Global`.
    - New `EveryDeclaredPortalSurfaceExistsWithItsAuthoritativeRoot` checks every declared table
      and root against the EF model.
  - **Found and fixed:** `tenant_metering_ledger` is created on its first write, so a Shared store
    that has never metered a run has no such table. Capture treats only that table's absence as
    zero rows; any other missing table still refuses. (Superseded by the SA10b follow-up: the ledger
    is no longer captured, so that special case is gone.)
  - Cleanup failures are logged with the path, not swallowed, because staging can hold one
    surface's plaintext if a capture stops partway.
  - Not covered:
    - No `admin` CLI command yet. It belongs with SA10b, when the archive can be restored.
    - The two stores are separate snapshots, not one point in time across both.
    - `ReadAsync` holds blobs in memory.
    - PostgreSQL is a later instance.
  - Verified: capture tests 5 passed and 1 skipped (symlinks unavailable on this machine);
    inventory tests 9/9; portability, backup and promotion suites 200 passed and 2 skipped.
    Slopwatch is clean.
  Changelog: `changelog.d/sa10a-shared-tenant-backup-capture.md`.
  **Review:** Fable, 2026-12-01, accepted. Verified `b66c12976`: AES-256-GCM 1 MiB framing with
  HKDF per-surface keys, pre-decrypt hash verification, master key zeroing, 13 inventory fixes,
  `SharedTenantBackupCaptureTests` (5 passed, 1 `[SymlinkFact]` skipped) +
  `SharedBackupSurfaceInventoryTests` passed, and `changelog.d/sa10a-shared-tenant-backup-capture.md`.
- [x] **SA10b — Shared tenant restore (M, 5 days, provisional; done in about half a day).** Restore SA10a's archive
  (`SharedTenantBackupService.ReadAsync` output) into an empty, fenced partition for the same tenant
  on a Shared store, applying the 62 restore dispositions (61 after the follow-up below). Refuse, with nothing written: a non-empty
  target, an archive naming A restored into B, a tampered half, and mismatched halves. Expose capture
  and restore as `admin` commands. No whole-platform disaster recovery claim. Depends on: SA10a.
  **Design (owner decisions, 2026-11-30):**
  - **Row IDs are preserved.** Every captured row is inserted with its own primary key. Any key that
    already exists in the target refuses the whole restore before anything is written. Restoring
    into a store where B already holds those IDs is unsupported; remapping IDs would be a new task.
  - **Users must already exist.** Users are not backed up. A row that refers to a user missing from
    the target refuses the restore, which names the missing references.
  - **Target-owned rows stay.** Provisioning creates A's `shared_tenant_resources` and
    `shared_identity_authorities` rows on the target, so those are kept, and the archive's are not
    applied (§4: the target host assigns identity and scoped resources).
  - **Restored work is inert.** Jobs arrive disabled, with no lease, an `Idle` run state and an
    advanced fence token. Nothing queued in the archive can start.
  - **Both stores or neither.** Restore checks everything, then writes the Portal and Orchestrator
    in one transaction each and commits only when both are ready. Artifact files are staged and
    then moved into an empty `<root>/<tenant>`.
  **Progress (Claude, 2026-11-30):**
  - New `SharedTenantRestoreService` (ETL-SQL.App). In order, it:
    1. Reads and verifies both halves (`ReadAsync`).
    2. Refuses an archive of another tenant, or one whose surfaces differ from this release's
       inventory.
    3. Opens both stores in immediate transactions with deferred foreign keys.
    4. Checks:
       - The Portal schema matches the backup's `catalogMigration`.
       - The tenant is `Active` in `shared_tenant_control_planes`; its fence epoch is advanced.
       - The partition is empty on every restored surface, including `<root>/<tenant>`.
    5. Inserts every row by column name, after the inert resets above.
    6. Proves, before either commits, that every restored row is inside the tenant's partition and
       that every foreign key resolves, never to another tenant's row (generic, from
       `pragma_foreign_key_list`). This also catches a crafted row hung off B's parent.
    7. Stages artifact zips beside their root, refusing paths outside the area.
    8. Moves the files into place, then commits the Orchestrator, then the Portal.
  - `--dry-run` runs every step and rolls back.
  - `admin tenant backup --tenant [--output-dir]` and `admin tenant restore --tenant --from --keys
    [--dry-run]`. Store paths and roots resolve as `admin backup` resolves them
    (`SharedTenantBackupSources.FromConfiguration`). CLI reference regenerated; SaaS operations
    FAQ §7 documents both commands.
  - `RelationalTenantMeteringLedger.EnsureSchemaAsync` is extracted, so restore creates the ledger
    inside its own transaction on a store that has never metered. (Removed from restore by the
    follow-up below; the method is private again.)
  - `SharedTenantRestoreTests` (ETL-SQL.Tests, 10). The source holds A and B; the target is a
    second Shared store serving B, with A provisioned:
    - **Positive:** all 62 surfaces are accounted for (60 restored, 2 kept as the target's).
      Re-capturing A from the target matches the source row for row and file for file, apart from
      the reset columns. The job is disabled, unleased and `Idle` with token +1, and the fence
      epoch is +1. The pending execution is `Cancelled`. B's own capture is unchanged. After an
      administrator enables it, the restored job leases, logs a run and commits it under its token.
    - **Refused, with both stores and all roots byte-for-byte unchanged:** a dry run; a second
      restore (partition not empty); A's archive restored as B (the message names neither tenant);
      a tampered half; mismatched halves; a missing user (named by id); A's user id held by B (B is
      not named); a report id already held by B; A not provisioned; a later Portal schema.
  - Not covered:
    - Two stores cannot commit atomically. If the Portal commit fails after the Orchestrator's,
      only A's disabled jobs remain. This is documented, not tested.
    - The zip path guard and the crafted-row partition guard are not tested, because an archive
      cannot be crafted without re-implementing the encryption in the test.
    - The CLI handlers are not run end to end; they are thin wrappers over the tested service.
    - `job_history` rows left `Running` at backup time are restored as they were.
    - ~~Metering ledger rows are restored, as the inventory says (`Rebind`), although SA06 §4 lists
      metering ledger rows as host-owned. The owner should decide which rule wins.~~ Decided: §4;
      see the follow-up below.
    - PostgreSQL is a later instance.
  - Verified: restore tests 10/10. Portability, backup, promotion, CLI and metering suites: 502
    passed, 2 skipped, 1 failed. The failure was the CLI reference, which was regenerated and then
    passed. Slopwatch is clean, and changelog coverage passes.
  **Follow-up: the metering ledger is host-owned (owner decision, 2026-11-30; Claude):**
  - **Why:** the ledger records work this host ran. Restored on another host, it would claim work
    that host never ran, and a billing export could charge it twice, because its duplicate key holds
    only within one store. Nothing reads the ledger in product code yet.
  - `SharedBackupSurfaceInventory`: `tenant_metering_ledger` is now `Excluded` for backup, `Exclude`
    on restore and `Retain` on deletion. The Shared delete path (`DeleteTenantJobsAsync`) already
    kept it, so the inventory now matches the code. `tenant_usage_records` still moves with the
    tenant.
  - Capture and restore lose their created-on-first-write special case, which existed only for the
    ledger. `RelationalTenantMeteringLedger.EnsureSchemaAsync` is private again.
  - Counts: 53 required and 8 optional for backup (61 captured), 61 rebind and 46 excluded on
    restore. SA06 records the decision in its open questions.
  - Tests:
    - `TheHostsMeteringLedgerIsNeverCaptured` replaces the never-metered capture test.
    - The restore test checks that A has no ledger rows on the target and that B keeps its own.
    - `TheMeteringLedgerIsHostOwned` pins the inventory entry.
    - `DeletingASharedTenantKeepsItsMeteringLedger` pins the delete path.
  - Verified: inventory 11/11; capture and restore 15 passed, 1 skipped (symlinks). Portability,
    backup, promotion, CLI, metering, tenant and lifecycle suites: 740 passed, 28 skipped in
    ETL-SQL.Tests; Portal tenant, lifecycle, metering and backup suites: 160/160.
  Changelog: `changelog.d/sa10b-shared-tenant-restore.md`.
  **Review:** Fable, 2026-12-01, accepted. Verified `d0aa359b2` and `389da6c7e`: schema check,
  fence epoch advance, empty-partition check, inert job/execution resets, partition and generic FK
  proofs without naming foreign tenants, zip path guard, host-owned `tenant_metering_ledger`,
  `SharedTenantRestoreTests` passed, and `changelog.d/sa10b-shared-tenant-restore.md`.

### 3.6 Agent readiness benchmark

Split from roadmap AR02 so fixture engineering is separate from run time.
[Agent Readiness backlog](ROADMAP.md#agent-readiness--make-etl-sql-the-tool-coding-agents-pick-for-data-work)

- [ ] **AR02a — Benchmark fixtures and hidden checkers (M, 3–4 days).** Build and freeze the
  AB01–AB08 fixtures from the [task list](docs/benchmarks/agent-benchmark-tasks.md) (SQLite, CSV and a
  Postgres container) and a checker per task that scores the success criterion without being visible
  to the agent. Prove each checker passes a reference solution and fails a known-wrong one.
  Environment: Docker for Postgres; DuckDB and Python for arms A–B. Depends on: AR01 (done).
- [ ] **AR02b — Run the benchmark privately (S engineering, plus run time).** Run arms A–D across three
  agents at five runs each, triage every Arm D failure by cause, and write the go/no-go note.
  Run time and agent account access are recorded separately from engineering effort. Depends on: AR02a.
