### Changed

- **Breaking:** `TRANSFORM` refuses a result column with the name of a source column. `BIN`, `OUTLIERS`, `NORMALIZE`, `ROLLING_AGGREGATE`, `SHARE_OF_TOTAL` and `PERIOD_COMPARISON` used to replace the source column's values, also with their default names. (#580)
- **Breaking:** `DEDUPLICATE` refuses `REJECT_INTO` with the source table, which it used to replace. A `TRANSFORM` option that is given twice is an error; the last one used to win. (#574)

### Security

- `MASK_PII` with `REDACT_EMAIL` keeps only the text after the last `@`. With two of them, part of the name stayed visible. (#586)
