### Security

- Unattended file-backed runs now fail closed for plaintext connection credentials under the same
  rule as protected `DECLARE` literals, including Orchestrator temporary job files, read-only
  sandbox files, CLI runs with redirected stdin, and report/dashboard hosts. `SECRET:`/`SHARED:`/
  `ENC:` references, runtime values, `Engine:AllowPlaintextSecrets`, `NO_SAVE_SENSITIVE`,
  `NO_SAVE_CONNECTION`, and per-connection `ENCRYPT=OFF` continue to work, and unsaved inline runs
  never seal or prompt (`Evaluator.cs`, `SecurityService.cs`, `ProcessJobExecutor.cs`).
- Server and report hosts (`Portal`, `ReportPlayer`, `Orchestrator.Service`, `WorkstationEditor`,
  `DashboardService`, `ReportBuilder.CLI`) now register `NonInteractivePasswordPromptProvider` and
  disable interactive console prompt fallback so requests never block waiting on stdin.
- Unified connection credential detection across `SecurityService.NeedsEncryption`,
  `SecurityService.EncryptConnectionCredentials` (all `SecretResolvableFields.CredentialKeys`
  options, multiple credential options per connection, opaque positional tokens, and
  `CREATE OR ALTER CONNECTION`), and VS Code `savePolicy.ts`, backed by the shared fixture
  `tests/fixtures/connection-credential-save-cases.json`.
