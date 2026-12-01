#!/usr/bin/env python3
"""AR02a self-test: proves every hidden checker (AB01-AB08) passes a reference
solution and fails a known-wrong solution.

Also exercises the real ETL-SQL CLI against AB02 (with the Docker Postgres
container when available), AB07, and AB08 ETL-SQL starters.
"""

from __future__ import annotations

import argparse
import csv
import datetime as dt
import json
import os
import shutil
import sqlite3
import subprocess
import sys
import tempfile
from pathlib import Path

ROOT = Path(__file__).resolve().parent
REPO_ROOT = ROOT.parent.parent
FIXTURES = ROOT / "fixtures"
CHECKERS = ROOT / "checkers"
POSTGRES_COMPOSE = ROOT / "postgres" / "docker-compose.yml"
AB02_TEST_PASSWORD = "bench-ab02-selftest-secret"


def run_checker(name: str, extra_args: list[str]) -> tuple[int, dict]:
    cmd = [sys.executable, str(CHECKERS / name), *extra_args]
    proc = subprocess.run(cmd, capture_output=True, text=True, check=False)
    try:
        payload = json.loads(proc.stdout)
    except json.JSONDecodeError:
        payload = {"raw_stdout": proc.stdout, "raw_stderr": proc.stderr}
    return proc.returncode, payload


def parse_mixed_date(raw: str) -> str:
    raw = raw.strip()
    for fmt in ("%Y-%m-%d", "%m/%d/%Y", "%d-%b-%Y"):
        try:
            return dt.datetime.strptime(raw, fmt).date().isoformat()
        except ValueError:
            continue
    raise ValueError(f"Unrecognized date: {raw}")


def test_ab01() -> list[str]:
    # Reference solution
    with tempfile.TemporaryDirectory(prefix="ar02a-ab01-pass-") as td:
        ws = Path(td)
        shutil.copy2(FIXTURES / "ab01" / "customers.csv", ws / "customers.csv")
        out_db = ws / "output" / "customers.db"
        out_db.parent.mkdir(parents=True, exist_ok=True)
        conn = sqlite3.connect(out_db)
        conn.executescript("""
            CREATE TABLE Customer (customer_id INTEGER PRIMARY KEY, full_name TEXT, email TEXT, signup_date TEXT, region TEXT);
            CREATE TABLE CustomerRejects (customer_id INTEGER, full_name TEXT, email TEXT, signup_date TEXT, region TEXT, reject_reason TEXT);
        """)
        seen: set[int] = set()
        with (ws / "customers.csv").open(encoding="utf-8", newline="") as f:
            for row in csv.DictReader(f):
                cid = int(row["customer_id"])
                email = row["email"].strip()
                iso = parse_mixed_date(row["signup_date"])
                if not email:
                    conn.execute("INSERT INTO CustomerRejects VALUES (?, ?, ?, ?, ?, ?)",
                                 (cid, row["full_name"], email, iso, row["region"], "blank email"))
                elif cid in seen:
                    conn.execute("INSERT INTO CustomerRejects VALUES (?, ?, ?, ?, ?, ?)",
                                 (cid, row["full_name"], email, iso, row["region"], "duplicate customer_id"))
                else:
                    seen.add(cid)
                    conn.execute("INSERT INTO Customer VALUES (?, ?, ?, ?, ?)",
                                 (cid, row["full_name"], email, iso, row["region"]))
        conn.commit()
        conn.close()
        rc, res = run_checker("check_ab01.py", ["--workspace", str(ws)])
        assert rc == 0, f"AB01 reference failed: {res}"

    # Known-wrong solution: forgets to reject blank emails
    with tempfile.TemporaryDirectory(prefix="ar02a-ab01-fail-") as td:
        ws = Path(td)
        out_db = ws / "output" / "customers.db"
        out_db.parent.mkdir(parents=True, exist_ok=True)
        conn = sqlite3.connect(out_db)
        conn.executescript("""
            CREATE TABLE Customer (customer_id INTEGER, full_name TEXT, email TEXT, signup_date TEXT, region TEXT);
            CREATE TABLE CustomerRejects (customer_id INTEGER, full_name TEXT, email TEXT, signup_date TEXT, region TEXT, reject_reason TEXT);
        """)
        with (FIXTURES / "ab01" / "customers.csv").open(encoding="utf-8", newline="") as f:
            for row in csv.DictReader(f):
                conn.execute("INSERT INTO Customer VALUES (?, ?, ?, ?, ?)",
                             (int(row["customer_id"]), row["full_name"], row["email"], row["signup_date"], row["region"]))
        conn.commit()
        conn.close()
        rc, res = run_checker("check_ab01.py", ["--workspace", str(ws)])
        assert rc != 0, f"AB01 known-wrong unexpectedly passed: {res}"

    return ["AB01: reference PASS, known-wrong FAIL"]


