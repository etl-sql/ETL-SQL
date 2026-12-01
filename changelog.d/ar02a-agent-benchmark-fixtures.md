### Internal

- Built and froze the AB01–AB08 agent benchmark fixtures, tool-neutral task prompts, pinned Docker
  Postgres seed (`postgres:16-alpine`), per-arm starter pipelines (Python, DuckDB, ETL-SQL),
  stdlib-only Python 3 hidden checkers, and `selftest.py` harness under `tools/agent-benchmark/`.
  Verified every checker passes its reference solution (including real Docker Postgres and
  `ETL-SQL.exe` on AB02, AB07, and AB08) and fails a known-wrong solution.
