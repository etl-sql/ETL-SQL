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
| RG01 | Require `Merge Gate` on `main` and `release/*` through a GitHub ruleset. Drop the per-job checks it replaces and prove that a PR which skips a required lane is blocked. | — | S |
| RG04 | Verify the first dependency and Action update PRs pass RG01. | RG01 | S |

## Tier 2 — next

### 2.1 PR regression lane

| ID | Remaining work | Depends on | Size |
| :--- | :--- | :--- | :--- |
| RG02 | Retain a hosted failure receipt for a test-only PR with one failing test outside the smoke filters, then verify that the required Merge Gate blocks it. The lane routing and local contract tests already shipped. | RG01 | S |

### 2.6 Reporting & presentation polish (from roadmap)

- [ ] **Remove the headless-browser PDF exporter (S).** v0.24.0 deprecates `PDF_MODE = AUTO |
  HOSTED | BROWSER`, `HOST` and `BROWSER_PATH` and moved the ReportPlayer to `STATIC`: its AUTO
  path printed a blank page. In the next release remove those options from the parser, grammar and
  docs, and delete `BrowserReportPdfExporter` with its DevTools client and process handling.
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

### 3.6 Agent readiness benchmark

Split from roadmap AR02 so fixture engineering is separate from run time.
[Agent Readiness backlog](ROADMAP.md#agent-readiness--make-etl-sql-the-tool-coding-agents-pick-for-data-work)

- [x] **AR02a — Benchmark fixtures and hidden checkers (M, 3–4 days).** Build and freeze the
  AB01–AB08 fixtures from the [task list](docs/benchmarks/agent-benchmark-tasks.md) (SQLite, CSV and a
  Postgres container) and a checker per task that scores the success criterion without being visible
  to the agent. Prove each checker passes a reference solution and fails a known-wrong one.
  Environment: Docker for Postgres; DuckDB and Python for arms A–B. Depends on: AR01 (done).
  **Done (Fable, uncommitted):** built and froze the harness under `tools/agent-benchmark/`:
  - **Fixtures and prompts.** Deterministic generator (`fixtures/generate_fixtures.py`, seed
    `20261201`) froze `fixtures/ab01`–`ab08` (2,000-row `customers.csv` with 60 blank emails, 20
    duplicate IDs, and mixed dates; `region_targets.csv` + pinned `postgres:16-alpine` compose and
    `postgres/init.sql` for AB02; two-batch SQLite incremental DBs for AB03; 50 orders + 143 valid /
    37 orphan lines for AB04; two-month `sales.db` for AB05; renamed `sales_v2.csv` + three-arm
    starters for AB07; 100-row `transactions.csv` with 7 negative rows + three-arm starters for
    AB08) and tool-neutral `prompts/AB01.md`–`AB08.md`.
  - **Hidden checkers.** Stdlib-only Python 3 checkers (`checkers/check_ab01.py`–`check_ab08.py`,
    `common.py`, `expected.json`) emit structured JSON verdicts, verify exact row counts/values/
    lineages/guards/diff bounds, and scan workspace scripts and logs for leaked secrets.
  - **Evidence.** `python tools/agent-benchmark/selftest.py` passed 12/12 checks, proving every
    checker passes its reference solution (including real Docker Postgres 16 + `ETL-SQL.exe` on
    AB02 and `ETL-SQL.exe` on AB07 and AB08) and fails a known-wrong solution. `dotnet slopwatch
    analyze` (0 issues), `dotnet format --verify-no-changes` (clean), and `Compile-Changelog.ps1
    -CheckCoverageOnly` passed.
  - **Known limits.** Arm B (`arm-b-duckdb/pipeline.sql`) starters for AB07 and AB08 are checked in
    but were not executed locally because the `duckdb` CLI is not installed on this machine; run
    them once DuckDB is installed before AR02b. AB01/AB03/AB04/AB05/AB06 reference checks in
    `selftest.py` used Python reference implementations (AB02, AB07, and AB08 ran `ETL-SQL.exe`).
  - Changelog: `changelog.d/ar02a-agent-benchmark-fixtures.md`.
  - **Review:** pending — implemented by Fable in uncommitted; needs a second agent (a different
    model) to review.
- [ ] **AR02b — Run the benchmark privately (S engineering, plus run time).** Run arms A–D across three
  agents at five runs each, triage every Arm D failure by cause, and write the go/no-go note.
  Run time and agent account access are recorded separately from engineering effort. Depends on: AR02a.
