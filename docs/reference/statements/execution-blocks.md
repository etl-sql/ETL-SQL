# Execution Blocks
<!-- ExecuteRemoteBlockStatement -->

## EXEC / EXECUTE - Execution & Pushdown

`EXEC` and `EXECUTE` are functional synonyms in ETL-SQL. They are used for executing dynamic SQL strings, stored procedures, or pushing native SQL blocks directly to a remote connection.

### Native SQL Pushdown
Pushes a SQL block to a remote connection in its native dialect.

## Syntax

```sql
DECLARE @minId  INT         = 100;
DECLARE @status VARCHAR(20) = 'Active';

EXECUTE m_db INTO #results WITH (@minId, @status)
BEGIN
    SELECT t.id, t.name
    FROM dbo.Employee AS t
    WHERE t.id > ?1 AND t.status = ?2;
END
```

### Parameters

`WITH (...)` supplies values that the native SQL refers to with markers. Each value is bound
natively by the connector, never pasted into the text. A `WITH` list is either **named**
(`name = expr`) or **positional** (`expr, ...`), never mixed.

#### Named parameters

```sql
DECLARE @minId  INT         = 100;
DECLARE @status VARCHAR(20) = 'Active';

EXECUTE m_db INTO #results WITH (minId = @minId, status = @status)
BEGIN
    SELECT t.id, t.name
    FROM dbo.Employee AS t
    WHERE t.id > ?minId AND t.status = ?status;
END
```

- A named marker `?name` starts with a letter or `_` and matches its `WITH` entry
  case-insensitively. Reuse it as many times as needed across any statement in the block.
- `name = expr` is the only named form (`WITH (@x)` stays positional; `@x = expr` is a parse error).
  A duplicate name in `WITH` is a parse error.
- An unknown `?name`, a `WITH` entry no marker uses, or a positional marker (`?1`, `@p0`) inside a
  named block fails before any SQL is sent.
- On PostgreSQL, a bare `?` in a named block is not a marker: it passes through as the
  `jsonb` / `hstore` key-exists operator (`doc ? ?key`), so `jsonb_exists` is not needed. On every
  other connection, a bare `?` in a named block fails before any SQL is sent.
- `EXEC (@sql) AT conn WITH (name = expr)` follows the same rules, checked at run time.
- `WHAT IF` and logs show parameter names, never values.

#### Positional parameters

| Marker | Meaning |
| :--- | :--- |
| `?` | The next value: the first `?` is the first value, the second `?` the second. Bare markers count on their own, whatever indexed markers sit between them. |
| `?1`, `?2`, ... `?10` | The value at that position, counting from 1. Use one as often as you like, in any order. |
| `@p0`, `@p1` | The value at that position, counting from 0 (the form the query compiler emits). |

- Markers count across the whole block, so a block's second statement can use `?2`.
- A `?` inside a string literal, a quoted identifier (`"a?"`, `[a?]`, `` `a?` ``), a `--` or
  `/* */` comment, or a PostgreSQL dollar-quoted body (`$$ ? $$`) is text, not a marker.
  PostgreSQL's `?|`, `?&`, `@?`, `?-` and `?#` operators are left alone.
- Each connection's own quoting counts too: `$$ ... $$` bodies and `//` comments on Snowflake;
  `#` comments and backslash escapes on MySQL and BigQuery; triple-quoted strings
  (`'''...'''`, `"""..."""`) on BigQuery; `q'[...]'` and `nq'[...]'` strings on Oracle; comments
  inside comments on SQL Server and PostgreSQL. An ODBC connection uses the rules of the database that
  its driver names. For a database that ETL-SQL does not know, only standard quoting, `[...]` and
  `` `...` `` count.
- Without `WITH`, the body is sent as written and no marker is translated.
- `?0`, and a marker past the last value (`?3` with two values), fail before the SQL is sent,
  with an error that names the marker. Unused positional values are allowed.
- Supported on MSSQL, POSTGRES, MYSQL, ORACLE, SQLITE, SNOWFLAKE, BIGQUERY, NEO4J and ODBC. On NEO4J,
  a Cypher query can also use the values as `$p1`, `$p2`.
- `WITH` is an error on MONGODB, whose commands are JSON, and on a local `EXEC (@sql)`, which can use
  the script's variables directly.

> [!WARNING]
> With positional `WITH` values, a bare `?` is always a marker. PostgreSQL's `jsonb ? 'key'`
> operator cannot be told apart from it: use named `WITH` parameters (`doc ? ?key`) or
> `jsonb_exists(doc, 'key')` in a positional block.

