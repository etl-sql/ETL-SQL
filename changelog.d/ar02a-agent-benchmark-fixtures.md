### Internal

- Built and froze the AB01–AB08 agent benchmark fixtures, tool-neutral task prompts, pinned Docker
  Postgres seed (`postgres:16-alpine`), per-arm starter pipelines (Python, DuckDB, ETL-SQL),
  stdlib-only Python 3 hidden checkers, and `selftest.py` harness under `tools/agent-benchmark/`.
  Verified every checker passes its reference solution (including real Docker Postgres and
  `ETL-SQL.exe` on AB02, AB07, and AB08) and fails a known-wrong solution.
- `prepare_run.py` builds each run's workspace with only that arm's starter pipeline, so the Python
  and DuckDB arms never see ETL-SQL files and no arm sees the checkers. The AB03 checker now fails a
  full reload that ignores the high-water mark (batch 2 revises one already-loaded row without
  advancing it); before, a reload ended with the same rows and passed.
