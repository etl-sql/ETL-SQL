# ETL-SQL Development TODO List

The execution ledger for v0.24.0 development. Deferred work and selection rules are in
[ROADMAP.md](ROADMAP.md).

**Work item lifecycle.** Every agent follows the
[work item lifecycle in AGENTS.md](AGENTS.md#work-item-lifecycle--roadmap-todo-changelog):
ROADMAP.md → TODO.md → checked with a changelog entry → second-agent review → removal.
When you finish an item, check it `[x]`, record the evidence, write a `changelog.d/<item>.md` fragment,
and add `**Review:** pending — implemented by <agent> in <commit>`. Do not
delete or move the item. A different agent replaces that line with
`**Review:** <agent>, <date>, <outcome>`. Once the review reads `accepted`, the agent doing the cleanup
removes the item; its changelog fragment and git history keep the record.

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

### 1.2 Release reliability and merge gates

The v0.23.0 release shipped the CI aggregator, regression routing and contributor tooling.
GitHub still requires the older per-job checks on main, and the v0.24.0 release branch has no
required status checks. [Release reliability plan](docs/architecture/roadmaps/release-reliability-plan.md)

| ID | Remaining work | Depends on | Size |
| :--- | :--- | :--- | :--- |
| RG04 | Verify the first dependency and Action update PRs pass RG01. | RG01 | S |
| RG07 | **Base-image updates.** Add Dependabot `docker` entries for the four Dockerfile directories, grouped so the `node:` stages update together and match RG06's pin. Finish line: Dependabot opens a grouped base-image PR, and RG06's check rejects a `node:` bump that `.node-version` does not match. **Progress (Claude Opus 5.5, 2026-12-01):** every external `FROM` in the four Dockerfiles is pinned by digest (`node:26-bookworm-slim`, `dotnet/sdk`, `aspnet` and `runtime` `10.0`), so Dependabot has digest refreshes to propose; floating major-only tags would only ever offer major jumps. `.github/dependabot.yml` has one `docker` entry over the four directories, grouped as `base-images`, ignoring semver-major bumps of `node` (moved by `.node-version`) and `mcr.microsoft.com/dotnet/*` (moved by `global.json`). CI's pre-pull step now reads the pinned references from the Dockerfiles. `test-node-version.mjs` adds a digest-pinned `node:27` bump, which fails, and a same-major digest refresh, which passes. **Remaining:** Dependabot reads its config only from `main`, so the first grouped PR appears after v0.24.0 merges. | RG06 | S |

### 1.3 Repository hygiene

[Repository hygiene strategy](docs/architecture/roadmaps/repository-hygiene-strategy.md) and its
generated [ledger](docs/architecture/roadmaps/repository-hygiene-ledger.md).

| ID | Chunk and finish line | Depends on | Size |
| :--- | :--- | :--- | :--- |
| HY11 | **Old compatibility paths.** Review `COMPAT_BREAK` markers from v0.19 and older and remove those no user needs, with their regression tests. Finish line: markers older than v0.20 removed or justified. **Progress (Claude Opus 5.5, 2026-12-01):** v0.10 to v0.17 retired. None of their eight markers guarded an old code path; each annotated today's stricter behavior (SMTP attachment MIME type, audited audit-log export, subscription visibility, share-link token hashing, JWT security stamp, optimistic concurrency, JWT issuer/audience, SFTP host-key pinning). The marker comments are removed (SFTP and Program.cs keep a one-line note), and the nine tests lose `[Trait("CompatBreak", …)]` but stay: they are the security and behavior regression tests for that code, and nothing filters on the trait. 112 tests in the affected classes pass. SFTP's `ALLOW_UNPINNED_HOST_KEY` opt-out is a user-facing option, so it stays; removing it would need its own deprecation. `BREAKING_CHANGES.md` keeps the history. **Remaining:** the ten v0.19 markers, which the ledger dates for removal after 2026-12-06. | HY01 (done) | S |
| HY06 | **Certification results.** Keep the baselines CI reads, replace raw run folders with one summary page per evidence family, and send raw output to Actions artifacts and release assets. Finish line: CI baseline comparisons and the release-evidence workflow pass with the reduced tree. | HY01 (done) | M |
| HY09 | **Code analyzers.** Report IDE0051, IDE0052 and CA1812, run InspectCode and `knip`, record baselines, and remove findings in batches. Finish line: baselines recorded and the first removal batch merged with tests green. | HY01 (done) | M |

## Tier 2 — next

### 2.4 Studio authoring journeys

Selected from the [Studio backlog](ROADMAP.md#presentation--workspaces--etl-sql-studio-report-studio-script-editor-and-pipeline-studio).
Each journey runs in the named production host with real parser, patcher and execution responses;
when all five pass, re-score ST03 (still on the roadmap) for the `/designer` cutover (OR09).
They run in local Playwright/Chromium against both production hosts: Portal through
`PortalJourneyFixture` or `StudioAuthoringFixture`, desktop through `WorkstationEditorApp`. They
need no external access. Fixtures extend the journeys named in the
[re-assessment](docs/architecture/decisions/studio-beginner-acceptance-assessment.md#re-assessment-2026-11-29).

| ID | Chunk and finish line | Depends on | Size |
| :--- | :--- | :--- | :--- |
| ST60 | **Report failure and repair, both hosts (R14).** As a Publisher in Portal and in desktop Studio, in one dashboard and one paginated report: type a code change, reopen a helper, cancel it, then make a visual edit. Assert the untouched text, selection and scroll position are kept. Then introduce a syntax error, check the diagnostic and that the last valid canvas is kept, repair it with the keyboard, and preview to the exact expected values. | — | M (3 days) |
| [x] ST61 | **Paginated print layout, both hosts (R17).** Through the page-setup controls, set the page size, orientation and margins, and add a header, a footer and a break. Assert PDF page dimensions from the MediaBox, the header and footer on every page, and one explicit row at a page boundary with no clipped or missing content. Fixture: the R16 SQLite products table extended to span pages. **Done (Claude Opus 5.5, 2026-12-01):** `StudioPaginatedPrintLayoutJourneyTests`, one journey run in desktop Studio and in Portal Studio as a Publisher over the R16 products table plus 85 more rows (90 in all, so the detail table runs over three pages). Through the guided steps: the R16 parameter, details and totals, then Step 5 with a header and footer of the author's own text and "Start a new page after the detail table", then the page-setup bar's size (A4), orientation (landscape) and margins (1 in), each waited for in the script before the next. The exported PDF is read with positions (`Td`/`Tm`): every page's MediaBox is 841.89 x 595.28 with no `/Rotate`; the header sits above the top margin and the footer below the bottom one on every page; no text starts inside the side margins and no body text inside the top or bottom margin; no page holds only its bands; the 90 rows each print whole on one line, exactly once, in order, with the grand total on the last page; at every page crossing the next page repeats the column headings and carries on with the very next row. Two product bugs found and fixed: (1) a break after the last visual added a blank last page (only the header and footer); `PdfExporter` now drops a break paragraph that ends its section (`ABreakAfterTheLastVisual_AddsNoBlankPage`); (2) the Portal preview passed the script text as the manifest's source name, so an untitled Portal export was titled with a fragment of the script (here, a run of its `PRINT_LAYOUT`); it now passes `preview.rptsql` like desktop (`DesignerPreview_NamesItsSourceRatherThanCarryingTheScript`). Watched fail first: both unit tests, and the desktop journey with the exporter fix reverted ("Page 6 of 6: Product price list / Prices in USD"). Tests: all 10 paginated/PDF browser journeys pass (the 2 new ones included); all 5735 `ETL_SQL.Tests.Reporting`/`App` tests pass (1 skip); the full Portal suite passes (522); slopwatch clean (it flagged two empty `catch` blocks around temp-PDF deletes in `StudioPaginatedJourneyTests`, now gone: the downloads are read in memory). Fragment `changelog.d/st61-paginated-print-layout.md`. **Review:** Gemini 4 Neon, 2026-12-01, accepted. Checked `PdfExporter.cs` (`DropTrailingBreaks`), `PortalDesignerPreviewService.cs` (`PreviewSourceName = "preview.rptsql"`), `StudioPaginatedPrintLayoutJourneyTests.cs` (A4 landscape MediaBox, margins, bands, 90 rows whole/ordered, page-boundary headings/continuation on both hosts), `StudioPaginatedJourneyTests.cs` (in-memory download cleanup), unit/Portal tests, and `changelog.d/st61-paginated-print-layout.md`; ran `PaginatedPdfExportTests` (5/5), `DesignerPreview_NamesItsSourceRatherThanCarryingTheScript` (1/1), and `StudioPaginatedJourneyTests` (6/6) in a separate worktree. | R16 (done) | S (2 days) |
| [x] ST65 | **MATRIX as text in static PDF export.** Split from ST62. Static PDF export draws a MATRIX through the SVG chart path as a picture of its raw source rows (`v.Rows`), not the pivot the browser shows, so a group summary prints neither as text nor as group totals. Render it as a real table from the same pivot (`MatrixPivotBuilder`): row headers, value columns, and the totals row when enabled. Prove it with an export test whose group totals and grand total are read from the PDF text and whose raw rows are absent. **Done (Claude Opus 5.5, 2026-12-01):** `PdfExporter` sends MATRIX to `MatrixAsTable`, which turns the pivot payload (`ChartConfig`, or `MatrixPivotBuilder.Build` when absent) into a TABLE visual for `RenderTableAsync`: row headers, one column per column group (and value, when there are several), and the grand totals as its totals row labelled `Total`; headings repeat on each page. `AGroupSummaryMatrix_PrintsItsGroupTotalsAsText` failed first (only the default footer was text) and passes; the R16 journeys (ST62) fail without the change. Tests: all 5736 `ETL_SQL.Tests.Reporting`/`App` tests (1 skip), 29 PDF/paginated/matrix/export browser journeys and 124 Portal PDF/export/designer tests pass; slopwatch clean. Found and sent to ROADMAP ("MATRIX Totals Keep Their Digits"): pivot aggregates use `G6`, so seven-digit totals print in exponent form. Fragment `changelog.d/st65-matrix-text-in-static-pdf.md`. **Review:** pending — implemented by Claude Opus 5.5 in ef0555ae4. | — | S (1 day) |
| [x] ST62 | **Paginated delivery remainder (R18).** For `All` and one category, assert page numbering in the exported PDF and the group totals inside the PDF itself. Today MATRIX renders as an image in static PDF export, and its totals are checked only in the preview manifest. If that needs a text rendering of MATRIX, split the product change into its own task first (split as ST65). **Done (Claude Opus 5.5, 2026-12-01):** the R16 journeys (`PortalPublisher_…` and `DesktopStudio_PaginatedDetailRowsAndTotals_PersistAcrossReopenForAllAndFilteredCategory`) export a PDF for `All` and for `Hardware` after reopening. The export helper already asserted `Page N of M` on every page; each group's total is now also asserted in the PDF text as its category followed by its total on one row (`Hardware 105`, `Electronics 180`; `Hardware` alone for the filtered export, where `Electronics` must be absent), alongside the detail rows and grand total. The product change this needed was split out and done as ST65 (`ef0555ae4`). With ST65 reverted the desktop journey fails: "The PDF for @category='All' has no 'Hardware 105' group total row"; with it both hosts pass. Tests: the 29 PDF/paginated/matrix/export browser journeys pass. Fragment `changelog.d/st62-paginated-delivery-remainder.md`. **Review:** pending — implemented by Claude Opus 5.5 in f05f17dbf. | R16 (done), ST65 | S (1–2 days) |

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
