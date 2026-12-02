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

### Native execution and interactive SQLite

- [x] **EXEC-BIND · Native parameters and structured SQLite reruns.** Fix
  SQLite marker translation, quoted SQL in the shared translator, and
  SQLite interactive connection upserts. Cover provider binding and
  replacement against a local SQLite file, cached PostgreSQL, SQL Server
  and MySQL fixtures, and an isolated VS Code source extension host.
  Build `345f9f133` passed 155 scoped tests, 53 isolated columnar tests,
  12 canonical CLI checks and seven same-profile F5 runs. The strict docs
  and syntax index audits passed. The full sandbox lane returned 7,364
  passed, 13 skipped and 209 failures, including host process launch,
  sandbox paths, resource limits and assertions. Rerun the full lane
  in the supported release environment and test the exact candidate
  CLI, sample package and installed VSIX at freeze.
  **Merged with `fix/execute-contract` (Claude Opus 5.5, 2026-12-02):** both fixed the same
  defects. Its code is superseded by EX01 (`ParameterUtility`, every connector) and EX02 (declared
  targets for every connector), which were reviewed and accepted. Its tests are kept:
  `SqliteConnectionDeclarationTests` passes unchanged, and `ParameterUtilityTests` is adapted to the
  owner's rule that a bare `?` is always a marker (PostgreSQL's jsonb `?` is written `jsonb_exists`
  in a block with values). Its changelog fragment is folded into
  `changelog.d/execute-parameter-markers.md` and `changelog.d/connection-upsert-declared-target.md`.
  **Review:** pending — implemented by Codex in `9d9b4b776`.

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

### 1.4 EXECUTE contract and connector correctness (v0.24.0)

Owner assignment from the Academy 002 investigation. EX01 to EX06 and EX08 were reviewed, accepted
and removed; their changelog fragments keep the record. The branch `fix/execute-contract` is merged
into `release/v0.24.0`.

- [x] **EX07 · Remote stored procedures** (owner decision 4). `EXECUTE conn.schema.proc` calls the
  database's procedure on SQL Server, PostgreSQL, MySQL and Oracle.
  - Supports named and positional arguments, `OUTPUT` write-back and `INTO` (last rowset), and the
    call joins the transaction.
  - PostgreSQL uses `CALL` for a procedure and `SELECT * FROM` for a function.
  - Oracle commits on its own and reads no `REF CURSOR` rows.
  - Other connections, such as SQLite, give a "cannot call stored procedures" error.
  - The Oracle splitter keeps PL/SQL units whole, up to a line holding only `/` or the end of the
    block.
  - The argument list stops at `INTO`.
  - Tests: `RemoteProcedureContractTests` (all four databases), `RemoteProcedureDispatchTests`,
    `OracleStatementSplitTests`.
  - Fragment: `changelog.d/remote-stored-procedures.md`.
  - The second-agent review (Antigravity, Gemini 4 Neon, 2026-12-02) found that
    `AstSerializer.FormatExecuteProcedure` dropped `INTO #t`, so canonical formatting changed what
    the call loads. Fixed in 702be67a5: `INTO` is serialized, and
    `RemoteProcedureDispatchTests.ProcedureCall_RoundTripsThroughToSql` (two of its three cases fail
    without the fix) passes.
  - **Review:** pending — fix implemented by Claude Opus 5.5 in 702be67a5; needs a second agent (a
    different model) to re-review.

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