#### What `WITH` protects

- **A `WITH` value is always data.** The database receives it apart from the SQL text, so nothing in it can
  become SQL. Arguments of a stored procedure call work the same way.
- **A value cannot be a name or a keyword.** `FROM ?1` or `ORDER BY ?1 ?2` does not choose a table, a column or a
  direction. If a script must choose one, compare the input with a list of names that you allow, and use the name
  from your list.
- **The text itself is your responsibility.** ETL-SQL sends the block, or the string in `EXEC (@sql)`, as written.
  It cannot tell which part of a string came from a user. Text built with `+` from outside input can be SQL
  injection, with or without `WITH`.

```sql
-- Safe: the value is data
EXECUTE m_db INTO #found WITH (@input)
BEGIN
    SELECT id, name FROM dbo.Customer WHERE name = ?1;
END

-- Not safe: the input becomes part of the SQL
EXEC ('SELECT id, name FROM dbo.Customer WHERE name = ''' + @input + '''') AT m_db INTO #found;
```

#### Types of the values

The connector chooses a database type from the type of the value. Cast the marker if the query needs another type,
such as an exact precision, or a `VARCHAR` type so that SQL Server can use an index on a `VARCHAR` column:
`WHERE code = CAST(?1 AS VARCHAR(20))`.

- SQL Server receives a date with a time as `DATETIME2(7)`, and text as `NVARCHAR`.
- BigQuery receives a `NULL` value as `STRING`. Where the column has another type, cast it:
  `CAST(? AS INT64)`.

### Per-Block Timeout and Opt-In Retry (`OPTION`)

Place `OPTION (TIMEOUT_SECONDS = n, RETRY = n)` after `INTO` / `WITH` and before `BEGIN` on
`EXECUTE` (or at the end of `EXEC (...) AT conn`) to override the connection's command or job
timeout and opt into retrying classified transient errors for that one call.

```sql
EXECUTE dw_db INTO #summary WITH (cutoff = @cutoff) OPTION (TIMEOUT_SECONDS = 300, RETRY = 2)
BEGIN
    SELECT region, SUM(amount) AS total
    FROM sales
    WHERE order_date >= ?cutoff
    GROUP BY region;
END

EXEC ('CALL rebuild_daily_rollups()') AT dw_db OPTION (TIMEOUT_SECONDS = 600, RETRY = 1);
```

- `TIMEOUT_SECONDS` accepts any positive integer expression (literal or variable). The connector
  applies it per call: `CommandTimeout` on OLTP/Snowflake/ODBC connectors, and server-side
  `jobTimeoutMs` plus job cancellation on timeout or cancellation on BigQuery. It can lengthen or
  shorten the connection's `TIMEOUT_SECONDS`.
- `RETRY` accepts any non-negative integer expression (literal or variable). Only classified
  transient errors are retried: SQL Server deadlock (`1205`), PostgreSQL serialization failure
  (`SQLSTATE 40001`), and a lost connection before the first row arrives. Non-transient errors and
  errors after any row has been received are never retried.
- A retry runs the whole block again. In autocommit mode, statements that finished before the
  error are already committed, and the database doesn't report them as rows, so they run twice.
  Use `RETRY` on a block that is safe to repeat, or wrap the block's statements in the database's
  own transaction (`BEGIN TRAN ... COMMIT` on SQL Server, `BEGIN; ... COMMIT;` on PostgreSQL) so a
  deadlock or serialization failure rolls all of them back.
- Scheduled, triggered and other unattended Orchestrator runs never retry a block automatically. None
  of the transient errors proves the block took no effect, so the run fails with a message that the
  block may have partly run, for an operator to reconcile. Runs you start yourself keep `RETRY`.
- `OPTION (RETRY = n)` with `n > 0` is refused inside `BEGIN TRANSACTION` before any SQL is sent,
  because a deadlock or serialization failure rolls back the entire transaction rather than just
  the block.
- Governance enforces `Engine:MaxNativeBlockTimeoutSeconds` (default `3600` seconds) and
  `Engine:MaxNativeBlockRetries` (default `3`). Both can also be capped in signed organization policy
  (`execution.maxNativeBlockTimeoutSeconds`, `execution.maxNativeBlockRetries`), where the lower of
  local configuration and signed policy wins. Any value above its ceiling fails before any SQL is
  sent.

### Capturing several rowsets

