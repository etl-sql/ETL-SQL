# GET_JOB_STATE

Returns the saved state value for the current script or job execution context.

## Syntax

```sql
GET_JOB_STATE(key)
```

## Parameters

- **key** - State key saved by `SET_JOB_STATE`. Keys are free-form and scoped to the current context.

## Returns

Returns the saved state value as `STRING`, or `NULL` when the key has not been set.

## Null Behavior

`GET_JOB_STATE(NULL)` returns `NULL`.

## Remarks

- In a run of an Orchestrator job, the state of that job is read from the Orchestrator database.
- In any other run, the state is read from a JSON `.etlstate` file next to the script that was started. A called script reads the same file. If the key is not there, the `.etlstate` file of the called script is read. If the file is there but can't be read, the run fails.
- The function returns the value that an earlier run saved, not a value that `SET_JOB_STATE` set in this run.
- A pipeline that is run from the Portal can use the state only if the user has `MANAGE` on its Orchestrator job, or if
  the script is the version that the job stores, such as the scheduled version. Otherwise the run fails.
- To inspect saved state across jobs, query `eng.job_state` and filter by `job_name` when needed.
- Used in conjunction with `SET_JOB_STATE` for incremental watermarking.

## Examples

```sql
DECLARE @last_watermark VARCHAR = COALESCE(GET_JOB_STATE('last_loaded_id'), '0');

SELECT * INTO #staging 
FROM source.orders 
WHERE order_id > @last_watermark;
```

## References

- [Functions](../README.md)
- [SET_JOB_STATE](set_job_state.md)
