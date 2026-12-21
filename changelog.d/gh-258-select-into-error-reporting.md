### Fixed

- **A failed or cancelled `SELECT … INTO` a PostgreSQL table reports its cause (#258).** Outside a
  transaction, when the source failed part way or the run was cancelled, the statement reported
  `ObjectDisposedException` from cleaning up the `COPY`, not the source's error or the cancellation. The
  cleanup failure is now logged and the real cause is reported. The table is still left empty or
  partly written (see #234).
