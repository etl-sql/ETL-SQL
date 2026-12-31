# USE
Applies session-level settings: encryption passwords or named sets.

## USE PASSWORD
Sets the active encryption/decryption password for the session. Required before accessing `SENSITIVE` or `ENCRYPTED` variables and `ENC:` connection credentials.
```sql
USE PASSWORD = 'my-secret-passphrase';
USE PASSWORD PROMPT;
USE PASSWORD @scriptPassword;  -- a protected variable
```

Each script has its own password. A script started with `RUN SCRIPT` or `EXECUTE` does not get its caller's password, and its own `USE PASSWORD` does not change the caller's. To hand one over, pass it to a protected parameter:
```sql
-- child.etlsql
DECLARE @scriptPassword STRING PASSWORD INPUT;
USE PASSWORD @scriptPassword;
```
`ETL_SQL_MASTER_PASSWORD` belongs to the host and opens every script of the run.

## USE SETS
Activates a named environment set (defined with CREATE SETS or loaded from a .sets file). Variables in the set become available as `!SetName` references.
```sql
USE SETS !Production;
```

## Notes
- `USE PASSWORD` must appear before any statement that reads an `ENC:` value or a SENSITIVE/ENCRYPTED variable.
- `USE PASSWORD = 'literal'` is for initial authoring convenience or migration only, never for durable storage. When `ALLOW_PLAINTEXT_SECRETS` is `OFF` (the default), saving in VS Code, the ETL-SQL TUI Editor, or ETL-SQL Studio automatically rewrites `USE PASSWORD = '...'` to `USE PASSWORD PROMPT;` and encrypts plaintext connection secrets (`ENC:...`) using that password, clearing editor undo history so `Ctrl+Z` does not restore plaintext. VS Code keeps its undo history, so there `Ctrl+Z` can bring the plaintext back into the editor; the next save encrypts it again.
- Running an unsealed file-backed script directly via CLI or engine also seals and rewrites plaintext connection credentials (`ENC:...`) on disk before execution, rewriting literal `USE PASSWORD = '...'` to `USE PASSWORD PROMPT;` unless `SET ALLOW_PLAINTEXT_SECRETS = ON`. Sealing encrypts credentials (connection strings, credential-named options such as `PASSWORD`/`API_KEY`/`CLIENT_SECRET`, URLs with `user:password@`, and opaque non-file-path tokens); it leaves file and directory paths of file connectors readable, never touches text inside string literals, and keeps the file's encoding. If a file-backed script holds unsealed connection credentials or protected `DECLARE` literals and no password is available (unattended CLI, Orchestrator job, read-only sandbox, or report host), execution stops before the first statement unless `Engine:AllowPlaintextSecrets`, `NO_SAVE_SENSITIVE`, `NO_SAVE_CONNECTION`, or per-connection `ENCRYPT=OFF` applies. All of these leave the plaintext in the file. Unsaved inline runs never seal or prompt. To run a sealed script unattended, set `ETL_SQL_MASTER_PASSWORD`.
- `USE PASSWORD PROMPT;` is the interactive sealed form; the password is prompted at runtime and never stored on disk.
- For headless or production jobs, provide the key with `--pass` / `ETL_SQL_MASTER_PASSWORD`, or read credentials from a secret store (`SECRET:...` / vault) instead of hardcoding `USE PASSWORD` literals. Orchestrator jobs do not inherit `ETL_SQL_MASTER_PASSWORD` from the service; publish the script as a bundle or use secret references there (see [Orchestrator configuration](../../administration/platform/config/orchestrator-configuration.md#what-a-spawned-job-inherits)).
- `SET ALLOW_PLAINTEXT_SECRETS = ON` is an unsafe local-development escape hatch that leaves literal `USE PASSWORD = '...'` on disk (with warnings and subject to governance policy) instead of rewriting it to `USE PASSWORD PROMPT;`, while connection credentials still encrypt (`ENC:...`). It does not silence security or lint checks.
- Published Orchestrator bundles remove `USE PASSWORD` statements from the stored copy after secrets are re-encrypted for the lockbox.
- `USE SETS !name` replaces any previously active set of the same name.
- Sets can be created inline with `CREATE SETS` or loaded from external `.sets` files.
- See: [CREATE SETS](create-sets.md), ENCRYPT, DECLARE

References:
- [Variables and Parameters](README.md)
