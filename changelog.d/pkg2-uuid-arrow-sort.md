### Fixed

- **UUID/`Guid` logical type survives row-based Arrow spill and `ExternalSortEngine` sorting.**
  `SpillStore`'s row-based Arrow writer previously fell through to `\x1Ejson:"..."` encoding for
  `Guid` (as well as `DateTimeOffset` and `TimeSpan`), causing `ExternalSortEngine` Arrow spill
  reads to fail with `FormatException` in `Guid.Parse`, and `DictionaryArray` read paths did not
  restore `UUID` logical types back to `Guid`. Row-based Arrow string encoding now uses a shared
  `EncodeRowArrowString` helper (`"D"` for `Guid`, `"O"` for `DateTimeOffset`, `"c"` for `TimeSpan`,
  prefixed ISO for `DateOnly`), and `StringArray`, `DictionaryArray`, `ExtractValue`,
  `ExtractSortKey`, `DecodeArrowString`, and `ConvertArray` restore `UUID` columns to `Guid` via
  `ParseGuidString` (`SpillStore.cs`, `ExternalSortArrowLogicalTypeTests`).
