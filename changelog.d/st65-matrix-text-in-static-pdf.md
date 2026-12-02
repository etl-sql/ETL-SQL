### Fixed

- **A MATRIX prints as a table of its groups and totals in static PDF export (ST65).** It was drawn
  as a picture of its raw source rows, so a group summary in an exported paginated report showed
  neither its group totals nor any text a reader could copy or search. It now prints as the same
  pivot the preview shows: one row per group, one column per column group and value, and the totals
  row when the matrix has one. A long matrix flows across pages with its headings repeated, like a
  detail table.
