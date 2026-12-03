### Fixed

- **A native block keeps the connection name inside strings and comments.** `EXECUTE ehr BEGIN ... END`
  removes the ETL-SQL qualifier `ehr.` so `FROM ehr.dbo.T` reaches the database as `FROM dbo.T`, but
  it also removed it from text: `'see ehr.notes'` arrived as `'see notes'`. It is now removed only
  in SQL code. Strings, quoted identifiers, comments and the connection's own quoting (`[...]` on
  SQL Server, `$$...$$` on PostgreSQL, backticks and `#` comments on MySQL, `q'[...]'` on Oracle)
  reach the database as written (`ParameterUtility.StripQualifier`, `ParameterUtility.DialectOf`,
  `ExecutePushdownStatementHandler.cs`, `NativeBlockQualifierTests`).
