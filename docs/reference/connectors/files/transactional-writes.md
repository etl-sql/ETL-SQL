# TRANSACTIONAL FILE WRITES

`TRANSACTIONAL=ON` prevents consumers from observing a partial local file and preserves the prior
target when serialization, encryption, compression, cancellation, or publication fails.

## Syntax

```sql
CREATE CONNECTION export_file AS JSON(
  PATH = 'C:\Exports\orders.json',
  TRANSACTIONAL = ON
);
```

## Contract

- **Supported local connectors** — `FLATFILE`/`CSV`, `JSON`, `XML`, `EXCEL`, and `PARQUET`.
- **Collision safety** — each writer receives a unique engine-owned sibling stage named from the exact target.
- **Path boundary** — the target is resolved and authorized before I/O; the sibling stage is resolved through the same execution context and must remain in the target directory.
- **Commit point** — all serialization, compression, and encryption completes before one same-directory replacement rename publishes the file.
- **Failure and cancellation** — the stage is removed and an existing target is left unchanged.
- **Concurrent writers** — stages do not collide; each complete rename is atomic and the last successful publisher wins.
- **Process loss** — stages older than 24 hours are reconciled on the next transactional write for that exact target. Fresh and unrelated stages are not removed.
- **Append and retry** — append first copies the prior target into the private stage. A retry creates a new stage and never resumes a partial stage.
- **Multi-output formats** — the supported connectors above publish one final artifact. No group-level atomicity is claimed across multiple target files.

Remote SFTP uses a separate provider contract: `ATOMIC_UPLOAD=ON` uploads a unique sibling stage and
requires the server's POSIX rename extension. Replacement never deletes the old target first. If the
extension or rename permission is unavailable, publication fails and the old target remains. FTP does
not advertise transactional publication because its protocol cannot guarantee atomic replacement.

## Statements that replace a destination

`SELECT … INTO`, `GENERATE`, `GENERATE CALENDAR`, `COMPARE DATASETS … INTO`, `TRANSFORM` and
`EXEC`/`EXECUTE … INTO` replace their destination. `FLATFILE`, `JSON`, `EXCEL` and `AVRO` keep their previous
contents until the statement has its whole result: the new file is written to a stage and published only
after the last row, with or without `TRANSACTIONAL`. `FLATFILE` and `JSON` publish it with one rename.
`EXCEL` does too with `TRANSACTIONAL=ON`. Without it, `EXCEL` (and `AVRO`, which has no
`TRANSACTIONAL` option) stages in the system temporary folder and then moves the file into place: that move
is a copy when the folder is on another drive, so a crash during it can leave a partial file.
Engine-owned `#temp` tables are also protected: the new result is built in an unregistered empty copy and
swapped in only when the statement completes, so a failure or cancellation leaves the previous rows intact
and `SELECT … INTO #t FROM #t` reads the previous rows. Every other
destination is emptied first and then written, so it is **not** replaced
atomically, and `TRANSACTIONAL=ON` does not change that on these statements.

What a destination holds after the statement fails:

| Destination | Source missing or unreadable | Source fails part way | Statement cancelled |
| :--- | :--- | :--- | :--- |
| `FLATFILE`, `JSON`, `EXCEL`, `AVRO` | Unchanged | Unchanged | Unchanged |
| `#temp` table | Unchanged | Unchanged | Unchanged |
| `PARQUET`, `XML` (with or without `TRANSACTIONAL`) | Unchanged | Empty, or part of the new result | Empty, or part of the new result |
| Database table | Unchanged | Empty, or part of the new result | Empty, or part of the new result |
| Database table on a transactional connector, statement inside `BEGIN TRANSACTION` with `ROLLBACK` in `CATCH` | Unchanged | Unchanged (rolled back) | Unchanged (rolled back when the run ends) |
| SQLite table | Unchanged: these statements are refused before any effect | Unchanged | Unchanged |

"Part of the new result" includes rows in the new statement's shape: after a failed
`COMPARE DATASETS … INTO`, an `XML` destination can hold difference columns instead of its old ones.

A missing or unreadable source *file* is checked before the destination is touched, so the first
column holds for statements that read files. An `EXCEL` destination replaces only its own worksheet:
unless `OVERWRITE_WORKBOOK = ON`, the workbook's other worksheets are kept. The database rows were
observed on PostgreSQL and SQL Server.
Other database connectors also empty the table before writing it; the transactional connectors are
PostgreSQL, SQL Server, MySQL, ODBC and Snowflake. On MySQL, `SELECT … INTO` empties the table with
`TRUNCATE`, which MySQL commits at once and which ends the open transaction, so the transactional row does
not hold for `SELECT … INTO` there (#260); `INSERT INTO` inside the transaction is rolled back.

To keep the previous contents of a non-atomic destination until the new result is complete, build the
result in a `#temp` table first, then replace the destination from it. A failure while reading the
source then leaves the destination alone:

```sql
SELECT order_id, amount INTO #orders_new FROM erp_orders;
SELECT order_id, amount INTO lake FROM #orders_new;   -- lake: a PARQUET connection
```

On a database that supports transactions, wrap the statement in an explicit transaction and roll back
on failure. If the source fails part way, the table keeps its previous rows:

```sql
BEGIN TRY
  BEGIN TRANSACTION;
  SELECT order_id, amount INTO warehouse.orders FROM erp_orders;
  COMMIT;
END TRY
BEGIN CATCH
  ROLLBACK;
  THROW;
END CATCH;
```

A cancelled run does not reach `CATCH`. When the run ends, ETL-SQL rolls back its open transaction on
every connection, so the table keeps its previous rows and its lock is released, in a command-line run
and in a long-lived session alike. See [TRANSACTION](../../statements/session-control/transaction.md#when-a-run-ends-with-a-transaction-open).

`SET WHAT_IF ON` never changes the destination of these statements.

## Example

```sql
CREATE CONNECTION safe_csv AS FLATFILE(
  PATH = 'C:\Exports\daily.csv',
  HEADER = ON,
  TRANSACTIONAL = ON
);

INSERT INTO safe_csv.FILE
SELECT * FROM #validated_rows;
```

## Troubleshooting

- **Staging Directory Permission**: Ensure directory permits write and rename operations.
- **Lock Contention**: Clean up orphaned staging files if processes terminate abnormally.

## References

- [File Connectors](README.md)
- [SFTP](../services/sftp.md)
- [Connector Standards](../../../architecture/standards/connectors-standards.md)


## Authentication

Transactional write operations use local or remote file system permissions.