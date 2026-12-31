# SQLITE

Connects to local or in-memory SQLite databases using the lightweight Microsoft.Data.Sqlite driver.
Supports local transactions, schema inspection, and data loading.

Aliases: `SQLITE3`

## Options

| Option | Description | Mandatory |
| :--- | :--- | :---: |
| `DATABASE` | File path to the SQLite database or `:memory:` | Yes (structured form) |
| `MODE` | SQLite open mode (`ReadWriteCreate`, `ReadWrite`, `ReadOnly`, `Memory`). Use `'ReadOnly'` to reject writes. | No |
| `JOURNAL_MODE` | SQLite journal mode applied on every connection open (`DELETE`, `TRUNCATE`, `PERSIST`, `WAL`, `MEMORY`, `OFF`) | No |
| `BUSY_TIMEOUT_MS` | Non-negative lock wait timeout in milliseconds (`PRAGMA busy_timeout`) applied on every connection open | No |
| `TIMEOUT_SECONDS` | Command/query execution timeout in seconds (default: `30`) | No |
| `TABLE` | Default table context for unqualified operations | No |

> [!NOTE]
> Use either structured options (`DATABASE`, `TIMEOUT_SECONDS`, `TABLE`) or a positional
> connection string (`'Data Source=...;Mode=ReadOnly;'`), not both.

> [!IMPORTANT]
> SQLite files are not encrypted by this connector. Protect sensitive databases with filesystem and
> volume encryption. `PASSWORD` is intentionally unsupported because the shipped native SQLite library
> is not SQLCipher.

## Authentication

SQLite is an embedded, file-based database with no username/password authentication:
- **File System Permissions**: Access is governed by local file system permissions of the executing process. Avoid embedding sensitive paths inline by using `'${SQLITE_DB_PATH}'` (with `Security:AllowedEnvVars`), `'SECRET:...'`, or `'ENC:...'`.
- **Read-Only Mode**: Set `MODE = 'ReadOnly'` in the structured form or pass `Mode=ReadOnly;` in the positional connection string form to prevent any disk modifications.

## Examples

```sql
-- Standard unencrypted in-memory database
CREATE CONNECTION local_mem AS SQLITE(DATABASE=':memory:');

-- Standard unencrypted file-based database using an allow-listed environment variable (Security:AllowedEnvVars)
CREATE CONNECTION local_db AS SQLITE(DATABASE='${SQLITE_DB_PATH}', JOURNAL_MODE='WAL', BUSY_TIMEOUT_MS=5000, TIMEOUT_SECONDS=30);

-- Structured read-only connection
CREATE CONNECTION ro_db AS SQLITE(DATABASE='data/legacy.db', MODE='ReadOnly');

-- Traditional connection string form (read-only mode)
CREATE CONNECTION legacy_db AS SQLITE('Data Source=C:\Data\legacy.db;Mode=ReadOnly;');
```

### In-memory databases

`:memory:` gives each connection its own empty database. Its tables stay until the connection is dropped or replaced, or the
session ends. A saved session does not contain them. For tables that only ETL-SQL uses, a `#temp` table is simpler.

```sql
CREATE CONNECTION scratch AS SQLITE(DATABASE=':memory:');
EXECUTE scratch BEGIN CREATE TABLE t (id INTEGER, name TEXT); END
INSERT INTO scratch.t VALUES (1, 'Ada');
SELECT id, name FROM scratch.t;
```

## EXECUTE Blocks

```sql
CREATE CONNECTION local_db AS SQLITE(DATABASE = 'data/sales.db');

DECLARE @region VARCHAR(20) = 'West';
EXECUTE local_db INTO #west WITH (@region, 100)
BEGIN
    SELECT region, SUM(amount) AS total FROM sales WHERE region = ?1 GROUP BY region HAVING SUM(amount) > ?2;
END
```

- `?`, `?1`, `?2` and `@p0` markers bind as SQLite parameters. A `?` in a string, a
  `[bracketed]` or `` `backtick` `` identifier, or a comment is left alone.
- A whole number binds as `INTEGER` (`typeof(?1)` is `integer`), so `LIMIT ?1` and `id = ?1`
  work. A number with a fraction, such as `2.5`, still arrives as `TEXT`; SQLite converts it in
  arithmetic and against a numeric column. Write `CAST(?1 AS REAL)` where no column decides the
  type. This applies to `EXECUTE` blocks and `EXEC (...) AT`, not to queries ETL-SQL compiles.
