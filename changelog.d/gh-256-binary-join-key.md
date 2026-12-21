### Fixed

- **A join on a `VARBINARY` key works between two temporary tables (#256).** With both sides default
  (columnar) temporary tables, `INNER`, `LEFT`, `LEFT SEMI` and `LEFT ANTI` joins whose only key was a
  `VARBINARY` column, and `SELECT … INTO` from them, failed with "Physical join key type 'Byte[]' is not
  supported". They now return the same rows as the row-store path: binary keys match by content, and a
  `NULL` key matches nothing.
