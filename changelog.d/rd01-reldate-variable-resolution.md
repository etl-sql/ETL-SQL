### Fixed

- **A `RELDATE` variable gives its date everywhere it is read.** `DECLARE @start RELDATE = 'M-1'`
  resolved only when a query ran in the engine. A query pushed down to a database connection, or
  compiled for SQL Server, PostgreSQL or Oracle, sent the text `'M-1'` instead: SQLite returned no
  rows and typed databases failed with a date conversion error. `'${@start}'` printed `M-1`, and
  a bare `@start` resolved as an identifier did too. Every value read now goes through one rule,
  so `@start` and `RELDATE('M-1')` give the same date. The stored expression is unchanged for the
  report parameters that save and restore it (`RelDateResolver.ResolveVariable`,
  `Evaluator.Variables.cs`, `ExpressionEvaluator.cs`, `RelDateVariableResolutionTests`). The
  `RELDATE` reference uses the variable directly in its example.
