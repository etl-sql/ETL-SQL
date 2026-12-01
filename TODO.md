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
| [x] RG01 | Require `Merge Gate` on `main` and `release/*` through a GitHub ruleset. Drop the per-job checks it replaces and prove that a PR which skips a required lane is blocked. **Progress (Claude, 2026-12-01):** ruleset `28483990` requires `Merge Gate` (up to date with the base) on `main` and `release/**`; repository admins can bypass, as `main` allowed before. `main`'s classic protection no longer lists `Build & Test` or `Build VS Code Extension`; it keeps both CodeQL analyses, `MSI In-Place Upgrade`, the PR requirement and conversation resolution. Locally, `evaluateMergeGate` fails a selected lane that is skipped or failed. **Done (Claude Opus 5.5, 2026-12-01):** proof PR #147, closed unmerged: a deliberate failure made `Merge Gate` fail, and GitHub reports `Merge Gate` as required (`isRequired: true`, `FAILURE`) for it. Receipt in the [release reliability plan](docs/architecture/roadmaps/release-reliability-plan.md#w7-local-gate-hygiene-below-the-cut-line). Fragment `changelog.d/rg01-rg02-merge-gate-required.md`. **Review:** pending — implemented by Claude Opus 5.5 (ruleset 28483990, PR #147, "docs(release): record the RG01/RG02 Merge Gate proof"); needs a second agent (a different model). | — | S |
| RG04 | Verify the first dependency and Action update PRs pass RG01. | RG01 | S |
| [x] RG06 | **Single-source Node.js version.** Add `.node-version` as the only stated Node major. Workflows use `node-version-file:`, Dockerfiles take `ARG NODE_VERSION` from it, and `node-toolchain.mjs` reads it. Add a check that `engines`, the version guards, workflows and Dockerfiles agree with it. Finish line: changing `.node-version` alone, plus `engines` and lock files, moves the toolchain, and a deliberately mismatched pin fails the check. **Done (Claude Opus 5.5, 2026-12-01):** `.node-version` holds `26`; 51 workflow steps, both composite actions and the manual-release template use `node-version-file` (perf-ab reads `candidate/.node-version`; publish-marketplace adds a one-file sparse checkout). `node-toolchain.mjs`, `Master-Release.ps1` and `Test-Environment.ps1` read the file; the browser and VSIX guards and `package-vsix.mjs` take the major from `engines` or `node-toolchain.mjs`. Dockerfiles keep a literal `FROM node:26-…` instead of `ARG NODE_VERSION`, because Dependabot cannot update an ARG-built tag (RG07); the check holds them to `.node-version` instead. `scripts/checks/test-node-version.mjs` passes on the repository and fails 8 mismatch cases, including a `node:27` stage, a `25.x` engines pin and a literal `node-version:`. Fixture trees that copy `node-toolchain.mjs` now copy `.node-version`; the five affected script tests and `Test-SharedWindowsPackaging.ps1` pass. Fragment `changelog.d/rg06-node-version-file.md`. **Review:** pending — implemented by Claude Opus 5.5 on release/v0.24.0 ("build(node): single-source the Node.js version"); needs a second agent (a different model). | NODE26 (done) | S |
| RG07 | **Base-image updates.** Add Dependabot `docker` entries for the four Dockerfile directories, grouped so the `node:` stages update together and match RG06's pin. Finish line: Dependabot opens a grouped base-image PR, and RG06's check rejects a `node:` bump that `.node-version` does not match. **Progress (Claude Opus 5.5, 2026-12-01):** every external `FROM` in the four Dockerfiles is pinned by digest (`node:26-bookworm-slim`, `dotnet/sdk`, `aspnet` and `runtime` `10.0`), so Dependabot has digest refreshes to propose; floating major-only tags would only ever offer major jumps. `.github/dependabot.yml` has one `docker` entry over the four directories, grouped as `base-images`, ignoring semver-major bumps of `node` (moved by `.node-version`) and `mcr.microsoft.com/dotnet/*` (moved by `global.json`). CI's pre-pull step now reads the pinned references from the Dockerfiles. `test-node-version.mjs` adds a digest-pinned `node:27` bump, which fails, and a same-major digest refresh, which passes. **Remaining:** Dependabot reads its config only from `main`, so the first grouped PR appears after v0.24.0 merges. | RG06 | S |

