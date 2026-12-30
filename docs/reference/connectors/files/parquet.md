# PARQUET

Apache Parquet columnar format. Ideal for high-throughput analytics and interoperability with Spark,
Hive, and data-lake systems — it compresses well and supports efficient columnar reads.

## Options

| Option | Description | Mandatory |
| :--- | :--- | :---: |
| `PATH` | Path to the file: absolute, or relative to the script's folder. An unsaved script resolves it against the working directory | Yes (structured) |
| `COMPRESSION` | Native Parquet column compression: `SNAPPY` (default), `GZIP`, `LZO`, `BROTLI`, `LZ4`, `ZSTD`, `UNCOMPRESSED` | No |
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
> - **The name says what is in the file.** `ENCRYPT=ON` gives `data.parquet.pgp`. Parquet compresses its
>   content itself (`COMPRESSION`), before it is encrypted.
> - **Reading and adding rows** needs the password or the private key. With only a public key, `INSERT` into an
>   existing file fails and leaves the file as it was; `SELECT … INTO` replaces it.
> - **Old files stay readable.** A file from before 0.24 is found under its old name and read with the same
>   `PASSWORD` or `KEYFILE`. The next write makes a PGP file beside it.
> - **A PGP file without an integrity check is refused.** Only old PGP software writes such files.
>   `PGP_REQUIRE_INTEGRITY=OFF` reads one anyway, unless your organization forbids it.
> - `ENCRYPT=ON` without a key is an error, and so is an option that would have no effect.

## Authentication

Parquet file operations use local file system permissions or storage connector credentials.

## Examples

```sql
-- Write a Snappy-compressed Parquet file (default)
CREATE CONNECTION pq_out AS PARQUET(PATH='C:\Data\output.parquet');

-- ZSTD compression and encryption: writes data.parquet.pgp
CREATE CONNECTION pq_archive AS PARQUET(PATH='C:\Archive\data.parquet', COMPRESSION=ZSTD, ENCRYPT=ON, PASSWORD='SECRET:archive/pq_key');
INSERT INTO pq_archive.FILE SELECT * FROM #events;
SELECT * FROM pq_archive.FILE;
```

## Supported Types

Reads normalize flat Parquet columns to engine-supported scalar types (`STRING`, `BINARY`, `BOOLEAN`, signed and unsigned integers, `FLOAT`/`DOUBLE`, `DECIMAL`, `DATE`, `TIME`, `TIMESTAMP`, and `UUID`) while preserving `NULL` values.

- **High-precision `DECIMAL`**: Values that fit losslessly within .NET 96-bit `decimal` range and 28-digit fractional scale are read with exact precision. Values outside that range or with non-zero fractional digits beyond scale 28 fail with an explicit error rather than truncating.
- **Integer columns on write**: a new file stores each integer column at the width the rows carry: `TINYINT` as an unsigned 8-bit, `SMALLINT` as a 16-bit, `INT` as a 32-bit and `BIGINT` as a 64-bit integer. So `CAST(x AS INT)` writes an `INT32` column. A column mixing widths is written at the widest of them; integers mixed with decimals are written as `DECIMAL`. Appending to an existing file keeps its schema, and a value outside a narrower integer column's range is an error, not a wrapped value.
- **`DECIMAL` on write**: a new file stores 38 digits. 18 of them are after the point, or more if the column's type or its first rows need them. A number that doesn't fit stops the statement. Use `CAST(x AS DECIMAL(38,18))` to round it.
- **Other types on write**: `VARBINARY` is stored as bytes. `TIME`, `DATETIMEOFFSET` and `UNIQUEIDENTIFIER` are stored as text. [Type mapping](../type-mapping.md#how-each-connector-stores-a-type) lists every type.
- **Unsupported Parquet types**: `INTERVAL` columns and nested or repeated columns (`LIST`, `MAP`, `STRUCT`) fail with an explicit error on read.

## Troubleshooting

- **Type Mismatch**: Ensure column data types match Parquet schema types.
- **Compression Unsupported**: Supported codecs include SNAPPY, GZIP, ZSTD, and UNCOMPRESSED.
- **Empty files**: A zero-row Parquet file is a valid empty source and keeps the schema in its metadata; a column it does not have fails (in a `SELECT` or `SELECT … INTO` that reads only files and temporary tables; see [FLATFILE troubleshooting](flatfile.md#troubleshooting)). `TRUNCATE TABLE` rewrites the file with the same schema and no rows; if the schema cannot be read (a corrupt or non-Parquet file), it fails and leaves the file as it was. `DELETE FILE` removes it. Reading a missing file is an error (see [FLATFILE troubleshooting](flatfile.md#troubleshooting)).

## References

- [File Connectors](README.md)
- [Connectors](../README.md)
- [Avro](avro.md)
- [Transactional File Writes](transactional-writes.md)
