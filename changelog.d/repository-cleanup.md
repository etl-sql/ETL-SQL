### Internal

- Removed finished agent plans (`docs/superpowers/`), the October 2026 code-review snapshots
  (`review/`), the TUI theme presets committed in `themes/`, and committed run output: a 16 MB
  `.trx` test result, two stress-test result CSVs (64 MB), `manifest_dump.json` and
  `tui-theme.json`. New ignore rules keep them out. The browser asset standard now carries the
  module export and webview CSP rules from the removed browser-split spec.
