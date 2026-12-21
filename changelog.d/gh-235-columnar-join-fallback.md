### Fixed

- **A join on `#temp` tables no longer fails when a `TIME` key meets a date or text key (#235).**
  An unordered join such as `SELECT t.id, s.id FROM #t t JOIN #s s ON t.start_time = s.punched_at`,
  where both tables use the default columnar `#temp` storage, stopped with "Native join key
  physical types must match." It now runs as an ordinary join and returns the same rows as it does
  with an `ORDER BY` or on row-stored tables. A `TIME` joined to a `TIME` still uses the faster
  columnar path.
