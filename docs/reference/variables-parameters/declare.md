DECLARE creates a named variable in the current scope. Variables are scoped to the procedure, script, or block in which they are declared.

Syntax:
  DECLARE @name <TYPE> [INPUT | OUTPUT] [= <value>];

Types:
- **STRING / VARCHAR** — text
- **INT** — whole number
- **DECIMAL / FLOAT** — fractional number
- **BOOL** — TRUE or FALSE
- **DATE / DATETIME** — date/time value
- **RELDATE** — relative date expression resolved at run time (e.g. 'D-1', 'M-1')
- **JSON** — JSON value
- **XML** — XML fragment
- **MARKDOWN** — Markdown text
- **LIST** — list of items; text becomes items, from a JSON array (`'["East, Coast", "West"]'`) or else comma-separated (`'East, West'`)
- **PATH** — file system path (validated and resolved via ResolvePath)
- **MINMAX** — numeric range pair (low, high)
- **ENCRYPTED** — a protected value such as a password, token or API key. See "Protected variables" below.
- **SECRET**, **SENSITIVE** — aliases of ENCRYPTED. They behave exactly the same; existing scripts keep working, but new scripts should write ENCRYPTED.

Modifiers:
- **INPUT** — value can be overridden from the CLI (--var @Name=value) or a calling script (RUN SCRIPT ... WITH)
- **OUTPUT** — value is passed back to the calling script after the procedure completes

```sql
-- Simple variable
DECLARE @threshold INT = 100;

-- Report input parameter (overridable by caller)
DECLARE @start RELDATE INPUT = 'M-1';
DECLARE @end   RELDATE INPUT = 'D-0';

-- Output from a procedure
DECLARE @result_count INT OUTPUT;
```

Use HELP RELDATE for the full relative-date expression syntax.

## Conversion to the type

`DECLARE`, `SET`, `SELECT @name = ...` and `SELECT ... INTO @name` convert the value to the type of the variable. A value that
can't be converted is an error, and the variable does not change. The parameters and results of procedures and functions, and
variables that get an `OUTPUT` value, are converted in the same way.

```sql
DECLARE @count INT = 1;
SET @count = 2.7;        -- 2
SET @count = '15';       -- 15
SET @count = @count / 2; -- 7
```

The length in `VARCHAR(n)` is not applied to a variable: `DECLARE @code VARCHAR(3) = 'abcdef'` keeps all six characters. Use
`LEFT(value, 3)` or `CAST(value AS VARCHAR(3))` to cut text.

## Protected variables

Declare a credential as ENCRYPTED. The `PASSWORD` modifier (`DECLARE @pw VARCHAR PASSWORD = '...'`), SECRET and SENSITIVE give the same protection.

- **In the saved script** — a literal is encrypted to `ENC:...` with the script password when the script is saved (CLI, Portal, VS Code) or first run, and saving asks for that password. With `SET NO_SAVE_SENSITIVE ON`, saving in an editor writes `<secret>` instead. A declaration inside a comment is left as written. In VS Code, the value is encrypted before the file is written once the password is known. On the first save without it, the plaintext is on disk until you enter the password, and stays there, with a warning, if you cancel or encryption fails. VS Code also backs up unsaved text; `ETL-SQL: Insert Encrypted Value` keeps a value out of the editor altogether.
- **On a first run with no password** — if a file still holds a plaintext protected literal and no password is available (no `ETL_SQL_MASTER_PASSWORD`, no `USE PASSWORD`, nobody to answer a prompt), the script stops before its first statement and the file is unchanged. Give the password, or keep the plaintext on purpose with the host setting `Engine:AllowPlaintextSecrets` (or `SET ALLOW_PLAINTEXT_SECRETS ON` where governance allows it); With `SET NO_SAVE_SENSITIVE ON` the script also runs, and the plaintext stays in the file until an editor saves it.
- **While the script runs** — DECLARE decrypts the value, so every use sees the real value: connections, comparisons, building strings.
- **On display** — `PRINT @var`, `eng.variables` and the variables panel show `********`. So does `SELECT @var`, an error message that contains the value, and anything built from it. Nothing turns this off; `SET SHOW_SECRETS ON` was removed in v0.24.0.
- **In diagnostics** — statement text in `eng.profile`, the CLI `--json`/`--perf` output, the REPL and TUI performance views and the verbose log shows `'********'` for the value of a protected DECLARE, of a SET to a protected variable, and of `USE PASSWORD`.
- **Across `RUN SCRIPT`** — a value the child declared protected stays protected in the caller, through `WITH (@child = @caller OUTPUT)` or an implicit `OUTPUT`. A caller variable that was not protected becomes protected and keeps its type; one the child creates gets the child's type.
- **In session checkpoints** — saved only when the host has a key provider to encrypt it with. Otherwise the value is not saved, and `--resume` asks for it again with `--var`.
- **When the session ends** — the value is cleared.

Protection belongs to the value, not to the variable. Anything computed from a protected value is protected too: a copy in another variable, `UPPER(@var)`, a longer string, a value returned through `OUTPUT`. No function or declaration removes it. Giving a protected value to a variable that isn't declared protected logs `PROTECTION_CONFLICT_RETAINED`, and the value stays protected.

A protected value can authenticate a connection, and it can be an encryption key or password. In `CREATE CONNECTION` that means a credential option such as `PASSWORD` or `API_KEY`, or a connection string or URL that contains one. A path, host, database or user name must be public. The engine refuses it where it would leave the engine or become code:

| Error | When |
| --- | --- |
| `PROTECTED_VALUE_TO_DESTINATION` | Writing it to a file, a table (including a `#temp` table), an API body or a message, or using it as a path, host or user name |
| `PROTECTED_VALUE_TO_NATIVE` | Passing it to native SQL, a database procedure or an external program, also as a bound parameter |
| `PROTECTED_VALUE_AS_CODE` | Running text that was built from it with `EXEC` |

None of these messages contains the value. To store or show a value, don't declare it protected.

Protection prevents accidents. It does not stop someone who can edit a script and run it with the secret available: a script can compare a protected value piece by piece and rebuild it, or send it as a password to a server its author controls. Limit who can edit and run scripts that receive secrets, and review those scripts the way you review code that handles passwords.

A value that arrives at run time (an `INPUT` from the CLI, Portal, Orchestrator or `RUN SCRIPT`, or a later `SET`) has no literal to encrypt and never stops a first run; it is protected in the other ways. An `ENC:` value passed in is decrypted the same way. The `ENC:` prefix is recognized in any case.

The script password must be known before an `ENC:` value is declared: put `USE PASSWORD` above the DECLARE, or set `ETL_SQL_MASTER_PASSWORD` for a CLI run. A wrong or missing password stops at the DECLARE with an error that names the variable.

Checkpoints written before v0.24.0 stored protected values as plain JSON. They can't be resumed. Delete old session folders after upgrading.

```sql
USE PASSWORD PROMPT;

-- Written as plaintext; saved as DECLARE @apiKey ENCRYPTED = 'ENC:...';
DECLARE @apiKey ENCRYPTED = 'tok-example-123';

-- Supplied at run time: nothing to encrypt in the file, still masked and cleared
DECLARE @dbPassword ENCRYPTED INPUT;

CREATE CONNECTION wh AS POSTGRES('Host=db;Username=etl;Database=sales;', PASSWORD = @dbPassword);
PRINT @apiKey;  -- prints ********
```

References:
- [Variables and Parameters](README.md)
