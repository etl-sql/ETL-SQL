# SLT-D Logical-Type Coverage Inventory (`#241`)

Base branch: `release/v0.24.0` (`6acc11859`). All 5 `.test` suites below pass on `ETL-SQL.SqlLogicTests` with `ETL_SQL_RUN_SLT=1`.

| Logical Type | Existing Unit Tests | SLT Files | Status |
| :--- | :--- | :--- | :--- |
| `VARBINARY` / binary | `BinaryColumnAndFormattingTests.cs`, `BinaryContentEqualityTests.cs`, `ColumnarTempBinaryJoinKeyTests.cs` (`#256`) | `tests/slt_data/binary_logical_type.test`, `tests/slt_data/binary_column_batch_join_regression.test` | Passing |
| `UNIQUEIDENTIFIER` / UUID (canonical literals) | `CoreDataTypeTests.cs`, `ColumnarTempWindowFunctionTests.cs` (`#255`) | `tests/slt_data/uuid_logical_type.test`, `tests/slt_data/temp_table_window_regression.test` | Passing |
| Same-type temporal | `CoreDataTypeTests.cs`, `TypeConverterTests.cs` | `tests/slt_data/temporal_same_type.test` | Passing |
| `DECIMAL` / `Int64` / typed assertions | `CoreDataTypeTests.cs`, `MockDbColumnTypeTests.cs` | *Pending* | Gated on `#238` (SLT-A) |

## Preserved negative-control fixtures (`Q6`)

Stored outside `tests/slt_data/` so `RunAllSltTests` does not execute them automatically:

- `tests/ETL-SQL.SqlLogicTests/fixtures/negative-controls/slt-d/nc_temp_table_window_mismatch.test` — mutates expected `ROW_NUMBER()` output for `#255` from `2` to `999`; must fail.
- `tests/ETL-SQL.SqlLogicTests/fixtures/negative-controls/slt-d/nc_binary_join_mismatch.test` — mutates expected `VARBINARY` join label for `#256`; must fail.

Both fixtures are validated against `SltRunner` separately and must fail with a mismatch error.

## Deferred (no contract yet)

- Expanded UUID literal formats, UUID-to-binary byte order, and mixed-type temporal suites (see `#206` / `#241`).
