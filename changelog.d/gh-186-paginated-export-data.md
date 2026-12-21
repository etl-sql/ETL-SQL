### Fixed

- **`EXPORT REPORT` exports `PAGINATED` pages with their data (#186).** The export built the report
  the way the screen does, where a paginated page waits for the reader to click Run. Its visuals
  were left without data. `FORMAT PDF` then failed on any `BAR`, `LINE` or `PIE` chart with "cannot
  be rendered without a PlotPlan". Tables, cards and the `CSV` and `MARKDOWN` exports of those
  pages came out empty instead of failing. Every page is now fetched before the file is
  written.
