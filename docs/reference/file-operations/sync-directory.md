# SYNC DIRECTORY
Mirrors a source directory to a destination directory, doing fast file transfers based on modified
times and sizes.

## Syntax
```sql
SYNC DIRECTORY { '<source_dir>' | <directory_connection> } TO { '<destination_dir>' | <directory_connection> } [WITH(DELETE_EXTRA = ON|OFF, OVERWRITE = ON|OFF, RECURSIVE = ON|OFF)];
SYNC DIRECTORY '<local_dir>' TO '<remote_dir>' AT <connection> [WITH(DELETE_EXTRA = ON|OFF, OVERWRITE = ON|OFF, RECURSIVE = ON|OFF)];
SYNC DIRECTORY '<remote_dir>' AT <connection> TO '<local_dir>' [WITH(DELETE_EXTRA = ON|OFF, OVERWRITE = ON|OFF, RECURSIVE = ON|OFF)];
```

For a local sync, each side is a quoted path or the name of a [`DIRECTORY`](../connectors/services/directory.md)
connection, without quotes. With `AT`, one side is remote and the other is a local path. Syncing from one
remote connection to another isn't supported.

## Example
```sql
CREATE CONNECTION source_dir AS DIRECTORY('\\fileserver\exports');
CREATE CONNECTION backup_dir AS DIRECTORY('D:\Backups\Daily');

SYNC DIRECTORY source_dir TO backup_dir WITH (
  RECURSIVE    = ON,
  DELETE_EXTRA = OFF
);

-- Local to remote sync (SFTP, FTP, S3, AZURE_BLOB, SHAREPOINT)
SYNC DIRECTORY 'exports/' TO '/incoming/exports' AT sftp_conn WITH (
  RECURSIVE    = ON,
  DELETE_EXTRA = OFF
);

-- Remote to local sync
SYNC DIRECTORY '/incoming/exports' AT sftp_conn TO 'local_mirror/' WITH (
  RECURSIVE    = ON,
  DELETE_EXTRA = ON
);
```

Directory operations check planned local file paths before creating output, including in `WHAT_IF`. A rejected plan leaves the destination unchanged. An I/O failure during execution can still leave partial output.

## Options
| Option | Description | Default |
| :--- | :--- | :--- |
| `DELETE_EXTRA` | Delete files in the destination that do not exist in the source. | `OFF` |
| `OVERWRITE` | Overwrite modified/changed files. | `ON` |
| `RECURSIVE` | Traverse directories recursively. | `OFF` |

> [!WARNING]
> `DELETE_EXTRA = ON` removes destination files that are absent from the source. With
> `RECURSIVE = ON` on a local destination it also removes empty subdirectories. Confirm the direction of
> the sync before enabling it. Without `RECURSIVE`, only files at the top level are compared, copied or deleted.

## Preview with WHAT_IF
[`SET WHAT_IF ON`](../set-commands/set-what-if.md) copies and deletes nothing.

- **Remote sync** — Lists every file it would copy or delete, then the totals.
- **Local sync** — Logs only the source and destination. It doesn't list files, so check `DELETE_EXTRA`
  against a copy of the destination first.

```sql
SET WHAT_IF ON;
SYNC DIRECTORY 'exports/' TO '/incoming/exports' AT sftp_conn WITH (RECURSIVE = ON, DELETE_EXTRA = ON);
SET WHAT_IF OFF;
```

## Limits
- **Path policy** — Every local read, write and delete is checked against the engine's path and file-type
  policy. A target that resolves outside the destination directory is refused.
- **Nesting depth** — A recursive sync fails on a tree deeper than `Security:MaxRecursiveNestingDepth`
  (default `5`). For deeper local trees, [SET ALLOW_RECURSIVE_LAYERS](../set-commands/set-allow-recursive-layers.md) requires approved safe zones for both the script and the traversed path.

## References
- [Advanced File Operations](advanced-file-operations.md)
- [DIRECTORY Operations](directory.md)
- [File Operations index](README.md)
