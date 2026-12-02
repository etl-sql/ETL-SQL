# Native execution result sets

Status: Proposed. The v0.24.0 binder and SQLite connection fixes preserve
existing capture behavior. This decision is separate.

## Current behavior

| Surface | Current behavior and evidence |
| --- | --- |
| Block `EXECUTE` | Groups connector batches by `ResultSetIndex`. The final exposed set becomes the default result and the optional `INTO` target receives that set. All exposed sets are available to the session. [Block handler](../../../src/ETL-SQL.Engine/Handlers/ExecutePushdownStatementHandler.cs) |
| Dynamic remote `EXEC (... ) AT` | Retains provider batches and displays the last batch. `INTO` streams all batches into a target initialized from the first schema. On PostgreSQL, two compatible SELECTs with values 11 and 22 appended both into the dynamic target while the block target contained 22. Different schemas need characterization. [Dynamic handler](../../../src/ETL-SQL.Engine/Handlers/ExecStatementHandler.cs) |
| SQLite | ETL-SQL reads the first result from its raw SQLite reader. The underlying provider can enumerate later results, including an empty result with column names. The connector can emit a `RowsAffected` summary when there is no schema. Exposing later sets could change existing block targets. [SQLite reader](../../../src/ETL-SQL.Connectors.Databases/Sqlite/SqliteDataSource.cs) |
| SQL Server and PostgreSQL | Both advance the reader. Source review found differences in when their index advances and which empty results they expose. Test empty sets and the exact 10,000-row batch boundary against both. [SQL Server reader](../../../src/ETL-SQL.Connectors.Databases/SqlServer/SqlServerDataSource.cs) · [PostgreSQL reader](../../../src/ETL-SQL.Connectors.Databases/Postgres/PostgresDataSource.cs) |
| Other connectors | MySQL and ODBC advance their readers. Oracle splits raw commands and can emit batches without distinct indices. Shape and numbering need provider-backed tests. [MySQL](../../../src/ETL-SQL.Connectors.Databases/MySql/MySqlDataSource.cs) · [ODBC](../../../src/ETL-SQL.Connectors.Databases/Odbc/OdbcDataSource.cs) · [Oracle](../../../src/ETL-SQL.Connectors.Databases/Oracle/OracleDataSource.cs) |

The dedicated [execution reference](../../reference/statements/execution-blocks.md)
shows single-target capture. [The system variable page](../../reference/variables-parameters/@@resultsets.md)
describes a count and a first-result example. The evaluator exposes a
collection. [Existing tests](../../../tests/ETL-SQL.Tests/Engine/MultiResultSetTests.cs)
exercise mock multiple-result iteration. [Remote execution tests](../../../tests/ETL-SQL.Tests/Engine/RemoteExecuteTests.cs)
check basic dispatch and capture. The experimental
[parameterized execution sample](../../../samples/99_Experimental/Tests/parameterized_exec_test.etlsql)
uses mock data and leaves provider result-set behavior open.

Treat native stored procedures invoked inside a block or string as another
provider result source. Check rowsets, output status and procedure return
values separately. ETL-SQL-authored procedures use a different engine path,
including output argument propagation, and need their own compatibility
tests before sharing a rule.

## Options and recommendation

| Option | Compatibility |
| --- | --- |
| First rowset | Matches today's SQLite observed behavior. Changes which data established block scripts on SQL Server and PostgreSQL capture. |
| Last rowset | Matches block behavior on providers that already enumerate. Changes SQLite results when enumeration is enabled and changes dynamic scripts that currently combine compatible batches. A trailing empty schema would be selected. |
| Require one rowset or explicit selection | Makes a multi-result target unambiguous and prevents silent capture. Applying it as a default would reject existing scripts. |
| Explicit selection with compatibility defaults | Lets authors choose a stable ordered rowset immediately while retaining current defaults. Requires a policy for new provider enumeration and a deliberate migration if defaults are unified later. |

Recommend first defining the ordered provider rowset contract, distinguishing
it from update counts, procedure return values, and internal batches. An empty
rowset with a schema counts as a rowset and retains its schema. Define behavior
for zero rowsets before altering a target, with a clear error for an explicit
selection with no match. Validate incompatible schemas before touching an
existing target. Then review explicit selection with compatibility defaults.
A last-rowset default remains a candidate for later review.

## Acceptance fixtures

- Capture the session collection, default display and `INTO` target
  independently for blocks, dynamic strings and native stored procedures.
- Use two compatible schemas, two incompatible schemas, an empty first and
  last rowset, zero rowsets, DML before a SELECT and cleanup after it. Include
  exactly 10,000 rows in the first set, followed by a distinct second result.
- Confirm the meaning of `@@RESULTSETS` and align its documentation and
  examples. Cover target preservation when capture fails, batch order, and
  any compatibility switch with upgrade notes and migration examples.
