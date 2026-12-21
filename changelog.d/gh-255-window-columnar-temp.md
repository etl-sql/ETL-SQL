### Fixed

- **Window functions on temp tables no longer return NULL (#255).** In a run without a persistent
  session, a `SELECT` from a `#temp` table that computed a window function (`ROW_NUMBER`, `RANK`,
  `SUM(...) OVER (...)` and others) returned NULL in that column for every row, with no error, unless the
  statement also had an outer `ORDER BY`, a join, grouping or `DISTINCT`. The same applied to
  `SELECT … INTO` from such a query, after a spill too. These statements now compute the window, as they
  already did for tables in persistent sessions and for regular tables. `EXPLAIN` no longer lists the
  columnar projection path for them.
