### Security

- Bind temporary tenant storage for local process jobs to the signed run and staged script. Reject missing or mismatched grants and persistent resume for these jobs.

### Fixed

- Preserve all projected columns when a joined subquery returns no rows on the right side of an outer join.
- Keep client timeouts when using the BigQuery emulator, which rejects the SDK's numeric server timeout field.

### Internal

- Reduce allocation during Parquet decimal conversion, scalar comparisons and type lookup.
- Exercise session credential withholding, transaction rollback, integer boundaries and published columnar results in regression tests.
