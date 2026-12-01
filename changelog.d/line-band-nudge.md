### Added

- **BAND nudge on a conditioned LINE.** `POSITION = NUDGE (X = ..., Y = ..., UNIT = BAND)` now works
  on a single unstacked Cartesian conditioned LINE with linear axes, `GAP` and `LINEAR`. X and Y are
  fractions of the fitted plot width and height. The path, its symbols and its captions move
  together, and the offset is recomputed when the chart is resized. Raw values, domains and
  source-owned connection styles are unchanged. AREA and ribbon BAND nudges are still rejected
  (ChartSpec v17 and PlotPlan v20 in `ChartContractVersions.cs`, `PlotPlan.cs`,
  `PlotPlanSvgRenderer.cs`, `PlotPlanTerminalRenderer.cs`, `ConnectedDecorationTests`, and
  `ConnectedMarkSvgTests`).
