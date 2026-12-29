# SLT-D Logical-Type Coverage Inventory (`#241`)

Run `./scripts/Test-SltStrategies.ps1 -Tier Certification` to check all six suites against the same expectations in memory and with Arrow and JSON spill enabled. Runtime assertions apply to selected non-null values. They do not establish a declared type for an arbitrary expression. Independent acceptance depends on #238.

| Logical Type | Existing Unit Tests | SLT Files | Status |
| :--- | :--- | :--- | :--- |
| `VARBINARY` / binary | `BinaryColumnAndFormattingTests.cs`, `BinaryContentEqualityTests.cs`, `ColumnarTempBinaryJoinKeyTests.cs` (`#256`) | `tests/slt_data/binary_logical_type.test`, `tests/slt_data/binary_column_batch_join_regression.test` | Passing |
| `UNIQUEIDENTIFIER` / UUID (canonical literals) | `CoreDataTypeTests.cs`, `ColumnarTempWindowFunctionTests.cs` (`#255`) | `tests/slt_data/uuid_logical_type.test`, `tests/slt_data/temp_table_window_regression.test` | Passing |
| Same-type temporal | `CoreDataTypeTests.cs`, `TypeConverterTests.cs` | `tests/slt_data/temporal_same_type.test` | Passing |
| `DECIMAL` / `Int64` / typed assertions | `ColumnBatchTests.cs`, `MockDbColumnTypeTests.cs`, `SltAssuranceTests.cs` | `tests/slt_data/exact_numeric.test` | Passing |

## Preserved negative-control fixtures (`Q6`)

Stored outside `tests/slt_data/` so `RunAllSltTests` does not execute them automatically:

- `tests/ETL-SQL.SqlLogicTests/fixtures/negative-controls/slt-d/nc_temp_table_window_mismatch.test` — mutates expected `ROW_NUMBER()` output for `#255` from `2` to `999`; must fail.
- `tests/ETL-SQL.SqlLogicTests/fixtures/negative-controls/slt-d/nc_binary_join_mismatch.test` — mutates expected `VARBINARY` join label for `#256`; must fail.

Run `dotnet test tests/ETL-SQL.SqlLogicTests --filter FullyQualifiedName~SltNegativeControlTests`.
Both controls require the specific incorrect value to be detected.

### Product mutation

In a clean, disposable worktree with browser assets prepared, set `ETL_SQL_RUN_SLT=1`
and `ETL_SQL_SLT_FILE=temp_table_window_regression`. Run
`dotnet test tests/ETL-SQL.SqlLogicTests --filter FullyQualifiedName~RunAllSltTests`.
The unmodified engine must pass. Apply the preserved patch with
`git apply tests/ETL-SQL.SqlLogicTests/fixtures/negative-controls/slt-d/restore-window-defect.patch`
and rerun with a build. The patch removes three window guards from SelectStatementHandler.
The first query must fail because ROW_NUMBER returns NULL where 1 was expected.
Reverse the patch with `git apply -R tests/ETL-SQL.SqlLogicTests/fixtures/negative-controls/slt-d/restore-window-defect.patch`
and rerun to confirm recovery. The expected rows never change.

## Deferred (no contract yet)

- Expanded UUID literal formats, UUID-to-binary byte order, and mixed-type temporal suites (see `#206` / `#241`).
