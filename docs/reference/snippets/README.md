# Snippets

Snippets are reusable autocomplete templates for ETL-SQL scripts and Report-SQL reports. They appear in the TUI, VS Code language server completions, and `HELP SNIPPETS`.

## Built-In Snippets

Built-in snippets live in the repository root:

- [`/snippets`](../../../snippets/README.md)

They are product resources rather than normal documentation pages. The build embeds `snippets/*.md` into `ETL-SQL.Core` under `Resources/Help/Snippets`, where the runtime snippet library loads them.

## User Snippets

Teams can add their own snippets by setting `Snippets:UserSnippetsPath` in configuration:

```json
{
  "Snippets": {
    "UserSnippetsPath": "C:\\SharedConfig\\etlsql-snippets"
  }
}
```

Each file in that directory uses the same Markdown format as built-ins: YAML frontmatter followed by the snippet body.

```markdown
---
trigger: $mysnippet
label: My Custom Snippet
description: Inserts a team-standard query pattern
---
SELECT «ColumnName»
FROM «TableName»;
```

User snippets with the same trigger as a built-in override the built-in version. Restart the application after changing the configured snippet directory.

## Frontmatter

- **trigger** - Completion trigger. A single token: `$`, then a letter, then letters, digits, `_` or `-`. A user snippet with any other trigger is skipped, and `HELP SNIPPETS` lists the file with the reason.
- **label** - Short title shown in completion lists.
- **description** - One-line explanation shown with the completion.

## Placeholders

Placeholders use French quotation marks:

```text
CREATE CONNECTION «ConnName» AS MSSQL(
  SERVER = '«server»',
  DATABASE = '«database»'
);
```

The editor behavior after accepting a Money Command (`$trigger`) depends on the host:

- **VS Code (ETL-SQL Tools)**: Converts `«placeholder»` markers into LSP snippet tab stops (`Tab` / `Shift+Tab` to cycle and overwrite).
- **TUI**: Enters snippet mode, selects the first `«placeholder»`, and cycles with `Tab` / `Shift+Tab` (`Esc` to exit).
- **ETL-SQL Studio (Desktop and Portal)**: Inserts the visible `«placeholder»` markers directly into the script for manual editing. Interactive tab-stop cycling in Studio is planned separately.

## Maintenance Notes

- Keep `/snippets` as the source of truth for built-ins.
- Do not edit generated resource copies under build output folders.
- The old physical folder `src/ETL-SQL.Core/Resources/Help` has been retired. The build now embeds the files from the `/snippets` root directory and the `docs/reference/` directory directly.

## References

- [Autocomplete Snippets Source](../../../snippets/README.md)
- [Configuration Settings](../../administration/platform/appsettings-reference.md)
- [Help Statement](../statements/session-control/help.md)
- [Help and Snippet Standards](../../architecture/standards/help-and-snippet-standards.md)