- `INTO` takes a `#temp` table. `INTO local_db.t` is refused before anything is sent.
- Every rowset of a block is read, so `INTO` takes the last `SELECT`.
- A relative `DATABASE` path resolves against the folder of the script.
- Re-running `CREATE CONNECTION` in an interactive session (VS Code, the TUI) reopens the same
  database; change `DATABASE` in the re-run to point the connection at another file.

## Values that don't fit their column

SQLite lets a column hold any kind of value, whatever type it declares. An `INTEGER` column can hold `abc` or `12.5`.
ETL-SQL reads such a value as it is and gives one notice for each table and statement:

```text
SQLITE_TYPE_MISMATCH: Table t holds values that don't fit their column. In 3 row(s) read: n (INTEGER) has text (1), numbers with a fraction (1). ...
```

The notice never shows a value, because the output of a run can be read by more people than the table. It counts the
rows that the statement read, so a query that stops early may count fewer. The connector reads whole rows, so the notice
can name a column that the query doesn't use.

| Declared type | Values that fit |
| :--- | :--- |
| `INTEGER`, `INT`, `BIGINT` and the other integer types | Whole numbers of 64 bits |
| `REAL`, `FLOAT`, `DOUBLE` | Numbers |
| `DECIMAL`, `NUMERIC`, `MONEY` | Numbers, and text that is a number |
| `BOOLEAN`, `BIT` | 0, 1, `true` and `false` |
| `DATE`, `DATETIME`, `TIMESTAMP` | Text that ETL-SQL reads as a date. A number, such as a Unix time, gives the notice |
| `TIME` | Text that ETL-SQL reads as a time |
| `TEXT`, `VARCHAR`, `CHAR` | Everything but binary data |

Other types, such as `GUID` or `BLOB`, and columns without a type are not checked. Neither are the length of text, the
digits of a `DECIMAL` and the range of a small integer type: SQLite ignores them for every table. An `EXECUTE` block
gives the notice for a column that it returns as stored, not for an expression.

Convert the values before you compare or write them:

```sql
-- NULL where the value is not a number. The fraction is kept.
SELECT id, TRY_CAST(n AS DECIMAL(10, 2)) AS n INTO #clean FROM local_db.t;

-- The rows to correct in SQLite.
EXECUTE local_db INTO #wrong BEGIN SELECT id, n, typeof(n) AS kind FROM t WHERE typeof(n) <> 'integer'; END
```

Without a conversion, an `INT` column of a temporary table refuses text and drops a fraction. `MIN`, `MAX` and
`ORDER BY` put numbers before text, and `SUM` stops at text.

## Minimal Execution Profile

SQLite has no exact decimal type. `DECIMAL`, `NUMERIC` and `MONEY` column declarations are only an
affinity: SQLite stores each value as `INTEGER`, `REAL` (a double), `TEXT`, `BLOB` or `NULL`, and its
casts, arithmetic and aggregates work in 64-bit integers or doubles. It compares values by storage
class, affinity and collation, where ETL-SQL compares number-like text as a number and text without
regard to case. The same query can therefore return different rows in SQLite and in ETL-SQL.

ETL-SQL runs SQLite with a **minimal execution profile**: SQLite stores and returns rows, and ETL-SQL
evaluates every query itself. ETL-SQL never compiles a query into SQLite SQL on its own; SQLite runs
only the SQL you write in `EXECUTE`. Every statement on a SQLite connection takes one of three routes:

