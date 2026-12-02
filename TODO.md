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

### 1.4 EXECUTE contract and connector correctness (v0.24.0)

Owner assignment from the Academy 002 investigation, with owner decisions 1 to 6 (2026-12-02). All
work is on the local branch `fix/execute-contract` (worktree `ETL-SQL-execfix`), not yet merged
into `release/v0.24.0` or pushed. Shared evidence for every item below:

- Build: 0 warnings, 0 errors.
- EXECUTE regression set: 206 of 206 pass on SQLite, SQL Server, PostgreSQL, MySQL and Oracle.
- Full `ETL-SQL.Tests` run: 10,612 passed, 21 failed, 24 skipped. Run alone, the failing classes
  pass 137 of 138. The one remaining failure is `OdbcTransactionCloneTests` (IM002: no ODBC driver
  on this machine), which also fails on the release branch.
- LanguageServer 477/477.
- Docs and syntax-index audits pass (strict). Changelog coverage is present. Slopwatch is clean.

Each item still needs a second agent (a different model) to review it.

- [x] **EX01 · Parameter markers bind natively.** `?` and `?n` in `EXECUTE ... WITH` are translated
  by a dialect-aware scanner, not a regex.
  - Strings, quoted identifiers, comments, PostgreSQL dollar quotes and PostgreSQL `?` operators are
    left alone.
  - `?0`, or a marker without a value, is an error that names the marker.
  - SQLite, Oracle and ODBC now translate. RUN SCRIPT, the TUI editor, REFRESH DATASET and local EXEC
    pass the script text, so native bodies go out as written.
  - Tests: `ParameterMarkerTranslationTests`, `SqliteExecuteParameterTests`,
    `ExecuteParameterContractTests`.
  - Fragment: `changelog.d/execute-parameter-markers.md`.
  - **Review:** pending — implemented by Claude Opus 5.5 in dbd491fe7; needs a second agent (a
    different model) to review.
- [x] **EX02 · Interactive connection upsert keeps its declared target.** A re-run of
  `CREATE CONNECTION`, `CREATE OR ALTER CONNECTION` or `ALTER CONNECTION` used to rebuild the
  connection from a label such as `SQLITE`. It now uses the target the connection was declared with.
  A failed replacement keeps the earlier connection.
  - Tests: `ConnectionUpsertTests`, `ConnectionUpsertDatabaseTests`.
  - Fragment: `changelog.d/connection-upsert-declared-target.md`.
  - **Review:** pending — implemented by Claude Opus 5.5 in 8a3e1c156 and b24dc20a9; needs a second
    agent (a different model) to review.
- [x] **EX03 · INTO loads the last rowset that has columns (breaking for `EXEC ... AT`).**
  - Connector fixes:
    - SQLite now reads every rowset.
    - Oracle no longer merges statements.
    - SQL Server and ODBC no longer drop empty rowsets or merge across a 10,000-row batch.
  - `ResultCapture.Select` is shared by blocks, `EXEC ... AT` and procedure calls. It warns when
    rowsets are left out.
  - `EXEC ... AT ... INTO` loads only the last rowset (owner decision 3). This is recorded in
    `BREAKING_CHANGES.md` with `COMPAT_BREAK` and `CompatBreak` tests.
  - Tests: `SqliteExecuteCaptureTests`, `ExecuteCaptureContractTests`,
    `ExecuteIntoLastRowsetCompatTests`.
  - Fragment: `changelog.d/execute-into-last-rowset.md`.
  - **Review:** pending — implemented by Claude Opus 5.5 in f47a77e8d and 440b0067d; needs a second
    agent (a different model) to review.
- [x] **EX04 · SQLite binds a native block's whole numbers as INTEGER** (owner decision 2), through
  the optional `INativeParameterBinding`. This applies only to `EXECUTE` blocks and `EXEC ... AT`;
  compiled pushdown keeps its binding.
  - Tests: `SqliteExecuteParameterTests` (`LIMIT ?1`, dynamic EXEC, compiler pushdown unchanged).
  - Fragment: `changelog.d/sqlite-native-integer-binding.md`.
  - **Review:** pending — implemented by Claude Opus 5.5 in f66f4f634; needs a second agent (a
    different model) to review.
- [x] **EX05 · Native blocks read with the database's quoting** (owner decision 6).
  - When a body does not lex as ETL-SQL, or would end at a different `END`, it becomes one
    `NATIVE_TEXT` token that is sent as written.
  - A `BEGIN TRANSACTION`, `BEGIN;` or `BEGIN WORK` inside a block no longer opens a level.
  - `EXECUTE 'child.etlsql'` parses with its source text.
  - Known limits, documented: `END IF`, `END LOOP` and `END WHILE`, and `'C:\'AS`.
  - Tests: `NativeBlockQuotingTests`, `NativeQuotingContractTests` (PostgreSQL, SQL Server, Oracle
    and MySQL quoting), and the child-script Theory over RUN SCRIPT and EXECUTE.
  - Fragment: `changelog.d/native-block-quoting.md`.
  - **Review:** pending — implemented by Claude Opus 5.5 in 347ab3167 and 030336273; needs a second
    agent (a different model) to review.
- [x] **EX06 · Native SQL joins an open ETL-SQL transaction (breaking)** (owner decision 5).
  - Blocks and `EXEC ... AT` enlist their connection.
  - A native `COMMIT` or `ROLLBACK` inside an open transaction is an error; `ROLLBACK TO` is allowed.
  - Oracle warns instead of joining. MySQL and Oracle DDL implicit commits are documented.
  - Recorded in `BREAKING_CHANGES.md`.
  - Tests: `SqliteExecuteTransactionTests` (CompatBreak; 7 of 12 fail without the fix) and
    `NativeTransactionContractTests` (PostgreSQL, SQL Server, MySQL and Oracle).
  - Fragment: `changelog.d/native-sql-transactions.md`.
  - **Review:** pending — implemented by Claude Opus 5.5 in fece06191; needs a second agent (a
    different model) to review.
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
  - **Review:** pending — implemented by Claude Opus 5.5 in 9fe45734c; needs a second agent (a
    different model) to review.
- [x] **EX08 · EXECUTE contract documentation.**
  - `execution-blocks.md` covers markers, INTO capture, native quoting, transaction scope and
    stored procedures per connector.
  - `execute.md` drops the `EXECUTE MyDB '...'` example, which never ran. Its error now names the
    forms that work (`RemoteProcedureDispatchTests.AConnectionNameAlone_PointsToTheFormsThatWork`).
  - The SQLite, MySQL, Oracle, `CREATE`/`ALTER CONNECTION` and `@@RESULTSETS` pages are updated.
  - The grammar gains `WITH (...)`, `?n`, procedure `INTO` and POSITION's first argument
    (`EbnfConformanceTests`).
  - The slopwatch baseline moves six kept findings to their new lines (67c9dce97).
  - Fragment: `changelog.d/execute-contract-docs.md`.
  - **Review:** pending — implemented by Claude Opus 5.5 in 69d4c7f4b; needs a second agent (a
    different model) to review.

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
