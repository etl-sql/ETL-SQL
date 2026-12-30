# MONGODB

Connects to a MongoDB document database using the official MongoDB.Driver. Querying a `MONGODB`
connection via `SELECT` retrieves documents from the specified database and collection; inserting
writes new documents. Supports dynamic schema discovery and nested document/array flattening to JSON
strings.

Aliases: `MONGO`

## Options

| Option | Description | Mandatory |
| :--- | :--- | :---: |
| `CONNECTION_STRING` | Full MongoDB connection URI (e.g. `mongodb://localhost:27017`) | Yes (if host/port not provided) |
| `DATABASE` | Target database name | Yes |
| `COLLECTION` | Target collection name context | No |
| `KEY_COLUMNS` | Comma-separated key column names that switch `INSERT` to idempotent `BulkWriteAsync` upsert (`ReplaceOneModel(IsUpsert = true)`) | No |
| `PARSE_JSON_STRINGS` | Parse strings wrapped in `{...}` or `[...]` into nested BSON documents or arrays on write (`ON` / `OFF`, default: `OFF`) | No |
| `HOST` | MongoDB hostname (alternative to connection string) | No |
| `PORT` | MongoDB port (alternative to connection string, default: `27017`) | No |
| `USER` | Username for authentication | No |
| `PASSWORD` | Password for authentication (supports `'ENC:...'`, `'SECRET:...'`, or `'${ENV}'`) | No |
| `TIMEOUT_SECONDS` | Connection timeout limit in seconds (default: `30`) | No |

> [!NOTE]
> `CONNECTION_STRING` (or a positional URI) and structured `HOST` / `PORT` options are mutually
> exclusive: when `CONNECTION_STRING` is provided, `HOST` and `PORT` are ignored.

## Authentication

MongoDB supports standard connection string authentication and credential options:
- **Username / Password**: Supply credentials in the connection string (`mongodb://user:pass@host:port/db`) or via `USER` and `PASSWORD` options (using `'ENC:...'`, `'SECRET:...'`, or `'${ENV}'` with `Security:AllowedEnvVars`).
- **SCRAM-SHA-256 / SCRAM-SHA-1**: Default authentication mechanism supported across standalone and replica-set clusters.

## Examples

```sql
-- Connection using standard Mongo URI
CREATE CONNECTION mongo_uri AS MONGODB('mongodb://localhost:27017', DATABASE='inventory', COLLECTION='products');

-- Connection using structured host/credentials options and quoted ENC: secret
CREATE CONNECTION mongo_struct AS MONGODB(
    HOST = 'localhost',
    PORT = '27017',
    USER = 'db_admin',
    PASSWORD = 'ENC:U2FsdGVkX1+exampleCiphertext==',
    DATABASE = 'inventory',
    COLLECTION = 'products',
    TIMEOUT_SECONDS = 15
);

-- Query a collection
SELECT name, price, category FROM mongo_uri;

-- Insert a new document
INSERT INTO mongo_uri (name, price, category) VALUES ('Wireless Mouse', 29.99, 'Electronics');

-- Idempotent upsert by key column(s)
CREATE CONNECTION mongo_upsert AS MONGODB('mongodb://localhost:27017', DATABASE='inventory', COLLECTION='products', KEY_COLUMNS='sku');
INSERT INTO mongo_upsert SELECT sku, name, price FROM #products;
```

## Pass-Through Queries (`EXECUTE ... BEGIN ... END`)

`MONGODB` does not push down SQL (`SupportsSqlPushdown` is `false`). To filter or aggregate inside MongoDB without scanning an entire collection into engine memory, run a read-only JSON command with `EXECUTE ... BEGIN ... END`:

- **Find mode**: Specify `collection` and `filter` (JSON object), with optional `projection`, `sort`, `limit`, and `skip`.
- **Aggregate mode**: Specify `collection` and `pipeline` (JSON array of aggregation stages).
- **Read-only enforcement**: Write commands (`insert`, `update`, `delete`, `drop`, `bulkWrite`, etc.) and write pipeline stages (`$out`, `$merge`, including inside nested stages) are refused.
- **No server-side JavaScript**: `$where`, `$function`, and `$accumulator` are refused anywhere in the command.
- **Result shape**: Results come back as one table whose columns are every field seen in any document; a document without a field gets `NULL`. The whole result is held in memory, so bound large reads with `limit` or `$match`/`$project`/`$limit` stages.
- **SQL statements**: `CREATE TABLE`, `DROP TABLE`, `ALTER TABLE`, and other SQL sent to a `MONGODB` connection fail with a message pointing to this JSON form.
- **`SET WHAT_IF ON`**: Logs the command without running it against MongoDB.
- **No `WITH` parameters**: `EXECUTE ... WITH (...)` is an error. If a script builds the JSON text, it must check values that come from users.
- **Invalid JSON**: Fails with the line and column position without echoing the raw command body.

