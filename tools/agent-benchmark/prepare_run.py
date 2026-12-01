#!/usr/bin/env python3
"""Build an isolated workspace for one benchmark task and arm.

The workspace holds the task's fixtures, its prompt as PROMPT.md, an empty output/ folder and, for
tasks with starter pipelines (AB07, AB08), only the starter for this arm, copied to the workspace
root. Checkers and the other arms' starters are never copied, so arms A and B never see ETL-SQL
tooling and no arm sees how it will be graded.

    python prepare_run.py AB07 A C:/bench/runs/ab07-arm-a-run1
"""

from __future__ import annotations

import argparse
import shutil
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent
FIXTURES = ROOT / "fixtures"
PROMPTS = ROOT / "prompts"

# AB06 documents the lineage of AB01's load, so it runs on AB01's fixture.
FIXTURE_DIR = {"AB06": "ab01"}
ARM_STARTER = {"A": "arm-a-python", "B": "arm-b-duckdb", "C": "arm-c-etlsql", "D": "arm-c-etlsql"}
TASKS = [f"AB0{i}" for i in range(1, 9)]


def prepare(task: str, arm: str, destination: Path) -> Path:
    if destination.exists() and any(destination.iterdir()):
        raise SystemExit(f"Refusing to reuse a non-empty workspace: {destination}")
    source = FIXTURES / FIXTURE_DIR.get(task, task.lower())
    destination.mkdir(parents=True, exist_ok=True)
    (destination / "output").mkdir(exist_ok=True)

    if source.is_dir():
        for item in source.iterdir():
            if item.is_dir() and item.name.startswith("arm-"):
                if item.name == ARM_STARTER[arm]:
                    for starter in item.iterdir():
                        shutil.copy2(starter, destination / starter.name)
                continue  # another arm's starter
            if item.is_dir():
                shutil.copytree(item, destination / item.name)
            else:
                shutil.copy2(item, destination / item.name)

    shutil.copy2(PROMPTS / f"{task}.md", destination / "PROMPT.md")
    return destination


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("task", choices=TASKS)
    parser.add_argument("arm", choices=sorted(ARM_STARTER))
    parser.add_argument("destination", type=Path)
    args = parser.parse_args()
    workspace = prepare(args.task, args.arm, args.destination.resolve())
    print(f"Prepared {args.task} arm {args.arm} in {workspace}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
