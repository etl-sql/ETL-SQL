### Changed

- **The Portal logs a job whose quality rules it could not read.** The Data Quality "all rules"
  view skips a job whose script cannot be read or analyzed. That job's rules used to disappear
  without a trace; the Portal now logs a warning naming the job (`DataQualityController.cs`). Kept
  best-effort catches are listed in `.slopwatch/kept-findings.md`.
