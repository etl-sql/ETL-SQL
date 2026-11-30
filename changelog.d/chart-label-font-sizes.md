### Changed

- `DATA_LABELS ... WITH (FONT_SIZE = n)` is clamped to `5..72` in server SVG, PDF and Markdown, as in
  the browser, and accepts a `px` suffix. Label backgrounds and label collision boxes now use the
  same size as the text; before, the text took the raw value while its background stopped growing
  at 24 (`PlotPlanSvgRenderer.cs`, `visual.md`, and `bar.md`).
