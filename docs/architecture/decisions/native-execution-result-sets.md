# Native execution result sets

Status: Accepted for v0.24.0 (owner decision, 2026-12-02): **the last result-producing rowset
wins** for a single `INTO` target. [Issue #217](https://github.com/etl-sql/ETL-SQL/issues/217) extends this rule to explicit lists.
`ResultCapture.Map` assigns rowsets to slots before `NativeCapture` stages each retained result
in an unregistered engine table. Only temporary tables and discard slots are allowed in lists.
The [execution reference](../../reference/statements/execution-blocks.md#capturing-several-rowsets)
describes count mismatches and discards.

Proposed by Codex in `345f9f133`, which compared first-rowset, last-rowset, single-rowset and
explicit-selection defaults against the behavior before v0.24.0. The owner chose the last-rowset
default in the EXECUTE contract assignment. This page now records what v0.24.0 ships; the
comparison it started from is in git history.

## Contract

`EXECUTE conn INTO #t ... BEGIN ... END`, `EXEC (...) AT conn INTO #t` and
`EXECUTE conn.schema.proc ... INTO #t` load the last rowset that has columns. The rule lives in
one place, `ResultCapture.Select`
([source](../../../src/ETL-SQL.Engine/Handlers/ResultCapture.cs)).

- A rowset is a result with columns. An empty `SELECT` is a rowset: `#t` gets its columns and no
  rows, and capture never falls back to an earlier rowset with rows.
- Update counts and statements without a rowset (`INSERT`, DDL, `DROP`) never replace it.
- When more than one rowset is returned, a warning says that only the last was loaded.
  `@@RESULTSETS` counts every rowset.
- When nothing returns a rowset, the earlier behavior is kept: SQLite loads a one-row
  `rows_affected` table and most connectors a table without columns. A procedure call with `INTO`
  and no rowset is an error. Making this uniform is an open owner decision.
- When the native SQL fails, nothing is loaded and `#t` keeps its previous contents.
- `EXEC (...) AT ... INTO` used to stream every batch into a target shaped by the first rowset.
  Its change is recorded in [BREAKING_CHANGES.md](../../../BREAKING_CHANGES.md).

## Connector enumeration (v0.24.0)

| Connector | Rowsets |
| --- | --- |
| SQLite | Reads every rowset, empty ones with their columns. |
| SQL Server, ODBC | Every rowset carries its own index. An empty later rowset is kept, and a rowset after one of exactly 10,000 rows is not merged into it. |
| PostgreSQL, MySQL | Advance the reader per rowset. A procedure's `INOUT`/`OUT` row is PostgreSQL's rowset for `CALL`. |
| Oracle | Runs a block one statement at a time; each `SELECT` is its own rowset. PL/SQL units run whole. Procedure `REF CURSOR` rows are not read. |
| BigQuery, Excel | One result per call. |

## Evidence

The contract is tested against real providers, not mocks:
- `SqliteExecuteCaptureTests` and `ExecuteCaptureContractTests` (SQL Server, PostgreSQL, MySQL
  and Oracle) cover:
  - compatible and incompatible schemas;
  - empty first and last rowsets;
  - DML before a `SELECT` and cleanup after it;
  - the 10,000-row boundary;
  - a failure after a `SELECT`;
  - repeated capture into the same table.
- `ExecuteIntoLastRowsetCompatTests` covers `EXEC ... AT` and its warning.
- `RemoteProcedureContractTests` covers procedure rowsets.
