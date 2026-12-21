### Internal

- **Docker image CI lane (RG05).** Added a `docker-images` lane to `scripts/ci-impact.json`, `.github/workflows/ci.yml`, and the merge gate (`scripts/verify-merge-gate.mjs`) so PRs touching any Dockerfile, `scripts/typecheck`, `scripts/sync-assets.js`, `scripts/lib/`, or `src/` build the `browser-assets` stage for all four Dockerfiles (Portal, Orchestrator, sandbox-worker, lean-worker). Added a `docker-images` job to `.github/workflows/nightly-tests.yml` that builds all four images in full.
