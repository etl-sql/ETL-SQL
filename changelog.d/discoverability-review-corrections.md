### Security
- **HELP documentation trust boundary**: `ILogger.WriteStaticDocumentation` now takes a `TrustedDocumentation` value instead of a string. Trusted status is issued only for text that exactly matches an embedded resource (reference pages and built-in snippets), so user snippet metadata, runtime function and connector prose, runtime option listings, and any edit or combination of embedded text get full credential redaction on both `EngineLogger` and `LoggerService`. Ambiguous `HELP` candidate rows, the snippet list and snippet details no longer bypass redaction. Connector pages with runtime options print the embedded page and the options as separate parts. A runtime description that looks like a credential is now masked even when meant as a label.

### Fixed
- **`HELP DIRECTORY`**: Bare `HELP <name>` opens the exact top-level page again (statement, keyword, operation) before the function page, so `HELP DIRECTORY` is directory management and `HELP FUNCTION DIRECTORY` is the table-valued function. `HELP REPORT` opens the report index.
- **Offered `HELP` commands**: Every candidate command now resolves to its topic. Hyphenated page names such as `SELECT-MODIFIERS` are offered quoted, and a group with no page of its own (`SEND`) offers its sub-topics.
- **Money Command triggers and placeholders**: The loader rejects triggers that are not a single `$` token and placeholders that are empty, whitespace-only, nested or unbalanced, and `HELP SNIPPETS` says why a user file was skipped.
- **Documented example**: `HELP CONNECTION PG` was replaced with `HELP CONNECTION SNOW`.

### Internal
- Added source-to-embedded-to-loaded verification of the built-in snippet catalog, and tests for the HELP trust boundary, HELP resolution compatibility, candidate validity, and table-valued function schema diagnostics.