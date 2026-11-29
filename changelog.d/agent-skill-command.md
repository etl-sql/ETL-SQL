### Added

- `etl-sql skill` prints the ETL-SQL skill for coding agents, and `etl-sql skill --install <dir>`
  installs it as `<dir>/etl-sql/SKILL.md`. The skill tells an agent when to reach for ETL-SQL, the
  patterns that run as written (MOCKDB quality gates, CSV to SQLite with lineage, `WHAT_IF` dry
  runs), and the safety rules to follow. An installed copy that differs is replaced only with
  `--force`. The repository root also carries an `llms.txt` index of the docs and cookbooks.
