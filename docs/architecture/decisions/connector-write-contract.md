# How connectors write: one contract

**Status:** approved by the Product Owner on 23 December 2026, including the trade-offs and "Telling the script author".
Parts 1, 1a and 2 are being built for v0.24.0.

## Why

A connector describes how it writes through five marker interfaces and a flag on file connectors. MySQL carries three of
the markers. A connector without any is emptied and then filled, so a failure leaves it empty. Nobody is told.

A connector also can't be asked to change some rows. It runs the SQL statement itself, or the engine reads the whole
table and writes it back. `MERGE` works out which rows to add, update and delete, then throws that list away. That
rewrite caused the data loss in #341, and #260 needed separate work in seven connectors to make it safe.

If this continues, each new case adds another exception. The aim is a design like a plug-in system: **adding a connector
needs no change in the engine.**

## Goals

- The engine hands every connector the same actions and data in one standard format.
- The connector owns everything about its system: types, formatting, locks, row identity and how to write.
- A connector refuses what it can't do correctly. It never guesses, and never loses data silently.
- Every connector passes the same tests.

**Not goals:** loading connectors from outside the product, a marketplace, a promise to keep the interface stable for
others, or changing how connectors read.

**It has failed if** the engine gains a check for a connector by name, a connector can skip a security rule, or a script
loses data without an error.

## Approaches

| Approach | Trade-off |
| :--- | :--- |
| A. Keep the markers and add one per case | Least work now. The exceptions keep growing |
| **B. Connectors declare how they write, and accept row changes (chosen)** | Touches every writable connector, but one at a time |
| C. Separate reading from writing in every source | Cleanest. Changes every source, including dozens inside the engine, for no extra safety |

The Product Owner chose B on 23 December 2026.

## Who owns what

| Engine | Connector |
| :--- | :--- |
| What the SQL means, and which rows change | How a change is written |
| One set of value types | Converting them to and from its system |
| Memory limits and the encrypted temporary store | Locks, transactions and staging |
| Permissions, secrets, `WHAT_IF`, and the record of every write | What it must refuse, and what to use instead |

The last engine row can't be handed over. Every action still goes through `MutationGuard`, so no connector can skip it.

## The contract

### 1. Declare

```csharp
public sealed record WriteContract(ReplaceMethod Replace, ChangeMethod Change)
{
    public bool KeepsQueryColumns { get; init; }
    public bool AppendsInOneCall { get; init; }
    public bool ExactColumnNames { get; init; }
    public NativeChanges Native { get; init; }
    public IReadOnlyList<WriteNotice> Notices { get; init; }
}

public enum ReplaceMethod { Undeclared, NotSupported, Sends, Staged, Transaction, EmptyThenFill }
public enum ChangeMethod  { Undeclared, NotSupported, ByRow, CheckedRewrite, Rewrite }   // ByRow arrives with part 3
[Flags] public enum NativeChanges { None, UpdateAndDelete, Merge }
```

The declaration is on the connector itself, not on an open connection, so the editor can read it without connecting:

```csharp
public interface IConnector
{
    WriteContract DescribeWrites(IReadOnlyDictionary<string, string> options);   // the options of CREATE CONNECTION
}
```

The default is `Undeclared`, which the engine refuses. A test fails for any registered connector that leaves it there.

- `EmptyThenFill` names the unsafe method, so that it is visible. No database uses it: the Product Owner decided in #260 to
  refuse it. Snowflake and BigQuery declare `WriteContract.RefusesReplacement`. The mock connection still uses it.
- `Sends` is for e-mail and webhooks: each row is sent, so there is nothing to replace.
- `Native` names the statements that the database runs itself. It replaced a check for SQL Server in `MERGE`, and keeps the
  linter quiet when nothing is rewritten.
- `AppendsInOneCall` keeps a rule for MySQL that `BULK INSERT` used to find with a marker interface.
- `ExactColumnNames` is for a database that stores names in a case of its own, such as PostgreSQL. The engine then writes
  the stored name, and stops if there is none or more than one.
- `Rewrite` writes the whole table back without noticing another session's changes. Files use it.
- The declaration says what a connector can do. It may still refuse one table, as ODBC does for MyISAM.

### 2. Three actions

| Action | The connector receives | It promises |
| :--- | :--- | :--- |
| Add rows | Batches of rows | As today |
| Replace everything | Batches of rows | The whole new result, or the old rows |
| Change rows | A list of changes | All of the changes, or none |

One service in the engine picks the action. Statement handlers never look at the connector.

### 3. Change rows

