# SET
<!-- SetThresholdStatement -->
Assigns a value to a session variable or changes an engine execution option. All options are session-scoped and reset when the session ends.

## Syntax
```sql
-- Variable assignment
SET @variable = <expression>;

-- Engine option
SET <OPTION> = ON|OFF|<value>;
```

## Subjects

See the [SET Commands index](README.md) for the full list of options with links to individual reference pages.

### Variable Assignment
- **@variable = expression** — assign a value to a session variable.

### Execution Mode
- **WHAT_IF = ON|OFF** — dry-run mode; plan and log without executing DML (default OFF).
- **PROFILING ON|OFF** — collect per-statement timing; view through `eng.profile` (default ON).
- **WITH_PROMPT = ON|OFF** — prompt for confirmation before applying SET operations (default OFF).

### Display & Secret Handling
- **SHOW_SECRETS = OFF** — removed in v0.24.0: `ON` is rejected and `OFF` is a deprecated no-op (alias: `SHOW_PASSWORD`). Protected values are always masked.
- **ALLOW_PLAINTEXT_SECRETS = ON|OFF** — unsafe: keep literal `USE PASSWORD = '...'` in saved source while still encrypting connection secrets (default OFF).
- **NO_SAVE_SENSITIVE = ON|OFF** — scrub secrets and `SENSITIVE`/`ENCRYPTED` literals to `<secret>` placeholders on save (default OFF).
- **NO_SAVE_CONNECTION = ON|OFF** — superset of `NO_SAVE_SENSITIVE`: replace connection details and sensitive literals with placeholders on save (default OFF).
- **CONNECTION_ENCRYPTION = ON|OFF** — encrypt all connection targets and options on save using the script/master password (default OFF).

### Date & Locale
- **DATEFORMAT = 'MDY'|'DMY'** — how slash dates in text are read (default MDY, or `Engine:DateFormat`).
- **WEEK_START_DAY = 'day'** — anchor day for RELDATE week expressions (default Monday).

### Report Properties
- **REPORT <KEY> = 'value'** — report title, branding, and deterministic formatting for a `.rptsql` script. `TIME_ZONE`, `LOCALE`, and `NULL_LABEL` set the formatting every renderer uses. See [SET REPORT](set-report.md).

### Performance Thresholds
- **BATCH_SIZE = n** — rows per remote fetch (default 10,000). `BATCHSIZE` remains a session alias.
- **MAX_GROUPING_SETS = n** — maximum sets per CUBE, ROLLUP or GROUPING SETS operation (default 1,024). `SET_CUBE_LIMIT` updates the same limit.
- **JOIN_SPILL_THRESHOLD = n** — rows before join spills to disk (default 100,000).
- **WINDOW_SPILL_THRESHOLD = n** — rows before window functions spill (default 100,000).
- **TEMP_TABLE_SPILL_THRESHOLD = n** — rows before `#temp` spills to disk (default 1,000,000).
- **EXTERNAL_HASH_PARTITIONS = n** — partitions for spilled hash operations (default 32).
- **EXTERNAL_SORT_CHUNK_SIZE = n** — rows per sort chunk; a sort writes a chunk to disk when it reaches this many rows or the memory budget (default 50,000). There is no separate sort spill threshold.
- **MAX_LAST_RESULT_ROWS = n** — rows in the interactive display buffer (default 50,000).
- **MAX_GENERATE_ROWS = n** — max rows GENERATE may produce (default 1,000,000).
- **MAX_PARALLEL_DEGREE = n** — thread limit for `PARALLEL BEGIN...END` (default: CPU count).
- **FOREACH_PAGE_SIZE = n** — batch size for FOREACH iteration.

### Security Overrides
- **ALLOW_FILE_TYPE_ACCESS = ON|OFF|'.ext'** — allow file extensions outside the global whitelist.
- **ALLOW_FILE_OPERATIONS = n** — override runaway file-op protection limit (default 100).
- **ALLOW_RECURSIVE_LAYERS = n** — set the directory depth limit (default 5). Increases require approved safe zones for the script and local directory.
- **MAX_SMTP_EMAILS_PER_SCRIPT = n** — anti-spam email limit (default 100).
- **MAX_STRING_RESULT_SIZE = n** — maximum string result size in bytes (default 100 MB).
- **REGEX_MATCH_TIMEOUT = n** — regex evaluation timeout in ms (default 1,000).

### Spill Security
- **SPILL_ENCRYPTION = ON|OFF** — encrypt spilled buffers at rest (default ON).
- **SPILL_COMPRESSION = ON|OFF** — compress spilled buffers (default ON).
- The spill serialization format is not a `SET` option: it is the administrator setting `Security:SpillFormat` in appsettings.json (`Arrow`, the default, or `Json`); scripts cannot change it.

## Example
```sql
-- Variable assignment
SET @region = 'North';
SET @cutoff = DATEADD(DAY, -30, GETDATE());

-- Dry-run mode
SET WHAT_IF ON;
DELETE FROM prod.OldOrders WHERE order_date < '2020-01-01';
SET WHAT_IF OFF;

-- Profile a slow query
SET PROFILING ON;
SELECT region, SUM(amount) FROM prod.Sales GROUP BY region;
SELECT * INTO #timing FROM eng.profile;
SET PROFILING OFF;
SELECT * FROM #timing ORDER BY duration_ms DESC;

-- Raise spill threshold before a known large join
SET JOIN_SPILL_THRESHOLD = 500000;
```

## References
- [SET Commands Index](README.md)
- [SET REPORT](set-report.md)
- [Configuration Settings Reference](../../administration/platform/appsettings-reference.md)
