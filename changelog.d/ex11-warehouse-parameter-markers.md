### Fixed

- **Snowflake and BigQuery blocks accept the documented parameter markers.** `EXECUTE conn WITH (...)`
  documents `?`, `?1` and `@p0` for every connection, but these two sent the SQL untranslated.
  Snowflake bound its values as `"0"`, `"1"`, one off from its own one-based positions, and BigQuery
  bound `@p0`, `@p1`, so a block written with `?` failed. Snowflake markers now become positional
  `?` with one binding per marker, numbered from `"1"` (a reused `?1` binds its value again), and
  BigQuery markers `@p0`, `@p1`. A marker inside a string, quoted identifier or comment is text, and
  so is one in Snowflake's `$$` bodies and `//` comments, or in BigQuery's backtick identifiers,
  `#` comments and triple-quoted strings. The reference notes that BigQuery types a `NULL` value
  as `STRING` (`ParameterUtility.ProcessParameters` takes a marker format,
  `SnowflakeDataSource.PrepareRawSql`, `BigQueryDataSource.PrepareRawSql`,
  `WarehouseMarkerContractTests`, `ParameterUtilityTests`).
