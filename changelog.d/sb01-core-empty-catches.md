### Changed

- **SKIP_ERROR reports the rows it drops.** A load into a temp table with `SKIP_ERROR` used to drop
  rows that violate a NOT NULL, CHECK, UNIQUE, foreign-key or `INT(N,±)` constraint without a trace.
  Each batch now logs one warning with the number of dropped rows and the first reason
  (`DataSources.cs`). The warning names the rule and column, never the dropped row's values.
- **An encrypted setting that cannot be decrypted stops startup.** A Portal or Orchestrator setting
  stored as `ENC:...` that this machine's key cannot decrypt used to be passed on as the literal
  ciphertext, so it failed later as a wrong password or connection string. Startup now fails with
  the setting's name (never its value); encrypt it again on this machine or replace it
  (`ConfigurationExtensions.cs`).
- **HELP SNIPPETS lists user snippet files it could not load**, with the reason: unreadable, or no
  snippet front matter (`SnippetLibrary.cs` and `HelpStatementHandler.cs`).
- **Fewer silently swallowed errors in the engine core.** Editor completions log a failed
  suggestion source at debug level, hosted sign-in and pipeline errors fall back to the HTTP status
  only for unreadable or non-JSON bodies, and an unreadable formatter config falls back to the
  defaults only for read and JSON errors. Unexpected exceptions in these paths now surface instead
  of being hidden (`LanguageService.cs`, `HostedClientSessionService.cs`, `HostedPipelineClient.cs`,
  `SqlFormatter.cs`, and `TypeConverter.cs`). Kept best-effort catches are listed with their reasons
  in `.slopwatch/kept-findings.md`.
