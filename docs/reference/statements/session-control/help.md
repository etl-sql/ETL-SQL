# HELP

Displays authoritative documentation for statements, functions, connectors, `SET` options, visuals, system variables, and `$`-triggered Money Command snippets directly in the CLI, REPL, or editor output pane.

## Syntax

```sql
HELP;
HELP <topic>;
HELP <category> <subtopic>;
```

When a diagnostic lists examples of object kinds, use `HELP CREATE`, `HELP ALTER` or `HELP DROP` to check the statement syntax. Use `HELP SET` for options and variable assignments.

For file commands, use the verb and object. `HELP VERIFY FILE` and `HELP SIGN FILE` open the signature reference. Use `HELP VERIFY INTEGRITY` for the file hash check. `HELP DELETE DIRECTORY` covers both directory deletion and clearing the contents. Bare `HELP MERGE` remains separate from `HELP MERGE FILES`.

The shorter `HELP SET MAX_SMTP_EMAILS` also opens the reference for `MAX_SMTP_EMAILS_PER_SCRIPT`.

## Examples

```sql
-- List top-level help categories
HELP;

-- Exact lookup for a statement, compound keyword, function, connector, or SET option
HELP SELECT;
HELP BULK INSERT;
HELP DATEADD;
HELP SNOWFLAKE;
HELP BATCH_SIZE;
HELP SET BATCH_SIZE;
HELP SET MAX_SMTP_EMAILS_PER_SCRIPT;
HELP SET INTERACTIVE_MODE;
HELP MOVE FILE;
HELP MERGE FILES;
HELP SIGN FILE;
HELP VERIFY FILE;
HELP VERIFY INTEGRITY;
HELP CREATE SSH KEY PAIR;
HELP CREATE PGP KEY PAIR;

-- Category-scoped lookup with runtime metadata
HELP CONNECTION SNOWFLAKE;
HELP FUNCTION DATEADD;

-- Prefix discovery (single match displays directly; multiple matches list exact HELP commands)
HELP DATE;
HELP FUNCTION DATE;
HELP CONNECTION SNOW;

-- List and inspect Money Command snippets
HELP SNIPPETS;
HELP SNIPPETS csv;
```

## Notes

- **Exact match first**: Exact topic, subtopic, function, and connector names resolve before prefix fallback.
- **Bare names and overlaps**: When a bare name exists in several places, the order is the exact top-level page (statement, keyword, or operation), then the `FUNCTION` page, then other category pages, then the runtime registries. `HELP DIRECTORY` opens directory management; `HELP FUNCTION DIRECTORY` opens the table-valued function. A category-qualified form always selects its own category.
- **Every offered command runs**: Each command in a candidate list resolves to the topic beside it. Names that are not single words, such as `SELECT-MODIFIERS`, are offered quoted: `HELP 'SELECT-MODIFIERS'`.
- **Prefix matching**: When no exact match exists, `HELP` performs a case-insensitive prefix search (scoped when a category is given, or unscoped across categories). A single match displays that topic directly; multiple matches print a grouped, sorted, deduplicated candidate list with the exact `HELP` commands to run (capped at 30 entries with the total match count reported).
- **Authoritative Markdown first**: `HELP FUNCTION <name>` and `HELP CONNECTION <name>` display the embedded reference page when present, enriched with the options of a connector and how it stores each type, and fall back to runtime registry descriptions when no reference page exists.
- **Output and credentials**: Embedded reference pages print as written. Runtime registry descriptions, connector option listings, user snippet text, and candidate names are never treated as reference pages: they get full credential redaction. A connector page with runtime options prints the page first and the options after it, each under its own rules. If a runtime description contains something that looks like a credential, it is masked even when it was meant as a label.
- **Exit status**: Unmatched `HELP` queries print clear guidance and available categories and exit with code `0`.
- **Editor presentation**: In VS Code, `HELP` output appears in the results panel; in the TUI, `HELP` output appears in an inline scroll pane.
- See: `LINT`, `SHOW`

## References

- [Statements](../README.md)
- [Snippets (Money Commands)](../../snippets/README.md)
