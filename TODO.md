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

### 1.5 EXECUTE follow-ups from the contract review

Defects found while reviewing the next native-execution features (owner selection, 2026-12-02).
The features themselves are on the roadmap: named parameters, variable capture, per-block timeout,
and the later native-execution entries.

- [x] **EX09 · Native blocks can be cancelled.** `ExecutePushdownStatementHandler` calls
  `ExecuteRawSql(sql, parameters)` without `context.CancellationToken`, and its own `LoadIntoTable`
  writes without it, so cancelling a run does not stop an `EXECUTE conn BEGIN ... END` block.
  `EXEC (...) AT` already passes the token. Pass it to both calls.
  - Fixture: a SQLite block running a long recursive CTE, cancelled after the first batch, ends
    with a cancellation and releases its connection. A SQL Server container block with
    `WAITFOR DELAY '00:01:00'` stops within seconds of cancelling.
  - Depends on: none. Environment: local, plus the SQL Server container. Size: S (under one day).
  - Evidence: `NativeBlockCancellationTests` — a connector that honors only the token it is given
    sent all 100 batches before the fix and 1 after; a SQLite block over a 5M-row recursive CTE
    stops on cancel. The SQL Server `WAITFOR` container fixture was not run: the built-in
    connectors already fall back to the run's token, so the fake connector is the case the fix
    changes. Changelog: `changelog.d/ex09-native-block-cancellation.md`.
  - **Review:** pending — implemented by Claude Opus 5.5 in ba5b15962; needs a second agent (a
    different model) to review.
- [x] **EX10 · Connection-prefix stripping skips strings and comments.** The regex in
  `ExecutePushdownStatementHandler` removes `conn.` everywhere except after `.` or a word character,
  so `'see ehr.notes'` reaches the database as `'see notes'`. Its comment says literals are
  protected, but they aren't.
  - Fix: strip only in SQL code, using the dialect-aware scanner from `ParameterUtility`. That
    means making the connection's `SqlParameterDialect` visible to the engine. A property on
    `IDatabaseSource` that defaults to `Generic` is the candidate. Named parameters need the same
    thing.
  - Fixture: `FROM ehr.dbo.T` is stripped. `'ehr.x'`, `-- ehr.x`, `/* ehr.x */`, `[ehr.x]` on
    SQL Server and `$$ehr.x$$` on PostgreSQL are unchanged.
  - Depends on: none. Environment: local. Size: S.
  - Evidence: `NativeBlockQualifierTests` — a SQLite block selecting `'see db.notes'` returned
    `see notes` before the fix and `see db.notes` after; unit theories cover code, strings,
    comments and each dialect's quoting, plus the old `PushdownPrefixStripTests` cases (that file
    tested a copy of the regex and is removed). Instead of a new `IDatabaseSource` property, the
    scanner dialect comes from the connector's existing `Dialect` name via
    `ParameterUtility.DialectOf` (unknown names scan as `Generic`); named parameters can use the
    same mapping. Changelog: `changelog.d/ex10-native-block-qualifier-strings.md`.
  - **Review:** pending — implemented by Claude Opus 5.5 in 9439a123f; needs a second agent (a
    different model) to review.
