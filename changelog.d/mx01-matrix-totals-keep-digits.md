### Fixed

- **MATRIX totals keep every digit.** A MATRIX cell, group or grand total of 1,234,567.50 showed as
  `1.23457E+06` in the browser and the static PDF, and an average was rounded to six significant
  digits. Totals are now added up in decimal and printed in full, the way TABLE grand totals are
  (`MatrixPivotBuilder`, `MatrixPivotBuilderTests.Build_LargeTotals_KeepEveryDigit`,
  `PaginatedPdfExportTests.AMatrixTotal_PrintsEveryDigit`).
  A number outside decimal's range is totaled in double instead of being read as 0, and sorting
  columns by total (`AXIS_SORT = DESC`) no longer fails on such values
  (`MatrixPivotBuilderTests.Build_NumbersPastDecimalRange_AreTotaledNotDropped`).
