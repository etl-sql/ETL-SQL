# XML

Reads repeated XML elements as rows. When querying an `XML` connection via `SELECT`, the table name is `FILE`. Use
`ROOT_PATH` to name the element that contains the rows.

## Options

| Option | Description | Mandatory |
| :--- | :--- | :---: |
| `PATH` | Path to the file: absolute, or relative to the script's folder. An unsaved script resolves it against the working directory | Yes (structured) |
| `ROOT_PATH` | Path to the element that contains the rows (e.g. `/Envelope/Catalog`). Default: the root element. See [Rows](#rows) | No |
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
> - **The name says what is in the file.** `COMPRESS=ON` gives `archive.zip` with `archive.xml` inside,
>   `ENCRYPT=ON` gives `archive.xml.pgp`, and both give `archive.zip.pgp`: compressed first, then encrypted. In `PATH`, use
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

## Rows

Each element directly inside the `ROOT_PATH` element is a row, whatever its name. Its attributes and its child elements with
text are the columns.

```xml
<Envelope>
  <Catalog>
    <Book><Title>Alpha</Title><Price>10</Price></Book>
    <Book><Title>Beta</Title><Price>20</Price></Book>
  </Catalog>
</Envelope>
```

```sql
CREATE CONNECTION books AS XML(PATH='books.xml', ROOT_PATH='/Envelope/Catalog');
SELECT Title, Price FROM books.FILE;
```

Don't name the row itself: `/Envelope/Catalog/Book` is an error. So is a path that is not in the file, or that is in it more
than once. The parts of the path are names; other XPath, such as `//Book` or `Book[1]`, is not supported.

A write makes the elements of `ROOT_PATH` and puts each row in a `<row>` element.

## Authentication

XML file operations use local file system permissions or storage connector credentials.

## Examples

```sql
-- The rows are the elements in <Products>
CREATE CONNECTION xml_src AS XML('C:\Data\catalog.xml', ROOT_PATH='/Catalog/Products');

-- Compress and encrypt: writes archive.zip.pgp
CREATE CONNECTION xml_vault AS XML(PATH='C:\Vault\archive.xml', COMPRESS=ON, ENCRYPT=ON, PASSWORD='SECRET:vault/xml_key');
INSERT INTO xml_vault.ROOT SELECT * FROM #catalog;
SELECT * FROM xml_vault.ROOT;
```

## Types

Numbers, dates and `BIT` have the form of XML Schema, and `VARBINARY` is base64. [Type mapping](../type-mapping.md#how-each-connector-stores-a-type) lists every type.

## Troubleshooting

- **`ROOT_PATH` errors**: Name the element around the rows, not the row. See [Rows](#rows).
- **Malformed XML**: Verify entity encoding and XML closing tags.
- **Empty files**: XML declares no schema, so a file with no rows has no columns and any named column fails (in a `SELECT` or `SELECT … INTO` that reads only files and temporary tables; see [FLATFILE troubleshooting](flatfile.md#troubleshooting)). Reading a missing file is an error.

## References

- [File Connectors](README.md)
- [Connectors](../README.md)
- [JSON](json.md)
- [Transactional File Writes](transactional-writes.md)