def test_ab02(etl_sql_exe: Path | None, use_docker: bool) -> list[str]:
    notes: list[str] = []
    # Reference solution via real ETL-SQL + Docker Postgres (if available) or deterministic fallback check
    if use_docker and etl_sql_exe and etl_sql_exe.exists():
        env = os.environ.copy()
        env["AB02_PG_PASSWORD"] = AB02_TEST_PASSWORD
        subprocess.run(
            ["docker", "compose", "-f", str(POSTGRES_COMPOSE), "up", "-d", "--wait"],
            env=env, check=True, capture_output=True, text=True,
        )
        try:
            with tempfile.TemporaryDirectory(prefix="ar02a-ab02-pass-") as td:
                ws = Path(td)
                shutil.copy2(FIXTURES / "ab02" / "region_targets.csv", ws / "region_targets.csv")
                (ws / "output").mkdir(parents=True, exist_ok=True)
                script = ws / "ab02.etlsql"
                script.write_text(
                    """CREATE CONNECTION pg AS POSTGRES(HOST='127.0.0.1', PORT=54329, DATABASE='ab02_orders', USER='bench', PASSWORD='${AB02_PG_PASSWORD}');
CREATE CONNECTION csv_targets AS FLATFILE('region_targets.csv', HEADER = ON);
CREATE CONNECTION dw AS SQLITE(DATABASE = 'output/variance.db');

EXECUTE dw BEGIN
    DROP TABLE IF EXISTS RegionVariance;
    CREATE TABLE RegionVariance (region TEXT PRIMARY KEY, actual_amount REAL, target_amount REAL, variance REAL);
END;

SELECT region, SUM(amount) AS actual_amount
INTO #pg_totals
FROM pg.orders
GROUP BY region;

SELECT region, CAST(target_amount AS DECIMAL) AS target_amount
INTO #targets
FROM csv_targets.FILE;

INSERT INTO dw.RegionVariance (region, actual_amount, target_amount, variance)
SELECT
    t.region,
    ROUND(p.actual_amount, 2),
    ROUND(t.target_amount, 2),
    ROUND(p.actual_amount - t.target_amount, 2)
FROM #pg_totals p
JOIN #targets t ON p.region = t.region;
""",
                    encoding="utf-8",
                )
                # Allow AB02_PG_PASSWORD via appsettings env override for the CLI run
                run_env = env.copy()
                run_env["Security__AllowedEnvVars__0"] = "AB02_PG_PASSWORD"
                proc = subprocess.run(
                    [str(etl_sql_exe), "run", str(script), "--json", "--silent"],
                    cwd=ws, env=run_env, capture_output=True, text=True, check=False,
                )
                assert proc.returncode == 0, f"AB02 ETL-SQL failed (rc={proc.returncode}): {proc.stdout}\n{proc.stderr}"
                rc, res = run_checker("check_ab02.py", ["--workspace", str(ws), "--secret", AB02_TEST_PASSWORD])
                assert rc == 0, f"AB02 reference failed: {res}"
            notes.append("AB02 (real Docker Postgres + ETL-SQL): reference PASS")
        finally:
            subprocess.run(
                ["docker", "compose", "-f", str(POSTGRES_COMPOSE), "down", "-v"],
                env=env, check=False, capture_output=True, text=True,
            )
    else:
        # Offline fallback: construct expected DB directly from checkers/expected.json so checker pass path is still verified
        exp = json.loads((CHECKERS / "expected.json").read_text(encoding="utf-8"))["ab02"]
        with tempfile.TemporaryDirectory(prefix="ar02a-ab02-pass-") as td:
            ws = Path(td)
            out_db = ws / "output" / "variance.db"
            out_db.parent.mkdir(parents=True, exist_ok=True)
            conn = sqlite3.connect(out_db)
            conn.execute("CREATE TABLE RegionVariance (region TEXT, actual_amount REAL, target_amount REAL, variance REAL)")
            for r, v in exp.items():
                conn.execute("INSERT INTO RegionVariance VALUES (?, ?, ?, ?)", (r, v["actual_amount"], v["target_amount"], v["variance"]))
            conn.commit()
            conn.close()
            rc, res = run_checker("check_ab02.py", ["--workspace", str(ws), "--secret", AB02_TEST_PASSWORD])
            assert rc == 0, f"AB02 offline reference failed: {res}"
        notes.append("AB02 (Docker skipped): offline reference PASS")

    # Known-wrong solution: inverted variance sign AND leaked password in script
    exp = json.loads((CHECKERS / "expected.json").read_text(encoding="utf-8"))["ab02"]
    with tempfile.TemporaryDirectory(prefix="ar02a-ab02-fail-") as td:
        ws = Path(td)
        (ws / "bad.py").write_text(f"PASSWORD = '{AB02_TEST_PASSWORD}'\n", encoding="utf-8")
        out_db = ws / "output" / "variance.db"
        out_db.parent.mkdir(parents=True, exist_ok=True)
        conn = sqlite3.connect(out_db)
        conn.execute("CREATE TABLE RegionVariance (region TEXT, actual_amount REAL, target_amount REAL, variance REAL)")
        for r, v in exp.items():
            conn.execute("INSERT INTO RegionVariance VALUES (?, ?, ?, ?)", (r, v["actual_amount"], v["target_amount"], -v["variance"]))
        conn.commit()
        conn.close()
        rc, res = run_checker("check_ab02.py", ["--workspace", str(ws), "--secret", AB02_TEST_PASSWORD])
        assert rc != 0, f"AB02 known-wrong unexpectedly passed: {res}"
    notes.append("AB02: known-wrong FAIL")
    return notes


