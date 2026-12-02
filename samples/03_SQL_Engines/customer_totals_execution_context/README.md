# Control Where Your SQL Runs

Compare a direct ETL-SQL query with native SQLite execution. Both calculate
customer spending for a date range and join it to the region lookup introduced by
[Academy 001](../../11_Academy/001_Cross_Source_Join/README.md).

Use ETL-SQL v0.24.0. The native scripts bind the dates in their `WITH` lists
to one-based `?1` and `?2` markers in the SQLite statement.

## Run the examples

Complete [Quickstart](../../../docs/guides/onboarding/QUICKSTART.md) to install
the runtime and ETL-SQL Tools. Copy this directory to a writable location and
open that folder in VS Code. The scripts create a local `academy_orders.db` from
seven synthetic orders. Each script invokes the repeatable setup automatically.
Keep the scripts and CSV together.

| Script | What it shows |
| --- | --- |
| [direct.etlsql](direct.etlsql) | ETL-SQL coordinates the direct orders query and CSV join. |
| [native.etlsql](native.etlsql) | SQLite filters and groups the orders using two bound date values. Results return to an ETL-SQL temp table for the CSV join. |
| [native-temp.etlsql](native-temp.etlsql) | SQLite creates, reads, and drops a connection-local temporary table before the outer ETL-SQL query consumes the returned totals. |

Run the full script with **F5** from the active editor with no selection. To use
the CLI, open a terminal in this folder and run the following commands.

```powershell
ETL-SQL run direct.etlsql --no-record
ETL-SQL run native.etlsql --no-record
ETL-SQL run native-temp.etlsql --no-record
```

## Change the start date

All three scripts give the [original results](expected.csv). In `native.etlsql`,
change `@startDate` from `2026-01-01` to `2026-02-01`. Save and press **F5** in
the same file. Compare the [February results](expected-february.csv).
Restore January 1, save and rerun to confirm the original totals return.

| Customer | Region | January 1 start | February 1 start |
| ---: | --- | ---: | ---: |
| 101 | North | 150 | 30 |
| 102 | South | 150 | 70 |
| 103 | SQL NULL | 50 | 50 |

The end date is April 1, exclusive. The unmatched customer's region is null
because the query uses a left join.

[EXECUTE reference](../../../docs/reference/statements/execution-blocks.md)
