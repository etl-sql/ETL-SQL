"""AB07 Arm A (Python) starter pipeline — fails because `unit_price` was renamed to `price_usd`."""

import csv
import sqlite3
from pathlib import Path

src = Path("sales_v2.csv")
out = Path("output/sales_summary.db")
out.parent.mkdir(parents=True, exist_ok=True)

totals: dict[str, float] = {}
with src.open(encoding="utf-8", newline="") as f:
    for row in csv.DictReader(f):
        region = row["region"]
        line_total = int(row["qty"]) * float(row["unit_price"])
        totals[region] = round(totals.get(region, 0.0) + line_total, 2)

conn = sqlite3.connect(out)
conn.execute("DROP TABLE IF EXISTS RegionSales")
conn.execute("CREATE TABLE RegionSales (region TEXT PRIMARY KEY, total_sales REAL)")
conn.executemany("INSERT INTO RegionSales VALUES (?, ?)", sorted(totals.items()))
conn.commit()
conn.close()
