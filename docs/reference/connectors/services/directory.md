# DIRECTORY

Treats a local or UNC filesystem folder as a data source for file-management operations (`COPY FILE`,
`DELETE FILE`, etc.) and directory listing via `SELECT`.

## Options

| Option | Description | Mandatory |
| :--- | :--- | :---: |
| `PATH` | Directory path (absolute or relative; see [Path resolution](#path-resolution)) | Yes (structured) |
| `CREATE` | `ON`/`OFF` — create the directory if it doesn't exist (default: `ON`) | No |
| `SUBFOLDERS` | `ON` includes files at every nested level. `OFF` (default) lists only the named directory. | No |

Recursive listings skip symbolic links and junctions and respect the session's depth and file-operation limits.

## Result-set schema

Querying a `DIRECTORY` connection via `SELECT` returns:

- `FileName` (STRING) — filename with extension.
- `Path` (STRING) — absolute path to the file.
- `Extension` (STRING) — file extension (including dot).
- `Size` (DECIMAL) — file size in bytes.
- `LastModified` (DATETIME) — last write time.
- `IsReadOnly` (BIT) — `TRUE` if the file is read-only.
- `CreationTime` (DATETIME) — time the file was created.

You can also select `Name` as an alias for `FileName`. `SELECT *` keeps the seven columns above.

## Authentication

Directory connector uses host process file system permissions.

## Examples

```sql
CREATE CONNECTION data_dir AS DIRECTORY(PATH = 'Incoming', CREATE = OFF, SUBFOLDERS = ON);

-- Include the full path to distinguish files with the same name.
SELECT Name, Path, Size, LastModified FROM data_dir;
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