| Route | Statements | What you get |
| :--- | :--- | :--- |
| **Engine** | `SELECT`, `SELECT ... INTO`, `INSERT`, `FOREACH`, joins with other connections | The connector reads the stored rows, or writes the rows ETL-SQL computed, with simple parameterized SQL; ETL-SQL evaluates conditions, functions, aggregates, ordering and limits |
| **Refused** | `UPDATE`, `DELETE`, and the writes listed under [What is refused](#what-is-refused) | An error before anything is written: no row changes, no trigger, no cascade, no truncation. `SET WHAT_IF ON` reports the same refusal |
| **`EXECUTE`** | `EXECUTE local_db BEGIN ... END`, `EXEC ('...') AT local_db` | SQLite runs your SQL as written, with SQLite's semantics; ETL-SQL does not check it |

A refusal is an ordinary statement error with a diagnostic code `ETLSQL-SQLITE-PROFILE-<rule>`: `BEGIN
TRY ... BEGIN CATCH` catches it, and an open transaction stays open for your `COMMIT` or `ROLLBACK`.
The run's plan decisions record it as a `SqlPushdown` decision with outcome `Rejected`; the decision
and the message never contain the query text, names or values.

Running in the engine cannot restore precision a value lost before it was read: a `REAL` value is
already a double in the file. Store exact decimals as `TEXT`.

### Table names

The connector reads and writes one table name. Write it as `local_db.orders`, or bracketed when it has
spaces, dots or keywords (`local_db.[order lines]`, `local_db.[aux.y]`). A schema or database part
(`local_db.main.orders`, `local_db.aux.orders`) is refused with `ETLSQL-SQLITE-PROFILE-QualifiedName`,
because the connector would fold it into a different name. To reach an attached database, use
`EXECUTE`.

### What is refused

| Statement on a SQLite connection | Code | Instead |
| :--- | :--- | :--- |
| `UPDATE`, `DELETE` (any form, in or out of a transaction) | `Mutation` | `EXECUTE local_db BEGIN UPDATE ... END` |
| `INSERT OR REPLACE` into a SQLite table | `Replace` | `EXECUTE` with SQLite's `INSERT ... ON CONFLICT` |
| A schema- or database-qualified name | `QualifiedName` | A plain or bracketed table name, or `EXECUTE` |
| `SELECT ... INTO` a SQLite table, whatever the query reads (a temporary table included) | `PersistentDestination` | None that replaces the rows: `INSERT` appends them. Use `EXECUTE` for SQLite's own statements |
| `TRANSFORM` into a SQLite table, from any source | `PersistentDestination` | `TRANSFORM` into a temporary table; `INSERT` from it appends |
| `GENERATE`, `GENERATE CALENDAR` or `COMPARE DATASETS` into a SQLite table | `PersistentDestination` | Write into a temporary table; `INSERT` from it appends |
| `EXEC ... AT ... INTO`, `EXECUTE ... INTO` or a remote block's `INTO` naming a SQLite connection's table | `PersistentDestination` | `INTO` a temporary table; `INSERT` from it appends. The native statement is not sent when the `INTO` is refused |
| `SELECT ... INTO` another persistent table or file, when the query reads SQLite | `PersistentDestination` | Compute into a temporary table, then write the destination from it |
| `INSERT ... SELECT` into a persistent table or file, when the query reads SQLite, unless every condition below holds | `PersistentDestination` | Same |
| `TRANSFORM` into another persistent table or file, when its source reads SQLite | `PersistentDestination` | Same |
| `FOREACH` over a query that reads SQLite, when its body may change the table it iterates, or calls a procedure or `EXECUTE` | `PagedIteration` | Iterate a temporary copy |

"Reads SQLite" covers the whole statement, wherever the read is: a join, a subquery, a view, a
function body, or an `EXEC ... AT` source.

`PersistentDestination` comes from two different rules. The **destination rule**: `SELECT ... INTO`,
`TRANSFORM`, `GENERATE`, `GENERATE CALENDAR`, `COMPARE DATASETS` and `EXEC`/`EXECUTE ... INTO` would
empty a SQLite table before the new rows exist, so they are refused whatever they read; ETL-SQL does not replace the rows of a SQLite table. The **source rule**: a statement that
reads SQLite does not write another persistent destination, except as described below. A temporary
table answers the source rule only: from it, `INSERT` appends to a SQLite table.

An `INSERT ... SELECT` whose query reads SQLite may write a persistent table only when the destination
is a SQLite table, **no transaction is open**, and the statement has no `OUTPUT` clause and no
data-quality rules (`EXPECT`). The connector then writes every row in a SQLite transaction of its own
and rolls it back on any failure: a conversion error part way, a `UNIQUE ... ON CONFLICT FAIL`
violation, a trigger that raises `FAIL`, or cancellation leaves the destination as it was. A trigger
that raises `IGNORE` skips its row, as SQLite declares. Inside a transaction the rows would join the
open transaction instead, so a failure part way could leave the rows written so far for your `COMMIT`;
that form is refused.

`TRANSFORM` empties its target before the result exists. On SQLite that is a `DELETE` of its own,
which fires the table's delete triggers and `ON DELETE` foreign-key actions on other tables, and the
result is then written a batch at a time, so a failure part way, or cancellation, would leave the
table empty or part written. A `TRANSFORM` into a temporary table is not affected.

```sql
-- Refused: SELECT ... INTO a SQLite table would empty it first (refused from a temporary table too).
SELECT id, total INTO local_db.archive FROM local_db.orders WHERE status = 'paid';

-- The documented route: compute in a temporary table, then append it.
SELECT id, total INTO #paid FROM local_db.orders WHERE status = 'paid';
INSERT INTO local_db.archive (id, total) SELECT id, total FROM #paid;
```

Appending rows that do not come from SQLite (`INSERT` from a temporary table, another connection,
`VALUES`) is not affected, in or out of a transaction. Inside an active enlisted SQLite transaction those rows join that
transaction: `ROLLBACK`, or an error that ends the script, undoes them. ETL-SQL makes no all-or-none
promise for a single `INSERT` beyond the cases above.

#### Data-quality status updates

An `UPDATE` of the data-quality status column (`__dq_status`) is an `UPDATE`, so it is refused on a
SQLite table. **Temporarily unavailable on SQLite tables:** data-quality status updates, `REPLAY
QUARANTINE` of a SQLite-hosted quarantine table, and the Portal's steward disposition of rows in one.
The Portal may accept such a disposition request, which then fails when the worker runs it. Keep
quarantine tables in temporary tables (`#q`) or datasets, where status updates work as before.

### FOREACH

`FOREACH` over a SQLite query streams the rows through the engine one at a time; `BREAK` and
cancellation stop it without reading the rest. There is no paged mode on SQLite: a body that may
change the iterated table is refused before it runs once (see above), and `SET FOREACH_PAGE_SIZE`
does not page a SQLite list. A body that writes other tables streams as usual. Copy the list into a
temporary table first when the body must write the table it iterates:

```sql
SELECT id INTO #ids FROM local_db.orders WHERE status = 'open';
FOREACH @o IN (SELECT id FROM #ids ORDER BY id)
BEGIN
    INSERT INTO local_db.orders (parent_id, status) VALUES (@o.id, 'follow-up');
END;
```

### Before and after

What the minimal profile (#188) changed on a SQLite connection:

| Construct | Before | Now |
| :--- | :--- | :--- |
| Any `SELECT`, `SELECT ... INTO #t`, streaming `FOREACH` | Native when it compiled | Engine |
| Same-connection `INSERT ... SELECT` | Native | Engine (the rules above) |
| `UPDATE`, `DELETE` | Native when it compiled, else whole-table rewrite | Refused |
| `INSERT OR REPLACE` | Plain `INSERT` (a conflict failed) | Refused |
| `local_db.main.t`, `local_db.aux.t` | Read or wrote another table (`"main.t"`) | Refused |
| `SELECT ... INTO` a persistent destination from a SQLite query | Destination emptied first | Refused before truncation |
| `SELECT ... INTO` a SQLite table from a temporary table or another source | Destination emptied first, then written | Refused before truncation |
| Persistent `INSERT ... SELECT` from SQLite inside a transaction | Partial rows could remain | Refused |
| `TRANSFORM` into a SQLite table, or into a persistent destination from SQLite | Target emptied first, then written a batch at a time | Refused before anything is read or written |
| `GENERATE`, `GENERATE CALENDAR`, `COMPARE DATASETS` into a SQLite table | Table emptied first, then written a batch at a time | Refused before the table is touched |
| `EXEC`/`EXECUTE ... INTO` a SQLite connection's table | Native statement run, then the table emptied and loaded | Refused before the native statement is sent |
| Paged `FOREACH` over SQLite | Native pages | Refused when the body may change the iterated table |
| `COUNT(DISTINCT ...)`, `COUNT_BIG`, `BETWEEN`/`IS NULL` with variables, `ORDER BY 1` | SQLite's results or errors | ETL-SQL's results |

### Performance

Every query reads the rows it names from SQLite (every row, since filters, joins and aggregates are
applied in ETL-SQL) and evaluates them locally. For large tables, pre-filter inside `EXECUTE`
(`EXECUTE local_db INTO #recent BEGIN SELECT ... WHERE id > ?1 END`). No formal performance run was
made.

### EXECUTE blocks

An explicit `EXECUTE local_db BEGIN ... END` block runs in SQLite exactly as written, with SQLite's
own comparisons, arithmetic, collations and casts. ETL-SQL does not check that SQL and makes no promise
that its result matches what the same statement would do in ETL-SQL. Use it when SQLite's behavior is
what you want, including for the refused cases above.

```sql
-- amount is stored as TEXT ('123456789012.3456'): the sum is exact because it runs in the engine.
SELECT SUM(CAST(amount AS DECIMAL(18, 4))) AS total FROM local_db.sales;

-- SQLite semantics, explicitly: case-sensitive text comparison, run as written.
EXECUTE local_db BEGIN UPDATE orders SET flag = 'void' WHERE status = 'cancelled'; END
```

## Write Path & Transactions

- **Bulk / write path** — Cross-source `INSERT INTO` runs a single prepared parameterized `INSERT INTO ... VALUES ($p0, ...)` per row inside one transaction (either the active engine transaction or a local `SqliteTransaction` created for the write call). `INSERT INTO ... SELECT` from the same connection is evaluated in the engine and written the same way (see [What is refused](#what-is-refused)). When the engine replaces a table's contents instead of appending, it runs `DELETE FROM` (SQLite has no native `TRUNCATE TABLE`) inside the same transaction before inserting. ETL-SQL has no `COPY INTO` statement: to reload a table, run `TRUNCATE TABLE` (carried out as `DELETE FROM`) and then `INSERT INTO`.
- **Integer values** — ETL-SQL holds integers as exact decimals. The connector binds each value by the declared type of the column it writes:
  - **`INTEGER` or `NUMERIC` affinity** (`INT`, `BIGINT`, `NUMERIC`, `DECIMAL(p,s)` and other non-text, non-floating types): a value with an integer value is written as that exact 64-bit integer, which is what SQLite's affinity stores. A value outside the 64-bit range is refused, and nothing from that write is kept.
  - **`REAL` affinity:** an integer that a double cannot hold exactly is refused rather than rounded.
  - **Text and untyped columns:** the value is written as given, so `CAST(5 AS INT)` is stored as the text `5.0`.

  Before this, a value above 2^53 written to an `INTEGER` column was stored as a different integer, with no error.
- **`MERGE` behavior** — Engine-emulated. `MERGE` against a `SQLITE` target evaluates in bounded engine memory and rewrites the target via `DELETE FROM` + parameterized `INSERT` inside a transaction. For larger tables, load `#delta` into a staging table and run SQLite's native `INSERT INTO ... ON CONFLICT (...) DO UPDATE SET ...` inside `EXECUTE local_db BEGIN ... END`.
- **Transactions** — Full `ITransactionalDataSource` support (`BEGIN TRANSACTION` / `COMMIT` / `ROLLBACK`). SQLite is **single-writer**: only one writer transaction can hold the database lock at a time, so keep write transactions short to avoid `SQLITE_BUSY`.
- **`WHAT_IF` behavior** — Under `SET WHAT_IF ON`, `WriteBatches` and `TruncateAsync` return without modifying the database file, and `EXECUTE` blocks log their SQL without executing it. A statement the profile refuses is refused under `WHAT_IF` too.
- **Idempotent-load pattern** — Put the native `INSERT ... ON CONFLICT DO UPDATE` (or `DELETE` + reload of a partition key) and SQLite's own `BEGIN; ... COMMIT;` inside one `EXECUTE local_db BEGIN ... END` block. An ETL-SQL `BEGIN TRANSACTION` covers engine writes such as `INSERT INTO local_db.t` and native blocks alike once the connection is enlisted in the active SQLite transaction: `ROLLBACK` undoes both. Inside such a transaction, leave SQLite's own `BEGIN; ... COMMIT;` out of the block; a native `COMMIT` there is an error.

## Troubleshooting

- **Database Locked (SQLITE_BUSY)**: Multiple processes or connections writing concurrently. Set `BUSY_TIMEOUT_MS` (e.g., `5000`) and `JOURNAL_MODE='WAL'` on `CREATE CONNECTION` so writers wait instead of failing immediately, and keep write transactions short.
- **File Not Found**: Verify path with `IExecutionContext.ResolvePath()`. Relative paths resolve against script root.
- **Permissions Error**: Ensure write access to directory for WAL journal files.

## References

- [Database Connectors](README.md)
- [Connectors](../README.md)
