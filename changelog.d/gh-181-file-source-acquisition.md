### Fixed

- **A missing or unreadable source file is an error, not an empty table (#181).** FLATFILE, JSON,
  PARQUET, XML and EXCEL read a missing file, or a directory given as the path, as zero rows and
  succeeded. Explicit column lists then invented the schema, so `EXPECT SCHEMA` passed and `TRY/CATCH`
  saw nothing. All six file connectors (AVRO included) now raise an ordinary, catchable error naming
  the file: "File 'x.csv' was not found." or "'x' is a directory, not a file."
- **An empty source keeps its columns, and names are checked as on a populated one (#181).** A file
  with no rows is still a valid table, and where it has a schema the schema is kept, so `SELECT *` sees
  it: a header-only CSV, a CSV with a template or an inline header, a zero-row Parquet file, an Avro
  file with no records and an Excel sheet with only a header row. In a `SELECT` or `SELECT … INTO` that reads only files and
  temporary tables (by connection name or as `<conn>.FILE`), a column name the source does not have
  now fails whether or not the source has rows, and an output alias such as `zz AS zz` does not hide
  it. `INSERT … SELECT`, `UNION`, CTEs and subqueries in `FROM` check names only when a row is read. A source with no schema has no columns, and any
  named column fails: a zero-byte or header-less CSV with no rows, a `[]` JSON file and an XML file
  with no rows.
- **A failed source never empties the destination (#181).** `SELECT … INTO`, `INSERT`, `MERGE`,
  `DELETE` and `UPDATE` that read a missing, directory or locked file fail before the destination is
  touched. `SELECT … INTO` a FLATFILE or JSON destination now replaces the file through its staging
  file without emptying it first, so a source that fails mid-read leaves the existing file as it was.
  The replacement has the query's columns, whatever columns the old file had. A `SELECT … INTO #t`
  that fails no longer leaves an empty `#t` behind for a later `EXPECT SCHEMA` to pass on.
- **`UPDATE`, `DELETE` and `MERGE` against a missing file fail (#181).** They succeeded and left an
  empty file behind (`MERGE` wrote blank lines and lost its rows). `INSERT` and `SELECT … INTO` still
  create a missing destination.
- **`TRUNCATE TABLE` leaves a valid empty file (#181).** On a FLATFILE it keeps the header. On a
  PARQUET connection it leaves a Parquet file with the same schema and no rows, so a later read returns
  the columns and a later `INSERT` appends to them. Both used to delete the file, which would now read
  as missing. A PARQUET file whose schema cannot be read is not truncated: the statement fails and the
  file is kept. `DELETE FILE` still removes the file, and reading it afterwards is an error until the
  connection is pointed at another file.
- **File connectors reject options they do not honor (#181).** A misspelt or invented option such as
  `HEADDER` or `ALLOW_MISSING` was accepted and silently ignored. Every option the connection ends up
  with is checked: options written in `CREATE CONNECTION` (also under WHAT_IF) or `ALTER CONNECTION`,
  options `CREATE OR ALTER CONNECTION` carries over (including from a connection of another type) and
  options a `SHARED:` catalog entry supplies. The error lists the supported options.

### Changed

- **Compatibility (#181):** a script that relied on a missing file reading as empty now fails. Guard
  an optional source with `IF FILE_EXISTS('<path>') BEGIN … END`. A script that names a column an
  empty source does not have now fails instead of getting an invented, empty column. `TRUNCATE TABLE` on
  a corrupt PARQUET file fails instead of deleting it; use `DELETE FILE`. A script, catalog
  entry or `ALTER CONNECTION` that passes an option its file connector ignored must drop it (the
  `realworld_03_schema_quarantine` sample dropped `ERROR_POLICY`).