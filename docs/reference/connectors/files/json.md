# JSON

Document extraction with JSONPath addressing for nested data. When querying a `JSON` connection via
`SELECT`, the table name is `FILE`. Use `ROOT_PATH` to navigate to the array node to unpack as rows.

## Options

| Option | Description | Mandatory |
| :--- | :--- | :---: |
| `PATH` | Path to the file: absolute, or relative to the script's folder. An unsaved script resolves it against the working directory | Yes (structured) |
| `ROOT_PATH` | Dot path to the data array when reading (`$.data.orders` or `data.orders`). Writes through a `ROOT_PATH` connection are refused | No |
| `ENCODING` | Character encoding (default: `UTF8`) | No |
| `COMPRESS` | `ON`/`OFF` — store the file as a ZIP archive (one entry); `.zip` is added to the path if it does not end in `.zip` (default: `OFF`) | No |
| `ENCRYPT` | `ON`/`OFF`/`PASSWORD`/`KEYFILE`/`MACHINE`/`PORTAL` — encrypt on write and decrypt on read (default: `OFF`). Adds `.pgp` when `COMPRESS=OFF` or `.zip` when `COMPRESS=ON` | No |
| `PASSWORD` | Password for AES encryption/decryption (required for `ENCRYPT=ON`/`PASSWORD` when `KEYFILE` is not set) | Conditional |
| `ALGORITHM` | Key-derivation hash for password encryption: `SHA2_256`/`SHA256` (default) or `SHA2_512`/`SHA512` (`MD5` and `SHA1` are rejected) | No |
| `KEYFILE` | Path to SSH key file for key-pair encryption/decryption | Conditional |
| `PASSPHRASE` | Passphrase for an encrypted `KEYFILE` | Conditional |
| `TRANSACTIONAL` | `ON`/`OFF` — stage the complete output beside the target and publish with one replacement rename (default: `OFF`) | No |

> [!NOTE]
> **Write-time compression and encryption:** When both `COMPRESS=ON` and `ENCRYPT=ON` are set,
> writes always compress (ZIP) first and then encrypt; reads reverse the order (decrypt, then
> unzip). `PASSWORD`, `KEYFILE` (+ optional `PASSPHRASE`), `ENCRYPT=MACHINE`, and `ENCRYPT=PORTAL`
> are alternative key sources: set one. If several are set, `MACHINE` wins over `KEYFILE`,
> `KEYFILE` over `PASSWORD`, and a `PASSWORD` option replaces the `ENCRYPT=PORTAL` key. Enabling encryption without a key source fails closed.

## Authentication

JSON file operations use local file system permissions or storage connector credentials.

## Examples

```sql
-- Drill into a nested array
CREATE CONNECTION json_src AS JSON('C:\Data\orders.json', ROOT_PATH='$.data.orders');

-- Easy button: compress (ZIP) then encrypt on write, decrypt then unzip on read
CREATE CONNECTION json_secure AS JSON(PATH='C:\Data\events.json', COMPRESS=ON, ENCRYPT=ON, PASSWORD='SECRET:events/file_key');
INSERT INTO json_secure.FILE SELECT * FROM #events;
SELECT * FROM json_secure.FILE;
```

## Write behavior

| Statement | Existing file |
| :--- | :--- |
| `INSERT INTO <conn>.FILE SELECT …` | **Appends.** The new objects are added after the ones already in the array, so running the script again adds the rows again. |
| `SELECT … INTO <conn>.FILE FROM …` | **Replaces.** The file holds only the query's rows and columns afterwards, whatever the old file contained. |

Both create the file when it does not exist. `TRANSACTIONAL=ON` changes how the result is published, not
what it contains: the whole result is staged beside the target and published with one rename, so a reader
never sees a half-written file. It does not turn an `INSERT` into a replacement. A `SELECT … INTO` whose
source fails leaves the existing file as it was, with or without `TRANSACTIONAL`.

## Troubleshooting

- **Parse Error**: Ensure file is valid JSON (array of objects) or NDJSON (one JSON object per line).
- **Nested Schema**: Use `UNNEST` or JSON functions to flatten nested arrays.
- **Empty files**: JSON declares no schema, so `[]` has no columns and any named column fails (in a `SELECT` or `SELECT … INTO` that reads only files and temporary tables; see [FLATFILE troubleshooting](flatfile.md#troubleshooting)). Reading a missing file is an error.

## References

- [File Connectors](README.md)
- [Connectors](../README.md)
- [XML](xml.md)
- [Transactional File Writes](transactional-writes.md)
