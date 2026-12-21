### Fixed

- **Parquet reads normalize connector-native values at the boundary (#176).** Parquet.Net 6
  returned `ReadOnlyMemory<char>` and `ReadOnlyMemory<byte>` values from nullable columns, which
  caused uncast Parquet strings to mis-group in `GROUP BY`, drop rows in `ExternalJoinEngine`,
  serialize as JSON character arrays under `ExternalSortEngine`, and fail Arrow `#temp` spill and
  session persistence. `ParquetDataSource` now disposes `RawColumnData`, normalizes supported
  Parquet scalar types to engine-supported CLR values (`string`, `byte[]`, lossless integer/time
  widening), reads decimals via `UseBigDecimal = true` with exact 96-bit / 28-scale conversion, and
  rejects out-of-range decimals, `INTERVAL` columns, and nested/repeated columns with an explicit
  `ExecutionException` (`ParquetDataSource.cs`, `ParquetBoundaryNormalizationTests`,
  `docs/reference/connectors/files/parquet.md`).
