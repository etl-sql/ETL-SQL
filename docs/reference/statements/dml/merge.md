# MERGE

Atomic, multi-action upsert statement. Evaluates source records against a target table using matching keys, conditionally updating existing rows, inserting new rows, and optionally deleting target rows that no longer exist in the incoming source dataset.

---

## Syntax

```sql
MERGE INTO <target_table> AS tgt
USING <source_table_or_subquery> AS src 
  ON <join_conditions...>
WHEN MATCHED [AND <update_filter_predicate>] THEN
  UPDATE SET tgt.col1 = src.col1, tgt.col2 = src.col2, ...
WHEN NOT MATCHED THEN
  INSERT (col1, col2, ...) VALUES (src.col1, src.col2, ...)
[WHEN NOT MATCHED BY SOURCE [AND <delete_filter_predicate>] THEN
  DELETE]
[OUTPUT <$action | INSERTED.column | DELETED.column> [AS alias], ... [INTO <audit_table>]];
```

A table without an alias has its own name, as in `MERGE INTO #a USING #b ON #a.id = #b.id`. The target and the source must have
different names. If they have the same one, as in `MERGE INTO db1.orders USING db2.orders`, give each an alias.

---

## Clauses & Supported Actions

| Clause | Trigger Condition | Action | Typical Use |
| :--- | :--- | :--- | :--- |
| `WHEN MATCHED` | Record exists in both source and target on `ON` key | `UPDATE SET ...` | Synchronize modified attributes |
| `WHEN NOT MATCHED` | Record exists in source but not in target | `INSERT (...) VALUES (...)` | Ingest new entities |
| `WHEN NOT MATCHED BY SOURCE` | Record exists in target but omitted from source | `DELETE` | Full table synchronization / prune stale records |

### Several source rows for one target row

`MERGE` matches every source row against the target as it was before the statement. If two source rows would update or delete the same target row, the statement fails and the target does not change. Keep one source row for each key:

```sql
MERGE INTO #stock AS tgt
USING (
    SELECT * FROM #incoming_stock
    QUALIFY ROW_NUMBER() OVER (PARTITION BY sku ORDER BY received_at DESC) = 1
) AS src
  ON tgt.sku = src.sku
WHEN MATCHED THEN
  UPDATE SET tgt.quantity = src.quantity;
```

### See what each row did with `OUTPUT`

`OUTPUT` gives one row for each target row that `MERGE` changed. Without `INTO`, those rows are the result of the statement.

| `$action` | `DELETED.column` (old value) | `INSERTED.column` (new value) |
| :--- | :--- | :--- |
| `INSERT` | `NULL` | the inserted value |
| `UPDATE` | the value before | the value after |
| `DELETE` | the deleted value | `NULL` |

A deleted row has its key only in `DELETED`. Use `COALESCE(INSERTED.id, DELETED.id)` to get the key of every row. `INSERTED.*`
and `DELETED.*` give all columns of that side.

- **Rows that are not changed are not listed.** `WHEN MATCHED AND src.name <> tgt.name` lists only rows with a new name, so a
  second run with the same source lists none. Without that condition, each run lists an `UPDATE` for every matching row, even
  if its values stay the same.
- **`$action` says what the `MERGE` decided, not what was written.** When the engine runs the `MERGE` on a table in a
  database, it writes the whole table back if the table has no usable primary key, and `OUTPUT` still lists only the changed rows.
- **Create the `INTO` table first.** If no row changes, `OUTPUT` writes nothing.
- **`SET WHAT_IF ON` gives no `OUTPUT` rows**, because nothing changes.

`OUTPUT` works when the engine runs the `MERGE`. That is the case for `#temp` tables, and for a database table with a source
outside that database, such as a `#temp` table. SQL Server runs the `MERGE` itself when the target and the source use the same
connection. `OUTPUT` is then refused before anything changes; load the source into a `#temp` table first.

---

## Examples

### 1. Basic In-Memory Staging Upsert

```sql
MERGE INTO dbo.Inventory AS tgt
USING #incoming_stock AS src 
  ON tgt.sku = src.sku
WHEN MATCHED AND src.quantity <> tgt.quantity THEN
  UPDATE SET tgt.quantity = src.quantity, tgt.last_restocked = GETDATE()
WHEN NOT MATCHED THEN
  INSERT (sku, quantity, last_restocked) 
  VALUES (src.sku, src.quantity, GETDATE());

PRINT 'Updated inventory rows: ' + CAST(@@ROWCOUNT AS VARCHAR);
```

### 2. Production SCD Pipeline with WHAT_IF & Error Boundary

Sync customer records from an external Postgres database into an MSSQL analytics warehouse, protecting against erroneous batch deletions:

