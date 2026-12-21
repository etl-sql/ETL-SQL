### Security

- Bind temporary tenant storage for local process jobs to the signed run and staged script. Reject missing or mismatched grants and persistent resume for these jobs.

### Fixed

- Preserve all projected columns when a joined subquery returns no rows on the right side of an outer join.
- Keep client timeouts when using the BigQuery emulator, which rejects the SDK's numeric server timeout field.

### Internal

- Reduce allocation during Parquet decimal conversion, scalar comparisons and type lookup.
- Exercise session credential withholding, transaction rollback, integer boundaries and published columnar results in regression tests.
- Remove an unused key provider field and worker test helper found by the C# analyzer.
- Run engine coverage and spill checks in smaller test processes and stop the hosted jobs fixture before clearing its shared outbox.
- Grant the in-process subscription test tenant read access to its fixture scripts.
- Wait for the scheduler to release each job before testing the next tool approval state.
- Bind sandbox storage to the verified script and assignment. Keep input read-only and checkpoints on temporary storage.
- Allow slow PostgreSQL workers to complete the required rotations and budget for eight coverage processes per group.
- Report a missing input expression for SUM, AVG, MIN and MAX instead of failing with an index error.
- Retry failed GitHub metadata requests up to twice when locating the shared Windows payload.
- Launch process tests from the CLI build so worker shutdown cannot truncate the test host coverage files.
- Keep a catalog reader connected during dataset worker tests and stop both hosts before removing the shared outbox.
- Isolate the missing-worker permission check and exclude the temporary report directory from card value assertions.
