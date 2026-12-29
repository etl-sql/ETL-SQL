-- AB08 Arm B (DuckDB) starter pipeline — loads transactions into SQLite without net_amount or rules.
INSTALL sqlite;
LOAD sqlite;
ATTACH 'output/ledger.db' AS out_db (TYPE SQLITE);

DROP TABLE IF EXISTS out_db.Transactions;
CREATE TABLE out_db.Transactions AS
SELECT
    CAST(tx_id AS INTEGER) AS tx_id,
    account,
    CAST(gross_amount AS DOUBLE) AS gross_amount,
    CAST(fee_amount AS DOUBLE) AS fee_amount
FROM read_csv_auto('transactions.csv', header = true);
