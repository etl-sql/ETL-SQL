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
| [x] HY06 | **Certification results.** Keep the baselines CI reads, replace raw run folders with one summary page per evidence family, and send raw output to Actions artifacts and release assets. Finish line: CI baseline comparisons and the release-evidence workflow pass with the reduced tree. **Done (Claude Opus 5.5, 2026-12-02):** every tracked entry was mapped to its readers (CI, scripts, tests, `src`, and paths named inside kept files). Kept: `baseline-smoke/standard.json`, `spill-alloc-budgets/`, `gate-f-1b/gate-f-report.json`, the billion-row, native-path and HA scenario manifests, `columnar-crossover-admission.json` with the `columnar-crossover-benchmarks/latest/` capture it names, and `lean-worker/`. Removed 178 raw run files. The three production-canary journey templates that `test-certification-source.mjs` copies moved to `scripts/checks/fixtures/production-canary-journey-evidence/`. `certification-results/README.md` is now the evidence index: what stays and its reader, then one summary per family, linking removed files at commit `73d98446c`. Doc links (benchmarks, release records, v0.13/0.19/0.20 performance pages, fallback-ranking decision) and four engine comments are repointed. `.gitignore` ignores the folder except an allowlist, so local runs cannot add raw output. Raw output already went to Actions artifacts (Release Evidence deployment, canary and HA soak uploads) and to release assets (`publish-release.ps1` certification ZIP from `artifacts/release-evidence/<version>/`), so no workflow change was needed beyond a comment. Checks: docs audit strict passes (1166 files, 0 broken links); `test-cert-baseline-classes`, `test-cert-baseline-missing-scenarios`, `test-alloc-budget`, `test-certification-source`, `test-release-evidence-reports` and `test-docs-audit` pass; the 81 tests in the manifest, crossover, native-path, lean-worker, HA soak and CLI orchestrator classes pass (the crossover test caught the capture first being removed, so it was restored); `Test-GateFEvidence.ps1 -RequiredScenario All` passes against the report's commit (its default compares with HEAD and fails before this change too). Not run locally: the hosted CI scale comparison and the Release Evidence workflow, which run on the next push. Ledger regenerated. Fragment `changelog.d/hy06-certification-results.md`. **Review:** pending — implemented by Claude Opus 5.5 in 56860b753; needs a second agent (a different model) to review | HY01 (done) | M |
| [x] HY09 | **Code analyzers.** Report IDE0051, IDE0052 and CA1812, run InspectCode and `knip`, record baselines, and remove findings in batches. Finish line: baselines recorded and the first removal batch merged with tests green. **Done (Claude Opus 5.5, 2026-12-02):** three reports, each with a baseline in `build/analyzers/` (README there) and `--write`/`--check` modes for HY10. (1) `scripts/Measure-DeadCode.mjs`: a `--no-incremental` solution build with `ReportDeadCode=true`, which loads `build/analyzers/dead-code.globalconfig` and lists IDE0051/IDE0052/CA1812 in `WarningsNotAsErrors` (normal builds unchanged; Slopwatch rejected an earlier `TreatWarningsAsErrors=false`). (2) `scripts/Measure-InspectCode.mjs`: `UnusedMember.Global`/`UnusedType.Global` from JetBrains InspectCode 2026.3.0.2. Its license is proprietary (free use; no redistribution or reverse engineering; JetBrains may name users as customers), so the owner approved it 2026-12-02 as a development-only AGENTS.md §11 exception: not pinned in `.config/dotnet-tools.json` and never in the repository; the script installs it into `~/.cache/etl-sql/resharper-clt/<version>`, outside the repository, and prints the packaged license path; only the findings are committed. Recorded in the hygiene strategy's tools table. (3) `scripts/Measure-Knip.mjs`: knip 6.50.0 pinned in `scripts/knip/` (MIT; Dependabot entry added; `node_modules` ignored) with configs for the VS Code extension and its `ui/` webview. The Portal and report-runtime browser sources are left out, with the reason in the script: no package, and imports resolved through generated host copies. Verified ignores only: `@types/vscode`, plus `tailwindcss` (imported from CSS). Baselines: Roslyn 138 before the batch and 80 after (IDE0051 8, all in tests; IDE0052 29; CA1812 43); InspectCode 471 (341 members, 130 types); knip 34 (3 unused webview components, 3 unused dependencies, 9 exports, 19 types). The ledger summary now shows the counts. **First removal batch:** every IDE0051 finding in `src/` (Roslyn's remove-unused-member fix, run until stable) plus never-read fields, 29 files, 621 lines. None of the findings was a dropped feature: FTP credentials, the SFTP timeout and the orchestrator API key are applied where received; `HtmlSanitizer`'s allowlists and regexes were stale copies after the move to `ConstrainedHtmlPolicy`; Excel's live path already does `ResolveSheet`'s lookup; the purge wrapper's live twin is `PurgeUnreferencedSpillChunksAtRoot`. A support-bundle comment the fix dropped was restored. The remaining IDE0052 fields (loggers, DI and primary-constructor parameters, `SchedulerObservability.MeteringOutboxPending`) are left for the next batch. Tests: 2,325 of 2,329 in the affected `ETL-SQL.Tests` areas passed (2 skipped). The 2 failures read removed members by reflection, and both now check the live code (SFTP via `Options["TIMEOUT_SECONDS"]`, spill purge via `PurgeUnreferencedSpillChunksAtRoot`). A third reflection test, of the `COMP:` session compression unused since April, was removed. 38/38 in those classes and 58/58 Portal execution and data-source tests pass. Build clean with warnings as errors; Slopwatch clean; docs audit strict passes; third-party inventory up to date. Fragment `changelog.d/hy09-code-analyzers.md`. **Review:** pending — implemented by Claude Opus 5.5 in e251f43d8; needs a second agent (a different model) to review | HY01 (done) | M |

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
| [x] ST60 | **Report failure and repair, both hosts (R14).** As a Publisher in Portal and in desktop Studio, in one dashboard and one paginated report: type a code change, reopen a helper, cancel it, then make a visual edit. Assert the untouched text, selection and scroll position are kept. Then introduce a syntax error, check the diagnostic and that the last valid canvas is kept, repair it with the keyboard, and preview to the exact expected values. **Done (Claude Opus 5.5, 2026-12-01):** `StudioReportRepairJourneyTests.cs` runs four journeys (desktop Studio and Portal as a Publisher, each on a dashboard and a paginated report over the R16 products table, with 60 note lines so the code scrolls). Each journey types " Revised." onto note 31 and selects notes 40–41 with the keyboard, then scrolls the code with the wheel. It then reopens Step 1 (Choose data) and cancels it; the later steps first ask a reopened report to choose data, so cancelling them would only dismiss that prompt. Then it renames the table on the canvas. After each step the whole script must equal the previous text plus only that change, and the selection (anchor, head, text) and scroll position must be unchanged. It then types `OOPS ` before `CREATE VISUAL category_totals`: an error marker appears in the code, a notice names `Line N, column 1`, and the canvas keeps both visuals with the rename. Five Backspaces repair it, the script equals the renamed text again, and the report shows exact values: paginated through Step 7's preview manifest (every product row, `Hardware 105`, `Electronics 180`), dashboards on the canvas table (real column headings and every product row). Four product bugs found and fixed: (1) a canvas edit replaced the whole editor text, dropping the selection and scroll; `onScriptChange` now uses `replaceAll`, and `replaceAll` lets CodeMirror map the selection; (2) the surgical patcher's clause span took the whitespace before `)`, so rewriting a statement's last clause pulled `);` onto its line (`DesignerScriptPatcherTests.EditingTheLastClause_KeepsTheLineBreakBeforeTheClosingParenthesis`, red then green); (3) desktop `/api/designer/parse` returned the parser's recovered design, which skips the broken statement, with no error, so the canvas lost that visual; it now returns the error and no design, like the Portal (`DesignerParse_ReportsARecoveredSyntaxErrorInsteadOfADesignMissingAVisual`, red then green), and the client keeps its design when an error is present; (4) canvas TABLE cards labelled real sample rows with placeholder headings; they now use the columns the rows were sampled with. Reverting the fixes for (1), (3) or (4) turns the journeys red (selection/scroll differ, no error notice, placeholder headings). Tests: the 4 ST60 journeys and all 219 Studio/designer browser journeys pass. Rerun alone, the unit tests that failed in a full `ETL-SQL.Tests` run pass, except one. Those failures were memory-grant refusals while the browser suite ran alongside, with the host reporting 0 MB of available RAM. The exception is `OdbcTransactionCloneTests`, which needs an ODBC driver this machine lacks (IM002). Slopwatch clean. Fragment `changelog.d/st60-report-failure-and-repair.md`. **Review:** pending — implemented by Claude Opus 5.5 in 1b4a4e40b | — | M (3 days) |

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
