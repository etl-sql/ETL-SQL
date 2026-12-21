### Fixed

- **`CAST` and `TRY_CAST` enforce the integer types' ranges (#233).** `CAST(300 AS TINYINT)`,
  `CAST(2147483648 AS INT)` and a `BIGINT` beyond the 64-bit range returned the value unchanged, and
  `TRY_CAST` did not return `NULL` for them, although the data types reference gives each type's range.
  - **What changed:** after the fraction is dropped toward zero (unchanged), a value outside the
    target's range is a conversion failure. `CAST` raises an error naming the range, and `TRY_CAST`
    returns `NULL`. A temporary-table column declared with an integer type converts the same way, so
    inserting a value outside its range fails, and a `CASTABLE AS` data-quality rule agrees with `CAST`.
  - **Compatibility:** scripts that cast or insert out-of-range values now fail (or get `NULL` from
    `TRY_CAST`). In-range values, fractions, text, `NULL` and invalid input behave as before. The result is
    still an exact number without its own integer type (#233 stays open for that).
