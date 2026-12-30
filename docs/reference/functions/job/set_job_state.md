# SET_JOB_STATE

Sets a saved state value for the current script or job execution context.

## Syntax

```sql
SELECT SET_JOB_STATE(key, value);
```

SET_JOB_STATE is a function, not a statement. Invoke it through `SELECT` or another expression position.
A bare `SET_JOB_STATE(...);` line is a syntax error.

## Parameters

- **key** - State key to write, such as `'last_loaded_id'` or `'last_backup_status'`.
- **value** - Value to store. Non-string values are converted to strings; use `CAST(... AS VARCHAR)` when the format matters.

## Returns

Returns the assigned state value as `STRING`.

## Null Behavior

If **key** is `NULL`, no state value is written and the result is `NULL`.

## Remarks

- Keys belong to the Orchestrator job, or in any other run to the script that was started. A called script uses the same state.
- State updates are buffered during execution and only committed upon successful top-level script
  completion. A failed script leaves previously saved state untouched, preserving atomic watermarks.
- In a run of an Orchestrator job, the state is saved in the Orchestrator database. In any other run, it is
  saved in a [local state file](../../statements/query-syntax/watermark.md) named `<full-script-name>.etlstate.json` next to the script that was started. If the file can't be saved, the run fails.
- Scheduled inline jobs in the Docker sandbox require a [worker image with job state support](../../../administration/platform/config/orchestrator-configuration.md#sandbox-job-state). If another run updates the state first, this run fails without replacing the newer values. Check the destination before retrying.
- Checkpoints written since v0.25.0 keep pending updates. Resume from the same script path to commit them on success. A fresh run discards them.
- Read values back with `GET_JOB_STATE(key)` in the same script on a later run, or from a
  different monitoring script running under the same job/script context.
- A pipeline that is run from the Portal can use the state only if the user has `MANAGE` on its Orchestrator job, or if
  the script is the version that the job stores, such as the scheduled version. Otherwise the run fails.
- To inspect saved state across jobs, query `eng.job_state` and filter by `job_name` when needed.
- Used in conjunction with `GET_JOB_STATE` for incremental watermarking.

## Examples

```sql
DECLARE @max_id INT = (SELECT MAX(order_id) FROM #staging);

IF @max_id IS NOT NULL
BEGIN
    SELECT SET_JOB_STATE('last_loaded_id', CAST(@max_id AS VARCHAR));
END
```

## References

- [Functions](../README.md)
- [GET_JOB_STATE](get_job_state.md)
