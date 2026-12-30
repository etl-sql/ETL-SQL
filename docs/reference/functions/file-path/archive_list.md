# ARCHIVE_LIST

Returns a table of entries inside a `.zip`, `.tar`, `.tar.gz` (`.tgz`), or `.gz` archive without extracting files to disk.

## Syntax

```sql
ARCHIVE_LIST(path)
```

## Parameters

- **path** — Local path to the archive file (`.zip`, `.tar`, `.tar.gz`, `.tgz`, or `.gz`).

## Returns

Returns a table with columns:

- **file_name** (`STRING`) — Entry file or directory name.
- **full_path** (`STRING`) — Normalized relative path inside the archive.
- **size** (`DECIMAL`) — Uncompressed entry size in bytes (`NULL` for `.gz` single-file streams).
- **compressed_size** (`DECIMAL`) — Compressed entry size in bytes (`NULL` for `.tar.gz` stream entries).
- **last_modified** (`DATETIME`) — Last modification timestamp of the entry.
- **is_directory** (`BOOLEAN`) — `TRUE` for directory entries, `FALSE` for files.

## Null Behavior

Returns an empty table when `path` is `NULL`. Throws an execution error if the archive file does not exist or cannot be read.

## Examples

```sql
SELECT file_name, full_path, size, compressed_size, is_directory
FROM ARCHIVE_LIST('C:\Inbound\vendor_drop.tar.gz')
WHERE is_directory = FALSE AND file_name LIKE '%.csv'
ORDER BY full_path;
```

## References

- [Functions](../README.md)
- [COMPRESS / DECOMPRESS FILE](../../file-operations/compress-file.md)
- [FILE_LIST](file_list.md)
- [Syntax Index](../../../syntax-index.md)