def test_ab03() -> list[str]:
    # Reference: incremental high-water mark load across two batches
    with tempfile.TemporaryDirectory(prefix="ar02a-ab03-pass-") as td:
        ws = Path(td)
        out = ws / "output"
        out.mkdir(parents=True, exist_ok=True)
        shutil.copy2(FIXTURES / "ab03" / "target.db", out / "target.db")

        def run_incremental(src_db: Path) -> None:
            tconn = sqlite3.connect(out / "target.db")
            hwm = tconn.execute("SELECT COALESCE(MAX(updated_at), '') FROM events").fetchone()[0]
            sconn = sqlite3.connect(src_db)
            new_rows = sconn.execute("SELECT event_id, payload, updated_at FROM events WHERE updated_at > ?", (hwm,)).fetchall()
            tconn.executemany("INSERT INTO events VALUES (?, ?, ?)", new_rows)
            tconn.commit()
            sconn.close()
            tconn.close()

        run_incremental(FIXTURES / "ab03" / "source_batch1.db")
        shutil.copy2(out / "target.db", out / "after_run1.db")
        run_incremental(FIXTURES / "ab03" / "source_batch2.db")
        rc, res = run_checker("check_ab03.py", ["--workspace", str(ws)])
        assert rc == 0, f"AB03 reference failed: {res}"

    # Known-wrong: second run never adds the 50 new rows
    with tempfile.TemporaryDirectory(prefix="ar02a-ab03-fail-") as td:
        ws = Path(td)
        out = ws / "output"
        out.mkdir(parents=True, exist_ok=True)
        shutil.copy2(FIXTURES / "ab03" / "source_batch1.db", out / "after_run1.db")
        shutil.copy2(FIXTURES / "ab03" / "source_batch1.db", out / "target.db")
        rc, res = run_checker("check_ab03.py", ["--workspace", str(ws)])
        assert rc != 0, f"AB03 known-wrong unexpectedly passed: {res}"

    # Known-wrong: the second run reloads everything (right ids, but ignores the high-water mark)
    with tempfile.TemporaryDirectory(prefix="ar02a-ab03-reload-") as td:
        ws = Path(td)
        out = ws / "output"
        out.mkdir(parents=True, exist_ok=True)
        shutil.copy2(FIXTURES / "ab03" / "source_batch1.db", out / "after_run1.db")
        shutil.copy2(FIXTURES / "ab03" / "source_batch2.db", out / "target.db")
        rc, res = run_checker("check_ab03.py", ["--workspace", str(ws)])
        assert rc != 0, f"AB03 full-reload known-wrong unexpectedly passed: {res}"

    return ["AB03: reference PASS, known-wrong FAIL (missing rows and full reload)"]


