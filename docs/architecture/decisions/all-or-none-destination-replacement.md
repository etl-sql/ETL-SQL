# Replacing a destination: all or nothing

**Issue:** #260 (Option B of #234). **Status:** `PARQUET` and `XML` (step 1) and PostgreSQL, SQL Server, MySQL and Oracle (step 2),
ODBC and Neo4j (step 3) and MongoDB (from step 5) are implemented in v0.24.0. The rest is proposed, 22 December 2026.
The section "What happens today" describes the code before these changes.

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
| All file formats | Kept until the result is complete | Written to a stage, then moved into place |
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
| Save, then replace in a transaction | PostgreSQL, SQL Server, MySQL, Oracle, ODBC drivers with transactions, Neo4j | See below |
| Provider's own swap | Snowflake, BigQuery, MongoDB | Write a second table, then swap or overwrite in one server operation |
| Refuse | Anything else | Error before the first change |

### Databases: save the result first

Emptying the table inside a transaction and then running the query would hold the table's lock for the whole
load. A query that reads the table it replaces would wait for itself.

So the engine first writes the result to its encrypted spill store. Then it opens a transaction, empties the
table, writes the saved rows and commits. A source failure never reaches the destination, and the lock is held
only for the write. The cost is temporary disk space for one copy of the result, plus the time to write it.

- **Inside the script's own transaction**, a savepoint surrounds the replacement. A failure returns to it, so a
  later `COMMIT` keeps the previous rows.
- **SQL Server ends the whole transaction** for some errors, such as a bulk value too long for its column. The
  savepoint is then gone. The connector refuses every later statement until `ROLLBACK`, because the driver would
  run it outside any transaction and save it.
- **Not built: a result produced and written on the same server** could run as one server statement without being
  saved first.
- **Oracle** also commits `TRUNCATE` at once, and so does its bulk loader. It uses `LOCK TABLE`, `DELETE` and
  array-bound inserts. The lock keeps out rows that another session would add between the two.
- **ODBC and Neo4j** have no savepoint that can be relied on. A failed replacement inside the script's transaction
  makes that whole transaction unusable until `ROLLBACK`.
- **An open ODBC transaction proves nothing about the table.** A MyISAM table keeps the `DELETE` after a rollback. The
  connector asks the database for its product and the table's kind, and refuses what it cannot establish.
- **MongoDB** writes a second collection and renames it over the old one. The result is not saved first, because
  nothing is locked while it is written.
- **MySQL** cannot use `TRUNCATE` here, because it commits at once, so it uses `DELETE`. This replaces the first
  plan, a `RENAME TABLE` swap, which would have to recreate foreign keys, triggers and permissions. The cost is undo
  space on the server for the deleted rows. DDL commits the script's transaction without telling the driver, so the
  connector first proves that its savepoint exists, and refuses otherwise.

The swap operations are known from each provider's documentation in general terms. Permissions, foreign keys,
triggers, identity columns and views must be checked on a live server before a provider moves out of "refuse".

### Files

- **Done in v0.24.0:** `PARQUET` and `XML` are no longer emptied first. A replaced file takes the query's columns.
  A `PARQUET` write with no batches publishes an empty file, and a column keeps or widens its old type when the
  first batch does not settle it.
- **Done in v0.24.0:** every format stages in the target's folder, with or without `TRANSACTIONAL`. The plain content of
  an encrypted file is the exception: it is built in the system temporary folder, never beside the target.

### Whole-table rewrites

`UPDATE`, `DELETE` and `MERGE` use the same methods. For a database they also need to detect changes made since
the read. Where they cannot, they are refused, and the message names the native statement to use.

- **Done in v0.24.0** for PostgreSQL, SQL Server, MySQL, Oracle, ODBC, Neo4j and MongoDB (`ICheckedReplacement`). In the
  transaction of the replacement, the connector locks the table and hands its current rows to the engine, which compares
  them with the ones the statement read (`RewriteBaseline`: a row count and a sum of row hashes). Holding a lock from
  the first read was rejected, because it would block other sessions while the engine computes.
- **Locks differ.** PostgreSQL, SQL Server and Oracle lock the table. MySQL reads `FOR UPDATE` with `REPEATABLE READ`,
  which also keeps new rows out. Neo4j, and MySQL through ODBC, can lock only existing rows, so the number of deleted
  rows must equal the number checked. MongoDB has no lock: the comparison runs just before the rename.
- **Refused when it would lose data** (#341, `REWRITE_LOSES_DATA`): on Neo4j and MongoDB a row does not hold everything a
  node or document has, so the connector reads them all in full first. Changing only the matching rows will replace this.
- **Refused:** Snowflake, BigQuery, and MySQL tables without transactions (`REPLACE_UNSAFE`).

## Delivery

| Step | Content | Size |
| :--- | :--- | :--- |
| 1 | `PARQUET` and `XML`; staging in the target's folder; the single entry point and its test (`ReplacementRouteSweepTests`) (all done) | Small |
| 2 | Save and replace for PostgreSQL, SQL Server and MySQL with savepoints, and for Oracle (done) | Medium |
| 3 | ODBC and Neo4j (done) | Medium |
| 4 | Refusal (done, without a setting) | Small, breaking |
| 5 | Provider swaps (MongoDB done; Snowflake and BigQuery are refused until they have one), one at a time, each tested on a live server | Large |
| 6 | Whole-table rewrites (done; refused for Snowflake and BigQuery) | Medium |

## Decisions needed

1. **Accept the contract and the "save first" cost?** Approved for PostgreSQL and SQL Server by the Product Owner,
   22 December 2026.
2. **Refuse destinations that have no safe method?** Yes, in v0.24.0, for ODBC, Snowflake, BigQuery and MySQL tables without
   transactions. Approved by the Product Owner, 25 December 2026. There is no setting to allow it: a script that accepts the
   risk uses `TRUNCATE TABLE` and then `INSERT INTO`.
3. **Ship `PARQUET` and `XML` in v0.24.0?** Approved by the Product Owner, 22 December 2026.

## Acceptance tests

For every route and destination: the source fails before the first row, the source fails after several batches,
the write fails part way, the run is cancelled at each point, the result is empty, and the query reads its own
destination. Each test compares the destination's contents with those from before the statement. Databases add:
a caught error followed by `COMMIT`, a second session reading during the load, and a lost connection during commit.