Use an ordered list of engine temporary tables to keep multiple rowsets from one database call.
Each `_` consumes one rowset without loading a table. This example uses a SQLite connection named `src`.

```sql
EXECUTE src INTO #headers, _, #lines
BEGIN
    SELECT 42 AS order_id;
    SELECT 'internal' AS note;
    SELECT 42 AS order_id, 3 AS quantity;
END;
SELECT * FROM #headers;
SELECT * FROM #lines;
```

The database executes the three queries. The engine loads order 42 into `#headers` and quantity 3
with its order ID into `#lines`. The same ordering applies to `EXEC ('SELECT 1 AS a; SELECT 2 AS b') AT src INTO #a, #b;`
and remote procedures such as `EXECUTE src.dbo.GetOrderAndLines @Id = 42 INTO #headers, #lines;`.

- Each list entry must be an unqualified, distinct `#temp` table or `_`. Permanent and mixed destinations are rejected before dispatch.
- A single `INTO _` discards the result. A longer list must keep at least one rowset.
- When extra rowsets arrive, the final slot takes the last rowset. Earlier slots keep their positions. A warning identifies the skipped rowsets.
- Too few rowsets or a failed write leaves all capture tables unchanged. Capture does not roll back side effects of the database call.
- Local `EXEC (@sql)`, BigQuery and Excel do not accept multiple result slots.

### Capturing one row into variables

After a destination, list declared variables in parentheses to assign columns by position.
Use `_ (@wm, @cnt)` to keep only the values or `#summary (@wm, @cnt)` to keep the table as well.
The variable list belongs to the same rowset as its destination.

```sql
DECLARE @wm DATETIME;
DECLARE @cnt BIGINT;

EXECUTE src INTO #orders, _ (@wm, @cnt)
BEGIN
    SELECT order_id, modified_at FROM orders;
    SELECT MAX(modified_at) AS latest, COUNT(*) AS total FROM orders;
END;

SELECT @wm AS watermark, @cnt AS order_count;
```

The database returns orders and one summary row. The engine stages the orders in `#orders`
and assigns the summary values to the two variables. For a consistent view of a changing
source, use the database's snapshot or transaction facilities.

- The same syntax works after `EXEC (...) AT conn` and a remote procedure call.
- `EXECUTE conn INTO #t (@sql);` without a block still runs the text in `@sql` and loads its result into `#t`.
- Each slot with variables requires exactly one row and one column per variable. SQL NULL assigns NULL.
- Use a writable declared variable once per call. Bare lists such as `INTO (@wm, @cnt)` are invalid.
- A conversion error, timestamp precision loss or failed table write leaves capture destinations unchanged.
  For example, a timestamp ending in `.123456` cannot be assigned to `DATETIME(3)` without loss.
- An explicit discard with variable assignments counts as a retained output even if no table is stored.

### Capturing results with INTO

`EXECUTE conn INTO #t ... BEGIN ... END` loads **the last statement that returns a rowset**:

- A later `SELECT` replaces an earlier one; its columns become the columns of a new `#t`.
- A `SELECT` that matches no rows still counts: `#t` is loaded empty, with its columns.
- Statements that return no rowset (`INSERT`, `UPDATE`, DDL) never replace it.
- When no statement returns a rowset, `INTO` loads the connector's row-count result: a one-row `rows_affected` table on SQLite, a table without columns on most others.
- If a statement fails, `INTO` loads nothing and `#t` keeps its previous contents.
- When `#t` already exists, the rowset is loaded into its existing columns: a column the
  table does not have is dropped. Run `DROP TABLE IF EXISTS #t;` first when the shape changes.
- `@@RESULTSETS` counts every rowset with columns, including empty and discarded rowsets. Update counts are excluded.
- `@@ROWCOUNT` after a block or `EXEC (...) AT` is the number of rows loaded into the `INTO`
  target. Without `INTO` it is the number of rows the database reports as changed by the whole
  block (`INSERT`, `UPDATE`, `DELETE`, `MERGE`); a block that only selects reads 0. The database
  decides what it counts: SQL Server adds up every statement unless `SET NOCOUNT ON` is used.

```sql
EXECUTE src INTO #latest WITH (@batchId)
BEGIN
    UPDATE staging SET processed = 1 WHERE batch_id = ?1;
    SELECT COUNT(*) AS processed FROM staging WHERE batch_id = ?1;  -- captured
END
```

