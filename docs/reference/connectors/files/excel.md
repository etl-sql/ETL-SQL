# EXCEL

Reads and writes Microsoft Excel workbooks (`.xlsx`, `.xls`, `.xlsb`). Query or write the
connection's configured sheet using `xl_conn.FILE`, or target any specific worksheet by name on a
single connection using `xl_conn.<SheetName>` (for example, `SELECT * FROM xl_conn.Summary` or
`INSERT INTO xl_conn.Detail`). Columns are named from the header row, or `column_1`, `column_2`, …
when there is no header.

A blank header uses its one-based position. If a supplied header already uses `column_1`,
a blank first header becomes `column_1_1`. Only generated names receive a suffix.

Aliases: `XLSX`, `XLS`

## Options

| Option | Description | Mandatory |
| :--- | :--- | :---: |
| `PATH` | Path to the workbook: absolute, or relative to the script's folder. An unsaved script resolves it against the working directory | Yes (structured) |
| `SHEET` | Target sheet name (default: first sheet; mutually exclusive with `SHEET_INDEX`) | No |
| `SHEET_INDEX` | 1-based worksheet position (mutually exclusive with `SHEET`). Reads only: a write with it fails; use `SHEET` to name the sheet to write | No |
| `START_ROW` | 1-based row number where the header or data begins, skipping banner rows without needing an explicit `RANGE` end cell. Reads only: a write with it fails | No |
| `HEADER` | `ON`/`OFF` — treat first row as column names (default: `ON`) | No |
| `RANGE` | Explicit cell range to read (e.g. `'A1:F500'`) | No |
| `STRICT_SCHEMA` | `ON`/`OFF` — enforce column count matching when a template schema is supplied (default: `OFF`) | No |
| `IGNORE_EXTRA_COLUMNS` | `ON`/`OFF` — omit source columns not present in the template schema | No |
| `NULL_MISSING_COLUMNS` | `ON`/`OFF` — include template columns missing from the source and fill with `NULL` | No |
| `MAP_BY_HEADER_NAME` | `ON`/`OFF` — align by case-insensitive header name instead of position; requires unique source headers | No |
| `COMPRESS` | `ON`/`OFF` — store the file as a ZIP archive (one entry); the extension becomes `.zip` (default: `OFF`) | No |
| `ENCRYPT` | `ON`/`OFF` (default). `ON` writes standard OpenPGP with `PASSWORD` or `PGP_KEY`, and adds `.pgp` to the name. `MACHINE` and `PORTAL` write a file that only ETL-SQL opens (`.etlenc`) | No |
| `PASSWORD` | Password for the file | With `ENCRYPT=ON`, this or `PGP_KEY` |
| `PGP_KEY` | PGP key file: the recipient's public key to write, or your private key to read. With the private key, one connection writes and reads | With `ENCRYPT=ON`, this or `PASSWORD` |
| `PASSPHRASE` | Passphrase of the private `PGP_KEY` or `KEYFILE` | No |
| `SIGNING_KEY`, `SIGNING_PASSWORD` | Your PGP private key and its passphrase, to sign the file. With `PGP_KEY` | No |
| `VERIFY_KEY` | The sender's PGP public key. Reading fails unless that key signed the file. With `PGP_KEY` | No |
| `PGP_CIPHER`, `PGP_HASH`, `PGP_COMPRESSION`, `PGP_ARMOR`, `PGP_ALLOW_LEGACY`, `PGP_REQUIRE_INTEGRITY` | As in [ENCRYPT FILE](../../file-operations/encrypt-file.md#pgp-algorithms) | No |
| `KEYFILE` | SSH private key, to read a file that a version before 0.24 encrypted. It writes no new files | No |
| `ALGORITHM` | Hash that makes the key from `PASSWORD`: `SHA256` (default) or `SHA512` | No |
| `OVERWRITE_WORKBOOK` | `ON`/`OFF` — `OFF` (default) preserves other worksheets when writing to a named sheet in an existing `.xlsx` workbook; `ON` replaces the entire workbook with only the written sheet | No |
| `TRANSACTIONAL` | `ON`/`OFF` — accepted for older scripts. Every write is now staged beside the target and published with one rename, with or without it | No |

> [!NOTE]
> **Encryption**
>
> - **Any OpenPGP tool opens the file**, such as GnuPG, Gpg4win or Kleopatra. Use `PGP_KEY` for a partner or
>   an automated system, and `PASSWORD` for a person. Send a password separately from the file.
> - **The name says what is in the file.** `COMPRESS=ON` gives `report.zip` with `report.xlsx` inside,
>   `ENCRYPT=ON` gives `report.xlsx.pgp`, and both give `report.zip.pgp`: compressed first, then encrypted. In `PATH`, use
>   the plain name or the full one.
> - **Files that differ only in their extension share one ZIP name.** `sales.csv` and `sales.json` both become
>   `sales.zip`. A write that would replace the other file fails, except with only a public key, which can't look
>   inside. Give each its own name, such as `PATH='sales.csv.zip'`.
> - **Reading and adding rows** needs the password or the private key. With only a public key, `INSERT` into an
>   existing file fails and leaves the file as it was; `SELECT … INTO` replaces it.
> - **Old files stay readable.** A file from before 0.24 is found under its old name and read with the same
>   `PASSWORD` or `KEYFILE`. The next write makes a PGP file beside it.
> - **A PGP file without an integrity check is refused.** Only old PGP software writes such files.
>   `PGP_REQUIRE_INTEGRITY=OFF` reads one anyway, unless your organization forbids it.
> - `ENCRYPT=ON` without a key is an error, and so is an option that would have no effect.

> [!WARNING]
> **What "preserve other worksheets" keeps.** The workbook is rewritten, not edited in place, so the
> other worksheets keep their cell **values** only. Formulas become their last calculated values;
> formatting, column widths, merged cells, charts, comments and defined names are dropped. With
> `HEADER = ON`, a blank header cell on another sheet is rewritten as `ColumnN` and a repeated header
> gets a `_2` suffix. If the existing workbook cannot be read (damaged, locked, or a different key),
> the write fails and the file is left unchanged; set `OVERWRITE_WORKBOOK = ON` to replace it. A
> write without `SHEET` replaces the first worksheet and keeps its name. Keep workbooks that people
> edit by hand separate from the ones a pipeline writes.

`xl_conn.FILE` always means the connection's configured sheet and `xl_conn._sheets` is the
read-only sheet list, so a worksheet named `FILE` or `_sheets` can only be reached with
`SHEET = '...'` on its own connection.

Excel uses the same schema-resilience contract as [FLATFILE](flatfile.md): `STRICT_SCHEMA=ON` fails on
unaccepted drift, `IGNORE_EXTRA_COLUMNS=ON` accepts surplus columns, `NULL_MISSING_COLUMNS=ON` fills
absent template columns with `NULL`, and `MAP_BY_HEADER_NAME=ON` aligns by unique source header names.
Use `EXPECT SCHEMA` after staging if the accepted temp-table shape is part of the pipeline contract.

## Types

[Type mapping](../type-mapping.md#how-each-connector-stores-a-type) lists every type. Excel has its own limits:

- **Numbers have 15 digits.** A whole number over 9,007,199,254,740,992 would change, so it stops the statement. Use `CAST(id AS VARCHAR)`. A fraction, such as `1 / 3.0`, keeps 15 digits.
- **Dates start in 1900** and have milliseconds. An earlier date stops the statement. Use `CAST(d AS VARCHAR)`.
- **A cell holds 32,767 characters.** A longer text stops the statement. Use `CAST(t AS VARCHAR(32767))` to cut it.
- **`DATETIMEOFFSET`, `TIME` and `VARBINARY`** are stored as text, because Excel has no type for them. For an Excel date without its offset, use `CAST(x AS DATETIME)`.
- **A text that starts like a formula**, with `=`, `+`, `-` or `@`, gets a `'` in front, so that Excel doesn't run it.

## Authentication

Excel file operations use local file system permissions or storage connector credentials. For password-protected workbooks, supply `PASSWORD`.

## Examples

```sql
-- Specific sheet and range
CREATE CONNECTION xl_src AS EXCEL('C:\Reports\Q4.xlsx', SHEET='Summary', HEADER=ON, RANGE='A1:F500');

-- Second worksheet, skipping 4 banner rows so row 5 is the header
CREATE CONNECTION xl_messy AS EXCEL('C:\Reports\Monthly.xlsx', SHEET_INDEX=2, START_ROW=5, HEADER=ON);

-- Compress and encrypt: writes report.zip.pgp
CREATE CONNECTION xl_out AS EXCEL(PATH='C:\Secure\payroll.xlsx', COMPRESS=ON, ENCRYPT=ON, PASSWORD='SECRET:payroll/file_key');
INSERT INTO xl_out.FILE SELECT * FROM #payroll;
SELECT * FROM xl_out.FILE;
```

## Troubleshooting

- **Sheet Not Found**: Verify `SHEET` or 1-based `SHEET_INDEX` (they are mutually exclusive).
- **Header Row Detection**: Set `HEADER=ON` and optional 1-based `START_ROW` to skip banner rows above the header.
- **Empty sheets**: A sheet with only a header row is a valid empty source and keeps those columns; a column it does not have fails (in a `SELECT` or `SELECT … INTO` that reads only files and temporary tables; see [FLATFILE troubleshooting](flatfile.md#troubleshooting)). A sheet with no rows at all has no columns. Reading a missing file is an error.

## References

- [File Connectors](README.md)
- [EXCEL_SHEET_LIST](../../functions/file-path/excel_sheet_list.md)
- [Connectors](../README.md)
- [FLATFILE](flatfile.md)
- [Transactional File Writes](transactional-writes.md)
