### Added

- **`TRUE`/`FALSE` in `EXPECT` rules (#167).** `EXPECT = FALSE`, `EXPECT = TRUE` and `TRUE`/`FALSE`
  entries in `EXPECT IN (…)` and `NOT IN (…)` no longer fail at parse time. Before, they needed
  `EXPECT EXPR col = FALSE`. A boolean entry keeps exactly the rows the matching `EXPR` predicate
  keeps: a boolean or text such as `'false'` or `'OFF'` matches, subject to `SET CASE_SENSITIVE`, and
  `0` or `1` does not. `NULL` still skips the rule. Ordering a boolean (`>= TRUE`) and a signed boolean stay
  refused. Stored rule text (`ColumnRuleParser`) accepts the same forms.
