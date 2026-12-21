### Fixed

- **No false column warnings on `INSERT INTO #temp (columns)` (#180).** The linter warned
  `Column 'a' not found in target table '#t'` for every listed column of a temp table, even when
  `CREATE TABLE #t` declared it, in `etl-sql` lint output and the `LINT` statement. Declared columns now
  pass and an undeclared one still warns. A temp table whose columns the script does not declare (for
  example one built by `SELECT … INTO`) is not checked, as columns read from it are not. The editor was
  not affected.
- **Engine spill messages no longer print raw markup (#180).** Messages such as
  `HYPER-SCALE: Right side (N rows) exceeds threshold. Using ExternalJoinEngine.` appeared wrapped in
  literal `[yellow]…[/]` tags in console output and logs. They are now plain text shown in the intended
  color, for joins, window functions, PIVOT and fuzzy joins.
