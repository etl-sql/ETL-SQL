### Internal

- **Dead-code reports and first removal batch (HY09).** Three reports now list unused code, each
  with a baseline in `build/analyzers/` and a `--check` mode for the coming hygiene gate (HY10):
  `scripts/Measure-DeadCode.mjs` (Roslyn IDE0051, IDE0052 and CA1812, loaded only when a build sets
  `ReportDeadCode=true`), `scripts/Measure-InspectCode.mjs` (JetBrains InspectCode, for public
  members and types nothing uses) and `scripts/Measure-Knip.mjs` (knip, pinned in `scripts/knip/`,
  for the VS Code extension and its results webview). InspectCode is proprietary, so it is approved
  for development use only: it is never committed or pinned, and the script installs it into a
  per-user cache outside the repository when run. The first batch removes every unused
  private method, constant and field the Roslyn report found in `src/` (IDE0051) plus the never-read
  fields below (29 files, 621 lines), among them
  `HtmlSanitizer`'s own allowlists and patterns, stale copies since validation moved to
  `ConstrainedHtmlPolicy`; unused terminal and SVG renderer helpers; and stored copies of FTP
  credentials, the SFTP timeout and the orchestrator API key that were never read (each value is
  applied directly where it is received). Two tests that read removed members by reflection now
  check the live code, and a test of session-state compression helpers unused since April is
  removed.
