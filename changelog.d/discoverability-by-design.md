### Added
- **Discoverability by Design**: Added as the ninth ETL-SQL product philosophy pillar in `GOALS.md`, aligned `README.md`, and implemented a shared Markdown-first help and declaration resolution layer (`AuthoritativeHelpResolver`, `ScriptDeclarationIndex`) across `HELP`, Language Server hover, TUI contextual help, and Studio Desktop/Portal hover.
- **Prefix discovery in `HELP`**: `HELP <prefix>` and category-scoped `HELP <category> <prefix>` now fall back to case-insensitive prefix matching when no exact match exists — displaying a unique match directly or printing a grouped, sorted, deduplicated candidate list (capped at 30 with total count) with exact `HELP` commands.
- **Embedded `SET` command reference pages**: All `docs/reference/set-commands/set-*.md` pages are now embedded in `ETL-SQL.Core` so `HELP SET <option>` and `HELP <option>` (such as `HELP BATCHSIZE` and `HELP SET DATEFORMAT`) resolve directly from authoritative Markdown.

### Changed
- **Authoritative Markdown-first help**: `HELP FUNCTION <name>`, `HELP CONNECTION <name>`, LSP hover, TUI cursor help, and Studio hover now prefer embedded Markdown reference pages (enriched with runtime connector options where applicable) and fall back to runtime registry strings when no Markdown page exists.
- **Studio variable declaration hover**: Desktop and Portal Studio hover endpoints now pass current-document script context to `LanguageHoverService` via `ScriptDeclarationIndex`, resolving `@variable` declarations within the active document without leaking across documents or sessions.
- **Money Command catalog**: Repaired frontmatter and report-layout syntax in `snippets/page_layout.md` (`$page_layout`), `snippets/page_layout_custom.md` (`$page_layout_custom`), and `snippets/print_layout.md` (`$print_layout`), fixed nested placeholder delimiters in `snippets/gauge.md` and `snippets/kpi.md`, and replaced brittle hardcoded snippet-count assertions with structural catalog validation.

### Fixed
- **Secure static `HELP` rendering**: Added `ILogger.WriteStaticDocumentation` and `SecretRedactor.RedactRuntimeSecrets` so static connector option descriptions (`PASSWORD:`, `PRIVATE_KEY_PASSPHRASE:`) are no longer redacted in `HELP` output while runtime secrets and ordinary log redaction remain fully enforced.
- **`HELP BULK INSERT` mapping**: Preserved compound `Keywords` subtopics in `LanguageHelpRegistry` so both `HELP BULK INSERT` and `HELP BULK` resolve cleanly.