The body between `BEGIN` and `END` is sent as written, comments included. ETL-SQL reads it only
to find the closing `END`, and it reads the database's quoting: PostgreSQL `E'it\'s'` and
`$$ ... $$`, MySQL `'it\'s'` and `#` comments, Oracle `q'[it's]'`, and `[...]`, `` `...` `` and
`"..."` identifiers. `BEGIN` and `CASE` inside the body open a level that `END` closes, while a
`BEGIN` that starts a transaction (`BEGIN TRANSACTION`, `BEGIN TRAN`, `BEGIN;`, `BEGIN WORK`)
opens none. The `END` of a procedural `END IF;`, `END LOOP;`, `END WHILE;`, `END REPEAT;` or
`END FOR;` closes none. The `;` is needed, because an ETL-SQL `IF` or `WHILE` can follow the block.

One case can still end the block at the wrong `END`:

- On a database where a backslash is plain text, a string that ends in a backslash with a letter
  right after its closing quote (`'C:\'AS dir`) is read as MySQL escaping. Put a space after
  the quote (`'C:\' AS dir`).

## Examples

### Dynamic SQL
Executes a string as SQL. If `AT` is specified, it executes on the remote connection; otherwise, it executes locally as an ETL-SQL script.

```sql
-- Execute a string as an ETL-SQL script (local)
DECLARE @sql = 'SELECT * FROM #staging';
EXEC (@sql) INTO #results;

-- Push a dynamic string to a remote connection
EXECUTE ('SELECT TOP 10 * FROM Users ORDER BY LastLogin DESC') AT mssql_conn INTO #top_users;
```

`EXEC (...) AT conn INTO #t` follows the same rule as a block: it loads only the last
result-producing rowset, and warns when the SQL returned more than one. Before v0.24.0 it loaded
every rowset under the first rowset's columns; see [Breaking Changes](../../../BREAKING_CHANGES.md).
`@@RESULTSETS` still counts every rowset.

### Stored Procedure Call
`EXECUTE conn.schema.procedure` calls a stored procedure on the database behind `conn`. A name
without a connection prefix calls an ETL-SQL procedure from [`CREATE PROCEDURE`](procedures.md).

```sql
DECLARE @Count INT = 0;

-- Named arguments, an OUTPUT argument, and the procedure's last rowset loaded into #customers
EXECUTE prod_db.dbo.sp_GetCustomerCount @Status = 'Active', @Count = @Count OUTPUT INTO #customers;
PRINT @Count;

-- Positional arguments come first; parameters left out take their defaults
EXEC prod_db.dbo.sp_GetCustomerCount 'Closed', @Count OUTPUT;

-- An ETL-SQL procedure
EXEC ArchiveSales '2025-01-01';
```

- **Arguments** are bound as parameters, never written into SQL text. Named arguments
  (`@Status = 'Active'`) match the procedure's parameters by name; positional ones match in order
  and must come before named ones. An unknown name, an argument passed twice, or `OUTPUT` on a
  parameter that is not an output parameter is an error before the procedure runs.
- **`OUTPUT`** takes a variable. When the procedure returns, the variable holds the parameter's
  final value.
- **`INTO #t`** loads the last rowset the procedure returned, the same rule as a native block; a
  procedure that returns no rowset is an error with `INTO`. `@@RESULTSETS` counts every rowset.
- **Transactions**: inside an ETL-SQL `BEGIN TRANSACTION` the call joins the transaction on its
  connection, so `ROLLBACK` undoes it.

| Connector | How it calls | Notes |
| :--- | :--- | :--- |
| SQL Server | `EXEC` with the procedure's declared parameters | `OUTPUT` values keep their SQL Server types. |
| PostgreSQL | `CALL` for a procedure, `SELECT * FROM` for a function | Arguments are typed by the procedure's declaration. `OUTPUT` takes an `INOUT` or `OUT` parameter; the call's row of those values is its rowset. A set-returning function's rows load with `INTO`. |
| MySQL | `CALL` with the procedure's declared parameters | `OUTPUT` takes an `INOUT` or `OUT` parameter. |
| Oracle | The procedure's declared parameters | `OUTPUT` takes an `IN OUT` or `OUT` parameter. Rows from a `REF CURSOR` are not read, and the call commits on its own: Oracle does not take part in ETL-SQL transactions. |

Other connections, such as SQLite, have no stored procedures; send the call as native SQL in an
`EXECUTE conn BEGIN ... END` block instead.

### Service Admin Blocks
Sends a block of admin statements to a `PORTAL` or `ORCHESTRATOR` connection.

