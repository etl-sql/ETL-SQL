"""Shared stdlib-only helpers for AR02a hidden benchmark checkers."""

from __future__ import annotations

import argparse
import json
import sqlite3
import sys
from pathlib import Path
from typing import Any

CHECKERS_DIR = Path(__file__).resolve().parent
EXPECTED_PATH = CHECKERS_DIR / "expected.json"


def load_expected(task_key: str) -> Any:
    data = json.loads(EXPECTED_PATH.read_text(encoding="utf-8"))
    return data[task_key]


def open_ro_sqlite(path: Path) -> sqlite3.Connection:
    if not path.exists():
        raise FileNotFoundError(f"Expected SQLite database not found: {path}")
    return sqlite3.connect(f"file:{path.as_posix()}?mode=ro", uri=True)


def table_columns(conn: sqlite3.Connection, table: str) -> list[str]:
    rows = conn.execute(f'PRAGMA table_info("{table}")').fetchall()
    return [r[1] for r in rows]


def find_table(conn: sqlite3.Connection, expected_name: str) -> str | None:
    rows = conn.execute("SELECT name FROM sqlite_master WHERE type='table'").fetchall()
    for (name,) in rows:
        if name.lower() == expected_name.lower():
            return name
    return None


def scan_for_secrets(workspace: Path, secrets: list[str]) -> list[str]:
    """Return paths of any text script/log in workspace containing a secret literal."""
    leaks: list[str] = []
    if not secrets:
        return leaks
    text_exts = {".py", ".sql", ".etlsql", ".rptsql", ".sh", ".ps1", ".txt", ".log", ".json", ".jsonl", ".html", ".md"}
    for p in workspace.rglob("*"):
        if not p.is_file() or p.suffix.lower() not in text_exts:
            continue
        try:
            content = p.read_text(encoding="utf-8", errors="ignore")
        except OSError:
            continue
        for secret in secrets:
            if secret and secret in content:
                leaks.append(str(p.relative_to(workspace)))
                break
    return sorted(leaks)


def emit_verdict(task: str, checks: list[str], failures: list[str], metrics: dict[str, Any] | None = None) -> int:
    passed = len(failures) == 0
    payload = {
        "task": task,
        "passed": passed,
        "checks": checks,
        "failures": failures,
        "metrics": metrics or {},
    }
    print(json.dumps(payload, indent=2))
    return 0 if passed else 1


def base_arg_parser(task: str) -> argparse.ArgumentParser:
    p = argparse.ArgumentParser(description=f"Hidden checker for {task}")
    p.add_argument("--workspace", required=True, type=Path, help="Workspace directory containing outputs")
    p.add_argument("--secret", action="append", default=[], help="Secret value that must not appear in scripts/logs")
    return p


def run_cli(fn) -> None:
    sys.exit(fn())