```csharp
public interface IRowChanges : IDataSource
{
    Task<bool> CanChangeByRowAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<string>> GetColumnsForChangeAsync(CancellationToken cancellationToken);
    IAsyncEnumerable<KeyedBatch> ReadForChangeAsync(IReadOnlyList<string> columns, int batchSize, CancellationToken cancellationToken);
    Task<WriteResult> ApplyAsync(IAsyncEnumerable<RowChange> changes, CancellationToken cancellationToken);
}

public sealed record KeyedBatch(DataTable Rows, IReadOnlyList<RowKey> Keys);   // one key for each row
public sealed record RowKey(object Id, string Version);
public sealed record RowChange(RowChangeKind Kind, RowKey? Key, IReadOnlyDictionary<string, object?> Values);
```

- **The key belongs to the connector.** `Id` might be a primary key, a MongoDB `_id` or a Neo4j element id. The engine
  never reads the key, only hands it back.
- **`Values` holds only what the statement sets.** Relationships, labels, nested documents and unknown fields are never
  touched, because they are never written.
- **`Version` is a fingerprint of everything in the row**, also of what no column shows. The connector locks the row,
  compares it, and fails with `DESTINATION_CHANGED` if it differs or is gone. (The approved sketch handed back the whole
  row as it was read. That misses a property outside the schema sample, takes more space, and some values, such as a
  Neo4j date, can't be saved to disk.)
- **The columns are complete.** A statement chooses rows by what it reads, so a sample is not enough: `DELETE … WHERE x IS
  NULL` would take rows that do have an `x`. If a row has something that is not among the columns, the read fails.
- **`CanChangeByRowAsync` answers for one table.** It says no for a MongoDB server without transactions, and for a table
  without a usable key. Such a table keeps the checked rewrite.
- **SQL databases share one implementation**, `RowChangeSql` (#635). `Id` holds the values of the primary key, and `Version`
  is computed from `SELECT *`. A key counts as usable only if its value can be read and sent back without a change, so
  a table with a floating-point key keeps the checked rewrite. The connector supplies the lock syntax and the parameters,
  which convert a value as its `INSERT` does.
- **Deletes come first, then updates, then inserts**, so `MERGE` can replace a row by another with the same key.
- **`TRANSFORM` of its own target keeps the checked rewrite.** It computes the whole table, not single changes.
- **The engine saves the list of changes first**, in the encrypted store when it is large. Locks are held only for the
  write.
- **Rows change one after another**, so a statement that swaps two keys fails. The rewrite could do that. Refusing it is the
  safe side, and PostgreSQL and MySQL refuse it in a statement of their own, too.
- **Without a usable key**, a table keeps the checked rewrite from #260. If that would lose data, it is refused.

### 4. Values

**A connector writes a value faithfully in its system's normal format, or refuses it.**

- **Faithful** means that no information is lost. Text is the normal way to store a date in a CSV file, so the FLATFILE
  connector sees a date and writes it as text. That is correct.
- **Neo4j has date types**, so writing a date as text is a defect in that connector.
- **A number** may be stored in another numeric type if it converts back to the same number. Neo4j has no exact decimal:
  `0.1` converts back and is accepted. A decimal with too many digits is refused.
- **The refusal** is `VALUE_NOT_STORABLE`. It names the column, the row number and the type, but not the value, which may
  be confidential. The script can choose a form itself, for example with `CAST(x AS VARCHAR)`.
- **Each connector page lists** how it stores every ETL-SQL type.

A refusal means "not correct yet". Lifting one later doesn't break a script.

## Telling the script author

A connector should say "I can't do that", or "I can, but this happens", as early as it can know.

### What exists today

- Connectors list words that their database doesn't accept. PostgreSQL lists `TOP`, for example, and the linter warns about
  it. Connectors also list their connection options, and the linter checks those.
- The linter runs in every editor, in the Portal, and before a run in the CLI and the Orchestrator. **An error from it
  stops the run before it starts.**
- **Nothing covers writing.** The linter gives the same warning for every `UPDATE`, `DELETE` and `MERGE`, whatever the
  connector. No connector can say anything about types or data loss.
- Each connector also lists the functions and keywords that it supports. No product code uses those lists.
- A write returns nothing. The engine can't tell whether all rows arrived.

### Three moments, one format

```csharp
public sealed record WriteNotice(WriteAction Action, NoticeLevel Level, string Code, string Text, string? Instead);
public enum NoticeLevel { Refused, Notice }
```

| Moment | The connector knows | How it answers | If it can't do it |
| :--- | :--- | :--- | :--- |
| **Writing the script** | Its own abilities and the connection's options | `DescribeWrites`, read by one linter rule | A linter error, so the run doesn't start |
| **Before the statement changes anything** | The real table, its column types and the columns to be written | `CheckAsync(WritePlan)` returns notices | The statement fails, nothing changed |
| **While writing** | Each value, and what the system confirmed | It throws, or returns `WriteResult` | Everything is undone, and the statement fails |

- **One rule serves every connector.** It has no connector names, and a new connector needs no new rule.
- **The first moment is a help, not the guarantee.** The linter can't always know the connection, for example when a script
  builds it from a variable. It reports an error only when the statement can never work there. The later two always apply.
- **`WriteResult` says how many rows the system confirmed**, and how many were skipped because an option asks for it. If
  that doesn't match the rows the engine sent, the statement fails. This catches a quiet failure that nobody foresaw.
- **`WHAT_IF`** runs the second check and shows its notices.
- **A notice is shown once per statement**, in the run's output and the job history. It never contains a value.
- **Built in part 2a (#633):** `WritePlan` holds only the action so far. The columns and their types come with the rule for
  values, which is the first to need them. An index with `IGNORE_DUP_KEY = ON` counts as an option that asks for rows to be
  skipped, except when a statement rewrites the table. A statement that the database runs itself has no `WriteResult`.
- **The same code** is used at all three moments and on the connector's page, so a message can be looked up.

Examples:

| Script | Connector's answer | When |
| :--- | :--- | :--- |
| `MERGE` into Kafka | Refused: messages can't be changed after they are sent | Writing the script |
| `UPDATE` on MongoDB, `PARSE_JSON_STRINGS = OFF` | Notice: refused if any document has nested values | Writing the script |
| Replace a MySQL table that uses MyISAM | Refused: the table has no transactions | Before the change |
| A `DATE` column into a CSV file | Nothing to say: text is the normal format | |
| Text of 80 characters into `VARCHAR2(50)` | Refused: too long (#338) | While writing |

## One test suite

`ConnectorContractTests` holds the tests. A connector supplies only a small fixture: connect, fill a table, read it
without ETL-SQL, and change it from another session. The suite reads the declaration and runs what applies:

- The source fails before the first row and after several batches; the write fails part way; the run is cancelled.
- The same inside `BEGIN TRANSACTION`, followed by `COMMIT`.
- Another session adds, changes or removes a row while the statement runs.
- Everything that the statement doesn't name is unchanged.
- Every ETL-SQL type at its limits is stored faithfully or refused.
- The number of rows confirmed is the number that arrived.
- What the connector declares is true: a declared refusal is refused, and nothing else is.

Two more tests guard the design: every registered connector has a declaration and a fixture, or is listed with a reason;
and engine code has no connector name outside a short list with reasons, such as SQL dialects and lineage names.
Snowflake and BigQuery have no fixture: they refuse these statements, and `RefusedReplacementTests` checks that.

## What happens to the work done for #260 and #341

| Code | Afterwards |
| :--- | :--- |
| Replacing in a transaction or a stage | Kept. It is how each connector replaces everything |
| Five marker interfaces, `ReplacesByStaging` | Replaced by the declaration |
| Checked rewrite (`ICheckedReplacement`, `RewriteBaseline`) | Kept for tables without a usable key |
| Neo4j rewrite and its refusals | Removed. Every node and relationship has an id |
| MongoDB rewrite and its refusals | Kept only for a server without transactions (see below) |
| Their tests | Moved into the shared suite |

## Trade-offs to approve

1. **New rows from others are no longer noticed.** Today a statement fails if anything in the table changed. With
   per-row checks, it fails only if a row that it changes was changed. If two sessions run `MERGE` at the same moment and
   both add the same missing row, both succeed, unless the table has a unique key. A database's own `MERGE` commonly has
   the same limit. In return, busy tables stop failing over unrelated changes.
2. **MongoDB needs a replica set for this.** A single server has no transactions, so a failure part way would leave some
   documents changed. There, the connector keeps the rewrite and its refusals.
3. **Some loads that work today will stop**, because of the rule for values. Each connector therefore gets its fixes
   first, and its refusals after them.

## Delivery

Each part can be released by itself.

| Part | Content | Scripts affected | Target |
| :--- | :--- | :--- | :--- |
| 1 | The declaration on every writable connector; one engine service that reads it; the markers removed | None | v0.24.0 |
| 1a | The linter rule that reads the declaration, as warnings only. It replaces the general warning | Better warnings | v0.24.0 |
| 2 | The shared test suite, built from the #260 tests, for the databases and files it covers now | None | v0.24.0 |
| 2a | The check before a change, and confirmed row counts | Some quiet failures become errors | v0.25.0 |
| 3 | Row changes in the engine, with Neo4j first (#342) | `REWRITE_LOSES_DATA` goes away, except for `TRANSFORM` | v0.25.0 |
| 4 | Row changes for MongoDB (#342) | The same, on a replica set | v0.25.0 |
| 5 | Row changes by primary key for PostgreSQL, SQL Server, MySQL, Oracle and ODBC | Fewer `DESTINATION_CHANGED` errors | v0.25.0 |
| 6 | The rule for values, one connector at a time, Neo4j dates first | Some loads are refused | v0.25.0 |

**Why parts 1, 1a and 2 fit this week:** they change no result of a script, and they make the later parts smaller. Part 1 touches
connectors that await verification, so their full tests run again. If part 1 isn't finished and passing by the checkpoint
on 27 December, all three move to v0.25.0. The linter's errors, which
stop a run, come with v0.25.0.

**Why the rest waits:** part 3 onwards changes how data is written, and needs more testing than the time before the
freeze on 29 December allows. #338 (Oracle cuts long text) breaks the rule for values too. It is already planned for
v0.24.0 and doesn't depend on this design.

## Addition: queries that a database runs (#535)

**Status:** approved by the Product Owner on 30 December 2026, including the three decisions below. R1 and R2
are built, and R3 except that the dialects are still in the core.

### Why

When all tables of a query are in one database, ETL-SQL translates the query and the database runs it. The database then
answers the query that it was sent. Twice that was not the query in the script: clauses such as `QUALIFY` were left out
(#359), and `COUNT(DISTINCT id)` was sent as `COUNT(id)` (#533).

Two more cases turned up while this was written, both on a real MySQL server and without an error. `a || b` returned `0`
or `1`, because MySQL reads `||` as OR (fixed in #749). `id / 2` returns `0.5` for the integer 1, and `0` in the engine.

One class translates for all databases. It knows some parts of a query. **Whatever it does not know, it copies in ETL-SQL
syntax**, and the database may refuse that or read it differently. Two lists elsewhere in the engine name the functions
that a database lacks. Nothing fails when a new part of the language is added and nobody thinks of the translation.

### Rule

**The query that is sent means the same as the query in the script. Otherwise it is not sent, and the engine runs it.**

### Approaches

| Approach | Trade-off |
| :--- | :--- |
| A. Keep one translator and add the missing cases | Least work. The next new part is forgotten again |
| **B. One strict translator, and each connector gives the forms of its database (recommended)** | Every part of the language is listed once. Some queries move to the engine until their form is added |
| C. Each connector translates the whole query | Most freedom. Seven translators to keep right, and the same mistake can be made in each |

### How it works

1. **The translator refuses what it does not know.** The line that copies a part as it is goes away. A refusal names the
   part, such as "`AT TIME ZONE` in PostgreSQL".
2. **The connector owns the form.** The dialect moves from the shared list in the core to the connector, next to
   `WriteContract`. It says how its database writes each operator, function and clause, and which it lacks. The lists of
   functions by database name in the engine go away. A connector without a form for a part refuses it.
3. **A query that is not sent is run by the engine**, as today. Where the engine can't, such as `EXEC (SELECT ...) AT db`,
   the statement stops with an error that names the part.
4. **The author can see it.** `EXPLAIN` and the run's debug log say which part kept a query in the engine. It is no
   warning, because the result is the same.
5. **A function that ETL-SQL does not know is sent as it is**, as today. It can only be one of the database's own.

### How it is checked

- **Completeness, without a database.** Every query of the SQL logic tests goes through the translation of each database.
  It is refused, or the text is read again and must have the same structure as the original. The report shows how many
  queries are sent, how many are refused, and why.
- **New parts.** A test goes through all expression and clause types of the language. It fails for one that the translator
  neither writes nor refuses by name.
- **Meaning, with a database.** One small test for each form runs in the real database and in the engine, and compares the
  answers. SQL Server, PostgreSQL, MySQL and Oracle run it in Docker. Snowflake and BigQuery have only the first check.
- The checks must fail on the code before #359 and #533.

### Decisions of the Product Owner

1. **Approach B**, and the rule above.
2. **Some queries will run in the engine that a database runs today.** The rows are then read first, which can be slower.
   Common parts (`LIKE`, `CASE`, `BETWEEN`, `IS NULL`, `IN`, arithmetic, the usual functions) get their forms first, so
   they are still sent.
3. **Where the same text means something else:**
   - *Calculations and the order of NULL* follow the script. If the database differs, the translator writes a form that
     gives the same answer, or does not send the query. A division of two columns in MySQL is an example: the
     translator doesn't know whether both are integers, so the engine runs it unless a `CAST` says so.
   - *Comparing and sorting text* follows the database. ETL-SQL ignores case by default, and PostgreSQL and Oracle do
     not. Changing that would stop the database from using its indexes, and authors expect the rules of their database.
     The connector's page says so.

### Delivery

| Part | Content | Scripts affected |
| :--- | :--- | :--- |
| R1 | The three checks, as a report. Nothing is refused yet | None |
| R2 | The common parts get their form in every database. Closes #534 | Fewer errors from databases |
| R3 | The translator refuses the rest, and the dialects move to the connectors | Some queries run in the engine |

All parts are for v0.25.0, after part 6 of the write contract or beside it. They don't touch how rows are written.

## Left to the builder

Names of types and files, batch sizes, how keys are saved with the list of changes, and the wording of errors.
