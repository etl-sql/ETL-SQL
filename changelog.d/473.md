### Added

- Select files from nested directories with `SUBFOLDERS = ON` on a named `DIRECTORY` connection. The default is `OFF` (#474).

### Changed

- **Breaking:** `DIRECTORY()`, `FILE_LIST()` and named `DIRECTORY` connections now return the same nine snake_case columns, including `relative_path` and `is_hidden`. This changes wildcard headers and expands function results from five columns and connector results from seven. Select columns explicitly for fixed exports and positional loads. Existing explicit column names remain available as aliases on the listing itself (#473).
