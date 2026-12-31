# SET NO_SAVE_SENSITIVE
Controls whether secrets in saved source are scrubbed to `<secret>` placeholders instead of being encrypted (`ENC:...`). Intended for template or shareable scripts where credentials should not stay on disk even in encrypted form.

## Syntax
```text
SET NO_SAVE_SENSITIVE [=] ON|OFF;
```

## Parameters
- **ON** — Replace credential options (`PASSWORD`, `PWD`, `API_KEY`, `APIKEY`, `TOKEN`, `ACCESS_TOKEN`, `SECRET`, `CLIENT_SECRET`, `PASSPHRASE`, `PRIVATE_KEY`), in each `CREATE CONNECTION` target the URL userinfo password (`postgres://u:<secret>@host`), every connection-string key that names a credential (`Password`, `Pwd`, `AccountKey`, `SharedAccessSignature`, `Client Secret`, `Access Token`, …), and the whole value of a connector that takes no file path (an opaque token), and the literal of every protected `DECLARE` (`ENCRYPTED`, `SECRET`, `SENSITIVE`, or the `PASSWORD` modifier, with or without `INPUT`/`REQUIRED` before `=`) with `<secret>` placeholders on save (without encrypting or prompting for a save password), and rewrite literal `USE PASSWORD = '...'` to `USE PASSWORD PROMPT;`. Overrides `SET ALLOW_PLAINTEXT_SECRETS = ON`.
- **OFF** — Encrypt connection credentials and protected `DECLARE` literals (`ENC:...`) using the script/master password on save and first-run execution (default). Literal `USE PASSWORD = '...'` is rewritten to `USE PASSWORD PROMPT;` unless `SET ALLOW_PLAINTEXT_SECRETS = ON`.

## Example
```sql
-- Strip sensitive values to placeholders on save for sharing
SET NO_SAVE_SENSITIVE = ON;

DECLARE @api_token SENSITIVE = 'tok-live-123';
CREATE CONNECTION SalesDB AS MSSQL('Server=prod-sql;Database=Sales;Password=db-pass;', API_KEY='key-123');
-- On save:
--   DECLARE @api_token SENSITIVE = '<secret>';
--   CREATE CONNECTION SalesDB AS MSSQL('Server=prod-sql;Database=Sales;Password=<secret>;', API_KEY='<secret>');
```

## Notes
- Only saving in an editor writes placeholders: VS Code, ETL-SQL Studio, the Portal or the TUI editor. A run never does, so the script keeps working. With a script password, the run encrypts the plaintext credentials of connections and protected variables (`ENC:...`), except with `ENCRYPT=OFF`. What a save would replace stays in the file, and the run shows a warning that names it: plaintext or encrypted credentials. A job that the Orchestrator runs from its own copy shows none.
- To keep them out of the file altogether, use a `SHARED:` connection or `SECRET:` references.
- `SET NO_SAVE_CONNECTION = ON` is a superset that also replaces connection hosts, databases, usernames, and all `CREATE CONNECTION` options with placeholders.
- Corresponding `appsettings.json` key: `Engine:NoSaveSensitive`.
- See also: `SET NO_SAVE_CONNECTION`, `SET CONNECTION_ENCRYPTION`, `SET ALLOW_PLAINTEXT_SECRETS`.
- Default: OFF.

## References
- [SET Commands](README.md)
