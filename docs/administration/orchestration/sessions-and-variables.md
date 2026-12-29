# Sessions and Variable Injection

How execution sessions keep state between runs, and how variables flow into and out of a job.

## Session Persistence

ETL-SQL has two kinds of session. In the VS Code editor, a session keeps state between
runs of the same file. On the command line, `--session` saves checkpoints, and only
`--resume` loads them.

### Editor sessions (VS Code)

Each script file has its own engine session. **Run** (F5) and **Run Selection** in the
same file share its connections, variables and `#temp` tables, so you can run the whole
script once and then select and run a single query against its staged tables. Running a
different file starts a new engine, so nothing carries over between files. To start a
file with an empty session, reload the VS Code window.

Because the connections survive, running the same file again re-runs its
`CREATE CONNECTION` statements against connections that already exist. By default
that stops the run:

```text
Connection 'demo' already exists. Use ALTER CONNECTION to modify it.
```

Pick one of these for a script you will run more than once in the editor:

| Statement | Effect on a repeat run | Use it for |
| :--- | :--- | :--- |
| `SET INTERACTIVE_MODE ON;` as the first statement | `CREATE CONNECTION` updates the existing connection and `CREATE VISUAL` replaces the existing visual. The Results panel also shows the row count for each `SELECT ... INTO`. | Introductory, tutorial and exploratory scripts that you edit and rerun. |
| `CREATE OR ALTER CONNECTION` | Updates the existing connection. Other statements keep their usual behavior. | Scripts that must also run unchanged as batch jobs. |
| `DROP CONNECTION name;` at the end | Removes the connection, so the next run creates it again. | Scripts that should leave nothing behind in the session. |

`SELECT ... INTO #name` replaces an existing `#temp` table on every run, with or without
`INTERACTIVE_MODE`. A plain `CREATE TABLE #name` stops the second run, because the table exists, and
`INTERACTIVE_MODE` does not change that. Use `CREATE OR REPLACE TABLE #name`, or
`DROP TABLE IF EXISTS #name;` before it.

Keep `INTERACTIVE_MODE` out of scheduled and production scripts:
there, a duplicate `CREATE CONNECTION` is usually a mistake and should fail.

### Command-line sessions and checkpoints (`--session`, `--resume`)

`--session <id>` turns on checkpointing for one script:

1. At each top-level section label (`Extract:`, `Load:`) and at the end of the run, the
   engine saves the session's connections, variables and `#temp` tables under `<id>`.
2. A run **without** `--resume` does not load anything. It starts fresh and overwrites
   the saved state.
3. A run **with** `--resume` loads the saved state and skips to the last checkpoint label.
   The script and the child scripts it names must not have changed since the first attempt.
   The run stops with an error if they have, if no session was saved, or if the session has
   no checkpoint label. Without a key provider, connections that use credentials aren't
   saved; the run makes them again from their own statements.

A session therefore does not carry connections from one script to another. Define the
connections in each script, or keep the stages in one script separated by section labels.
For the full checkpoint and resume workflow, see
[Script Resilience and Checkpoints](../../guides/pipelines/script-resilience-and-checkpoints.md#3-long-running-checkpoints-and-resume---session----resume).

```bash
# First attempt: checkpoints are saved at each section label
ETL-SQL run etl_pipeline.etlsql --session nightly

# After fixing the cause (not the script): resume from the last checkpoint
ETL-SQL run etl_pipeline.etlsql --session nightly --resume

# Remove the saved state when you no longer need it
ETL-SQL session clear nightly
```

Saved sessions are stored under `%LOCALAPPDATA%\ETL-SQL\Sessions\<id>` (the local
application data folder on Linux and macOS). Saved `#temp` data is encrypted with a key
derived from the machine key and the session ID.

### Session cleanup

End a checkpointed script with `CLEAR SESSION;` to delete its saved state after a
successful run, or clear it from the command line with `ETL-SQL session clear <id>`.
The engine also removes stale sessions:

- Every `run` removes sessions that have not been used for 7 days
  (`Session:StaleSessionRetentionDays`).
- A background pass also removes sessions other than scheduled-job sessions after
  24 hours without use (`Session:PersistentSessionTTLHours`).

---

## Variable Injection

You can pass variables from the CLI into your script using `--var`:

```bash
ETL-SQL run monthly_report.etlsql \
  --var @env=PROD \
  --var @startDate=2026-01-01 \
  --var @endDate=2026-03-31
```

Inside the script, use these as normal `@variables`:

```sql
DECLARE @env VARCHAR(10);         -- declared but value comes from CLI
DECLARE @startDate DATE;
DECLARE @endDate DATE;

SELECT * FROM prod.sales
WHERE region = @env
  AND sale_date BETWEEN @startDate AND @endDate;
```

> [!NOTE]
> CLI variables are treated as **input parameters** — they are injected before script execution begins. They do not need to be declared with `DECLARE` (the engine will accept them even without an explicit `DECLARE`), but declaring them is good practice for IDE autocomplete.

**Type coercion:** The CLI automatically converts the string value to the most appropriate type (int, double, bool, DateTime, or string).

---

