### Fixed
- **Dataset refresh during key rotation**: a dataset refreshed while its at-rest key was being rotated could lose the refreshed data or become unreadable. Every dataset write now creates a new file, and one catalog update switches readers to the new file and its key version together. This also holds when a process stops part way, and when several Portal nodes share a catalog.
- **Overlapping dataset writes**: a refresh, `CREATE OR ALTER DATASET` or `PUBLISH DATASET` that started before newer data was stored no longer replaces it, brings back a deleted dataset or undoes an edit. The statement reports that the dataset changed and can be run again. Two runs that define the same dataset identically keep the first result, and neither fails.

### Changed
- Replaced dataset files are kept for 60 minutes for running readers and online backups, then removed. `Portal:Dataset:SupersededFileRetentionMinutes` changes the period.
- A dataset's version now changes on every refresh, so saving an edit that was opened before a refresh reports a conflict.
