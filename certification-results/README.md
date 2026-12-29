# Certification Results

This directory keeps only the evidence that CI, scripts, tests or the product read, plus this page:
one summary per evidence family. Raw run output goes to GitHub Actions artifacts, and evidence for
a shipped release is attached to that release's assets (`ETL-SQL-vx.y.z-certification-results.zip`).
This is the evidence retention policy in the
[repository hygiene strategy](../docs/architecture/roadmaps/repository-hygiene-strategy.md#policy-hy01-owner-decisions).

Older run folders were removed in HY06. They remain in git history, and every link below marked
**archived** opens them at commit `73d98446c`, the last commit that held them.

## What stays here

| Path | Read by |
| :--- | :--- |
| `baseline-smoke.json` / `baseline-standard.json` | CI `Compare-CertBaseline.ps1`, `Test-PreRelease.ps1`, `scripts/checks/test-cert-baseline-*.mjs` |
| `spill-alloc-budgets/budget-*rows.json` | `Compare-AllocBudget.ps1`, `Test-GateF.ps1`, `scripts/checks/test-alloc-budget.mjs` |
| `gate-f-1b/gate-f-report.json` | `Test-GateFEvidence.ps1`, `Test-HaSoakEvidence.ps1`, the HA soak plan and runbook |
| `billion-row-operator-scenarios.json` | `BillionRowOperatorManifestTests` |
| `columnar-crossover-admission.json`, `columnar-crossover-benchmarks/latest/` | `ColumnarCrossoverAdmissionTests` (the admission file names the capture's result files) |
| `native-path-differential-requirements.json` | `NativePathDifferentialRequirementsTests` |
| `ha-fault-injection-matrix.json` / `ha-large-job-soak-scenarios.json` | `HaSoakAdminService` (packaged with the CLI), the HA plan scripts |
| `lean-worker/*.json` | `LeanWorkerProfileDecisionTests` |

`.gitignore` ignores everything else under this directory, so a local run cannot add raw output
by accident. To keep a new file here, something must read it: add the reader and an allowlist
line in `.gitignore` in the same change.

## Evidence families

### Scale baselines

The hosted `ubuntu-latest` Smoke and Standard references above are compared on every CI run (W6).
The narrative is in the
[October 23 calibration record](../docs/benchmarks/scale-baseline-calibration-2026-10-23.md) and the
per-release `docs/releases/v*-performance-results.md` pages.

Archived:
[2026-06-27 Smoke](https://github.com/etl-sql/ETL-SQL/tree/73d98446ce27ea4a28e5e990552bba90f546f084/certification-results/20260627-smoke) and
[Standard](https://github.com/etl-sql/ETL-SQL/tree/73d98446ce27ea4a28e5e990552bba90f546f084/certification-results/20260627-standard) runs (v0.13.0),
the [isolated 10M baseline](https://github.com/etl-sql/ETL-SQL/blob/73d98446ce27ea4a28e5e990552bba90f546f084/certification-results/baseline-10m.md) (2026-06-30),
the last local [Standard report](https://github.com/etl-sql/ETL-SQL/blob/73d98446ce27ea4a28e5e990552bba90f546f084/certification-results/cert-report.md) (2026-09-06, 13 scenarios, all passed),
the [historical baselines](https://github.com/etl-sql/ETL-SQL/blob/73d98446ce27ea4a28e5e990552bba90f546f084/certification-results/historical-baselines/README.md) (2026-08-20 and 2026-10-04),
and the October 23 calibration, warm-up probe and functional records
([v1](https://github.com/etl-sql/ETL-SQL/blob/73d98446ce27ea4a28e5e990552bba90f546f084/certification-results/scale-calibration-2026-10-23.json),
[v2](https://github.com/etl-sql/ETL-SQL/blob/73d98446ce27ea4a28e5e990552bba90f546f084/certification-results/scale-calibration-v2-2026-10-23.json),
[probe](https://github.com/etl-sql/ETL-SQL/blob/73d98446ce27ea4a28e5e990552bba90f546f084/certification-results/scale-warmup-probe-2026-10-23.json),
[functional](https://github.com/etl-sql/ETL-SQL/blob/73d98446ce27ea4a28e5e990552bba90f546f084/certification-results/scale-warmup-functional-2026-10-23.json)).

#### Recalibrating the baselines (W6)

The scale baselines and the 10M-row spill budget come from hosted runners, not a workstation
([W6 design note](../docs/releases/v0.23.0-w6-performance-gates-design.md)). Against them:

- Correctness (failed scenario, rows, checksum) and work counters (spill bytes, extents, partition
  passes, plan counts) must match exactly; allocated MB may grow by at most 5%.
- Elapsed time, throughput, GC pause and peak working set are reported only. Elapsed time is gated
  by the paired A/B *Paired timing* jobs in Release Evidence (10% against the previous release,
  15% against the release before last), which need no baseline file.
- Local runs (`Test-PreRelease.ps1`) pass `-DeterministicReportOnly`: only correctness fails.

To recalibrate after an intended work or allocation change, push the commit to a
`perf-calibration/<name>` branch (or dispatch *Performance Calibration*), then copy one replica's
`scale-smoke/cert-report.json`, `scale-standard/cert-report.json` and spill profile over
`baseline-smoke.json`, `baseline-standard.json` and
`spill-alloc-budgets/budget-10000000rows.json` in the same change. The commit message says why the
work or allocations changed and links the run. Check that the other replicas pass against the new
files before committing.

### Spill allocation

The budgets above gate allocation per spilled row; the 10M-row budget is a hosted capture.
`Test-SpillAllocProfile.ps1` writes a profile per run (rows, spill bytes, allocation per row, GC,
CPU, memory, top allocation sites) to `spill-alloc-profile/`, which is not tracked. The engine
comments that cite allocation shares of the Gate F round trip (row dictionaries, per-row
metadata-key strings) refer to the
[archived profiles](https://github.com/etl-sql/ETL-SQL/tree/73d98446ce27ea4a28e5e990552bba90f546f084/certification-results/spill-alloc-profile):
sixteen 10M-row profiles across the optimization commits and one 50M-row profile
(50,000,000 rows, 1.33 GB spilled, about 636 allocated bytes per row).
The [spill GC pause investigation](../docs/benchmarks/spill-gc-pause-investigation-2026-11-16.md)
has the later analysis.

### Spill, sort, join and columnar gates (July 2026)

One-off 10M and 50M gate runs from the spill and columnar work. All passed:
[temp-table spill 10M](https://github.com/etl-sql/ETL-SQL/blob/73d98446ce27ea4a28e5e990552bba90f546f084/certification-results/temp-spill-gate-10m-owned/cert-report.json) and
[50M](https://github.com/etl-sql/ETL-SQL/blob/73d98446ce27ea4a28e5e990552bba90f546f084/certification-results/temp-spill-gate-50m/cert-report.json)
(with the [50M pre-optimization run](https://github.com/etl-sql/ETL-SQL/blob/73d98446ce27ea4a28e5e990552bba90f546f084/certification-results/temp-spill-baseline-50m-pre-optimization/cert-report.json)),
external join [10M byte-only](https://github.com/etl-sql/ETL-SQL/blob/73d98446ce27ea4a28e5e990552bba90f546f084/certification-results/external-join-gate-10m-byte-only/cert-report.json),
[10M governed](https://github.com/etl-sql/ETL-SQL/blob/73d98446ce27ea4a28e5e990552bba90f546f084/certification-results/external-join-gate-10m-governed/cert-report.json) and
[50M](https://github.com/etl-sql/ETL-SQL/blob/73d98446ce27ea4a28e5e990552bba90f546f084/certification-results/external-join-gate-50m/cert-report.json),
external sort [10M](https://github.com/etl-sql/ETL-SQL/blob/73d98446ce27ea4a28e5e990552bba90f546f084/certification-results/external-sort-gate-10m-scaled-runs/cert-report.json) and
[50M](https://github.com/etl-sql/ETL-SQL/blob/73d98446ce27ea4a28e5e990552bba90f546f084/certification-results/external-sort-gate-50m/cert-report.json).
The columnar operator gate measured a 3.96× (10M) and 4.10× (50M) native speedup over the row path;
the columnar storage gate measured native allocation at 19% of the row heap at both sizes
([operator 10M](https://github.com/etl-sql/ETL-SQL/blob/73d98446ce27ea4a28e5e990552bba90f546f084/certification-results/columnar-operator-gate-10m.json),
[50M](https://github.com/etl-sql/ETL-SQL/blob/73d98446ce27ea4a28e5e990552bba90f546f084/certification-results/columnar-operator-gate-50m.json);
[storage 10M](https://github.com/etl-sql/ETL-SQL/blob/73d98446ce27ea4a28e5e990552bba90f546f084/certification-results/columnar-storage-gate-10m.json),
[50M](https://github.com/etl-sql/ETL-SQL/blob/73d98446ce27ea4a28e5e990552bba90f546f084/certification-results/columnar-storage-gate-50m.json)).

The [columnar crossover capture](columnar-crossover-benchmarks/latest/README.md)
(2026-07-10) failed admission: the native candidates were slower than the row paths at both row
counts, so no native-path expansion was approved. `columnar-crossover-admission.json` above records
the decision the tests enforce, and it names the capture's result files, which the tests check. The
[plan fallback ranking](https://github.com/etl-sql/ETL-SQL/tree/73d98446ce27ea4a28e5e990552bba90f546f084/certification-results/plan-fallback-ranking/latest)
sample led to the same conclusion.

### Billion-row operators (Gate F)

`gate-f-1b/gate-f-report.json` and `billion-row-operator-scenarios.json` are the certified 1B-row
results and the scenario manifest. See
[large-data certification](../docs/reference/performance/large-data-certification.md) for the
status of each scenario.

### HA soak and fault injection

The plan scripts and `etl-sql admin ha-soak` write to `postgres-ha-soak/`, `ha-large-job-soak/`
and `ha-fault-injection/<run-id>/`, which are not tracked; the Release Evidence workflow uploads
them as artifacts. The archived CI-smoke run `ha-agent-20260711-01` passed every gate:
[sustained capacity](https://github.com/etl-sql/ETL-SQL/tree/73d98446ce27ea4a28e5e990552bba90f546f084/certification-results/postgres-ha-soak/ha-agent-20260711-01)
(14 artifacts validated),
[large-job soak](https://github.com/etl-sql/ETL-SQL/blob/73d98446ce27ea4a28e5e990552bba90f546f084/certification-results/ha-large-job-soak/ha-agent-20260711-01/soak-report.md)
(5 scenarios, including four cancellations) and
[fault injection](https://github.com/etl-sql/ETL-SQL/blob/73d98446ce27ea4a28e5e990552bba90f546f084/certification-results/ha-fault-injection/ha-agent-20260711-01/fault-report.md)
(10 faults, each with cleanup checks passing). See the
[operator CLI](../docs/administration/platform/operator-cli.md) and
[capacity-results](../capacity-results/README.md) for running them.

### Production canaries and deployment profiles

Both write timestamped bundles here (`production-canaries/`, `deployment-profiles/`) that are not
tracked; release runs write to `artifacts/release-evidence/<version>/` and the workflow uploads
both. The archived
[canary run](https://github.com/etl-sql/ETL-SQL/blob/73d98446ce27ea4a28e5e990552bba90f546f084/certification-results/production-canaries/20260906-173002-120/certification.md)
passed 120 of 120 runs; its three journey-evidence files are now the templates in
`scripts/checks/fixtures/production-canary-journey-evidence/`. The archived
[deployment-profile smoke runs](https://github.com/etl-sql/ETL-SQL/tree/73d98446ce27ea4a28e5e990552bba90f546f084/certification-results/deployment-profiles-smoke)
are development runs from 2026-08-02 on a dirty worktree, never release eligible. See
[production canaries](../docs/administration/platform/production-canaries.md) and
[deployment-profile certification](../docs/administration/platform/deployment-profile-certification.md).

### Lean worker

`lean-worker/` holds the boundary measurement and trimmed experiment behind the
[measured lean worker profile](../docs/architecture/decisions/measured-lean-worker-profile.md)
decision. The tests read them.

### Release process, recovery and diagnostics

Development records, none release eligible, each summarized on the page that cites it:

- [GC paired comparison](../docs/benchmarks/gc-paired-comparison-2026-10-27.md):
  [GC diagnostic](https://github.com/etl-sql/ETL-SQL/blob/73d98446ce27ea4a28e5e990552bba90f546f084/certification-results/gc-diagnostic-2026-10-27.json) and
  [runtime control](https://github.com/etl-sql/ETL-SQL/blob/73d98446ce27ea4a28e5e990552bba90f546f084/certification-results/gc-runtime-control-2026-10-27.json).
- [Flaky test stability](../docs/releases/flaky-test-stability.md) and
  [recovery acceptance](../docs/releases/recovery-acceptance.md):
  [Docker stability](https://github.com/etl-sql/ETL-SQL/blob/73d98446ce27ea4a28e5e990552bba90f546f084/certification-results/flaky-docker-stability-2026-10-24.json),
  [release process](https://github.com/etl-sql/ETL-SQL/blob/73d98446ce27ea4a28e5e990552bba90f546f084/certification-results/release-process-development-2026-11-01.json) and
  [upload recovery](https://github.com/etl-sql/ETL-SQL/blob/73d98446ce27ea4a28e5e990552bba90f546f084/certification-results/release-upload-recovery-2026-10-31.json) (passed).
- Recovery diagnostics with their workflow runs:
  [engine coverage](https://github.com/etl-sql/ETL-SQL/blob/73d98446ce27ea4a28e5e990552bba90f546f084/certification-results/engine-coverage-recovery-2026-10-28.json),
  [MSI profile](https://github.com/etl-sql/ETL-SQL/blob/73d98446ce27ea4a28e5e990552bba90f546f084/certification-results/msi-profile-recovery-2026-10-28.json),
  [Linux installed acceptance](https://github.com/etl-sql/ETL-SQL/blob/73d98446ce27ea4a28e5e990552bba90f546f084/certification-results/linux-installed-acceptance-2026-10-27.json) (v0.21.0) and
  [hosted compiler timing](https://github.com/etl-sql/ETL-SQL/blob/73d98446ce27ea4a28e5e990552bba90f546f084/certification-results/hosted-compiler-timing-2026-10-29.json).

## Producing new evidence

Use the certification and capacity scripts under [`../scripts`](../scripts); see
[`../scripts/README.md`](../scripts/README.md) for the pre-release and certification scripts and
[`../capacity-results/README.md`](../capacity-results/README.md) for HA capacity. Keep generated
credentials outside this directory. A run becomes durable evidence by being attached to a release
or by being summarized here with a reader; it is not committed as raw output.
