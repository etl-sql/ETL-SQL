# PARQUET

Apache Parquet columnar format. Ideal for high-throughput analytics and interoperability with Spark,
Hive, and data-lake systems — it compresses well and supports efficient columnar reads.

## Options

| Option | Description | Mandatory |
| :--- | :--- | :---: |
| `PATH` | Path to the file: absolute, or relative to the script's folder. An unsaved script resolves it against the working directory | Yes (structured) |
| `COMPRESSION` | Native Parquet column compression: `SNAPPY` (default), `GZIP`, `LZO`, `BROTLI`, `LZ4`, `ZSTD`, `UNCOMPRESSED` | No |
| `ENCRYPT` | `ON`/`OFF`/`PASSWORD`/`KEYFILE`/`MACHINE`/`PORTAL` — encrypt on write and decrypt on read (default: `OFF`). Adds `.pgp` to the path | No |
| `PASSWORD` | Password for AES encryption/decryption (required for `ENCRYPT=ON`/`PASSWORD` when `KEYFILE` is not set) | Conditional |
| `ALGORITHM` | Key-derivation hash for password encryption: `SHA2_256`/`SHA256` (default) or `SHA2_512`/`SHA512` (`MD5` and `SHA1` are rejected) | No |
| `KEYFILE` | Path to SSH key file for key-pair encryption/decryption | Conditional |
| `PASSPHRASE` | Passphrase for an encrypted `KEYFILE` | Conditional |
| `TRANSACTIONAL` | `ON`/`OFF` — accepted for older scripts. Every write is now staged beside the target and published with one rename, with or without it | No |

> [!NOTE]
> **Write-time compression and encryption:** Parquet uses format-native column compression
> (`COMPRESSION`, default `SNAPPY`) rather than the `COMPRESS` ZIP wrapper. When `ENCRYPT=ON` is
> set, Parquet writes the compressed `.parquet` file first and then encrypts it (appending `.pgp`);
> reads decrypt first and then decode Parquet. `PASSWORD`, `KEYFILE` (+ optional `PASSPHRASE`),
> `ENCRYPT=MACHINE`, and `ENCRYPT=PORTAL` are alternative key sources: set one. If several are set, `MACHINE` wins over `KEYFILE`,
> `KEYFILE` over `PASSWORD`, and a `PASSWORD` option replaces the `ENCRYPT=PORTAL` key. Enabling encryption
> without a key source fails closed.

## Authentication

Parquet file operations use local file system permissions or storage connector credentials.

## Examples

```sql
-- Write a Snappy-compressed Parquet file (default)
CREATE CONNECTION pq_out AS PARQUET(PATH='C:\Data\output.parquet');

-- Easy button: native ZSTD compression then encrypt on write, decrypt then read back
CREATE CONNECTION pq_archive AS PARQUET(PATH='C:\Archive\data.parquet', COMPRESSION=ZSTD, ENCRYPT=ON, PASSWORD='SECRET:archive/pq_key');
INSERT INTO pq_archive.FILE SELECT * FROM #events;
SELECT * FROM pq_archive.FILE;
```

## Supported Types

Reads normalize flat Parquet columns to engine-supported scalar types (`STRING`, `BINARY`, `BOOLEAN`, signed and unsigned integers, `FLOAT`/`DOUBLE`, `DECIMAL`, `DATE`, `TIME`, `TIMESTAMP`, and `UUID`) while preserving `NULL` values.

- **High-precision `DECIMAL`**: Values that fit losslessly within .NET 96-bit `decimal` range and 28-digit fractional scale are read with exact precision. Values outside that range or with non-zero fractional digits beyond scale 28 fail with an explicit error rather than truncating.
- **Integer columns on write**: a new file stores each integer column at the width the rows carry: `TINYINT` as an unsigned 8-bit, `SMALLINT` as a 16-bit, `INT` as a 32-bit and `BIGINT` as a 64-bit integer. So `CAST(x AS INT)` writes an `INT32` column. A column mixing widths is written at the widest of them; integers mixed with decimals are written as `DECIMAL`. Appending to an existing file keeps its schema, and a value outside a narrower integer column's range is an error, not a wrapped value.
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
