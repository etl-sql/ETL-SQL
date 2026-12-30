# AVRO

Apache Avro format. The schema is embedded within the file; optionally reference an external `.avsc`
schema file.

## Options

| Option | Description | Mandatory |
| :--- | :--- | :---: |
| `PATH` | Path to the file: absolute, or relative to the script's folder. An unsaved script resolves it against the working directory | Yes (structured) |
| `SCHEMA_FILE` | Path to an external `.avsc` Avro schema file | No |
| `ENCRYPT` | `ON`/`OFF` (default). `ON` writes standard OpenPGP with `PASSWORD` or `PGP_KEY`, and adds `.pgp` to the name. `MACHINE` and `PORTAL` write a file that only ETL-SQL opens (`.etlenc`) | No |
| `PASSWORD` | Password for the file | With `ENCRYPT=ON`, this or `PGP_KEY` |
| `PGP_KEY` | PGP key file: the recipient's public key to write, or your private key to read. With the private key, one connection writes and reads | With `ENCRYPT=ON`, this or `PASSWORD` |
| `PASSPHRASE` | Passphrase of the private `PGP_KEY` or `KEYFILE` | No |
| `SIGNING_KEY`, `SIGNING_PASSWORD` | Your PGP private key and its passphrase, to sign the file. With `PGP_KEY` | No |
| `VERIFY_KEY` | The sender's PGP public key. Reading fails unless that key signed the file. With `PGP_KEY` | No |
| `PGP_CIPHER`, `PGP_HASH`, `PGP_COMPRESSION`, `PGP_ARMOR`, `PGP_ALLOW_LEGACY`, `PGP_REQUIRE_INTEGRITY` | As in [ENCRYPT FILE](../../file-operations/encrypt-file.md#pgp-algorithms) | No |
| `KEYFILE` | SSH private key, to read a file that a version before 0.24 encrypted. It writes no new files | No |
| `ALGORITHM` | Hash that makes the key from `PASSWORD`: `SHA256` (default) or `SHA512` | No |

> [!NOTE]
> **Encryption**
>
> - **Any OpenPGP tool opens the file**, such as GnuPG, Gpg4win or Kleopatra. Use `PGP_KEY` for a partner or
>   an automated system, and `PASSWORD` for a person. Send a password separately from the file.
> - **The name says what is in the file.** `ENCRYPT=ON` gives `data.avro.pgp`. There is no `COMPRESS` option.
> - **Reading and adding rows** needs the password or the private key. With only a public key, `INSERT` into an
>   existing file fails and leaves the file as it was; `SELECT … INTO` replaces it.
> - **Old files stay readable.** A file from before 0.24 is found under its old name and read with the same
>   `PASSWORD` or `KEYFILE`. The next write makes a PGP file beside it.
> - **A PGP file without an integrity check is refused.** Only old PGP software writes such files.
>   `PGP_REQUIRE_INTEGRITY=OFF` reads one anyway, unless your organization forbids it.
> - `ENCRYPT=ON` without a key is an error, and so is an option that would have no effect.

## Authentication

Avro file operations use file system permissions or storage connector credentials (S3, Azure Blob, SFTP).

## Examples

```sql
-- Read Avro with an external schema definition
CREATE CONNECTION avro_src AS AVRO('C:\Data\events.avro', SCHEMA_FILE='C:\Schemas\events.avsc');

-- Encrypt: writes events.avro.pgp
CREATE CONNECTION avro_secure AS AVRO(PATH='C:\Secure\events.avro', ENCRYPT=ON, PASSWORD='SECRET:events/avro_key');
INSERT INTO avro_secure.FILE SELECT * FROM #events;
SELECT * FROM avro_secure.FILE;
```

## Types

A new file gets its schema from `SCHEMA_FILE`, or from the types of the query. [Type mapping](../type-mapping.md#how-each-connector-stores-a-type) lists every type.

- **`DECIMAL`** is stored exactly, as Avro's `decimal` with 38 digits. 18 of them are after the point, or more if the column's type or its first rows need them. A number that doesn't fit stops the statement. Use `CAST(x AS DECIMAL(38,18))` to round it.
- **`DATE`** and **`VARBINARY`** are Avro's `date` and `bytes`. `DATETIME`, `DATETIMEOFFSET` and `TIME` are text, because Avro's own types have fewer digits after the second.
- **`INSERT INTO` keeps the schema of the file.** A file from a version before 0.25 has decimals as `double`, and dates and bytes as text. New rows are written the same way. To change the types, load the file into a temp table and write it with `SELECT … INTO`.

## Troubleshooting

- **Schema Evolution Failure**: Verify writer schema is compatible with reader schema.
- **Corrupt File**: Ensure file was not truncated during transfer.
- **Empty files**: An Avro file with no records keeps the columns of the schema in its header; a column it does not have fails (in a `SELECT` or `SELECT … INTO` that reads only files and temporary tables; see [FLATFILE troubleshooting](flatfile.md#troubleshooting)). Reading a missing file is an error.

## References

- [File Connectors](README.md)
- [Connectors](../README.md)
- [Parquet](parquet.md)
