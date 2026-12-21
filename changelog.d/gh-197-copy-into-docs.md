### Fixed

- **Connector reference pages no longer document a `COPY INTO` statement (#197).** Ten database connector
  pages described `COPY INTO ... APPEND=FALSE` as ETL-SQL syntax, but ETL-SQL parses `COPY` only as
  `COPY FILE` and `COPY DIRECTORY`, so following them failed at parse time.
  - **What changed:** the write-path notes now describe the same connector behaviour under the statements
    that exist. To reload a table, run `TRUNCATE TABLE` and then `INSERT INTO`. A database's own
    `COPY INTO` (for example Snowflake's) is still documented where it runs inside `EXECUTE`.
  - **Compatibility:** documentation only; no statement was added or removed.
