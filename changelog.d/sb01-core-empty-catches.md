### Changed

- **SKIP_ERROR reports the rows it drops.** A load into a temp table with `SKIP_ERROR` used to drop
  rows that violate a NOT NULL, CHECK, UNIQUE, foreign-key or `INT(N,±)` constraint without a trace.
  Each batch now logs one warning with the number of dropped rows and the first reason
  (`DataSources.cs`).
- **Fewer silently swallowed errors in the engine core.** Editor completions log a failed
  suggestion source at debug level, hosted sign-in and pipeline errors fall back to the HTTP status
  only for unreadable or non-JSON bodies, and an unreadable formatter config falls back to the
  defaults only for read and JSON errors. Unexpected exceptions in these paths now surface instead
  of being hidden (`LanguageService.cs`, `HostedClientSessionService.cs`, `HostedPipelineClient.cs`,
  `SqlFormatter.cs`, and `TypeConverter.cs`). Kept best-effort catches are listed with their reasons
  in `.slopwatch/kept-findings.md`.
