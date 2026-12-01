### Internal

- **Scripts review (HY08).** Removed seven scripts nothing ran: `Compare-Benchmarks.ps1` and
  `compare-benchmarks.sh`, the one-time reporting baseline generators
  `Generate-ReportingCascadingSlicerBaselines.ps1` and `Generate-ReportingSemanticReadiness.ps1`,
  `test-packaged-browser-runtime.mjs` (no release step runs it), and `test-sdk-build.ps1`/`.sh`
  (the Native Packages workflow publishes the same single-file binaries for four platforms and
  launches the CLI). `scripts/README.md` now documents every remaining contributor tool, including
  five that had no entry.