### 1.3 Repository hygiene

[Repository hygiene strategy](docs/architecture/roadmaps/repository-hygiene-strategy.md) and its
generated [ledger](docs/architecture/roadmaps/repository-hygiene-ledger.md).

| ID | Chunk and finish line | Depends on | Size |
| :--- | :--- | :--- | :--- |
| [x] HY03 | **Local disk cleanup.** Document a `git clean -ndX` preview and the untracked output folders in CONTRIBUTING.md. Finish line: a contributor can reclaim `release-validation/` and `scratch/` safely. **Done (Claude Opus 5.5, 2026-12-01):** CONTRIBUTING.md §1 "Reclaiming local disk space" lists the four safe folders and a path-limited `git clean -ndX`/`-fdX` pair. A preview here found that a bare `git clean -fdX` would also delete the local `CLAUDE.md`/`GEMINI.md`, `.claude/`, `.vscode/`, `.worktrees/`, `docker-compose.override.yml`, every `bin/`/`obj/`/`node_modules/` and the prepared asset manifests in `artifacts/`, so the section warns against it. Fragment `changelog.d/hy03-local-disk-cleanup.md`. **Review:** pending — implemented by Claude Opus 5.5 on release/v0.24.0 ("docs(contributing): document safe local disk cleanup (HY03)"); needs a second agent (a different model). | HY02 (done) | S |
| [x] HY08 | **Scripts.** Remove or justify the scripts the ledger marks `Review`, then those duplicating a GitHub workflow, updating `scripts/README.md`. Finish line: every remaining top-level script is CI-, hook- or code-referenced, or documented as a contributor tool. **Done (Claude Opus 5.5, 2026-12-01):** removed the seven scripts the ledger marked Delete. Both conditions held: no release step, workflow or checklist runs `test-packaged-browser-runtime.mjs`, and `native-packages.yml` publishes the App, LSP and Report CLI single-file for win-x64, linux-x64, osx-x64 and osx-arm64 and launches the CLI, covering `test-sdk-build`. Nothing else imported them; the stale `sdk_test_output/` ignore rule went too. The 22 Keep scripts are all in `scripts/README.md` now (added `finalize-release-metadata.mjs`, `collect-release-timeline.mjs`, `New-WindowsToolArtifactQualificationBundle.ps1`, `Measure-ReportingBaselines.ps1`, `update-readme-gallery.mjs`). Workflow-duplicate review: only `test-sdk-build` duplicated a workflow; `Test-SltCorpus.sh` mirrors its `.ps1` twin for local labelled runs, not CI. Ledger rows for the removed scripts deleted by hand (a regeneration would record machine-local folders). Fragment `changelog.d/hy08-scripts-review.md`. **Review:** pending — implemented by Claude Opus 5.5 on release/v0.24.0 ("chore(scripts): remove seven unused scripts; document the kept tools (HY08)"); needs a second agent (a different model). | HY02 (done) | S |
| HY11 | **Old compatibility paths.** Review `COMPAT_BREAK` markers from v0.19 and older and remove those no user needs, with their regression tests. Finish line: markers older than v0.20 removed or justified. **Progress (Claude Opus 5.5, 2026-12-01):** v0.10 to v0.17 retired. None of their eight markers guarded an old code path; each annotated today's stricter behavior (SMTP attachment MIME type, audited audit-log export, subscription visibility, share-link token hashing, JWT security stamp, optimistic concurrency, JWT issuer/audience, SFTP host-key pinning). The marker comments are removed (SFTP and Program.cs keep a one-line note), and the nine tests lose `[Trait("CompatBreak", …)]` but stay: they are the security and behavior regression tests for that code, and nothing filters on the trait. 112 tests in the affected classes pass. SFTP's `ALLOW_UNPINNED_HOST_KEY` opt-out is a user-facing option, so it stays; removing it would need its own deprecation. `BREAKING_CHANGES.md` keeps the history. **Remaining:** the ten v0.19 markers, which the ledger dates for removal after 2026-12-06. | HY01 (done) | S |
| HY06 | **Certification results.** Keep the baselines CI reads, replace raw run folders with one summary page per evidence family, and send raw output to Actions artifacts and release assets. Finish line: CI baseline comparisons and the release-evidence workflow pass with the reduced tree. | HY01 (done) | M |
| HY09 | **Code analyzers.** Report IDE0051, IDE0052 and CA1812, run InspectCode and `knip`, record baselines, and remove findings in batches. Finish line: baselines recorded and the first removal batch merged with tests green. | HY01 (done) | M |

