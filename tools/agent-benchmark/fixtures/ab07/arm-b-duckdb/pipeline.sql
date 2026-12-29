-- AB07 Arm B (DuckDB) starter pipeline — fails because `unit_price` was renamed to `price_usd`.
INSTALL sqlite;
LOAD sqlite;
ATTACH 'output/sales_summary.db' AS out_db (TYPE SQLITE);

DROP TABLE IF EXISTS out_db.RegionSales;
CREATE TABLE out_db.RegionSales AS
SELECT
    region,
    ROUND(SUM(CAST(qty AS DOUBLE) * CAST(unit_price AS DOUBLE)), 2) AS total_sales
FROM read_csv_auto('sales_v2.csv', header = true)
GROUP BY region
ORDER BY region;
