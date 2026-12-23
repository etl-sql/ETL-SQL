# Replacing a destination: all or nothing

**Issue:** #260 (Option B of #234). **Status:** proposed, 22 December 2026. Nothing here is implemented.
The findings come from reading the v0.24.0 code. No failure was reproduced for this document.

## Contract

A statement that replaces a persistent destination does one of three things:

1. It publishes the whole new result.
2. It fails or is cancelled, and the previous contents are still there.
3. It is refused before it changes anything.

One case cannot be decided: the connection is lost while the database confirms the commit. The statement
then reports that the outcome is unknown, and is never retried automatically.

## What happens today

| Destination | Today | Why |
| :--- | :--- | :--- |
| `FLATFILE`, `JSON`, `EXCEL`, `AVRO` | Kept until the result is complete | Written to a stage, then moved into place |
| `PARQUET`, `XML` | Emptied first | The connectors already stage each write, but report `ReplacesByStaging = false` |
| PostgreSQL, SQL Server, Snowflake, BigQuery, Oracle, MySQL | Emptied with `TRUNCATE`, then written | No transaction unless the script opened one |
| ODBC | Emptied with `DELETE`, then written | Same |
| MongoDB, Neo4j | Emptied, then written | Same |
| SQLite | Refused (#188) | |

Three findings go beyond the issue text:

- **More routes replace a destination.** `SHOW … INTO`, `EXPLAIN … INTO`, lineage queries and
  `TEST CONNECTION … INTO` also overwrite their target, each with its own call. `OUTPUT … INTO` and the
  quarantine replay need the same check.
- **An open transaction is not enough.** If a script catches the error and then commits, the emptied or
  half-written table is saved.
- **The engine-side `UPDATE`, `DELETE` and `MERGE` rewrites** read the whole table and write it back. Rows that
  someone else changed in between are lost, even when the write itself is all or nothing.

## Design

**One decision, made before any effect.** `DestinationReplacement` chooses a method for the destination. Every
route goes through it, and a test fails when a handler replaces a destination any other way.

| Method | Used for | How |
| :--- | :--- | :--- |
| Stage and rename | All file formats | One write to a stage in the target's folder, then one rename |
| Save, then replace in a transaction | PostgreSQL, SQL Server, ODBC drivers with transactions, Neo4j | See below |
| Provider's own swap | MySQL, Oracle, Snowflake, BigQuery, MongoDB | Write a second table, then swap or overwrite in one server operation |
| Refuse | Anything else | Error before the first change |

### Databases: save the result first

Emptying the table inside a transaction and then running the query would hold the table's lock for the whole
load. A query that reads the table it replaces would wait for itself.

So the engine first writes the result to its encrypted spill store. Then it opens a transaction, empties the
table, writes the saved rows and commits. A source failure never reaches the destination, and the lock is held
only for the write. The cost is temporary disk space for one copy of the result, plus the time to write it.

- **Inside the script's own transaction**, a savepoint surrounds the replacement. A failure returns to it, so a
  later `COMMIT` keeps the previous rows.
- **A result produced and written on the same server** runs as one server statement and is not saved first.
- **MySQL** cannot use `TRUNCATE` here, because it commits at once. The swap is a `RENAME TABLE`. Inside a script's
  transaction the replacement is refused, as #262 already does.

The swap operations are known from each provider's documentation in general terms. Permissions, foreign keys,
triggers, identity columns and views must be checked on a live server before a provider moves out of "refuse".

### Files

- `PARQUET` and `XML` report that they stage. Two details need care:
  - A `PARQUET` write with no batches currently publishes nothing, so the old rows would stay. It must publish an
    empty file.
  - Today the new rows are fitted to the old file's columns. A staged replacement takes the query's columns, as
    `FLATFILE` and `JSON` do. This is a breaking change and needs a release note.
- Replacement always stages in the target's folder. `EXCEL` and `AVRO` can stage in the system temporary folder,
  where the final move is a copy if that folder is on another drive.

### Whole-table rewrites

`UPDATE`, `DELETE` and `MERGE` use the same methods. For a database they also need to detect changes made since
the read. Where they cannot, they are refused, and the message names the native statement to use.

## Delivery

| Step | Content | Size |
| :--- | :--- | :--- |
| 1 | `PARQUET` and `XML`; staging in the target's folder; the single entry point and its test | Small |
| 2 | Save and replace for PostgreSQL and SQL Server, with savepoints | Medium |
| 3 | ODBC and Neo4j | Medium |
| 4 | Refusal, and the setting below | Small, breaking |
| 5 | Provider swaps, one at a time, each tested on a live server | Large |
| 6 | Whole-table rewrites | Medium |

## Decisions needed

1. **Accept the contract and the "save first" cost?** Recommended: yes.
2. **Refuse destinations that have no safe method?** Recommended: yes, in v0.25.0, with
   `SET ALLOW_PARTIAL_REPLACE = ON` as a logged way back. Without it, existing scripts for those databases stop working.
3. **Ship step 1 in v0.24.0?** Recommended: yes. It is small, and it removes the data loss for two file formats.

## Acceptance tests

For every route and destination: the source fails before the first row, the source fails after several batches,
the write fails part way, the run is cancelled at each point, the result is empty, and the query reads its own
destination. Each test compares the destination's contents with those from before the statement. Databases add:
a caught error followed by `COMMIT`, a second session reading during the load, and a lost connection during commit.
