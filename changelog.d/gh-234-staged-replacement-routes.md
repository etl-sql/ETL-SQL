### Fixed

- **Every statement that overwrites a FLATFILE or JSON file keeps the old file until the new one is
  complete (#234).** `GENERATE`, `GENERATE CALENDAR`, `COMPARE DATASETS … INTO`, `TRANSFORM` and
  `EXEC`/`EXECUTE … INTO` (including remote blocks) now replace these files the way `SELECT INTO`
  already did: the result is written to a staging file and published with one rename after the last row.
  A failure or cancellation while the result is being produced or written leaves the previous file as it
  was. These statements used to empty the file first and then write it batch by batch, so a `TRANSFORM`
  cancelled part way, or a `COMPARE DATASETS` whose source failed after some diff rows were written, left
  it empty or partly written. An empty result still replaces the file with one that has the result's
  columns.
- **`COMPARE DATASETS` checks its source and baseline files before touching the target (#234).** A
  missing or unreadable file now fails with the file's own error before the target is emptied, for every
  kind of target, including temp tables. It used to empty the target first and report the missing file as
  a missing key column. (`TRANSFORM` already read its whole source before touching the target.)
- **`SET WHAT_IF ON` no longer changes the destination of `SELECT INTO`, `GENERATE`, `GENERATE CALENDAR`
  or `COMPARE DATASETS … INTO` (#234).** These statements emptied and wrote their destination (files
  and temp tables) during a preview. They now run their checks, report the replacement they would make,
  and leave the destination as it was; a temp table that did not exist is not created. A preview of a
  later statement that reads such a temp table now sees it as it was before the preview.

### Documentation

- **Which destinations survive a failed replacement (#234).** The transactional-writes reference now
  states that only FLATFILE and JSON destinations are replaced atomically by `SELECT INTO`, `GENERATE`,
  `GENERATE CALENDAR`, `COMPARE DATASETS … INTO`, `TRANSFORM` and `EXEC … INTO`. Temp tables, PARQUET and
  XML are emptied first, with or without `TRANSACTIONAL=ON`, and so are database tables. It gives what each holds after a missing
  source, a failure part way and a cancellation, how to stage through a temp table instead, and, on a
  transactional database, how an explicit transaction keeps the previous rows when the source fails.
