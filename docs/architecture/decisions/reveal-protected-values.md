# REVEAL: send a protected value on purpose

Status: Declined (Product Owner, 2026-12-22). Protected values stay refused everywhere outside the engine, with no
exception. Nothing here was implemented. The rest of this page is the proposal as it was written.

**Why it was declined:** anyone able to edit a script could add one word and store someone else's password as
plain text. The feature can be added later, but it would be hard to remove once scripts used it.

**What the block does and doesn't do:** it prevents accidental disclosure. It doesn't stop a person who can edit a
script and run it with the secret available. A script can compare a protected value piece by piece and rebuild it,
or send it as a password to a server that person controls. Control over who edits and runs such scripts is what
protects against that.

**Cost accepted:** a value sealed in a script can't be written to a database. The author can pass it at run time as
an ordinary input instead, which isn't masked.

**Also considered: a type or modifier that is encrypted only in the script file** (Product Owner, 2026-12-22). Not
planned. It would show its value at run time, so it raises the same problem: changing `ENCRYPTED` to it in a
`DECLARE` would print the password. If a real need appears, start from these points:

- Lock the encrypted text to its declaration, so that changing the word makes it fail to open.
- Refuse it in credential options. The engine still can't tell that a value is a password.
- Prefer a modifier whose name states the limit, such as `ENCRYPT_IN_FILE_ONLY`, to another type.

Connection details such as a host or path don't need it: a connection option accepts an `ENC:` value directly.

## Problem

From v0.24.0, the engine refuses to write a protected value to a table or file, or to pass it to native SQL.
That prevents accidents, but it also blocks a reasonable use: the author wants the value sealed in the script
file and readable in the database.

The current advice is "don't declare it protected". For a literal, that puts the value back in the script as
plain text, which is the weakness the author wanted to avoid.

## Decision proposed

Refuse by default, as now. Let the author write `REVEAL(...)` at the exact place where the value leaves.

```sql
USE PASSWORD PROMPT;
DECLARE @apiKey ENCRYPTED = 'ENC:...';

INSERT INTO db.dbo.ApiConfig (Name, ApiKey) VALUES ('billing', REVEAL(@apiKey));

EXECUTE db WITH (key = REVEAL(@apiKey))
BEGIN
    UPDATE dbo.ApiConfig SET ApiKey = ?key WHERE Name = 'billing';
END;
```

`REVEAL` is syntax, not a function. The parser accepts it only as the whole expression in these places:

| Place | v0.24.0 |
| :--- | :--- |
| A `WITH` value of `EXECUTE conn ... BEGIN` or `EXEC (...) AT conn` | Yes |
| An argument of a database stored procedure | Yes |
| A value in `INSERT INTO <connection table or file> VALUES (...)` | Yes |
| `UPDATE`, `MERGE`, `INSERT ... SELECT`, `SELECT ... INTO` | Later. Use a native block. |
| `#temp` tables, variables, `PRINT`, `SELECT` output | No |
| Messages, API bodies, paths, external programs, `EXEC` text, `RUN SCRIPT` arguments | No |

Anywhere else it is a syntax error, so no statement runs. The word stays usable as a column or variable name.

**Why not `#temp`:** a revealed value in a temp table is an ordinary value. Any later `SELECT`, report or export
would show it, far from the line that says `REVEAL`. [#321](https://github.com/etl-sql/ETL-SQL/issues/321) should
therefore refuse protected values in `SELECT ... INTO #temp`, with no way round it.

## Rules

1. **Permission.** A setting, `Security:AllowReveal`, decides. Proposed default: on for scripts a person runs from
   the CLI, the terminal UI or an editor; off for the Orchestrator, the Portal and report hosts, where the author
   may not be the person who supplied the value. An organization policy can forbid it everywhere, and local
   settings can't override that.
2. **Check first.** The host checks the setting before the first statement, for the script and every child named
   by a literal path. A child chosen at run time is checked before its first statement.
3. **Record.** Each use logs a security event before the value is sent: script, line, variable name, connection
   and destination. Never the value or its length. If a required audit record can't be written, the value isn't
   sent.
4. **Errors.** A database error can quote what it was sent. When a statement contains `REVEAL`, the engine
   replaces the driver's message with the error type and code.
5. **Previews.** `SET WHAT_IF ON` reports that a value would be revealed, and doesn't open it.
6. **Editor.** The linter shows an information note at each use, and a warning when the host forbids it.

## Limits to state in the documentation

- Once sent, the value belongs to the database. Its logs, backups and users can see it.
- A native block can return the value (`SELECT ?key`). What comes back is an ordinary value and isn't masked.
- `REVEAL` doesn't change `PRINT` or `SELECT @var`. Both stay masked.

## Implementation outline

- A new `RevealCapability` used by one file, added to the list in `ProtectedValueRevealTests`. The native and
  destination checks in `ProtectionBoundary` stay as they are.
- An AST node allowed only in the three places above, with formatter, grammar, completion and `HELP` support.
- The setting in the worker setting catalog, the governance policy registry and the organization policy schema.

## Tests required

- Each allowed place sends the exact value; each forbidden place fails to parse.
- The value appears in no log, profile, error, lineage record, session file or security event, including when
  the database rejects the statement and quotes the value.
- Denied by host setting and by policy, for the script, a literal child and a run-time child, before any effect.
- `WHAT_IF` sends nothing. A failed audit write sends nothing.

## Questions for the security review

1. Is "off by default on hosted services" enough, or should a script also be barred from revealing a value that
   its caller or a run input supplied?
2. Should a native block that contains `REVEAL` be refused `INTO`, so that the value can't come straight back?
3. Is hiding the driver's message enough, or must inner exceptions and connector debug logs be covered too?
4. Does any allowed place copy rows elsewhere, such as quarantine, `OUTPUT` or retry buffers?

## Alternatives considered

- **Allow writes by type** (`ENCRYPTED` may be written, `SECRET` may not). Rejected: v0.24.0 made the types
  aliases, and an accidental copy would look the same as an intended one.
- **A script-wide `SET` option.** Rejected: it hides which line sends the value.
- **No change.** Rejected: it pushes authors to plain text.

## If it misses the freeze

v0.24.0 ships the strict rule and lists this under known issues. `REVEAL` moves to v0.25.0.
