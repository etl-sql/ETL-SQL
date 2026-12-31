# DIRECTORY

Treats a local or UNC filesystem folder as a data source for file-management operations (`COPY FILE`,
`DELETE FILE`, etc.) and directory listing via `SELECT`.

## Options

| Option | Description | Mandatory |
| :--- | :--- | :---: |
| `PATH` | Directory path (absolute or relative; see [Path resolution](#path-resolution)) | Yes (structured) |
| `CREATE` | `ON`/`OFF` — create the directory if it doesn't exist (default: `ON`). With `OFF`, reading a missing directory is an error | No |
| `SUBFOLDERS` | `ON` includes files at every nested level. `OFF` (default) lists only the named directory. | No |

Recursive listings skip symbolic links and junctions and respect the session's depth and file-operation limits. Without `SUBFOLDERS`, a named connection also lists links to files. `DIRECTORY()` and `FILE_LIST()` always skip links.

## Result-set schema

The connector, [DIRECTORY()](../../functions/file-path/directory.md) and [FILE_LIST()](../../functions/file-path/file_list.md) return one row per file. `SELECT *` returns these columns in order.

- **file_name** (STRING) — Filename including its extension.
- **path** (STRING) — Absolute path to the file.
- **extension** (STRING) — Extension including the leading dot, or an empty string.
- **size** (DECIMAL) — File size in bytes.
- **last_modified** (DATETIME) — Last write time in local time.
- **is_read_only** (BIT) — Whether the file has the read-only attribute.
- **creation_time** (DATETIME) — Creation time reported by the filesystem in local time.
- **relative_path** (STRING) — Path from the listed directory using the host's path separator. For a top-level file this equals `file_name`.
- **is_hidden** (BIT) — Whether the filesystem reports the file itself as hidden. Hidden files are included.

Existing queries can still reference `Name` or `FileName` for `file_name`, `LastModified` for `last_modified`, `IsReadOnly` for `is_read_only` and `CreationTime` for `creation_time`. These aliases do not add wildcard columns.

Starting in v0.24.0, wildcard results have nine columns. Use explicit column lists for positional inserts and fixed exports. After a wildcard passes through a CTE, subquery or temporary table, use the published names such as `file_name`. In a `FOREACH` loop, use the published names too. The old names work there only if the loop reads all columns of the listing itself or of a temporary table made with `SELECT * INTO`. Use `file_name AS Name` in the original query if a downstream consumer requires the old header.

## Authentication

Directory connector uses host process file system permissions.

## Examples

```sql
CREATE CONNECTION data_dir AS DIRECTORY(PATH = 'Incoming', CREATE = OFF, SUBFOLDERS = ON);

-- Keep the folder structure and exclude hidden files.
SELECT relative_path, size, last_modified
FROM data_dir
WHERE is_hidden = FALSE;
```

## Path resolution

`DIRECTORY` resolves `PATH` through `context.ResolvePath()` and validates it against the engine path policy:

- **Explicit absolute paths** — normalized and validated directly.
- **Script-relative paths** — when running a saved script (CLI `run <script>` or VS Code F5 on a saved file), relative paths resolve against the script's directory.
- **Working-directory-relative paths** — when no filesystem script path is active (unsaved inline buffers, REPL sessions, or bundle URIs), relative paths resolve against the process working directory.
- **Nested script execution (`RUN SCRIPT`)** — while a child script executes, relative paths resolve against the child script's directory; the parent script's directory is restored when the child finishes.

## Troubleshooting

- **Access Denied**: Ensure process identity has read/write permissions on the target directory.
- **Path Resolution**: Verify whether the script is running from a saved file (script-relative) or an inline/REPL buffer (working-directory-relative).

## References

- [Service Connectors](README.md)
- [Connectors](../README.md)
- [DIRECTORY operations](../../file-operations/directory.md)
