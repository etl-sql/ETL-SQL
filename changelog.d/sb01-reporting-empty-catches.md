### Changed

- **Report builds warn when a dataset's row count is unavailable.** If a dataset's rows could not be
  read while building the report manifest, the manifest recorded 0 rows without comment. The run
  output now shows a warning naming the dataset and the error type (`ManifestBuilder.cs`).
