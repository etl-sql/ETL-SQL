# PUBLISH
Publishes either a versioned Orchestrator bundle or a portable dataset export.

## Syntax
```sql
PUBLISH BUNDLE 'bundle-name'
FROM 'C:\ETL\bundle-folder'
ENTRY 'main.etlsql'
WITH (PASSWORD = 'publish-password', ENCRYPT = MACHINE, OWNER_GROUP = 'Finance');

PUBLISH DATASET &sales_imported
FROM 'C:\Transfer\sales.parquet'
INTO '/Finance/Imported'
ACCESS PRIVATE
ENCRYPT = PASSWORD
PASSWORD = 'transport-secret';

PUBLISH DATASET &sales_imported
FROM 'C:\Transfer\sales.parquet'
INTO '/Finance/Imported'
ACCESS PUBLIC
ENCRYPT = KEYFILE
KEYFILE = 'C:\Transfer\keys\dataset_transport';
```

## Notes
- Directory sources include every `.etlsql` and `.rptsql` file under the source directory.
- Single-file sources include the entry file and literal relative `RUN SCRIPT 'child.etlsql'` dependencies recursively.
- Dynamic `RUN SCRIPT @path` dependencies cannot be published; use live file mode.
- If content is unchanged from the latest version, the existing version is reused. That includes scripts with encrypted values.
- Published copies remove `USE PASSWORD` statements after secrets are re-encrypted for the Orchestrator lockbox.
- Plaintext credentials of connections and protected variables are encrypted in the published copy, whatever
  `NO_SAVE_SENSITIVE`, `NO_SAVE_CONNECTION`, `ALLOW_PLAINTEXT_SECRETS` or `ENCRYPT = OFF` say. The source file stays as it is.
- Plaintext credentials in other statements stay in the published copy, and publishing shows a warning. Use `SECRET:`
  references for them.
- Published bundles are always encrypted with the key of the Orchestrator (`ENCRYPT = MACHINE`, the default). To use your own
  key file, set `ETLSQL_MACHINE_KEY_FILE` on the Orchestrator host. Orchestrators that share a database need the same file.
- A bundle has an owner. Only the owner, someone with the `MANAGE` right and administrators can publish a new version.
  You also need the role to publish at all.
- `OWNER_GROUP` makes a group you belong to the owner of a new bundle. Then every member can publish, and the bundle
  still has an owner when a person leaves. Without it, you own the bundle yourself. For an existing bundle, `OWNER_GROUP`
  must name its current owner; only an administrator can change it.
- An Orchestrator with only an API key has no users and no owners. There, the key can publish everything.
- Run published scripts with `RUN SCRIPT 'orch://bundle-name@version/main.etlsql';`.
- `PUBLISH DATASET` is portal-only. The destination folder must exist and the caller must have folder
  `Manage`; the dataset name must be globally unique.
- The source export is decrypted once with its transport credential, then re-encrypted with the portal
  at-rest key. The published copy is not movable, so retain the original export.
- Failed publication removes its allocated row and partial files. Transport credentials are never persisted.

References:
- [Orchestrator Jobs](README.md)
