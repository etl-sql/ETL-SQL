### Changed

- `HELP CONNECTION` and editor completion list the `Allow` SSL mode for PostgreSQL and `Disabled` for MySQL. Both already worked. (#164)

### Fixed

- Corrected the documentation for relative file paths, script log locations, `--log`, `ASSERT JOB` row counts and UTF-8 byte order marks. (#164)
- Corrected the documented defaults for profiling, spill encryption, spill compression and hash partitions, and the `eng.profile` column names. (#179)
- The published grammar includes `DELETE DIRECTORY ... WITH (RECURSIVE = ...)` and `DECRYPT FILE ... TO DIRECTORY`, and lists only the options that each archive, encryption and native SQL statement accepts. (#190)
- The `DELETE DIRECTORY`, `DELETE FILE` and `SYNC DIRECTORY` pages explain what is deleted, remote paths, `IF EXISTS` and `SET WHAT_IF`. (#191)

### Internal

- The documentation audit checks links and anchors in the repository's root Markdown files. (#222)
