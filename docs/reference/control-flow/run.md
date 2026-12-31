# RUN SCRIPT
Executes another ETL-SQL script file, optionally passing parameters in or out.

## Syntax
```sql
-- Basic call
RUN SCRIPT 'path/to/subscript.etlsql';
RUN SCRIPT 'orch://bundle@3/path/to/subscript.etlsql';

-- Pass input parameters
RUN SCRIPT 'loaders/load_sales.etlsql' WITH (
  @start = @reportStart,
  @end   = @reportEnd
);

-- Capture an output parameter
RUN SCRIPT 'utils/get_row_count.etlsql' WITH (
  @table  = '#orders',
  @count  = @out
);
```

Published Orchestrator paths use the `orch://` scheme. A pinned path (`orch://bundle@3/file.etlsql`) runs that immutable bundle version. An unversioned path (`orch://bundle/file.etlsql`) resolves to the latest version during manual execution.

Only literal `RUN SCRIPT 'child.etlsql'` dependencies can be included in published bundles. Dynamic paths such as `RUN SCRIPT @path` must remain in live file mode.

## Notes
- Paths are resolved relative to the calling script's location unless absolute.
- Parameters marked `DECLARE @x TYPE INPUT` in the subscript can be supplied via `WITH (...)`.
- Parameters marked `DECLARE @x TYPE OUTPUT` write back to the caller's variable when listed in `WITH (... @param = @out)`. The caller variable must be declared.
- An OUTPUT the subscript declared protected (`ENCRYPTED`, `SECRET`, `SENSITIVE` or `PASSWORD`) stays protected in the caller. See [protected variables](../variables-parameters/declare.md#protected-variables).
- If a child named with a literal path declares a parameter protected, the input that feeds it is masked in the caller from the start of the run.
- A child chosen at run time (`RUN SCRIPT @path`) is checked just before it starts. If it declares a parameter protected and the caller passes a value that isn't, the run ends with `PROTECTION_CONFLICT` and no `CATCH` runs, because the caller may already have shown the value. Declare the source protected in the caller before passing it to a dynamically selected script.
- A child does not get its caller's `USE PASSWORD`. Pass the password to a protected parameter and run `USE PASSWORD @parameter` in the child. See [USE](../variables-parameters/use.md#use-password).
- The engine reads literal child scripts before the first statement. One that changes before its turn to run is refused with `PREFLIGHT_PIN_MISMATCH`, so a script can't write a child and then run it by a literal path that already existed. Use a variable for the path.
- From the CLI: `etl-sql run script.etlsql --var @start=D-1` overrides any INPUT variable.
- Scripts can be nested; each level gets its own variable scope.
- See: DECLARE, RETURN, EXECUTE

References:
- [Control Flow](README.md)
