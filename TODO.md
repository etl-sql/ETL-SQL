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

- [x] **Parser query nesting cap (found during HY09).** A script of a few thousand `(` recursed
  through `Parser.ParseQuery`/`ParseQueryTerm` and the `IsParenthesizedQueryAt` lookahead until the
  stack overflowed, ending the process; the Portal test host crashed this way on
  `ScriptDagProjectionServiceTests`' hostile input. Affected since v0.22.0 (029d50852, WITH in every
  query expression). **Done (Claude Opus 5.5, 2026-12-02):** query nesting is capped at 100 levels,
  like expression nesting, and deeper input is a syntax error. `CoreExpressionParserTests`: the new
  deep-nesting tests crash the test host without the fix and pass with it; a 50-level
  query with UNION still parses. Portal 1,761/1,761 after the fix. Fragment
  `changelog.d/parser-query-nesting-depth.md`. **Review:** pending — implemented by Claude Opus 5.5
  in 7ff400fbd; needs a second agent (a different model) to review.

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
| [x] HY09b | **Code analyzers, second removal batch.** Remove the remaining Roslyn and `knip` findings and shrink both baselines. Finish line: Roslyn and `knip` baselines at their new lows with tests green. **Done (Claude Opus 5.5, 2026-12-02):** Roslyn 80 to 0 and `knip` 34 to 0 (InspectCode not rerun, at the owner's call; its baseline is unchanged at 471). Every never-read field in `src/` is removed (13 loggers, plus injected services and copies of values held elsewhere); a constructor loses a parameter only where every caller is in the repository. Two findings were symptoms and are fixed instead: `LanguageService` stored the host's function registry and never read it, so 32 registered functions (`IIF`, `DATEADD`, `NOW`, `CONCAT_WS` and others) were never offered in completion; they now are (`GrammarLanguageServiceTests.FunctionSuggestions_IncludeFunctionsOnlyTheRegistryKnows`). `FormattingProvider` silently dropped every `etlsql.format` client setting when one did not convert; it now logs a warning (`FormattingProviderTests.Formatter_WarnsAndStillFormats_WhenClientSettingsCannotBeRead`). The outbox-pending gauge is created in a static constructor, since the `Meter` holds it (`SchedulerServiceTests.SchedulerObservability_PublishesOutboxPendingGauge`). Tests: unused helpers, three never-read fields and two unused test doubles removed (one a telemetry helper left from a test deleted with snapshot migration in October), plus its Slopwatch baseline entry. CA1812 is now counted for `src/` only, because it cannot see JSON- or DI-created types and 41 of its 43 test findings were those (reason in `Measure-DeadCode.mjs` and `build/analyzers/README.md`). `knip`: unused webview components `BubbleGraph`, `ExecutionConsole` and `VariablesTab` (the sidebar explorer shows script variables) and unused dependencies `@vscode/webview-ui-toolkit`, `framer-motion` and `tailwind-merge` removed, with the inventory, notices and SBOM map; 27 file-local symbols no longer exported. Checks: LanguageServer 477/477; Portal 1,761/1,761; `ETL-SQL.Tests` 10,442 passed, 11 skipped, 16 failed in the full parallel run, and all 115 tests in those 16 failures' classes pass alone (memory pressure, as recorded for ST60); extension typecheck, lint and 353 unit tests; webview build and 147 tests; Slopwatch clean; docs audit strict; third-party inventory up to date. Ledger regenerated. Fragment `changelog.d/hy09-dead-code-batch-2.md`. **Review:** pending — implemented by Claude Opus 5.5 in 5161dedfc; needs a second agent (a different model) to review | HY09 (done) | M |

## Tier 2 — next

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
