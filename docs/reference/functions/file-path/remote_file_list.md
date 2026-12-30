# REMOTE_FILE_LIST

Returns a table of files on a remote connection (SFTP, FTP, or Azure Blob).

## Syntax

```sql
REMOTE_FILE_LIST(connection_name)
REMOTE_FILE_LIST(connection_name, path)
REMOTE_FILE_LIST(connection_name, path, recursive)
```

## Parameters

- **connection_name** - Name of an SFTP, FTP, S3, Azure Blob, or SharePoint connection.
- **path** - Optional remote directory path to list. Defaults to the connection root.
- **recursive** - Optional boolean (`TRUE`/`FALSE`, `'ON'`/`'OFF'`, `1`/`0`, default `FALSE`). When enabled, traverses subdirectories up to the configured limit (default `5`). `SET ALLOW_RECURSIVE_LAYERS` can lower this limit for remote paths. Traversal stops with an error if the tree is deeper and skips symlinked folders.

## Returns

The leaf name is `file_name`, as in local listings. The provider supplies `full_path`, which can include a remote directory or object prefix. The columns in order are `file_name`, `full_path`, `size`, `last_modified`, `is_directory`, `creation_time`, `permissions`, `owner`, and `is_symlink`.

### Connector Metadata Matrix

| Connector | `creation_time` | `permissions` | `owner` | `is_symlink` |
| :--- | :--- | :--- | :--- | :--- |
| `SFTP` | `NULL` (SFTP v3 has no birth time) | POSIX mode string (e.g. `rwxr-x---`) | Numeric UID string | `TRUE` / `FALSE` |
| `FTP` | Server `MLSD` `create` fact when reported, else `NULL` | POSIX mode string when reported, else `NULL` | Raw owner when reported, else `NULL` | `TRUE` / `FALSE` |
| `S3` | `NULL` | `NULL` | Bucket owner display name or ID when returned, else `NULL` | `NULL` |
| `AZURE_BLOB` | Blob `CreatedOn` timestamp | `NULL` | `NULL` | `NULL` |
| `SHAREPOINT` | `TimeCreated` timestamp when returned, else `NULL` | `NULL` | `NULL` | `NULL` |

## Null Behavior

Returns no rows when `path` is `NULL` or the remote directory cannot be listed.

## Examples

```sql
CREATE CONNECTION sftp_src AS SFTP(HOST='files.partner.com', USER='etl', KEYFILE='C:\keys\sftp.pem');

SELECT file_name, size, last_modified
INTO #remote_files
FROM REMOTE_FILE_LIST(sftp_src, '/var/ftp/incoming/')
WHERE file_name LIKE '%.csv' AND last_modified > DATEADD(DAY, -1, GETDATE());
```

## References

- [Functions](../README.md)
- [Administration Guide](../../../administration/platform/README.md)
- [FILE_LIST](file_list.md)
