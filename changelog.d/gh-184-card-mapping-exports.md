### Fixed

- **PDF and Markdown exports show a CARD's mapped column (#184).** The PDF export printed the
  source's first column for every card and ignored `MAPPINGS (VALUE = …)`, so a report with several
  cards on one dataset showed the same number on each. The PDF and Markdown exports now share one
  resolver that follows the browser view: the mapped `VALUE` column, with `LABEL`, `FORMAT`,
  `PREFIX`, `SUFFIX`, `ABBREVIATE`, `DELTA`, `DELTA_LABEL`, `SHOW_GOAL` and `SHOW_PERCENT_OF_GOAL`.
  When `VALUE`, `LABEL`, `DELTA` or `GOAL` names a column the source does not have, the card shows
  an error naming the column and listing the source's columns. Before, Markdown showed the first
  column in its place. The other visuals still render and the export still succeeds, as for any
  visual error, and the PDF export logs the error as a warning. The browser view and the terminal
  renderer are unchanged; see the CARD reference.
