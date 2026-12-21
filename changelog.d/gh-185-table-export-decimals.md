### Fixed

- **PDF and Markdown TABLE exports keep every decimal place (#185).** Both exports rounded every
  non-integer cell to at most two places and dropped trailing zeros, so `19.9950` became `20` and
  `10.50` became `10.5`. Numeric-looking text columns were rounded too, and a column's `FORMAT`
  (`'N4'`, `'F4'`, `'G'`) was ignored. A column without `FORMAT` now shows the stored value, as the
  CSV export does. A column with `FORMAT` is formatted with it (en-US, as in the browser). Reports
  that relied on the two-place rounding to shorten long computed values can add `FORMAT 'N2'`.
