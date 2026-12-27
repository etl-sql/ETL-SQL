### Changed

- **Breaking:** `TRANSFORM ... USING SCD2` keeps the column types of an existing target. It used to take those of the snapshot, so a narrower one shortened every stored value for good. A snapshot value that does not fit is now an error that names the column. (#567)
- **Breaking:** SCD2 refuses an `EFFECTIVE_DATE` before the latest date in the history of a changed key. It used to write versions that end before they start or overlap. A time in `EFFECTIVE_DATE` is kept, or refused for `DATE` columns. It used to be dropped. (#568)
- **Breaking:** SCD2 refuses a target with more than one current row for a key. Each load used to add a version for every one of them. (#569)

### Fixed

- SCD2 writes to the target's columns by their real names, so a PostgreSQL table that was created with unquoted names works with the default options. (#588)
