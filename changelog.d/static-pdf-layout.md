### Fixed

- Static SVG, PDF and PNG exports keep the `OUTSIDE` value label of the tallest bar, which the plot
  clip used to cut off. A visual's heading also moves to the next page with its chart or table
  instead of being left alone at the bottom of a page (`PlotPlanSvgRenderer.cs`, `PdfExporter.cs`,
  `PdfExportTests`, and `PdfLayoutRegressionTests`).
