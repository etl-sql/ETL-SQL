### Changed

- **SQLite runs with a minimal execution profile: ETL-SQL evaluates every query (#188).** ETL-SQL
  compiled queries, `UPDATE` and `DELETE` on a SQLite connection into SQLite SQL whose result differed
  from ETL-SQL's. `SUM(CAST(amount AS DECIMAL(18,4)))` over text-stored decimals returned a rounded
  double, `WHERE amount > 100` on a text column compared text, `COUNT(DISTINCT ...)` counted SQLite's
  distinct values, `BETWEEN @lo AND @hi` failed to bind, `UPDATE t SET [ v] = ...` changed column `v`,
  `local_db.main.t` read a table named `"main.t"`, and `INSERT OR REPLACE` ran as a plain `INSERT`.
  - **What changed:** SQLite stores and returns rows; ETL-SQL evaluates `SELECT`, `SELECT ... INTO`,
    `INSERT ... SELECT` and `FOREACH` itself and writes the result with simple parameterized SQL.
    `UPDATE`, `DELETE`, `INSERT OR REPLACE` and schema- or database-qualified names are refused before
    anything is written, `SET WHAT_IF ON` included, with code `ETLSQL-SQLITE-PROFILE-<rule>` and a
    `Rejected` `SqlPushdown` plan decision that holds no query text or values. A `SELECT ... INTO` a
    SQLite table is refused whatever its query reads (ETL-SQL does not replace a SQLite table's rows),
    a `SELECT ... INTO` any other persistent table or file from a query that reads SQLite is refused
    before the destination is emptied, and so is an `INSERT ... SELECT` from one, except into a SQLite table outside a transaction
    (written all-or-none in the connector's own transaction). A `TRANSFORM` into a SQLite table, or
    into a persistent table or file from a source that reads SQLite, is refused before anything is
    read or written: it emptied the target first (cascading `ON DELETE` actions) and a failure part
    way left it empty or part written. `GENERATE`, `GENERATE CALENDAR` and `COMPARE DATASETS` into a
    SQLite table are refused for the same reason before the table is touched, and `EXEC ... INTO` or
    `EXECUTE ... INTO` a SQLite connection's table is refused before the native statement is sent.
    A `FOREACH` over SQLite whose body may
    change the iterated table is refused before its body runs; otherwise it streams, and cancellation
    stops it at the next row.
  - **Compatibility:** scripts that run `UPDATE` or `DELETE` on SQLite, write a persistent destination
    from a SQLite query inside a transaction, `SELECT ... INTO`, `TRANSFORM`, `GENERATE`,
    `GENERATE CALENDAR`, `COMPARE DATASETS` or `EXEC`/`EXECUTE ... INTO` into a SQLite table, or
    qualify SQLite names now fail. Use `EXECUTE local_db BEGIN ... END` for SQLite's own semantics, or
    compute (or `TRANSFORM`) into a temporary table and `INSERT` it, which appends.
    Data-quality status updates, `REPLAY QUARANTINE` and Portal steward disposition on SQLite-hosted
    quarantine tables are temporarily unavailable; temporary tables and datasets are unaffected.
    `EXECUTE` blocks are unchanged. The connector reference has a before/after table.
  - **Performance:** every SQLite query now transfers the rows it names to ETL-SQL. Not measured.
