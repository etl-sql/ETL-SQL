# PATH_DIRECTORY

Extracts the directory information portion of a path.

## Syntax

```sql
PATH_DIRECTORY(path)
```

## Parameters

- **path** - File or directory path.

## Returns

Returns the directory path. Returns an empty string when the path has no directory, as in `'input.csv'`.

## Null Behavior

Returns `NULL` when `path` is `NULL` or is a root, such as `C:\`.

## Examples

```sql
SELECT PATH_DIRECTORY('C:\Data\SubDir\input.csv') AS directory_path;
```

```sql
SELECT PATH_DIRECTORY(file_path) AS parent_directory
FROM #files;
```

## References

- [Functions](../README.md)
- [PATH_COMBINE](path_combine.md)
- [PATH_FILENAME](path_filename.md)
- [PATH_EXTENSION](path_extension.md)