```sql
CREATE CONNECTION pg AS POSTGRES(HOST='crm.internal', DATABASE='customers', USER='svc_etl', PASSWORD='SECRET:pg_crm_password');
CREATE CONNECTION dw AS MSSQL(SERVER='dw.internal', DATABASE='analytics');

BEGIN TRY
    -- 1. Extract and cleanse into staging
    SELECT 
        id AS customer_id,
        LOWER(TRIM(email)) AS email,
        TRIM(name) AS customer_name,
        account_tier,
        updated_at
    INTO #staging_customers
    FROM pg.users
    WHERE is_test_account = 0;

    -- 2. Optional: Validate delta impacts safely in simulation mode
    SET WHAT_IF ON;
    MERGE INTO dw.dbo.DimCustomers AS T
    USING #staging_customers AS S ON T.CustomerId = S.customer_id
    WHEN MATCHED AND S.updated_at > T.UpdatedAt THEN
        UPDATE SET T.Email = S.email, T.CustomerName = S.customer_name, T.AccountTier = S.account_tier, T.UpdatedAt = S.updated_at
    WHEN NOT MATCHED THEN
        INSERT (CustomerId, Email, CustomerName, AccountTier, UpdatedAt)
        VALUES (S.customer_id, S.email, S.customer_name, S.account_tier, S.updated_at);
    SET WHAT_IF OFF;

    -- 3. Execute atomic upsert in live transaction
    BEGIN TRANSACTION;
        MERGE INTO dw.dbo.DimCustomers AS T
        USING #staging_customers AS S ON T.CustomerId = S.customer_id
        WHEN MATCHED AND S.updated_at > T.UpdatedAt THEN
            UPDATE SET T.Email = S.email, T.CustomerName = S.customer_name, T.AccountTier = S.account_tier, T.UpdatedAt = S.updated_at
        WHEN NOT MATCHED THEN
            INSERT (CustomerId, Email, CustomerName, AccountTier, UpdatedAt)
            VALUES (S.customer_id, S.email, S.customer_name, S.account_tier, S.updated_at);
    COMMIT;

    PRINT 'Customer synchronization complete.';
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK;
    PRINT 'MERGE transaction rolled back due to error: ' + ERROR_MESSAGE();
    THROW;
END CATCH
```

### 3. Log Each Action With the Old and New Values

```sql
CREATE TABLE #customers (id INT, name VARCHAR);
INSERT INTO #customers VALUES (1, 'Ann'), (2, 'Bob'), (3, 'Cleo');
CREATE TABLE #incoming (id INT, name VARCHAR);
INSERT INTO #incoming VALUES (1, 'Anna'), (2, 'Bob'), (4, 'Dan');
CREATE TABLE #changes (action VARCHAR, id INT, old_name VARCHAR, new_name VARCHAR);

MERGE INTO #customers AS tgt
USING #incoming AS src
  ON tgt.id = src.id
WHEN MATCHED AND src.name <> tgt.name THEN
  UPDATE SET tgt.name = src.name
WHEN NOT MATCHED THEN
  INSERT (id, name) VALUES (src.id, src.name)
WHEN NOT MATCHED BY SOURCE THEN
  DELETE
OUTPUT $action AS action, COALESCE(INSERTED.id, DELETED.id) AS id,
       DELETED.name AS old_name, INSERTED.name AS new_name
INTO #changes;

SELECT action, id, old_name, new_name FROM #changes ORDER BY id;
```

| action | id | old_name | new_name |
| :--- | :--- | :--- | :--- |
| UPDATE | 1 | Ann | Anna |
| DELETE | 3 | Cleo | NULL |
| INSERT | 4 | NULL | Dan |

Bob (`id` 2) did not change, so there is no row for this customer. Running the same `MERGE` again adds no rows.

---

## Security & Best Practices

- **Atomic Staging Pattern**: Always stage remote data in `#temp` memory before executing a `MERGE` across database boundaries.
- **Destructive Operation Guards**: Always validate queries containing `WHEN NOT MATCHED BY SOURCE THEN DELETE` with `SET WHAT_IF ON` before promoting to unattended production schedules.

---

## References & Related Recipes

- [DML Statements Reference](README.md)
- [INSERT](insert.md) · [UPDATE](update.md) · [DELETE](delete.md)
- [Transaction Control](../session-control/transaction.md)
- [ETL Cookbook: SCD Type 2](../../../cookbooks/etl/scd-type-2.md)
- [ETL Cookbook: Cross-Platform Reconciliation](../../../cookbooks/etl/cross-platform-reconciliation.md)
- [ETL Cookbook: Incremental Load With High-Water Mark](../../../cookbooks/etl/incremental-load-with-high-water-mark.md)
- [Syntax Index](../../../syntax-index.md)
