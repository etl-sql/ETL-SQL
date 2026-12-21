### Internal

- Added the repository hygiene gate (`scripts/check-repo-hygiene.mjs`,
  `scripts/repo-hygiene-allowlist.json`, `scripts/checks/test-repo-hygiene.mjs`) to fail on
  unreferenced top-level folders or scripts, committed run output (`TestResults/`, `*.trx`,
  `release-validation/`, `scratch/`, unlisted `certification-results/`), tracked files over 5 MiB
  without an allowlist entry, and dead-code/knip baseline growth.
- Wired the hygiene gate, `Measure-Knip.mjs --check`, and `Measure-DeadCode.mjs --check` into
  `scripts/release-preflight.mjs` and `.github/workflows/ci.yml`.
- Added a Phase 0 release-checklist step in `docs/releases/release-checklist.md` to regenerate
  `docs/architecture/roadmaps/repository-hygiene-ledger.md` (`node scripts/repo-inventory.mjs`) for
  owner review before candidate freeze.
- Removed unused `export` on `hasUnsealedConnectionCredential` in `savePolicy.ts` so
  `Measure-Knip.mjs --check` reports 0 findings.
