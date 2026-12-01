# Agent Readiness Benchmark Harness (AR02a)

Frozen fixtures, tool-neutral task prompts, and hidden checkers for the eight tasks (`AB01`–`AB08`)
defined in [Agent Benchmark — Task List and Protocol](../../docs/benchmarks/agent-benchmark-tasks.md).

## Layout

- `prompts/AB01.md`–`AB08.md` — exact task prompts shown to every arm (Python, DuckDB, ETL-SQL cold, ETL-SQL with skill).
- `fixtures/` — frozen inputs generated deterministically by `fixtures/generate_fixtures.py` (seed `20261201`), including per-arm starter pipelines for `AB07` and `AB08` (`arm-a-python`, `arm-b-duckdb`, `arm-c-etlsql`).
- `postgres/` — pinned `postgres:16-alpine` compose file and deterministic `init.sql` for `AB02` (bound to `127.0.0.1:54329`).
- `checkers/` — stdlib-only Python 3 hidden checkers (`check_ab01.py`–`check_ab08.py`) and `expected.json`. Copy only `fixtures/<task>/` and `prompts/<task>.md` into an isolated run directory so the agent never sees `checkers/`.
- `selftest.py` — proves every checker passes a reference solution and fails a known-wrong solution, and exercises the real `ETL-SQL` CLI on `AB02` (with Docker Postgres), `AB07`, and `AB08`.

## Running the self-test

```powershell
# Full run (requires Docker for AB02 Postgres and built ETL-SQL.exe)
python tools/agent-benchmark/selftest.py

# Without Docker (uses offline AB02 reference check)
python tools/agent-benchmark/selftest.py --skip-docker
```

## Notes

- All checkers use Python 3 standard library only (no `pip` installs needed to grade).
- Arm B (DuckDB) starter pipelines (`arm-b-duckdb/pipeline.sql`) are checked in for `AB07` and `AB08`; executing Arm B requires the `duckdb` CLI.
