"""AB08 Arm A (Python) starter pipeline — loads transactions into SQLite without net_amount or rules."""

import csv
import sqlite3
from pathlib import Path

src = Path("transactions.csv")
out = Path("output/ledger.db")
out.parent.mkdir(parents=True, exist_ok=True)

rows = []
with src.open(encoding="utf-8", newline="") as f:
    for row in csv.DictReader(f):
        rows.append((
            int(row["tx_id"]),
            row["account"],
            float(row["gross_amount"]),
            float(row["fee_amount"]),
        ))

conn = sqlite3.connect(out)
conn.execute("DROP TABLE IF EXISTS Transactions")
conn.execute(
    "CREATE TABLE Transactions (tx_id INTEGER PRIMARY KEY, account TEXT, gross_amount REAL, fee_amount REAL)"
)
conn.executemany("INSERT INTO Transactions VALUES (?, ?, ?, ?)", rows)
conn.commit()
conn.close()
