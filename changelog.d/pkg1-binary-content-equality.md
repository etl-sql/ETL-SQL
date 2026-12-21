### Fixed

- **Binary (`byte[]`) keys compare, hash, and order by byte content across engine operators.**
  `CompoundKey`, `JoinKey`, and `AggregateEngine` `DISTINCT` aggregate states previously fell back
  to .NET reference equality and reference hashing for `byte[]`, causing independently allocated
  binary arrays with identical bytes to mis-group in `GROUP BY`, miss matches in in-memory and
  external `JOIN`, fail deduplication in `SELECT DISTINCT` / `COUNT(DISTINCT)` / `UNION` /
  `INTERSECT` / `EXCEPT`, and collapse in `CompoundKey.CompareTo`. `CompoundKey` and `JoinKey` now
  share content-based binary hashing and `SequenceEqual` equality (with lexicographic comparison in
  `CompoundKey`), and `AggregateEngine` `CountState` / `StringCollectionState` use a binary-aware
  equality comparer without altering non-binary semantics (`CompoundKey.cs`, `JoinKey.cs`,
  `AggregateEngine.cs`, `BinaryContentEqualityTests`).
