### Fixed

- **MATRIX row totals and subtotals print in the static PDF.** With `ROW_TOTAL = ON` the browser
  adds a Total column, and with `SUBTOTALS = ON` a "<group> Total" row after each row group, but the
  static PDF printed neither: the pivot carried only the two settings, and the browser computed the
  numbers itself. The PDF now computes them the same way, with one Total column per value, and adds
  the row total to the grand-total row (`MatrixPivotBuilder.CombineCells`, `PdfExporter.MatrixAsTable`,
  `MatrixPdfTableTests`, `PaginatedPdfExportTests.AMatrixWithRowTotalsAndSubtotals_PrintsThem`).
