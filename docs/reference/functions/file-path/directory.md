# DIRECTORY

Returns directory contents as rows. `DIRECTORY` is an alias for [`FILE_LIST`](file_list.md).

## Syntax

```sql
DIRECTORY(path [, recursive])
```

## Parameters

- **path** - Directory path to list. Relative paths are resolved through the execution context.
- **recursive** - Optional boolean flag that includes nested files when enabled.

## Returns

Returns a table with one row per file. The columns in order are `file_name`, `path`, `extension`, `size`, `last_modified`, `is_read_only`, `creation_time`, `relative_path`, `is_hidden`.

See the [DIRECTORY listing schema](../../connectors/services/directory.md#result-set-schema) for types and legacy aliases. The result matches both local listing functions and named directory connections.

## Null Behavior

Returns no rows when `path` is `NULL`.

## Security Notes

- Directory access is subject to ETL-SQL path boundary checks.
- Do not point examples or scripts at drive roots or system directories.
- Recursive listing is subject to configured recursion and file-operation limits.

## Schema Validation Note

The linter treats table-valued functions (`DIRECTORY`, `FILE_LIST`, `REMOTE_FILE_LIST`) as opaque scopes rather than inferring their output columns statically. Qualified references to ordinary tables in a mixed query still receive missing-column diagnostics, while unqualified column names in a mixed query with a table-valued function are indeterminate and do not produce warnings.

## Examples

```sql
SELECT *
FROM DIRECTORY('inbound');
```

```sql
SELECT relative_path, size
FROM DIRECTORY('inbound', TRUE)
WHERE path LIKE '%.csv';
```

## References

- [Functions](../README.md)
- [FILE_LIST](file_list.md)
- [DIRECTORY_EXISTS](directory_exists.md)
