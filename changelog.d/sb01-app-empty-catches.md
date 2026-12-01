### Changed

- **Support bundles say which logs are missing.** A log file or directory the support bundle could
  not copy (locked or unreadable) used to be left out silently. It is now listed in
  `logs/SKIPPED.txt` with the error type (`SupportBundleBuilder.cs`).
- **`doctor` explains failed write checks.** The base, temp and log directory checks report the
  error type (for example, `UnauthorizedAccessException` or `IOException`) instead of "Denied" for
  every failure (`EngineRunner.cs`).