## Tier 2 — next

### 2.1 PR regression lane

| ID | Remaining work | Depends on | Size |
| :--- | :--- | :--- | :--- |
| [x] RG02 | Retain a hosted failure receipt for a test-only PR with one failing test outside the smoke filters, then verify that the required Merge Gate blocks it. The lane routing and local contract tests already shipped. **Done (Claude Opus 5.5, 2026-12-01):** PR #147's only change was a failing test in `tests/ETL-SQL.Tests/Ci`. Engine smoke passed; regression shard 8/12 failed it twice (job 142733525053); `Merge Gate` failed with `build-and-test: expected 'success' (lane selected), got 'failure'` (job 142761136786) and blocks the PR as a required check. The receipt, with run and job links, is in the release reliability plan, since the run's artifacts expire. **Review:** pending — implemented by Claude Opus 5.5 with RG01; needs a second agent (a different model). | RG01 | S |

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
| ST61 | **Paginated print layout, both hosts (R17).** Through the page-setup controls, set the page size, orientation and margins, and add a header, a footer and a break. Assert PDF page dimensions from the MediaBox, the header and footer on every page, and one explicit row at a page boundary with no clipped or missing content. Fixture: the R16 SQLite products table extended to span pages. | R16 (done) | S (2 days) |
| ST62 | **Paginated delivery remainder (R18).** For `All` and one category, assert page numbering in the exported PDF and the group totals inside the PDF itself. Today MATRIX renders as an image in static PDF export, and its totals are checked only in the preview manifest. If that needs a text rendering of MATRIX, split the product change into its own task first. | R16 (done) | S (1–2 days) |
| ST63 | **Start every kind from Home as an ordinary author (R01 remainder).** As a Publisher, create a paginated report from Home in Portal and desktop, and a pipeline from Home in desktop. Save, reopen, and assert the workflow Studio infers for each. Open one mixed-mode report, choose a workflow, and assert the script is not dirtied. The dashboard from Home and the Portal pipeline from Home already pass. | — | S (1–2 days) |
| ST64 | **Pipeline task lifecycle round trip, both hosts (E14).** Edit task fields, rename a connected task, reorder one task and remove another. Then hand-edit the script and reopen the task helper. Compare the untouched ranges, the references, the task order and the saved text exactly. | — | S (2 days) |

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

### 2.8 SaaS metering and tenant import

