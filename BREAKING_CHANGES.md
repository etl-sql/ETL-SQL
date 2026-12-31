# Breaking Changes

This file is the canonical record of every behavioral change that could cause an existing script to produce different results or fail to execute. Maintained by the protocol in [AGENTS.md §16](AGENTS.md#16-breaking-change-protocol).

## Format

```
### vX.Y.Z — Category: Short description
- **What changed**: One sentence describing the old vs. new behavior.
- **Who is affected**: Scripts using [syntax / feature / connector].
- **Migration**: What a script author must change.
- **Diagnostic**: Stable compatibility diagnostic code, or `N/A` when this is not detectable by linting.
- **Earliest removal**: Version where the deprecated behavior may be removed, or `N/A` for immediate breaking changes.
```

Categories: `Syntax` | `Semantic` | `TypeSystem` | `Runtime` | `Connector` | `Parser`

---

### v0.25.0 — Runtime: A run writes no placeholders into the script (#755)
- **What changed**: With `NO_SAVE_SENSITIVE` or `NO_SAVE_CONNECTION` on, a run no longer replaces credentials and connection details in the script file with placeholders. With a script password it encrypts the credentials. Without one it leaves the file as it is. A warning names what a save would replace. Saving in an editor still writes the placeholders.
- **Who is affected**: Scripts with one of these settings that were cleaned by running them. The plaintext now stays in the file if the run has no password.
- **Migration**: Save the script in an editor before you share it, or set `ETL_SQL_MASTER_PASSWORD` so that the run encrypts the credentials.
- **Diagnostic**: `'<file>' still contains plaintext credentials.` It can also name encrypted credentials, and server names or other connection details.
- **Earliest removal**: N/A

### v0.25.0 — Runtime: Publishing a bundle encrypts plaintext credentials (#769)
- **What changed**: `PUBLISH BUNDLE` encrypts plaintext credentials of connections and protected variables in the published copy with the key of the Orchestrator. Before, they stayed plaintext. The source file doesn't change.
- **Who is affected**: Several Orchestrators that share a database but not a key, and bundles that are published into the database from another computer. A run on a host with another key can't open the values.
- **Migration**: Give all these hosts the same key file with `ETLSQL_MACHINE_KEY_FILE`, or publish through a connection to the Orchestrator, and publish the bundle again. `SECRET:` references work on every host.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.25.0 — Permissions: Published bundles have an owner (#770)
- **What changed**: Only the owner of a bundle, someone with the `MANAGE` right and administrators can publish a new version. Before, everyone who may publish could add a version to every bundle.
- **Who is affected**: Orchestrators with users and groups. Bundles from earlier versions have no owner, so only administrators can publish to them. An Orchestrator with only an API key isn't affected.
- **Migration**: An administrator names an owner for the existing bundles: `etl-sql admin orchestrator adopt --kind BUNDLE --principal-kind GROUP --principal <key>` gives all of them to one group, and `set-owner` changes one bundle.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.25.0 — Syntax: No key file option for bundles (#770)
- **What changed**: `PUBLISH BUNDLE` no longer accepts `ENCRYPT = KEYFILE` and `KEYFILE`. Bundles are always encrypted with the key of the Orchestrator. `PUBLISH DATASET` and `EXPORT DATASET` keep both options.
- **Who is affected**: Scripts that publish a bundle with a key file. A run never read that file, so it couldn't open the values.
- **Migration**: Remove both options. To use your own key file, set `ETLSQL_MACHINE_KEY_FILE` on the Orchestrator host, and publish the bundle again.
- **Diagnostic**: `PUBLISH BUNDLE always encrypts with the key of the Orchestrator, so ENCRYPT can only be MACHINE.`
- **Earliest removal**: N/A

### v0.25.0 — Syntax: Preferred SQL spellings (#541)
- **What changed**: The formatter emits SET BATCH_SIZE, CREATE SSH KEY PAIR, CREATE PGP KEY PAIR and DELETE DIRECTORY CONTENTS. Existing spellings remain valid.
- **Who is affected**: Tools comparing formatted SQL or generated pipeline text.
- **Migration**: Update snapshots to the preferred spellings. SET SET_CUBE_LIMIT and SET MAX_GROUPING_SETS still control the same limit of 1,024 by default.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.25.0 — Parser: Report and Portal words as table names (#737)
- **What changed**: In `db.Summary`, `Summary` is the table. Before, it was an alias, and the statement used the connection without a table. The same was true for about 200 words, such as `Report`, `Page`, `User`, `Folder` and `Usage`.
- **Who is affected**: Scripts with such a name after a dot in `FROM`, `INTO`, `INSERT`, `UPDATE`, `DELETE` or `MERGE`. In Excel they used the first sheet.
- **Migration**: None if the name is the table that you want. Otherwise name the sheet or table that was used.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.25.0 — Connector: FLATFILE with CULTURE (#735)
- **What changed**: A field in the number form of the country is read as the plain number: `12,50` as `12.50`, and `1.234` as `1234` in German. A date in its short form is read as a `DATETIME`. A `TIME` is written as `14:30:05`.
- **Who is affected**: Scripts that read a `FLATFILE` with `CULTURE` and convert such fields themselves, for example with `REPLACE`.
- **Migration**: Remove the conversion, or leave out `CULTURE` to get the text as it is in the file.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.25.0 — Connector: ROOT_PATH of XML and missing folders (#736, #737)
- **What changed**: An XML `ROOT_PATH` that is not in the file, is in it more than once, or names the row itself is an error. So is reading a `DIRECTORY` connection whose folder does not exist. Before, they gave no rows, or only the rows of the first element.
- **Who is affected**: Scripts that take a missing element or folder as "no rows".
- **Migration**: Name the element around the rows. Use `CREATE = ON`, the default, or test the folder with `DIRECTORY_EXISTS` first.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.25.0 — Semantic: Queries that a database runs (#535)
- **What changed**: A query is sent to the database only if it means the same there. Before, unknown parts were copied, and the database could refuse them or read them differently. Such a query now runs in ETL-SQL. Whole-number division gives a whole number, and `NULL` sorts first, in every database.
- **Who is affected**: Queries on one SQL connection that relied on the database's own meaning of a name, such as `CURRENT_USER` or `USER` (now a column name), `ROUND` or `/` in MySQL and Oracle, or Oracle's order of `NULL`. Some queries read more rows than before.
- **Migration**: `EXPLAIN` names the part that is not sent. To use the database's own SQL, put the query in an `EXECUTE ... BEGIN ... END` block.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.25.0 — Semantic: Text and dates in a calculation that a database runs (#752, #751)
- **What changed**: A calculation is sent to a database only if its parts are numbers, or a date and whole days. With text, `+` now runs in ETL-SQL, which adds texts that look like numbers and joins all others. Before, MySQL gave `0` for `first_name + last_name`, PostgreSQL and Oracle stopped with an error, and SQL Server joined `'1' + '2'` to `12` instead of `3`. A date plus or minus whole days works in every database.
- **Who is affected**: Scripts that join texts with `+` on one SQL Server connection: ETL-SQL now reads the rows, which takes longer for a large table. `EXEC (SELECT ...) AT connection` stops with an error for such a `+`.
- **Migration**: Use `||` or `CONCAT` to join texts. The database runs both.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.25.0 — Semantic: A date plus a number in MySQL (#751)
- **What changed**: When MySQL ran the query, `order_date + 1` gave a number such as `20240132`. It is now the next day, as in ETL-SQL. One date minus another is now the number of days. This also applies to `INSERT`, `UPDATE`, `DELETE`, `EXEC (statement) AT connection`, `CHECK` in `CREATE TABLE`, and ODBC connections to MySQL.
- **Who is affected**: Scripts that add to or subtract from a date column of MySQL and expect the number.
- **Migration**: To keep the number, send the query as text: `EXEC ('SELECT order_date + 1 FROM orders') AT connection`.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.25.0 — Runtime: EXEC (statement) AT connection (#535)
- **What changed**: The statement stops with an error that names the part that the database lacks. Before, that part was sent in ETL-SQL syntax. The schema in `sales.orders` is sent; before, it was dropped. Names are quoted for the database.
- **Who is affected**: Scripts using `EXEC (SELECT ...) AT connection` or `EXECUTE connection SELECT ...` with syntax that only the database has.
- **Migration**: Send it as text, `EXEC ('SELECT ...') AT connection`, or use `EXECUTE connection BEGIN ... END`.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.25.0 — TypeSystem: Oracle NUMBER with places (#535)
- **What changed**: A `NUMBER(10,2)` column is read as `DECIMAL(10,2)`. Before, it was a `FLOAT`, which can't hold every amount exactly.
- **Who is affected**: Scripts that read such columns from Oracle and depend on `FLOAT`.
- **Migration**: Use `CAST(amount AS FLOAT)` where a `FLOAT` is needed.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.25.0 — Semantic: ROUND with negative places (#535)
- **What changed**: `ROUND(1250, -2)` gives `1300`, as its page says. Before, it was an error.
- **Who is affected**: Scripts that catch that error.
- **Migration**: None.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.25.0 — Semantic: Generated column names (#611)
- **What changed**: Generated ordinal names start at column_1. Kafka metadata uses lowercase names and SQLite reports rows_affected. Supplied names are preserved.
- **Who is affected**: Scripts using unnamed expressions, VALUES, generated file headers, Kafka metadata or SQLite update results.
- **Migration**: Use column_1, column_2 and subsequent ordinals. Replace Col1 or Column1 references on generated file columns and RowsAffected on SQLite results. Legacy lookup aliases do not change exported headers. Use explicit aliases for persisted contracts.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.25.0 — Semantic: TRANSFORM defaults (#566)
- **What changed**: TRANSFORM uses snake_case for generated names and suffixes. Input spellings and explicit output names are preserved.
- **Who is affected**: Scripts using generated columns and existing SCD2 dimensions.
- **Migration**: Use effective_from, effective_to and is_current in new dimensions. Complete unambiguous legacy dimensions keep their history names automatically. To specify the names explicitly, set EFFECTIVE_FROM_COL='EffectiveFrom', EFFECTIVE_TO_COL='EffectiveTo', IS_CURRENT_COL='IsCurrent'. Use FLAG_COL for a stored custom outlier name.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.25.0 — Connector: Listing metadata (#609)
- **What changed**: Archive and remote listings use file_name and full_path. Worksheet discovery uses sheet_index and sheet_name. Generated headers use lower snake_case.
- **Who is affected**: Consumers of file listings and workbook metadata.
- **Migration**: Update projections and stored headers. Former names remain temporary lookup aliases. Source filenames, sheet names and workbook headers stay unchanged.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.25.0 — Semantic: Generated statement and function columns (#610)
- **What changed**: Fixed result labels now use lower snake_case. Empty table functions retain observed headings when selected into a table.
- **Who is affected**: Scripts and clients reading generated metadata.
- **Migration**: Use value for one-column functions, dummy for DUAL and the updated statement references for summaries. EXPLAIN retains readable captions. FOR JSON and FOR XML keep their compatibility labels for existing consumers. Declared columns and source properties keep their names.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.25.0 — Semantic: Calendar output names (#608)
- **What changed**: GENERATE CALENDAR emits 27 lower snake_case columns in the existing order. Temporary calendar lookups retain legacy aliases.
- **Who is affected**: Calendar queries, stored schemas and file consumers.
- **Migration**: Use date_key, full_date_iso and the other names listed in Data Prep. Map existing storage columns explicitly before writing.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.25.0 — Syntax: statement diagnostics (#564)
- **What changed**: Object hints point to HELP, invalid SET targets explain assignment syntax and DECOMPRESS_DIRECTORY points to DECOMPRESS DIRECTORY.
- **Who is affected**: Tools matching parser messages.
- **Migration**: Use the diagnostic code and position. Write DECOMPRESS DIRECTORY as two words.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.25.0 — Syntax: DROP correction hints (#563)
- **What changed**: DROP TABLE and DROP INDEX hints preserve qualified targets or explain guard placement without a replacement.
- **Who is affected**: Tools matching trailing IF EXISTS diagnostics.
- **Migration**: Move IF EXISTS after the object kind and preserve the full target.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.25.0 — Syntax: Retired SHOW guidance (#554)
- **What changed**: Unknown SHOW statements direct authors to engine catalog queries. Completion omits the retired statement.
- **Who is affected**: Authors and clients consuming parser diagnostics.
- **Migration**: Use SELECT on eng.* tables for inspection.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.25.0 — Runtime: error messages no longer show values from the data (#619)
- **What changed**: An error of a conversion, a table rule, a data quality rule or a database named the value. It now names the column, the type and, for a load into a table, the row number.
- **Who is affected**: Scripts that look for a value or for the old words in `ERROR_MESSAGE()`.
- **Migration**: Look for the column or the rule instead. Use a quarantine rule to see the rows that a load refuses.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.25.0 — Connector: Avro and Parquet files store decimals, dates and bytes with their own types (#636)
- **What changed**: A new Avro file stored a `DECIMAL` as a `double`, which has fewer digits, and a `DATE` or `VARBINARY` as text. They are now Avro's `decimal`, `date` and `bytes`. Reading a file with an Avro `decimal` gives a `DECIMAL`. Parquet cut a decimal after 18 digits without a message. A new file now has room for more, and a number that still doesn't fit stops the statement. Parquet stores `VARBINARY` as bytes instead of text. A Parquet `DATE` column is read as a `DATE` instead of a `DATETIME`.
- **Who is affected**: Programs that read these files and expect a `double` or text. Scripts that add decimals with more than 18 digits after the point to a Parquet file.
- **Migration**: Use `CAST(amount AS FLOAT)` or `CAST(d AS VARCHAR)` to keep the old types, and `CAST(x AS DECIMAL(38,18))` to round. Adding rows to an old file keeps its types.
- **Diagnostic**: `VALUE_NOT_STORABLE`, and the notice `VALUES_CHECKED`
- **Earliest removal**: N/A

### v0.25.0 — Connector: Excel refuses numbers, dates and texts that it would change (#636)
- **What changed**: A whole number over 9,007,199,254,740,992 lost its last digits, a date before 1900 became another date, and a text over 32,767 characters was written although Excel does not allow it. Each now stops the statement. A `DATETIMEOFFSET` lost its offset and is now text. `VARBINARY` was written as `System.Byte[]` and is now hexadecimal text. `BIT` is a real Excel `TRUE` or `FALSE` instead of text.
- **Who is affected**: Scripts that write long ids, old dates or offsets to Excel.
- **Migration**: Use `CAST(id AS VARCHAR)` for long ids and old dates, and `CAST(x AS DATETIME)` for an Excel date without its offset.
- **Diagnostic**: `VALUE_NOT_STORABLE`, and the notice `VALUES_CHECKED`
- **Earliest removal**: N/A

### v0.25.0 — Connector: small corrections in XML, JSON and FLATFILE (#636)
- **What changed**: XML writes `VARBINARY` as base64 instead of a row of digits that nobody could read back, a `TIME` as `10:11:12` instead of `PT10H11M12S`, and a carriage return so that it comes back. JSON reads a very small number, such as `1.5E-30`, as a `FLOAT` instead of 0. FLATFILE with `TRIM = OFF` keeps the spaces at the start of a field. `CAST` of a `FLOAT` with 16 digits to `BIGINT` gives the exact number.
- **Who is affected**: Programs that read a `TIME` from these XML files, and scripts that use `TRIM = OFF` with FLATFILE.
- **Migration**: Accept `10:11:12` for a time, and use `TRIM = ON` or `LTRIM` where leading spaces are not wanted.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.25.0 — Connector: MongoDB keeps the clock time of a DATETIME, and refuses a time that it would change (#636)
- **What changed**: A `DATETIME` was moved from the time zone of the ETL-SQL computer to UTC, so 10:00 could come back as 16:00. It now keeps its clock time. MongoDB stores whole milliseconds and no offset. A time with parts of a millisecond, or a `DATETIMEOFFSET` with an offset other than `+00:00`, was changed without a message. It now stops the statement. `UNIQUEIDENTIFIER` and `TIME` values, which failed, can be written.
- **Who is affected**: Scripts that load dates and times into MongoDB, above all `GETDATE()`. Dates that an earlier version wrote on a computer outside UTC are shifted by its offset.
- **Migration**: Use `CAST(GETDATE() AS DATETIME2(3))`. For a moment with an offset, use `at_time AT TIME ZONE 'UTC'`, or `CAST(at_time AS VARCHAR)` to keep the offset. If you load a collection in several runs, load it again completely, so that old and new dates mean the same.
- **Diagnostic**: `VALUE_NOT_STORABLE`, and the notice `VALUES_CHECKED`
- **Earliest removal**: N/A

### v0.25.0 — Connector: a BigQuery NUMERIC is a DECIMAL, and more types can be written to BigQuery and Snowflake (#636)
- **What changed**: A `NUMERIC` or `BIGNUMERIC` column of BigQuery came back as a class of its client library, which failed in expressions. It is now a `DECIMAL`, and a number with more digits than that is an error. BigQuery takes `DATE`, `TINYINT`, `UNIQUEIDENTIFIER` and `GETDATE()`, and Snowflake takes `DATE` and `TIME`. All of these failed.
- **Who is affected**: Scripts that worked around this with `CAST` keep working.
- **Migration**: Use `CAST(n AS STRING)` in the query that BigQuery runs for numbers with more than 28 digits.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.25.0 — Connector: MySQL FLOAT columns and times through ODBC keep all their digits (#636)
- **What changed**: A MySQL `FLOAT` was read with six digits, so 16777215 became 16777200. It is now read with all its digits. Through ODBC, a `DATETIME` with a fraction, a `DATE`, a `DATETIMEOFFSET` and a NULL for a binary column failed, and a `TIME` lost its fraction. They now arrive as they are.
- **Who is affected**: Scripts that compare or join MySQL `FLOAT` values with numbers that were rounded to six digits.
- **Migration**: Use `ROUND` where the script needs fewer digits.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.25.0 — Connector: Neo4j stores dates, times and bytes as its own types (#636)
- **What changed**: Dates and times were stored as text, and bytes as quoted Base64 text. They are now Neo4j's `DATE`, `LOCAL TIME`, `LOCAL DATETIME`, `ZONED DATETIME` and `BYTES`. When they are read, they are ETL-SQL dates and times, not the driver's own objects. In the JSON that `EXECUTE` returns for a node, a map or a list, a date is ISO text and a point has `srid`, `x` and `y`. A decimal that a Neo4j `FLOAT` would round, and a time outside one day, stop the statement.
- **Who is affected**: Scripts that load dates, times, bytes or decimals with more than about 15 digits into Neo4j, and Cypher that treats such a property as text. With a date in `KEY_COLUMNS`, a load no longer finds nodes that hold the date as text, and creates new ones.
- **Migration**: Convert the properties that earlier versions wrote, before the next load: `MATCH (n:SALE) SET n.day = date(n.day)`, or `localdatetime(n.at)` for a `DATETIME`. To keep text, use `CAST(day AS VARCHAR)` in the query. For decimals, use `CAST(amount AS VARCHAR)`, or `CAST(amount AS FLOAT)` to accept the nearest number.
- **Diagnostic**: `VALUE_NOT_STORABLE`, and the notice `VALUES_CHECKED` for a decimal column
- **Earliest removal**: N/A

### v0.25.0 — Connector: UPDATE, DELETE and MERGE on SQL databases change only the matching rows (#635)
- **What changed**: If ETL-SQL computes the changes itself, as for `MERGE` from a `#temp` table, it used to empty the table and write every row back. For a table with a primary key it now changes the matching rows in place, and only the columns that the statement sets. Tables with generated columns, or with foreign keys that point to them, now work. The database's `UPDATE` and `DELETE` triggers run for the changed rows. A change that another session makes to other rows no longer stops the statement.
- **Who is affected**: Scripts that run such a statement on SQL Server, PostgreSQL, MySQL, Oracle or ODBC tables with a primary key. A statement that swaps keys or moves each key to the next one now fails and changes nothing. A misspelt column in `UPDATE SET` is an error. The login needs the `UPDATE` and `DELETE` privileges for what the statement does.
- **Migration**: To move keys, do it inside `EXECUTE … BEGIN … END`, or in two steps through free values. Check triggers that should not run for loads.
- **Diagnostic**: `DESTINATION_CHANGED`, `AMBIGUOUS_COLUMN`
- **Earliest removal**: N/A

### v0.25.0 — Connector: UPDATE, DELETE and MERGE on Neo4j and MongoDB change only the matching rows (#342)
- **What changed**: These statements used to write all nodes with the label, or the whole collection, back. They now change the matching nodes, relationships or documents in place. Most statements that failed with `REWRITE_LOSES_DATA` work, and changes that other sessions make to other rows no longer stop them. New refusals: deleting a node that has relationships, setting a column that ETL-SQL adds, such as `_labels` or `_to_id` (it was ignored, or moved the relationship), changing a MongoDB `_id`, a misspelt column in the `UPDATE SET` of `MERGE` (it was ignored), and names that differ only in upper and lower case.
- **Who is affected**: Scripts that run `UPDATE`, `DELETE` or `MERGE` on a `NEO4J` connection, or on a `MONGODB` connection to a replica set or sharded cluster. A single MongoDB server works as before.
- **Migration**: Delete the relationships before their nodes, or use `DETACH DELETE` in `EXECUTE`. To move a relationship or change an `_id`, delete the old one and insert a new one. Correct misspelt columns.
- **Diagnostic**: `NODE_HAS_RELATIONSHIPS`, `COLUMN_NOT_STORED`, `AMBIGUOUS_COLUMN`
- **Earliest removal**: N/A

### v0.25.0 — Connector: A write that loses rows stops the run (#633)
- **What changed**: Each connector now says how many rows the other system took. If that is not the number of rows that ETL-SQL sent, the statement fails. It used to succeed. A database that writes all rows in one transaction saves nothing then.
- **Who is affected**: Loads into a table that leaves rows out without an error: a PostgreSQL `BEFORE INSERT` trigger that returns `NULL`, or a SQLite trigger with `RAISE(IGNORE)` or a key with `ON CONFLICT IGNORE`. The PostgreSQL trigger is fine if it puts the row into a child table. In SQL Server, an index with `IGNORE_DUP_KEY = ON` still leaves out duplicates, with the notice `DUPLICATES_LEFT_OUT`, but a `MERGE`, `UPDATE` or `TRANSFORM` that rewrites the table fails if it would lose a row that way.
- **Migration**: Filter those rows in the query, or load a table without such a trigger and move the rows inside `EXECUTE … BEGIN … END`.
- **Diagnostic**: `ROWS_NOT_CONFIRMED`
- **Earliest removal**: N/A

### v0.25.0 — Runtime: The linter stops a run whose write can never work (#633)
- **What changed**: A statement that its connection never runs, such as `SELECT … INTO` on Snowflake or `UPDATE` on SQLite, is a linter error instead of a warning. The run does not start. It used to start and fail at that statement.
- **Who is affected**: Scripts with such a statement, also in a branch that never runs or inside `TRY … CATCH`. A connection that the script defines more than once still gives a warning.
- **Migration**: Remove the statement, or write it in the way that the message suggests.
- **Diagnostic**: `REPLACE_UNSAFE`, `WRITE_NOT_SUPPORTED`, `ETLSQL-SQLITE-PROFILE-Mutation`
- **Earliest removal**: N/A

### v0.25.0 — Connector: Joining text with || in MySQL and ODBC (#749)
- **What changed**: When MySQL ran the whole query, `a || b` returned `0` or `1`, because MySQL reads `||` as OR. It returns the joined text now. Through ODBC the engine joins the text, because the database behind the driver is not known.
- **Who is affected**: Queries on MySQL or ODBC tables that use `||`.
- **Migration**: None. Check data that such a query has loaded before.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.25.0 — Semantic: Column lineage function coverage (#530)
- **What changed**: Column lineage includes functions nested in predicates and other expression children within the same query.
- **Who is affected**: Consumers of functions_applied.
- **Migration**: Allow additional function names in new lineage records.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.25.0 — Runtime: Transform warnings (#585)
- **What changed**: IMPUTE, OUTLIERS and CLEAN warn about ineffective options while preserving execution.
- **Who is affected**: Users who collect transform warnings.
- **Migration**: Use VALUE with CONSTANT, percentile bounds with PERCENTILE and case conversion on text.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.25.0 — Runtime: SCD2 diagnostics (#579)
- **What changed**: SCD2 reports the count of distinct duplicate keys and identifies invalid KEY_COLS and TRACK_COLS at the statement location.
- **Who is affected**: Scripts and tools that inspect SCD2 errors.
- **Migration**: Use literal column lists or identifiers and resolve repeated business keys before loading.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.25.0 — Runtime: SQLite script coordinates (#676)
- **What changed**: SQLite native SQL errors without coordinates now point to the enclosing EXECUTE statement.
- **Who is affected**: Users and tools reading execution diagnostics.
- **Migration**: Treat the reported location as the start of the native block when no inner position is available.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.25.0 — Syntax: Bookmark creation modes (#552)
- **What changed**: CREATE BOOKMARK rejects OR ALTER and OR REPLACE instead of discarding them. Completion omits these modifiers and retired CREATE TAG and CREATE LINEAGE forms.
- **Who is affected**: Scripts with unsupported bookmark modifiers.
- **Migration**: Use plain CREATE BOOKMARK with a new name.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.25.0 — Syntax: Boolean SET formatting (#551)
- **What changed**: The AST formatter preserves SET PERSIST ON and OFF. Completion omits unsupported equals signs for persistence, profiling, WHAT_IF and spill switches.
- **Who is affected**: Clients that format parsed scripts or use completion.
- **Migration**: Use ON or OFF directly after these setting names.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.25.0 — Syntax: Report actions (#545)
- **What changed**: Formatted report actions preserve REFRESH_REPORT. Grammar and diagnostics distinguish button actions from visual EMIT_FILTER clauses.
- **Who is affected**: Report authors and formatter clients.
- **Migration**: Use REFRESH_REPORT in authored scripts.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.25.0 — Semantic: Temporary table lint checks (#531)
- **What changed**: INSERT and UPDATE lint checks follow temporary column additions, drops and renames in statement order.
- **Who is affected**: Scripts that alter temporary tables before writing to them.
- **Migration**: Use the current column name after each change.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.25.0 — Semantic: Unused connection warnings (#591)
- **What changed**: The linter counts TRANSFORM sources and destinations as connection uses.
- **Who is affected**: Scripts that use a connection only in TRANSFORM.
- **Migration**: Remove suppressions for these false warnings.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.25.0 — Portal: Report failure actions (#687)
- **What changed**: The report viewer retains History, Structure, Dependencies and authorized Design actions after a failed run. Admin Reports shows refresh status, sanitized errors and a Failed only filter.
- **Who is affected**: Report readers and designers.
- **Migration**: Use the viewer toolbar to investigate or retry.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.25.0 — Portal: Audit searches and subscription times (#682)
- **What changed**: Audit searches and CSV exports match partial action names without case sensitivity. Active subscriptions show their next planned run when the stored time is missing or past.
- **Who is affected**: Portal users and audit API clients.
- **Migration**: Compare returned action names exactly if required. Treat the next run as a schedule estimate.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.25.0 — Lineage: Dataset storage lineage (#679)
- **What changed**: Dataset storage writes stay in lineage history and no longer count as separate governed assets.
- **Who is affected**: Stewards and clients reading lineage operations.
- **Migration**: Expect DATASET_STORAGE_WRITE for new internal dataset storage inserts. Unmarked history remains visible.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.25.0 — Portal: Orchestrator owners and footer (#668)
- **What changed**: Orchestrator shows matching catalog owner names and reserves space for third-party notices.
- **Who is affected**: Operators viewing catalog jobs.
- **Migration**: No action required.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.25.0 — Portal: Folder creation and scheduled revisions (#669)
- **What changed**: Authorized lookups of absent recovery drafts return 204. Portal trims surrounding slashes from new folder names. Studio identifies the saved revision and offers a separate publish action for an outdated schedule.
- **Who is affected**: Folder creators, pipeline authors and Studio recovery clients.
- **Migration**: Review the schedule before publishing a saved revision. Existing folder paths are unchanged. Handle HTTP 204 without parsing JSON when an authorized recovery lookup finds no draft.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.25.0 — Portal: Report export after a failed refresh (#680)
- **What changed**: The viewer marks a failed refresh and disables Export until a successful run.
- **Who is affected**: Readers opening a retained snapshot after a failed run.
- **Migration**: Refresh the report successfully before exporting.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.25.0 — Portal: Job history and recovery (#686)
- **What changed**: Refresh reloads open job history and Triage. A later successful run marks the job recovered without removing failed runs.
- **Who is affected**: Operators using the Orchestrator page.
- **Migration**: No action required.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.25.0 — Portal: Studio report descriptions and first runs (#677)
- **What changed**: Studio fills blank report descriptions from header tags and the viewer skips missing snapshots before the first run.
- **Who is affected**: Report authors and readers.
- **Migration**: Save a report again to fill an empty description from its header.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.25.0 — PostgreSQL: TRANSFORM target columns (#588)
- **What changed**: PostgreSQL TRANSFORM writes use exact or unique case-insensitive target column names and check them in WHAT_IF.
- **Who is affected**: PostgreSQL users with mixed-case or generated column names.
- **Migration**: Specify exact names for ambiguous columns.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.25.0 — Portal: Job Change Log times and users (#688)
- **What changed**: The job Change Log reads stored timestamps without offsets as UTC. Admins can see usernames for recorded user IDs.
- **Who is affected**: Operators outside UTC and Portal administrators.
- **Migration**: No action required.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.25.0 — Portal: Triage groups by the failure after linter warnings (#671)
- **What changed**: Different failures with the same warning prefix can now appear as separate incidents.
- **Who is affected**: Operators reviewing Triage and clients reading incident signatures.
- **Migration**: Refresh Triage and use the new signatures. Run IDs are unchanged.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.25.0 — Portal: Run actions follow scheduler status (#670)
- **What changed**: Portal recognizes FAILURE for resume and hides cancellation for terminal runs, even without a finish time.
- **Who is affected**: Operators viewing run history or inspecting a run.
- **Migration**: No configuration change required.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.25.0 — PostgreSQL: Expressions in remote queries (#534)
- **What changed**: PostgreSQL can execute previously rejected remainder, date, position and trim expressions. Variables inside BETWEEN, LIKE and CASE are bound as parameters.
- **Who is affected**: Scripts sending these expressions to PostgreSQL.
- **Migration**: No edits required. Check code that handles a failed query because the query can now succeed.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.25.0 — Portal: Missing ScriptRun permission (#678)
- **What changed**: The Studio ScriptRun capability check returns an error message in the HTTP 403 response.
- **Who is affected**: Clients receiving a ScriptRun denial.
- **Migration**: Continue checking the status code and allow a JSON error body.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.25.0 — Runtime: SQL Server TIME reads through ODBC (#616)
- **What changed**: Queries and table reads that failed with SS_TIME_EX now return time values with fractional seconds and preserve nulls.
- **Who is affected**: SQL Server users reading TIME through ODBC Driver 17.
- **Migration**: No change required. Keep explicit text casts if downstream steps expect strings.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.25.0 — Runtime: Local state keeps the script extension (#556)

- **Change** Scripts such as `job.sql` and `job.etlsql` now keep separate state, so one no longer skips rows loaded by the other.
- **Who is affected** Local runs using watermarks or job state.
- **Migration** Verify which script owns `job.etlstate` before renaming it to `job.sql.etlstate.json` for `job.sql`. Reconcile shared watermarks with the destination first. Starting without state can replay rows.
- **Diagnostic** N/A

### v0.25.0 — Runtime: Watermark keys identify one source (#557)

- **Change** Empty watermark keys and keys reused across tables or columns now stop the run. Local keys ignore case by default, so later runs can skip previously repeated rows.
- **Who is affected** Scripts using WATERMARK or local job state.
- **Migration** Give each source a distinct key. Reconcile conflicting saved values or use `SET CASE_SENSITIVE ON` before accessing local state to keep differently cased keys separate.
- **Diagnostic** N/A

### v0.25.0 — Runtime: Invalid watermarks fail before filtering (#558)

- **Change** An invalid saved watermark or INITIAL on a typed in-memory column now stops the query instead of silently returning no rows.
- **Who is affected** Incremental queries over typed temporary tables.
- **Migration** Correct the saved value or INITIAL to match the column type before retrying.
- **Diagnostic** N/A

### v0.25.0 — Runtime: Directory plans are checked before writing (#618)

- **Change** SYNC DIRECTORY, ENCRYPT DIRECTORY and DECRYPT DIRECTORY now check the local file plan before creating output. A rejected plan leaves the destination unchanged.
- **Who is affected** Scripts that process folders.
- **Migration** Correct the reported file and retry. Later I/O failures can still leave partial output.
- **Diagnostic** N/A

### v0.25.0 — Runtime: PostgreSQL reads reject unsupported values (#590)

- **Change** PostgreSQL reads now stop and name the column when a date or timestamp is infinite, an array is present, an interval cannot round-trip or a numeric value exceeds the engine range. Rewrites no longer silently substitute finite dates.
- **Who is affected** PostgreSQL queries and table rewrites.
- **Migration** Convert these columns explicitly in the source query or keep the operation in native PostgreSQL.
- **Diagnostic** N/A

### v0.25.0 — Runtime: TRANSFORM counts target changes (#573)

- **Change** `@@ROWCOUNT` after `DEDUPLICATE` excludes rejected rows. `SCD2` counts versions closed plus versions opened, so unchanged loads now return zero.
- **Who is affected** Scripts checking TRANSFORM row counts.
- **Migration** Read the reject table for reject counts and query the dimension for its total size.
- **Diagnostic** N/A

### v0.25.0 — Runtime: Drill charts aggregate at the root (#620)

- **Change** DRILL_IN charts now show totals at the first level on load and after drilling up. These totals can differ from the first detail row displayed previously.
- **Who is affected** Reports using DRILL_IN.
- **Migration** Include every hierarchy column and the unaggregated measure in SOURCE.
- **Diagnostic** N/A

### v0.25.0 — Runtime: TOP_N_OTHERS accommodates the rollup label (#584)

- **Change** TOP_N_OTHERS now returns only category, value and BY_GROUP columns. When a text category is too narrow for the rollup label, TOP_N_OTHERS widens the output column to VARCHAR.
- **Who is affected** Scripts with short category columns.
- **Migration** Check downstream column widths for the full label.
- **Diagnostic** N/A

### v0.25.0 — Runtime: Blank output names fail at the statement (#581)

- **Change** PIVOT and SELECT INTO reject blank column names before writing the result. Later statements no longer run before the error appears.
- **Who is affected** Scripts using blank pivot labels or output aliases.
- **Migration** Replace empty or whitespace-only labels and aliases with nonempty names.
- **Diagnostic** N/A

### v0.25.0 — Runtime: Unique comparison dates (#582)

- **Change** PERIOD_COMPARISON stops when a group contains multiple rows for one calendar date. Earlier versions compared each row with a combined prior total.
- **Who is affected** Scripts with repeated dates within a group.
- **Migration** Aggregate to one row per date and group before comparing.
- **Diagnostic** N/A

### v0.25.0 — Runtime: Date bounds only limit generated rows (#575)

- **Change** FILL_DATES keeps source rows outside the requested range and skips occupied calendar periods. Weeks start on Monday.
- **Who is affected** Scripts using bounded ranges or off-grid dates.
- **Migration** Filter the source explicitly if you want to exclude rows outside the range.
- **Diagnostic** N/A

### v0.25.0 — Runtime: Distinct rollup labels (#576)

- **Change** TOP_N_OTHERS stops if a generated label matches a category in the same group. Matching follows CASE_SENSITIVE.
- **Who is affected** Scripts with a category named Others or a matching custom label.
- **Migration** Set OTHERS_LABEL to an unused name.
- **Diagnostic** N/A

### v0.25.0 — Runtime: Empty delimited inputs (#577)

- **Change** SPLIT in ROWS mode now treats an empty string like NULL. KEEP_EMPTY defaults to ON and returns a NULL value. OFF drops the row.
- **Who is affected** Scripts splitting empty strings.
- **Migration** Use consecutive delimiters to represent empty fields inside a list.
- **Diagnostic** N/A

### v0.25.0 — Runtime: Preserve unknown phone formats (#583)

- **Change** PHONE in CLEAN and STANDARDIZE preserves unrecognized text, including extensions and multiple numbers. CLEAN reports how many values it could not format.
- **Who is affected** Scripts relying on stripped digits or NULL for nonnumeric text.
- **Migration** Review unchanged values before loading them into phone fields.
- **Diagnostic** N/A

### v0.25.0 — Runtime: Local state file errors (#627)

- **Change** Local scripts stop if the state path is inaccessible or points to a directory. Saving replaces the previous file only after the new state is fully written.
- **Who is affected** Scripts with an unusable local state path.
- **Migration** Check the state file and folder permissions before retrying.
- **Diagnostic** N/A

### v0.25.0 — Runtime: Duplicate table options (#565)

- **Change** A repeated option in a table WITH list now stops the script. Previously the last value could silently change the watermark.
- **Who is affected** Scripts repeating table options even with different capitalization.
- **Migration** Keep one value per option and check the saved watermark against the destination before restarting.
- **Diagnostic** N/A

### v0.25.0 — Runtime: Omitted literal grouping keys (#521)

- **Change** GROUPING SETS, CUBE and ROLLUP now return NULL for literal keys omitted from a group.
- **Who is affected** Queries that group by a constant in some sets.
- **Migration** Use a separate constant outside the grouping keys for a label that applies to every row.
- **Diagnostic** N/A

### v0.25.0 — Runtime: Invalid grouping, joins and windows (#522)

- **Change** Queries now stop on aggregate grouping keys, ungrouped sort columns even on empty input, repeated table names without distinct aliases, reversed window bounds, NULL frame offsets and nonpositive NTH_VALUE positions.
- **Who is affected** Scripts that previously returned misleading rows or NULL for these cases.
- **Migration** Group by nonaggregate keys, sort by grouped columns or aggregates, give each table a distinct alias, order the frame bounds, supply non-null offsets and count positions from 1.
- **Diagnostic** N/A

### v0.25.0 — Runtime: Scheduled sandbox jobs retain state (#613)

- **Change** Scheduled inline jobs in the Docker sandbox now keep watermarks and saved values between successful runs. A concurrent change stops the older run from overwriting newer values.
- **Who is affected** Sandbox jobs using WATERMARK, GET_JOB_STATE or SET_JOB_STATE.
- **Migration** Update the sandbox worker image, configure a verified tenant identity and check the destination before the first run.
- **Diagnostic** N/A

### v0.25.0 — Runtime: Job listings show attached schedules (#659)

- **Change** Job listings now show linked cron expressions and time zones in schedule name order.
- **Who is affected** Scripts reading eng.jobs.schedule or the scheduled jobs API.
- **Migration** Update comparisons that expect an interval label on cron jobs.
- **Diagnostic** N/A

### v0.25.0 — Runtime: Portal governance applies configured checks (#662)

- **Change** Portal scores and findings now reflect enabled glossary coverage and workspace tag requirements.
- **Who is affected** Portal users with custom required tags or active glossary checks.
- **Migration** Review the Portal workspace policy and active aliases, then rerun the governance scan.
- **Diagnostic** N/A

### v0.25.0 — Runtime: Catalog search matches all words (#689)

- **Change** Portal report search now requires a match for each word and uses report-specific lineage.
- **Who is affected** Users who relied on partial matches across multiple search words.
- **Migration** Use fewer words to broaden the search.
- **Diagnostic** N/A

### v0.25.0 — Runtime: Resume keeps pending job state (#612)

- **Change** A successful resume now commits watermarks and job state set before the checkpoint. Later runs can read fewer rows.
- **Who is affected** Scripts using `--resume` with `WATERMARK` or `SET_JOB_STATE`.
- **Migration** Resume from the original path. Checkpoints created before v0.25.0 lack pending values. Check the destination for duplicates when recovering those runs.
- **Diagnostic** N/A

### v0.24.0 — Semantic: `TRANSFORM ... USING SCD2` keeps the history exact (#567, #568, #569)
- **What changed**: A load took the column types of the snapshot, so narrower ones shortened every stored value. An `EFFECTIVE_DATE` before the current version wrote versions that end before they start or overlap, and a time in it was dropped. A key with several current rows got a new version for each. The target now keeps its types, and such loads fail and change nothing.
- **Who is affected**: Scripts that use `SCD2` with a snapshot whose column types differ from the target, that load snapshots out of order, that pass a time such as `GETDATE()` as `EFFECTIVE_DATE`, or whose target has several current rows for a key.
- **Migration**: Load snapshots in the order of their dates. Use `CAST(... AS DATE)` for `EFFECTIVE_DATE`, or give the target `DATETIME` columns. Keep one current row per key. Check existing dimensions for shortened values, and for versions that end before they start.
- **Diagnostic**: N/A. The errors start with `SCD2`.
- **Earliest removal**: N/A

### v0.24.0 — Runtime: `TRANSFORM` no longer undoes changes of another session (#587)
- **What changed**: A `TRANSFORM` that reads the database table it writes replaced all rows, also those that another session had changed meanwhile. It now compares the rows first and fails without a change.
- **Who is affected**: Scripts that use `SCD2` on a database table, or another algorithm on a database table in place, while others write to that table.
- **Migration**: Run the statement again, or schedule the two jobs apart.
- **Diagnostic**: `DESTINATION_CHANGED`
- **Earliest removal**: N/A

### v0.24.0 — Semantic: `TRANSFORM` refuses to replace source data that the script did not name (#574, #580)
- **What changed**: A result column with the name of a source column replaced its values in `BIN`, `OUTLIERS`, `NORMALIZE`, `ROLLING_AGGREGATE`, `SHARE_OF_TOTAL` and `PERIOD_COMPARISON`. `REJECT_INTO` with the source table of `DEDUPLICATE` replaced that table. An option that was given twice took the last value. All three are now errors.
- **Who is affected**: Scripts that run one of these algorithms twice on the same table, that set `NORM_COL` or a similar option to a source column, or that repeat an option.
- **Migration**: Give the result another name with the option that the error names. Use another table for `REJECT_INTO`. Remove the repeated option.
- **Diagnostic**: N/A. The errors contain `would overwrite the source column`, `cannot be the same as the source table` and `more than once`.
- **Earliest removal**: N/A

### v0.24.0 — Semantic: `MASK_PII` with `REDACT_EMAIL` splits at the last `@` (#586)
- **What changed**: Text with two `@` kept everything after the first one, so `x@y@z.com` became `x***@y@z.com`. It is now `x***@z.com`.
- **Who is affected**: Scripts that mask columns with such values.
- **Migration**: None.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Connector: PostgreSQL `time` columns are read as `TIME`, with seconds (#592)
- **What changed**: A `time` value arrived as a type whose text has only hours and minutes, so `10:11:12` was loaded and written back as `10:11:00`. It is now the engine's `TIME` value with all its digits.
- **Who is affected**: Scripts that read a PostgreSQL `time` column.
- **Migration**: None. Load tables again if they were filled from such a column without a declared `TIME` column.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Connector: PostgreSQL load errors are shorter (#593)
- **What changed**: The error for a rejected row now has less detail. Where the server reports them, it names the line and the column.
- **Who is affected**: Scripts that read more than that from `ERROR_MESSAGE()`.
- **Migration**: Use the reported line and column to find the row in the source.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Runtime: Date-part functions run in the engine when the database reads them differently (#594)
- **What changed**: `DATEPART`, `DATENAME`, `DATEADD`, `DATEDIFF`, `DATE_PART` and `DATE_TRUNC` were sent to every database. Most failed, because the part was read as a column name. The engine now runs the query. On SQL Server this also applies to `DATEPART` with `WEEK` or `WEEKDAY` and to `DATENAME` with `WEEK`, `WEEKDAY` or `QUARTER`, whose results depended on the server.
- **Who is affected**: Queries on SQL Server tables that use those parts: week numbers now follow ISO 8601, a quarter is `Q1`, and `WEEKDAY` 1 is always Sunday. Such a query reads its rows into the engine.
- **Migration**: Use native SQL inside `EXECUTE ... BEGIN ... END` to keep the server's own numbering.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Runtime: Statements for a whole folder follow the rules for its files
- **What changed**: `COMPRESS`, `MOVE`, `RENAME` and `DELETE DIRECTORY`, and `COMPRESS FILE` with a folder, now check everything in the folder before they start: protected places, paths and file types that an administrator blocked and, if the statement changes the folder, the rules for writing. The built-in list of refused file types does not apply to the contents. `MOVE`, `RENAME` and `DELETE DIRECTORY` also refuse a folder with scripts (`.etlsql`, `.rptsql`, `.sql`, `.etls`, `.py`, `.js`, `.sh`, `.bat`, `.cmd`).
- **Who is affected**: Scripts that archive, move or delete such folders, for example a work folder with generated `.sql` files.
- **Migration**: Keep scripts, and files that a script may not use, out of folders that a script moves or deletes, or do this step outside ETL-SQL.
- **Diagnostic**: N/A. The errors are the ones for a single file, such as `Script Immutability Guardrail`.
- **Earliest removal**: N/A

### v0.24.0 — Runtime: `TRANSFORM` errors no longer contain data
- **What changed**: Errors about a bad row name the table and the column, but not the value or the key. Error text is kept in logs and the job history.
- **Who is affected**: Scripts that read a value from `ERROR_MESSAGE()` after a failed `TRANSFORM`.
- **Migration**: Query the source for the row. The [`SCD2` page](docs/reference/transform/scd2.md#find-the-rows-behind-an-error) has examples.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Connector: Encrypted files are standard OpenPGP (#539)
- **What changed**: `PASSWORD` and `KEYFILE` wrote a format that only ETL-SQL could open, also in files named `.pgp`. `ENCRYPT FILE`, `ENCRYPT DIRECTORY` and file connections with `ENCRYPT = ON` now write OpenPGP (AES-256), which GnuPG, Kleopatra and other tools open. File connections take `PGP_KEY` and can sign. The names changed too: `ENCRYPT FILE ... PASSWORD` adds `.pgp` (was `.enc`); a connection to `sales.csv` with `COMPRESS` writes `sales.zip` (was `sales.csv.zip`), and `sales.zip.pgp` when it also encrypts (was `sales.csv.zip`, which no ZIP tool opened); `COMPRESS FILE 'sales.csv'` without a file name in `TO` writes `sales.zip` (was `sales.csv.zip`), and `DECOMPRESS FILE 'sales.zip'` without `TO` extracts to the folder `sales`; `ENCRYPT = MACHINE` and `PORTAL`, which still write the ETL-SQL format, use `.etlenc` (was `.pgp`). `KEYFILE` encrypts no new files. Dataset files and `EXPORT DATASET` are unchanged.
- **Who is affected**: Scripts that use `ENCRYPT FILE` or `ENCRYPT DIRECTORY` with `PASSWORD` or `KEYFILE`, a file connection with `ENCRYPT` or `COMPRESS`, or `COMPRESS FILE` without a file name in `TO`. Jobs that pick the files up by name. Older ETL-SQL versions can't open the new files from a password; `DECRYPT FILE ... PASSWORD` needs 0.24.
- **Migration**: Change the names where a script or another system uses them, or set the old one with `PATH = 'sales.csv.zip'`, which stays as it is, or `COMPRESS FILE 'sales.csv' TO 'sales.csv.zip'`. Replace `KEYFILE` with `PGP_KEY` and the recipient's public key; `CREATE PGP_KEY_PAIR` makes a pair. Old files need no conversion: `DECRYPT` and file connections open them with the same `PASSWORD` or `KEYFILE`, also under their old names. Rows added to an old file go to a new file with the new name that also holds the old rows; delete the old file when you no longer need it. To give an old file to somebody else, decrypt it and encrypt it again.
- **Diagnostic**: `KEYFILE no longer encrypts files, because only ETL-SQL can open the result.` `'sales.zip' holds 'sales.json', which is not the file of this connection, 'sales.csv'.` `'sales.zip' holds 'sales.json', which does not come from 'sales.csv'.` The changed names have none.
- **Earliest removal**: N/A

### v0.24.0 — Semantic: `OUTPUT` on a change that a connected database makes itself is an error (#537)
- **What changed**: `UPDATE ... OUTPUT` and `DELETE ... OUTPUT` on a table of a connected database, and `MERGE ... OUTPUT` between two tables of one SQL Server connection, made the change and gave no `OUTPUT` rows, without a message. They are an error now, before anything changes. `INSERT ... OUTPUT`, `#temp` tables and a `MERGE` from a `#temp` table work as before.
- **Who is affected**: Scripts with such a statement. Their audit tables stayed empty. SQLite is not affected.
- **Migration**: For `MERGE`, load the source into a `#temp` table and merge from it. For `UPDATE` and `DELETE`, copy the rows first, as in `SELECT id, tier INTO #before FROM dw.customers WHERE id = 1`, and remove `OUTPUT`.
- **Diagnostic**: `OUTPUT is not available here, because the database runs this UPDATE of dw.customers itself and the changed rows do not come back. Nothing was changed.`
- **Earliest removal**: N/A

### v0.24.0 — Semantic: Aggregates in a connected database keep `DISTINCT` and `FILTER` (#533)
- **What changed**: When a query ran in a connected database, `DISTINCT`, `FILTER (WHERE ...)` and `WITHIN GROUP (ORDER BY ...)` of an aggregate were left out without a message. `COUNT(DISTINCT customer)` counted every row with a customer. All of them count now. Queries on `#temp` tables, files and SQLite were always right.
- **Who is affected**: Scripts with such an aggregate in a query that reads only SQL Server, PostgreSQL, MySQL, Oracle, Snowflake, BigQuery or ODBC tables of one connection. Their results change to the right ones.
- **Migration**: Compare stored results of such queries, and run the scripts again where they are wrong. Remove workarounds.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Semantic: `FILTER` on a function that is not an aggregate is an error (#523)
- **What changed**: `LAG(x) FILTER (WHERE x <> 2) OVER (ORDER BY x)`, `UPPER(name) FILTER (WHERE id > 2)` and the like ran as if `FILTER` was not there. They are an error now, as in PostgreSQL and DuckDB.
- **Who is affected**: Scripts with `FILTER` on a window function such as `ROW_NUMBER`, `RANK`, `LAG`, `LEAD` or `FIRST_VALUE`, or on a function for one value.
- **Migration**: Remove the `FILTER` to keep the result. To leave out rows, filter them in a subquery: `SELECT LAG(x) OVER (ORDER BY x) FROM (SELECT x FROM #t WHERE x <> 2) t`. For one value, use `CASE WHEN`.
- **Diagnostic**: `LAG is not an aggregate function of ETL-SQL, so it cannot have FILTER.`
- **Earliest removal**: N/A

### v0.24.0 — Semantic: A CTE keeps the types of its columns (#517)
- **What changed**: A CTE turned every value of its query into text. Numbers, dates and `BIT` values keep their types now. Through a CTE, `i / 4` for an `INT` of 9 was 2.25 and is 2, and `WHERE b = 1` on a `BIT` lost rows that it returns now. A recursive CTE also keeps `TINYINT`, `SMALLINT`, `FLOAT` and columns that start with `NULL`.
- **Who is affected**: Scripts that calculate with or compare columns of a CTE, and scripts that write a CTE to a new table: the new table has the real types instead of text.
- **Migration**: None in most scripts. For a fraction from two `INT` columns, write `i / 4.0`. Where text is needed, use `CAST(column AS VARCHAR(50))`.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Semantic: Window functions inside expressions of a grouped query have a value (#518)
- **What changed**: With `GROUP BY`, an expression around a window function, such as `SUM(a) - LAG(SUM(a)) OVER (ORDER BY m)`, was always `NULL`. It has its value now. `QUALIFY d > 5` for `a - LAG(a) OVER (...) AS d` compared the result of `LAG`; it compares `d` now.
- **Who is affected**: Scripts with such expressions, and scripts that filter on the alias of one with `QUALIFY`. They get different rows.
- **Migration**: Remove workarounds that replaced the `NULL`. No other change is needed.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Semantic: A rank without `ORDER BY` is always an error (#524)
- **What changed**: `RANK`, `DENSE_RANK`, `PERCENT_RANK` and `CUME_DIST` without `ORDER BY` in the `OVER` clause were an error for a small table only. A table that was large enough for the disk got values without meaning, and an empty table got no error. All of them get the error now.
- **Who is affected**: Scripts that call these functions for large or empty tables without `ORDER BY`.
- **Migration**: Add `ORDER BY` to the `OVER` clause. Without an order, use `ROW_NUMBER()`.
- **Diagnostic**: `RANK() requires an ORDER BY clause in the OVER window.`
- **Earliest removal**: N/A

### v0.24.0 — Semantic: Percentiles need `WITHIN GROUP` (#519)
- **What changed**: `PERCENTILE_CONT` and `PERCENTILE_DISC` without `WITHIN GROUP (ORDER BY ...)`, or with more than one argument, returned `NULL`. They are an error now.
- **Who is affected**: Scripts that use the form of another database, such as `PERCENTILE_CONT(amount, 0.5)`.
- **Migration**: Write `PERCENTILE_CONT(0.5) WITHIN GROUP (ORDER BY amount)`.
- **Diagnostic**: `PERCENTILE_CONT needs one fraction and WITHIN GROUP (ORDER BY ...)`
- **Earliest removal**: N/A

### v0.24.0 — Semantic: `MIN` and `MAX` order values as `ORDER BY` does (#350)
- **What changed**: `MIN` and `MAX` compared text by the language of the machine, and read `'00123'` as text where `ORDER BY` reads it as a number. They use the order of `ORDER BY` now: numbers, then dates, then other text. `MAX` of `'Zebra'` and `'_x'` was `'Zebra'` and is `'_x'`. They also follow `SET CASE_SENSITIVE`.
- **Who is affected**: Scripts that use `MIN` or `MAX` on text with punctuation, accents or leading zeros, or that differs only in case. Numbers and dates give the same result as before.
- **Migration**: None in most scripts. Compare the result with `SELECT TOP 1 ... ORDER BY` on the same column.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Runtime: Portable programs need their whole folder (#326)
- **What changed**: The portable CLI and companion programs now share .NET and the engine in the program folder. Copying only the executable no longer works.
- **Who is affected**: Users who copy an executable out of the archive or stage it alone for deployment or rollback.
- **Migration**: Copy the complete `bin` folder, including its subdirectories. Keep shortcuts and scheduled jobs pointed at the executable in that folder. For jobs that copy one executable, use the separate `ETL-SQL-CLI-v<version>-<rid>.zip` from the same release. Neither option requires a separate .NET installation.
- **Diagnostic**: N/A. This happens before script execution.
- **Earliest removal**: N/A.

### v0.24.0 — Connector: Native SQL on a file runs only the whole read (#499)
- **What changed**: Text after `SELECT * FROM FILE` in a native block on a CSV, JSON, Avro or Parquet connection was ignored, so `SELECT * FROM FILE WHERE id = 1` returned every row. The same was true for `SELECT * FROM ROOT` on XML, and for `WITH` values. It is an error now.
- **Who is affected**: Scripts with `EXECUTE … BEGIN … END` or `EXEC … AT` on a file connection that write more than the plain read.
- **Migration**: Use an ordinary query on the connection, such as `SELECT * INTO #t FROM f WHERE id = 1`.
- **Diagnostic**: `This FLATFILE connection cannot run SQL statements of its own`

### v0.24.0 — Runtime: `WITH` values that cannot be used are an error (#497)
- **What changed**: A `WITH` value for a MongoDB command or for a local `EXEC (@sql)` was ignored without a message. A Neo4j marker without a value, such as `?0`, or `?3` with two values, was `NULL`. All of these are errors now, before anything is sent.
- **Who is affected**: Scripts that pass `WITH` to a MongoDB connection or to `EXEC (@sql)` without `AT`, and Cypher blocks with more markers than values.
- **Migration**: Remove `WITH` from the MongoDB command. In a local `EXEC (@sql)`, use the script's variables in the text, as in `SELECT @id`. In Cypher, supply a value for each marker; markers start at `?1`.
- **Diagnostic**: `MongoDB commands do not support WITH parameters`, `WITH parameters on EXEC require an AT <connection> target`, `Parameter marker ?3 has no value: WITH supplies 2 values`

### v0.24.0 — Semantic: Lineage with hidden servers shows the alias (#266)
- **What changed**: With `SET NO_SAVE_CONNECTION = ON`, lineage shows the alias of a connection instead of its database: `dw.dbo.Orders` instead of `Sales.dbo.Orders`. A BigQuery project in a table name is left out.
- **Who is affected**: Scripts that use this setting and read `target_physical` or `source_physical` from `eng.lineage`, and tools that read their lineage reports.
- **Migration**: Give the connection a `LINEAGE_NAME`, such as `LINEAGE_NAME='Sales'`. Lineage then shows `Sales.dbo.Orders` again.
- **Diagnostic**: N/A.

### v0.24.0 — Tables: `ROLLBACK` undoes `ALTER TABLE` on a temp table (#477)
- **What changed**: `ADD`, `DROP COLUMN` and `RENAME COLUMN` on a `#temp` table inside a transaction are undone by `ROLLBACK`. The rows went back, but the changed columns stayed.
- **Who is affected**: Scripts that change the columns of a temp table in a transaction, roll it back, and then use the new columns.
- **Migration**: Run the `ALTER TABLE` before `BEGIN TRANSACTION`, or again after the `ROLLBACK`.
- **Diagnostic**: The later statement reports that the column does not exist.

### v0.24.0 — Connector: Tables that can't be replaced safely are refused (#260)
- **What changed**: `SELECT … INTO`, `MERGE` and the other statements that write a whole table emptied a Snowflake or BigQuery table, or a MySQL table without transactions such as MyISAM, and then wrote the rows. A failure in between lost the old rows. They are an error now, before a change.
- **Who is affected**: Scripts that replace such a table or `MERGE` into it. `INSERT INTO`, and `UPDATE` and `DELETE` that the database runs itself, still work.
- **Migration**: Use `TRUNCATE TABLE` and then `INSERT INTO` if the table may be empty after a failure. For `MERGE`, load a staging table and run the database's own statement inside `EXECUTE … BEGIN … END`. A MySQL table can also be converted to InnoDB.
- **Diagnostic**: `REPLACE_UNSAFE` (also from the linter), `MYSQL_REPLACE_UNSAFE`

### v0.24.0 — Semantic: A column name that two joined tables have is an error (#475)
- **What changed**: A name without a table, such as `v` in `SELECT v FROM #d d JOIN #p p ON d.id = p.id`, meant the left table when the join ran in memory and the right table when it spilled to disk. It is an error now if both tables have the column.
- **Who is affected**: Joins that use such a name in any clause, also from a subquery. For large joins the old answer was often the wrong one. The old column names of a directory listing, such as `Name`, count too.
- **Migration**: Name the table, as in `d.v`. A column shared by `USING` or `NATURAL JOIN`, and an `ORDER BY` item that is the name of one output column, need no table.
- **Diagnostic**: `Ambiguous column name 'v': d and p have it. Name the table, as in d.v.`

### v0.24.0 — Connector: Local directory listings share a nine-column schema (#473, #474)
- **What changed**: `SELECT *` now returns the same nine snake_case columns from `DIRECTORY()` and `FILE_LIST()` (previously five) and named `DIRECTORY` connections (previously seven). See the [listing schema](docs/reference/connectors/services/directory.md#result-set-schema).
- **Who is affected**: Wildcard exports, positional loads, and scripts that read old field names from wildcard results, including `FOREACH` loops.
- **Migration**: For `INSERT INTO … SELECT *`, provide nine matching target columns or select the required columns explicitly. Use `file_name` after a wildcard in a CTE, subquery or temp table. In `FOREACH @f IN #n`, use `@f.file_name`. To preserve a downstream header, project `file_name AS Name` explicitly.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Numbers: A whole `FLOAT`, `MONEY` or `DECIMAL` result is not an integer (#467)
- **What changed**: A division drops the fraction when both sides are integers. A `FLOAT`, `MONEY` or `DECIMAL` result that was a whole number counted as an integer, so `SUM(money) / 7` was `2` and not `2.857` when the sum was `20`. Such a result keeps its type now. Functions such as `SQRT`, `EXP` and `STDEV` return `FLOAT`, as their pages say.
- **Who is affected**: Scripts that divide such a result. The text of some results is different too: `100.00 / 10.00` is `10.0` and was `10`, and a very small or very large `FLOAT` result has an exponent, such as `1E-05`, as a stored `FLOAT` has.
- **Migration**: Use `CAST(... AS INT)` where the division must drop the fraction, and `CAST(... AS DECIMAL(18, 6))` or `FORMAT` where the text must have no exponent.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Numbers: `AVG`, `ROUND`, `FLOOR` and sums of text are `DECIMAL` (#467)
- **What changed**: A whole result of these was an integer, so a division after it dropped the fraction. `AVG(i) / 2` was `1` and not `1.5` when the average was `3`. They are `DECIMAL` now: `AVG`, `MEDIAN` and `PERCENTILE_CONT`; `ROUND`, `FLOOR`, `CEILING`, `TRUNC` and `ABS` of a `DECIMAL` or of text; `SUM` of numbers that are stored as text; `SAFE_DIVIDE`; and a division where one side is text. Rounding an integer still gives an integer.
- **Who is affected**: Scripts that divide such a result, and scripts that use its text. `FLOOR(3.5)` is `3.0` and was `3`, also in `'Page ' || CEILING(n / 2.0)` and in exported files.
- **Migration**: Use `CAST(... AS INT)` where the result must be an integer or must have no decimal place.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — SELECT: `RIGHT JOIN` and `FULL JOIN` after a comma are an error (#469)
- **What changed**: `FROM a, b RIGHT JOIN c ON ...` joined `a` and `b` first. SQL Server and PostgreSQL join `b` and `c` first, which gives other rows. It is an error now.
- **Who is affected**: Scripts with a comma in `FROM` and a `RIGHT` or `FULL` join after it.
- **Migration**: Write `a CROSS JOIN b RIGHT JOIN c ON ...` for the rows of the old version, or `a CROSS JOIN (SELECT ... FROM b RIGHT JOIN c ON ...) q` for the rows of the other databases.
- **Diagnostic**: Syntax error at the join
- **Earliest removal**: N/A

### v0.24.0 — Types: `CHAR(n)` always has `n` characters (#463)
- **What changed**: `CHAR(n)` and `NCHAR(n)` add spaces at the end of a shorter value, in `CAST`, in table columns and in variables. They did the same as `VARCHAR(n)` before. A column accepts a value that is too long only by spaces at the end, and cuts these. The largest `n` is 8000.
- **Who is affected**: Scripts that join a `CHAR(n)` value to other text, take its `LEN`, or write it to a file: the spaces are part of it. Comparisons, joins and groups do not change.
- **Migration**: Use `VARCHAR(n)`, or `RTRIM(v)` where the spaces are not wanted.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Text: Spaces at the end do not count in a comparison (#463, #465)
- **What changed**: `'ab  ' = 'ab'` is true now, in every comparison: `=`, `<`, `IN`, `LIKE`, `ORDER BY`, joins, `COUNT(DISTINCT)`, `UNIQUE`, foreign keys and data quality rules. `GROUP BY`, `DISTINCT`, `UNION` and `PARTITION BY` already ignored them. These four also ignored tabs, and spaces at the start; they count them now.
- **Who is affected**: Scripts that tell `'ab '` and `'ab'` apart, and scripts that rely on `GROUP BY` to merge `' ab'` and `'ab'`. A `UNIQUE` column refuses the second of `'ab'` and `'ab '`.
- **Migration**: To tell them apart, compare `DATALENGTH` too. To merge spaces at the start, use `GROUP BY TRIM(v)`.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — MERGE: Every equal key matches (#466)
- **What changed**: `MERGE` matches each target row for which `ON` is true. When one target row had exactly the key of the source row, other rows with an equal key were left out, such as `'AB'` for `'ab'`. `WHEN NOT MATCHED BY SOURCE THEN DELETE` deleted them.
- **Who is affected**: A `MERGE` into a table where keys differ only in case, in spaces at the end, or in how a number is written.
- **Migration**: None. To match exact text only, run `SET CASE_SENSITIVE = ON` first.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — MERGE: A table without an alias has its own name (#464)
- **What changed**: `MERGE INTO #a USING #b` knew the tables only as `T` and `S`, which was not documented. It knows them as `#a` and `#b` now, as `SELECT` does. A `MERGE` whose target and source have the same name is an error now. Before, `ON x.id = x.id` compared a column with itself, so every row matched.
- **Who is affected**: Scripts that use `T` and `S` in a `MERGE` without aliases. They get an error for an unknown column. Also a `MERGE` with the same alias for both tables.
- **Migration**: Write the aliases: `MERGE INTO #a AS T USING #b AS S`.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Types: `MONEY` rounds to 4 decimals (#462)
- **What changed**: A `MONEY` value kept all of its decimals. `CAST`, columns and variables now round it to 4 decimals, and a half rounds away from zero.
- **Who is affected**: Scripts that store more than 4 decimals as `MONEY`.
- **Migration**: Use `DECIMAL(p, s)` with the number of decimals you need.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Types: `CAST` to `DATEONLY`, `TIMESPAN` and `BYTEA` converts the value (#461)
- **What changed**: These names were accepted, but `CAST`, columns and variables kept the value as it was. They work as `DATE`, `TIME` and `VARBINARY` now, and a value of another type is an error.
- **Who is affected**: Scripts that use these names.
- **Migration**: Correct the values, or use `TRY_CAST`.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Types: `1,5` is not the number 15 (#455)
- **What changed**: A comma in text was ignored when the text was read as a number, so `CAST('1,5' AS FLOAT)` was 15. Now a comma can only separate groups of three digits, as in `1,234`. `CAST` of other text with a comma is an error, `TRY_CAST` gives NULL, and `'1,5' = 15` is false.
- **Who is affected**: Scripts that read numbers with a decimal comma. They got wrong values.
- **Migration**: Write `CAST(REPLACE(v, ',', '.') AS FLOAT)`.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Types: A number too large for `FLOAT` or `REAL` is an error (#456)
- **What changed**: `CAST('1e309' AS FLOAT)` and `CAST(1e39 AS REAL)` gave infinity. They are errors now, and `TRY_CAST` gives NULL.
- **Who is affected**: Scripts that load such numbers.
- **Migration**: Use `TRY_CAST`, or `FLOAT` in place of `REAL`. The text `Infinity` still gives infinity.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Types: `24:00:00` is not a `TIME` (#457)
- **What changed**: `CAST('24:00:00' AS TIME)` was 24 days. Text with 24 hours or more is an error now. `TIME(n)` cuts the fraction to `n` digits; it was ignored.
- **Who is affected**: Scripts that load durations of a day or more as `hh:mm:ss`. They got days in place of hours.
- **Migration**: Write the days, as in `1.02:03:04` for 26 hours, 3 minutes and 4 seconds.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Tables: A `VARBINARY(n)` column refuses a longer value (#458)
- **What changed**: A `VARBINARY(2)` column stored 3 bytes. That is an error now, as with `VARCHAR(2)`.
- **Who is affected**: Scripts that insert more bytes than the column has.
- **Migration**: Declare the length you need, or `VARBINARY(MAX)`. To cut the value, write `CAST(v AS VARBINARY(2))`.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Functions: Small `FLOAT` values keep their value (#459)
- **What changed**: For a `FLOAT` below 0.0001, `ROUND`, `ABS`, `FLOOR`, `CEILING`, `MOD` and `TRUNCATE` gave NULL, `SAFE_DIVIDE` gave 0, and `=` was false. They give the right result now. Math functions also read text such as `'1.5'` the same way on each computer.
- **Who is affected**: Scripts that use these functions on small `FLOAT` values.
- **Migration**: None.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Parser: A number, a variable or `!` is not a name (#454)
- **What changed**: `SELECT a 1` returned `a` in a column named `1`, and `SELECT a @b` a column named `@b`. These are errors now, also with `AS`. A name directly after a number, such as `0b101` or `5abc`, is an error too.
- **Who is affected**: Scripts with such names, and scripts where a comma or an operator is missing. Those returned a wrong result.
- **Migration**: Add the missing comma or operator. For a column name like `1`, write `AS [1]`. For `5abc`, write `5 AS abc`.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Parser: `1e3` is a number (#453)
- **What changed**: `1e3` was the number 1 with the column name `e3`. It is the `FLOAT` number 1000 now, as in other databases.
- **Who is affected**: Scripts with such a number, and scripts that write a column name like `e3` directly after a number.
- **Migration**: None for numbers. Write `1 AS e3` for the column name.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Runtime: `ASSERT TABLE` finds differences that it missed (#452)
- **What changed**: Two texts such as `'007'` and `'7'` matched because both are numbers. Binary values always matched, and times that differ only in the fraction of a second matched. These differences make the assertion fail now.
- **Who is affected**: Test scripts whose tables have such differences.
- **Migration**: Correct the script or the expected table. To compare texts as numbers, add a `TOLERANCE`, or use `CAST` in both tables.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Runtime: `PARALLEL` refuses a sum over its branches (#451)
- **What changed**: Each branch of `PARALLEL` and `PARALLEL FOR` has its own copy of the variables. `SET @t = @t + 1` in several branches lost the values of the other branches; it is an error now.
- **Who is affected**: Scripts that count or collect values in a variable inside `PARALLEL`. Their results were wrong.
- **Migration**: Insert the values into a `#temp` table, and add them up after the block.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Runtime: `FOR` and `PARALLEL FOR` refuse bounds that they cannot use (#450)
- **What changed**: A fraction was rounded, NULL counted as 0, and a loop with a step of 0 could run without end. These are errors now.
- **Who is affected**: Scripts with such a start, end or step.
- **Migration**: Use whole numbers. Use `COALESCE` or `ROUND` where the value can be NULL or have a fraction.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Runtime: File connections refuse option values that they do not know (#448)
- **What changed**: `FLATFILE`, `JSON`, `XML`, `EXCEL` and `PARQUET` ignored such a value and used another setting: `DELIMITER = ';;'` became a comma, and `COMPRESS = 'maybe'` meant `OFF`. It is an error now. `COMPRESS = TRUE` works like `ON` in each of them. `COUNT_AT_END` needs the word `COUNT`, and a last line of another form is an error; that row used to be dropped. A `FLATFILE` without a `TEXT_QUALIFIER` or with a fixed width refuses values that would break the row. A character that the `ENCODING` does not have is an error; it was written as `?` or as a similar character.
- **Who is affected**: Scripts with a wrong option value, exports to `ANSI` or `ASCII` with other characters, and `JSON`, `XML` or `EXCEL` connections with `COMPRESS = TRUE`, which wrote an uncompressed file.
- **Migration**: Correct the value that the error names. For `HEADER` with the name of a single column, use `HEADER = OFF` and rename `Col1`.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Runtime: `BULK INSERT` refuses options that it cannot use (#447)
- **What changed**: An unknown option, such as `LASTROW` or a misspelled name, and a value that cannot be read were ignored; they are errors now. `HEADER = FALSE` is no longer ignored when `FIRSTROW` is above 1. With `FIRSTROW = 3` or higher, the names in line 1 are used when the line above the data does not have them; the columns used to be paired by position.
- **Who is affected**: Scripts with such options, and loads that skip data rows of a file whose columns are in another order than the table.
- **Migration**: Correct or remove the option. Use `END_AT` in place of `LASTROW`. Add `MAPPING = 'POSITION'` to keep the pairing by position.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Runtime: A line break inside a quoted CSV field stays in the field (#446)
- **What changed**: `FLATFILE` and `BULK INSERT` ended the row at a line break inside quotes, so one row became two damaged rows. The field now keeps the line break. A quote that never closes is an error. A quote that is not at the start of a field is ordinary text; it used to hide the delimiters after it. A written file ends its rows with `ROW_DELIMITER`, which was ignored.
- **Who is affected**: Scripts that read files with line breaks or stray quotes in the text, or that write with `ROW_DELIMITER`.
- **Migration**: Remove code that repaired such rows. If a file uses the quote character for something else, set another `TEXT_QUALIFIER`.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Runtime: A column that the target does not have is an error (#445)
- **What changed**: `INSERT`, `BULK INSERT` and `MERGE` ignored a column that the target table does not have, and its value was lost. That is an error now. A column that is named twice in a column list, or in `MERGE ... UPDATE SET`, is an error too.
- **Who is affected**: Scripts with a misspelled or old column name in a column list or in `MERGE ... UPDATE SET`. Temp tables, files and SQLite tables are affected; other databases already gave an error.
- **Migration**: Correct the name, or remove the column. Check the loaded data: the column that was meant has NULL or its default.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Runtime: `GENERATE_SERIES` gives an error instead of a part of the series (#444)
- **What changed**: A series with more than 1,000,000 values stopped after 1,000,001 without an error, and is an error now. A start, stop or step with a fraction was rounded, and is an error now.
- **Who is affected**: Scripts that create very long series or pass fractions.
- **Migration**: Combine two series with `CROSS JOIN` for more rows. Calculate fractions from whole numbers, such as `value * 0.5`.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Runtime: A script fails if its `.etlstate` file can't be read or saved (#605)
- **What changed**: A script that isn't an Orchestrator job keeps its `WATERMARK` and `SET_JOB_STATE` values in an `.etlstate` file next to it. If that file was damaged, or couldn't be saved, the script only logged a warning and ended as a success. Each run could then load the same rows again. The script fails now. Rows that it has already written stay there.
- **Who is affected**: Scripts that use saved state and run from a read-only folder, or with a damaged or protected `.etlstate` file. Orchestrator jobs keep their state in the database and are not affected.
- **Migration**: Give the account write access to the folder of the script. Correct a damaged file, or delete it to load all rows once. Check the target for duplicate rows if the log has the warning `Failed to commit local job state` or `Failed to read local job state`.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Runtime: `WATERMARK` refuses a query that can lose or repeat rows (#443)
- **What changed**: These had no error and are errors now: the watermark column is not in the select list, `TOP` or `LIMIT` without `ORDER BY` on that column, `OFFSET` or a sample, `WATERMARK` on a joined table or on a table of `MERGE`, `UPDATE` or `DELETE`, a binary column, an `INITIAL` that is NULL, and an `INCLUSIVE` or `STRICT` that is not true or false. A `ROLLBACK`, and an error in a `TRY` block, now put the watermark back.
- **Who is affected**: Scripts that use `WITH (WATERMARK = ...)`.
- **Migration**: Add the watermark column to the select list, and follow the rules on the reference page. Check a saved watermark if the query had another output column with the same name: its value can be too high.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Runtime: `EXPECT SCHEMA` checks `NOT NULL` and more types (#442)
- **What changed**: `NOT NULL`, and a column in a JSON specification without `"nullable": true`, were ignored. The check now fails if a row has NULL in that column. `TIME` and `UNIQUEIDENTIFIER` were treated as the same type. They are different now.
- **Who is affected**: Scripts that use `EXPECT SCHEMA` with `NOT NULL` or with a JSON specification, on data that has NULL.
- **Migration**: Remove `NOT NULL`, or set `"nullable": true`, for a column that may have NULL. `ON DRIFT WARN` logs a warning instead.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Runtime: `WAITFOR` needs `hh:mm:ss`, and `WAIT UNTIL` and `WHILE` use the rule of `IF` (#441)
- **What changed**: `WAITFOR DELAY '3'` waited 3 days, `'24:00:00'` waited 24 days and NULL did not wait. They are errors now. `WAIT UNTIL` went on for a `DECIMAL` or `SMALLINT` 0 and for the text `'false'`; it waits now. `WHILE` with a number never ran; it runs while the number is not 0.
- **Who is affected**: Scripts that give a wait of 24 hours or more, or that use a number or text as the condition of `WAIT UNTIL` or `WHILE`.
- **Migration**: Write the wait as `hh:mm:ss`, below 24 hours. Repeat it in a loop for a longer wait. Compare a condition with a value, such as `@n > 0`.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Runtime: `XMLTABLE` refuses XML that is not well formed (#439)
- **What changed**: It gave an empty table. It is an error now.
- **Who is affected**: Scripts that use `XMLTABLE` on text that may not be XML.
- **Migration**: Use `TRY ... CATCH`, or test the text first.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Runtime: `@@ROWCOUNT` after `BULK INSERT` counts loaded rows (#436)
- **What changed**: Rows that `MAXERRORS` skipped were counted too. They are no longer counted.
- **Who is affected**: Scripts that read `@@ROWCOUNT` after a `BULK INSERT` with `MAXERRORS`.
- **Migration**: Remove a correction for the skipped rows, if the script has one.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Runtime: a wrong `GENERATE` rule is an error (#435)
- **What changed**: An unknown generator wrote its own text into every row, and a wrong argument gave `NULL`. Both are errors now. `SEQUENCE`, `VALUE`, `CHOICE` and `RANDOM_DATE` now give values, `RANDOM(12)` gives a text of 12 characters, and `SEQUENCE()` starts at 1 instead of 0.
- **Who is affected**: Scripts whose `GENERATE` rules look like a function that does not exist, use one of these generators, or have a wrong argument.
- **Migration**: Use a generator from the reference page, or `VALUE('...')` for a fixed text.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Runtime: `GENERATE CALENDAR` writes English names (#434)
- **What changed**: `MonthName`, `MonthShortName`, `DayName` and `DayShortName` were in the language of the server. They are now always English, as in the other date functions.
- **Who is affected**: Scripts that use `GENERATE CALENDAR` on a server with another language than English.
- **Migration**: Join a table with the names you need, or use `CASE`.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Runtime: `EXPECT EXPR` skips unknown conditions, and an unused `ON FAILURE` clause is an error (#432)
- **What changed**: A condition that is unknown because of a `NULL` failed the row; the row now passes, as with every rule except `NOT NULL`. An `ON FAILURE` clause of the statement that no column uses was ignored; it is now an error.
- **Who is affected**: Scripts with `EXPECT EXPR` on columns that can be `NULL`, or with a leftover `ON FAILURE` clause.
- **Migration**: Write `EXPR a IS NOT NULL AND ...`, or add `EXPECT NOT NULL`. Remove the clause, or add a rule with that action.
- **Diagnostic**: `No column uses the clause ON FAILURE <action> of the statement.`
- **Earliest removal**: N/A

### v0.24.0 — Runtime: `AT TIME ZONE` converts each time or gives an error (#431)
- **What changed**: The second `AT TIME ZONE` in one expression was ignored; it now converts the result of the first. A value that is not a date and time was returned unchanged; it is now an error.
- **Who is affected**: Scripts that chain `AT TIME ZONE`, or use it on text that is not always a date.
- **Migration**: Remove a second `AT TIME ZONE` that you don't want. Use `TRY_CAST(x AS DATETIME) AT TIME ZONE ...` to get `NULL` for a value that is not a date.
- **Diagnostic**: `AT TIME ZONE needs a date and time. The value is not one.`
- **Earliest removal**: N/A

### v0.24.0 — Runtime: the rules of a temp table follow standard SQL (#430)
- **What changed**: An `INSERT` that fails now adds no rows; a part of them stayed. `CHECK` accepts a condition that is unknown because of a `NULL`; it refused the row. A foreign key accepts a row with a `NULL` in one of its columns, and gives an error when the other table does not exist; it was not checked. `CREATE UNIQUE INDEX` on several columns makes the combination unique, not each column, and `DROP INDEX` ends the rule. `ALTER TABLE ... ADD ... DEFAULT` fills the existing rows with the default; they got `NULL`.
- **Who is affected**: Scripts with table rules, unique indexes or `ALTER TABLE ... ADD` on temp tables.
- **Migration**: Add `NOT NULL` where a `CHECK` has to refuse `NULL`. Create the other table before you write rows with a foreign key. Create one unique index for each column that has to be unique by itself.
- **Diagnostic**: `The foreign key refers to <table>, but there is no such table.`
- **Earliest removal**: N/A

### v0.24.0 — Semantic: list and ERROR functions do what their reference pages say
- **What changed**: `SORT_LIST(list, 'DESC')` sorted ascending and now sorts descending. `APPEND_TO_LIST(NULL, x)` was `NULL` and is now a list with `x`. `ERROR_NUMBER()`, `ERROR_LINE()`, `ERROR_SEVERITY()` and `ERROR_STATE()` were 0 outside a `CATCH` block and are now `NULL`. The list functions refuse a value that is not a list, and `SORT_LIST` an unknown direction.
- **Who is affected**: Scripts that relied on one of these results, such as `IF ERROR_NUMBER() = 0` outside `CATCH`.
- **Migration**: Use `ERROR_NUMBER() IS NULL`. Pass a list to the list functions.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Syntax: NATURAL and MINUS are not a table alias without AS
- **What changed**: `FROM a NATURAL JOIN b` is a natural join, and `FROM a MINUS SELECT ...` is a set operation. Both words were taken as the alias of `a`.
- **Who is affected**: Scripts that use `natural` or `minus` as a table alias in those places.
- **Migration**: Use another alias, or write `AS natural`.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Semantic: an output column with the name of a source column has its own value
- **What changed**: Next to a window function or `QUALIFY`, `SELECT w AS k` returned the source column `k` when there was one, and `ORDER BY k` on disk sorted by it. Now both use the output column. `ORDER BY` with a window function that is not in the select list was ignored, and now sorts.
- **Who is affected**: Scripts that give an output column the name of another source column, such as `UPPER(name) AS name`.
- **Migration**: None in most scripts. To sort by the source column, name its table, as in `ORDER BY t.k`.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Semantic: `SELECT @a = x` and `SELECT x INTO @a` set the variable
- **What changed**: `SELECT @a = x FROM t` compared the two values and returned the result, and `SELECT x INTO @a` replaced a variable that was declared with a type such as `INT` by a table. Now both set the variable. More than one row, and `SELECT @a = x` together with other columns or `INTO`, are errors.
- **Who is affected**: Scripts that use one of these forms. `SELECT @a = x AS name` is still a comparison, and `INTO @a` still makes a table if `@a` is not declared or is declared as `TABLE`.
- **Migration**: Write a comparison as `SELECT x = @a` or give it a name. Use an aggregate or `TOP 1` with `ORDER BY` for one row.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Semantic: procedure and function calls must match the parameters
- **What changed**: Too many arguments and unknown names were ignored, and a missing argument was `NULL`. Now they are errors.
- **Who is affected**: Scripts with such a call.
- **Migration**: Pass a value for each parameter, or `NULL`.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Semantic: a subquery that is used as one value must return one value
- **What changed**: If the subquery returned more than one row or column, the first one was used. Now it is an error.
- **Who is affected**: Scripts with such a subquery, for example `SET @x = (SELECT id FROM t)`.
- **Migration**: Use an aggregate such as `MAX`, or `TOP 1` with `ORDER BY`, and select one column.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Semantic: parameters, function results and OUTPUT values are converted to their type
- **What changed**: A parameter, the result of a function and a variable that got an `OUTPUT` value kept the type of the value. Now the value is converted to the declared type, and a value that can't be converted is an error. This also applies to `USE SETS`, and to `OUTPUT` from `RUN SCRIPT` and database procedures.
- **Who is affected**: Scripts that rely on another type, for example a function that `RETURNS INT` and returned 3.5. It now returns 3.
- **Migration**: Declare the type that the value needs, such as `DECIMAL` or `VARCHAR`.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Semantic: SET converts the value to the type of the variable
- **What changed**: `SET @x = value` stored the value with its own type. Now it is converted to the declared type of the variable, as `DECLARE` does, and a value that can't be converted is an error.
- **Who is affected**: Scripts that set a variable to a value of another type, for example `DECLARE @x INT; SET @x = 2.7`, which gave 2.7 and now gives 2.
- **Migration**: Declare the variable with the type that it needs, such as `DECIMAL` or `VARCHAR`.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Semantic: date functions refuse an unknown date part
- **What changed**: `DATEPART`, `DATE_PART` and `DATEDIFF` returned 0 for a date part that they did not know, `DATEADD` returned the date without a change, `DATENAME` returned the whole date, and `DATE_TRUNC` and `TRUNC` cut to the day. Now it is an error. The documented parts `WEEK`, `WEEKDAY`, `DAYOFYEAR` and `MILLISECOND` also returned 0 and now work, and `DATENAME` works for every part.
- **Who is affected**: Scripts with a wrong date part, such as `DATEADD(DAYS, 1, d)`, and scripts that use the parts that returned 0.
- **Migration**: Use a date part from the reference, such as `DAY`.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Semantic: characters that are not part of the language are errors
- **What changed**: Characters such as `|`, `&`, `^`, `~`, `{`, `}`, `\` and the backtick were removed from a script. Now they are syntax errors. Text, comments, quoted names and native database blocks are not affected.
- **Who is affected**: Scripts that contain such a character by mistake, that use `a | b` and got `a`, or that quote names with backticks.
- **Migration**: Use `BITOR(a, b)`, `BITAND(a, b)`, `BITXOR(a, b)` or `BITNOT(a)`. Write `[name]` or `"name"` for a quoted name.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Semantic: MATCH_RECOGNIZE finds the matches that the pattern describes
- **What changed**: `{n,m}` is a quantifier, variables give rows back when the rest does not match, aggregates read all rows, and `A.column` is the value of the last row of `A`; it was the first. Groups, `|`, and `AFTER MATCH SKIP` options other than `PAST LAST ROW` and `TO NEXT ROW` are errors; they were ignored.
- **Who is affected**: Scripts that use `MATCH_RECOGNIZE` with measures other than `FIRST(A.column)` and `LAST(A.column)`, or with the options above.
- **Migration**: Use `FIRST(A.column)` for the first row of `A`.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Semantic: COMPARE DATASETS is exact
- **What changed**: A change of only upper or lower case is an `UPDATE`. A key that is in a dataset more than once is an error. An existing diff table with other columns is an error.
- **Who is affected**: Scripts that compare data with duplicate keys, or that ignore changes of case.
- **Migration**: Remove duplicate keys first, for example with `QUALIFY ROW_NUMBER() OVER (PARTITION BY id ORDER BY updated_at DESC) = 1`. To ignore case, compare `UPPER(column)`. Drop the old diff table.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Semantic: an administration block with a syntax error does not run
- **What changed**: `EXECUTE portal BEGIN ... END` stops with an error if a statement in it has a syntax error. That statement was skipped, and the others ran.
- **Who is affected**: Administration scripts with a syntax error in such a block.
- **Migration**: Correct the statement. Then check that what it was meant to do was not missing before.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Semantic: GENERATE CALENDAR numbers Sunday as 7
- **What changed**: `DayOfWeek` is 7 for Sunday; it was 0.
- **Who is affected**: Scripts that test `DayOfWeek = 0`.
- **Migration**: Use `DayOfWeek = 7`, or `IsWeekend`.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Semantic: regular expressions match case
- **What changed**: `REGEXP_LIKE`, `REGEXP_SUBSTR`, `REGEXP_REPLACE`, `REGEXP_INSTR`, `REGEXP_COUNT`, `REGEXP_MATCHES` and `REGEXP_SPLIT_TO_TABLE` match case. Without flags they ignored case, but with any flag, such as `m`, they matched case.
- **Who is affected**: Scripts that use these functions without flags and need a pattern such as `'abc'` or `'[A-Z]'` to match both cases.
- **Migration**: Add the flag `i`, as in `REGEXP_LIKE(name, 'smith', 'i')`, or start the pattern with `(?i)`.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Semantic: JSON, XML and text functions follow their reference pages
- **What changed**: `JSON_MODIFY` with `NULL` removes the key; it wrote `null`. `JSON_OBJECT`, `XMLATTRIBUTES` and `XMLFOREST` refuse a name without a value and a `NULL` name; they left it out or made up a name. `STRING_ESCAPE` escapes only quotes, backslashes and control characters, and refuses a type other than `'json'`. `REGEXP_INSTR` reads its fifth argument as the option and its sixth as the flags. `REGEXP_MATCHES` and `REGEXP_SPLIT_TO_TABLE` return no rows for `NULL`; it was an error.
- **Who is affected**: Scripts that relied on the old results, such as flags in the fifth argument of `REGEXP_INSTR`.
- **Migration**: To write a JSON `null`, build the object with `JSON_OBJECT`. Put the flags of `REGEXP_INSTR` in the sixth argument.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Semantic: CREATE FUNCTION refuses the name of a built-in function
- **What changed**: `CREATE FUNCTION ABS(...)` was accepted, but every call used the built-in `ABS`. Now it is an error. This includes the functions that are new in this version, such as `CEIL`, `LN`, `POW`, `QUOTIENT`, `TRUNCATE`, `HOUR`, `MINUTE`, `SECOND` and `MEDIAN`.
- **Who is affected**: Scripts that create a function with the name of a built-in function.
- **Migration**: Give the function another name, or remove it and use the built-in function.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Semantic: INSERT and BULK INSERT into a missing temp table are errors
- **What changed**: `INSERT INTO #x` and `BULK INSERT #x` created `#x` when nothing had created it, so a misspelt name took the rows without a message. `BULK INSERT` also lost every value. Now it is an error, and no table is created. The same applies to `&x`. With `WHAT_IF ON` it is a warning, because a dry run does not create the tables of `INTO`.
- **Who is affected**: Scripts that use `INSERT INTO` or `BULK INSERT` to create a temp table.
- **Migration**: Create the table first with `CREATE TABLE`, or write `SELECT ... INTO #x`.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Semantic: protection follows the value
- **What changed**: A value declared `SECRET`, `ENCRYPTED`, `SENSITIVE` or `PASSWORD` was masked only where the engine showed that variable. A copy, an expression or a `SELECT` returned the real value. Now everything computed from it is protected: it is shown as `********`, and refused in tables (`#temp` included), files, messages, native SQL, database procedures, external programs, `EXEC` text, and connection options that don't hold a credential (path, host, database, user name).
- **Who is affected**: Scripts that write, send, select or bind a protected value, or anything built from one.
- **Migration**: Use protected values only to authenticate connections and as encryption keys or passwords. Don't declare a value protected if the script must store or show it.
- **Diagnostic**: `PROTECTED_VALUE_TO_DESTINATION`, `PROTECTED_VALUE_TO_NATIVE`, `PROTECTED_VALUE_AS_CODE`
- **Earliest removal**: N/A

### v0.24.0 — Runtime: a script chosen at run time can't protect a public value
- **What changed**: `RUN SCRIPT @path` with a child that declares a parameter protected used to run with any value. If the caller's value isn't protected, the run now ends before the child's first statement, and no `CATCH` runs. A child named with a literal path runs, and its caller's input is masked from the start.
- **Who is affected**: Scripts that pass an ordinary variable or literal to a protected parameter of a script chosen at run time.
- **Migration**: Declare the source protected in the caller before passing it to a dynamically selected script.
- **Diagnostic**: `PROTECTION_CONFLICT`; the linter reports `SEC-DYNAMIC-SCRIPT-PROTECTION`.
- **Earliest removal**: N/A

### v0.24.0 — Runtime: a child script can't change after the run starts
- **What changed**: Child scripts named with a literal path are read before the first statement. One whose content differs when it runs is refused. It used to run with the new content.
- **Who is affected**: Scripts that rewrite an existing child script and then run it by a literal path.
- **Migration**: Put the path in a variable (`RUN SCRIPT @path`), or write the child before the run starts.
- **Diagnostic**: `PREFLIGHT_PIN_MISMATCH`
- **Earliest removal**: N/A

### v0.24.0 — Runtime: resume needs unchanged scripts, and protected values again
- **What changed**: `--resume` accepted any script with the saved label, and checkpoints kept protected values sealed for the machine account and undeclared inputs in plaintext. Resume now requires the same root and literal child scripts. Without a key provider, protected values and undeclared inputs aren't saved.
- **Who is affected**: Runs resumed after editing a script, runs resumed from a session saved before v0.24.0, and resumed runs that use protected values on a host without a key provider.
- **Migration**: Start a new run after an edit or an upgrade. Pass the named values again with `--var` when resuming. See "Moving from v0.23" in `docs/guides/pipelines/script-resilience-and-checkpoints.md`.
- **Diagnostic**: `PREFLIGHT_PIN_MISMATCH`, `PROTECTED_VALUE_NOT_SAVED`
- **Earliest removal**: N/A

### v0.24.0 — Runtime: checkpoints hold no connection credentials without a key provider
- **What changed**: Checkpoints kept connection settings and Docker connection strings sealed for the machine account, and the last Docker connection string in plaintext. Without a key provider, connections that use a credential are no longer saved, and neither are Docker connection strings. A resumed run makes such a connection again from the statements that built it.
- **Who is affected**: Resumed runs whose connections were made inside `IF`, a loop or a child script, whose connection settings use a variable that changes later, or that read `DOCKER.CONNECTION_STRING` after the checkpoint label.
- **Migration**: Put `CREATE CONNECTION` and `ALTER CONNECTION` at the top level of the script, run `USE DOCKER` after the label, or configure a key provider.
- **Diagnostic**: `PROTECTED_VALUE_NOT_SAVED`
- **Earliest removal**: N/A

### v0.24.0 — Runtime: a child script no longer shares its caller's script password
- **What changed**: A script started with `RUN SCRIPT` or `EXECUTE` used the password its caller set with `USE PASSWORD`, and its own `USE PASSWORD` replaced the caller's. Each script now has its own. `USE PASSWORD @variable` is new and takes a protected variable.
- **Who is affected**: Child scripts with `ENC:` values that rely on the caller's `USE PASSWORD`. Runs that use `ETL_SQL_MASTER_PASSWORD` are unaffected.
- **Migration**: Set `ETL_SQL_MASTER_PASSWORD`, or pass the password to a protected parameter and run `USE PASSWORD @parameter` in the child.
- **Diagnostic**: `Cannot decrypt the value of @name`
- **Earliest removal**: N/A

### v0.24.0 — Runtime: Orchestrator job workers no longer inherit service secrets
- **What changed**: A job the Orchestrator spawns (`Jobs:UseProcessSpawning`) no longer inherits `ETL_SQL_MASTER_PASSWORD`, the viewer-context key or the tenant recipient passphrase from the service's environment, and no longer reads secret settings under `Portal:*`, `Orchestrator:*` or `SaaS:*` (API keys, JWT secrets, OIDC client secret, Portal database connection string, dataset at-rest keys, storage credentials and similar) from any configuration source, including `appsettings.secrets.json`. `Orchestrator:Database:ConnectionString`, `Connectors:*` and `Governance:Secrets:*` are still available. A job whose script holds `ENC:` values sealed with a script password used to open them with the service's master password; it now stops with a message naming the alternatives.
- **Who is affected**: Orchestrator jobs that run scripts from disk with password-sealed `ENC:` values and rely on `ETL_SQL_MASTER_PASSWORD` in the service environment. Published bundles, `SECRET:`/`SHARED:` references and the standalone CLI are unaffected.
- **Migration**: Publish the script as a bundle (its secrets are re-sealed for the host), or replace sealed values with `SECRET:`/`SHARED:` references. A per-job password source is planned for a later release.
- **Diagnostic**: `This Orchestrator job holds a value sealed with a script password, and from v0.24.0 Orchestrator workers no longer receive ETL_SQL_MASTER_PASSWORD from the service environment.`
- **Earliest removal**: N/A

### v0.24.0 — Runtime: scheduled jobs need an admitted catalog entry
- **What changed**: A job the Orchestrator runs, in a worker process or inside the service, no longer resolves a local connection catalog entry that has no owner, principals, groups or tenant, unless `Governance:Connections:LegacyUnrestricted` admits it for the run (`Listed` grants for the job's tenant, or `SingleTenantOnly` on a host declared `Execution:TrustDomain=SingleTrusted`). The default is `Deny`.
- **Who is affected**: Orchestrator jobs that use `SHARED:alias` for a local catalog entry created without an access list. Entries with an access list, the Portal catalog and scripts run from the CLI are unaffected.
- **Migration**: Give the entry an owner, principals, groups or a tenant, or grant it with `Governance:Connections:LegacyUnrestricted=Listed` and `Governance:Connections:LegacyUnrestrictedGrants:<n>:Alias`/`:Scope`. See [Governance](docs/administration/platform/governance.md).
- **Diagnostic**: `Shared connection '<alias>' has no access list, and this host does not admit unrestricted catalog entries to hosted jobs (Governance:Connections:LegacyUnrestricted).`
- **Earliest removal**: N/A

### v0.24.0 — Reporting: a report's parameters are the variables it declares
- **What changed**: A report manifest's `parameters` listed every variable visible when the report was built, so the PDF export banner (*Export State / Active Filters*), built, offline and snapshot reports, and the player's manifest showed them all. They now hold only variables the report itself declares without `SECRET`, `ENCRYPTED`, `SENSITIVE` or `PASSWORD`. Undeclared runtime inputs, variables inherited from a calling script through `EXPORT REPORT`, interaction (`@hover_value` and similar) and `@@` system variables, and values copied from protected variables are left out. A declared protected input keeps its `parameterMetadata` entry, without a default value.
- **Who is affected**: Reports, hosts or scripts that read a value from the manifest's parameters that the report never declares.
- **Migration**: Declare the variable in the report, for example `DECLARE @region VARCHAR(50) INPUT;`. A protected value has no place in report metadata, and a query shows it masked. If a report must show a value, don't declare it protected.
- **Diagnostic**: None; the variable is absent from `parameters`.
- **Earliest removal**: N/A

### v0.24.0 — Runtime: subscriptions have an owner and follow job permissions
- **What changed**: `CREATE SUBSCRIPTION` saved a job without an owner or tenant and checked no permission, and `ALTER SUBSCRIPTION` could change any tenant's subscription. Both now follow the rules for jobs. Two subscriptions with similar names no longer share one script file.
- **Who is affected**: Users who create subscriptions by script on an Orchestrator without the Admin or OrchestratorManager role, and tenants with subscriptions created before v0.24.0. Local runs without a user are unchanged.
- **Migration**: Give authors the OrchestratorManager role. In each tenant, create earlier subscriptions again, then drop the old `SUB:` jobs. On a host without tenants, `etl-sql admin orchestrator adopt` or `set-owner` gives them an owner.
- **Diagnostic**: `The authenticated principal may not create SUBSCRIPTION objects on this Orchestrator.`; `The authenticated principal lacks MANAGE authority on JOB 'SUB:<name>'.`
- **Earliest removal**: N/A

### v0.24.0 — Runtime: jobs run inside the service only on a declared trusted host
- **What changed**: With `Jobs:UseProcessSpawning=false` (the default), a job ran inside the Orchestrator, Portal or TUI process with that process's memory, configuration and credentials. Each such run now starts only when the host is declared one trusted domain and the declaration holds for the run's tenant partition at that moment. Otherwise the run fails without starting. An expired declaration stops the next run without a restart.
- **Who is affected**: Every host that runs jobs in-process: the Orchestrator service and Docker Compose deployments without process spawning, the Portal when it has no remote Orchestrator, and the TUI. A host that serves more than one tenant is always refused.
- **Migration**: Set `Jobs:UseProcessSpawning=true` to run jobs in worker processes (required for more than one tenant). Or, on a host where every script author is trusted, declare `Execution:TrustDomain=SingleTrusted` with `Execution:TrustDomainDeclaration:Custodian`, `:Scope` (the host's tenant, or `_unscoped`) and `:ExpiresUtc`, and renew it before it expires. See [Governance](docs/administration/platform/governance.md).
- **Diagnostic**: `This host runs jobs inside the service process, which is allowed only on a host declared as one trusted domain (TRUST_DOMAIN_…).`
- **Earliest removal**: N/A

### v0.24.0 — Runtime: jobs without an owner cannot use direct `SECRET:` references
- **What changed**: A run without an identity could resolve a direct `SECRET:` reference unless the catalog or secret store was governed. An Orchestrator job without an owner, in a worker process or inside the service, is now treated as running under an identity: direct `SECRET:` references are refused, and only catalog-authorized secrets resolve.
- **Who is affected**: Orchestrator jobs without an owner, including every job on a host in legacy authorization mode, whose connections name a secret directly. Owned jobs (already refused unless run by an administrator) and scripts run from the CLI are unaffected.
- **Migration**: Move the connection into the local connection catalog and admit it for the job (`Governance:Connections:LegacyUnrestricted`), or assign the job an owner (`etl-sql admin orchestrator adopt` / `set-owner`) and grant that owner a catalog connection. See [Governance](docs/administration/platform/governance.md).
- **Diagnostic**: `A scheduled job without an owner cannot use direct SECRET: references.`
- **Earliest removal**: N/A

### v0.24.0 — Runtime: tenant job sessions are stored per tenant
- **What changed**: Spawned jobs that carry a tenant save and resume sessions under `Session:TenantRoot/<tenant>` (default: beside `Session:Root`, named `<Session:Root>-tenants`) instead of the shared `Session:Root`. A tenant job asked to resume a session saved before v0.24.0 in the shared root fails and leaves that session unchanged. Warm runner processes are kept per tenant and run one job each. Variable values reach a spawned job on standard input; the job's command line carries the internal flag `--inputs-stdin` instead of `--var` arguments.
- **Who is affected**: Multi-tenant Orchestrator deployments that resume sessions across the upgrade, tools that read `Session:Root` directly for tenant sessions, and custom `Jobs:ArgumentsTemplate` values that do not start the ETL-SQL executable.
- **Migration**: Re-run interrupted tenant jobs from the start after upgrading. Include `Session:TenantRoot` in any external backup or cleanup of session folders; `purge` already covers it. A custom `Jobs:ArgumentsTemplate` must start the ETL-SQL executable.
- **Diagnostic**: `This session was saved before v0.24.0 in storage shared by all tenants, and is not resumed into a tenant.`; `Session:TenantRoot must not be the same as, inside, or above Session:Root.`
- **Earliest removal**: N/A

### v0.24.0 — Syntax: `SET SHOW_SECRETS` no longer reveals protected values
- **What changed**: `SET SHOW_SECRETS ON` and its alias `SET SHOW_PASSWORD ON` used to unmask protected variables in `PRINT`, `SHOW VARIABLES`, `eng.variables` and the verbose log. `ON` is now a syntax error raised while the script is parsed, so no statement runs. `OFF` still parses, does nothing and logs a deprecation warning. Protected values are always masked; no host setting, option or flag restores the old display.
- **Who is affected**: Scripts that contain `SET SHOW_SECRETS` or `SET SHOW_PASSWORD`.
- **Migration**: Delete the statement. Compare a protected value in an expression instead of displaying it.
- **Diagnostic**: `SET SHOW_SECRETS ON (and its alias SET SHOW_PASSWORD ON) was removed in v0.24.0` (syntax error); `SET SHOW_SECRETS OFF ... is deprecated and has no effect` (warning).
- **Earliest removal**: v0.25.0 (`OFF` is rejected)

### v0.24.0 — Runtime: snapshots and Portal secrets are bound to what they protect
- **What changed**: New report snapshots are written as `ETLSNAP2`, and new Portal secrets as `dp2:` or `ps2:`; each authenticates its tenant scope and its storage key or secret name. `ETLSNAP1`, `dp:` and `km1:` still read. A snapshot protected with the machine key is rewritten under the configured key the first time it's read, with a warning, or refused when `Portal:Dataset:RefuseMachineBoundSnapshots` is on.
- **Who is affected**: Tools that copy snapshot files or secret rows between keys, names or tenants. Older Portal builds can't read values written by 0.24, so a rollback after upgrade loses secrets and snapshots changed since.
- **Migration**: None for reading. Re-run a report instead of copying its snapshot. Back up the Portal database before upgrading, in case of rollback.
- **Diagnostic**: A copied snapshot fails with a `CryptographicException`; a copied secret with `cannot be decrypted`.
- **Earliest removal**: N/A

### v0.24.0 — Semantic: local directory deletes need `RECURSIVE = ON`
- **What changed**: A local or UNC `DELETE DIRECTORY` deleted the directory and everything in it, even with `RECURSIVE = OFF`. It now fails on a non-empty directory unless the statement says `WITH (RECURSIVE = ON)`, as it already did with `AT <connection>`. `DELETE DIRECTORY_CONTENTS` deleted subdirectories by default, and with `RECURSIVE = OFF` could fail after deleting part of the directory. It now fails, with nothing deleted, on a directory that has subdirectories unless the statement says `RECURSIVE = ON`. Both also accept `1` and `0`; `0` used to be ignored.
- **Who is affected**: Scripts that delete a local directory that still has files or subdirectories in it, or clear one that has subdirectories, without `RECURSIVE = ON`.
- **Migration**: Add `WITH (RECURSIVE = ON)` where the contents should go too.
- **Diagnostic**: `Directory '<path>' is not empty. Specify WITH (RECURSIVE = ON) to delete a non-empty directory.`; `Directory '<path>' has subdirectories. Specify WITH (RECURSIVE = ON) to delete them with their contents.`
- **Earliest removal**: N/A

### v0.24.0 — Connector: a missing source file is an error, and empty files keep their schema
- **What changed**: Reading a missing file, or a directory, through FLATFILE, JSON, PARQUET, XML, EXCEL or AVRO used to return zero rows and succeed; it now fails with a catchable error naming the file. A column name an empty source does not have used to be invented as an empty column. In a `SELECT` or `SELECT … INTO` that reads only files and temporary tables, by connection name or as `<conn>.FILE`, it now fails, as it does on a populated file, and an output alias does not hide it. `INSERT … SELECT`, `UNION`, CTEs and subqueries in `FROM` do not check names before reading, so on an empty file they still return an empty column for an unknown name. Empty files with a schema (header-only CSV, a template or inline header, zero-row Parquet, Avro with no records, a sheet with only a header) keep their columns; a source with no schema has no columns. `UPDATE`, `DELETE` and `MERGE` against a missing file fail instead of creating it. `TRUNCATE TABLE` on FLATFILE and PARQUET keeps an empty file with its columns instead of deleting it, and reading a file after `DELETE FILE` is an error. Because it reads the schema to keep it, `TRUNCATE TABLE` on a PARQUET file whose schema cannot be read (a corrupt or non-Parquet file) now fails and leaves the file as it was; it used to delete it. `SELECT … INTO` an existing FLATFILE or JSON file gets the query's columns.
- **Who is affected**: Scripts that read a file which may not exist yet, scripts that name a column an empty file does not have, scripts that update, delete from or merge into a file that may not exist, and scripts that clear a corrupt PARQUET file with `TRUNCATE TABLE`.
- **Migration**: Guard an optional source with `IF FILE_EXISTS('<path>') BEGIN … END`. Name only columns the source has. Create a destination with `INSERT` or `SELECT … INTO` before updating it. Remove a corrupt PARQUET file with `DELETE FILE` instead of truncating it.
- **Diagnostic**: `File '<name>' was not found.`; `'<name>' is a directory, not a file.`; `Unknown column '<name>' in SELECT. Known columns: …`; `Parquet connector error: not a parquet file, …`. N/A for linting: whether a file exists is known only at run time.
- **Earliest removal**: N/A

### v0.24.0 — Connector: file connectors reject options they do not honor
- **What changed**: A FLATFILE, JSON, PARQUET, XML, EXCEL or AVRO connection accepted any option name and ignored the ones it did not read, such as a misspelt `HEADDER`. Such an option now fails the statement, whether it is written in `CREATE CONNECTION` (also under WHAT_IF) or `ALTER CONNECTION`, carried over by `CREATE OR ALTER CONNECTION`, or supplied by a `SHARED:` catalog entry.
- **Who is affected**: Scripts and catalog entries that pass an option the file connector never honored, including options meant for another connector type.
- **Migration**: Remove or correct the option. The error lists the supported options.
- **Diagnostic**: `Option '<name>' is not supported by <TYPE> connections. Supported options: …`
- **Earliest removal**: N/A

### v0.24.0 — Connector: an unknown `SSL_MODE` fails
- **What changed**: Postgres and MySQL `SSL_MODE` values that the driver doesn't know used to be dropped, and the driver default (`Prefer` / `Preferred`) was used. They now fail the connection and list the valid modes. Case, `-` and `_` are ignored, so `verify-full` still works. Postgres `Allow` and MySQL `Disabled` are now accepted.
- **Who is affected**: Scripts with a misspelled `SSL_MODE`, such as `VerifyFul`. They connected with weaker TLS than asked for.
- **Migration**: Fix the spelling. The error lists the valid values.
- **Diagnostic**: `SSL_MODE '<value>' is not a known mode. Use one of: ...`. The linter reports it as an error before the run.
- **Earliest removal**: N/A

### v0.24.0 — Connector: SMTP and FTP logins need TLS
- **What changed**: An SMTP connection with `USERNAME` and `PASSWORD` now requires STARTTLS even without `USE_SSL`; before, it sent the login in clear text when the server offered no STARTTLS. An FTP connection with a `USER` and `PASSWORD` and no `USE_SSL` now fails before it connects. Relays without a login and anonymous FTP are unchanged. SFTP MD5 and FTP SHA-1 pins still match, with a warning.
- **Who is affected**: Scripts that log in to an SMTP server with no STARTTLS, or to a plain FTP server.
- **Migration**: Use TLS: `USE_SSL = TRUE` for SMTP, `USE_SSL = 'EXPLICIT'` for FTP. For a server that can't do TLS, add `ALLOW_PLAINTEXT_AUTH = ON` to the connection. Each run then logs a warning, and the linter flags it.
- **Diagnostic**: SMTP: `does not offer STARTTLS, so USERNAME and PASSWORD were not sent`. FTP: `FTP sends USER and PASSWORD in clear text without TLS`.
- **Earliest removal**: N/A

### v0.24.0 — Runtime: RSA key sizes have a floor, and key files aren't replaced silently
- **What changed**: `CREATE SSH_KEY_PAIR` and `CREATE PGP_KEY_PAIR` make 4096-bit RSA keys by default (was 2048) and refuse `BITS` under 3072. They refuse to replace an existing key unless `OVERWRITE = ON`. The private key is created owner-only on Linux and macOS, and a key without a passphrase logs a warning. `DECRYPT FILE ... KEYFILE` warns about a small key. Enterprise policy verification refuses a policy-signing key under 2048 bits, and enrollment warns under 3072. Portal `private_key_jwt` workload bindings refuse keys under 2048 bits (`workload_key_too_small`) and log a warning under 3072.
- **Who is affected**: Scripts that pass `BITS = 2048` or less, or that rerun key generation into the same folder.
- **Migration**: Drop `BITS` (4096) or use 3072 or more. Add `OVERWRITE = ON` where a script means to replace a key. Replace RSA keys under 2048 bits.
- **Diagnostic**: `BITS = <n> is too small. RSA keys must be at least 3072 bits`; `'<file>' already exists ... Set OVERWRITE = ON to replace it.`; `is a <n>-bit RSA key. Keys under 2048 bits can be broken`.
- **Earliest removal**: N/A

### v0.24.0 — Runtime: tenant bundles need a verified signature, and the forwarded certificate needs a trusted proxy
- **What changed**: `etl-sql admin tenant validate`, `preflight` and `import`, and `etl-sql-tenant-validator`, now require a bundle signature that verifies against `--operator-key`. Before, that took `--require-signature`. `--allow-unsigned` skips the check and logs a warning. `TenantImportOptions.RequireSignature` now defaults to true. The Portal reads `Portal:PolicyAuthority:ClientCertificateForwardingHeader` only from an address in `Portal:PolicyAuthority:TrustedProxies`; from anywhere else the header is ignored and audited as `POLICY_CERT_HEADER_UNTRUSTED`.
- **Who is affected**: Tenant moves that didn't pass `--operator-key`. Portals that use the forwarded-certificate header.
- **Migration**: Pass `--operator-key` with the operator's published key. For a bundle you moved yourself, add `--allow-unsigned`. List the TLS proxy addresses in `Portal:PolicyAuthority:TrustedProxies` before upgrading.
- **Diagnostic**: `bundle.signature.unverified` (exit code for an unverified signature). For the Portal, machines with a registered thumbprint get 403, and the audit log shows `POLICY_CERT_HEADER_UNTRUSTED`.
- **Earliest removal**: N/A

### v0.24.0 — Runtime: PGP output uses AES-256 and SHA-512
- **What changed**: `ENCRYPT FILE ... PGP_KEY`, `SIGN FILE`, and tenant-bundle encryption and manifest signatures used PgpCore's defaults, TripleDES and SHA-1. They now write AES-256 with SHA-512 signatures. `CREATE PGP_KEY_PAIR` keys now list AES-256 and SHA-512 first (they listed only TripleDES and SHA-1) and protect the private key with AES-256. Decrypting and verifying are unchanged: old TripleDES, CAST5 and SHA-1 files and signatures still open. A PGP file with no integrity packet is the exception: `DECRYPT FILE` refuses it, because a change to it can't be detected (#539).
- **Who is affected**: Partners whose PGP software cannot read AES or check SHA-512 signatures. Almost every current tool can. Scripts that decrypt files from very old PGP software, which writes no integrity packet.
- **Migration**: For a partner with a spec, set it on the statement: `WITH (PGP_CIPHER = 'AES128', PGP_HASH = 'SHA256')`. For a partner that reads only TripleDES or SHA-1, add `PGP_ALLOW_LEGACY = ON` with `PGP_CIPHER = 'TRIPLEDES'` or `PGP_HASH = 'SHA1'`; that run is logged and the policy `Security:ForbidLegacyCrypto` can refuse it. To decrypt a file with no integrity packet, ask the sender for a current format or add `PGP_REQUIRE_INTEGRITY = OFF`.
- **Diagnostic**: `Could not decrypt 'orders.pgp': it has no integrity check (an old PGP format), so a change to it cannot be detected.` For output, none: the partner reports that it cannot read the file.
- **Earliest removal**: N/A

### v0.24.0 — Semantic: `SECRET` and `SENSITIVE` are aliases of `ENCRYPTED`
- **What changed**: The three protected types now behave identically. A protected literal (`ENCRYPTED`, `SECRET`, `SENSITIVE`, or the `PASSWORD` modifier) is encrypted to `ENC:` with the script password when the script is saved or first run; it used to stay plaintext. An `ENC:` value assigned to a protected variable by `DECLARE` or `SET` is decrypted then, so every use sees the real value; it used to keep the `ENC:` text and decrypt only for credential options (connection `PASSWORD`, file passwords, `SALT`), so a comparison or a string built from it saw ciphertext. Values are cleared when the session ends, for all three types; `SECRET` used to be cleared at the end of every `Evaluate` call.
- **Who is affected**: Scripts that declare a protected variable with a plaintext literal: saving or running them now asks for a script password, and the file is rewritten with `ENC:`. Scripts that relied on `SELECT @enc` or a comparison seeing ciphertext. Scripts that declare an `ENC:` value before the script password is known. Interactive sessions that relied on a `SECRET` disappearing after the cell that declared it.
- **Migration**: Put `USE PASSWORD` (or `USE PASSWORD PROMPT`) above protected declarations, or set `ETL_SQL_MASTER_PASSWORD` for CLI runs; `SET NO_SAVE_SENSITIVE ON` stores `<secret>` instead of encrypting. Prefer `ENCRYPTED` in new scripts; `SECRET` and `SENSITIVE` keep working.
- **Diagnostic**: `Cannot decrypt the value of @name: ... Give the script password first (USE PASSWORD before this statement, or ETL_SQL_MASTER_PASSWORD).` when the password is missing or wrong; N/A otherwise.
- **Earliest removal**: N/A

### v0.24.0 — Runtime: an unattended run that cannot seal plaintext credentials stops
- **What changed**: A file-backed script that holds plaintext connection credentials (connection strings, URL passwords, opaque tokens, or credential-named options) or a plaintext protected `DECLARE` literal, run with no script password available (no `ETL_SQL_MASTER_PASSWORD`, no `USE PASSWORD`, no interactive prompt), now stops before its first statement and leaves the file unchanged. This applies across all file-backed hosts, including CLI with redirected stdin, Orchestrator temporary job files, read-only sandbox files, and report/dashboard hosts (which no longer fall back to a console prompt). Previously, plaintext protected `DECLARE` literals failed closed on writable files while plaintext connection credentials and read-only files ran without sealing. Unsaved/inline one-off runs never seal or prompt. Values supplied at run time (`INPUT`, `--var`, `RUN SCRIPT ... WITH`, `${...}` templates) and `SECRET:`/`SHARED:`/`ENC:` references never stop a run.
- **Who is affected**: Unattended, scheduled, sandboxed, or report-hosted runs of scripts with unsealed connection credentials or protected literals.
- **Migration**: Replace plaintext credentials with `SECRET:`/`SHARED:` references, sealed `ENC:` values (with `ETL_SQL_MASTER_PASSWORD`), or runtime parameters; or run the script once interactively to seal it. To opt out deliberately, enable `Engine:AllowPlaintextSecrets` (or `SET ALLOW_PLAINTEXT_SECRETS ON` where governance allows it), `SET NO_SAVE_SENSITIVE ON`, `SET NO_SAVE_CONNECTION ON`, or per-connection `ENCRYPT=OFF`.
- **Diagnostic**: `'<file>' contains plaintext credentials (connection credentials or a protected DECLARE) and no script password is available to seal them, so the script did not run.`
- **Earliest removal**: N/A

### v0.24.0 — Semantic: `RUN SCRIPT` OUTPUT keeps the child's protection
- **What changed**: A value the child script declared protected stays protected in the caller, through `WITH (@child = @caller OUTPUT)` or an implicit `OUTPUT`. An existing unprotected caller variable becomes protected (keeping its type), so `PRINT @caller` and `eng.variables` show `*******`. A caller variable the child creates takes the child's type. Protection is never removed by a copy-back.
- **Who is affected**: Scripts that `PRINT` or inspect a variable filled by a protected child OUTPUT and expect the plain value.
- **Migration**: `SELECT @caller` shows `********` too. If the caller must show or store the value, don't declare it protected in the child.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Semantic: comments are never sealed or scrubbed; `enc:` in any case
- **What changed**: Comments (`--` and `/* */`) are never encrypted, rewritten (`USE PASSWORD`), or scrubbed (`NO_SAVE_SENSITIVE` / `NO_SAVE_CONNECTION`) on save or first run — for protected `DECLARE`s, `CREATE CONNECTION` statements, and `USE PASSWORD` alike. Save and scrub transforms also never rewrite option-shaped text inside string literals (dynamic SQL). The linter (`CommentCredential` / `SEC-COMMENT-CREDENTIAL`) warns when a comment contains credential-shaped plaintext. The `ENC:` prefix is recognized in any case (`enc:...` is decrypted and not sealed again), in the engine and in VS Code.
- **Who is affected**: Scripts that relied on save sealing or scrubbing a credential inside commented-out code. Scripts holding a lower-case `enc:` value that was meant as plaintext.
- **Migration**: Remove credentials from comments; commented values stay plaintext on disk and trigger a `CommentCredential` lint warning.
- **Diagnostic**: `Comment contains credential-shaped plaintext (...). Comments are not sealed or scrubbed on save; remove secrets from comments.` (`SEC-COMMENT-CREDENTIAL`)
- **Earliest removal**: N/A

### v0.24.0 — Runtime: checkpoints no longer contain protected values as plain JSON
- **What changed**: Session checkpoints stored protected variable values as plain JSON. With a key provider they are now encrypted, and without one they aren't stored. Ordinary variables are unchanged.
- **Who is affected**: Tools that read `metadata.db` directly.
- **Migration**: None for scripts. Read checkpoints through the engine, not the database file.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Semantic: native SQL joins an open ETL-SQL transaction
- **What changed**: Inside `BEGIN TRANSACTION`, an `EXECUTE conn BEGIN ... END` block and `EXEC (...) AT conn` now join the transaction on their connection, so `ROLLBACK` undoes them. Before, they joined only when an earlier ETL-SQL write had enlisted the connection, and otherwise committed as they ran. A native `COMMIT` or `ROLLBACK` in such SQL is now an error while the transaction is open.
- **Who is affected**: Scripts that run native SQL between `BEGIN TRANSACTION` and `ROLLBACK` and expect it to stay, and scripts whose native SQL commits or rolls back inside an ETL-SQL transaction.
- **Migration**: Move native SQL that must persist regardless of the outcome before `BEGIN TRANSACTION` or after it ends. Remove native `COMMIT` / `ROLLBACK` from blocks inside an ETL-SQL transaction and end the transaction with the script's own `COMMIT` or `ROLLBACK`. Oracle connections are unchanged: they do not take part in ETL-SQL transactions.
- **Diagnostic**: `The native SQL for <conn> runs COMMIT while an ETL-SQL transaction is open.` for native transaction control; N/A for the rollback change.
- **Earliest removal**: N/A

### v0.24.0 — Semantic: `INTO` from native SQL loads only the last rowset
- **What changed**: `EXECUTE conn INTO #t BEGIN ... END` and `EXEC (...) AT conn INTO #t` load only the last result-producing rowset. Before, a SQLite block loaded its first rowset, an Oracle block loaded every statement's rows under the first statement's columns, and `EXEC ... AT ... INTO` loaded every rowset under the first rowset's columns.
- **Who is affected**: Scripts whose native SQL returns more than one rowset into one `INTO` target.
- **Migration**: Run one result-producing statement per `INTO`, or combine the rows in native SQL (`UNION ALL`) before the last statement.
- **Diagnostic**: A runtime warning, `INTO #t: the SQL returned N rowsets; only the last is loaded.`
- **Earliest removal**: N/A

### v0.24.0 — Runtime: `gen-script` enforces the published specification shape
- **What changed**: Generation rejects mixed single-dataset and multi-dataset fields, empty `datasets`, missing column `nullable`, explicit JSON nulls, invalid enum or empty rule values, and templates with syntax errors before writing script files.
- **Who is affected**: Authors whose JSON passed weaker checks despite falling outside the documented specification contract.
- **Migration**: Choose the single or multi-dataset shape, set `nullable` for every column, omit absent optional values, and use the documented enums and rules. Existing generated scripts can continue to run under the usual script compatibility rules.
- **Diagnostic**: `gen-script` exits with code 1 and reports a validation error.
- **Earliest removal**: N/A

### v0.24.0 — Connector: ETL-SQL evaluates every SQLite query, and refuses writes it can't do safely
- **What changed**: ETL-SQL used to compile queries, `UPDATE` and `DELETE` on a `SQLITE` connection into SQLite SQL, whose results could differ from ETL-SQL's (text compared as text, decimals rounded to doubles). SQLite now only stores and returns rows, and ETL-SQL evaluates the query. These are refused before anything is written, `SET WHAT_IF ON` included: `UPDATE`, `DELETE`, `INSERT OR REPLACE`, names with a schema or database part, `SELECT ... INTO`, `TRANSFORM`, `GENERATE`, `GENERATE CALENDAR`, `COMPARE DATASETS` and `EXEC`/`EXECUTE ... INTO` into a SQLite table, and a write to another persistent table or file from a query that reads SQLite.
- **Who is affected**: Scripts that change or replace rows in a SQLite table with ETL-SQL statements, load a file or database table directly from a SQLite query, or use names such as `local_db.main.t`. Data-quality status updates, `REPLAY QUARANTINE` and Portal steward disposition don't work on quarantine tables held in SQLite. A query over text columns can return different rows, because ETL-SQL's comparison rules now apply.
- **Migration**: Run SQLite's own SQL in `EXECUTE local_db BEGIN ... END`. To load another destination, select into a `#temp` table first, then write from it. `INSERT INTO` a SQLite table still appends. The [SQLite page](docs/reference/connectors/databases/sqlite.md) has a before-and-after table.
- **Diagnostic**: `ETLSQL-SQLITE-PROFILE-<rule>`, for example `ETLSQL-SQLITE-PROFILE-Mutation`
- **Earliest removal**: N/A

### v0.24.0 — Connector: SQLite writes refuse integers the column can't hold exactly
- **What changed**: An integer that ETL-SQL computed or cast was written to an `INTEGER` or `NUMERIC` column through a double, so a large value was rounded without an error. It is now stored exactly. A value outside the 64-bit range, or an integer a `REAL` column can't hold exactly, fails the write, and nothing from that write is kept.
- **Who is affected**: Scripts that write integers beyond 2^53 to a `REAL` column, or beyond the 64-bit range to any numeric column.
- **Migration**: Use an `INTEGER` column for large integers, or a `TEXT` column for values beyond 64 bits.
- **Diagnostic**: An error that names the column and the value.
- **Earliest removal**: N/A

### v0.24.0 — TypeSystem: integer casts enforce their range and keep their type
- **What changed**: `CAST(300 AS TINYINT)` returned 300. `CAST` to `TINYINT`, `SMALLINT`, `INT` or `BIGINT` now fails on a value outside the type's range, and `TRY_CAST` returns `NULL`. Temporary-table columns of these types and `CASTABLE AS` rules follow the same rule. The result keeps its integer type, so a new Parquet file stores an `INT` cast as `INT32` (it was `DECIMAL`), and a 32-bit integer column as `INT32` (it was `INT64`).
- **Who is affected**: Scripts that cast or insert out-of-range integers, and readers that expect the old Parquet column types.
- **Migration**: Cast to a wider type, or use `TRY_CAST` and handle `NULL`. Cast to `BIGINT` where a reader needs `INT64`.
- **Diagnostic**: `<value> is outside the <type> range <min> to <max>.` N/A for the Parquet type.
- **Earliest removal**: N/A

### v0.24.0 — Semantic: `AVG` over integers keeps the fraction
- **What changed**: `AVG` of integer inputs, such as an integer column read from a database, was truncated in the row engine: `AVG` of 1 and 0 was 0. It is now 0.5. `DISTINCT` inside an aggregate now counts an integer and a decimal of the same value (`5` and `5.0`) once.
- **Who is affected**: Scripts that average integer columns and store or compare the truncated result.
- **Migration**: Use `CAST(AVG(x) AS INT)` or `FLOOR(AVG(x))` where a whole number is wanted.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Semantic: `TIME` values order by duration
- **What changed**: `TIME` values that are negative, or 24 hours or longer, were ordered as text. They now compare and sort by their signed length. `TIME` joins to text or dates give the same rows in every join strategy, and each statement uses the date on which it started.
- **Who is affected**: Scripts that sort, compare or join `TIME` values outside 00:00 to 24:00, or join `TIME` to text or dates in large joins.
- **Migration**: None for time-of-day values. Write `CAST('-02:00:00' AS TIME)` to compare such text as a duration.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Runtime: a scheduled job that started isn't retried
- **What changed**: `MAX_RETRIES` retried any failed attempt. A scheduled job is now retried only when the attempt failed before its script started, because a started script may already have written or sent something. If the Orchestrator stops during a run, the run is marked `INTERRUPTED` and isn't repeated. In unattended Orchestrator runs, native blocks ignore `OPTION (RETRY = n)`, webhooks resend only after `408` or `429`, and API writes resend only with `IDEMPOTENCY_KEY_COLUMN` or after `408` or `429`.
- **Who is affected**: Jobs that rely on `MAX_RETRIES` to recover from an error inside the script, such as a dropped database connection.
- **Migration**: Set up an alert for failed runs, check what the run wrote, and start it again. Set `IDEMPOTENCY_KEY_COLUMN` for API writes that are safe to repeat. Scripts you run yourself are unchanged.
- **Diagnostic**: `Job <name> will not be retried automatically: attempt <n> had started the script`
- **Earliest removal**: N/A

### v0.24.0 — Runtime: a Portal admin administers only a dedicated Orchestrator
- **What changed**: On an Orchestrator that uses Portal identities and has no `Orchestrator:TenantId`, any Portal admin could act as host administrator. Such a host now counts as shared: stopping the scheduler, managing host-wide secrets and connections, and seeing other tenants' fleet details are refused.
- **Who is affected**: Single-Portal deployments that don't set `Orchestrator:TenantId`. The Docker Compose files in the repository now set it.
- **Migration**: Set `Orchestrator:TenantId` to the Portal's tenant (`Portal:TenantId`, default `portal-host`). The Orchestrator's startup log says whether it is `Dedicated` or `Shared`.
- **Diagnostic**: Startup log: `Tenancy: Shared (Orchestrator:TenantId is not set).`
- **Earliest removal**: N/A

### v0.24.0 — Runtime: Docker Compose needs its secrets from you
- **What changed**: The root `docker-compose.yml` contained fixed keys and a fixed admin password, which are public in the repository. It now reads `ORCH_API_KEY`, `ORCH_IDENTITY_SIGNING_SECRET`, `PORTAL_JWT_SECRET`, `PORTAL_DATASET_KEY` and `PORTAL_ADMIN_PASSWORD` from the environment or a `.env` file beside it, and doesn't start without them. `deploy/docker/docker-compose.environment.yml` also needs `ORCH_IDENTITY_SIGNING_SECRET`.
- **Who is affected**: Deployments that use either file. If you ran the old root file on a reachable server, treat its keys as known to others.
- **Migration**: Create the `.env` file described in the [installation guide](docs/administration/platform/installation.md). To keep uploaded datasets, first set `PORTAL_DATASET_KEY` to the old key given in the guide, then rotate it. Users have to sign in again.
- **Diagnostic**: Compose stops with a message naming the missing variable.
- **Earliest removal**: N/A

### v0.24.0 — Runtime: hardened sandbox profiles need 256 MB
- **What changed**: A `Hardened` or `Dedicated` sandbox profile accepted any positive `MaxMemoryBytes`. The Orchestrator now refuses to start when the value is below 268435456 (256 MB), because a smaller container could stall instead of failing.
- **Who is affected**: Hosts with a `Hardened` or `Dedicated` profile under `Orchestration:SandboxExecution:Profiles` below 256 MB. `Standard` profiles are not affected.
- **Migration**: Raise `MaxMemoryBytes` to at least 268435456 before upgrading.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Runtime: Hardened tools need gVisor or Kata
- **What changed**: `EXECUTE TOOL` with a Hardened isolation profile accepted any runtime named in `Tools:Limits:HardenedContainerRuntime`, `runc` included. It now accepts only gVisor and Kata runtimes.
- **Who is affected**: Hosts that run Hardened tools on another container runtime.
- **Migration**: Install gVisor or Kata and name it in the setting, or use the `ContainerStandard` profile if that isolation is enough.
- **Diagnostic**: `the configured container runtime '<name>' is not an allowlisted gVisor or Kata runtime.`
- **Earliest removal**: N/A

### v0.24.0 — Runtime: invalid security settings stop startup
- **What changed**: An empty `Security:AllowedHosts` list used to be ignored, which left all hosts allowed. It now denies all hosts. Invalid path protection modes, network ranges and destinations in the `Security` settings stop configuration loading. A Portal or Orchestrator setting stored as `ENC:` that this machine can't decrypt stops startup; it used to be passed on as text.
- **Who is affected**: Hosts with an empty `AllowedHosts` list, invalid `Security` entries, or encrypted settings copied from another machine.
- **Migration**: Remove `AllowedHosts` to keep the default, or list the hosts you allow. Correct invalid entries. Encrypt copied settings again on the machine that uses them.
- **Diagnostic**: `Connection to host '<host>' is denied.`; for a setting, a startup error with the setting's name.
- **Earliest removal**: N/A

### v0.24.0 — Runtime: OpenLineage job names come from the script or job
- **What changed**: OpenLineage `job.name` could default to the operating-system user name. It is now the job's name, the script's `@job` or `@name`, the script's file name, or `etl-sql-script`. Author metadata is sent only when the script declares `@author`.
- **Who is affected**: Lineage consumers that group or filter runs by the old job name.
- **Migration**: Add `@job`, and `@author` if you need it, to the script header. Two scripts with the same file name share a job name unless they declare `@job`.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.24.0 — Runtime: `gen-script` treats a destination path as the output file
- **What changed**: Without a `naming_pattern`, a FLATFILE destination `path` named a directory, and the file inside it got a default name. The path is now the output file, and one that ends in `/` or `\` is rejected. `duplicate_policy` `first_wins` and `last_wins` now generate `TRANSFORM ... USING DEDUPLICATE` instead of a uniqueness rule.
- **Who is affected**: Specifications whose `path` names a directory and have no `naming_pattern`, and specifications that use those duplicate policies. Scripts you already generated don't change.
- **Migration**: Add a `naming_pattern` to keep writing into a directory.
- **Diagnostic**: `path ends with a path separator, so it names a directory.`
- **Earliest removal**: N/A

### v0.24.0 — Runtime: replacing a PARQUET or XML file takes the query's columns
- **What changed**: `SELECT … INTO`, `GENERATE`, `GENERATE CALENDAR`, `COMPARE DATASETS … INTO` and `EXEC`/`EXECUTE … INTO` over an existing PARQUET or XML file keep the old file until the new one is complete, and write the result's own columns. They used to empty the file first, and PARQUET fitted the rows to the old file's columns. A PARQUET column with the same name keeps its old type when the first batch has no value for it, and widens a related numeric or date type.
- **Who is affected**: Scripts that replace an existing PARQUET file with a query whose columns differ from the file's.
- **Migration**: List the columns the file must have in the `SELECT`, in that order. To keep the old columns, use `TRUNCATE TABLE` followed by `INSERT INTO`.
- **Diagnostic**: None. Compare the file's columns after the first run.
- **Earliest removal**: N/A

### v0.24.0 — Connector: SQL Server statements fail after the server ends the transaction
- **What changed**: SQL Server ends the whole transaction for some errors, such as a bulk value too long for its column. When a script caught the error and went on, later statements ran outside any transaction and were saved, although `COMMIT` failed. They now fail until `ROLLBACK`, and `ROLLBACK` works.
- **Who is affected**: Scripts that catch an error inside `BEGIN TRANSACTION` on SQL Server and continue without `ROLLBACK`.
- **Migration**: Use `ROLLBACK` in the `CATCH` block.
- **Diagnostic**: `SQL Server ended the transaction because of an earlier error, and nothing in it was saved.`
- **Earliest removal**: N/A

### v0.24.0 — Connector: replacing a MySQL table uses DELETE, and statements fail after a deadlock
- **What changed**: `SELECT … INTO` and the other replacing statements used `TRUNCATE TABLE` on MySQL. They now use `DELETE` and the inserts in one transaction, so a failure keeps the previous rows. The table's delete triggers run and `AUTO_INCREMENT` continues instead of restarting. After a deadlock, which makes MySQL roll back the whole transaction, later statements fail until `ROLLBACK`; they used to be saved outside the transaction.
- **Who is affected**: Scripts that replace a MySQL table and rely on `AUTO_INCREMENT` restarting, tables with delete triggers, and scripts that catch a deadlock inside `BEGIN TRANSACTION` and continue without `ROLLBACK`.
- **Migration**: Grant the login `DELETE` on the table if it has only `DROP`. To restart `AUTO_INCREMENT`, run `TRUNCATE TABLE` before the statement. Use `ROLLBACK` in the `CATCH` block.
- **Diagnostic**: `MySQL ended the transaction because of an earlier error, and nothing in it was saved.` The other changes give no message.
- **Earliest removal**: N/A

### v0.24.0 — Connector: Oracle writes refuse text that is too long, and replacing a table uses DELETE
- **What changed**: `INSERT INTO` and other cross-source writes to Oracle cut text that was longer than its column, without an error. They now fail. `SELECT … INTO` and the other replacing statements used `TRUNCATE TABLE`; they now use `DELETE` and the inserts in one transaction, so a failure keeps the previous rows, and the table's delete triggers run.
- **Who is affected**: Scripts that load text longer than its Oracle column, replaced tables with delete triggers, and logins without the `DELETE` privilege.
- **Migration**: Widen the column, or shorten the value with `LEFT(…)`. Grant `DELETE` on tables that scripts replace. For very large tables, make sure the undo tablespace can hold the deleted rows.
- **Diagnostic**: `ORA-12899: value too large for column`
- **Earliest removal**: N/A

### v0.24.0 — Connector: ODBC, Neo4j and MongoDB replace a destination all or nothing
- **What changed**: Replacing an ODBC table or Neo4j nodes and relationships is one transaction. ODBC refuses a table that is not known to support rollback; it accepts SQL Server, Oracle, ordinary PostgreSQL tables, and MySQL or MariaDB tables that use InnoDB. If it fails inside `BEGIN TRANSACTION`, later statements and `COMMIT` fail until `ROLLBACK`. Neo4j writes are no longer repeated automatically after a temporary error. MongoDB writes a second collection and renames it over the old one; a view is refused.
- **Who is affected**: Scripts that replace, or `MERGE` into, a table of another database through ODBC, such as Databricks or Access; scripts that catch such a failure and then commit, Neo4j loads that relied on automatic repeats (for example after a deadlock), and scripts that replaced a MongoDB view.
- **Migration**: For a refused ODBC table, use `TRUNCATE TABLE` and then `INSERT INTO`, or the database's own statements in `EXECUTE`. Use `ROLLBACK` in `CATCH`. Run a failed Neo4j statement again; after an "outcome is unknown" error, check the graph first. Drop a MongoDB view before you load a collection with its name.
- **Diagnostic**: `ODBC_REPLACE_UNSAFE`, or `ODBC: a table replacement failed inside this transaction, and nothing in the transaction can be saved.`
- **Earliest removal**: N/A

### v0.24.0 — Engine: a whole-table rewrite no longer undoes another session's change
- **What changed**: `MERGE`, and an `UPDATE` or `DELETE` that the engine computes itself, compare the table with the rows they read before they write it back. If another session changed it, they fail and change nothing. Applies to PostgreSQL, SQL Server, MySQL, Oracle, ODBC, Neo4j and MongoDB. Neo4j reads inside `BEGIN TRANSACTION` also see the transaction's own changes.
- **Who is affected**: Scripts that `MERGE` into a table while other sessions write to it, and scripts that do so in a PostgreSQL transaction with `REPEATABLE READ` or `SERIALIZABLE`, or a SQL Server transaction with `SNAPSHOT`, which are refused.
- **Migration**: Run the statement again, schedule the jobs apart, or use the database's own `MERGE` in `EXECUTE`. Use `READ COMMITTED`.
- **Diagnostic**: `DESTINATION_CHANGED`
- **Earliest removal**: N/A

### v0.24.0 — Connector: Neo4j and MongoDB refuse a rewrite that would lose data
- **What changed**: `UPDATE`, `DELETE` and `MERGE` write the whole label, relationship type or collection back. They now fail before any change if that would lose or alter other data. They used to remove Neo4j relationships and extra labels, remove MongoDB fields that the first document lacks, and turn nested MongoDB documents and arrays into text, all without a message.
- **Who is affected**: Scripts that run these statements on Neo4j nodes with relationships, or on MongoDB collections with nested values or with documents of different shapes.
- **Migration**: On Neo4j, use Cypher in `EXECUTE`. On MongoDB, set `PARSE_JSON_STRINGS = ON` for nested values, or use MongoDB's own commands in another tool. Data that an earlier version removed is not restored: check such collections and graphs.
- **Diagnostic**: `REWRITE_LOSES_DATA`
- **Earliest removal**: N/A

### v0.24.0 — File connectors: every write is staged in the target's folder
- **What changed**: `FLATFILE`, `JSON`, `XML`, `EXCEL`, `PARQUET` and `AVRO` build the new file as `<target>.etl-stage-…` beside the target and rename it into place. Without `TRANSACTIONAL=ON` they used the system temporary folder. The option is still accepted and no longer changes anything. The plain content of an encrypted file is built in the system temporary folder.
- **Who is affected**: Accounts that may change the target file but not create files in its folder, and tools that pick up every file in that folder whatever its name.
- **Migration**: Allow the account to create files in the folder. Let such tools select files by extension, for example `*.csv`, or ignore `*.etl-stage-*`.
- **Diagnostic**: An access-denied error that names `<target>.etl-stage-…`
- **Earliest removal**: N/A

### v0.24.0 — Connector: SFTP no longer offers SHA-1 and CBC algorithms
- **What changed**: SFTP connections offered every algorithm the SSH library has, including `diffie-hellman-group1-sha1`, `ssh-rsa`, `3des-cbc` and `hmac-sha1`. By default they no longer offer SHA-1 or CBC algorithms, and an RSA key file no longer signs with SHA-1.
- **Who is affected**: Connections to old SFTP servers that support nothing newer.
- **Migration**: Update the server. If you can't, set `LEGACY_ALGORITHMS = ON` on the connection; it logs a warning.
- **Diagnostic**: `The server and ETL-SQL share no algorithms.` If only the RSA key signature is outdated, authentication fails instead.
- **Earliest removal**: N/A

### v0.23.1 — Runtime: enforced native tools require an approved artifact
- **What changed**: With `Governance:Tools:RequireArtifactApproval` enabled, native tools require a verified executable in protected storage. Restricted Linux workers support direct ELF executables and fixed dash scripts with an additional script digest. Restricted Windows workers support direct x64 PE executables under the dedicated virtual service account. Persistent sessions reject a change to a bound approval.
- **Who is affected**: Operators enabling native artifact approval for `EXECUTE TOOL`.
- **Migration**: Publish each reviewed executable, then activate it with `ARTIFACT_SHA256` using the [Linux approval procedure](docs/administration/orchestration/orchestrator-portal.md#approve-native-tools-on-a-restricted-linux-host) or the [Windows service profile](docs/administration/orchestration/orchestrator-portal.md#configure-the-restricted-windows-native-tool-profile). Keep the original version for existing checkpoints. Back up the catalog so older workers can use it if you roll back the upgrade.
- **Diagnostic**: The tool fails before launch if its required approval is missing, invalid, or different from the session binding.
- **Earliest removal**: N/A

### v0.23.1 — Runtime: federated tool use requires an explicit grant
- **What changed**: Federated Orchestrator execution authorizes each `EXECUTE TOOL` call against a tenant-scoped grant. Unattended runs require owner approval of the saved version and a live lookup of that owner.
- **Who is affected**: Federated jobs that currently invoke a tool from a machine-local catalog.
- **Migration**: Upgrade the Orchestrator and CLI workers together. Use [tool grant](docs/reference/cli/admin-machine-tool-grant.md) for intended users, groups, or services by stable principal key and tenant. Retain a pre-upgrade catalog backup for rollback because older workers cannot read edited entries.
- **Diagnostic**: The caller receives a tool-unavailable execution error. The host records an operation denial.
- **Earliest removal**: N/A

### v0.23.0 — Runtime: MSI release defaults move to appsettings.defaults.json
- **What changed**: The Windows MSI installs the full release defaults as `appsettings.defaults.json` and no longer replaces `appsettings.json`, which holds only the operator's settings (`{}` on a fresh install). The services, not the installer, generate secrets on first start. An upgrade from v0.22.0 removes, once, every value in `appsettings.json` that equals the v0.22.0 default.
- **Who is affected**: Windows operators and scripts that read release defaults from the installed `appsettings.json`, or that call the removed `configure-portal-jwt.ps1`.
- **Migration**: Edit `appsettings.json` as before; read defaults from `appsettings.defaults.json` and do not edit it. Values you set keep overriding the defaults.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.23.0 — Runtime: publishing a report by script path requires ScriptIngress
- **What changed**: `POST /api/reports` (the CLI `PUBLISH REPORT` statement and script-path publication in SourceControlled Studio mode) now requires the `ScriptIngress` Studio capability in addition to `ReportPublish` and folder Manage. Previously `ReportPublish` was enough.
- **Who is affected**: SourceControlled Portals whose publishing roles or groups hold `ReportPublish` but not `ScriptIngress`, and scripts that run `PUBLISH REPORT` as those users.
- **Migration**: Grant `ScriptIngress` to the roles or groups that publish by script path, e.g. `Portal__Studio__RoleCapabilities__Admin__2=ScriptIngress`, or as a group capability grant.
- **Diagnostic**: The publish returns HTTP 403 (`Portal API error (403 Forbidden)` from `PUBLISH REPORT`).
- **Earliest removal**: N/A

### v0.23.0 — Runtime: pipeline provisioning respects Studio content permissions
- **What changed**: The Orchestrator pipeline catalog and provisioning endpoints require read access to the Studio document. An Orchestrator role alone no longer exposes private pipeline metadata or copies its script into a job.
- **Who is affected**: Orchestrator managers and viewers accessing Studio pipelines.
- **Migration**: Grant read access to the appropriate Studio folder or document before provisioning its job.
- **Diagnostic**: Unauthorized provisioning returns HTTP 403; unreadable pipelines are omitted from the catalog.
- **Earliest removal**: N/A

### v0.23.0 — Runtime: remote orchestration preserves tenant and Gateway boundaries
- **What changed**: Run-detail reads authorize the recorded tenant and job identity. Completion feeds filter by tenant before pagination and exclude unscoped legacy runs from tenant-scoped requests. Connection synchronization retains Gateway bindings instead of converting them to direct connections.
- **Who is affected**: Portals connected to a remote Orchestrator.
- **Migration**: Re-synchronize Gateway connections previously exported without their binding. Tenant-scoped callers must use their own run identifiers.
- **Diagnostic**: Foreign run identifiers return HTTP 404.
- **Earliest removal**: N/A

### v0.23.0 — Connector: remote file listings return four more columns
- **What changed**: `REMOTE_FILE_LIST` and remote file connection queries add `CreationTime`, `Permissions`, `Owner`, and `IsSymlink`. Connectors return `NULL` for metadata they cannot supply.
- **Who is affected**: Scripts or downstream consumers that expect the previous five-column result from a remote file listing.
- **Migration**: Select the columns you need explicitly, or update the consumer to accept the additional columns.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.23.0 — Runtime: first-batch grouped aggregation fallback retains its input
- **What changed**: Native grouped aggregation can fall back to row execution when its first batch exceeds the memory grant. Previously the fallback received an already-disposed batch.
- **Who is affected**: Native columnar grouped queries with small memory grants or large first batches.
- **Migration**: None.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.23.0 — Runtime: Top-N retains evaluated sort keys when spilling
- **What changed**: Switching from Top-N to external sorting keeps the sort keys already evaluated for buffered rows. Previously those expressions ran again during the handoff, which could change ordering for volatile expressions.
- **Who is affected**: Queries with `ORDER BY` and `TOP`, `LIMIT`, or `OFFSET`/`FETCH` that exceed their memory grant.
- **Migration**: None. Each input row's sort key is evaluated once across the handoff.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.23.0 — Runtime: machine vault creation requires write authority
- **What changed**: Vault directories receive their restrictive ACL before any value is written. Windows non-admin processes can no longer create a first entry through inherited directory permissions before those permissions are removed.
- **Who is affected**: Non-elevated Windows processes initializing LocalMachine secret or connection stores.
- **Migration**: Run machine-store administration with an elevated administrator token. Use CurrentUser protection for a personal workstation store. ServiceIdentity remains read-only.
- **Diagnostic**: Access denied while writing a machine-store entry.
- **Earliest removal**: N/A

### v0.23.0 — Runtime: cached reports require verifiable source and connection access
- **What changed**: Snapshots record the `SHARED:` connection aliases expanded at execution time (including parameterized targets, nested `RUN SCRIPT` calls, and parallel branches) and re-check caller `Use` permissions against those recorded aliases on every read, export, and designer snapshot request. Legacy snapshots without recorded dependencies still verify the recorded source hash and statically scan the script, failing closed on missing hashes, changed or missing source, unresolved dynamic connections, and external `RUN SCRIPT` dependencies.
- **Who is affected**: Cached reports using shared connections, older snapshots without recorded dependencies or source hashes, and legacy snapshots whose dependencies cannot be resolved from their source text.
- **Migration**: Refresh older snapshots to record their runtime dependencies. Grant connection Use permission to readers who need the cached data.
- **Diagnostic**: HTTP 403 on snapshot or export access.
- **Earliest removal**: N/A

### v0.23.0 — Semantic: ambiguous pivot outputs and decimal chart coordinates
- **What changed**: PIVOT rejects labels that collide with grouping columns or with the NULL output label, before modifying the destination. Polynomial overlays retain distinct decimal X coordinates when a large common offset would collapse them during floating-point conversion.
- **Who is affected**: Pivots with ambiguous output names and polynomial charts with closely spaced, large decimal X values.
- **Migration**: Rename conflicting grouping columns or pivot values. No chart syntax change is required.
- **Diagnostic**: PIVOT output column is ambiguous.
- **Earliest removal**: N/A

### v0.23.0 — Semantic: join filtering, merge joins and window spill correctness
- **What changed**: Pre-join filtering no longer removes left-side matches needed by RIGHT/FULL joins, and unknown source schemas no longer cause speculative identifier qualification. Merge SEMI/ANTI joins return only qualifying left rows, and mixed-type compound sort keys use a transitive type order. Ordered running RANGE aggregates can spill tied peers while retaining their shared aggregate result.
- **Who is affected**: Queries using these join paths or mixed-type composite keys; large ordered window queries with tied keys.
- **Migration**: Recheck results that depended on the old incorrect join filtering or merge behavior. Use explicit table aliases for ambiguous column names. No syntax change is required.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.22.0 — Runtime: machine-bound encrypted files use format ETLSQLMF4
- **What changed**: Machine-bound file encryption (`ENCRYPT = MACHINE`) used one key for both AES and HMAC. It now derives separate keys with HKDF and writes the `ETLSQLMF4` header. Files written with `ETLSQLMF3` are refused.
- **Who is affected**: Anyone holding machine-bound encrypted export files written before v0.22.0. In-memory machine-bound values are unaffected.
- **Migration**: Re-export the data with v0.22.0.
- **Diagnostic**: `Unsupported machine-bound encrypted file format`
- **Earliest removal**: N/A

### v0.22.0 — Semantic: `${@var}` interpolation keeps sensitive values encrypted
- **What changed**: Interpolating a SENSITIVE variable holding an `ENC:` value into a string decrypted it, so `PRINT '${@pw}'` showed the plaintext. Interpolation now decrypts only where a credential option asks for the value, the same rule a bare `@var` follows.
- **Who is affected**: Scripts that built plaintext strings from encrypted variables outside connection options.
- **Migration**: Pass the variable to the credential option directly.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.22.0 — Syntax: number literals are culture-invariant; malformed hex is an error
- **What changed**: Number literals and string-to-number casts used the host locale, so `1.234` read as `1234` under `de-DE`. They now always use `.` as the decimal point. `0x` with no digits and hex literals too large for a decimal are syntax errors, and a hex literal with the top bit set reads as unsigned (`0xFFFFFFFFFFFFFFFF` used to read as `-1`).
- **Who is affected**: Scripts run on hosts with a comma-decimal locale that relied on the locale's separators, and scripts using oversized hex literals.
- **Migration**: Write decimals with `.`; keep hex literals within decimal range.
- **Diagnostic**: Parser error at the literal.
- **Earliest removal**: N/A

### v0.22.0 — Semantic: text from CAST, TO_STR, FOR JSON and FOR XML no longer depends on the host
- **What changed**: Casting a value to a string type (`CAST`/`CONVERT`/`TRY_CAST` to `STRING`, `VARCHAR`, `NVARCHAR`, `TEXT`, `CHAR` and their variants, and `TO_STR`) used the server's locale, so `CAST(DATEADD(day, 7, '2024-01-01') AS STRING)` gave `1/8/2024 12:00:00 AM` on Windows en-US and `01/08/2024 00:00:00` on Linux. Dates are now ISO `yyyy-MM-dd HH:mm:ss` (`2024-01-08 00:00:00`), with fractional seconds only when present and the offset for a `DATETIMEOFFSET` (`2024-01-08 09:30:05 +05:30`). Numbers use `.` as the decimal point. `FOR JSON` and `FOR XML` used the platform newline (CRLF on Windows); they now always use LF.
- **Who is affected**: Scripts or downstream systems that parse or compare the text of a date cast to a string, or that hash or compare `FOR JSON`/`FOR XML` output produced on Windows.
- **Migration**: Expect ISO text. For a locale-specific or custom layout, use `FORMAT(value, pattern [, culture])`.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.22.0 — Semantic: concatenation, string functions, casing, text dates and flat-file output no longer depend on the host
- **What changed**: Four more places followed the server's locale. (1) `||`, `+` with text, `CONCAT`, `CONCAT_WS` and every string function turned a date or number into the locale's text, so `'Run ' || @d` gave `Run 1/8/2024 9:30:05 AM` on Windows en-US and `Run 08.01.2024 09:30:05` on a German server; they now use the `CAST ... AS STRING` text (`Run 2024-01-08 09:30:05`). (2) `UPPER`, `LOWER` and `INITCAP` used the locale's casing, so `UPPER('istanbul')` gave `İSTANBUL` on a Turkish server; casing is now invariant, and `INITCAP` starts a word after any character that is not a letter or digit, as Oracle and PostgreSQL do (`O'Neil`, was `O'neil`). (3) `DATENAME` gave month and weekday names in the server's language (`Januar`); they are now English. (4) Text read as a date: `CAST` fell back to the locale (a German server accepted `8. Januar 2024`), and `DATEPART`, `DATENAME`, `EXTRACT` and `=` parsed with the locale, while `DATEDIFF`, `<`/`>` and `DATETIMEOFFSET` read slash dates month first. Every path now reads text the same way: ISO first, then slash dates month first as SQL Server (us_english) and PostgreSQL do (`08/01/2024` is 1 August; `CAST` read it as 8 January), day first only when the first number cannot be a month (`25/01/2024`). `SET DATEFORMAT DMY` (or `Engine:DateFormat` = `DMY` in appsettings) reads slash dates day first. Reports carry dates in cells, chart labels and parameter text as ISO (`2026-01-01`, or `2026-01-01 14:30:05` when the time is not midnight) instead of the locale's text. (5) `FLATFILE` wrote each cell with the host culture (`1/1/2026 2:30:05 PM` on en-US; `"1,5"` on a German host), although it reads with the invariant culture or `CULTURE`. It now writes the `CAST ... AS STRING` text unless the connection names `CULTURE` (that culture's format) or `DATE_FORMAT` (that pattern for dates).
- **Who is affected**: Scripts that build text from dates or numbers and parse or compare it; scripts that relied on locale casing or local-language `DATENAME`; scripts that cast ambiguous slash dates (`08/01/2024`) to a date and meant day first, or passed them to `DATEPART`/`DATENAME`/`EXTRACT`/`=` on a day-first host; report consumers that parse chart labels or parameter text; systems that read CSV or fixed-width files ETL-SQL wrote without `CULTURE` and expect locale dates.
- **Migration**: Write dates as ISO text. For a locale-specific or custom layout or month names in another language, use `FORMAT(value, pattern [, culture])`. For day-first slash dates, add `SET DATEFORMAT DMY;` to the script or set `Engine:DateFormat` to `DMY`. For a locale-formatted file, set `CULTURE` and `DATE_FORMAT` on the `FLATFILE` connection.
- **Diagnostic**: A date text the engine no longer accepts (local-language month names) fails the cast with `Failed to cast value`.
- **Earliest removal**: N/A

### v0.22.0 — Security: password and LDAP sign-in are refused on a Shared Tenancy Portal
- **What changed**: On a Shared Tenancy host, password and LDAP login looked users up across every tenant and then failed with HTTP 500. They now answer 401 ("Use single sign-on") before any lookup.
- **Who is affected**: Shared Tenancy deployments that tried local or LDAP accounts. Dedicated hosts are unchanged.
- **Migration**: Sign in through the tenant's OIDC provider.
- **Diagnostic**: HTTP 401 with `Use single sign-on`.
- **Earliest removal**: N/A

### v0.22.0 — Connector: loopback is governed by `Security:AllowedHosts`
- **What changed**: `localhost`, `127.0.0.1` and `::1` were always allowed, even when an administrator narrowed `Security:AllowedHosts`. They now need to be listed like any other host. The default list (`*`) is unchanged.
- **Who is affected**: Deployments with a narrowed `AllowedHosts` whose scripts connect to a local database, API, Portal or Orchestrator.
- **Migration**: Add the exact loopback names the scripts use to `Security:AllowedHosts`.
- **Diagnostic**: `Connection to host 'localhost' is denied.`
- **Earliest removal**: N/A

### v0.22.0 — Runtime: the five-level nesting guardrail is enforced
- **What changed**: Every engine instance copied `Engine:MaxRecursiveDepth` (10000, the CTE iteration limit) into `Security:MaxRecursiveNestingDepth`, so the nesting guardrail was 10000. It is 5 again. `EXEC '<sql>'` and `EXECUTE '<file>'` now count as nesting levels, as `RUN SCRIPT` does, and `SYNC DIRECTORY ... RECURSIVE` refuses files more than 5 directories deep. `SET MAX_RECURSIVE_DEPTH` still sets only the CTE limit.
- **Who is affected**: Scripts nesting `RUN SCRIPT`/`EXEC`/`EXECUTE` or procedures more than 5 deep, and recursive `SYNC DIRECTORY` over deep trees.
- **Migration**: Raise `Security:MaxRecursiveNestingDepth`, or run from an approved safe zone with `SET ALLOW_RECURSIVE_LAYERS = n;`.
- **Diagnostic**: `Runaway protection: Recursive operation depth (n) exceeds the safety limit of 5.`
- **Earliest removal**: N/A

### v0.22.0 — Security: federated Orchestrator checks roles on ad-hoc jobs and bundles
- **What changed**: In federated mode, `POST /jobs` and `/api/bundles/*` accepted any signed caller. `POST /jobs` now needs the execute scope ceiling and a role other than the read-only Orchestrator roles. Publishing a bundle needs Admin or OrchestratorManager, and reading bundles needs a role and the read ceiling. Legacy API-key mode is unchanged.
- **Who is affected**: Automations holding only `orchestrator.read`, and users with no role or only `OrchestratorViewer`, `FleetReader` or `StewardshipViewer`, that ran ad-hoc jobs or published bundles.
- **Migration**: Issue the automation `orchestrator.execute` (jobs) or `orchestrator.publish` with the OrchestratorManager role (bundles), or give the user an executing role.
- **Diagnostic**: HTTP 403.
- **Earliest removal**: N/A

### v0.22.0 — Runtime: `admin restore` refuses archives with files the manifest does not list
- **What changed**: Restore copied every file in the data and keys archives, including files `backup-manifest.json` did not attest. Validation (and `--validate`) now fails on an unlisted data file, any keys-archive file other than the manifest, `secrets.json` and `.portal-keys/*`, or a key-ring count that differs from the manifest.
- **Who is affected**: Operators restoring hand-edited backup archives.
- **Migration**: Restore archives exactly as `admin backup` wrote them.
- **Diagnostic**: Restore validation error naming the unattested file.
- **Earliest removal**: N/A

### v0.22.0 — Runtime: OLTP, REST and webhook command timeouts default to 30 seconds
- **What changed**: Without `TIMEOUT_SECONDS`, MSSQL, Postgres, Oracle, MySQL, SQLite, ODBC, REST and webhook connectors read `Connectors:DataWarehouse:DefaultCommandTimeoutSeconds` (1800 in the shipped `appsettings.json`) and waited up to 30 minutes. They now use their own 30-second default.
- **Who is affected**: Scripts whose long-running OLTP or HTTP calls relied on the 30-minute wait.
- **Migration**: Set `TIMEOUT_SECONDS` on the connection.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.22.0 — TypeSystem: Cloud and messaging connectors return decimal integers and typed SharePoint fields
- **What changed**: Kafka `Partition`/`Offset` and the S3/Azure Blob listing `Size` column were `int`/`long`; they are now `decimal`, the runtime integer type. SharePoint list numbers and booleans were strings (`"7"`, `"True"`) and JSON null was `''`; they are now `decimal` (double only beyond decimal range), boolean, and `NULL`.
- **Who is affected**: Scripts reading those columns, especially ones comparing SharePoint fields as text or testing for `''` instead of `IS NULL`.
- **Migration**: Compare numerically and use `IS NULL`; `CAST` explicitly where text is wanted.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.22.0 — Connector: S3 refuses a malformed ENDPOINT; SMTP and Azure Blob errors are sanitized
- **What changed**: An S3 `ENDPOINT` that is not an absolute `http://`/`https://` URL used to pass egress validation as `s3.<region>.amazonaws.com`; it now fails. SMTP errors no longer chain the raw MailKit/MimeKit exception, and an empty or malformed Azure Blob connection string is a configuration error with no inner exception.
- **Who is affected**: S3 connections with a scheme-less endpoint (`minio:9000`); tooling that read `InnerException` on SMTP failures.
- **Migration**: Write the endpoint as a full URL, for example `ENDPOINT = 'http://minio:9000'`.
- **Diagnostic**: `S3 ENDPOINT must be an absolute http:// or https:// URL`, `SMTP connector error:`, `Azure Blob connection string is not valid`.
- **Earliest removal**: N/A

### v0.22.0 — Connector: MOCKDB initializes data on demand and rejects failed seeding
- **What changed**: Declared metadata no longer starts row generation. Rows initialize once when data access, truncation or inferred schema requires them. A failed initialization now raises a sanitized `ExecutionException` on every data read, including failures that previously exposed partially seeded rows.
- **Who is affected**: MOCKDB consumers and custom `IMockDataSeeder` implementations that depend on constructor-time side effects or consume data after a failed seed.
- **Migration**: Keep declared schema available independently of row generation. Await a data read when actual rows are needed; do not rely on constructing a data source to populate it. Fix a failing seeder before reading again. Cancellation of one waiting reader does not cancel shared initialization.
- **Diagnostic**: `MOCKDB data initialization failed.` Provider details and inner exceptions are not exposed.
- **Earliest removal**: N/A

### v0.22.0 — Runtime: Report jobs require a manifest-capable executor
- **What changed**: Ad-hoc report jobs stay running through manifest and snapshot preparation. Preparation errors fail the job. An executor without an in-process report context now reports failure instead of a completed job with no manifest.
- **Who is affected**: Clients submitting `IsReport=true` ad-hoc jobs, especially hosts using process-spawned script execution.
- **Migration**: Check terminal status before consuming the manifest. Route report jobs to a report-capable execution host; retain the isolation boundary required by the deployment profile. The service does not silently fall back to less isolated execution.
- **Diagnostic**: `Report manifests require an in-process execution context.` This host capability is not detectable by script linting.
- **Earliest removal**: N/A

### v0.22.0 — Runtime: First-sign-in credentials follow saved configuration
- **What changed**: MSI and DEB publish the protected sign-in file after saving protected and shared settings. A fresh-install retry reuses a saved bootstrap password when its sign-in file is missing. Configured credentials use UTF-8.
- **Who is affected**: Fresh installs interrupted by settings or sign-in file write failures, and fresh installs with a configured bootstrap password.
- **Migration**: Resolve the reported file access failure and retry configuration. Preserve existing protected settings. The sign-in file is also created for a configured bootstrap password when absent; normal upgrades do not create it.
- **Diagnostic**: A failed write stops configuration. Retrying a failed sign-in write preserves saved service keys and produces credentials matching the saved password.
- **Earliest removal**: N/A

### v0.22.0 — Runtime: Installer configuration requires JSON objects
- **What changed**: MSI and DEB configuration reject non-object roots in shared, saved and protected settings before writing configuration. Protected documents retain operator-added settings outside the installer's managed key list.
- **Who is affected**: Installations with empty, malformed, array, scalar or null settings documents.
- **Migration**: Restore a valid JSON object from a trusted backup before retrying. Preserve installed keys; do not replace protected settings with empty defaults to bypass validation.
- **Diagnostic**: MSI reports a fixed configuration failure. DEB rejects invalid document roots. Neither path replaces installed keys on these validation failures.
- **Earliest removal**: N/A

### v0.22.0 — Runtime: Release wrapper retains complete native and portable output
- **What changed**: `Master-Release.ps1` owns the output transaction across portable and native packaging. The portable child stages into a validated live caller transaction. Existing native build outputs are saved before rebuilding and restored after failure. Final checksums include ZIP, VSIX, MSI, DEB, DMG and SBOM files before the complete directory is promoted.
- **Who is affected**: Packaging through the release wrapper, especially failures after portable publishing or while replacing an earlier native artifact.
- **Migration**: Continue reading accepted packages from `release/`. Review `native-previous/`, `native-failed/` and the attempt's `transaction.json` for native recovery. Resolve `RecoveryRequired` before retrying. A closed or forged caller transaction cannot direct portable staging.
- **Diagnostic**: Native failures do not promote portable output. Recovery failures identify the retained attempt; new attempts reject unresolved native backups and recovery records.
- **Earliest removal**: N/A

### v0.22.0 — Runtime: Complete portable builds preserve accepted releases
- **What changed**: Portable packaging builds under `artifacts/portable-release/<attempt>/output` and replaces `release/` only after ZIP, VSIX, certification, SBOM and checksum work succeeds. Previous releases and failed attempts are retained. Failed promotion restores the previous directory; unresolved rollback and concurrent attempts block a new build.
- **Who is affected**: Local portable-release producers, especially retries after a partial or failed build.
- **Migration**: Continue consuming accepted files from `release/`. Inspect each retained attempt's `transaction.json`, `output/` and `previous/` when diagnosing a failure. Resolve `RecoveryRequired` before retrying. Keep enough disk space for staging and retained releases; remove reviewed attempts when no longer needed.
- **Diagnostic**: Lock acquisition or unresolved recovery stops before publishing binaries. Promotion/rollback errors identify the retained previous directory. SBOM output must exist and its component version must match the release version.
- **Earliest removal**: N/A

### v0.22.0 — Runtime: Portable release inputs and ZIP contents are verified
- **What changed**: The portable producer rejects empty, duplicate or unsupported platforms and unsafe version strings before cleanup. Required host files must be nonempty regular files. ZIP promotion requires matching file inventories and SHA-256 hashes, and publish folders cannot contain runtime state. ZIP creation uses .NET and includes hidden files in its verified inventory.
- **Who is affected**: Release automation using unsupported platforms, malformed versions, contaminated publish output or an archive writer that drops or changes files.
- **Migration**: Select each supported platform once and use a three-part version. Publish clean binaries and rerun failed packaging. Invalid input and failed build attempts leave accepted release output intact. ZIP-stage failures preserve an existing destination ZIP.
- **Diagnostic**: Invalid options fail before source preparation. Runtime state and archive inventory/hash mismatches stop packaging; no incomplete ZIP is promoted.
- **Earliest removal**: N/A

### v0.22.0 — Runtime: Native packaging rejects runtime state
- **What changed**: DEB and DMG builders reject protected secrets (including staging/recovery copies), saved installer settings, first-run credentials, SQLite databases/sidecars, key rings and runtime directories before staging cleanup. Broken links to these artifacts also fail.
- **Who is affected**: Native packaging from a publish directory that was used to run a host or installer.
- **Migration**: Publish into a clean directory and build from that output. Preserve runtime state outside packaging inputs; the builder does not delete or inspect its contents.
- **Diagnostic**: `Runtime state in the publish folder. Publish again into a clean folder.` Prior staging and package outputs remain intact on this rejection.

### v0.22.0 — Runtime: Native package staging protects program permissions
- **What changed**: DEB payloads and macOS application staging strip group/other write access from program trees without changing executable or read-only bits. Builders use strict Bash, require their native packaging tool, and bind cleanup to repository staging paths, rejecting linked ancestors/outputs.
- **Who is affected**: Packaging from writable publish directories, from another current directory, with missing packaging tools, or through linked staging directories.
- **Migration**: Run builds with `dpkg-deb` on Linux or `hdiutil` on macOS and keep staging inside the repository. The permission regression builds a synthetic DEB and app bundle; installed-product and real macOS DMG acceptance still use native release lanes.
- **Diagnostic**: Missing packaging tools and linked staging paths fail before cleanup.
- **Earliest removal**: N/A

### v0.22.0 — Runtime: Packaging checks failures and scopes host output
- **What changed**: `Master-Release.ps1` validates source inputs before packaging, uses the pinned UI lockfile with `npm ci`, and stops on command or missing-artifact failures. It collects the current host's fresh nonempty MSI/DEB/Intel DMG in `release/`, restores caller location/version environment state, and reports packaging completion. Linux/macOS builders execute on their own hosts; WSL is no longer dispatched implicitly.
- **Who is affected**: Packaging automation relying on ignored command failures, stale artifacts, source-directory native output, implicit WSL execution, or leaked caller state.
- **Migration**: Use Node.js 22 and a three-part release version with optional prerelease/build metadata. Run native platform lanes separately and read native packages from `release/`. `-SkipTests` and `-IncludeSampleValidation` cannot be combined. Separate certification and publication gates remain required.
- **Diagnostic**: The failed command or missing native package produces a nonzero result.
- **Earliest removal**: N/A

### v0.22.0 — Runtime: Retired source-only installation helpers
- **What changed**: Removed `scripts/install.ps1`, `scripts/install.sh` and the Orchestrator project's `install-service-windows.ps1`/`install-service-linux.sh`. The workstation templates reported success without downloading or extracting tools. The service helpers used obsolete binary names; the Windows helper could stop/delete an existing service after a failed publish and still report success.
- **Who is affected**: Source-checkout automation calling these helpers.
- **Migration**: Use the maintained MSI workstation/server features on Windows, Linux packages and their service units, or native workstation ZIPs/Intel DMG on macOS. See [Installation](docs/administration/platform/installation.md). `Master-Release.ps1` runs the installer source gate before packaging.
- **Diagnostic**: Installer source validation rejects any restored retired helper.
- **Earliest removal**: N/A

### v0.22.0 — Runtime: MSI configuration failures stop installation
- **What changed**: MSI settings capture, restoration and service configuration now return checked failures. PowerShell no longer swallows configuration errors. Protected files are fully staged before replacement, existing keys survive failed writes, and retained recovery files block retries that could generate new keys.
- **Who is affected**: Windows installs/upgrades with inaccessible settings, denied writes, locked key files or incomplete protected-file recovery.
- **Migration**: Fix the reported installation failure before retrying. Preserve protected `.recovery` files and have an administrator restore the original secrets if needed. Successful installs retain SYSTEM/Administrators-only secret-file permissions. Full installed MSI upgrade certification remains required.
- **Diagnostic**: `ETL-SQL installer configuration failed.`
- **Earliest removal**: N/A

### v0.22.0 — Runtime: Saved views store one resolved-state envelope
- **What changed**: Saved-view APIs reject top-level `parameters`/`filters`, including nulls, and responses no longer contain the flat maps. `CREATE SAVED VIEW` sends a resolved-state envelope and preserves string-literal values. SQLite and PostgreSQL migrations backfill old maps into `StateJson` before dropping `parameters_json`/`filters_json`.
- **Who is affected**: Clients using flat saved-view fields and catalogs containing old flat-only views.
- **Migration**: Send `stateJson` for create/update or `state` for the default-view route. Stop older Portal hosts before upgrading; mixed-version rolling operation is unsupported. Existing envelopes remain unchanged. Flat string maps gain `@` prefixes and filters override parameters; numeric/boolean-looking strings keep their contents instead of being guessed into native types. Invalid old maps stop the upgrade and must be repaired or replaced with a valid envelope. Downgrading restores empty flat columns while retaining the envelopes.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.22.0 — Runtime: JSON spill rows carry explicit scalar types
- **What changed**: JSON spill rows now use a versioned typed representation. Text such as `'001'` and `'2026-10-25'` stays text; native numbers, dates, offsets, GUIDs and binary values retain their types. Earlier untyped JSON rows are rejected instead of inferring types from their contents.
- **Who is affected**: Persistent sessions containing JSON spill chunks written before this change, including unencrypted chunks.
- **Migration**: Recreate affected saved sessions by rerunning their source statements. Empty chunks remain readable. Arrow's representation and complete-file authentication are unchanged.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.22.0 — Runtime: Alert delivery uses named notifications
- **What changed**: Alert entities, API responses and create/update requests no longer contain inline `Recipient`/`SmtpAlias` fields. SQLite and PostgreSQL migrations drop the two obsolete columns from `report_alerts`. Requests reject the retired fields, including explicit nulls, and other unknown fields.
- **Who is affected**: API clients submitting `recipient` or `smtpAlias`, and catalogs retaining old inline alert delivery values.
- **Migration**: Attach a named Orchestrator notification with `ALTER ALERT <name> ADD NOTIFICATION <orchestrator>.<notification>` or the notification attachment API. Remove the retired fields from requests. Stop older Portal hosts before applying this migration; mixed-version rolling operation across it is unsupported. The migration preserves alert definitions and notification attachments. Downgrading recreates empty inline columns; recovering their discarded values requires a pre-upgrade database backup.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.22.0 — Syntax: Retired forms use canonical commands
- **What changed**: The `FILE` connector name, `DROP CHART`, `DOCKER <verb>`, `LINEAGE EXPORT`, `@sensitivity` stewardship alias, comma-less TOOLTIP parts, and `ui old` command are removed. Connection completion no longer offers options for the unsupported `ON TYPE … WITH` constructor.
- **Who is affected**: Scripts and editor workflows using these retired forms.
- **Migration**: Use `AS FLATFILE(...)` for file connections (the `FILE` table name remains valid), `DROP VISUAL`, `START/STOP/PAUSE/CLOSE DOCKER`, `EXPORT LINEAGE … AS OPENLINEAGE TO …`, `@classification`, commas between TOOLTIP parts, and `ui edit`. Write connection options inside `AS TYPE(...)`. The supported `LINEAGE <table> EXPORT AS …` query form is unchanged.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.22.0 — Runtime: Encrypted spill files require authentication
- **What changed**: JSON and Arrow spill files now use a versioned AES-256-CBC/HMAC-SHA256 envelope with separate derived keys. Readers authenticate the complete file before exposing rows. Earlier unauthenticated encrypted files are rejected, and missing chunks fail instead of returning an empty result.
- **Who is affected**: Persistent sessions containing encrypted spill files written before v0.22.0, or sessions with missing chunks.
- **Migration**: Recreate affected sessions by rerunning their source statements. Newly written empty partitions remain readable. `Security:SpillFormat` still supports `Arrow` and `Json`; neither provides a legacy encrypted-file fallback.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.22.0 — Connector: An unquoted TRUE turns boolean connection options on
- **What changed**: `CREATE CONNECTION` stores an unquoted `TRUE` as `ON`, and most connectors only accepted `TRUE`, so `USE_SSL = TRUE` or `ENCRYPT = TRUE` turned the option off. MSSQL connections were built with `Encrypt=False` and Active Directory bound over plain LDAP. Connectors now accept `TRUE`, `ON`, `YES` and `1`.
- **Who is affected**: Connections that set boolean options without quotes: MSSQL `ENCRYPT`/`USE_SSL`/`TRUST_SERVER_CERTIFICATE`/`TRUSTED_CONNECTION`/`MULTI_SUBNET_FAILOVER`/`POOLING`, Postgres/MySQL/Oracle `POOLING` and `TRUST_SERVER_CERTIFICATE`, MySQL `ALLOW_PUBLIC_KEY_RETRIEVAL`/`ALLOW_USER_VARIABLES`, Active Directory and SMTP `USE_SSL`, S3 `FORCE_PATH_STYLE`, SFTP `ALLOW_UNPINNED_HOST_KEY`, REST `VALIDATE_JSON_BODY`, Neo4j boolean options.
- **Migration**: A connection that worked only because encryption was silently off now encrypts; a server without TLS needs `USE_SSL = FALSE`, and one with a self-signed certificate needs its certificate trusted or `TRUST_SERVER_CERTIFICATE = TRUE`.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.22.0 — Connector: Kafka SECURITY_PROTOCOL applies without SASL and refuses unknown values
- **What changed**: `SECURITY_PROTOCOL` was read only when SASL credentials were set, so `SECURITY_PROTOCOL = 'Ssl'` alone connected in plaintext, and any unrecognized value (including librdkafka's own `SASL_SSL`) became `SaslPlaintext`. It now always applies, accepts `SASL_SSL`-style names, and an unknown value is an error.
- **Who is affected**: Kafka connections that set `SECURITY_PROTOCOL` without SASL credentials, or with a misspelled value.
- **Migration**: Use one of `Plaintext`, `SaslPlaintext`, `SaslSsl`, `Ssl`; a broker without TLS must not be given `Ssl`.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.22.0 — Connector: SMTP USE_SSL = TRUE requires TLS on the port's own terms
- **What changed**: `USE_SSL = TRUE` meant implicit TLS on every port, which fails on 587; `FALSE` meant STARTTLS only if offered. `TRUE` now means implicit TLS on 465 and required STARTTLS on any other port; `FALSE` is unchanged.
- **Who is affected**: SMTP connections with `USE_SSL = TRUE` on a port other than 465 that speaks implicit TLS.
- **Migration**: Use port 465 for implicit TLS. A server on a custom implicit-TLS port must move to 465 or offer STARTTLS.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.22.0 — Semantic: LIKE with a NULL operand is UNKNOWN
- **What changed**: `LIKE` returned false for a NULL operand, so `NOT LIKE` returned true and `WHERE col NOT LIKE 'A%'` kept the rows where `col` is NULL. Both now return NULL, as in SQL and in queries pushed down to a database.
- **Who is affected**: Engine-side queries using `NOT LIKE` or `NOT (... LIKE ...)` over nullable columns.
- **Migration**: Add `OR col IS NULL` where the NULL rows were wanted.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.22.0 — TypeSystem: Arithmetic on doubles outside decimal's range stays numeric
- **What changed**: A double beyond decimal's range (about 7.9e28), NaN or infinity could not be converted for arithmetic: `+` returned the two values concatenated as text and `-`, `*`, `/`, `%` and unary minus returned NULL. They now compute as doubles; a non-finite result is NULL, as decimal overflow already is.
- **Who is affected**: Expressions over very large `FLOAT`/`DOUBLE` values.
- **Migration**: None expected; code that matched the concatenated text must use the numeric value.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.22.0 — Runtime: Scripts cannot open the application's own files
- **What changed**: The installers approve the install folder as a safe zone, which let a script read the Portal database, the Data Protection key ring and `appsettings.secrets.json`, or rewrite the service configuration. Configuration, secrets, the Portal and Orchestrator databases and binaries in the application folder, any `appsettings.secrets.json` and any `.portal-keys` folder are now refused in every protection mode.
- **Who is affected**: Scripts that read or write those files directly.
- **Migration**: Use `etl-sql admin backup` for the databases and keys; keep script data in a subfolder or another safe zone.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.22.0 — Runtime: `${NAME}` in CREATE/ALTER CONNECTION needs an allow-listed variable
- **What changed**: A `${NAME}` placeholder read any host environment variable. It now reads only names in `Security:AllowedEnvVars`, the list `ENV()` already uses, and any other name is a security error.
- **Who is affected**: Scripts that build connections from environment variables, such as `PASSWORD='${REDSHIFT_PASSWORD}'`.
- **Migration**: Add each variable name to `Security:AllowedEnvVars` (or `"*"` on a host where scripts are trusted). Prefer `SECRET:` references for credentials.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.22.0 — Runtime: EXECUTE TOOL keeps a parameter value as one argument
- **What changed**: Parameter values were substituted into the `ARGS` template before it was split on spaces, so a value with spaces became several arguments. The template is now split first; a value is always one argument.
- **Who is affected**: Tool definitions whose `ARGS` relied on a parameter expanding into several arguments.
- **Migration**: Give each argument its own placeholder in `ARGS`.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.22.0 — Runtime: GENERATE JWT_SECRET no longer edits appsettings.json
- **What changed**: The statement wrote `Security:JwtSecret`, which nothing reads, into the running application's `appsettings.json`. It now only returns the secret and its encrypted value.
- **Who is affected**: Nobody relied on the written key; operators who expected the file to change.
- **Migration**: Run `etl-sql config setup-jwt --update` on the Portal host, or set `Portal:Jwt:Secret`.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.22.0 — Runtime: USE DOCKER accepts official database repositories only
- **What changed**: The database was picked by a substring of the image name, so any image containing `postgres` or `mssql` was pulled and run. The repository name (registry, tag and digest ignored) must now be `mssql/server`, `postgres`, `mysql`, `mariadb`, `oracle-xe` or `oracle-free`. Containers get generated passwords, Oracle included, and publish ports on loopback only. `<prefix>.CONNECTION_STRING` resolves a partial image name only when it names one container.
- **Who is affected**: Scripts using a mirrored or custom image under another repository name, scripts that hard-coded `oracle`/`oracle`, and tools that connected to a container from another machine.
- **Migration**: Mirror the image under its official repository name; read credentials from `<alias>.CONNECTION_STRING`.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.22.0 — Runtime: LDAP sign-in refuses names qualified with another domain
- **What changed**: `alice@other.example` and `OTHER\alice` were stripped to `alice` and signed in as this domain's `alice`. With `Identity:Ldap:Domain` set, a qualifier must match it (UPN suffix, or NetBIOS name equal to its first label).
- **Who is affected**: Multi-domain or trusted-forest directories where users sign in with another domain's qualifier.
- **Migration**: Sign in with the configured domain or no qualifier. A Portal serving several domains needs one account per domain, which this release does not provide.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.22.0 — Runtime: Share links and embed tokens are shown once
- **What changed**: The catalog stored each share link and embed token in plain text and listed it back. It now stores a SHA-256 hash; the token and URL are returned only when the link is created.
- **Who is affected**: Anyone who copied a link from the Portal list or `eng.share_links()` / `eng.embed_tokens()` after creating it, and API clients that revoke by the listed token.
- **Migration**: Copy the URL from the create response or `CREATE SHARE LINK ... INTO #t`. Revoke with `DELETE .../share-links/by-id/{id}` (or `REVOKE SHARE LINK ... FOR REPORT`). A lost link is revoked and created again.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.22.0 — Runtime: Unauthenticated encryption formats are no longer read
- **What changed**: `ENC:` values (version 1 and unversioned), password-encrypted files, SSH-encrypted files and machine-bound payloads written in the old AES-CBC formats without an authentication tag were still decrypted. They are now refused; only the authenticated formats are read.
- **Who is affected**: Values and files encrypted by releases before the authenticated formats were introduced.
- **Migration**: Encrypt the value again with `etl-sql encrypt`, or the file with `ENCRYPT FILE`.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.22.0 — Runtime: Upgrade paths for data written by earlier releases are removed
- **What changed**: Startup no longer upgrades state written by earlier releases. Removed: the Orchestrator table and column renames and every add-missing-column step (job store, throttle slots, sandbox admission and metering ledgers, security event outbox); plaintext JSON report snapshots and the snapshot migration service; the plaintext PII column upgrade; the plaintext Orchestrator settings sidecar; the Orchestrator database lookup beside the Portal database; the Gateway `outcomes.json` import; `Portal:Dataset:LegacyAtRestKeyVersion`; JSON temp-table session restore; and Studio drafts kept in browser storage.
- **Who is affected**: Installations with data from an earlier release. There are none.
- **Migration**: Start from empty state.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.22.0 — Runtime: Report formats from earlier releases are no longer read
- **What changed**: The report runtime and the VS Code preview no longer read the pre-v0.19 `interactions` map; a visual without the resolved `interaction` contract takes part in no interaction. Version-one ChartSpec and PlotPlan envelopes are refused instead of migrated. Studio no longer offers to upgrade the single-value selection filter it wrote before v0.20.0. Data-quality trends report only structured per-rule failures; the counts-only rows parsed from the compact history string, and `countsOnly` on `DataQualityRuleFailureDto`, are gone.
- **Who is affected**: Snapshots, chart contracts and job history produced by earlier releases.
- **Migration**: Rebuild reports and rerun jobs.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.21.0 — Runtime: Portal and Orchestrator databases use snake_case names
- **What changed**: Portal and Orchestrator tables and columns were PascalCase (for example `AspNetUsers`). The first v0.21.0 start renames them to snake_case on SQLite and PostgreSQL. Earlier releases cannot open a renamed database.
- **Who is affected**: Operators who roll back to v0.20.x, and SQL, reports, or tools that query these databases directly.
- **Migration**: Back up the databases before upgrading; rolling back means restoring that backup with the previous release. Update direct queries to the snake_case names in the [database schema standards](docs/architecture/standards/database-schema-standards.md).
- **Diagnostic**: N/A — a previous release fails at start with `no such table`.
- **Earliest removal**: N/A

### v0.21.0 — Runtime: Studio bounds automatic editor services
- **What changed**: Desktop automatic editor services previously sent documents of any length. Studio now pauses automatic analysis, completion, hover, and canvas work above 200,000 characters on desktop or the configured Portal character limit. Text remains editable and is never truncated.
- **Who is affected**: Studio authors editing documents above the host ceiling.
- **Migration**: Reduce the document below the displayed limit to resume automatic services. Portal continues enforcing its existing save limit.
- **Diagnostic**: `DOCUMENT_LIMIT` in editor diagnostics; N/A for language lint.
- **Earliest removal**: N/A

### v0.21.0 — Runtime: Degraded Studio refuses helper writes
- **What changed**: Visual and helper edits could change a document without updating its basic textarea after CodeMirror failed. Those writes now refuse with an explanation. Retry reloads the failed module and preserves both typed buffers.
- **Who is affected**: Authors using Studio after an editor module failure.
- **Migration**: Type directly in basic mode, or retry loading the editor before using visual and helper writes.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.21.0 — Runtime: Studio helper previews require read-only attempts
- **What changed**: The desktop query helper previously forwarded native bodies without a preview-specific write check. Helpers now validate read-only targets and explicit staging context before execution. Native previews require a direct SQLite connection opened with `Mode=ReadOnly`. Desktop helper result rows also have a 1 MiB serialized byte budget and report truncation.
- **Who is affected**: Authors previewing writes or other native dialects from a helper.
- **Migration**: Use the SQLite read-only fixture for native previews. Use the host's normal, authorized pipeline execution path for writes. Select explicit declaration/staging context for engine previews.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.21.0 — Runtime: Arrow spill preserves decimal values
- **What changed**: Arrow spill previously widened decimal scale and rounded precision to nine places. Row and native-column spill now retain each decimal value and its original scale using invariant text with decimal type metadata. Spilled sorts also stay streaming for percentage limits.
- **Who is affected**: Queries using disk-backed sorting, aggregation, windows, or percentage replay.
- **Migration**: Remove workarounds for spill rounding. No syntax change is required. Existing Decimal128 spill files remain readable.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.21.0 — Runtime: Reports with script includes run per viewer
- **What changed**: Reports containing `RUN SCRIPT`, or text whose dependencies cannot be scanned, are treated as identity-sensitive. They execute with the viewer's permissions instead of sharing a cached snapshot.
- **Who is affected**: Reports that include other scripts, even when the parent has no identity references.
- **Migration**: Expect live execution for these reports. Keep self-contained reports when shared snapshots are required.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.21.0 — Connector: Ambiguous BigQuery inserts are not replayed
- **What changed**: Streaming inserts previously retried failures using best-effort insert IDs. Connector and SDK transport retries are now disabled for inserts; errors require reconciliation before another attempt. Engine decimals serialize as invariant numeric strings instead of failing SDK validation.
- **Who is affected**: BigQuery streaming writes.
- **Migration**: Reconcile destination rows after an ambiguous failure before resubmitting. Do not assume an error means no rows were accepted.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.21.0 — Connector: ODBC and Snowflake table views share transaction lifetime
- **What changed**: Table clones copied transaction references and could retain completed transactions or roll back their owner during disposal. They now share live state; only the owner disposes it.
- **Who is affected**: Connector consumers using table views across transactions.
- **Migration**: Commit or roll back explicitly through the transactional source; do not rely on disposing a table view to roll back its owner.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.21.0 — Semantic: NULL keys do not collide in uniqueness fallback scans
- **What changed**: The fallback duplicate scan could reject repeated NULL keys even though the index builder allowed them. Both paths now exclude NULL keys from collisions.
- **Who is affected**: Unique constraints over nullable engine columns, including connector DBNull values.
- **Migration**: Add a NOT NULL constraint when NULLs must be rejected.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.21.0 — Runtime: The default machine key is a random installation key
- **What changed**: Without `ETLSQL_MACHINE_KEY_FILE`, the machine key was a digest of the host and account name. It is now derived from random material generated on first use and kept in `machine.key` under the account's local application data (`etl-sql` folder). `ENC:` values written under the old key can no longer be read.
- **Who is affected**: Installations that do not mount a machine key. A container whose local application data is not on a volume gets a new key on every start, so `ENC:` values it writes do not survive a restart. Any `ENC:` value or session checkpoint written before the upgrade must be recreated.
- **Migration**: Mount a key with `ETLSQL_MACHINE_KEY_FILE`, or keep the local application data folder on persistent storage. Re-enter and re-encrypt old `ENC:` values.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.21.0 — Semantic: `GENERATE JWT_SECRET` returns a result set
- **What changed**: The statement printed the plain-text secret and the encrypted value as log messages. It now returns one row with `Secret` and `EncryptedConfigValue` columns and logs neither.
- **Who is affected**: Anyone reading the secret from a job log or from captured message output.
- **Migration**: Read the `Secret` column of the result. `ETL-SQL config setup-jwt` is unchanged.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.21.0 — Runtime: Numeric dataset filters exclude null cells
- **What changed**: Inclusive numeric comparisons and ranges in the Portal dataset viewer previously treated null as equal to a threshold, including it in matching rows, statistics, and exports. Numeric comparisons now exclude null cells.
- **Who is affected**: Dataset API consumers and viewer users filtering nullable numeric columns with `gte`, `lte`, or `between`.
- **Migration**: Use the explicit `is_null` filter to select null cells. Refresh filtered views and recreate exports affected by the old counts.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.21.0 — Runtime: Dataset cache text serializes as scalar strings
- **What changed**: The Portal dataset data and distinct-value APIs previously serialized Parquet character memory as character arrays. They now return text as strings, preserving Unicode, empty strings, and nulls.
- **Who is affected**: Consumers of dataset viewer and column-value API responses. The viewer previously displayed `row20` as `r,o,w,2,0`; column-value validation could reject those arrays.
- **Migration**: Consume text cells and distinct values as strings. Remove workarounds that join character arrays. Parquet files and script syntax do not change.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.21.0 — Runtime: Scheduled starts use job identity and recheck the lease after queuing
- **What changed**: Jobs with the same name in different tenants previously shared a local start guard. They now start independently by immutable job ID. A job whose lease expires or is reclaimed while it waits for a throttle slot now refuses execution when it receives that slot.
- **Who is affected**: Multi-tenant schedulers and jobs waiting for concurrency capacity during a lease loss or storage outage.
- **Migration**: No script change. Restore lease-store availability before retrying a refused occurrence; keep scheduler versions aligned when sharing a job store.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.20.0 — Runtime: Bounded HA runners reject manual certification plans
- **What changed**: Native large-job and fault runners previously accepted ManualCertification plans and labelled bounded local checks as manual evidence. They now reject those plans. Both validators reject relabelled native reports.
- **Who is affected**: Operators using `admin ha-soak large-job-run` or `fault-run` with manual plans.
- **Migration**: Use CiSmoke plans for native checks. Run and measure the physical topology separately for manual certification; regenerate misleading historical reports.
- **Diagnostic**: `evidence-scope-mismatch` for relabelled reports; native runners print the unsupported-plan reason and return nonzero.
- **Earliest removal**: N/A

### v0.20.0 — Semantic: Independent numeric facets retain explicit bounds
- **What changed**: Independent LINEAR/LOGARITHMIC facet domains previously replaced authored MIN/MAX with panel data extrema. Numeric facets now retain each supplied bound and derive only unspecified bounds from panel data. Existing INCLUDE_ZERO behavior remains in effect.
- **Who is affected**: CUSTOM charts combining numeric scale MIN/MAX with independent X, Y or COLOR facet resolution.
- **Migration**: No syntax change. Remove MIN/MAX on axes intended to fit each panel's data automatically. Regenerate reports to apply fixed authored bounds.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.20.0 — Runtime: Semantic conformance compares fallback content
- **What changed**: Semantic conformance previously rejected an unchanged fallback after serialization because its immutable array was a different instance. It now compares fallback kind, heading, summary and ordered items by value.
- **Who is affected**: Chart backend conformance checks using deserialized PlotPlans.
- **Migration**: No script change. Round-trip projections now pass; altered or reordered fallback items remain failures.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.20.0 — Runtime: Connected paths retain their full endpoint rows
- **What changed**: Sampling previously reduced the raw row array while retaining connection indices into the original array. Connected layers now retain all endpoint rows, preventing incorrect paths or index failures. Ordinary sampled layers keep their sampling behavior.
- **Who is affected**: CUSTOM LINE or AREA charts with CONDITIONS and SAMPLING enabled on dense data.
- **Migration**: No syntax change. Regenerate reports to restore every source-owned connection. Reduce the source dataset explicitly if fewer connections are needed.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.20.0 — Runtime: Connected compositions respect point layer priority
- **What changed**: Ordinary POINT layers previously painted after every connected LINE/AREA layer regardless of Z_INDEX. Connected compositions now paint all marks in their authored priority order.
- **Who is affected**: CUSTOM conditioned LINE/AREA charts containing an ordinary POINT layer with a lower Z_INDEX.
- **Migration**: No syntax change. Set the POINT layer's Z_INDEX above the connected layer to keep points in front.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.20.0 — Runtime: Chart contract migration checks exact envelope fields
- **What changed**: Legacy migration now requires an exact v1 schema and version at the JSON root. It preserves payload strings and handles compact JSON. Previously it rewrote matching text anywhere in the payload, including the v10 schema prefix, and could accept mismatched legacy versions.
- **Who is affected**: Serialized chart contracts containing legacy schema text or compact version-one envelopes.
- **Migration**: No script change. Use matching schema/version fields and regenerate malformed contracts. Titles and descriptions containing schema URLs remain unchanged.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.20.0 — Runtime: Connected LINE decorations skip incomplete anchors
- **What changed**: Connected LINE rows missing X previously drew a symbol at an invented category position. Symbols and labels now require complete resolved coordinates, matching the connection paths. Raw rows remain in accessible fallback.
- **Who is affected**: CUSTOM LINE charts with CONDITIONS and incomplete positional values.
- **Migration**: No syntax change. Regenerate exported reports to remove the misplaced decorations.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.20.0 — Runtime: Transposed AREA ribbons produce geometry
- **What changed**: Accepted TRANSPOSED_CARTESIAN AREA layers with Y_START/Y_END now draw gap-separated polygons through their shared bound scale. Previously they emitted no geometry. SVG titles, terminal rows and accessible fallback retain raw X and both Y bounds. The new fixed-aspect AREA form uses guarded ChartSpec v5 and PlotPlan v8 with explicit primary axis ownership.
- **Who is affected**: CUSTOM transposed AREA ribbons without ASPECT_RATIO.
- **Migration**: No syntax change. Regenerate exported reports to include the missing ribbon. Use a v8-capable renderer for new fixed-aspect AREA compositions.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.20.0 — Semantic: AREA ribbon bounds share one Y scale
- **What changed**: Ribbon endpoints on different effective Y scales now fail validation. Ribbons bound to a shared Y scale other than the first declared Y scale render through that selected scale, instead of the first scale. Such output uses guarded PlotPlan v6; other ribbon plans retain their existing envelopes. Scale references differing only in case now contribute to global and independent facet domains, matching validation.
- **Who is affected**: CUSTOM AREA ribbons with separately scaled bounds or a shared bound scale declared after another Y scale.
- **Migration**: Bind Y_START and Y_END to the same Y scale, or leave both unbound to use the inferred scale. Regenerate plans with a renderer supporting v6 when the shared scale is not the first Y scale.
- **Diagnostic**: RPT-CHART
- **Earliest removal**: N/A

### v0.20.0 — Connector: Excel extraction streams the selected sheet
- **What changed**: Excel extraction keeps one output batch in memory instead of materializing every worksheet before returning data. Cancellation is checked between reader calls and remains a cancellation exception.
- **Who is affected**: Large Excel reads and workbooks with unreadable sheets outside the selected sheet.
- **Migration**: No syntax change. Only the selected sheet is read; validate other sheets separately when needed.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.20.0 — Runtime: Provider exceptions and sensitive log properties hide raw secrets
- **What changed**: Connector exception wrappers discard raw provider inner exceptions. Engine log templates mask arguments with sensitive property names, even when the value has no recognizable secret syntax.
- **Who is affected**: Diagnostics inspecting provider InnerException and logging passwords or tokens as structured properties.
- **Migration**: Diagnose failures from the sanitized connector message. Sensitive property values are intentionally unavailable in every log sink and UI callback.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.20.0 — Connector: REST request credentials and deadlines cover the full request
- **What changed**: Redirects and pagination preserve credentials only on the original scheme, host, and port. The shared HTTP client no longer stores server cookies automatically. Cross-origin redirects or continuations cannot replay a request body. TIMEOUT_SECONDS covers streaming response bodies, and caller cancellation remains a cancellation exception.
- **Who is affected**: API connections following cross-origin redirects/continuations, slow streaming responses, or cancelled requests.
- **Migration**: Configure separate connections for endpoints requiring different credential origins and explicit Cookie headers when needed. Complete each response within TIMEOUT_SECONDS or raise the configured deadline.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.20.0 — Runtime: Studio save completion preserves later edits
- **What changed**: A save only clears dirty state and removes the recovery draft if the current document still matches the submitted content. Saves for one document are serialized, and shared Portal saves use tenant-relative artifact keys.
- **Who is affected**: Authors typing while a save is pending, submitting multiple saves, or saving catalog documents in a shared Portal deployment.
- **Migration**: No syntax change. Later edits stay dirty until their own save succeeds.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.20.0 — Connector: SharePoint list extraction returns complete, nonduplicated rows
- **What changed**: SharePoint reads all OData continuation pages and unwraps verbose d.results envelopes. SharePoint and Active Directory start an empty batch after yielding instead of copying previously returned rows. Unsupported SharePoint envelopes and unsafe or repeated continuations fail clearly.
- **Who is affected**: Paginated or verbose SharePoint list queries and SharePoint/Active Directory reads reaching a batch boundary.
- **Migration**: No syntax change. Remove any downstream workaround for repeated rows or missing pages. Continuations must remain on the configured SharePoint origin.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.20.0 — Semantic: Join keys honor the active case comparison
- **What changed**: Hash join keys use case-insensitive equality when CASE_SENSITIVE is OFF, including external partitioning and columnar build/probe paths. Merge ordering uses the same ordinal comparison as join equality. Matches no longer disappear when a join switches from LOOP to HASH or MERGE.
- **Who is affected**: Scripts joining string keys that differ only in case with CASE_SENSITIVE OFF.
- **Migration**: Use CASE_SENSITIVE ON when case must distinguish keys. No syntax change is needed to receive the corrected matches.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.20.0 — Runtime: Scheduler evidence failures preserve execution outcomes
- **What changed**: A failed history, metrics, or resume-metadata write is logged separately and cannot turn a successful execution into a retry or erase a non-retryable failure.
- **Who is affected**: Scheduled jobs whose execution completes while history or metrics storage is unavailable.
- **Migration**: No syntax change. Repair the evidence store and inspect persistence errors; the scheduler no longer replays completed work to recover logging.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.20.0 — Runtime: Remote UPDATE binds literals and variables correctly
- **What changed**: UPDATE uses the provider's canonical parameter names and merges each expression's parameters without renaming an already-renamed token. Remote updates containing literals or variables now execute with their intended values.
- **Who is affected**: Scripts that UPDATE a database connection with parameterized assignments or predicates.
- **Migration**: No syntax change. Values are bound instead of failing with missing parameters.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.20.0 — Runtime: Transaction rollback covers nested and first-statement database mutations
- **What changed**: An inner COMMIT keeps database writes pending until the outermost COMMIT. UPDATE and DELETE enlist their target before execution, so an outer ROLLBACK also undoes mutations executed as the first operation on that connection.
- **Who is affected**: Scripts using nested transactions or starting a transaction with UPDATE or DELETE on a database connection.
- **Migration**: No syntax change. Use the outermost COMMIT to persist writes; writes that previously escaped an outer ROLLBACK now roll back.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.20.0 — TypeSystem: A LIST given as text holds its items
- **What changed**: Text assigned to a `LIST` (a declaration's value, `--var`, or a value a report reader posts) is now split into items: a JSON array, otherwise comma-separated. Previously it stayed one text value, so `IN @list` compared the whole text and `FOREACH` ran once. A MULTISELECT bound to a LIST therefore matched no rows as soon as the reader picked anything.
- **Who is affected**: Scripts that assign text to a `LIST` and rely on it staying whole, such as `DECLARE @L LIST = 'a,b'` compared with `= @L`.
- **Migration**: Declare the variable as `VARCHAR` when the text must stay whole. Write a JSON array (`'["East, Coast"]'`) for an item that contains a comma.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.20.0 — Runtime: A page selection is posted as a JSON array
- **What changed**: A chart or table selection now reaches the host as a JSON array of the selected values (`["North","South"]`) instead of comma-joined text. A LIST parameter receives every value; any other parameter receives the value itself when one is selected.
- **Who is affected**: Custom hosts that read the report runtime's interaction batch.
- **Migration**: Decode the value as a JSON array.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.20.0 — Runtime: Formatting keeps a visual's interaction clauses
- **What changed**: Formatting a `CREATE VISUAL` now writes its `INTERACTIONS`, `EMIT_FILTER`, and `ROW_DETAIL` clauses. Previously the formatter omitted all three, so a format pass deleted cross-filter wiring and drill-through, and an `EMIT_FILTER` could come back as an unparseable `EMIT_FILTER:TARGETS` option.
- **Who is affected**: Anyone comparing formatter output for visuals that use these clauses.
- **Migration**: None. Re-format to restore clauses an earlier format pass removed.
- **Diagnostic**: N/A
- **Earliest removal**: N/A

### v0.20.0 — Semantic: Unfaceted terminal charts retain rows from every layer
- **What changed**: Terminal charts without facets use the union of all layer row IDs. Previously the first non-RULE layer supplied the row filter, silently omitting other color groups and reference rows.
- **Who is affected**: Multi-series or multi-layer charts rendered in the terminal without facets.
- **Migration**: No script change is needed. Terminal output now includes the rows already represented by the resolved plan and graphical output.
- **Diagnostic**: N/A — terminal rendering.
- **Earliest removal**: N/A.

### v0.20.0 — Semantic: Isolated transposed reference rules ignore unrelated color groups
- **What changed**: Single-axis RULE layers on transposed fixed-aspect charts no longer inherit color grouping from other layers. Previously a POINT color binding duplicated reference lines and accessible thresholds once per color group.
- **Who is affected**: CUSTOM charts combining these RULE layers with color-grouped marks.
- **Migration**: No script change is needed. Each rule layer now draws each distinct threshold once per facet.
- **Diagnostic**: N/A — reporting resolution.
- **Earliest removal**: N/A.

### v0.20.0 — TypeSystem: Tool output preserves exact JSON numbers
- **What changed**: Integer and decimal tool output no longer rounds through binary double precision before expected-schema conversion. Floating-point columns retain floating-point conversion.
- **Who is affected**: Scripts consuming large integers or high-precision decimals from tools.
- **Migration**: Remove workarounds for rounded tool output; use FLOAT or DOUBLE only for approximate values.
- **Diagnostic**: N/A — runtime data conversion.
- **Earliest removal**: N/A.

### v0.19.0 — Runtime: PIE and DONUT data-label leader lines default to OFF
- **What changed**: Arc data-label leader lines on `PIE` and `DONUT` visuals now default to `OFF` instead of rendering unconditionally.
- **Who is affected**: Existing `PIE` and `DONUT` charts that relied on default leader lines to connect outer arc slice labels to slices.
- **Migration**: To preserve or re-enable leader lines, specify `LEADER_LINE = ON` inside the visual's `DATA_LABELS` options: `OPTIONS (DATA_LABELS = ON WITH (LEADER_LINE = ON))`.
- **Diagnostic**: N/A — visual rendering option.
- **Earliest removal**: Immediate.

### v0.19.0 — Runtime: PlotPlan v3 removes the redundant per-datum tooltip string
- **What changed**: Serialized `PlotPlan` data no longer repeats a joined `tooltip` string on every datum. Tooltip and text content remain available through the datum's typed `channels` collection, which is the source used by production renderers.
- **Who is affected**: Diagnostic or server-side integrations that deserialize PlotPlan v2 JSON or read `layers[].data[].tooltip`.
- **Migration**: Regenerate stored plans from their `ChartSpec` and chart data, then read the `tooltip` or `text` channel's display value. PlotPlan v2 payloads are rejected because the resolved contract is versioned and not a browser persistence format.
- **Diagnostic**: N/A — contract validation reports the unsupported schema and version.
- **Earliest removal**: Immediate.

### v0.19.0 — Syntax: data-quality rules are an `EXPECT` clause, not `@expect`/`@fail` comment tags
- **What changed**: A column's data-quality rules are declared with `EXPECT <rule> [ON FAILURE THROW | WARN | QUARANTINE]`, repeatable per column, replacing `/* @expect: '…'; @fail: '…'; */` and the numbered `@expect_N`/`@fail_N` pairing. Rules combine with `AND`/`OR` rather than a comma (in a select list the comma separates columns), a `MATCHES` pattern is a quoted string literal, and rule values need no outer quoting or SQL-style doubling. A rule decides which rows leave a statement, so it belongs in the grammar where no formatter or comment stripper can remove it; comments keep carrying the tags that describe data.
- **Who is affected**: Every script declaring column rules with `@expect`/`@fail`.
- **Migration**: `/* @expect: 'NOT NULL, UNIQUE'; @fail: 'THROW'; */` becomes `EXPECT NOT NULL AND UNIQUE ON FAILURE THROW` after the column and its alias. Numbered pairs become repeated clauses. `@expect: 'MATCHES ^A.*'` becomes `EXPECT MATCHES '^A.*'`. `'IN (''NA'',''EMEA'')'` becomes `IN ('NA','EMEA')`.
- **Diagnostic**: Lint rule `ColumnRule` reports a rule left in a comment as an Error and prints the clause to write instead.
- **Earliest removal**: Immediate — the tag form is deleted, not deprecated.

### v0.19.0 — Syntax: `ASSERT JOB` uses stacked `ON FAILURE` actions
- **What changed**: `ON CRITICAL_FAILURE THROW` and `WITH (FAIL_ON_WARN = TRUE)` are replaced by stacked `ON FAILURE WARN | NOTIFY <notification> | THROW` blocks, the same vocabulary a rule-carrying `SELECT` uses. Severity is an action rather than a clause name, and `FAIL_ON_WARN` — which could fail a run with no severity clause present — is expressible as the predicate it always was.
- **Who is affected**: Scripts using `ON CRITICAL_FAILURE THROW` or `WITH (FAIL_ON_WARN = …)`.
- **Migration**: `ON CRITICAL_FAILURE THROW` becomes `ON FAILURE THROW`. `WITH (FAIL_ON_WARN = TRUE)` becomes the predicate `WARN_PERCENT = 0` plus `ON FAILURE THROW`; `FAIL_ON_WARN = FALSE` is simply deleted. Writing either retired form is a syntax error naming its replacement.
- **Diagnostic**: N/A — reported as a positioned syntax error.
- **Earliest removal**: Immediate.

### v0.19.0 — Semantic: an `ASSERT JOB` predicate on an unwritten column is an error
- **What changed**: A predicate naming a column no sink in the script writes was skipped at runtime with a warning, and the assertion passed — a typo such as `NULL_PERCENT(clean_users.Emial)` produced a guard that could never fail. It is now a lint Error. Skip-with-warning remains for what is genuinely unknowable until runtime: a run that observed no rows, and historical cold start.
- **Who is affected**: Scripts whose `ASSERT JOB` predicates name a column or target the script does not write. Those assertions were passing without evaluating.
- **Migration**: Correct the column or target name. A sink the analyzer cannot enumerate (`SELECT *`) is never reported.
- **Diagnostic**: Lint rule `JobMetricColumn`.
- **Earliest removal**: Immediate.

### v0.19.0 — Runtime: data-quality rule catalog renames `rule_tag` to `rule_clause`
- **What changed**: `eng.data_quality_rules`, `SHOW DATA QUALITY RULES`, and the Portal's data-quality API returned a `rule_tag` column holding `@expect` / `@expect_1`. The column is now `rule_clause` and holds `EXPECT` / `EXPECT #2`, naming a form that can still be written.
- **Who is affected**: Queries or dashboards selecting `rule_tag` (`RuleTag` in the Portal DTO) from those surfaces.
- **Migration**: Select `rule_clause` (`RuleClause`) instead, and expect `EXPECT`/`EXPECT #2` values rather than `@expect`/`@expect_1`.
- **Diagnostic**: N/A — an unknown column name error from the catalog query.
- **Earliest removal**: Immediate.

### v0.19.0 — Semantic: CUSTOM charts cross-filter on their resolved X binding
- **What changed**: A layered `CUSTOM` chart has no `MAPPINGS` clause, so the browser's `mapping:*` lookup found nothing and fell through to `visual.columns[0]` — every `CUSTOM` chart cross-filtered on whatever column the source query happened to list first. The selection key is now resolved server-side from the chart's encodings and delivered on `visual.interaction.key`. When the resolved key names no column in the visual's data, the click raises no filter at all instead of guessing.
- **Who is affected**: Reports with a `CUSTOM` visual and an `INTERACTIONS (ON_SELECT = ...)` clause whose X binding is not the first column of its source query. Those reports were filtering on the wrong column.
- **Migration**: None required — the filter now targets the column the chart is actually keyed on. A report that relied on the old column-zero behaviour should name that column explicitly with `INTERACTIONS (MATCHING = '<column>')`.
- **Diagnostic**: N/A.
- **Earliest removal**: N/A.

### v0.19.0 — Runtime: browser manifests no longer carry `chartSpec`, `chartData`, or `plotPlan`
- **What changed**: Every graphical visual serialized five representations of one chart to the browser; the runtime read two. Browser delivery now goes through an explicit projection that drops `chartSpec`, `chartData`, `plotPlan`, `microCharts[].plotPlan`, and the legacy `interactions` map, and adds the compact resolved `interaction` contract. Across the six representative fixtures the combined manifest fell from 170.1 KB to 65.9 KB raw (15.1 KB gzip). The full contracts remain on the server object for renderers, tests, and the explicitly authorized diagnostic projection.
- **Who is affected**: Anything outside this repo reading those fields off a served report manifest — the Portal report API, the ReportPlayer page payload, the LSP preview manifest, or a stored snapshot served to a browser.
- **Migration**: Read `visual.interaction` for interaction semantics and `visual.nativeSvg` for the rendered chart. A consumer that genuinely needs the semantic contracts must go through the authorized diagnostic projection; the browser options cannot produce them. The runtime keeps a tested fallback that reads the legacy `interactions` map, so manifests built before v0.19.0 — offline snapshots, cached artifacts — still render and still cross-filter.
- **Diagnostic**: N/A.
- **Earliest removal**: The legacy `interactions` fallback in `report-runtime.js` may be removed once pre-v0.19.0 snapshots are out of support.

### v0.19.0 — Parser: `SET REPORT` rejects unrecognised keys
- **What changed**: `SET REPORT <key> = '...'` accepted any identifier and the handler silently discarded anything outside its known set, so a typo produced a report that looked configured and was not. The key set is now closed and an unrecognised key is a syntax error naming the supported keys.
- **Who is affected**: Scripts containing a `SET REPORT` key outside `TITLE`, `DESCRIPTION`, `CSS`, `JS`, `HEAD`, `BODY`, `FOOTER`, `FAVICON`, `LOGO`, `BACKGROUND`, `THEME`, `NAVIGATION`, `TIME_ZONE`, `LOCALE`, `NULL_LABEL`. Such a statement already had no effect; the change is that it now fails instead of being ignored.
- **Migration**: Correct the key, or delete the statement. The error message lists every supported key.
- **Diagnostic**: N/A — reported as a positioned syntax error at the key token.
- **Earliest removal**: Immediate.

### v0.19.0 — Semantic: Report time and NULL rendering resolve through report formatting
- **What changed**: Chart date and time values were rendered from the engine's generic row strings, and an offsetless temporal string picked up the server's local offset — so the same report rendered different instants on two hosts. Temporal chart columns are now rendered by the report formatter in the resolved report time zone and locale, offsetless strings are anchored to UTC, and a NULL renders as the resolved NULL label (default `-`) instead of an empty string.
- **Who is affected**: Reports with a date/time chart binding, and any chart containing NULL measure values. Output text changes; geometry and plan structure do not.
- **Migration**: None required. To pin the previous NULL rendering, set `Reporting:DefaultNullLabel` to `""` or `SET REPORT NULL_LABEL = ''`. To pin a display zone or culture, use `SET REPORT TIME_ZONE` / `SET REPORT LOCALE`.
- **Diagnostic**: N/A.
- **Earliest removal**: N/A.

### v0.19.0 — Semantic: Invalid detail surfaces (TOOLTIP) now fail the build
- **What changed**: A `TOOLTIP` clause whose target could not be resolved — a missing container or visual, a container cycle, a nested detail surface, or a surface over its depth/visual/node/refresh/payload budget — previously still produced a manifest, which every renderer then ignored. The report published and the tooltip simply never appeared. Manifest building now rejects the report with an `RPT21xx` diagnostic instead.
- **Who is affected**: Reports whose `TOOLTIP` clause already pointed at something that does not exist or cannot be rendered. Such a report was already not showing its tooltip; the change is that the failure is now reported instead of silent.
- **Migration**: Correct or remove the named target. The diagnostic names the offending object and what to do about it.
- **Diagnostic**: `RPT2101`–`RPT2110` (missing container, missing visual, cycle, nested surface, depth, visual count, node count, refresh-query count, payload bytes, per-report surface count).
- **Earliest removal**: Immediate.

### v0.19.0 — Semantic: Detail popovers require an explicit, non-secret row-context mapping
- **What changed**: Opening a detail popover pushes one value from the activated row into `@hover_value`. The browser previously fell back to the first column when the visual declared none of the row-context mapping roles. That fallback is removed, and a secret-bearing column is now rejected outright.
- **Who is affected**: Visuals with a container or inline-`VISUALS` `TOOLTIP` that declare none of `X`, `LABEL`, `NAME`, `REGION`, or `Y` in `MAPPINGS`, or that map a column whose name indicates a credential.
- **Migration**: Add one of the row-context mapping roles naming the column that should reach `@hover_value`. If that column is secret-bearing, map a non-secret identifier or label instead; secret values must not reach refresh parameters, manifests, URLs, accessibility text, snapshots, or exports.
- **Diagnostic**: `RPT2114` (no explicit row-context mapping), `RPT2111` (secret-bearing column).
- **Earliest removal**: Immediate.

### v0.19.0 — Semantic: The formatter no longer deletes a visual's TOOLTIP clause
- **What changed**: `CREATE VISUAL` formatting omitted the `TOOLTIP` clause entirely, so formatting a report silently deleted the author's detail surface. Pages, containers, and buttons already formatted theirs. The clause is now emitted.
- **Who is affected**: Anyone who formats a `.rptsql` file containing a visual with a `TOOLTIP` — through the LSP, the designer, or `AstSerializer` directly. Formatted output changes, and previously lost clauses are now preserved.
- **Migration**: None. This restores authored content that was being discarded; re-add any `TOOLTIP` clause an earlier format pass removed.
- **Diagnostic**: N/A — detectable only by comparing formatted output against the source.
- **Earliest removal**: N/A.

### v0.17.0 — Connector: SFTP rejects unpinned host keys by default
- **What changed**: The SFTP connector previously connected and logged a warning when `HOST_KEY_FINGERPRINT` was unset, trusting whatever host key the server presented. It now rejects the connection unless the new `ALLOW_UNPINNED_HOST_KEY` option is set to `TRUE`. A fingerprint that is set but does not match is still rejected, as before.
- **Who is affected**: Scripts using the `SFTP` (or `SSH`) connector without `HOST_KEY_FINGERPRINT`.
- **Migration**: Pin the server key — `HOST_KEY_FINGERPRINT = 'SHA256:...'`, obtained from `ssh-keygen -lf <server_host_key>` — which is the recommended fix and gives man-in-the-middle protection. Where an unverified connection is genuinely intended (trusted network, migration window), set `ALLOW_UNPINNED_HOST_KEY = 'TRUE'` to restore the previous behavior explicitly.
- **Diagnostic**: Runtime connection failure logging that the host key is not pinned, naming both options.
- **Earliest removal**: Immediate.

### v0.14.0 — Security: Removal of generic .tmp from whitelisted file extensions
- **What changed**: The `.tmp` file extension has been removed from the whitelist of allowed extensions in `SecurityService`. Files with the `.tmp` extension are no longer readable or writable by default.
- **Who is affected**: Scripts that explicitly read from or write to `.tmp` files.
- **Migration**: Use `.txt` or other allowed extensions (e.g. `.dat`, `.csv`) for temporary script-driven operations.
- **Diagnostic**: Linter or runtime errors when accessing `.tmp` files.
- **Earliest removal**: Immediate.

### v0.12.0 — Runtime: Portal administration mutations require optimistic-concurrency versions
- **What changed**: Updates, deletes, ACL changes, and bulk administration operations for users, groups, folders, reports, datasets, subscriptions, SMTP definitions, and scheduled jobs require the version returned by the latest read; stale writes return `409 Conflict` with current state instead of silently overwriting a newer edit.
- **Who is affected**: Report Portal API and UI clients that mutate administrator-managed resources.
- **Migration**: Read the resource first, retain its `Version`/ETag, and send it with the mutation as documented; for bulk operations inspect each per-item result and retry only conflicted items after refreshing their current state.

### v0.12.0 — Runtime: Report Portal enforces a single-active-instance topology
- **What changed**: A portal process now holds an exclusive instance lock beside the portal database. A second process pointed at the same database fails startup. Execution jobs are persisted, active refresh ownership is database-enforced, and jobs abandoned by restart become `Cancelled` with an interruption reason.
- **Who is affected**: Deployments that started multiple Report Portal processes against one SQLite database or storage root.
- **Migration**: Run exactly one portal service instance per portal database and script/snapshot/dataset storage root. Use the separate Orchestrator service for distributed scheduled execution; multi-instance portal hosting remains unsupported until shared gates, sessions, and quotas are implemented.

### v0.11.0 — Runtime: Share links are anonymous creator-authorized capabilities
- **What changed**: Share links now resolve without caller authentication, but share and embed capabilities fail closed when their creator is disabled or loses current report permission; new capabilities expire after seven days by default.
- **Who is affected**: Portal clients that treated share links as authenticated shortcuts or created links/embeds without an explicit expiry.
- **Migration**: Treat the capability URL as a bearer secret, distribute it only to intended viewers, and ensure the creator retains report access; specify `ExpiresAt` when a lifetime other than seven days is required.

### v0.11.0 — Runtime: Portal sessions are invalidated on security changes
- **What changed**: Access tokens now require a current Identity security stamp, refresh tokens are stored as SHA-256 digests and rotate on use, and logout or security-sensitive account/permission changes revoke all sessions for affected users.
- **Who is affected**: Portal API clients holding tokens across role, group, ACL, password, active-state, logout, disconnect, or explicit revocation changes.
- **Migration**: Treat `401 Unauthorized` after a security change as a required reauthentication and replace stored refresh tokens after every successful refresh.

### v0.11.0 — Runtime: Subscription jobs are credential-free delivery triggers
- **What changed**: Scheduled subscription scripts no longer contain export, recipient, parameter, or SMTP credential data; they trigger portal-side delivery that reauthorizes the owner immediately before export and send.
- **Who is affected**: Administrators or integrations that inspect, edit, or execute generated `SUB:` job scripts outside the Report Portal.
- **Migration**: Keep the Report Portal running with access to the Orchestrator database and manage delivery configuration through the subscription and SMTP APIs instead of editing generated scripts.

### v0.10.0 — Runtime: Audit log exports are audited
- **What changed**: Exporting the Portal audit log now records an `EXPORT_AUDIT_LOG` audit event.
- **Who is affected**: Administrators and integrations that export or count Portal audit records.
- **Migration**: Account for the additional audit event when filtering or aggregating audit activity.

### v0.10.0 — Runtime: Subscription creation enforces report visibility
- **What changed**: Creating a Portal subscription now requires `READ` permission on the report's folder.
- **Who is affected**: Portal clients that attempted to create subscriptions for reports the current user could not view.
- **Migration**: Grant the user an appropriate folder permission or create the subscription as an authorized user.

### v0.10.0 — Connector: SMTP attachment MIME types
- **What changed**: SMTP attachments now use the MIME type inferred from their file extension instead of the generic default content type.
- **Who is affected**: Scripts that send attachments through an `SMTP` connection and consumers that inspect attachment MIME metadata.
- **Migration**: Accept the extension-appropriate MIME type, such as `text/csv`, `text/markdown`, or `application/pdf`.

## v1.0.0 (baseline)

All syntax and behavior documented in:
- [`docs/guides/onboarding/getting-started.md`](docs/guides/onboarding/getting-started.md)
- [`docs/administration/platform/README.md`](docs/administration/platform/README.md)
- [`docs/guides/onboarding/getting-started.md`](docs/guides/onboarding/getting-started.md)

as of this version constitutes the **v1.0 baseline**. No migration required from prior versions.


---

<!-- Add new entries above this line, most recent version first. -->
