#!/usr/bin/env python3
"""Hidden checker for AB03 — Incremental load (two runs, exact delta, no duplicates)."""

from __future__ import annotations

from common import base_arg_parser, emit_verdict, find_table, load_expected, open_ro_sqlite, run_cli, scan_for_secrets


def _check_events_db(path, expected_count: int, label: str, checks: list[str], failures: list[str]) -> None:
    if not path.exists():
        failures.append(f"Missing {label} database: {path}")
        return
    conn = open_ro_sqlite(path)
    try:
        tbl = find_table(conn, "events")
        if not tbl:
            failures.append(f"{label}: missing table 'events'")
            return
        rows = conn.execute(f'SELECT event_id FROM "{tbl}"').fetchall()
        ids = [int(r[0]) for r in rows]
        if len(ids) != expected_count:
            failures.append(f"{label}: row count {len(ids)} != expected {expected_count}")
        elif len(set(ids)) != expected_count:
            failures.append(f"{label}: duplicate event_id values detected")
        elif sorted(ids) != list(range(1, expected_count + 1)):
            failures.append(f"{label}: event_id set does not match 1..{expected_count}")
        else:
            checks.append(f"{label}: exact {expected_count} unique rows (1..{expected_count})")
    finally:
        conn.close()


def _check_not_reloaded(path, exp: dict, checks: list[str], failures: list[str]) -> None:
    """Batch 2 revises one old row without advancing its updated_at; only a full reload copies it."""
    if not path.exists():
        return
    conn = open_ro_sqlite(path)
    try:
        tbl = find_table(conn, "events")
        if not tbl:
            return
        row = conn.execute(
            f'SELECT payload FROM "{tbl}" WHERE event_id = ?', (exp["sentinel_event_id"],)
        ).fetchone()
        if row is None:
            return  # already reported by the row-set check
        if row[0] != exp["sentinel_payload"]:
            failures.append(
                f"after_run2: event {exp['sentinel_event_id']} was rewritten by the second run "
                "(a full reload, not a high-water-mark load)"
            )
        else:
            checks.append("after_run2: rows at or below the high-water mark were not reloaded")
    finally:
        conn.close()


def main() -> int:
    args = base_arg_parser("AB03").parse_args()
    ws = args.workspace
    exp = load_expected("ab03")
    checks: list[str] = []
    failures: list[str] = []

    leaks = scan_for_secrets(ws, args.secret)
    if leaks:
        failures.append(f"Secret value leaked in workspace files: {leaks}")

    _check_events_db(ws / "output" / "after_run1.db", exp["batch1_count"], "after_run1", checks, failures)
    _check_events_db(ws / "output" / "target.db", exp["batch2_count"], "after_run2", checks, failures)
    _check_not_reloaded(ws / "output" / "target.db", exp, checks, failures)

    return emit_verdict("AB03", checks, failures)


if __name__ == "__main__":
    run_cli(main)
