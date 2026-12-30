# FLATFILE

General-purpose connector for delimited (CSV/TSV) and fixed-width text files — the most flexible
file-based connector. Query the `FILE` table to read rows. By default, the first row supplies the
column names. With `HEADER=OFF` and no explicit schema, delimited files use `column_1`, `column_2`, … in
file order and keep the first row as data.

A blank header uses its one-based position. If a supplied header already uses `column_1`,
a blank first header becomes `column_1_1`. Only generated names receive a suffix.

Aliases: `CSV`, `TSV`

## Options

| Option | Description | Mandatory |
| :--- | :--- | :---: |
| `PATH` | Path to the file: absolute, or relative to the script's folder. An unsaved script resolves it against the working directory | Yes (structured) |
| `DELIMITER` | Column separator: `COMMA`, `PIPE`, `TAB`, `SEMICOLON`, `COLON`, `TILDE`, or a literal char (default: `COMMA`) | No |
| `ROW_DELIMITER` | Row separator: `LF`, `CR`, `CRLF`, or a literal text. Without it, each kind of line break ends a row, and a written file gets the line breaks of the operating system | No |
| `HEADER` | `ON`/`OFF` — treat first row as column names (default: `ON`) | No |
| `TEXT_QUALIFIER` | Quote character: `DOUBLEQUOTE`, `SINGLEQUOTE`, or a literal char | No |
| `ESCAPE_CHAR` | Character used to escape delimiters within fields (e.g. `'\\'`) | No |
| `ENCODING` | `UTF8`, `ANSI`, `UTF16`, `LATIN1`, `UNICODE` (default: `UTF8`). A written `UTF8` file starts with a byte order mark (`EF BB BF`) unless `BOM=OFF` | No |
| `BOM` | `ON`/`OFF` — start a written `UTF8`, `UTF16` or `UTF32` file with a byte order mark (default: `ON`). Use `OFF` for readers that do not expect one, such as Python's `csv` module opened with `encoding='utf-8'`, which would otherwise read the first header as `﻿id`. Appending never adds a second mark. Reading is unaffected: a byte order mark is always recognized and skipped | No |
| `CULTURE` | Locale for reading and writing dates and numbers (e.g. `en-US`, `de-DE`). See [Numbers and dates of a country](#numbers-and-dates-of-a-country). Without it, files are read and written the same on every host: dates as ISO `yyyy-MM-dd HH:mm:ss`, numbers with `.` | No |
| `NULL_AS` | How nulls are represented. A blank field is always `NULL`. This adds other texts, such as the word `NULL`. Single token: `NULL` · `EMPTY` · `BACKSLASH_N`. Multi-value list: `NULL_AS=['NULL','EMPTY']` (see [NULL_AS defaults and multi-value syntax](#null_as-defaults-and-multi-value-syntax)). | No |
| `DATE_FORMAT` | Custom date pattern for reading and writing (e.g. `'yyyy-MM-dd'`) | No |
| `START_AT` | Number of lines to skip before the header | No |
| `END_AT` | Number of rows to skip at the end of the file | No |
| `TRIM` | `ON`/`OFF` — remove leading/trailing whitespace from fields, also from quoted ones (default: `ON`) | No |
| `COUNT_AT_END` | Text of a last line that holds the row count, with the word `COUNT` in place of the number, such as `'Total: COUNT'`. It is written, and checked when reading: another count is a warning, and a last line of another form is an error | No |
| `STRICT_SCHEMA` | `ON`/`OFF` — enforce column count matching (default: `OFF`) | No |
| `IGNORE_EXTRA_COLUMNS` | `ON`/`OFF` — omit source columns not present in the template schema instead of appending them | No |
| `NULL_MISSING_COLUMNS` | `ON`/`OFF` — include template columns missing from the source and fill with `NULL` | No |
| `MAP_BY_HEADER_NAME` | `ON`/`OFF` — align by case-insensitive header name instead of position; requires unique source headers | No |
| `FORMAT` | `DELIMITED` (default) or `FIXED` | No |
| `TEMPLATE` | Name of a `#temp` table defining fixed-width offsets (required if `FORMAT=FIXED`) | Conditional |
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
| `TRANSACTIONAL` | `ON`/`OFF` — accepted for older scripts. Every write is now staged beside the target and published with one rename, with or without it | No |

> [!NOTE]
> **Encryption**
>
> - **Any OpenPGP tool opens the file**, such as GnuPG, Gpg4win or Kleopatra. Use `PGP_KEY` for a partner or
>   an automated system, and `PASSWORD` for a person. Send a password separately from the file.
> - **The name says what is in the file.** `COMPRESS=ON` gives `payroll.zip` with `payroll.csv` inside,
>   `ENCRYPT=ON` gives `payroll.csv.pgp`, and both give `payroll.zip.pgp`: compressed first, then encrypted. In `PATH`, use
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

Schema-resilient reads require a destination/template schema (such as the destination table schema
supplied during `BULK INSERT`). `STRICT_SCHEMA=ON` still fails on drift unless a resilience option
explicitly accepts it: `IGNORE_EXTRA_COLUMNS=ON` accepts surplus source columns, and
`NULL_MISSING_COLUMNS=ON` accepts missing source columns by filling template columns with `NULL`.
`MAP_BY_HEADER_NAME=ON` changes alignment only. When resilience changes the accepted shape, the
connector emits a diagnostic with ignored extra-column count, null-filled missing-column count, and
affected row count. Use `EXPECT SCHEMA` after loading into `#temp` when the downstream contract must be
asserted against the accepted temp-table shape.

An option value that cannot be used, such as a misspelled `DELIMITER`, is an error. A switch takes `ON`, `TRUE`, `YES`
or `1`, and `OFF`, `FALSE`, `NO` or `0`.

[Type mapping](../type-mapping.md#how-each-connector-stores-a-type) lists how each type is written.

A character that the `ENCODING` does not have, such as `€` in `ANSI`, cannot be written, and is an error. Use `UTF8`, or
`windows-1252`.

## Quoted fields

A field in quotes can contain delimiters and line breaks. A quote inside a quoted field is written twice (`""`). A quote
only has this meaning at the start of a field, so `5" pipe` is ordinary text. A quote that never closes is an error that
names the line. A quoted row can have at most 16 million characters.

With `TEXT_QUALIFIER='NONE'`, a value that has the delimiter or a line break cannot be written, and is an error. A
delimiter can be written if there is an `ESCAPE_CHAR`.

## Numbers and dates of a country

With `CULTURE='de-DE'`, `1.234,50` is read as `1234.50`, and `1.234` as `1234`. As in every flat file the column is text, so
use `CAST(amount AS DECIMAL(10,2))` for a number. A date in the short form of the country, such as `15.06.2026` or
`15.06.2026 14:30:05`, is read as a `DATETIME`. For another form, use `DATE_FORMAT`.

This applies to every field that has such a form, also in a text column. Leading zeros stay. A `DATE` is written as
`2026-06-15` and a time as `14:30:05` in every culture, unless `DATE_FORMAT` says otherwise for the date.

## NULL_AS defaults and multi-value syntax

A blank field is always `NULL`, with or without this option, because a flat file can't tell an empty text from a missing
value. `NULL_AS` adds other texts that mean `NULL`, and says what is written for one. Without it, a `NULL` is written as a
blank field.

### Recommended defaults

| Scenario | Recommended setting |
| :--- | :--- |
| Standard CSV where blank means null | None |
| Files that write the literal word `NULL` for missing values | `NULL_AS='NULL'` |
| Unix/Postgres-style exports that use `\n` | `NULL_AS='BACKSLASH_N'` |
| Files that may use either convention | `NULL_AS=['EMPTY','NULL']` |

### Single-value syntax

```sql
CREATE CONNECTION src AS FLATFILE(PATH='C:\Data\sales.csv', NULL_AS='EMPTY');
```

The three named tokens resolve as follows:

- **`EMPTY`** — a blank field (after `TRIM` is applied) is treated as `NULL`
- **`NULL`** — the literal four-character string `NULL` is treated as `NULL`
- **`BACKSLASH_N`** — the two-character sequence `\n` (backslash + n) is treated as `NULL`
- Any other quoted value is matched verbatim (e.g. `NULL_AS='N/A'`)

### Multi-value bracket syntax

Pass a comma-separated list inside `[` `]` brackets to match **any** of several sentinel values on
read. Tokens inside the list follow the same aliases as the single-value form.

```sql
-- Treat blank fields AND the word NULL as database null
CREATE CONNECTION src AS FLATFILE(PATH='C:\Data\legacy.csv', NULL_AS=['EMPTY','NULL']);

-- Treat blank, the word NULL, and N/A as null
CREATE CONNECTION src AS FLATFILE(PATH='C:\Data\mixed.csv', NULL_AS=['EMPTY','NULL','N/A']);
```

> [!IMPORTANT]
> **Write-side behaviour**: when writing a `NULL` value to a file, only the **first** value in the
> list is emitted. In `NULL_AS=['EMPTY','NULL']` the engine writes a blank field for every null.
> Choose the first element to be the sentinel you want to produce on output.

## Authentication

Flat file operations use local file system permissions or storage connector credentials.

## Examples

```sql
-- Pipe-delimited with explicit encoding
CREATE CONNECTION csv_in AS FLATFILE(PATH='C:\Data\employees.csv', HEADER=ON, DELIMITER='PIPE', ENCODING='UTF8');

-- For a first row of APPT-6001|North|0, this returns APPT-6001 and 0.
CREATE CONNECTION received AS FLATFILE(PATH='waits.psv', HEADER=OFF, DELIMITER='PIPE');
SELECT column_1, column_3 FROM received.FILE;

-- For a partner: only their private key opens partner_feed.zip.pgp, and the signature shows it is from you
CREATE CONNECTION partner AS FLATFILE(PATH='outbound/partner_feed.csv', COMPRESS=ON, ENCRYPT=ON,
    PGP_KEY='certs/partner_public.asc', SIGNING_KEY='certs/our_private.asc', SIGNING_PASSWORD='SECRET:pgp/our_key');

-- With a password: writes payroll.zip.pgp
CREATE CONNECTION secure_file AS FLATFILE(PATH='C:\Data\payroll.csv', COMPRESS=ON, ENCRYPT=ON, PASSWORD='SECRET:payroll/file_key');
INSERT INTO secure_file.FILE SELECT * FROM #payroll;
SELECT * FROM secure_file.FILE;

-- European locale with semicolon delimiter and custom date format
CREATE CONNECTION eu_data AS FLATFILE(PATH='C:\Data\german_sales.csv', DELIMITER='SEMICOLON', CULTURE='de-DE', DATE_FORMAT='dd.MM.yyyy');

-- Skip 3 title lines above the header, and 1 total line at the end
CREATE CONNECTION titled AS FLATFILE(PATH='C:\Data\big.csv', HEADER=ON, START_AT=3, END_AT=1);

-- Treat blank OR the word NULL as database null; write blanks for null on output
CREATE CONNECTION nullable_csv AS FLATFILE(PATH='C:\Data\source.csv', NULL_AS=['EMPTY','NULL']);
```

## Fixed-width layouts (`FORMAT = 'FIXED'`)

To read a fixed-width file, define a `TEMPLATE` table that specifies the width of each field; the engine
slices each line using the declared widths. `TEMPLATE` is mandatory when `FORMAT='FIXED'`, and the
engine raises an error if any column width cannot be determined.

Width resolution per column:

| Form | Physical slot width | Use when |
| :--- | :--- | :--- |
| `CHAR(N)` / `VARCHAR(N)` / `NVARCHAR(N)` | N characters | Character data — N is the exact field width |
| `INT(N)` / `BIGINT(N)` etc. | N+1 characters | Integer data — N significant digits; the extra slot holds the sign, giving the range −(10ⁿ−1) to (10ⁿ−1) |
| `INT(N,+)` | N characters | Positive-only integer — no sign slot is reserved, so the field is exactly N wide. Range 0 to (10ⁿ−1) |
| `INT(N,-)` | N+1 characters | Negative-only integer — the sign slot still holds the `-`. Range −(10ⁿ−1) to 0 |
| `/* @width: N */` | N characters (exact) | Any column where the type carries no natural length, or to override the type width |

```sql
-- 1. Define the layout
CREATE TABLE #EmpLayout (
    ID      INT          /* @width: 5 */,
    Name    VARCHAR(20),          -- width = 20 from VARCHAR length
    Dept    CHAR(3),              -- width = 3 from CHAR length
    Active  BIT          /* @width: 1 */
);

-- 2. Create the connection
CREATE CONNECTION fixed_emp AS FLATFILE('employees.dat', FORMAT='FIXED', TEMPLATE=#EmpLayout, HEADER=OFF, TRIM=ON);

-- 3. Query as normal
SELECT * FROM fixed_emp;
```

### Sign constraints

Mainframe and legacy fixed-width feeds often reserve no column for a sign because the field can
only ever be positive. Declaring `INT(N,+)` says so explicitly: the slot is exactly `N` characters
instead of `N+1`, and writing a negative value is an error rather than a silently truncated `-`.

```sql
CREATE TABLE #InvoiceLayout (
    InvoiceNo  INT(6,+),       -- 6 chars, positive only  (no sign slot)
    Adjustment INT(5,-),       -- 6 chars, negative only  (sign slot holds '-')
    Balance    INT(9),         -- 10 chars, either sign
    Customer   VARCHAR(30)
);
```

A value that breaks the constraint fails the row with a message naming the column and the declared
type. `SET SKIP_ERROR = ON` blanks the offending field instead, consistent with how width overflow
is handled.

> [!NOTE]
> `INT` without a precision parameter has no inherent length and raises a "Width not defined" error.
> Use `INT(N)`, `CHAR(N)`, `VARCHAR(N)`, or `/* @width: N */` for every column in a `FORMAT=FIXED` layout.

## Write behavior

| Statement | Existing file |
| :--- | :--- |
| `INSERT INTO <conn>.FILE SELECT …` | **Appends.** The new rows are added after the existing ones, in the order of the file's columns, and the header is not repeated. Running the script again adds the rows again. |
| `SELECT … INTO <conn>.FILE FROM …` | **Replaces.** The file holds only the query's rows and columns afterwards, whatever the old file contained. |

Both create the file when it does not exist. The whole result is staged beside the
target and published with one rename, so a reader never sees a half-written file. A `SELECT … INTO` whose
source fails leaves the existing file as it was. JSON follows the same
rules; see [JSON](json.md#write-behavior).

## Troubleshooting

- **Delimiter Escaping**: Set `DELIMITER` (e.g. `,`, `\t`, `|`) and `TEXT_QUALIFIER`.
- **Encoding Mismatch**: Set `ENCODING` (e.g. `UTF-8`, `ASCII`, `Windows-1252`).
- **File not found**: Reading a missing file, or a directory, fails with a catchable error; it never
  reads as zero rows. This applies to every file connector. Guard an optional input with
  `IF FILE_EXISTS('<path>') BEGIN … END`. `INSERT` and `SELECT … INTO` still create a missing
  destination; `UPDATE`, `DELETE` and `MERGE` against a missing file fail. A header-only file is a
  valid empty source and keeps its header columns (so does an empty file read through a template or
  an inline `HEADER` list). In a `SELECT` or `SELECT … INTO` that reads only files and temporary tables (by connection name or as
  `<conn>.FILE`), a column the source does not have fails whether or not the file has rows, and an
  output alias does not hide it (`INSERT … SELECT`, `UNION`, CTEs and subqueries in `FROM` check names
  only when a row is read);
  a zero-byte or header-less file with no rows has no columns at all. `TRUNCATE TABLE` keeps the
  header; `DELETE FILE` removes the file.
- **Option is not supported**: File connectors reject options they do not honor (for example a
  misspelt `HEADDER`), whether the option is written in `CREATE CONNECTION` or `ALTER CONNECTION`,
  carried over by `CREATE OR ALTER CONNECTION`, or supplied by a `SHARED:` catalog entry. The error
  lists the supported options.

## References

- [File Connectors](README.md)
- [Connectors](../README.md)
- [Transactional File Writes](transactional-writes.md)
- [Excel](excel.md) · [JSON](json.md) · [BULK INSERT](../../file-operations/bulk-insert.md)
