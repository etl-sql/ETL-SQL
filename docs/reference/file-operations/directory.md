# DIRECTORY Operations
Creates, copies, moves, renames, deletes, compresses and encrypts directories on the local or UNC file system. `CREATE`, `COPY`, `MOVE`, `RENAME` and `DELETE` also work on a remote file system with `AT <connection>`.

## Syntax
```sql
CREATE   DIRECTORY '<path>' [WITH (OVERWRITE = ON|OFF)] [AT <connection>];
DELETE   DIRECTORY [IF EXISTS] '<path>' [WITH (RECURSIVE = ON|OFF)] [AT <connection>];
DELETE   DIRECTORY CONTENTS '<path>' [WITH (RECURSIVE = ON|OFF)];
RENAME   DIRECTORY '<old_path>' TO '<new_name>' [WITH (OVERWRITE = ON|OFF)] [AT <connection>];
MOVE     DIRECTORY '<src_path>' TO '<dest_path>' [WITH (OVERWRITE = ON|OFF)] [AT <connection>];
COPY     DIRECTORY '<src_path>' TO '<dest_path>' [WITH (OVERWRITE = ON|OFF)] [AT <connection>];
COMPRESS DIRECTORY '<src_path>' TO '<dest.zip>' [WITH (OVERWRITE = ON|OFF)];
ENCRYPT  DIRECTORY '<src_path>' TO '<dest_path>' PASSWORD('<passphrase>') [WITH (OVERWRITE = ON|OFF)];
DECRYPT  DIRECTORY '<src_path>' TO '<dest_path>' PASSWORD('<passphrase>') [WITH (OVERWRITE = ON|OFF)];
```

## Clause order

- **CREATE DIRECTORY** — Put WITH before AT. The engine accepts OVERWRITE but does not use it to replace a directory or clear its contents. Existing local directories remain intact. Remote creation follows the connector.
- **COPY DIRECTORY and DELETE DIRECTORY** — The formatter puts WITH before AT. The parser also accepts AT before WITH.

## Local and remote paths
- **Without `AT`** — The path is local or UNC and needs no `CREATE CONNECTION`. A `DIRECTORY` connection name also works in place of a path. Relative paths resolve against the script's folder, and every path goes through the engine's path policy.
- **Protected content** — Scripts can't use ETL-SQL's own files, such as its keys and settings, a path that an administrator blocked, or a [protected place](../../../SECURITY.md#42-restricted-path-blocks). These rules also apply to everything in a local folder. The built-in list of refused file types applies to the contents only for `COPY DIRECTORY` and `DELETE DIRECTORY CONTENTS`. In the script's own folder and in approved folders, `.git`, `bin` and similar work folders are allowed. `MOVE`, `RENAME` and `DELETE DIRECTORY` also fail if it contains scripts (`.etlsql`, `.rptsql`, `.sql`, `.etls`, `.py`, `.js`, `.sh`, `.bat`, `.cmd`), because scripts can't change those, or a file type that your organization's policy doesn't allow for writing. All of them fail if it contains a file type that an administrator blocked with `Security:AdditionalBlockedExtensions`. `COPY`, `MOVE`, `RENAME`, `COMPRESS`, `DELETE DIRECTORY` and `DELETE DIRECTORY CONTENTS` check this first and change nothing if they are refused. The check runs just before the statement, so don't let others change the folder while it runs.
- **With `AT <connection>`** — The path is on an `SFTP`, `FTP`, `S3`, `AZURE_BLOB` or `SHAREPOINT` connection. `MOVE` and `RENAME` fail on a connector that can't rename directories. `COMPRESS`, `ENCRYPT` and `DECRYPT` are local only.

## Deleting directories
- **`DELETE DIRECTORY`** — Fails if the directory isn't empty, on local and remote paths. An empty subdirectory counts as content.
- **`WITH (RECURSIVE = ON)`** — Deletes the directory **and everything in it**. With `AT <connection>`, the delete stops with an error on a tree deeper than the nesting limit (`Security:MaxRecursiveNestingDepth`, default `5`).
- **`DELETE DIRECTORY CONTENTS`** — Deletes the files in a local directory and keeps the directory itself. If the directory has subdirectories, the statement fails and deletes nothing, unless you add `WITH (RECURSIVE = ON)`. It doesn't take `AT`.
- **`IF EXISTS`** — Logs that the directory is missing and continues. Without it, a missing local directory is skipped with no message, and a missing remote directory depends on the connector.

> [!WARNING]
> `OVERWRITE` is `ON` by default. A local `MOVE` or `RENAME` onto an existing directory deletes that directory first. Add `WITH (OVERWRITE = OFF)` to fail instead.

The compatibility spelling `DELETE DIRECTORY_CONTENTS` also keeps the parent directory.

## Preview with WHAT_IF
Under [`SET WHAT_IF ON`](../set-commands/set-what-if.md), every directory statement logs what it would do and changes nothing. A local delete that would be refused fails in the preview too. The preview names the directory, not the files inside it.

## Examples
```sql
-- Preview a cleanup before running it
SET WHAT_IF ON;
DELETE DIRECTORY IF EXISTS 'C:\exports\2024\q3' WITH (RECURSIVE = ON);
SET WHAT_IF OFF;
```

```sql
-- Preview clearing temporary files while keeping the directory
SET WHAT_IF ON;
DELETE DIRECTORY CONTENTS 'C:\exports\temp' WITH (RECURSIVE = ON);

-- Archive last quarter's exports, then remove them
COMPRESS DIRECTORY 'C:\exports\2024\q3' TO 'C:\archives\2024_q3.zip';
DELETE DIRECTORY 'C:\exports\2024\q3' WITH (RECURSIVE = ON);

-- Rotate to a dated folder
DECLARE @dest VARCHAR = 'C:\exports\' + FORMAT(GETDATE(), 'yyyy-MM-dd');
CREATE DIRECTORY @dest;
COPY DIRECTORY 'C:\exports\latest' TO @dest;
SET WHAT_IF OFF;
```

```sql
-- Remove a non-empty remote directory
CREATE CONNECTION partner AS SFTP(HOST='sftp.example.com', USER='etl', PASSWORD='SECRET:partner/sftp', HOST_KEY_FINGERPRINT='SHA256:replace-with-server-key');
DELETE DIRECTORY IF EXISTS '/outbound/2024-q3' AT partner WITH (RECURSIVE = ON);
```

## References
- [FILE Operations](file.md)
- [SYNC DIRECTORY](sync-directory.md)
- [SET WHAT_IF](../set-commands/set-what-if.md)
- [File Operations index](README.md)
