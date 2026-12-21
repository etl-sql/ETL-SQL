### Fixed

- **A `#temp` quarantine target exists even when no row fails (#163).** `ON FAILURE QUARANTINE TO #q`
  created `#q` only when it captured a row, so a later `SELECT … FROM #q`, as in the documented
  `HANDLING = SCRIPT` examples, failed with `Unknown source '#q'` on clean data. The statement now
  creates `#q` empty, with the columns a captured row would have given it. An existing `#temp` target
  is left as it is and is never truncated or replaced. A dry run creates nothing. Durable targets are
  unchanged: they are written only when a row is captured. A statement that reads no input rows
  still creates `#q` when it reads one table or subquery without a join, grouping, aggregate or
  window function, taking the source's columns. Otherwise its columns are unknown without a row,
  and `#q` is not created. The data-quality rules reference lists which statements qualify.
