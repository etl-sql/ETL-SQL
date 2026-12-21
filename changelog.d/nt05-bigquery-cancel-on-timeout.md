### Fixed

- BigQuery `OPTION (TIMEOUT_SECONDS)` (and connection `TIMEOUT_SECONDS`) now sets BigQuery's
  server-side `jobTimeoutMs` on the submitted query job and cancels the job if waiting for results
  times out or is cancelled, so a timed-out block does not keep running and billing.
