### Changed

- Building ETL-SQL from source now requires Node.js 26 and npm 11, replacing Node.js 22 and npm 10.
  Browser asset preparation, VSIX packaging, release packaging and the environment preflight
  check the new versions, and CI, release workflows and the Portal, Orchestrator and sandbox
  container build stages use Node.js 26. Browser assets prepared with Node.js 26 are
  byte-identical to those from Node.js 22. Release evidence recorded on Node.js 22 still verifies
  (`scripts/lib/node-toolchain.mjs`, `browser-toolchain.cjs`, `vsix-toolchain.cjs`,
  `CONTRIBUTING.md`).
