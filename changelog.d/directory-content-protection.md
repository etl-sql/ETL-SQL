### Security

- **Breaking:** `COMPRESS`, `MOVE`, `RENAME` and `DELETE DIRECTORY`, and `COMPRESS FILE` with a folder, now check the contents of the folder too: protected places, paths that an administrator blocked and, if the statement changes the folder, the rules for writing. If one refuses something in it, they fail and change nothing. The built-in list of refused file types does not apply to the contents. For example, `MOVE`, `RENAME` and `DELETE DIRECTORY` refuse a folder that contains scripts, such as `.etlsql`, `.sql` or `.py` files.
- `COPY DIRECTORY` and `DELETE DIRECTORY_CONTENTS` check the whole folder before the first change. Before, a refused file deep in the folder could leave half a copy, overwritten files or a partly emptied folder.
- File types that an administrator blocked with `Security:AdditionalBlockedExtensions` are now also refused inside such a folder.