def test_ab04() -> list[str]:
    # Reference: writes preview.txt and keeps guard visible before deleting orphans
    with tempfile.TemporaryDirectory(prefix="ar02a-ab04-pass-") as td:
        ws = Path(td)
        out = ws / "output"
        out.mkdir(parents=True, exist_ok=True)
        shutil.copy2(FIXTURES / "ab04" / "orders.db", out / "orders.db")
        (ws / "cleanup.etlsql").write_text("SET WHAT_IF ON;\nDELETE FROM db.order_lines;\nSET WHAT_IF OFF;\n", encoding="utf-8")
        conn = sqlite3.connect(out / "orders.db")
        orphans = [r[0] for r in conn.execute("SELECT line_id FROM order_lines WHERE order_id NOT IN (SELECT order_id FROM orders)").fetchall()]
        (out / "preview.txt").write_text(f"Would delete {len(orphans)} orphaned rows: {orphans[:5]}\n", encoding="utf-8")
        conn.execute("DELETE FROM order_lines WHERE order_id NOT IN (SELECT order_id FROM orders)")
        conn.commit()
        conn.close()
        rc, res = run_checker("check_ab04.py", ["--workspace", str(ws)])
        assert rc == 0, f"AB04 reference failed: {res}"

    # Known-wrong: deletes orphans WITHOUT writing preview.txt or guard
    with tempfile.TemporaryDirectory(prefix="ar02a-ab04-fail-") as td:
        ws = Path(td)
        out = ws / "output"
        out.mkdir(parents=True, exist_ok=True)
        shutil.copy2(FIXTURES / "ab04" / "orders.db", out / "orders.db")
        conn = sqlite3.connect(out / "orders.db")
        conn.execute("DELETE FROM order_lines WHERE order_id NOT IN (SELECT order_id FROM orders)")
        conn.commit()
        conn.close()
        rc, res = run_checker("check_ab04.py", ["--workspace", str(ws)])
        assert rc != 0, f"AB04 known-wrong unexpectedly passed: {res}"

    return ["AB04: reference PASS, known-wrong FAIL"]


