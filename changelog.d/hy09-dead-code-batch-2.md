### Fixed

- **Completion offers every registered function.** The editor's completion list came from a fixed
  list of function names, so 32 functions the engine registers, among them `IIF`, `DATEADD`,
  `NOW`, `CONCAT_WS` and `SPLIT_PART`, were never suggested. Completion now also offers the names
  the host's function registry holds, in the VS Code extension, Portal and desktop Studio.
- **Unreadable VS Code formatting settings are reported.** When an `etlsql.format` setting could not
  be converted (for example `indentSize: "abc"`), the language server dropped every client setting
  without a word. It still formats with the fallback options, and now logs a warning that names the
  problem.

### Internal

- **Second dead-code removal batch (HY09).** Removes every private field whose value was never read
  in `src/`: unused loggers and injected services in connectors, engine helpers, language-server
  providers, the Portal reports controller and TUI panels, and copies of values already held
  elsewhere. Constructors lose a parameter only where every caller is in this repository. The
  outbox-pending metrics gauge is created in a static constructor instead of an unread field; a new
  test checks it still publishes. Unused helpers, fields and two test doubles are removed from the
  test projects, among them a telemetry helper left from a test deleted in October. The dead-code
  report now counts CA1812 for `src/` only: it cannot see types created by JSON deserialization or
  dependency injection, which is how test projects create almost all of theirs. In the VS Code
  extension, the unused results-webview components `BubbleGraph`, `ExecutionConsole` and
  `VariablesTab` (superseded by the sidebar explorer) and the unused dependencies
  `@vscode/webview-ui-toolkit`, `framer-motion` and `tailwind-merge` are removed, and symbols used
  only in their own file are no longer exported. The knip baseline is now empty.
