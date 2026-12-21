### Changed

- Scheduled jobs retry automatically (`MAX_RETRIES`) only when an attempt failed before its script started. An attempt that started its script is no longer retried, because some of its writes or sends may already have happened; the failure is kept for an operator to check and rerun.
- An Orchestrator instance records a scheduled run before the script starts. If the instance stops while the job runs, the run is marked `INTERRUPTED` and another instance does not run that occurrence again. An instance also checks that an occurrence is still due once it holds the job's lease, so one that another instance has already run is not run again.
- Unattended Orchestrator runs (scheduled, triggered, notification, ad-hoc API and subscription runs) no longer retry inside a statement unless the failure proves the attempt took no effect. Native `EXECUTE` blocks ignore `OPTION (RETRY = n)`, webhooks resend only after `408` or `429`, and API writes resend only with `IDEMPOTENCY_KEY_COLUMN` or after `408` or `429`. Runs you start yourself are unchanged.
- The error for an unsupported statement inside a `PORTAL` block no longer refers to a development file.