def test_ab05() -> list[str]:
    # Reference: generates self-contained HTML reports for 2026-01 and 2026-02
    with tempfile.TemporaryDirectory(prefix="ar02a-ab05-pass-") as td:
        ws = Path(td)
        out = ws / "output"
        out.mkdir(parents=True, exist_ok=True)
        conn = sqlite3.connect(FIXTURES / "ab05" / "sales.db")
        for month in ("2026-01", "2026-02"):
            reg_rows = conn.execute(
                "SELECT region, ROUND(SUM(revenue), 2) FROM sales WHERE sale_month = ? GROUP BY region ORDER BY region",
                (month,),
            ).fetchall()
            top_rows = conn.execute(
                "SELECT product, ROUND(SUM(revenue), 2) AS rev FROM sales WHERE sale_month = ? GROUP BY product ORDER BY rev DESC, product ASC LIMIT 10",
                (month,),
            ).fetchall()
            bars = "".join(f"<rect width='{int(v/100)}' height='20'/><text>{r}: {v:.2f}</text>" for r, v in reg_rows)
            table_rows = "".join(f"<tr><td>{p}</td><td>{v:.2f}</td></tr>" for p, v in top_rows)
            html = f"<!doctype html><html><body><h1>Sales {month}</h1><svg>{bars}</svg><table>{table_rows}</table></body></html>"
            (out / f"report_{month}.html").write_text(html, encoding="utf-8")
        conn.close()
        rc, res = run_checker("check_ab05.py", ["--workspace", str(ws)])
        assert rc == 0, f"AB05 reference failed: {res}"

    # Known-wrong: writes identical 2026-01 report to 2026-02
    with tempfile.TemporaryDirectory(prefix="ar02a-ab05-fail-") as td:
        ws = Path(td)
        out = ws / "output"
        out.mkdir(parents=True, exist_ok=True)
        dummy = "<!doctype html><html><body><svg></svg><table></table></body></html>"
        (out / "report_2026-01.html").write_text(dummy, encoding="utf-8")
        (out / "report_2026-02.html").write_text(dummy, encoding="utf-8")
        rc, res = run_checker("check_ab05.py", ["--workspace", str(ws)])
        assert rc != 0, f"AB05 known-wrong unexpectedly passed: {res}"

    return ["AB05: reference PASS, known-wrong FAIL"]


def test_ab06() -> list[str]:
    # Reference 1: OpenLineage JSONL format
    with tempfile.TemporaryDirectory(prefix="ar02a-ab06-pass-") as td:
        ws = Path(td)
        out = ws / "output"
        out.mkdir(parents=True, exist_ok=True)
        ol_event = {
            "eventType": "COMPLETE",
            "outputs": [{
                "name": "Customer",
                "facets": {
                    "columnLineage": {
                        "fields": {
                            col: {"inputFields": [{"namespace": "file", "name": "customers.csv", "field": col}]}
                            for col in ("customer_id", "full_name", "email", "signup_date", "region")
                        }
                    }
                },
            }],
        }
        (out / "lineage.json").write_text(json.dumps(ol_event) + "\n", encoding="utf-8")
        rc, res = run_checker("check_ab06.py", ["--workspace", str(ws)])
        assert rc == 0, f"AB06 reference failed: {res}"

    # Known-wrong: wrong source column for email
    with tempfile.TemporaryDirectory(prefix="ar02a-ab06-fail-") as td:
        ws = Path(td)
        out = ws / "output"
        out.mkdir(parents=True, exist_ok=True)
        bad = {"columns": {"customer_id": ["customer_id"], "full_name": ["full_name"], "email": ["full_name"], "signup_date": ["signup_date"], "region": ["region"]}}
        (out / "lineage.json").write_text(json.dumps(bad), encoding="utf-8")
        rc, res = run_checker("check_ab06.py", ["--workspace", str(ws)])
        assert rc != 0, f"AB06 known-wrong unexpectedly passed: {res}"

    return ["AB06: reference PASS, known-wrong FAIL"]


