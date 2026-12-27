### Security

- `COMPRESS`, `MOVE`, `RENAME` and `DELETE DIRECTORY`, and `COMPRESS FILE` with a folder, now also check what is inside the folder. They fail and change nothing if it contains ETL-SQL's own files, such as keys and settings, or a path that an administrator blocked. A ZIP archive no longer follows a link to a place that the script can't read.
