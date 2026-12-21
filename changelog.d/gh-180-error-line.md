### Fixed

- **`ERROR_LINE()` in `CATCH` reports the failing line (#180).** It returned `0` for an explicit
  `THROW` and for runtime errors. The failing statement recorded its line, but each enclosing block
  the error passed through overwrote that record with its own line, and a block's line is `0`. The
  innermost failing statement's record is now kept, so `ERROR_LINE()` returns the line of the
  statement that failed at any nesting depth, and a bare `THROW;` carries that line to an outer
  `CATCH`. The other two #180 items (linter warnings on `INSERT INTO #t (cols)` and markup in
  external-join logs) are not part of this change.
