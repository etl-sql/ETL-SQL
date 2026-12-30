# TRANSACTIONAL FILE WRITES

Every local file write keeps consumers from observing a partial file and preserves the prior
target when serialization, encryption, compression, cancellation, or publication fails.

## Syntax

```sql
CREATE CONNECTION export_file AS JSON(
  PATH = 'C:\Exports\orders.json'
);
```

The option `TRANSACTIONAL = ON | OFF` is still accepted and no longer changes anything.

## Contract

- **Supported local connectors** — `FLATFILE`/`CSV`, `JSON`, `XML`, `EXCEL`, `PARQUET`, and `AVRO`.
- **Collision safety** — each writer receives a unique engine-owned sibling stage named from the exact target.
- **Path boundary** — the target is resolved and authorized before I/O; the sibling stage is resolved through the same execution context and must remain in the target directory.
- **Commit point** — all serialization, compression, and encryption completes before one same-directory replacement rename publishes the file.
- **Encrypted files** — the plain content is built in a temporary folder that only the account can open. Only the encrypted file is staged beside the target.
- **Permissions** — the account needs permission to create files in the target's folder, not only to change the target.
- **Failure and cancellation** — the stage is removed and an existing target is left unchanged.
- **Concurrent writers** — stages do not collide; each complete rename is atomic and the last successful publisher wins.
- **Process loss** — stages older than 24 hours are reconciled on the next write for that exact target. Fresh and unrelated stages are not removed.
- **Process loss with encrypted files** — a run that crashes while it reads or writes an encrypted file leaves plain content in its private temporary folder (`etlsql-work-…`). ETL-SQL, the Portal and the Orchestrator remove such folders when they start, and the Orchestrator also when jobs end. The folder of a run that still works is locked and stays. If ETL-SQL can't tell whether the run is over, the folder goes after 24 hours.
- **Append and retry** — append first copies the prior target into the private stage. A retry creates a new stage and never resumes a partial stage.
- **Multi-output formats** — the supported connectors above publish one final artifact. No group-level atomicity is claimed across multiple target files.

Remote SFTP uses a separate provider contract: `ATOMIC_UPLOAD=ON` uploads a unique sibling stage and
requires the server's POSIX rename extension. Replacement never deletes the old target first. If the
extension or rename permission is unavailable, publication fails and the old target remains. FTP does
not advertise transactional publication because its protocol cannot guarantee atomic replacement.

## Statements that replace a destination

