### Changed

- **Breaking: `ENCRYPTED` is the one protected variable type; `SECRET` and `SENSITIVE` are
  aliases.** All three, and the `PASSWORD` modifier, now behave the same. A protected literal is
  encrypted to `ENC:` with the script password when the script is saved or first run, as the
  original `ENCRYPTED` design said; it used to stay plaintext. `DECLARE` and `SET` decrypt an
  `ENC:` value when they assign it, so comparisons and string building see the real value instead
  of ciphertext. Values are masked on display and cleared when the session ends
  (`SecurityService.cs`, `DeclareStatementHandler.cs`, `SetVariableStatementHandler.cs`,
  `ProtectedVariableContractTests`; see `BREAKING_CHANGES.md`).

### Fixed

- **A `RUN SCRIPT` child no longer clears the caller's `SECRET` variables.** End-of-run clearing ran
  at the end of every `Evaluate` call, including the one a child script makes, and cleared every
  scope. It also cleared a `SECRET` after each REPL cell. Clearing now happens once, when the
  session is disposed (`Evaluator.cs`, `VariableScopeManager.cs`).
- **`SET NO_SAVE_SENSITIVE ON` scrubs every protected declaration.** `SECRET` was scrubbed only
  because `SECRET = '...'` also looked like a connection option, and a modifier before `=`
  (`SENSITIVE REQUIRED = '...'`) stopped the scrub (`SecurityService.cs`).
- **A protected `OUTPUT` from `RUN SCRIPT` stays protected in the caller**, through an explicit
  `WITH (... OUTPUT)` mapping or an implicit OUTPUT. An existing caller variable is upgraded and keeps
  its type; one the child creates takes the child's type (`RunScriptStatementHandler.cs`,
  `VariableScopeManager.MarkProtected`).
- **Breaking: a first run that cannot seal a protected literal stops** before its first statement
  when no script password is available, instead of running with the plaintext still on disk.
  `Engine:AllowPlaintextSecrets` and `NO_SAVE_SENSITIVE` still opt out (`Evaluator.cs`,
  `SecurityService.ProtectedDeclarationsNeedSealing`).
- **VS Code seals protected declarations on save**: every protected form (`ENCRYPTED`, `SECRET`,
  `SENSITIVE`, `PASSWORD`, modifiers, lower case, double quotes) asks for the script password, and a
  literal `USE PASSWORD` is used without asking. Sealed values, `SECRET:`/`SHARED:` references,
  `${...}` templates, `<secret>` placeholders and comments do not ask. The engine and the extension
  read the same case list (`tests/fixtures/protected-declaration-save-cases.json`, `savePolicy.ts`).
- **Commented-out protected declarations are left alone** on save and first run (`SecurityService.cs`).
- **`enc:` is recognized in any case** when deciding whether a value is sealed (`CryptoUtils.IsEncrypted`).
- **`CredentialLeakRule` keeps warning after a protected variable is reassigned** by `SET`.

### Security

- **Statement text in diagnostics masks protected values.** `eng.profile`, the CLI `--json` and
  `--perf` output, the REPL and TUI performance views and clipboard, and the verbose log show
  `'********'` for the value of a protected `DECLARE`, a `SET` to a protected variable, and `USE
  PASSWORD`. They used to carry the literal, so a first run without a password leaked it
  (`StatementDiagnosticFormatter.cs`, `ExecutionMetricsReporter.cs`, `Evaluator.cs`).

- **Session checkpoints encrypt protected variable values when no key-material provider is
  configured**, with the machine/user protection the connections table already used. They were
  stored as plain JSON in `metadata.db` (`SqliteSessionMetadataStore.cs`,
  `SqliteSessionMetadataStoreTests.CheckpointWithoutKeyProvider_ProtectsProtectedVariableValues`).
