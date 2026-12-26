# FILE_LIST

Returns a table of files in a local directory matching optional criteria.

## Syntax

```sql
FILE_LIST(path)
FILE_LIST(path, recursive)
```

## Parameters

- **path** - Directory path to list.
- **recursive** - Optional flag (`TRUE`, `ON`, or `1`). When enabled, includes subdirectories recursively. Defaults to `FALSE`.

## Returns

Returns a table with one row per file. The columns in order are `file_name`, `path`, `extension`, `size`, `last_modified`, `is_read_only`, `creation_time`, `relative_path`, `is_hidden`.

See the [DIRECTORY listing schema](../../connectors/services/directory.md#result-set-schema) for types and legacy aliases. The result matches both local listing functions and named directory connections.

## Null Behavior

Returns no rows when `path` is `NULL` or the directory cannot be listed.

## Remarks

- `path` must pass the engine path-resolution guardrails.
- Symbolic links and directory junctions are skipped during enumeration and recursion so traversal never leaves the authorized root.
- Each enumerated file counts toward the script's file-operation limit (`SET ALLOW_FILE_OPERATIONS`), and recursive traversal defaults to five levels. Raising the limit with [SET ALLOW_RECURSIVE_LAYERS](../../set-commands/set-allow-recursive-layers.md) requires approved safe zones for the script and directory.
- Use `WHERE extension = '.csv'` to filter by file type.
- Static schema validation treats `FILE_LIST` as an opaque scope: qualified columns on joined physical tables are still validated, while unqualified columns in mixed queries with `FILE_LIST` are indeterminate and do not warn.

## Examples

```sql
SELECT file_name, size, last_modified
INTO #incoming
FROM FILE_LIST('C:\Data\Incoming\')
WHERE extension = '.csv'
ORDER BY last_modified DESC;
```

```sql
SELECT *
FROM FILE_LIST('C:\Reports\', TRUE)
WHERE size > 1048576;
```

## References

- [Functions](../README.md)
- [Administration Guide](../../../administration/platform/README.md)
- [REMOTE_FILE_LIST](remote_file_list.md)
- [FILE_EXISTS](file_exists.md)
