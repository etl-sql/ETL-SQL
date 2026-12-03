### Fixed

- **A BigQuery retry no longer runs a query twice.** A transient error (HTTP 408, 429, 500, 503 or a
  timeout) retried the whole query. When BigQuery had already accepted the job and only the
  response was lost, the retry submitted a second job, so a `MERGE`, `UPDATE` or `INSERT` could
  change the rows twice. Each query now gets one job ID before the first attempt. A retry that finds
  the job already exists (409) reads that job instead of starting another one. Waiting for results
  retries on its own, without resubmitting (`BigQueryDataSource.RunQueryAsync`,
  `BigQueryJobRetryTests`).
