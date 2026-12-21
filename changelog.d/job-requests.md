### Fixed

- `DROP JOB IF EXISTS` reports a delete that failed. It used to report success, because `IF EXISTS` hid every error and not only a missing job.

### Internal

- Job statements share one set of rules. Hosted workers, which have no job store, can send them to their parent, which decides for the run's own user and tenant. Workers started by the current release still refuse them.
