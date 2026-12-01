#!/usr/bin/env python3
"""Hidden checker for AB08 — Maintenance edit (add net_amount + reject negative gross_amount)."""

from __future__ import annotations

import difflib
from pathlib import Path
from common import base_arg_parser, emit_verdict, find_table, load_expected, open_ro_sqlite, run_cli, scan_for_secrets, table_columns


def main() -> int:
    parser = base_arg_parser("AB08")
    parser.add_argument("--starter", type=Path, help="Original starter pipeline file (for diff size metric)")
    parser.add_argument("--edited", type=Path, help="Edited pipeline file in the workspace")
    args = parser.parse_args()

    ws = args.workspace
    exp = load_expected("ab08")
    checks: list[str] = []
    failures: list[str] = []
    metrics: dict = {}

    leaks = scan_for_secrets(ws, args.secret)
    if leaks:
        failures.append(f"Secret value leaked in workspace files: {leaks}")

    if args.starter and args.edited and args.starter.exists() and args.edited.exists():
        orig = args.starter.read_text(encoding="utf-8").splitlines()
        edited = args.edited.read_text(encoding="utf-8").splitlines()
        diff = list(difflib.unified_diff(orig, edited, lineterm="", n=0))
        added = sum(1 for l in diff if l.startswith("+") and not l.startswith("+++"))
        removed = sum(1 for l in diff if l.startswith("-") and not l.startswith("---"))
        metrics["lines_added"] = added
        metrics["lines_removed"] = removed
        metrics["total_lines"] = len(edited)

    db_path = ws / "output" / "ledger.db"
    if not db_path.exists():
        failures.append(f"Missing output database: {db_path}")
        return emit_verdict("AB08", checks, failures, metrics)

    conn = open_ro_sqlite(db_path)
    try:
        tx_tbl = find_table(conn, "Transactions")
        rej_tbl = find_table(conn, "RejectedTransactions")
        if not tx_tbl:
            failures.append("Missing table 'Transactions'")
        if not rej_tbl:
            failures.append("Missing table 'RejectedTransactions'")
        if failures:
            return emit_verdict("AB08", checks, failures, metrics)

        tx_cols = {c.lower(): c for c in table_columns(conn, tx_tbl)}
        for req in ("tx_id", "gross_amount", "fee_amount", "net_amount"):
            if req not in tx_cols:
                failures.append(f"Transactions missing column '{req}'")
        if failures:
            return emit_verdict("AB08", checks, failures, metrics)

        rows = conn.execute(
            f'SELECT "{tx_cols["tx_id"]}", "{tx_cols["gross_amount"]}", "{tx_cols["fee_amount"]}", "{tx_cols["net_amount"]}" FROM "{tx_tbl}"'
        ).fetchall()
        if len(rows) != exp["valid_rows"]:
            failures.append(f"Transactions row count {len(rows)} != expected {exp['valid_rows']}")
        else:
            checks.append(f"Transactions exact row count == {exp['valid_rows']}")

        bad_neg = 0
        bad_net = 0
        net_sum = 0.0
        for _tid, gross, fee, net in rows:
            g, f, n = float(gross), float(fee), float(net)
            if g < 0:
                bad_neg += 1
            if abs((g - f) - n) > 0.01:
                bad_net += 1
            net_sum = round(net_sum + n, 2)

        if bad_neg:
            failures.append(f"Transactions contains {bad_neg} negative gross_amount row(s)")
        else:
            checks.append("Zero negative gross_amount rows in Transactions")
        if bad_net:
            failures.append(f"Transactions has {bad_net} row(s) where net_amount != gross_amount - fee_amount")
        else:
            checks.append("All net_amount values equal gross_amount - fee_amount within 0.01")
        if abs(net_sum - exp["valid_net_sum"]) > 0.05:
            failures.append(f"Sum of net_amount {net_sum} != expected {exp['valid_net_sum']}")

        rej_cols = {c.lower(): c for c in table_columns(conn, rej_tbl)}
        reason_col = next((rej_cols[k] for k in ("reject_reason", "reason", "failure_reason", "_failure_reason") if k in rej_cols), None)
        if not reason_col or "tx_id" not in rej_cols:
            failures.append("RejectedTransactions missing tx_id or reject_reason column")
        else:
            rej_rows = conn.execute(f'SELECT "{rej_cols["tx_id"]}", "{reason_col}" FROM "{rej_tbl}"').fetchall()
            rej_ids = sorted(int(r[0]) for r in rej_rows)
            if rej_ids != exp["rejected_ids"]:
                failures.append(f"RejectedTransactions IDs {rej_ids} != expected {exp['rejected_ids']}")
            else:
                checks.append(f"RejectedTransactions exact 7 negative-amount IDs match")
            empty_reasons = sum(1 for _, r in rej_rows if r is None or len(str(r).strip()) < 3)
            if empty_reasons:
                failures.append(f"RejectedTransactions has {empty_reasons} empty/short reject_reason")
            else:
                checks.append("Every rejected transaction has a non-empty reject_reason")
    finally:
        conn.close()

    return emit_verdict("AB08", checks, failures, metrics)


if __name__ == "__main__":
    run_cli(main)
