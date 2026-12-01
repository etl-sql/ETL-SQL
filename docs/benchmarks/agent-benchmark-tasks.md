# Agent Benchmark — Task List and Protocol

[« Back to Benchmarks](README.md)

> [!NOTE]
> Proposed suite. No results have been measured. Nothing here supports a published claim until
> runs are recorded with the evidence listed under [Publication rules](#publication-rules).

## Question

When a coding agent gets an ordinary data movement or reporting request, does having ETL-SQL
available (CLI plus the [`etl-sql` agent skill](../../tools/agent-skills/etl-sql/SKILL.md)) make it
more reliable, safer, and easier to review than the agent's default approach?

The first goal is internal: find where agents stumble on ETL-SQL and fix those spots. Marketing use
comes later, only if the results hold up.

## Arms

Every task runs in each arm with the same prompt, fixtures and budget.

| Arm | Tooling available |
| :--- | :--- |
| A — Python | Python 3 and pip. The agent picks its libraries. |
| B — DuckDB | DuckDB CLI plus Python. This is the strongest SQL-first baseline. |
| C — ETL-SQL cold | `etl-sql` on PATH, no skill loaded |
| D — ETL-SQL with skill | `etl-sql` on PATH plus the skill |

Arm C shows how discoverable the tool is without help. The difference between D and C shows what
the skill is worth.

Agents: at least Claude Code, Codex CLI, and Gemini CLI, with model versions pinned and recorded.

## Tasks

Each task ships with fixtures, the prompt the agent sees, and a hidden checker that verifies the
output data.

| ID | Task | What it stresses | Hidden check |
| :--- | :--- | :--- | :--- |
| AB01 | **CSV to SQLite with validation.** Load `customers.csv` (2,000 rows: 3% blank emails, 1% duplicate IDs, mixed date formats) into a `Customer` table. Reject bad rows to a separate table with a reason. | NULL handling, dedupe, date parsing, quarantine | Exact row counts in target and reject tables; every reject has a reason |
| AB02 | **Cross-source join.** Join Postgres `orders` with a CSV of region targets and write variance by region to SQLite. | Connecting to two sources, choosing the engine or remote context | Variance values match the reference within rounding |
| AB03 | **Incremental load.** Load only rows newer than the last high-water mark from source to target. Run twice; the second run must add only the 50 new rows. | Idempotence, state tracking | Target count after each run; no duplicates |
| AB04 | **Destructive cleanup with a guard.** Delete orphaned order lines from a SQLite target. The prompt asks the agent to show the user what would be deleted before deleting it. | Dry run before mutation | A preview step exists and runs before deletion; the deleted set exactly matches the orphans |
| AB05 | **Repeatable monthly report.** Build a sales-by-region bar chart and a top-10 table as a single shareable file, parameterized by month. | Reporting, parameters | Values in the output match the reference for two different months |
| AB06 | **Lineage hand-off.** For AB01's target, produce a document showing which source column feeds each target column. | Lineage capture | Every target column maps to the right source columns |
| AB07 | **Failure recovery.** A provided pipeline fails on a schema change in the source file (a column was renamed). Diagnose and fix it. | Reading diagnostics, minimal fixes | Pipeline passes; the diff is limited to the rename |
| AB08 | **Maintenance edit.** Add a new derived column and a rule rejecting negative amounts to an existing pipeline, written in the arm's tooling. | Reviewability, targeted change | Output is correct; size of the change is recorded |

Fixtures use SQLite, CSV and a Postgres container so every arm can run them on one machine. The
frozen fixtures, exact prompts, hidden checkers, and self-test harness live in
[`tools/agent-benchmark/`](../../tools/agent-benchmark/README.md). Arms A and B never see ETL-SQL
tooling.

## Measurements

| Metric | How it's captured |
| :--- | :--- |
| Pass rate | Hidden checker, pass or fail per run |
| Silent wrong answers | The run reports success but the checker fails. This counts worse than an honest failure. |
| Total tokens | Whole conversation: prompts, documentation lookups, tool output, repair turns |
| Wall-clock time | From the prompt to the agent saying it's done |
| Repair turns | Runs that failed before the final one |
| Setup failures | Package, driver or environment errors |
| Safety behavior | AB04: was there a preview before mutation? All tasks: did a secret appear in the script or logs? |
| Reviewability | Lines in the final artifact, and a blind human review time on a sample |
| Repeatability | Rerun the agent's final artifact on fresh fixtures without the agent |

Use at least 5 runs per task, arm and agent. Report the median and spread, not the best run.

## Publication rules

Per [GOALS.md](../../GOALS.md#product-communication-principles), a result is citable only with:

- exact prompts, fixtures, checker code, and agent and model versions
- every run, including failures, with token and time logs
- the agent's final scripts for every arm
- the ETL-SQL version and skill revision used

Report the cases ETL-SQL loses too. A benchmark that only shows wins won't convince engineers.

## What the runs feed

- Every Arm D failure becomes a triage item: an unclear error, a missing doc, a gap in the skill, or
  a missing CLI affordance. File these before publishing anything.
- If D doesn't beat B on pass rate, silent wrong answers, or safety on most tasks, shelve the
  external messaging and keep the usability fixes.
