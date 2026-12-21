### Fixed

- **The spill settings reference no longer lists settings that do not exist (#177).** `SET SORT_SPILL_THRESHOLD`
  and `SET SPILL_FORMAT` were documented but rejected by the parser, and `Engine.SortSpillThreshold` was
  suggested in appsettings.json although nothing reads it.
  - **What changed:** a sort writes a chunk to disk when the chunk reaches `EXTERNAL_SORT_CHUNK_SIZE` rows
    (`Engine:ExternalSortChunkSize`) or the memory budget, and the pages now point there. The spill format is
    the administrator setting `Security:SpillFormat` (`Arrow`, the default, or `Json`); scripts cannot change
    it, and `AUTO` and `PARQUET` were never accepted values.
  - **Compatibility:** documentation only; spill behaviour and settings are unchanged.
