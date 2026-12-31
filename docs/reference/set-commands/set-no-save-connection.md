# SET NO_SAVE_CONNECTION
Controls whether `CREATE CONNECTION` targets and quoted option values are replaced with placeholders on save. Use for source-controlled templates where hosts, usernames, databases, and credentials should be injected later.

## Syntax
```text
SET NO_SAVE_CONNECTION [=] ON|OFF;
```

## Parameters
- **ON** — Superset of `NO_SAVE_SENSITIVE`: replace `CREATE CONNECTION` targets with `<connection>`, quoted connection options (`SERVER`, `HOST`, `DATABASE`, `USER`, `PASSWORD`, etc.) with `<placeholder>`, and `DECLARE ... SENSITIVE|ENCRYPTED` literals with `<secret>`, while rewriting literal `USE PASSWORD = '...'` to `USE PASSWORD PROMPT;`. Overrides `SET CONNECTION_ENCRYPTION` and `SET ALLOW_PLAINTEXT_SECRETS = ON`.
- **OFF** — Encrypt connection credentials (`ENC:...`) on save and on the first run (default), leaving non-secret connection properties unencrypted unless `CONNECTION_ENCRYPTION = ON`. Literal `USE PASSWORD = '...'` is rewritten to `USE PASSWORD PROMPT;` unless `SET ALLOW_PLAINTEXT_SECRETS = ON`.

## Example
```sql
-- Template-friendly saving for source control
SET NO_SAVE_CONNECTION = ON;

CREATE CONNECTION SalesDB AS MSSQL(SERVER='prod-server', DATABASE='Sales', USER='svc', PASSWORD='secret');
-- On save, connection targets and options become placeholders
```

## Notes
- Only saving in an editor writes placeholders: VS Code, ETL-SQL Studio, the Portal or the TUI editor. A run never does, so the script keeps working. With a script password, the run encrypts the plaintext credentials of connections and protected variables (`ENC:...`), except with `ENCRYPT=OFF`. What a save would replace stays in the file, and the run shows a warning that names it: plaintext credentials, encrypted credentials, server names or other connection details. A job that the Orchestrator runs from its own copy shows none.
- To keep them out of the file altogether, use a `SHARED:` connection or `SECRET:` references.
- Takes precedence over `SET CONNECTION_ENCRYPTION` when both are ON.
- While this is ON, lineage shows the connection's alias instead of its server and database, also for names captured earlier or restored from a saved session. If the connection has a [`LINEAGE_NAME`](../statements/ddl/lineage-name.md), lineage shows that.
- Lineage reports, exports and the history also leave out a BigQuery project in a table name. OpenLineage exports and the history leave out column formulas that contain a subquery or a name with more than two parts.
- A `LINEAGE_NAME` stays in the saved script, because it is meant to be seen.
- Corresponding `appsettings.json` key: `Engine:NoSaveConnection`.
- See also: `SET NO_SAVE_SENSITIVE`, `SET CONNECTION_ENCRYPTION`.
- Default: OFF.

## References
- [SET Commands](README.md)
