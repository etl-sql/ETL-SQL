### Fixed

- **`gen-script` output no longer trips ETL-SQL's own linter, and uses documented `FLATFILE` syntax (#183).**
  - The output step lists the schema columns instead of `SELECT *`.
  - `FORMAT = 'CSV'`/`'TSV'`/`'PIPE'` becomes `FORMAT = 'DELIMITED'` with a named `DELIMITER` (`COMMA`, `TAB`, `PIPE`). TSV output used to be written comma-separated, because `DELIMITER = '\t'` is two characters, not a tab.
  - The commented extract template has no trailing comma, and it reads columns by `column_name` when the spec gives no `source_name`. Before, it read them as `raw_<column>`.
- **The `UnusedConnection` lint rule counts a connection used inside another connection's options, such as `PATH = target_dir + '/file.csv'` (#183).** Before, it reported a false "never used" warning.