Selected from [SaaS Operations](ROADMAP.md#saas-operations--shared-lifecycle-metering-and-hosted-launch-evidence).
Metering follows [SA30](docs/architecture/decisions/sa30-metering-delivery-failure-and-retry-policy.md).
Do SA33 before SA34.

| ID | Chunk and finish line | Depends on | Size |
| :--- | :--- | :--- | :--- |
| [x] SA36 | **Per-tenant metering outbox eviction.** When the node-local metering outbox reaches `Orchestrator:MeteringOutbox:MaxPendingEvents`, it now deletes the oldest events regardless of tenant, so one busy tenant during a ledger outage can push out other tenants' pending evidence, and `outbox_dropped{reason=capacity}` does not say whose. Evict from the tenant holding the most pending events instead, so a quiet tenant keeps its evidence, and tag capacity drops with the tenant. Update the SA30 decision doc, which currently specifies global oldest-first eviction. Fixture: `TenantMeteringDeliveryTests` with two tenants filling the outbox unevenly; the quiet tenant's events must all replay. Found by the security review of SA04. **Done (Claude Opus 5.5, 2026-12-01):** `SqliteMeteringOutbox.EnqueueAsync` evicts the oldest rows of the tenant with the most pending, after the insert and only if it added a row, never evicting the new row (ties go to the tenant that enqueued most recently; tightened after the automated security review); when a lowered cap must remove many, it takes from the largest down to the runner-up's size per statement. It returns `MeteringOutboxEviction(TenantId, Count)`; `TenantMeteringDelivery` logs each and tags `outbox_dropped{reason=capacity}` with `tenant`. New tests: a quiet tenant's two oldest events survive a busy tenant's flood of ten into a cap of six, and all six replay (the busy tenant keeps its newest four); eviction reports whose events went, a lowered cap evicts across tenants and keeps the new event, a duplicate at capacity evicts nothing, and a tie takes from the most recent enqueuer. All 27 `TenantMeteringDeliveryTests` pass; slopwatch clean. SA30 decision and the Orchestrator configuration reference updated. Fragment `changelog.d/sa36-per-tenant-outbox-eviction.md`. **Review:** pending — implemented by Claude Opus 5.5 on release/v0.24.0 ("feat(metering): evict from the busiest tenant when the outbox is full (SA36)"); needs a second agent (a different model). | SA04 (done) | S (1–2 days) |
| [x] SA37 | **Meter storage and Gateway usage through the delivery outbox.** `TenantScopedArtifactStorage` can append a storage metering event per read and write, and `GatewayBroker` one per Gateway operation, but no production host passes a metering ledger to `TenantArtifactStorageFactory` or registers `ITenantMeteringLedger` for the Portal's `GatewayBroker`, so neither is metered today. When it is wired, an append that fails is dropped by an empty catch in both, so that usage would never be billed. Wire Portal storage and the Gateway broker to the tenant ledger through the SA04 `TenantMeteringDelivery` path (inline append, node-local outbox on failure, outage telemetry) instead of calling the ledger directly, and decide whether per-operation events or a periodic storage total is the billing unit. Fixture: an injected ledger outage during artifact writes; every event must replay. Found by the SB01 Slopwatch review. **Done (Claude Opus 5.5, 2026-12-01):** owner decision: Gateway is billed per operation, storage as one daily per-tenant total of bytes stored. New `ITenantMeteringSink` (Core), implemented by `TenantMeteringDelivery`. `GatewayBroker` records each operation through it (tenant context built when the session opens, so nothing can throw from the operation's `finally`); its empty catch is gone. `TenantScopedArtifactStorage` loses its per-operation metering and empty catch; `TenantStorageUsageMeter` sums Scripts, Snapshots, Datasets and Maps (not platform Keys) under event id `storage-total-yyyyMMdd`. Portal registers the delivery with the located Orchestrator ledger, a Portal-local outbox and its Dedicated tenant, and `PortalTenantMeteringService` drains the outbox and takes the daily totals (a failed tenant retries next pass). Tests: a ledger outage during a storage total and a Gateway operation, both replayed; one total per tenant per day with no per-read events; the existing Gateway end-to-end test through the sink; Portal service once-per-day and unconfigured-install cases. 59 engine-side and 46 Portal tests pass; slopwatch baseline drops both catches. Docs: SA30 decision, Orchestrator configuration reference, kept-findings ledger. Fragment `changelog.d/sa37-storage-gateway-metering.md`. **Review:** pending — implemented by Claude Opus 5.5 on release/v0.24.0 ("feat(metering): meter Gateway operations and daily storage totals (SA37)"); needs a second agent (a different model). | SA04 (done) | S–M (2–3 days) |
| [x] SA33 | **Durable applied-delta record for tenant import.** The target records, per tenant, each applied bundle's consistency point and whether it was the final cutover delta. `admin tenant import` checks a delta against that record instead of an operator-supplied `--base-consistency-point`, and refuses replayed, out-of-order and post-final deltas before mutation. Needs an Orchestrator schema migration. Found by SA09. **Done (Claude Opus 5.5, 2026-12-01):** new Orchestrator table `tenant_portability_applied_points` (tenant, sequence, bundle, source tenant, mode, base and resulting digest, final flag, Applying/Applied state; PK (tenant, sequence), UNIQUE (tenant, digest)) behind `ITenantImportLineageStore` on `RelationalJobHistoryStore`. Pure rules in `TenantImportLineageRules` refuse replayed, out-of-order, mixed-source, base-less and post-final bundles; `TenantBundleImporter` checks them before planning, claims the next slot before mutation (a concurrent import loses there) and marks it applied after. A failed or crashed import keeps its claim, so only a re-run of that same bundle (same id, point, mode, base and source) can continue. Security review follow-up (same day): every bundle's own point and tenant are verified before the resume branch, and the claim is no longer released on failure. `--base-consistency-point` became an optional assertion over the record (CLI reference regenerated). Bundles without a declared consistency point import as before, unrecorded. The table is in the backup-surface inventory (excluded) and deleted on Shared tenant purge. Tests: 9 new in `TenantImportLineageTests` on real SQLite; 34 portability and 12 Portal inventory/import tests pass. Docs: tenant-portability.md §20. Fragment `changelog.d/sa33-applied-delta-record.md`. **Review:** pending — implemented by Claude Opus 5.5 on release/v0.24.0 ("feat(portability): durable applied-delta record for tenant import (SA33)"); needs a second agent (a different model). | SA09 (done) | M (3 days) |
| [x] SA34 | **Chunked content in tenant import.** Import a bundle's `ChunkedContent` through `TenantChunkTransfer.ImportAsync` into the target's artifact storage, verifying every stored and plaintext chunk hash before the Portal half is applied. A tampered, missing or reordered chunk refuses with nothing written. Found by SA09. **Done (Claude Opus 5.5, 2026-12-01):** `TenantBundleImporter` takes a `TenantChunkedContentImport` (companion `ObjectNativeArtifactStorage`, an `IChunkedContentTarget`, optional protector). Every content item is reassembled through `TenantChunkTransfer.ImportAsync` into local staging before anything is written; a dry run verifies too. `ImportAsync` now also requires indexes 0..n-1 and each chunk's path to equal the new `TenantChunkTransfer.ChunkPath` for its tenant, operation, stable id and plaintext hash, so an edited index cannot read another tenant's object. Content is written before the Portal half; `ArtifactStorageChunkedContentTarget` writes to Datasets `portability/imported/<sha256(stable id)>.content`. A bundle with chunks and no companion store is refused. Security review follow-ups (same day): staging is owner-only on Unix; every chunk index must be an included inventory row with the same length, hash and tenant (checked in import staging and, as `bundle.inventory.chunk-undeclared`, in the bundle validator); the storage target is built with `ForTenant(factory, tenant)` or `ForUnboundTarget(storage)` so its tenant scope is explicit. Tests: 8 in `TenantChunkedContentImportTests` (tampered, missing, reordered, foreign-path, no store, dry run, order, real storage target); 44 portability tests pass. Not done: `admin tenant import` takes no companion-store option, so the CLI refuses chunked bundles; no exporter writes chunked content yet. Docs: tenant-portability.md §20. Fragment `changelog.d/sa34-chunked-content-import.md`. **Review:** pending — implemented by Claude Opus 5.5 on release/v0.24.0 ("feat(portability): verify and import chunked content (SA34)"); needs a second agent (a different model). | SA09 (done) | M (3–4 days) |