```sql
-- Using EXECUTE
EXECUTE portal BEGIN
    CREATE USER 'john.doe' WITH (EMAIL = 'john@company.com', ROLE = Viewer);
    GRANT READ ON FOLDER '/Finance' TO GROUP 'Finance';
END

-- Using EXEC (Shorthand)
EXEC orch BEGIN
    CREATE SCHEDULE NightlyAtTwo ON '0 2 * * *' AT TIME ZONE 'UTC';
    CREATE JOB NightlyArchive FOR SCRIPT '/scripts/nightly.etlsql';
    ALTER JOB NightlyArchive ADD SCHEDULE NightlyAtTwo;
END
```

> **Error behavior:** Stop-on-first-error within each block. The block is not transactional - a failure mid-block leaves prior statements applied.

### Security and behavior

- **`WHAT_IF` support** — When `SET WHAT_IF ON` is active, `EXEC`/`EXECUTE` against a remote connection
  logs the SQL that *would* be executed without actually transmitting it.
- **SQL injection** — Pass user input as `WITH` values or procedure arguments, never as part of the SQL text. A
  block without `WITH` is only as safe as the text in it. See [What `WITH` protects](#what-with-protects).
- **Transaction scope** — Inside an ETL-SQL `BEGIN TRANSACTION`, a native block and an
  `EXEC ... AT` string join the transaction on their connection, as an ETL-SQL write through
  that connection does: `COMMIT` keeps their changes and `ROLLBACK` undoes them. Native SQL may
  not end that transaction itself: a `COMMIT` or `ROLLBACK` in it is an error while the
  transaction is open (`ROLLBACK TO` a savepoint is allowed). Outside an ETL-SQL transaction a
  block commits as it runs, and it may use the database's own transaction
  (`BEGIN TRANSACTION; ... COMMIT;` on SQL Server, `BEGIN; ... COMMIT;` on PostgreSQL).

  Some statements commit on the server whatever ETL-SQL does: DDL (`CREATE`, `ALTER`, `DROP`,
  `TRUNCATE`) on MySQL and Oracle commits the open transaction, so a later `ROLLBACK` cannot undo
  what ran before it. Oracle connections do not take part in ETL-SQL transactions at all; their
  native SQL commits as it runs, and the script is warned.

---

## PARALLEL

```sql
PARALLEL
BEGIN
    SELECT * INTO #Dim_Date    FROM src.DateDim;
    SELECT * INTO #Dim_Product FROM src.ProductDim;
    SELECT * INTO #Dim_Region  FROM src.RegionDim;
END
PRINT 'All dimensions loaded.';

-- With concurrency cap
PARALLEL(4)
BEGIN
    RUN SCRIPT 'load_region_north.etlsql';
    RUN SCRIPT 'load_region_south.etlsql';
    RUN SCRIPT 'load_region_east.etlsql';
    RUN SCRIPT 'load_region_west.etlsql';
    RUN SCRIPT 'load_region_central.etlsql';
END
```

---

## RUN SCRIPT

```sql
RUN SCRIPT 'sub_process.etlsql' WITH (@batchId = 1234, @env = 'PROD', @result = @out_var OUTPUT);
```

Executes an external `.etlsql` or `.rptsql` file.

**Parameters**:
- **`WITH`**: Optional block to pass variables into the script's scope.
- **`OUTPUT`**: Optional keyword marking a parameter for return-mapping. If a variable passed with `OUTPUT` is modified inside the script, the new value is mapped back to the calling scope's variable.

**Example**:
```sql
DECLARE @count INT = 0;
RUN SCRIPT 'calculate_totals.etlsql' WITH(@category = 'Finance', @total = @count OUTPUT);
PRINT 'Total: ' + CAST(@count AS STRING);
```

---

## GO - Batch Separator

The `GO` keyword is a batch separator. It is not an ETL-SQL statement but a signal to the parser to split the script into discrete execution batches. Each batch is compiled and executed completely before the next one begins.

- **Scope**: Variables declared in a previous batch are available in subsequent batches.
- **Errors**: If a batch fails, execution stops immediately; subsequent batches are not executed.
- **Interactive Mode**: In the TUI or VS Code, `GO` defines the "executable unit" for partial runs.

```sql
-- Batch 1: Setup
CREATE TABLE #temp (id INT, name STRING);
GO

-- Batch 2: Processing
INSERT INTO #temp VALUES (1, 'Alice');
SELECT * FROM #temp;
GO
```

---

## References

- [Statement Reference](README.md)
- [Syntax Index](../../syntax-index.md)
