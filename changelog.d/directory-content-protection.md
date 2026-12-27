### Security

- **Breaking:** `COMPRESS`, `MOVE`, `RENAME` and `DELETE DIRECTORY`, and `COMPRESS FILE` with a folder, now also check what is inside the folder. They fail and change nothing if it contains ETL-SQL's own files, such as keys and settings, a protected place such as `.ssh`, or a path that an administrator blocked. A ZIP archive no longer follows a link to a place that the script can't read.
- **Breaking:** `MOVE`, `RENAME` and `DELETE DIRECTORY` refuse a folder that contains scripts, such as `.etlsql`, `.sql` or `.py` files, as `DELETE FILE` and `DELETE DIRECTORY_CONTENTS` do. The same applies to files with a type that the organization's policy doesn't allow for writing.
