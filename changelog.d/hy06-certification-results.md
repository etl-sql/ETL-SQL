### Internal

- **Certification results reduced to what is read (HY06).** `certification-results/` now keeps
  only the files that CI, scripts, tests or the product read (scale baselines, spill budgets, the
  Gate F report, scenario manifests, the columnar admission record and its capture, lean-worker
  measurements), plus a README with one summary per evidence family. 178 raw run files are removed
  (scale, spill, join, sort and columnar gate runs, spill allocation profiles, HA soak and fault
  runs, production-canary and deployment-profile runs, and dated diagnostic records). They stay in
  git history, and docs link to them at commit `73d98446c`. `.gitignore` now ignores everything
  under the folder except an allowlist, so local runs cannot add raw output. The production-canary
  journey templates used by `test-certification-source.mjs` moved to
  `scripts/checks/fixtures/production-canary-journey-evidence/`.