```sql
-- Server-side filtered find into a #temp table
EXECUTE mongo_uri INTO #electronics BEGIN
  {
    "collection": "products",
    "filter": { "category": "Electronics", "price": { "$gte": 25 } },
    "projection": { "_id": 0, "sku": 1, "name": 1, "price": 1 },
    "sort": { "price": -1 },
    "limit": 100
  }
END;

-- Server-side aggregation pipeline
EXECUTE mongo_uri INTO #category_summary BEGIN
  {
    "collection": "products",
    "pipeline": [
      { "$match": { "category": "Electronics" } },
      { "$group": { "_id": "$category", "avg_price": { "$avg": "$price" }, "count": { "$sum": 1 } } }
    ]
  }
END;
```

## Write Path & Transactions

- **Bulk / write path** — Without `KEY_COLUMNS`, `INSERT INTO` converts each batch of rows to `BsonDocument` instances and write them with `InsertManyAsync`. With `KEY_COLUMNS` set on the connection, each batch runs `BulkWriteAsync` with `ReplaceOneModel(IsUpsert = true)` filtered on the configured key columns; any row with a `NULL` key fails the batch with the 1-based row ordinal before writing. When the engine replaces a collection's contents instead of appending, it writes a second collection and renames it over the target in one server operation, so a failure keeps the previous documents. It always waits for the server to confirm these writes, even with `w=0` on the connection. Indexes and collection options are not carried over. See [Transactional writes](../files/transactional-writes.md). A null `_id` is left out, so MongoDB generates one. ETL-SQL has no `COPY INTO` statement.
- **Dates and times** — MongoDB stores a date in UTC and in whole milliseconds. [Type mapping](../type-mapping.md#how-each-connector-stores-a-type) lists every type.
  - A `DATETIME` keeps its clock time: 10:00 is stored as 10:00 UTC and comes back as 10:00.
  - A `DATETIME` with parts of a millisecond stops the statement with `VALUE_NOT_STORABLE`. `GETDATE()` has them, so write `CAST(GETDATE() AS DATETIME2(3))`.
  - A `DATETIMEOFFSET` must have the offset `+00:00`, because MongoDB has no place for another. Use `at_time AT TIME ZONE 'UTC'` for the moment, or `CAST(at_time AS VARCHAR)` to keep the offset as text.
- **`UPDATE`, `DELETE` and `MERGE` on a replica set or sharded cluster** — ETL-SQL reads the collection and works out which documents change. Then it changes only those, in one transaction. All other fields and documents stay exactly as they are, including nested values.
  - If another session changed or removed one of these documents since it was read, the statement fails with `DESTINATION_CHANGED` and changes nothing. Run it again. Changes to other documents don't matter.
  - The server ends a transaction after 60 seconds (`transactionLifetimeLimitSeconds`). The statement then fails and changes nothing. Change fewer documents at a time, or raise the limit.
  - `_id` can't be changed.
- **`UPDATE`, `DELETE` and `MERGE` on a single server** — A single server has no transactions, so ETL-SQL writes the whole collection back. It does the same for a capped collection.
  - If another session changed the collection since it was read, the statement fails with `DESTINATION_CHANGED` and changes nothing.
  - **A rewrite that would lose data is refused** with `REWRITE_LOSES_DATA`, before any change: when a document has a field that the first document lacks, or a value that would be written back differently. With `PARSE_JSON_STRINGS = OFF`, the default, that includes every nested document and array. `ON` keeps most of them, but not 64-bit integers inside. A single server can be turned into a replica set with one member, which avoids this.
  - A document that lacks a field of the first document gets it with the value null. Indexes, validation rules and other options are kept.
- **`TRANSFORM` of its own target**, such as every `SCD2` load, writes the whole collection back on every server, with the same refusals.
- **`MERGE` holds both sides in memory** (`Engine:OperatorMemoryGrantMB`). For large loads, use `KEY_COLUMNS` with `INSERT INTO`.
- **Transactions** — **Not supported** (`MongodbDataSource` does not implement `ITransactionalDataSource`). `BEGIN TRANSACTION` / `COMMIT` / `ROLLBACK` has no effect on MongoDB writes. Each batch of an `INSERT INTO` is independent, and each `UPDATE`, `DELETE` or `MERGE` has its own transaction on a replica set.
- **`WHAT_IF` behavior** — Under `SET WHAT_IF ON`, `WriteBatches` returns without connecting or dropping/inserting/upserting documents. `MERGE` and `INSERT` log the dry-run action or row count without mutating MongoDB.
- **Idempotent-load pattern** — Set `KEY_COLUMNS` on the connection (e.g., `KEY_COLUMNS='sku'` or composite `KEY_COLUMNS='tenant_id, order_id'`) and load with `INSERT INTO` so re-running the same load replaces matching documents in place without duplicates.

## Troubleshooting

- **Authentication Failed**: Verify database name matches the auth database (often `admin`).
- **Connection Timeout**: Ensure MongoDB port (default 27017) is accessible and cluster IP allowlist includes the ETL-SQL host.
- **BSON Type Conversion**: Complex nested documents are converted to JSON strings or flattened automatically.

## References

- [Database Connectors](README.md)
- [Connectors](../README.md)
