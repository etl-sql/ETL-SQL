# ETL-SQL Utility Scripts

Build, test, utility, and release packaging scripts for ETL-SQL. Windows workflows use PowerShell;
Linux and macOS workflows also have Bash entry points.

For workstation or service setup, use the packaged installation paths in the
[Installation guide](../docs/administration/platform/installation.md). The simulated workstation
bootstrap scripts and obsolete standalone service helpers were retired in v0.22.0.

## Release evidence

`collect-release-evidence.mjs` requires a green Release Evidence dispatch on the exact candidate
(every job in `release-evidence-policy.json`, artifacts still retained with digests), no open CodeQL
alerts on its release branch and, for a real release, an approved `release-approval` deployment in
Tag Release. Tag Release, both release drivers and Release run it; Release rechecks the same selection
before publication. `Test-ReleaseEvidenceReports.ps1` merges the deployment Profile and Transition
claim indexes and checks them and the canary report against their contracts in Release Evidence. See
[Release Evidence and approval](../docs/releases/release-checklist.md#release-evidence-and-approval).

MSI Portal diagnostics submit phase markers and memory counts to their own check-run annotations
before/after resource probes. This is opt-in CI transport with current-job identity checks, a
three-second request deadline and bounded responses. Its payload changes output only; it cannot
change the certification result. Local runs and unavailable transport continue using local logs.
GitHub documents annotation appends in the
[check-run API](https://docs.github.com/en/rest/checks/runs#update-a-check-run).

## CI impact selection

`ci-impact.json` owns the initial change-to-lane mapping. `select-ci-lanes.mjs` reports affected
lanes and the reason for each path. Regular CI uses the report to select jobs. Local pre-push stops
after source checks for explicitly classified documentation-only changes. Extension-only edits
run the engine integration build and both extension/UI package checks. Browser-test-only edits
build and format the browser test project, then run its complete browser inventory in one shard.
That run also captures the Studio performance result for the local platform under a unique
`release-validation/pre-push-browser/` directory. Combined extension/browser-test changes run both
targeted paths, including the engine prerequisite and both extension/UI packages, then the complete
browser inventory and Studio performance receipt. They avoid unrelated broad checks. Shared,
unknown and incomplete selections retain broader checks.
A selection report is never release certification.

`check-workflow-timeouts.mjs` requires an explicit job deadline for every runner job, capped at
180 minutes, and explicit shell-command and checkout deadlines within that job's limit.
Reusable calls inherit their constituent jobs' limits. The scanner fails closed on
unsupported job layouts; actionlint remains the workflow syntax/schema checker. Deadlines bound
failures and do not establish the release-time target.

VS Code UI files under `src/etl-sql-vscode/ui/src/` select extension checks, browser/consumer
contracts, browser journeys and Studio performance in regular CI, plus native packaging. The
`browser-consumer-contracts` lane can also be requested directly for diagnostic CI. UI dependency
manifests, lockfiles, Vite/TypeScript configuration, public assets and unknown paths keep full
selection. Local UI selection adds both package checks and complete browser/Studio validation to
the existing broad formatting, consumer and smoke checks.

The extension CI job has a 75-minute ceiling and explicit command-step deadlines. Its engine build
runs through the shared supervisor; npm commands stream stdout/stderr to individual logs under
`release-validation/vscode/`. The workflow retains that directory as
`vscode-checks-<run-id>-<attempt>` even after a failed step. Inspect those logs and the failed Actions
step before retrying unchanged inputs. Hosted timeout and diagnostic-upload acceptance remain open.

Every CI artifact upload uses an attempt-specific name, including browser ownership, Studio
performance and enterprise certification results. Rerunning failed jobs preserves earlier evidence
and creates new artifacts. Select the intended attempt when inspecting results; an older artifact
does not describe a later test execution. See the upload action's
[artifact naming rules](https://github.com/actions/upload-artifact#not-uploading-to-the-same-artifact).

The report's `nativePackages` field also controls native package PR builds. Every manifest rule
declares package impact explicitly. Classified planning/release documentation and browser-test-only
changes do not require native builds; extension, shipped/runtime and unknown inputs do. Full/manual
selection and missing comparison history always require packaging. Native checks collect source
preflight before builds, retain their selection report, and reject missing or invalid gate outcomes.
Superseded native-package PR runs are cancelled within the same PR ref. Manual candidate runs use
separate SHA identities and are preserved. A no-impact PR skip does not certify release packages.
Every VSIX these builds make uses the shared-runtime layout (#298): the four extension tools share one
bundled .NET runtime, are built from source rather than taken from the ZIP, and must stay under 256 MB.

Release promotes the Windows ZIP/VSIX from a successful manual native-package run on the frozen
release branch. `collect-certified-windows.mjs` verifies the original job/artifact, acceptance details,
toolchain and package hashes. It pins the selection before promotion and rechecks it alongside the
actual draft files before publication. Missing certification blocks Release without a Windows rebuild.
See the [release checklist](../docs/releases/release-checklist.md) for dispatch and recovery.

`Invoke-Release.ps1` / `invoke-release.sh` do not require a local pre-release run (since v0.22.0);
the Release workflow requires hosted evidence instead. Both drivers resolve authored release notes
from `docs/releases/` when `-NotesFile` / `--notes-file` is omitted.

macOS promotion uses the same native acceptance verifier through `collect-certified-macos.mjs`.
Both architecture artifacts must come from a successful exact-candidate manual native-package run
on a release branch. Intel additionally requires the mounted DMG acceptance and hash. Release pins
each selection, uploads the retained ZIP/VSIX/DMG bytes, and verifies origins and actual draft bytes
again before publication. No macOS build runs in Release. Failed upload recovery reuses the original
artifact IDs; missing or changed evidence blocks promotion. Hosted acceptance remains required.

`MsiImpact.Helpers.ps1` reads the same manifest rules for regular MSI selection. The same classified
documentation and browser-test-only paths can skip installer certification; shipped/shared and
unknown inputs require it. Missing comparison history requires certification. Ordinary manual dispatch and
release workflow calls always run full MSI certification. Invalid or missing impact policy fails
detection and cannot satisfy the MSI gate.

The explicitly listed MSI certification scripts and fixtures select only source preflight and
`msi-upgrade` in regular CI. The MSI classifier requires certification for either native-package
impact or an explicit MSI lane, so these fixes still build and install-test the MSI while skipping
unrelated ZIP/VSIX builds. Shared helpers, build scripts and unknown files retain broad selection.
Local pre-push keeps its existing full validation path for MSI-only edits.

```powershell
# Changes since the tracked upstream, including staged, unstaged and untracked local files.
node scripts\select-ci-lanes.mjs --base '@{upstream}' --working-tree

# The same as a push to a release branch.
node scripts\select-ci-lanes.mjs --base '@{upstream}' --push

# Review a branch against its merge base with main.
node scripts\select-ci-lanes.mjs --base origin/main --head HEAD --comparison merge-base

# Explicit full selection, including documentation-only changes.
node scripts\select-ci-lanes.mjs --base HEAD --full

# Explicit diagnostic selection (never release evidence).
node scripts\select-ci-lanes.mjs --base HEAD --lanes build-vscode
```

Push comparisons use the before/after commits directly; PR comparisons use their merge base.
Renames include both old and new paths. Missing history selects all lanes. Unknown paths and
shared runtime, UI, build, dependency or workflow changes select all lanes. Only explicitly
classified surfaces narrow the selection; runtime help under `docs/reference` is not exempt.

A push to a release branch adds `--push` (#646). The `push` section of `ci-impact.json` then names
the areas of each slow lane, and the lane runs only if a changed file is in one of them. Security,
code that could lose data and the build are areas too. The report and the job summary list the
others as left to the nightly run, which always runs every lane. Pull requests, `main`, missing
history and full certification are not reduced, and neither are the rules that decide which earlier
results a release may reuse. To add a slow lane or an area, change that section and the table of
examples in `scripts/checks/test-ci-impact.mjs`.

Local reports include working-tree changes only when `--working-tree` is specified.
Use `--output <path>` to save JSON. Run `node scripts\checks\test-ci-impact.mjs` to exercise the
mapping and Git comparisons without a build or network access.

`release-certification.yml` calls the same CI implementation with full selection and verifies that
the requested SHA matches the dispatched branch. Certification runs are not cancelled by newer
regular CI pushes. The release drivers first wait for regular CI, then reuse it if every required
job passed. A green targeted push can instead reuse complete nightly CI for the same candidate
on a release branch within seven days. Existing explicit certification takes precedence; failed
explicit or regular runs cannot fall back to nightly success. The entire selected nightly run
must have succeeded, and every required CI job must have run successfully. Otherwise the drivers
start or resume explicit certification when evidence is absent; failed or invalid evidence stops
the driver. The publication gate checks
the complete job inventory, not merely a green workflow badge. Diagnostic manual runs of `ci.yml`
cannot qualify.

The `build-and-test` impact lane runs solution verification and Portal smoke/security on separate
workers. Push/full-certification CI also divides 24 engine coverage shards into six
groups of four, and the Portal tests into six groups. Each worker builds its focused test project from the same checkout; solution-wide
build, formatting and dependency audit remain in `Build Verification`. PRs retain engine smoke,
Portal smoke/security, generated contracts and the complete language-server suite.

`Build & Test` remains the aggregate required check. Full certification additionally requires
`Build Verification`, `Portal Smoke & Security` and all six `Engine Coverage (n/6)` jobs.
The aggregate selects the latest retained artifact for each group, including successful groups
from earlier attempts, verifies the candidate/run/configuration, identical full discovery plans,
complete theory results, nonoverlapping methods and TRX-linked coverage hashes, then invokes
`Test-CoverageGate.ps1` with the unchanged 70% threshold. A broken latest artifact fails the gate.
Existing engine skips remain visible in the merged inventory. Local `test-lane.ps1 -Lane engine`
still runs every shard; `-EngineShardGroup 1 -EngineShardGroupCount 6` runs only the first group.
Run `node scripts\checks\test-engine-coverage.mjs` for source-only recovery regressions.
Additional focused builds consume runner time to remove serial test work; hosted elapsed-time
acceptance remains in issue #646 until measured.

For manual use:

```powershell
$candidateSha = git rev-parse HEAD
node scripts\ensure-release-certification.mjs $candidateSha release/v0.22.0
gh workflow run ci.yml --ref release/v0.22.0 -f lanes=build-vscode

# Diagnose one browser shard without starting the other two.
gh workflow run ci.yml --ref release/v0.22.0 -f lanes=portal-browser-journey -f browser_shard=2
```

`browser_shard` accepts `all` (the default), `1`, `2` or `3`. A single shard requires explicit
`portal-browser-journey` diagnostic lane selection. It keeps the normal three-way test partition
and retains that shard's logs and results. Partial runs skip the full browser coverage gate;
manual CI diagnostics cannot satisfy release certification. Regular CI and full certification
always use all three shards.

The first command may dispatch certification and prints the workflow to watch. It preserves a
request journal under `release-validation/certification-requests/` before sending the dispatch.
After an uncertain network response, resume waiting rather than dispatching twice. If no run ever
registers, inspect GitHub and the request failure before deliberately removing that candidate's
request record and trying again. A failed existing run requires diagnosis and an explicit failed-job
retry, not a new dispatch. The new dispatch workflow must be available on the repository's default
branch before hosted rollout; see [GitHub's dispatch requirements](https://docs.github.com/en/actions/reference/workflows-and-actions/events-that-trigger-workflows#workflow_dispatch).
MSI diagnostics use `msi-upgrade.yml` directly, not the regular CI lane selector.
For an installation investigation on a development branch, reuse a retained `msi-inputs-*` artifact:

```powershell
gh workflow run msi-upgrade.yml --ref fix/my-investigation -f diagnostic_artifact_id=ARTIFACT_ID
```

Use the numeric artifact ID from the failed run's successful build. This separate diagnostic job
checks the original repository/run/build and artifact hashes, records both script and installer
source identities, then runs only the Portal profile. It never rebuilds an installer, emits a
certification receipt or satisfies the release gate. `main`, `dev`, release branches and tags reject
diagnostic mode. Omitting the input runs normal certification. Diagnostic and certification runs
must not be combined into passing release evidence.

Each profile uploads candidate identity, the Portal summary and supervisor result/heartbeat/stderr
before its full evidence bundle. The focused upload has a five-minute deadline, the full upload
20 minutes, and the profile job 65 minutes. Both artifacts retain their original run attempt.
Release Evidence and package certification requirements remain.

Since v0.22.0 no workstation run is part of the release. The checks that used to run only there
(EBNF, SLT, 10M-row spill, Smoke and Standard scale) run in the hosted Engine Certification CI job.
Scale timings are reported, not gated, because hosted runner hardware varies; row counts, checksums
and scenario failures still fail the job. The third-party inventory drift check runs in Build
Verification and the local/container smoke parity check in Docker Integration Tests.
`lib/submitted-evidence.mjs` holds the safe ZIP extraction the Windows payload collector uses.

## Portal test processes

The PowerShell `portal` lane uses 12 sequential testhosts by default. Whole classes stay together;
exact method filters, per-method discovered case counts and retained TRX results verify that every
test ran without overlapping shards. Hosted-service tests keep their separate process. The 8 GB
managed heap limit still applies to each host. `-PortalShardCount 1` reproduces the previous single
host for diagnosis. Each host releases its retained factory and EF state when its class group finishes.

## Browser CI shards

CI discovers the `Category=Browser` inventory and assigns whole classes to three runners by
discovered case count. Exact method filters prevent overlapping class-name matches. Each runner
retains discovery, its complete partition manifest, TRX, supervisor logs and a successful coverage
receipt. The `Portal Browser Journey` aggregate check requires all three jobs and matching,
complete, nonoverlapping evidence. It retains the original required-check name.

To reproduce one shard after preparing assets and building the browser project:

```powershell
.\scripts\Test-BrowserShard.ps1 -Shard 2 -ShardCount 3 -Configuration Release -NoBuild -EvidenceDirectory artifacts/browser-shard-local
```

Navigation failures retain sanitized transport history and process resource snapshots in
`<EvidenceDirectory>/navigation-diagnostics/`, within the uploaded shard artifact. Windows captures
per-process handles and IPv4/IPv6 TCP/UDP endpoint counts; unavailable counters are explicit.
For direct `dotnet test` runs, set `ETLSQL_BROWSER_DIAGNOSTICS_DIR` to retain the same evidence at a
chosen path. The shard driver sets it automatically and restores the caller's environment afterward.

Browser shard, test-lane and smoke `-NoBuild` / `--no-build` entry points check every asset consumer
in each selected project's evaluated MSBuild graph before tests or shard discovery.
Unrelated host outputs do not require rebuilding. Missing or stale consumed stamps, graph-evaluation
errors and unsupported configuration/framework overrides reject reuse. The standalone checker also
supports an explicit project check:

```powershell
node scripts/check-built-browser-assets.mjs --configuration Release --project tests/ETL-SQL.Portal.BrowserTests/ETL-SQL.Portal.BrowserTests.csproj
```

Omit `-NoBuild` to prepare and build first. CI runs the script through
`Invoke-CertificationProcess.ps1` with a 30-minute timeout inside a 35-minute step limit. A timeout
or failed test never produces a passing receipt. A failed-job rerun retains previous shard
artifacts; the aggregate gate chooses the newest attempt for each shard and rejects incomplete
latest evidence. Do not rerun successful shards just to retry a failed shard on unchanged code.
Failed shards print candidate/run/shard identity and `gh run view --log-failed` plus
`gh run rerun --failed` commands. The same report is appended to the job summary and retained as
`recovery.md` in the shard artifact, including preparation and build failures. These commands are
instructions for inspection and recovery; the workflow does not retry tests automatically.
Hosted timing and retry behavior still need a rehearsal; case-count balancing is not a duration
measurement.

## VS Code extension acceptance

For real VS Code acceptance, install the candidate VSIX into a dedicated `--extensions-dir` and
`--user-data-dir`. Launch VS Code with `--extensionDevelopmentPath` pointing at that installed
extension and `--extensionTestsPath` pointing at `scripts/fixtures/vsix-webview-acceptance.cjs`.
The extension test driver uses the actual bundled LSP, report CLI, and production webviews. Set:

- `ETLSQL_ACCEPTANCE_REPORT`: absolute JSON output path.
- `ETLSQL_ACCEPTANCE_INVENTORY`: the package source's `artifacts/browser-assets.json`.
- `ETLSQL_ACCEPTANCE_FIXTURE`: absolute `asset-proof.rptsql` path created by the runtime check above.

Use a Node-free `PATH` for the installed-package run. The watcher variant needs Node 26 and a
disposable prepared checkout: run the extension's `npm run compile` first, select its source folder
as `--extensionDevelopmentPath`, and configure `etlsql.server.path` and
`etlsql.report.executable.path` in the isolated profile to the built LSP and report executables.
Also set `ETLSQL_ACCEPTANCE_WATCH_SOURCE` to that checkout, `ETLSQL_ACCEPTANCE_NODE` to Node 26,
and `ETLSQL_ACCEPTANCE_NPM` to its `node_modules/npm/bin/npm-cli.js`. The driver starts both npm
watchers, edits and restores the disposable browser source, verifies rendered markers, and stops
its watchers. Do not run watch acceptance against a checkout with unsaved work.


---

## 1. Quick Reference Table

Administrator-facing HA soak workflows are native `etl-sql admin ha-soak ...` commands. Keep these
scripts as developer contract tests and release-gate helpers; use the CLI commands for routine
operator runs so admins do not need PowerShell or this directory.
The native HA CLI includes `large-job-run` and `fault-run`, which emit evidence reports and
per-scenario/per-fault logs from generated plans; the scripts below remain contract helpers rather
than the operator front door.

| Script Name | Language | Platform | Description |
| :--- | :--- | :---: | :--- |
| **[`build-debug.ps1`](./build-debug.ps1)** / **[`build-debug.sh`](./build-debug.sh)** | PowerShell / Bash | Cross-platform | Builds the .NET solution, VS Code UI (Vite), extension TypeScript compiler, and runs extension unit tests. |
| **[`test-smoke.ps1`](./test-smoke.ps1)** / **[`test-smoke.sh`](./test-smoke.sh)** | PowerShell / Bash | Cross-platform | Executes targeted minimal smoke tests divided into specific categories (Core, Security, Reporting, Portal). |
| **[`test-lane.ps1`](./test-lane.ps1)** / **[`test-lane.sh`](./test-lane.sh)** | PowerShell / Bash | Cross-platform | The category-routed test suite gateway for smoke, fast, engine, portal, hosted-service, browser, integration, performance, fuzz, SLT, release, full, and benchmark lanes. Expensive certification categories are excluded from ordinary engine/coverage runs and remain owned by focused scripts. |
| **[`Get-TestLaneInventory.ps1`](./Get-TestLaneInventory.ps1)** | PowerShell | Cross-platform | Generates a static Markdown or JSON inventory by lane, category, and project. `-FailOnIssues` enforces targeted ownership for engine exclusions and rejects milestone-era or misplaced root test files. |
| **[`Test-CoverageGate.ps1`](./Test-CoverageGate.ps1)** | PowerShell | Cross-platform | Single fail-closed coverage policy used by CI and pre-release validation. Optionally runs the engine lane, generates canonical reports, and requires at least 70% line coverage. |
| **[`Test-SltCorpus.ps1`](./Test-SltCorpus.ps1)** / **[`Test-SltCorpus.sh`](./Test-SltCorpus.sh)** | PowerShell / Bash | Cross-platform | Runs the SqlLogicTests corpus suite and pipes console logs + TRX file output to a timestamped folder in `slt_results/`. |
| **[`Parse-SltResults.ps1`](./Parse-SltResults.ps1)** | PowerShell | Windows / macOS / Linux | Parses TRX files from an SLT run to output a clean color-coded summary of passes, skips, and failed stack traces. |
| **[`Test-AllSamples.ps1`](./Test-AllSamples.ps1)** / **[`test-all-samples.sh`](./test-all-samples.sh)** | PowerShell / Bash | Cross-platform | Discovers and executes all samples (`*.etlsql` and `*.rptsql`) in the `samples/` folder to validate engine runtime backward compatibility. |
| **[`start-sample-services.sh`](./start-sample-services.sh)** | Bash | Cross-platform | Builds and starts the Portal (5000) and Orchestrator (5001) from source with throwaway state, for the samples tagged `@requires: portal` or `orchestrator`. The CI Linux sample job runs it; PIDs and logs go to the directory you pass. |
| **[`Test-ScaleCertification.ps1`](./Test-ScaleCertification.ps1)** / **[`test-scale-certification.sh`](./test-scale-certification.sh)** | PowerShell / Bash | Cross-platform | Runs the dedicated scale fixture with repeated samples and a fixture-definition hash. Smoke and Standard isolate each scenario in its own test host; other complete tiers retain their entry points. Bash delegates to the canonical PowerShell runner. Huge (~50M+, 1000x) is opt-in and needs a capable host. |
| **[`Test-DeploymentProfileCertification.ps1`](./Test-DeploymentProfileCertification.ps1)** | PowerShell | Cross-platform | Composes Solo, Team, Enterprise, SaaS, transition, and upgrade proof from focused suites; fails closed and writes commit-bound JSON/Markdown evidence with phase logs. |
| **[`Test-ProviderNeutralFaultCertification.ps1`](./Test-ProviderNeutralFaultCertification.ps1)** | PowerShell | Cross-platform | Repeats the provider-neutral failure matrix through local, Docker, and cloud adapters and writes invariant/checkpoint evidence for each supported profile. |
| **[`Test-ProductionCanaryCertification.ps1`](./Test-ProductionCanaryCertification.ps1)** | PowerShell | Cross-platform | Certifies deterministic canary journey/fault contracts, exact region/domain coverage, isolation, alert attribution and credential lifecycle. Rejects source drift during the run. Live hosted behavior needs separate operator evidence. |
| **[`Measure-LeanWorkerProfile.ps1`](./Measure-LeanWorkerProfile.ps1)** | PowerShell | Cross-platform; Docker optional | Compares the unified CLI with the non-shipping engine-worker fixture across published size, dependency closure, startup latency/working set, loaded assemblies, sandbox lifetime, and startup cost sensitivity. `-TrimExperiment` records a rejected trim contract as evidence; it never authorizes publication. |
| **[`Measure-StudioPerformance.ps1`](./Measure-StudioPerformance.ps1)** | PowerShell | Cross-platform | Measures the canonical Studio browser fixture against OS-specific startup, JavaScript heap, keystroke, 250-row aggregation, and canvas-redraw budgets and writes JSON evidence. |
| **[`typecheck-browser.mjs`](./typecheck-browser.mjs)** | Node.js | Cross-platform | The browser type gate. Runs `tsc --checkJs` over the canonical browser sources and fails on any finding not in `browser-typecheck-baseline.txt`, and on any baseline entry that no longer reproduces. `--summary` prints what is left by file and code; `--update` rewrites the baseline. Needs `npm ci --prefix scripts/typecheck` once. |
| **[`lint-browser.mjs`](./lint-browser.mjs)** | Node.js | Cross-platform | The browser lint gate. Runs ESLint (`eslint:recommended`) over the canonical browser sources and fails on any finding not in `browser-lint-baseline.txt`, and on any baseline entry that no longer reproduces. A parse error is never baselined. `--summary` prints what is left by file and rule; `--update` rewrites the baseline. Needs `npm ci --prefix scripts/lint` once. |
| **[`lib/portal-page.mjs`](./lib/portal-page.mjs)** | Node.js | Cross-platform | Helper, not a check: reads a Portal page as its markup plus the page module it loads, so a check that asserts over a page's behaviour keeps working now that the behaviour lives in `wwwroot/js/pages/`. |
| **[`generate-browser-contracts.mjs`](./generate-browser-contracts.mjs)** | Node.js + .NET | Cross-platform | Stages DTO declarations, registered-host Studio routes, and API validators; promotes the complete validated set. `--recover` restores interrupted promotion without overwriting concurrent edits. |
| **[`generate-portal-browser-contract.mjs`](./generate-portal-browser-contract.mjs)** | Node.js | Cross-platform | Read-only `--check` for critical Portal response validators; generation delegates to the complete contract coordinator. |
| **[`test-portal-api-contracts.mjs`](./checks/test-portal-api-contracts.mjs)** | Node.js | Cross-platform | Proves the generated validators reject casing/shape drift and pins the Admin Users browser to the canonical `username` field. |
| **[`test-portal-session-identity.mjs`](./checks/test-portal-session-identity.mjs)** | Node.js | Cross-platform | Pins one JWT session identity model across Reports, Admin, Docs, and Orchestrator and verifies recognizable navigation/audit names win over internal subject IDs. |
| **[`test-governance-production-boundary.mjs`](./checks/test-governance-production-boundary.mjs)** | Node.js | Cross-platform | Prevents the prototype Governance dashboard or its browser-memory demo routes from being linked in production; only durable Quarantine and Lineage routes remain exposed. |
| **[`test-portal-report-run-flow.mjs`](./checks/test-portal-report-run-flow.mjs)** | Node.js | Cross-platform | Pins first-run report identity, parameter preflight, one Run action, terminal job polling, and disabled export/subscription prerequisites. |
| **[`test-portal-responsive-shell.mjs`](./checks/test-portal-responsive-shell.mjs)** | Node.js | Cross-platform | Pins the 390px global navigation drawer, modal semantics, overlay, background inerting, focus loop/restoration, and Escape behavior across Reports, Admin, Docs, and Orchestrator. |
| **[`test-portal-consumer-home.mjs`](./checks/test-portal-consumer-home.mjs)** | Node.js | Cross-platform | Pins the favorites/recent/featured/popular home, fuzzy global catalog search, intentional report icons, and one concise activity line per report card. |
| **[`test-portal-studio.mjs`](./checks/test-portal-studio.mjs)** | Node.js | Cross-platform | Pins the capability-aware catalog Studio home, catalog-native report creation, equal Code/Design modes, hidden navigation, and disabled-authoring route fences. |
| **[`Test-ScaleBaseline.ps1`](./Test-ScaleBaseline.ps1)** | PowerShell | Windows / macOS / Linux | Captures resumable 10M or 50M core baselines with one Release/server-GC test host per scenario, avoiding cross-scenario memory contamination. |
| **[`Test-ScaleCommitComparison.ps1`](./Test-ScaleCommitComparison.ps1)** | PowerShell | Windows / macOS / Linux | Compares two commits in one clean worktree with interleaved A/B arms, prepared/verified assets, a rebuild and discarded warm-up per sample, within-arm spread, and commit-bound JSON/Markdown evidence. Asset failures stop measurement and restore the original branch. |
| **[`Test-ScalePairedTiming.ps1`](./Test-ScalePairedTiming.ps1)** | PowerShell | Windows / macOS / Linux | W6 paired timing gate: builds a baseline and a candidate checkout once each against the same scale fixture, runs each scenario in A,B,B,A blocks, and fails when the median block ratio is above 1.10 with at least 4 of 5 blocks slower. `-AnalyzeRuns` recomputes the verdict from a `runs.json`. Run by `.github/workflows/perf-ab.yml`. |
| **[`Test-BillionRowCertification.ps1`](./Test-BillionRowCertification.ps1)** | PowerShell | Windows | Runs the resumable 1B operator certification matrix with disk preflight, isolated child logs, heartbeat/status JSON, and per-scenario restart. |
| **[`Test-BillionRowEvidence.ps1`](./Test-BillionRowEvidence.ps1)** | PowerShell | Windows / macOS / Linux | Validates that an operator-run billion-row certification report passed, contains required scenario evidence, and belongs to the current commit before citing performance claims. |
| **[`Test-GateF.ps1`](./Test-GateF.ps1)** / **[`Test-GateFEvidence.ps1`](./Test-GateFEvidence.ps1)** | PowerShell | Compatibility | Historical aliases retained for existing automation; prefer the `Test-BillionRow*` script names in new docs and workflows. |
| **[`Summarize-PlanFallbacks.ps1`](./Summarize-PlanFallbacks.ps1)** | PowerShell | Cross-platform | Ranks Phase 5 plan fallback summaries and structured fallback entries by candidate path, reason, frequency, and coarse cost context. |
| **[`Test-PlanFallbackRanking.ps1`](./Test-PlanFallbackRanking.ps1)** | PowerShell | Cross-platform | Self-test for the plan fallback ranking script, covering structured per-operator entries and legacy summary strings. |
| **[`New-PostgresHaSoakTopology.ps1`](./New-PostgresHaSoakTopology.ps1)** | PowerShell | Cross-platform | Generates an isolated PostgreSQL HA soak topology env/data root and non-secret metadata, with Docker startup opt-in via `-Start`. |
| **[`Test-PostgresHaSoakTopology.ps1`](./Test-PostgresHaSoakTopology.ps1)** | PowerShell | Cross-platform | Self-test for the PostgreSQL HA soak topology harness and metadata contract. |
| **[`New-PostgresHaCapacityWorkload.ps1`](./New-PostgresHaCapacityWorkload.ps1)** | PowerShell | Cross-platform | Materializes a local PostgreSQL HA sustained-load workload config from a generated topology run. |
| **[`Test-PostgresHaCapacityWorkload.ps1`](./Test-PostgresHaCapacityWorkload.ps1)** | PowerShell | Cross-platform | Self-test for PostgreSQL HA workload materialization and capacity-harness schema validation. |
| **[`Export-PostgresHaMetricsSnapshot.ps1`](./Export-PostgresHaMetricsSnapshot.ps1)** | PowerShell | Cross-platform | Captures non-secret PostgreSQL database size, connection, activity, and I/O metrics for an HA soak topology run. |
| **[`Test-PostgresHaMetricsSnapshot.ps1`](./Test-PostgresHaMetricsSnapshot.ps1)** | PowerShell | Cross-platform | Self-test for PostgreSQL HA metrics snapshot validation and redaction behavior. |
| **[`Export-HaSoakDiagnostics.ps1`](./Export-HaSoakDiagnostics.ps1)** | PowerShell | Cross-platform | Exports a non-secret diagnostics bundle with redacted env, topology metadata, run-root inventory, and Docker Compose status/logs. |
| **[`test-ha-soak-spill-files.mjs`](./checks/test-ha-soak-spill-files.mjs)** | Node.js | Cross-platform | Pins which files on the spill volume the HA soak counts as spilled data, and which must be gone after a run. |
| **[`Test-HaSoakDiagnostics.ps1`](./Test-HaSoakDiagnostics.ps1)** | PowerShell | Cross-platform | Self-test for diagnostics bundle generation and secret omission. |
| **[`New-HaSoakEvidencePlan.ps1`](./New-HaSoakEvidencePlan.ps1)** | PowerShell | Cross-platform | Creates a non-secret per-run HA soak evidence checklist from topology metadata, workload input, soak manifest, and fault matrix. |
| **[`Test-HaSoakEvidencePlan.ps1`](./Test-HaSoakEvidencePlan.ps1)** | PowerShell | Cross-platform | Self-test for HA soak evidence-plan generation and secret omission. |
| **[`New-HaSoakRunbook.ps1`](./New-HaSoakRunbook.ps1)** | PowerShell | Cross-platform | Creates a non-secret operator runbook with ordered HA soak commands, expected artifacts, and diagnostics instructions. |
| **[`Test-HaSoakRunbook.ps1`](./Test-HaSoakRunbook.ps1)** | PowerShell | Cross-platform | Self-test for runbook generation, command sequencing, diagnostics references, and secret omission. |
| **[`Test-HaSoakEvidence.ps1`](./Test-HaSoakEvidence.ps1)** | PowerShell | Cross-platform | Validates completed operator-run HA soak evidence before it is cited for capacity or recovery claims. |
| **[`Test-EnterpriseHardeningCertification.ps1`](./Test-EnterpriseHardeningCertification.ps1)** | PowerShell | Cross-platform | Runs enterprise hardening tests and retains configuration-bound evidence. Defaults to Release; `-Configuration Debug` is development-only evidence. |
| **[`Test-HaSoakEvidenceValidation.ps1`](./Test-HaSoakEvidenceValidation.ps1)** | PowerShell | Cross-platform | Self-test for completed HA soak evidence validation, including missing-artifact failure behavior. |
| **[`New-HaLargeJobSoakPlan.ps1`](./New-HaLargeJobSoakPlan.ps1)** | PowerShell | Cross-platform | Creates a non-secret per-run large-job soak plan from the manifest and generated topology metadata. |
| **[`Test-HaLargeJobSoakPlan.ps1`](./Test-HaLargeJobSoakPlan.ps1)** | PowerShell | Cross-platform | Self-test for large-job soak plan generation, scenario binding, and secret omission. |
| **[`New-HaFaultInjectionPlan.ps1`](./New-HaFaultInjectionPlan.ps1)** | PowerShell | Cross-platform | Creates a non-secret per-run fault-injection plan from the matrix and generated topology metadata. |
| **[`Test-HaFaultInjectionPlan.ps1`](./Test-HaFaultInjectionPlan.ps1)** | PowerShell | Cross-platform | Self-test for fault-injection plan generation, safety constraints, and secret omission. |
| **[`Test-HaSoakContracts.ps1`](./Test-HaSoakContracts.ps1)** | PowerShell | Cross-platform | Runs the local HA soak contract suite: topology, workload materialization, evidence plan, capacity-workload schema validation, and manifest tests. |

Billion-row certification is intentionally operator-run because the spill-backed 1B scenarios can take
hours. Start it with `./scripts/Test-BillionRowCertification.ps1`; inspect progress from another
shell with `Get-Content ./certification-results/billion-row-operator-certification/status.json`.
Re-running the same command skips completed scenario artifacts; use `-Force` only when intentionally
replacing prior results. Before publishing billion-row performance claims or closing a release
candidate that changes certified paths, run `./scripts/Test-BillionRowEvidence.ps1` against the
captured `gate-f-report.json`; pass `-Baseline` when comparing an operator-run report against the
checked-in baseline. Phase 4 operator candidates are explicit. For example,
`./scripts/Test-BillionRowCertification.ps1 -Scenario ExternalSort`, `-Scenario ExternalJoin`,
`-Scenario HighCardinalityGrouping`, or `-Scenario EligibleWindowRowNumber` runs an operator
candidate, and `./scripts/Test-BillionRowEvidence.ps1 -RequiredScenario <scenario>` validates the
resulting artifact.
Candidate artifacts are not product claims until the public certification matrix marks them certified.
| **[`test-service-capacity.mjs`](./test-service-capacity.mjs)** | Node.js | Cross-platform | Runs stepped Portal-user and Orchestrator-job capacity workloads from a JSON configuration and writes JSON/Markdown reports. |
| **[`test-capacity-workload-configs.mjs`](./checks/test-capacity-workload-configs.mjs)** | Node.js | Cross-platform | Validates all checked-in capacity workload JSON files with the capacity harness `--validate-only` mode. |
| **[`compare-capacity-results.mjs`](./compare-capacity-results.mjs)** | Node.js | Cross-platform | Compares two service-capacity reports for p95 latency, throughput, and error-rate regressions. |
| **[`test-service-capacity-smoke.mjs`](./checks/test-service-capacity-smoke.mjs)** | Node.js | Cross-platform | Runs the capacity harness against local mock endpoints to verify report generation without deployed services. |
| **[`Test-PreRelease.ps1`](./Test-PreRelease.ps1)** / **[`test-pre-release.sh`](./test-pre-release.sh)** | PowerShell / Bash | Cross-platform | Runs the local-first pre-release validation gate with resumable phases, optional Docker/Standard-scale/installer checks, and JSON/Markdown reports under `release-validation/`. |
| **[`Publish-TenantValidator.ps1`](./Publish-TenantValidator.ps1)** | PowerShell | Windows / Linux / macOS targets | Publishes the offline, self-contained tenant-bundle validator for customer-held signature and recipient keys. |
| **[`repo-inventory.mjs`](./repo-inventory.mjs)** | Node.js | Cross-platform | Writes the repository hygiene ledger (`docs/architecture/roadmaps/repository-hygiene-ledger.md`): folders, docs subtrees, large tracked files, certification results, sample sets, top-level scripts and `COMPAT_BREAK` versions, each with references, last change and a proposed action. Keeps the owner's Decision column across reruns. `--stdout` prints instead of writing. See the repository hygiene strategy. |
| **[`Compile-Changelog.ps1`](./Compile-Changelog.ps1)** | PowerShell | Cross-platform | Compiles literal `changelog.d/*.md` paths into the checkout's `CHANGELOG.md`, requiring one Unreleased heading before and after compilation. Entries sharing a `###` heading merge under one heading, after any entries already under Unreleased, in the order Breaking Changes, Added, Changed, Deprecated, Removed, Fixed, Security, Documentation, Internal (other headings follow in first-seen order). A fragment with text before its first `###` heading fails the compile without changing anything. Coverage includes committed, staged, unstaged and untracked feature paths, both rename paths, Unicode and embedded newlines; empty fragments cannot provide it. Invalid/missing comparison commits, failed Git queries and parent-repository discovery stop verification. `-CoverageBase` supplies a commit when no main-branch merge base or release tag is available. `-CheckCoverageOnly` preserves files and directories; it is mutually exclusive with `-SkipCoverageCheck`. |
| **[`test-changelog-compiler.mjs`](./checks/test-changelog-compiler.mjs)** | Node.js / PowerShell | Cross-platform | Exercises read-only checking, conflicting switches, invalid headings, literal checkout/fragment names, neighboring-checkout preservation, Unicode/untracked coverage, comparison failures and tag fallback through public commands in private unsigned Git fixtures. Runs in the shared source preflight. |
| **[`test-vsix-module-identity.mjs`](./checks/test-vsix-module-identity.mjs)** | Node.js | Cross-platform | Verifies that packaged-webview acceptance finds the activated module through filesystem aliases and rejects other copies. Runs in the shared source preflight. |
| **[`Test-VulnerablePackages.ps1`](./Test-VulnerablePackages.ps1)** | PowerShell | Cross-platform | Lists NuGet packages (direct or transitive) with a known vulnerability. Requires a prior `dotnet restore`. `library-advisories.mjs` calls it with `-ReportPath`. |
| **[`library-advisories.mjs`](./library-advisories.mjs)** | Node.js | Cross-platform | Known advisories in NuGet and npm packages: `audit` lists them, `gate` stops a release on each one that is not accepted in `accepted-advisories.json`, `issues` opens one GitHub issue per advisory. Used by `library-advisories.yml` and `tag-release.yml`; see `SECURITY.md` section 14. |
| **[`sync-assets.ps1`](./sync-assets.ps1)** / **[`sync-assets.js`](./sync-assets.js)** | PowerShell / JavaScript | Cross-platform | Synchronizes canonical shared browser assets from `src/ETL-SQL.ReportRuntime` to dependent shell host directories (VS Code extension, portal, player). |
| **[`generate-syntax-index.js`](./generate-syntax-index.js)** | JavaScript | Cross-platform | Regenerates the canonical token inventory appendix inside `docs/syntax-index.md` from `LanguageMetadata.cs`. |
| **[`Master-Release.ps1`](./Master-Release.ps1)** | PowerShell 7 | Windows / Linux / macOS | Builds portable bundles and the host's native package. Validates installer sources before publishing, checks every command and collects a fresh nonempty MSI/DEB/Intel DMG into `release/`. Requires Node.js 26; restores caller location and version environment state. |
| **[`publish-release.ps1`](./publish-release.ps1)** | PowerShell | Windows | Publishes the CLI applications for different platforms (Windows, Linux, macOS) targeting x64 and arm64 architectures. |
| **[`build-msi.ps1`](./build-msi.ps1)** | PowerShell | Windows | Bundles Windows published binaries into an MSI setup package using the WiX candle/light compilation toolset. |
| **[`Test-MsiUpgrade.ps1`](./Test-MsiUpgrade.ps1)** | PowerShell | Windows (Administrator) | Installs release N then N+1, proves a single upgraded uninstall entry, sentinel preservation, installed CLI version, and complete uninstall, with verbose MSI logs and JSON evidence. |
| **[`Prepare-MsiPortalDiagnostic.ps1`](./Prepare-MsiPortalDiagnostic.ps1)** | PowerShell 7 | Cross-platform | Checks the retained MSI artifact's original successful build and records diagnostic-only provenance. Does not install or build; the development-branch workflow runs Portal diagnosis separately. |
| **[`build-linux-packages.sh`](./build-linux-packages.sh)** | Bash | Linux | Packages published binaries into a Debian `.deb` with `dpkg-deb`. Requires repository-bound staging and removes non-owner write access from the program payload. |
| **[`build-mac-dmg.sh`](./build-mac-dmg.sh)** | Bash | macOS | Creates an Intel app bundle and DMG with `hdiutil`. Removes non-owner write access from the bundle; signing and notarization are separate release steps. |
| **[`test-native-package-permissions.sh`](./checks/test-native-package-permissions.sh)** | Bash + dpkg-deb | Linux | Builds a synthetic DEB and macOS bundle, checks non-owner write permissions and protected staging paths, and verifies missing-tool failures. DMG image creation is mocked; nothing is installed. |
| **[npm distribution](./npm-distribution/README.md)** | Node.js | Cross-platform | Build and smoke-test npm packages in which the CLI and TUI share one engine. |
| **[`build-vsix.ps1`](./build-vsix.ps1)** / **[`build-vsix.sh`](./build-vsix.sh)** | PowerShell / Bash | Cross-platform | Restores pinned tools, rebuilds browser/UI/extension sources, publishes four self-contained tools, and atomically promotes a validated native VSIX. Optional `-Platform` / `--platform` selects win-x64, linux-x64, osx-x64, or osx-arm64; default uses the host architecture. |
| **[`publish-vsix.ps1`](./publish-vsix.ps1)** / **[`publish-vsix.sh`](./publish-vsix.sh)** | PowerShell / Bash | Cross-platform | Uses the same coordinator with `-Platform` / `--platform` and `-BinSourceDir` / `--bin-dir`. Checks actual tool versions/architectures and published Player assets before packaging. Optional `-Version` / `--version` must match repository metadata; `-OutputDir` / `--out-dir` selects an owned workspace directory. Default is `release/vsix/<name>-<version>-<target>.vsix`. |
| **Shared VSIX** | Node.js / PowerShell | Cross-platform | Run `node scripts/package-vsix.mjs shared --platform win-x64` to build four hosts with a bundled runtime in `artifacts/shared-vsix`. `publish-release.ps1` always uses this layout and gives the package its normal release asset name. On Windows run `node scripts/qualify-shared-vsix-upgrade.mjs <unpacked-extension-directory>` on a trusted build to test replacing files while the server runs. |
| **[`generate-third-party-inventory.js`](./generate-third-party-inventory.js)** | JavaScript | Cross-platform | Scans npm and NuGet locks to build the third-party dependency licensing inventory report. |
| **[`Set-Version.ps1`](./Set-Version.ps1)** / **[`set-version.sh`](./set-version.sh)** | PowerShell / Bash | Cross-platform | Updates the version string across all canonical locations (build props, manifests, docs, scripts). Does not modify `CHANGELOG.md`. |
| **[`Invoke-Release.ps1`](./Invoke-Release.ps1)** / **[`invoke-release.sh`](./invoke-release.sh)** | PowerShell / Bash | Cross-platform | Mechanical release driver: lands `main`, tags, sets curated release notes, and drives the tag-to-publish steps. Run with `-DryRun` first; `-Force` continues a partial release. |
| **[`finalize-release-metadata.mjs`](./finalize-release-metadata.mjs)** | JavaScript | Cross-platform | Checks, then with `--write` sets, the release date and shipped state in the release notes and changelog together. Contributor release tool; see the [release checklist](../docs/releases/release-checklist.md). |
| **[`collect-release-timeline.mjs`](./collect-release-timeline.mjs)** | JavaScript | Cross-platform | Records hosted CI and MSI timings for a candidate commit from the given run IDs. Contributor release tool; see the [release checklist](../docs/releases/release-checklist.md). |
| **[`New-WindowsToolArtifactQualificationBundle.ps1`](./New-WindowsToolArtifactQualificationBundle.ps1)** | PowerShell 7 | Windows | Builds the XT08 external-tool qualification bundle and prints its archive path and SHA-256. See [external tool use and artifact approval](../docs/architecture/decisions/external-tool-use-and-artifact-approval.md). |
| **[`generate-sbom.js`](./generate-sbom.js)** | JavaScript | Cross-platform | Emits the CycloneDX `sbom.json` published with each release. Called by the release pipeline. |
| **[`scan-secrets.js`](./scan-secrets.js)** | JavaScript | Cross-platform | Dependency-free pre-release secret scan over the tree. Called by the release pipeline. |
| **[`pre-commit`](./pre-commit)** | POSIX shell | Cross-platform via Git | Git hook enabled with `git config core.hooksPath scripts`; verifies staged C# whitespace in an isolated index snapshot, preserving partial staging and working-tree edits. |

### Certification and performance gates

Release-gate helpers that produce evidence JSON under `certification-results/`. These back the scale
and performance claims; they are not part of the default test lanes.

Smoke and Standard captures run thirteen exact method filters, one per process per sample.
An explicit `-Scenario` uses the same process and filter. Each child retains its own raw output,
and the JSON report keeps its filter, exit code and metrics under `sampleReports[].children`.
Missing, duplicate or wrong-scenario child metrics fail certification, as does a source change
during capture. Reports record `processIsolation: single-scenario-process-v1`; baseline comparison
rejects older shared-host captures. Keep old baselines until matching clean captures are reviewed.
Reports also record `discardedProcessWarmUp`. New baseline comparisons require that flag to be
true in both reports and retain own-path warm-up. `-NoWarmUp` and `-NoScenarioWarmUp` captures are
diagnostic; matching skipped-warm-up flags do not make them valid baseline references. Historical
reports without the new field can be compared with each other, but cannot qualify a new capture.

New captures use `own-path-scaled-untimed-v2`:
one untimed operation at the measured row scale through Standard (10x), capped at 10x for larger
workloads. Each metric records the scale actually warmed, selected runtime GC settings and GC memory
state after measurement. A capture rejects missing/wrong warm-up provenance or changing GC settings;
baseline comparisons require matching observed GC configurations and warm-up versions. These
protocol changes require clean recalibration; no baseline is automatically replaced.

| Script Name | Language | Platform | Description |
| :--- | :--- | :---: | :--- |
| **[`Test-ColumnarStorageGate.ps1`](./Test-ColumnarStorageGate.ps1)** | PowerShell | Cross-platform | Certifies columnar storage size against a maximum ratio (default 0.5) at a chosen row count. |
| **[`Test-ColumnarOperatorGate.ps1`](./Test-ColumnarOperatorGate.ps1)** | PowerShell | Cross-platform | Certifies columnar operator speedup against a minimum factor (default 1.5x) at a chosen row count. |
| **[`Test-SpillAllocProfile.ps1`](./Test-SpillAllocProfile.ps1)** | PowerShell | Cross-platform | Profiles allocation, GC and I/O for the Gate F `#temp` round trip and writes a spill-allocation report. |
| **[`Compare-AllocBudget.ps1`](./Compare-AllocBudget.ps1)** | PowerShell | Cross-platform | Compares a spill-allocation profile against its checked-in budget and fails on regression. Bless a new budget with `-UpdateBudget`. Allocation per row (+5%) and spill evidence fail; GC counts, GC pause and peak working set only warn. `-MachineMetricsReportOnly` (hosted CI) also fails when no budget exists. |
| **[`Compare-CertBaseline.ps1`](./Compare-CertBaseline.ps1)** | PowerShell | Cross-platform | Compares a `cert-report.json` against the hosted baseline. Correctness, work counters (exact) and allocated MB (+5%) fail; elapsed, GC pause and peak memory only warn. `-DeterministicReportOnly` (local runs) leaves only correctness failing. |
| **[`Test-ReportPayloadBudget.ps1`](./Test-ReportPayloadBudget.ps1)** | PowerShell | Cross-platform | Gates raw and gzip bytes for the shared report runtime and end-to-end page weight against `docs/benchmarks/report-payload-budget.json`. Bless a new budget with `-UpdateBudget`. Also runs in the default test lane via `ReportPayloadBudgetTests`. |

### Repository guardrails

`node scripts/measure-studio-transfer.mjs <output.json>` inventories the production Studio asset
closures with the pinned TypeScript parser and records raw/gzip response bytes. The consumer-check
lane runs `checks/test-studio-transfer-budget.mjs` against the reviewed ceilings and an isolated
oversized fixture. See [Studio Delivery Budgets](../docs/benchmarks/studio-delivery-budgets.md).

Checks that protect conventions the compiler cannot. Useful to run locally before pushing.

| Script Name | Language | Platform | Description |
| :--- | :--- | :---: | :--- |
| **[`audit-syntax-index.js`](./audit-syntax-index.js)** | JavaScript | Cross-platform | Audits `docs/syntax-index.md` against the reference documentation tree for broken links and unlinked pages. `--strict` fails on any finding (CI mode). |
| **[`check-ai-slop-comments.mjs`](./check-ai-slop-comments.mjs)** | JavaScript | Cross-platform | Scans source code for AI slop comments, procedural step markers, trivial restatements, and banned buzzwords per [`AGENTS.md`](../AGENTS.md). |
| **[`check-flaky-test-delays.mjs`](./check-flaky-test-delays.mjs)** | JavaScript | Cross-platform | Flags sleep-then-assert, unreviewed elapsed upper bounds, and bare deadline-based wait helpers. See [flaky-test policy](../docs/releases/flaky-test-stability.md). |
| **[`Measure-TestWaitDistribution.ps1`](./Measure-TestWaitDistribution.ps1)** | PowerShell | Cross-platform | Repeats the historically timing-sensitive Portal and Orchestrator slices under deliberate CPU load and writes JSONL plus distribution summaries. |
| **[`Test-DependencyAudit.ps1`](./Test-DependencyAudit.ps1)** | PowerShell | Cross-platform | Script-level tests for the NuGet dependency-audit helpers in `scripts/lib/DependencyAudit.ps1`. |

### Browser-side unit tests

Node test files covering extracted Portal UI modules without a browser or a running Portal. They live
in [`checks/`](./checks/) with the rest of the consumer checks. Run one with
`node scripts/checks/<file>`, or all of them with `node scripts/check-consumer-contracts.mjs`; the
ones below are also included in the `portal` and `full` test lanes.

| Script Name | Language | Platform | Description |
| :--- | :--- | :---: | :--- |
| **[`test-admin-catalog-ui.mjs`](./checks/test-admin-catalog-ui.mjs)** | JavaScript | Cross-platform | Admin catalog query, selection and pager rendering helpers. |
| **[`test-dataset-acl-ui.mjs`](./checks/test-dataset-acl-ui.mjs)** | JavaScript | Cross-platform | Dataset permissions table — user and group grants, and the revoke route each one carries. |
| **[`test-lineage-ui.mjs`](./checks/test-lineage-ui.mjs)** | JavaScript | Cross-platform | Lineage row and dependency rendering from the canonical `designer.js`. |
| **[`test-orchestrator-acl-ui.mjs`](./checks/test-orchestrator-acl-ui.mjs)** | JavaScript | Cross-platform | Orchestrator Access panel — owner, per-object grants, and the refusal states a table alone would render as empty. |
| **[`test-portal-inline-scripts.mjs`](./checks/test-portal-inline-scripts.mjs)** | JavaScript | Cross-platform | Parses every inline `<script>` in the Portal and Player pages plus their browser modules — a syntax error in a page's inline module takes the whole page down. |
| **[`test-publish-folders.mjs`](./checks/test-publish-folders.mjs)** | JavaScript | Cross-platform | Admin publish-form folder helpers — nested folder selection and newly created folders appearing without a reload. |
| **[`test-result-grid-ui.mjs`](./checks/test-result-grid-ui.mjs)** | JavaScript | Cross-platform | Script workbench result grid — what the filter matches, how a value becomes display text, and what CSV export writes. |
| **[`test-subscription-history-ui.mjs`](./checks/test-subscription-history-ui.mjs)** | JavaScript | Cross-platform | Subscription delivery-history rendering. |

### Asset and documentation tooling

| Script Name | Language | Platform | Description |
| :--- | :--- | :---: | :--- |
| **[`build-codemirror-bundle.ps1`](./build-codemirror-bundle.ps1)** | PowerShell | Cross-platform | Rebuilds the vendored CodeMirror 6 bundle used by the designer. Run after changing `scripts/codemirror/package.json`. |
| **[`Measure-ReportingBaselines.ps1`](./Measure-ReportingBaselines.ps1)** | PowerShell | Cross-platform | Regenerates, or with `-CheckOnly` validates, the reporting baseline evidence in `docs/benchmarks/reporting-phase2-baselines.*`. |
| **[`update-readme-gallery.mjs`](./update-readme-gallery.mjs)** | JavaScript | Cross-platform | Renders the README report gallery from the runnable report recipes. Rerun after a visual or theme change. |

---

## 2. Running Core Workflows

### 2.1 Building for Local Debugging
To compile the .NET engine projects, Vite React UI components, and the VS Code TypeScript extension:

* **Windows (PowerShell):**
  ```powershell
  .\scripts\build-debug.ps1
  ```
* **Linux / macOS (Bash):**
  ```bash
  ./scripts/build-debug.sh
  ```

*To build while bypassing the extension's unit testing phase, pass `--skip-tests` (or `-SkipTests`).*

### 2.2 Executing Smoke Test Lanes
To run targeted smoke tests (Categories: Core Language, Path Security, Reporting, Portal):

* **Windows (PowerShell):**
  ```powershell
  .\scripts\test-smoke.ps1 -Lane all
  ```
* **Linux / macOS (Bash):**
  ```bash
  ./scripts/test-smoke.sh --lane all
  ```

### 2.3 Running General Test Lanes
Runs groups of tests mapped to standard pipeline stages:

* **Windows (PowerShell):**
  ```powershell
  .\scripts\test-lane.ps1 -Lane fast
  ```
* **Linux / macOS (Bash):**
  ```bash
  ./scripts/test-lane.sh --lane fast
  ```

*Supported lanes are: `smoke`, `fast`, `engine`, `portal`, `portal-hosted`, `browser`, `integration`,
`perf`, `release`, `full`, `benchmarks`, `slt`, `slt-index`, `spill`, `ebnf`, `fuzz-smoke`, and `fuzz`.* The
`ebnf` lane uses fixed seeds and strict parser acceptance/rejection checks, and is included in the
release and pre-release paths without slowing the default smoke/fast feedback loops.

To see what each lane currently contains without running tests:

```powershell
.\scripts\Get-TestLaneInventory.ps1
.\scripts\Get-TestLaneInventory.ps1 -Format Json -OutFile test-inventory.json
```

The inventory is a static visibility report and includes engine-exclusion gaps. Use `test-lane.ps1` for authoritative pass/fail execution.

### 2.4 Running Local Pre-Release Validation
Run this before pushing release tags or building release installers. It is designed to catch failures locally before spending GitHub-hosted runner time.

* **Windows (PowerShell):**
  ```powershell
  .\scripts\Test-PreRelease.ps1
  ```
* **Linux / macOS (Bash):**
  ```bash
  ./scripts/test-pre-release.sh
  ```

Useful options:

```powershell
# PowerShell
.\scripts\Test-PreRelease.ps1 -Resume
.\scripts\Test-PreRelease.ps1 -Explain -IncludeSlt
.\scripts\Test-PreRelease.ps1 -Quick -IncludeSlt
.\scripts\Test-PreRelease.ps1 -IncludeSlt
.\scripts\Test-PreRelease.ps1 -IncludeDockerIntegration
.\scripts\Test-PreRelease.ps1 -IncludeStandardScale
.\scripts\Test-PreRelease.ps1 -BuildInstallers -Platforms win-x64
```

```bash
# Bash
./scripts/test-pre-release.sh --resume
./scripts/test-pre-release.sh --explain --include-slt
./scripts/test-pre-release.sh --quick --include-slt
./scripts/test-pre-release.sh --include-slt
./scripts/test-pre-release.sh --include-docker-integration
./scripts/test-pre-release.sh --include-standard-scale
./scripts/test-pre-release.sh --build-installers --platforms linux-x64
```

Reports and logs are written to `release-validation/`. Use `-Resume` / `--resume` after fixing a failed phase; the script only reuses completed phases when the source fingerprint still matches, unless `-ForceResume` / `--force-resume` is supplied.

`-Explain` / `--explain` prints the phase list without running it. `-Quick` / `--quick` skips Node, scale, Docker, and installer phases. `-IncludeSlt` / `--include-slt` adds the SQL Logic Test lane to the local release gate.

> The PowerShell and Bash gates cover the **same checks in the same order**. Bash combines engine
> execution and coverage enforcement into one phase. The Bash gate reuses the
> canonical PowerShell helpers for a few phases (dependency-audit self-test, NuGet dependency audit,
> cert-baseline regression checks) via `pwsh`, so those phases require **PowerShell 7+ (`pwsh`)** on
> `PATH` even on Linux/macOS. This keeps a single source of truth rather than a parallel Bash port.

The full plan with `-IncludeSlt -IncludeDockerIntegration -IncludeStandardScale -BuildInstallers -Platforms win-x64` is: asset drift check; changelog compilation; secret scan; restore and local tool restore; phase-watchdog self-test; dependency-audit self-test; NuGet dependency audit; SBOM generation; third-party inventory drift; release build; test structure audit; format verify (auto-fixes drift); Smoke and Standard scale certification with baseline comparisons; 10M spill allocation budget; smoke lane; fast lane; EBNF conformance lane; engine lane with coverage; 70% coverage gate; Portal lane; browser lane; N→N+1 upgrade-path drill; sample scripts twice in the selected build configuration; HA soak contract gate; SLT lane; VS Code npm ci/audit/compile/lint/build/VSIX-package/unit tests; Docker connector and Portal integration; local/container smoke parity; publish artifacts; Windows MSI.

Scale and spill reports are written under that validation run's directory. Each baseline comparison
reads its corresponding run-owned report; the gate does not overwrite the tracked certification
report. Use `-Explain` for the individual phases and their current commands.

Windows MSI packaging requires WiX Toolset v3.x (`candle.exe` and `light.exe`). On a clean Windows CI runner, install it before `build-msi.ps1`:

```powershell
choco install wixtoolset -y --no-progress --skip-if-installed
```

### 2.5 Running SQLite Logic Tests (SLT) Corpus
Runs the SQLite Logic test suite, generating timestamped output folders with standard teed console logs and TRX test results files:

* **Windows (PowerShell):**
  ```powershell
  .\scripts\Test-SltCorpus.ps1 -CorpusOnly
  ```
* **Linux / macOS (Bash):**
  ```bash
  ./scripts/Test-SltCorpus.sh --corpus-only
  ```

*   **TRX Summarizer:** You can run `.\scripts\Parse-SltResults.ps1` in Windows PowerShell afterward to parse the resulting TRX file and print execution metrics directly to your shell.

### 2.6 Regenerating the Syntax Index Token Inventory
To refresh the generated appendix in `docs/syntax-index.md` after changing `LanguageMetadata.cs`:

* **Cross-platform:**
  ```bash
  node ./scripts/generate-syntax-index.js
  ```

*To verify that the generated appendix matches the source of truth without writing the file, pass `--check`.*

---

## 3. Bumping the Version

To update the version string across all canonical locations before tagging a release:

* **Windows (PowerShell):**
  ```powershell
  .\scripts\Set-Version.ps1 -Version "0.9.0"
  ```
* **Linux / macOS (Bash):**
  ```bash
  ./scripts/set-version.sh 0.9.0
  ```

The scripts update `Directory.Build.props`, the VS Code extension manifest and lock file, `README.md`, all release scripts, user-facing docs, and architecture doc headers. After running, manually add a `## [X.Y.Z]` entry to `CHANGELOG.md`, then commit and tag when ready.

---

## 4. Web Asset Synchronization

Use the Node.js major in `.node-version` (26.x) and npm 11.x; the browser toolchain's package engines
follow it, and `check-node-version.mjs` keeps them in step. TypeScript is
locked to 6.0.3. From a fresh checkout, prepare assets
before .NET build/test/publish, an IDE build, extension packaging, or the UI sandbox:

```powershell
npm ci --prefix scripts/typecheck
node scripts\sync-assets.js
node scripts\sync-assets.js -Check
```

Restore enforces those Node/npm versions. Preparation, standalone compilation, and the watcher check
the running Node version and the local compiler against the package manifest, lockfile, and restored
dependency metadata before writing assets. Missing, mismatched, or broken compilers fail with the
restore command. Preparation uses the restored compiler without invoking npm or downloading tools.

Shared runtime/designer modules are authored under `src/ETL-SQL.ReportRuntime/Resources/TypeScript/`;
migrated Portal modules live under `src/ETL-SQL.Portal/BrowserSources/`. Canonical styles, maps, and
vendor inputs remain under `Resources/Shared/`. Never edit compiled or synced outputs directly.

Sync compiles strict TypeScript, generates the offline bundle, copies each host's import closure,
and writes the ignored ownership inventory and hashed MSBuild manifest under `artifacts/`.
Direct .NET builds verify preparation and show the command above for missing or stale assets.
They do not invoke Node. Published products include their assets and need no Node installation.
`sync-assets.ps1` delegates to the same Node entry point.

When rolling back to a revision with tracked browser outputs, use
`clean-obsolete-browser-outputs.mjs --root <checkout> --inventory-root <saved-inventory>`
from the newer checkout. It previews verified untracked leftovers; add `--apply` after reviewing
the plan. See [branch-switch recovery](../docs/architecture/standards/report-runtime-asset-standards.md#switching-between-revisions)
for inventory preservation and the destination revision's build steps.

After restoring the compiler and development package dependencies, both `build-debug` scripts prepare
browser assets before invoking .NET. A preparation failure stops the build before .NET, Vite, or the
extension compiler runs. These scripts resolve their checkout and package paths independently of
the caller's working directory.

The smoke and test-lane scripts prepare assets before normal test runs. Their `-NoBuild` / `--no-build`
mode verifies preparation without repairing it and stops before .NET when sources or outputs are stale.
These checkout workflows need the restored browser compiler in either mode. Run
`node scripts/checks/test-asset-generation.mjs --entrypoints-only` for focused build/test wrapper checks.

Pre-push prepares before formatting. Both pre-release scripts prepare and verify assets on every resume,
including quick runs. Node/compiler restoration is still required when VS Code checks are skipped.
Failed preparation blocks consuming phases even when a prior run passed them. Resume fingerprints include
tracked changes and untracked file contents, so editing an already dirty source invalidates old evidence.

The preparation manifest fingerprints retained Portal markup, styles, and images, declarations and
contract schemas, generator code and helpers, compiler configuration/locks, and host asset-selection
files. Put generator helpers under `scripts/lib`; new or removed helpers enter freshness checks
automatically. The .NET verifier discovers added inputs and checks the recorded hashes without
repairing assets. Preparing source assets does not certify an already assembled package; rebuild
and inspect packages using the final candidate's delivery checks in `TODO.md` §1.1.

Preparation computes all compiler, bundle, and host-copy bytes before checking output ownership.
The version-2 `artifacts/browser-assets.json` records each output's owner and SHA-256 hash. An existing
file can be adopted when it exactly matches freshly generated bytes, including the reproducible
earlier TypeScript format without the implementation pragma; replacing or removing other
bytes requires a matching previous inventory hash. Generated banners do not grant that permission.
Local output edits, conflicting owners, malformed paths, and symlink/junction escapes stop preparation.
Move any intended output change into its canonical owner before retrying. A version-1 inventory can
bootstrap byte-identical outputs, but cannot authorize deletion. Unverified obsolete entries require
review before that bootstrap; use full sync to upgrade an inventory containing host copies.
Files without validated ownership
remain in place. Standalone compilation updates TypeScript output ownership; run sync to prepare the
complete bundle, host copies, and build manifest.

For source editing, run `node scripts\compile-browser.mjs --watch` and reload after a successful
preparation. The watcher refreshes host copies and the manifest too. Failed compilation keeps the
last successful output. Concurrent preparation is refused with a clear lock diagnostic.
Compilation shares a program for compatible shared-runtime and Portal module graphs. Surfaces
with independent classic globals, ambient augmentations or library directives keep separate
programs. Each surface retains its import resolution and strict diagnostics.
If sources change during preparation, rerun it before building; a manifest is certified only for
unchanged inputs. The watcher schedules a follow-up for edits made while preparing. Temporary
consumer-test modules named `*.__test-*.mjs` never enter the sync inventory or product packages.

Prepare assets before invoking a test-lane or smoke script; `-NoBuild`/`--no-build` requires
existing preparation. Pre-push and CI run every discovered `scripts/checks/test-*.mjs` consumer check.
The browser lint gate additionally needs `npm ci --prefix scripts/lint`.
See [Report Runtime Asset Standards](../docs/architecture/standards/report-runtime-asset-standards.md)
for ownership, contract regeneration, and the source-control cleanup acceptance checks.

### Workflow preflight setup

Run `node scripts/setup-actionlint.mjs` once before calling `node scripts/release-preflight.mjs` directly.
Pre-push, pre-release and hosted workflows prepare it automatically. Setup downloads the pinned
MIT-licensed actionlint archive, verifies its SHA-256, and extracts it under ignored `scratch/`.
Later setup calls reuse the verified archive. The check runs offline and validates workflow YAML,
expressions and reusable-workflow contracts. External ShellCheck and Pyflakes integration is disabled;
those optional executables are not prerequisites of this gate.

After shared preflight passes for the same sources, `node scripts/check-consumer-contracts.mjs --exclude-preflight`
skips its already-passed fixtures. CI and pre-push use this mode; standalone consumer checks retain
the full default inventory and need the workflow checker prepared first.
