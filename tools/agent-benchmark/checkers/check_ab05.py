#!/usr/bin/env python3
"""Hidden checker for AB05 — Repeatable monthly report (two months, bar chart + top-10 table)."""

from __future__ import annotations

import re
from common import base_arg_parser, emit_verdict, load_expected, run_cli, scan_for_secrets


def _contains_amount(text: str, amount: float) -> bool:
    """Match amount formatted either raw (12345.67), comma-grouped (12,345.67), or rounded integer."""
    candidates = [
        f"{amount:.2f}",
        f"{amount:,.2f}",
        f"{amount:.1f}",
        f"{amount:,.1f}",
        f"{round(amount)}",
        f"{round(amount):,}",
    ]
    return any(c in text for c in candidates)


def main() -> int:
    args = base_arg_parser("AB05").parse_args()
    ws = args.workspace
    exp = load_expected("ab05")
    checks: list[str] = []
    failures: list[str] = []

    leaks = scan_for_secrets(ws, args.secret)
    if leaks:
        failures.append(f"Secret value leaked in workspace files: {leaks}")

    month_texts: dict[str, str] = {}
    for month in ("2026-01", "2026-02"):
        html_path = ws / "output" / f"report_{month}.html"
        if not html_path.exists():
            failures.append(f"Missing monthly report file: {html_path}")
            continue
        text = html_path.read_text(encoding="utf-8", errors="ignore")
        month_texts[month] = text
        low = text.lower()
        if "<html" not in low and "<!doctype html" not in low:
            failures.append(f"{html_path.name} is not a self-contained HTML document")
            continue

        # Must contain every region and its expected total for that month.
        missing_regions = []
        for region, total in exp[month]["regions"].items():
            if region not in text or not _contains_amount(text, total):
                missing_regions.append(f"{region} ({total:.2f})")
        if missing_regions:
            failures.append(f"{month}: missing or wrong region totals: {missing_regions}")
        else:
            checks.append(f"{month}: all 4 regional totals present and accurate")

        # Must contain all top-10 products for that month.
        missing_prods = []
        for item in exp[month]["top10"]:
            if item["product"] not in text:
                missing_prods.append(item["product"])
        if missing_prods:
            failures.append(f"{month}: missing top-10 products: {missing_prods}")
        else:
            checks.append(f"{month}: all 10 top products present")

        # Must include a chart/visual element (SVG, canvas, or ETL-SQL report manifest) and a table.
        has_chart = bool(re.search(r"<svg\b|<canvas\b|\"type\"\s*:\s*\"bar\"|renderplan|chart", low))
        if not has_chart:
            failures.append(f"{month}: no bar chart element found in HTML")
        else:
            checks.append(f"{month}: chart element present")

    if len(month_texts) == 2 and month_texts["2026-01"] == month_texts["2026-02"]:
        failures.append("report_2026-01.html and report_2026-02.html are identical (parameter was not applied)")
    elif len(month_texts) == 2:
        checks.append("2026-01 and 2026-02 reports differ as expected")

    return emit_verdict("AB05", checks, failures)


if __name__ == "__main__":
    run_cli(main)
