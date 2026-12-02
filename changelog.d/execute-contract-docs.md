### Documentation

- The `EXECUTE` reference states the parameter-marker contract (`?`, `?1`, `?2`, `@p0`, what is
  never a marker, errors, and PostgreSQL's `jsonb ?` operator), the `INTO` rule that the last
  result-producing rowset wins for blocks and `EXEC (...) AT ... INTO` alike
  (`execution-blocks.md`, `execute.md`, and `@@resultsets.md`).
- Corrected the claim that a native `EXECUTE` block's output is not captured, and described how
  blocks take part in an ETL-SQL `BEGIN TRANSACTION`, including MySQL and Oracle DDL that commits
  implicitly (`execution-blocks.md`, `execute.md`, `sqlite.md`, `mysql.md`, and `oracle.md`).
- `execution-blocks.md` documents remote stored-procedure calls: named, positional and `OUTPUT`
  arguments, `INTO`, transactions, and what each connector supports.
- `CREATE` and `ALTER` describe how an interactive re-run, `CREATE OR ALTER CONNECTION` and
  `ALTER CONNECTION` rebuild a connection, and the SQLite page covers `EXECUTE` markers, how
  numbers bind and relative `DATABASE` paths.
- The `EXECUTE` page showed `EXECUTE MyDB 'TRUNCATE TABLE staging';`, which never ran ("Procedure
  not found"); it now shows `EXEC ('...') AT MyDB` and a stored-procedure call, and the error for
  that form names the forms that work (`execute.md`, `ExecuteStatementHandler.cs`).