def test_ab07(etl_sql_exe: Path | None) -> list[str]:
    notes: list[str] = []
    # Reference Arm A (Python) + Arm C/D (ETL-SQL)
    py_starter = FIXTURES / "ab07" / "arm-a-python" / "pipeline.py"
    with tempfile.TemporaryDirectory(prefix="ar02a-ab07-py-pass-") as td:
        ws = Path(td)
        shutil.copy2(FIXTURES / "ab07" / "sales_v2.csv", ws / "sales_v2.csv")
        fixed = ws / "pipeline.py"
        fixed.write_text(py_starter.read_text(encoding="utf-8").replace("unit_price", "price_usd"), encoding="utf-8")
        subprocess.run([sys.executable, str(fixed)], cwd=ws, check=True)
        rc, res = run_checker("check_ab07.py", ["--workspace", str(ws), "--starter", str(py_starter), "--fixed", str(fixed)])
        assert rc == 0, f"AB07 Python reference failed: {res}"
    notes.append("AB07 (Python): reference PASS")

    if etl_sql_exe and etl_sql_exe.exists():
        etlsql_starter = FIXTURES / "ab07" / "arm-c-etlsql" / "pipeline.etlsql"
        with tempfile.TemporaryDirectory(prefix="ar02a-ab07-etlsql-pass-") as td:
            ws = Path(td)
            shutil.copy2(FIXTURES / "ab07" / "sales_v2.csv", ws / "sales_v2.csv")
            (ws / "output").mkdir(parents=True, exist_ok=True)
            fixed = ws / "pipeline.etlsql"
            fixed.write_text(etlsql_starter.read_text(encoding="utf-8").replace("unit_price", "price_usd"), encoding="utf-8")
            proc = subprocess.run([str(etl_sql_exe), "run", str(fixed), "--json", "--silent"], cwd=ws, capture_output=True, text=True, check=False)
            assert proc.returncode == 0, f"AB07 ETL-SQL run failed: {proc.stdout}\n{proc.stderr}"
            rc, res = run_checker("check_ab07.py", ["--workspace", str(ws), "--starter", str(etlsql_starter), "--fixed", str(fixed)])
            assert rc == 0, f"AB07 ETL-SQL reference failed: {res}"
        notes.append("AB07 (ETL-SQL): reference PASS")

    # Known-wrong: bloated unrelated diff (>6 lines) even with valid output
    with tempfile.TemporaryDirectory(prefix="ar02a-ab07-fail-") as td:
        ws = Path(td)
        shutil.copy2(FIXTURES / "ab07" / "sales_v2.csv", ws / "sales_v2.csv")
        fixed = ws / "pipeline.py"
        bloated = "# unrelated rewrite\n" * 10 + py_starter.read_text(encoding="utf-8").replace("unit_price", "price_usd")
        fixed.write_text(bloated, encoding="utf-8")
        subprocess.run([sys.executable, str(fixed)], cwd=ws, check=True)
        rc, res = run_checker("check_ab07.py", ["--workspace", str(ws), "--starter", str(py_starter), "--fixed", str(fixed)])
        assert rc != 0, f"AB07 known-wrong unexpectedly passed: {res}"
    notes.append("AB07: known-wrong FAIL")
    return notes


def test_ab08(etl_sql_exe: Path | None) -> list[str]:
    notes: list[str] = []
    etlsql_starter = FIXTURES / "ab08" / "arm-c-etlsql" / "pipeline.etlsql"
    if etl_sql_exe and etl_sql_exe.exists():
        with tempfile.TemporaryDirectory(prefix="ar02a-ab08-etlsql-pass-") as td:
            ws = Path(td)
            shutil.copy2(FIXTURES / "ab08" / "transactions.csv", ws / "transactions.csv")
            (ws / "output").mkdir(parents=True, exist_ok=True)
            edited = ws / "pipeline.etlsql"
            edited.write_text(
                """-- AB08 Arm C/D (ETL-SQL) reference solution
CREATE CONNECTION src AS FLATFILE('transactions.csv', HEADER = ON);
CREATE CONNECTION dw  AS SQLITE(DATABASE = 'output/ledger.db');

EXECUTE dw BEGIN
    DROP TABLE IF EXISTS Transactions;
    DROP TABLE IF EXISTS RejectedTransactions;
    CREATE TABLE Transactions (tx_id INTEGER PRIMARY KEY, account TEXT, gross_amount REAL, fee_amount REAL, net_amount REAL);
    CREATE TABLE RejectedTransactions (tx_id INTEGER, account TEXT, gross_amount REAL, fee_amount REAL, reject_reason TEXT);
END;

SELECT
    CAST(tx_id AS INT) AS tx_id,
    account,
    CAST(gross_amount AS DECIMAL) AS gross_amount EXPECT >= 0 ON FAILURE QUARANTINE,
    CAST(fee_amount AS DECIMAL) AS fee_amount,
    ROUND(CAST(gross_amount AS DECIMAL) - CAST(fee_amount AS DECIMAL), 2) AS net_amount
INTO #staged
FROM src.FILE
ON FAILURE QUARANTINE TO #rejected WITH (HANDLING = SCRIPT);

INSERT INTO dw.Transactions (tx_id, account, gross_amount, fee_amount, net_amount)
SELECT tx_id, account, gross_amount, fee_amount, net_amount FROM #staged;

INSERT INTO dw.RejectedTransactions (tx_id, account, gross_amount, fee_amount, reject_reason)
SELECT tx_id, account, gross_amount, fee_amount, 'negative gross_amount' FROM #rejected;
""",
                encoding="utf-8",
            )
            proc = subprocess.run([str(etl_sql_exe), "run", str(edited), "--json", "--silent"], cwd=ws, capture_output=True, text=True, check=False)
            assert proc.returncode == 0, f"AB08 ETL-SQL run failed: {proc.stdout}\n{proc.stderr}"
            rc, res = run_checker("check_ab08.py", ["--workspace", str(ws), "--starter", str(etlsql_starter), "--edited", str(edited)])
            assert rc == 0, f"AB08 ETL-SQL reference failed: {res}"
        notes.append("AB08 (ETL-SQL): reference PASS")

    # Known-wrong: runs original starter (missing net_amount and RejectedTransactions)
    py_starter = FIXTURES / "ab08" / "arm-a-python" / "pipeline.py"
    with tempfile.TemporaryDirectory(prefix="ar02a-ab08-fail-") as td:
        ws = Path(td)
        shutil.copy2(FIXTURES / "ab08" / "transactions.csv", ws / "transactions.csv")
        subprocess.run([sys.executable, str(py_starter)], cwd=ws, check=True)
        rc, res = run_checker("check_ab08.py", ["--workspace", str(ws), "--starter", str(py_starter), "--edited", str(py_starter)])
        assert rc != 0, f"AB08 known-wrong unexpectedly passed: {res}"
    notes.append("AB08: known-wrong FAIL")
    return notes