- [ ] **EX11 · Snowflake and BigQuery follow the marker contract.**
  [Execution Blocks](docs/reference/statements/execution-blocks.md) documents `?`, `?n` and `@pN`
  for every connection, but these two connectors send the SQL without `ParameterUtility`:
  - Snowflake binds values named `"0"`, `"1"` against the raw text.
  - BigQuery binds named `p0`, `p1`, so `?` and `?n` fail.

  Work:
  - Add `Snowflake` and `BigQuery` scanner dialects. Snowflake needs `$$` bodies. BigQuery needs
    backtick identifiers, `#` comments, triple-quoted strings and `r''`/`b''` prefixes.
  - Add an output hook to the translator, since Snowflake's native markers are not `{prefix}pN`.
  - Document that BigQuery types a `NULL` value as `STRING`.

  Fixture: dialect tests in `ParameterUtilityTests`, and a live block on each warehouse using `?`, a
  reused `?1` and `@p0`.
  Depends on: none. Environment: a Snowflake account and a BigQuery project; record the access wait
  separately. Size: M (about three days).
  - Status (Claude Opus 5.5): BigQuery is verified; Snowflake still needs a real account, so this
    stays open. Snowflake and BigQuery scanner dialects, a marker-format overload of
    `ParameterUtility.ProcessParameters`, and `PrepareRawSql` in both connectors. Snowflake sends
    positional `?`, one binding per marker, named `"1"`, `"2"`, ... (the old `"0"` was off by one; a
    reused `?1` binds its value again). BigQuery sends `@p0`, `@p1`.
    `WarehouseMarkerContractTests` and the dialect tests in `ParameterUtilityTests` (5 failed
    before the change) pass. `BigQueryIntegrationTests.ExecuteRawSql_BindsEachMarkerForm` passes on
    the goccy/bigquery-emulator container. The NULL typing is documented in `execution-blocks.md`.
    Changelog: `changelog.d/ex11-warehouse-parameter-markers.md`.
  - Still to do: the Snowflake live block, with `?`, a reused `?1` and `@p0`, on a real account.
    The nnnkkk7 Snowflake emulator cannot stand in: it ignores the bindings the .NET driver sends,
    for `:1` and `?` alike (the SQL reaches DuckDB with the markers still in it; see the emulator's
    open issue #59 on .NET driver compatibility). Also check the bulk `INSERT` path there, which
    still binds `:0`, `:1` as `"0"`, `"1"`.
- [x] **EX12 · BigQuery retries don't run a query twice.** `ConnectorRetryPolicy.ForBigQuery`
  retries all of `ExecuteQueryAsync` on HTTP 408, 429, 500 and 503 and on `TimeoutException`. A
  timeout while polling a job whose DML already ran submits the job again.
  - Candidate fix: create one job ID per call and reuse it on every attempt. BigQuery answers 409
    for a duplicate job ID, and the retry then reads the existing job. Retrying only job creation
    is the alternative.
  - Fixture: a fake client that fails after the job is inserted, where the test shows exactly one
    job submitted. A live run that retries a `MERGE` once and changes the rows once.
  - Depends on: none. Environment: local for the fake, a BigQuery project for the live run.
    Size: S.
  - Evidence: `BigQueryJobRetryTests.ALostResponse_DoesNotSubmitTheQueryAgain` uses a fake client
    that accepts every job and loses the first response. Before the fix it saw two jobs submitted;
    after, one. `BigQueryDataSource.RunQueryAsync` fixes the job ID up front and reads the existing
    job on 409; results polling retries without resubmitting. The SELECT read path uses it too. The
    BigQuery emulator tests pass through the new job path. Not done: the live `MERGE` retry on a
    BigQuery project. Changelog: `changelog.d/ex12-bigquery-retry-single-job.md`.
  - **Review:** pending — implemented by Claude Opus 5.5 in 475cf1764; needs a second agent (a
    different model) to review.

### 1.6 RELDATE variable resolution

- [x] **RD01 · Resolve `RELDATE` variables in SQL pushdown and compiled queries.** `DECLARE @start RELDATE = 'M-1'`
  auto-resolves in engine-context queries (`#temp` tables) via `ExpressionEvaluator.EvaluateVariable`,
  but fails in pushed-down and compiled SQL (`SELECT`, `DELETE`, `UPDATE`, `INSERT`, `MERGE`,
  `FOREACH`, `EXECUTE ... BEGIN`). `QueryCompiler.DeclaredVariable` calls `_evaluator.GetVariable(name)`
  → `VarContext.GetVariable(name)`, bypassing `RelDateResolver.ResolveValue` and binding the raw
  expression string (`'M-1'`) as `@p0`. On SQLite this silently returns 0 rows; on typed SQL
  backends (SQL Server, PostgreSQL, Oracle) it fails with a date conversion error.
  - Also audit and fix the other raw `VarContext.GetVariable` read paths that skip `RELDATE`
    resolution (`ExpressionEvaluator.InterpolateStringVariables` for `'${@start}'` and
    `ExpressionEvaluator.TryResolveIdentifier`), and update `docs/reference/functions/datetime/reldate.md`
    so the `DECLARE RELDATE` example uses `@window` directly instead of `RELDATE(@window)`.
  - Fixture: `DECLARE @start RELDATE = 'M-1'; SELECT id, date_order FROM db.Orders WHERE date_order >= @start;`
    pushed down to SQLite (and compiled for MSSQL/Postgres/Oracle dialects via `QueryCompiler`) binds
    the resolved `DateTime` / `DateTimeOffset` value, not `'M-1'`, and returns matching rows.
    String interpolation `'${@start}'` resolves the date as well.
  - Depends on: none. Environment: local. Size: S.
  - Evidence: `RelDateVariableResolutionTests` (compiled MSSQL/Postgres/Oracle binding,
    interpolation, `@start` equals `RELDATE('M-1')`, SQLite pushdown returns the rows) — 5 failed
    before the fix, all pass after. Reads go through `RelDateResolver.ResolveVariable`; the stored
    expression is unchanged for report backup/restore. `reldate.md` uses `@window` directly.
    Changelog: `changelog.d/rd01-reldate-variable-resolution.md`.
  - **Review:** pending — implemented by Claude Opus 5.5 in ba5b15962; needs a second agent (a
    different model) to review.

### 1.7 Sprint pull-in from the roadmap (owner selection, 2026-12-02)

Pulled from `ROADMAP.md` for the rest of the v0.24.0 sprint (8 working days), in this order. ETL-SQL
Studio work waits for its own sprint. Sizes follow the roadmap: S is 1–2 days, M is 3–5, so this is a
full sprint; if it runs long, RG05 moves back to the roadmap first.

- [ ] **MX01 · MATRIX totals keep their digits.** `MatrixPivotBuilder` formats every aggregate with
  `G6`, six significant digits, so a group or grand total of 1,234,567.50 shows as `1.23457E+06` in
  the browser matrix and, since ST65, in the static PDF. Format with the precision the source value
  carries, the way TABLE grand totals are formatted.
  - Fixture: a pivot test with a seven-digit decimal total keeps every digit in the payload, the
    preview and the exported PDF.
  - Depends on: none. Environment: local. Size: S.
- [ ] **MX02 · MATRIX row totals and subtotals in static PDF.** `MatrixPivotBuilder` emits only the
  `rowTotalsEnabled` and `subtotalsEnabled` flags; the browser computes the row-total column and the
  subtotal rows, so `PdfExporter.MatrixAsTable` leaves them out. Compute them in `MatrixPivotBuilder`
  (or a shared helper) and render them in `MatrixAsTable`.
  - Fixture: a static PDF export of a multi-column `MATRIX` with `ROW_TOTAL = ON` and
    `SUBTOTALS = ON` prints the row-total column and the subtotal rows as text matching the browser
    preview.
  - Depends on: MX01 (same builder). Environment: local. Size: S.
- [ ] **NM01 · `@@ROWCOUNT` after a native block.** Today it counts only rows loaded by `INTO`: it
  reads 0 after a DML-only block, and 0 after `EXEC ... AT ... INTO`, whose load adds nothing to the
  run telemetry. It becomes the rows loaded into the target when there is one, otherwise the
  database's affected-row count, the same for blocks and `EXEC ... AT`. Row-count meaning differs by
  database (SQL Server totals a batch unless `NOCOUNT` is set); document it, don't normalize it.
  - Fixture: tests for DML-only, `SELECT ... INTO` and mixed blocks on SQLite and the four container
    databases.
  - Depends on: none. Environment: local plus the container databases. Size: S.
- [x] **NP01 · Bare `?` in a named PostgreSQL block (decision).** Decided (owner took the
  recommendation, 2026-12-02): in a block whose WITH list is all named, a bare `?` is not a marker. On
  PostgreSQL it passes through as the jsonb operator, so `jsonb_exists` is not needed there; on
  every other connection it is an error before any SQL is sent, as the named-list rule below says.
  Positional blocks keep today's rule (a bare `?` is always a marker).
- [ ] **NP02 · Named parameters for blocks and `EXEC ... AT`.** Named WITH entries on
  `ExecutePushdownStatement` and `ExecStatement`, AST serializer, grammar, a scanner pass that
  rewrites `?name` to indexed markers in the connection's dialect (`ParameterUtility.DialectOf`),
  NP01's outcome, and the docs section in `execution-blocks.md`. Rules (owner design review,
  2026-12-02):
  - `?name`, starting with a letter or `_`, takes the WITH value of that name, any number of times,
    in any statement of the block. Names match case-insensitively.
  - A name given twice in WITH is a parse error. A `?name` with no WITH entry, or a WITH entry no
    marker uses, is an error before any SQL is sent.
  - A WITH list is all named or all positional. In a named list, `?n` and `@pN` are errors, and a
    bare `?` follows NP01.
  - `name = expr` is the only named form. `WITH (@x)` stays positional. `@x = expr` in WITH becomes
    a parse error with a hint; today it parses as a comparison.
  - `EXEC (@sql) AT conn WITH (name = expr)` follows the same rules, checked at run time.
  - WHAT IF and logs show parameter names, never values.
  - The engine resolves names to indexed markers, so connectors keep receiving an ordered value
    list. Stored-procedure calls keep `@Param = value`. No `WITH (@name)` shorthand.
  - Fixture: rule tests in `ParameterUtilityTests` and the parser tests; a block reusing a name
    across two statements passes on SQLite, SQL Server, PostgreSQL, MySQL and Oracle; `ToSql`
    round-trips the named list.
  - Depends on: NP01 (done), EX10 (done), EX11 (scanner dialects done; Snowflake live run open).
    Environment: local plus the container databases. Size: M.
- [ ] **NP03 · Named-parameter tooling.** The linter flags unknown and unused names in a literal
  block, the language server completes `?name` from the WITH list, and WHAT IF lists names.
  - Fixture: one test per surface.
  - Depends on: NP02. Environment: local. Size: S.
- [ ] **RG05 · Docker image lane.** PR CI never builds the Portal, Orchestrator, sandbox-worker or
  lean-worker Dockerfiles, so an image can go stale unseen. Add a `docker-images` lane to
  `scripts/ci-impact.json` for changes to any Dockerfile, `scripts/typecheck`,
  `scripts/sync-assets.js`, `scripts/lib/` or `src/`. On PRs, build each image's `browser-assets`
  stage (`npm ci`, preparation, `sync-assets.js -Check`); the nightly workflow builds all four images
  in full. No new build system; publishing and signing are out of scope.
  - Fixture: a PR that breaks a Dockerfile's Node stage fails the lane, `test-ci-impact.mjs` covers
    the routing, and a nightly run builds all four images.
  - Depends on: RG01. Environment: GitHub Actions. Size: S.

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
