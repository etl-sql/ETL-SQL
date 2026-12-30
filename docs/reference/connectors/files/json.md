# JSON

Document extraction with JSONPath addressing for nested data. When querying a `JSON` connection via
`SELECT`, the table name is `FILE`. Use `ROOT_PATH` to navigate to the array node to unpack as rows.

For an array of JSON objects, each batch includes the top-level fields seen so far. A row that omits one of these fields returns `NULL` for it. Nested objects and arrays stay in their own columns.

## Options

| Option | Description | Mandatory |
| :--- | :--- | :---: |
| `PATH` | Path to the file: absolute, or relative to the script's folder. An unsaved script resolves it against the working directory | Yes (structured) |
| `ROOT_PATH` | Dot path to the data array when reading (`$.data.orders` or `data.orders`). Writes through a `ROOT_PATH` connection are refused | No |
| `ENCODING` | Character encoding (default: `UTF8`) | No |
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
> - **The name says what is in the file.** `COMPRESS=ON` gives `events.zip` with `events.json` inside,
>   `ENCRYPT=ON` gives `events.json.pgp`, and both give `events.zip.pgp`: compressed first, then encrypted. In `PATH`, use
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

## Authentication

JSON file operations use local file system permissions or storage connector credentials.

## Examples

```sql
-- Drill into a nested array
CREATE CONNECTION json_src AS JSON('C:\Data\orders.json', ROOT_PATH='$.data.orders');

-- Compress and encrypt: writes events.zip.pgp
CREATE CONNECTION json_secure AS JSON(PATH='C:\Data\events.json', COMPRESS=ON, ENCRYPT=ON, PASSWORD='SECRET:events/file_key');
INSERT INTO json_secure.FILE SELECT * FROM #events;
SELECT * FROM json_secure.FILE;
```

## Write behavior

| Statement | Existing file |
| :--- | :--- |
| `INSERT INTO <conn>.FILE SELECT …` | **Appends.** The new objects are added after the ones already in the array, so running the script again adds the rows again. |
| `SELECT … INTO <conn>.FILE FROM …` | **Replaces.** The file holds only the query's rows and columns afterwards, whatever the old file contained. |

Both create the file when it does not exist. The whole result is staged beside the
target and published with one rename, so a reader never sees a half-written file. A `SELECT … INTO` whose
source fails leaves the existing file as it was.

## Types

Numbers and `BIT` are JSON numbers, `true` and `false`. Dates are ISO text and `VARBINARY` is base64. [Type mapping](../type-mapping.md#how-each-connector-stores-a-type) lists every type.

## Troubleshooting

- **JSON Lines** — Read one object per line without `ROOT_PATH`. Use a `.json` file or enable the exact extension before creating the connection with `SET ALLOW_FILE_TYPE_ACCESS = '.ndjson';` or `SET ALLOW_FILE_TYPE_ACCESS = '.jsonl';`. Both extensions stay disabled by default.
- **Parse Error**: Ensure file is valid JSON (array of objects) or NDJSON (one JSON object per line).
- **Nested Schema**: Use `UNNEST` or JSON functions to flatten nested arrays.
- **Empty files**: JSON declares no schema, so `[]` has no columns and any named column fails (in a `SELECT` or `SELECT … INTO` that reads only files and temporary tables; see [FLATFILE troubleshooting](flatfile.md#troubleshooting)). Reading a missing file is an error.

## References

- [File Connectors](README.md)
- [Connectors](../README.md)
- [XML](xml.md)
- [Transactional File Writes](transactional-writes.md)