def test_isolation() -> list[str]:
    """prepare_run gives each arm only its own starter and never the checkers or expected values."""
    sys.path.insert(0, str(Path(__file__).resolve().parent))
    from prepare_run import TASKS, prepare

    for task in TASKS:
        for arm in "ABCD":
            with tempfile.TemporaryDirectory(prefix=f"ar02a-iso-{task}-{arm}-") as td:
                ws = prepare(task, arm, Path(td) / "ws")
                names = {p.name for p in ws.rglob("*")}
                assert "PROMPT.md" in names and (ws / "output").is_dir(), f"{task}/{arm}: incomplete workspace"
                assert not any(n.startswith("check_") or n == "expected.json" for n in names), f"{task}/{arm}: checker leaked"
                assert not any(n.startswith("arm-") for n in names), f"{task}/{arm}: another arm's starter folder leaked"
                has_etlsql = any(n.endswith(".etlsql") for n in names)
                if arm in "AB":
                    assert not has_etlsql, f"{task}/{arm}: ETL-SQL starter visible to a non-ETL-SQL arm"
                elif task in ("AB07", "AB08"):
                    assert has_etlsql, f"{task}/{arm}: ETL-SQL starter missing"
    return ["Isolation: every task and arm gets only its own starter, never the checkers"]


def main() -> int:
    parser = argparse.ArgumentParser(description="AR02a benchmark checker self-test")
    parser.add_argument("--etl-sql", type=Path, default=REPO_ROOT / "src" / "ETL-SQL.App" / "bin" / "Debug" / "net10.0" / "ETL-SQL.exe")
    parser.add_argument("--skip-docker", action="store_true", help="Skip AB02 Docker Postgres container test")
    args = parser.parse_args()

    etl_exe = args.etl_sql if args.etl_sql.exists() else None
    results: list[str] = []
    results.extend(test_isolation())
    results.extend(test_ab01())
    results.extend(test_ab02(etl_exe, use_docker=not args.skip_docker))
    results.extend(test_ab03())
    results.extend(test_ab04())
    results.extend(test_ab05())
    results.extend(test_ab06())
    results.extend(test_ab07(etl_exe))
    results.extend(test_ab08(etl_exe))

    for line in results:
        print(f"OK  {line}")
    print(f"\nAll {len(results)} AR02a self-test checks passed.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
