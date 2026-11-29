# Join SQLite and CSV data with explicit staging

This is the staged alternative to the [direct SQLite and CSV join](../../../README.md#join-a-csv-to-database-rows).
It uses the same `orders.db` database with an `orders` table and
`customer_regions.csv` with `customer_id` and `region` columns.

```sql
CREATE CONNECTION sales AS SQLITE(DATABASE = 'orders.db');
CREATE CONNECTION regions AS FLATFILE(PATH = 'customer_regions.csv', HEADER = ON);

SELECT customer_id, total INTO #orders FROM sales.orders;
SELECT CAST(customer_id AS INT) AS customer_id, region
INTO #regions
FROM regions.FILE;

SELECT o.customer_id, r.region, o.total
FROM #orders AS o
LEFT JOIN #regions AS r ON o.customer_id = r.customer_id
ORDER BY o.customer_id;
```

`#orders` and `#regions` are named temporary tables managed by Octocolee.
Later statements in the same script can inspect or reuse them. The staging
query converts the CSV customer ID to an integer explicitly. The final join
keeps orders that have no matching region and returns SQL `NULL` for that column.