`SELECT … INTO`, `GENERATE`, `GENERATE CALENDAR`, `COMPARE DATASETS … INTO`, `TRANSFORM` and
`EXEC`/`EXECUTE … INTO` replace their destination. Every file format keeps its previous contents until the
statement has its whole result: the new file is written to a stage and published only after the last row,
with one rename in the target's folder.
Engine-owned `#temp` tables are also protected: the new result is built in an unregistered empty copy and
swapped in only when the statement completes, so a failure or cancellation leaves the previous rows intact
and `SELECT … INTO #t FROM #t` reads the previous rows.
PostgreSQL, SQL Server, MySQL (InnoDB), Oracle, ODBC, Neo4j and MongoDB destinations keep their previous rows until the
new ones are complete. Snowflake, BigQuery and MySQL tables without transactions can't be replaced safely, so these statements
are [refused](#refused-snowflake-bigquery-and-mysql-tables-without-transactions) there.

What a destination holds after the statement fails:

| Destination | Source missing or unreadable | Source fails part way | Statement cancelled |
| :--- | :--- | :--- | :--- |
| File (`FLATFILE`, `JSON`, `XML`, `EXCEL`, `PARQUET`, `AVRO`) | Unchanged | Unchanged | Unchanged |
| `#temp` table | Unchanged | Unchanged | Unchanged |
| PostgreSQL, SQL Server, MySQL (InnoDB) or Oracle table | Unchanged | Unchanged | Unchanged |
| ODBC table (others are refused, see below), Neo4j nodes or relationships, MongoDB collection | Unchanged | Unchanged | Unchanged |
| SQLite, Snowflake or BigQuery table, MySQL table without transactions | Unchanged: these statements are refused before any effect | Unchanged | Unchanged |

A replaced file takes the result's columns, not the old file's. A `PARQUET` column that keeps its name also
keeps its old type when the first rows do not show one, and widens a related type: a decimal column stays
decimal when the new result starts with a whole number. The new values are never rounded to fit an old
`DOUBLE` column: if the first rows don't fit exactly, the column takes their type, and if a later row doesn't,
the statement fails and the old file stays. `CAST` the column to `DOUBLE` to accept rounding.

A missing or unreadable source *file* is checked before the destination is touched, so the first
column holds for statements that read files. An `EXCEL` destination replaces only its own worksheet:
unless `OVERWRITE_WORKBOOK = ON`, the workbook's other worksheets are kept.

### PostgreSQL, SQL Server, MySQL and Oracle tables

ETL-SQL saves the whole result first, in memory and in the encrypted temporary store when it is large. Then it
empties the table, writes the rows and commits in one transaction.

- **Reading the table you replace works:** `SELECT … INTO db.t FROM db.t` reads the previous rows.
- **Other sessions** see the previous rows until the write starts, then wait for the commit. On MySQL and
  Oracle they keep reading the previous rows without waiting.
- **Temporary disk space** must hold one copy of a large result.
- **Inside `BEGIN TRANSACTION`**, a failure you catch brings the previous rows back and keeps the transaction's
  other work. SQL Server ends the whole transaction for some errors, such as a value too long for its column. The
  statements after it then fail until you use `ROLLBACK`, and nothing in that transaction is saved. MySQL does the
  same after a deadlock.
- **Oracle** takes no part in ETL-SQL transactions. The replacement commits by itself, even inside
  `BEGIN TRANSACTION`, and `ROLLBACK` does not undo it.
- **On MySQL** the table is emptied with `DELETE`, which runs delete triggers and does not restart
  `AUTO_INCREMENT`. A table whose storage engine has no transactions, such as MyISAM, is refused.
- **If the connection is lost during the commit**, the error says the outcome is unknown. The table holds either
  the previous rows or the whole new result. Check it before you run the statement again.

### `MERGE`, `UPDATE` and `DELETE` that change single rows

The database runs a statement itself if it can. Otherwise ETL-SQL works out the changes and sends only those. That is
every `MERGE`, except between two tables of the same SQL Server database, and an `UPDATE` or `DELETE` that needs, for
example, a `#temp` table.

- **Only the matching rows change**, and only the columns that the statement sets. This works for tables with a primary key
  in SQL Server, PostgreSQL, MySQL and Oracle, also through ODBC, for Neo4j, and for a MongoDB replica set.
- **All of the changes are saved, or none.**
- **If another session changed or removed one of these rows** since the statement read it, the statement fails with
  `DESTINATION_CHANGED` and changes nothing. Run it again. Changes to other rows don't matter.
- **Generated columns, foreign keys and triggers** work as they do for a statement that you run in the database.
- **A new key must be free.** Rows change one after another, so a statement can't swap two keys or move each key to the
  next one. It fails and changes nothing.
- **Permissions:** the login needs `SELECT`, and `INSERT`, `UPDATE` or `DELETE` for what the statement does.

The key must consist of whole or decimal numbers, text, GUIDs, dates or bytes. Through ODBC, dates and bytes don't work
either. A table without such a key is rewritten as a whole.

### `MERGE`, `UPDATE`, `DELETE` and `TRANSFORM` that rewrite the whole table

`MERGE`, `UPDATE` and `DELETE` do this if they can't change single rows: a table without a usable primary key, or a
single MongoDB server. A `TRANSFORM` that reads its own target always does it:
every `SCD2` load, and any algorithm without `FROM` or with the target after `FROM`. The database first compares its rows
with the ones the statement read.

- **If another session changed them**, the statement fails with `DESTINATION_CHANGED` and changes nothing. Run it again.
- **The table is locked** from that comparison to the commit. MongoDB has no such lock, so a change in the moment between
  the comparison and the rename is still lost.
- **In a transaction that can't see later changes**, these statements are refused: `REPEATABLE READ` or `SERIALIZABLE` in
  PostgreSQL, and `SNAPSHOT` in SQL Server.
- **If writing the rows back would lose data** in Neo4j or MongoDB, such as relationships or nested documents, the
  statement fails with `REWRITE_LOSES_DATA` and changes nothing. The connector pages list the cases.
- **Not covered:** files.

### ODBC and Neo4j

They work like the databases above: the result is saved first, then the old rows are deleted and the new ones written in
one transaction.

- **Inside `BEGIN TRANSACTION`**, a failed replacement or row change ends the whole transaction, because these connectors have no
  savepoints. Later statements and `COMMIT` fail until you use `ROLLBACK`, and nothing in that transaction is saved.
- **ODBC** replaces only a table that is known to support rollback: SQL Server, Oracle, an ordinary PostgreSQL table, or a
  MySQL or MariaDB table that uses InnoDB. Any other is refused before a change, with `ODBC_REPLACE_UNSAFE`. If a failure
  may leave such a table empty, use `TRUNCATE TABLE` and then `INSERT INTO`.
- **Neo4j** nodes and relationships take the query's columns, not the properties of the old ones. Deleting nodes also
  deletes their relationships.

### MongoDB collections

ETL-SQL writes the new documents to a second collection, named `etlsql_stage_…`, waits for the server to confirm them
(even with `w=0` on the connection), and then renames it over the old one in
one server operation. Other sessions read the previous documents until then.

- **The new collection has no indexes, validation rules or other options** from the old one. Create them again after the load.
  `MERGE`, `UPDATE` and `DELETE` do keep them.
- **A view** is refused and stays as it was.
- **If ETL-SQL is stopped hard or loses the server during the load**, the `etlsql_stage_…` collection can remain. Drop it by hand.
- MongoDB takes no part in ETL-SQL transactions, so `ROLLBACK` does not undo a replacement.

### Refused: Snowflake, BigQuery, and MySQL tables without transactions

ETL-SQL has no safe way to replace these tables: it could only empty the table and then write the rows, so a failure could
lose the old ones. Every statement that needs this is refused before a change, inside `BEGIN TRANSACTION` too:

- `SELECT … INTO`, `GENERATE`, `TRANSFORM` and the other statements that replace their destination.
- `MERGE` into the table.
- An `UPDATE` or `DELETE` that the engine computes itself. One that the database runs still works.

The error is `REPLACE_UNSAFE`, or `MYSQL_REPLACE_UNSAFE` for a MySQL table whose storage engine has no transactions, such as
MyISAM. The linter reports the first one as an error, so the run does not start.

If the table may be empty after a failure, say so in the script:

```sql
SELECT order_id, amount INTO #orders_new FROM erp_orders;
TRUNCATE TABLE warehouse.orders;
INSERT INTO warehouse.orders SELECT order_id, amount FROM #orders_new;
```

To keep the old rows until the new ones are complete, load a staging table with `INSERT INTO`. Then let the database replace
the table itself, inside `EXECUTE … BEGIN … END`. The connector pages show how to do the same for `MERGE`.

`SET WHAT_IF ON` never changes the destination of these statements.

## Did every row arrive?

After a write, the connector says how many rows the other system took. If ETL-SQL sent more or fewer, the statement fails
with `ROWS_NOT_CONFIRMED`. That happens when something in the destination, such as a trigger, leaves rows out without an
error.

| Destination | What happens to the rows that did arrive |
| :--- | :--- |
| PostgreSQL, SQLite, ODBC, Neo4j, and every statement that replaces a table | Nothing is saved |
| `INSERT INTO` SQL Server, MySQL, Oracle, Snowflake or MongoDB | Batches that were already sent stay. Use `BEGIN TRANSACTION` where the connection supports it |
| `BULK INSERT` | Each batch is a write of its own, so earlier batches stay |

- **Rows that you asked to leave out are not lost.** Examples are `ERROR_MODE = CONTINUE` for REST,
  `SKIP_MISSING_ENDPOINTS` for Neo4j, and a SQL Server index with `IGNORE_DUP_KEY = ON`. For the index, the run's output
  shows the notice `DUPLICATES_LEFT_OUT`.
- **Some systems do not say how many rows they took**, for example MongoDB with `w=0` and a view with triggers in PostgreSQL
  or SQLite. ETL-SQL can't check those.
- **Not covered:** a statement that the database runs itself, such as `INSERT INTO … VALUES`.

## Notices before a write

ETL-SQL asks the connector about the table before the statement reads or changes anything. A refusal stops the statement. A
notice appears once for each statement in the run's output and the job history. Both also appear with `SET WHAT_IF ON`.

## Example

```sql
CREATE CONNECTION safe_csv AS FLATFILE(
  PATH = 'C:\Exports\daily.csv',
  HEADER = ON
);

INSERT INTO safe_csv.FILE
SELECT * FROM #validated_rows;
```

## Troubleshooting

- **Staging Directory Permission**: Ensure the target's folder permits creating and renaming files.
- **Lock Contention**: Clean up orphaned staging files if processes terminate abnormally.

## References

- [File Connectors](README.md)
- [SFTP](../services/sftp.md)
- [Connector Standards](../../../architecture/standards/connectors-standards.md)


## Authentication

Transactional write operations use local or remote file system permissions.