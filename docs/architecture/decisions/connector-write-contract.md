# How connectors write: one contract

**Status:** proposed, 23 December 2026. Nothing here is built until the Product Owner approves it.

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
public sealed record WriteContract(ReplaceMethod Replace, ChangeMethod Change, bool KeepsQueryColumns);

public enum ReplaceMethod { Undeclared, NotSupported, Staged, Transaction, EmptyThenFill }
public enum ChangeMethod  { Undeclared, NotSupported, ByRow, CheckedRewrite, Rewrite }
```

`IDataSource` gets a `Writes` property. Its default is `Undeclared`, which the engine refuses. A test fails for any
registered connector that leaves it there.

- `EmptyThenFill` names today's unsafe method, so that it is visible. Whether to refuse it is still the open decision in
  #260, and becomes one rule in one place.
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
    IAsyncEnumerable<KeyedBatch> ReadForChangeAsync(CancellationToken cancellationToken);
    Task ApplyAsync(IAsyncEnumerable<RowChange> changes, CancellationToken cancellationToken);
}

public sealed record KeyedBatch(DataTable Rows, IReadOnlyList<object> Keys);   // one key for each row
public sealed record RowChange(RowChangeKind Kind, object? Key, Row? Read, IReadOnlyDictionary<string, object?>? Values);
```

- **The key belongs to the connector.** It might be a primary key, a MongoDB `_id` or a Neo4j element id. The engine never
  reads it, only hands it back.
- **`Values` holds only what the statement sets.** Relationships, labels, nested documents and unknown fields are never
  touched, because they are never written.
- **`Read` holds the row as it was read.** The connector locks the row, compares it, and fails with `DESTINATION_CHANGED`
  if it differs or is gone.
- **The engine saves the list of changes first**, in the encrypted store when it is large. Locks are held only for the
  write.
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

## One test suite

`ConnectorContractTests` holds the tests. A connector supplies only a small fixture: connect, fill a table, read it
without ETL-SQL, and change it from another session. The suite reads the declaration and runs what applies:

- The source fails before the first row and after several batches; the write fails part way; the run is cancelled.
- The same inside `BEGIN TRANSACTION`, followed by `COMMIT`.
- Another session adds, changes or removes a row while the statement runs.
- Everything that the statement doesn't name is unchanged.
- Every ETL-SQL type at its limits is stored faithfully or refused.

Two more tests guard the design: every registered connector has a declaration and a fixture, or is listed with a reason;
and engine code has no connector name outside a short list with reasons, such as SQL dialects and lineage names.
Snowflake and BigQuery stay on the first list until there is an account to test with.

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
| 2 | The shared test suite, built from the #260 tests, for the databases and files it covers now | None | v0.24.0 |
| 3 | Row changes in the engine, with Neo4j first (#342) | `REWRITE_LOSES_DATA` goes away | v0.25.0 |
| 4 | Row changes for MongoDB (#342) | The same, on a replica set | v0.25.0 |
| 5 | Row changes by primary key for PostgreSQL, SQL Server, MySQL, Oracle and ODBC | Fewer `DESTINATION_CHANGED` errors | v0.25.0 |
| 6 | The rule for values, one connector at a time, Neo4j dates first | Some loads are refused | v0.25.0 |

**Why parts 1 and 2 fit this week:** they change no behavior, and they make the later parts smaller. Part 1 touches
connectors that await verification, so their full tests run again. If part 1 isn't finished and passing by the checkpoint
on 27 December, both move to v0.25.0.

**Why the rest waits:** part 3 onwards changes how data is written, and needs more testing than the time before the
freeze on 29 December allows. #338 (Oracle cuts long text) breaks the rule for values too. It is already planned for
v0.24.0 and doesn't depend on this design.

## Left to the builder

Names of types and files, batch sizes, how keys are saved with the list of changes, and the wording of errors.
