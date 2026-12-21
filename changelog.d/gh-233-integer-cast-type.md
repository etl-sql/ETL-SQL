### Fixed

- **An integer `CAST` or `TRY_CAST` keeps the requested integer type (#233).** `CAST(5 AS INT)` was an
  exact decimal with no integer type, so `SELECT CAST(x AS INT) … INTO` a Parquet file wrote a `Decimal`
  column where the script asked for an integer.
  - **What changed:** `TINYINT`, `SMALLINT`, `INT`/`INTEGER` and `BIGINT` results are 8-bit unsigned,
    16-, 32- and 64-bit integers. This applies to `CAST`, `TRY_CAST` and a temporary-table column
    declared with one of these types. A new Parquet file stores each integer column at that width (`INT`
    as `INT32`, and so on) instead of `INT64` for every integer and `DECIMAL` for a cast result.
    Appending to an existing file accepts 32-, 16- and 8-bit integer columns and range-checks each value.
  - **Unchanged:** arithmetic, comparison, grouping, joins, `DISTINCT`/`UNION` and text output give the
    same results. `CAST(2147483647 AS INT) + 1` is `2147483648`, and `CAST(7 AS INT) / CAST(2 AS INT)`
    is `3`.
  - **Compatibility:** a new Parquet file written from 32-bit integer data (an `INT` cast, or a 32-bit integer
    column read from a source) now has an `INT32` column instead of `INT64`. A reader that requires
    `INT64` must accept `INT32`, or the script can cast to `BIGINT`.
- **`AVG` no longer drops the fraction for integer input (#233).** The AVG reference says it never applies
  integer division, but the row engine truncated the average when every input was a CLR integer, for
  example an integer column read from a database: `AVG` of `1` and `0` was `0` instead of `0.5`.
  `AVG` and `AVG(DISTINCT …)` now return the exact average for every input type. A `DISTINCT` inside
  `COUNT`, `SUM`, `AVG` and the other aggregates now counts an integer and a decimal of the same value
  (`5` and `5.0`) once, as `GROUP BY`, `SELECT DISTINCT` and `UNION` already did.
