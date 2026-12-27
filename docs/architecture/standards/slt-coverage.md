# SQL logic test coverage

Run `./scripts/test-lane.ps1 -Lane slt` for the runner and corpus. To focus on one file,
set ETL_SQL_RUN_SLT=1 and ETL_SQL_SLT_FILE=transform.test in the environment before
running `dotnet test tests/ETL-SQL.SqlLogicTests --filter FullyQualifiedName~RunAllSltTests`.

## Reading the inventory

Each row describes one retained file. Counts are column-one statement and query headers
before filtering. One query may check many values. A matching skipif etlsql, any nonmatching
onlyif or an applicable halt reduces execution. The runner omits empty files. The files in `index/` run in their own lane, described below.

Result codes indicate formatting exposure. They do not certify declared logical types.
I truncates toward zero without converting integers or decimals to double.
D preserves decimal scale. Text for either must fit a decimal exactly, including a
maximum fractional scale of 28 even for trailing zeros. Leading signs, decimal points
and exponents are allowed. Group separators and trailing signs fail. Floating inputs
already carry their own rounding. D uses their round-trip representation. NaN, Inf
and -Inf are explicit tokens. R keeps historical double conversion and three decimal
places. T uses invariant text or hexadecimal for binary. Earlier I passes above 2^53
and R passes below the rounding threshold cannot establish exact equality.

Numeric codes reject binary values, lowercase codes are accepted and unknown codes
fail, as approved by the Product Owner on 2026-12-14 in #238.

Place `# expect-clr-types: Decimal, String?` immediately before a query header
to check runtime representations. Each concrete column must contain a non-null
value and all such values must match. A question mark permits additional nulls.
Null requires rows containing only nulls. Any opts a column out. A missing table
or incorrect width fails. Accepted concrete names are Boolean, Byte, SByte, Int16,
UInt16, Int32, UInt32, Int64, UInt64, Single, Double, Decimal, String, Byte[],
Guid, DateTime, DateTimeOffset, TimeSpan, DateOnly and TimeOnly.

To reproduce the prior false pass, run the AdjacentIntegersRemainDistinct test
from SltAssuranceTests against the runner from 6819220ef. Both values format as
9007199254740992 there. With the correction, the second formats as 9007199254740993.
Run `dotnet test tests/ETL-SQL.SqlLogicTests --filter Category!=SLT` for controls.
The [type map](../../../tests/slt_data/SLT-D-COVERAGE.md) covers
binary, canonical UUID and same-type temporal suites.

## What does not run

`tests/ETL-SQL.SqlLogicTests/SltNotRun.cs` lists every record that no lane runs, with the number of records and the
reason. `SltNotRunTests` counts them again in the default lane. It fails if a file or a record is left out and is not in
the list, and also if the list has too many. To leave out a record, add `skipif etlsql` above it and a reason to the list.

`SltFunctionCoverageTests` does the same for functions. It fails if no SLT file calls a function of the engine and the
test does not list the function with a reason, such as the need for a file or a server.

`SltStatementCoverageTests` checks the kinds of statements in the same way. A record that expects an error does not count.

`SltTypeCoverageTests` fails if no SLT file uses a type name of the catalog in a `CAST` or a table column.

## How strict a record is

`SltStrictnessTests` and the runner check our own files. The files from SQLite keep the format of SQLite. For the files from
DuckDB and DataFusion, see [below](#files-from-duckdb-and-datafusion).

- `statement error` needs text of the expected error. Without it, a typo in the record passes too. One record expected a
  `CHECK` error from `MERGE` and got an error for an unknown column (#464).
- A query needs one result code for each column. Eight records had too many or too few.
- Result code `I` refuses a number with a fraction. It cuts the fraction, so 1.7 passed as 1.

Result code `R` still compares three decimals only. Use `D` or `T` for an exact value.

## Strategy runs

Use `./scripts/Test-SltStrategies.ps1 -Tier Certification` after browser asset preparation.
Each lane checks the same expected results. The script checks equal query counts, and that at most 0.1% of the queries
spill at normal thresholds. All low-threshold lanes require their selected writer
and more than one sort merge pass. Certification and Extended require evidence from all
five operators. Extended also requires at least 35% of checked queries to spill.

| Tier | Scope | Local memory / Arrow / JSON elapsed seconds |
| --- | --- | --- |
| PR | 140-row descending sort, two rows per spill chunk | 3.2 / 1.6 / 1.6 |
| Certification | Top-level suites, 506 checked queries at measurement | 1.9 / 2.8 / 2.8 |
| Extended | All eligible suites including upstream, 9,557 checked queries before exact_numeric was added | 37 / 251 / 248 |

PR and Certification measurements include test process startup on Windows Release builds.
Extended timings are Debug test durations. These samples guide planning, not thresholds.
Each invocation writes per-lane run.json under TestResults/slt-strategies. Operator counts
classify completed nonempty chunks by internal naming convention. Other chunks still count
toward format totals. The pass count is the maximum for any single sort, including the final
merge. Eligibility in the inventory does not establish that a particular query spilled.

### Row and column storage

The engine stores a temp table by column only if its name starts with `#`. Most suites use plain names, so their tables
are stored by row. The `slt` lane therefore runs the corpus twice. The second pass sets `ETL_SQL_SLT_COLUMN_STORAGE=1`,
which stores the same tables by column where the engine can, and expects the same results. It fails if no table was
stored by column. Before this pass existed, `COUNT(DISTINCT x)` returned wrong results for column-stored tables although
the corpus contains that query (#346).

### Every combination

`Test-SltStrategies.ps1 -Tier Extended` runs each combination and writes this table to `coverage.md` in its evidence
folder. The Nightly Tests workflow runs it too. Measured on 2026-12-26, all lanes passed:

| Storage | Data in | Queries checked | Queries that used the disk | Tables stored by column | Sessions loaded |
| --- | --- | ---: | ---: | ---: | ---: |
| Row | Memory | 10,818 | 1 | 0 | 0 |
| Row | Arrow | 10,818 | 4,697 | 0 | 0 |
| Row | JSON | 10,818 | 4,697 | 0 | 0 |
| Column | Memory | 10,818 | 1 | 398 | 0 |
| Column | Arrow | 10,818 | 4,633 | 398 | 0 |
| Column | JSON | 10,818 | 4,633 | 398 | 0 |
| Saved session | Memory | 10,818 | 1 | 0 | 359 |

The saved session lane sets `ETL_SQL_SLT_SAVED_SESSION=1`. Before the first query after a change, it saves the tables
and goes on in a new engine that loaded them. It found #477 and #478, and a file that stayed open (#479). A file stops
reloading when it makes something other than a table, such as an index or a view, and a query that reads a value such as
`@@ROWCOUNT` does not reload.

These combinations do not run: a saved session together with low limits or with storage by column, and the files in
`index/` with anything other than storage by row in memory.

### Paths in the engine

The same query can take different paths, and a path that no query reaches is not tested here. To find such code, run a
lane with `--collect "XPlat Code Coverage"` and look for methods without a hit. Combine the row, column and spill passes.

The measurement of 2026-12-25 found the merge join and the aggregates that `PIVOT` and `OVER` compute from a list of
rows. `join_method_and_aggregate_paths.test` now covers them. These paths still need more data than an SLT file has, or
a memory limit. Engine tests cover them:

- splitting a partition again when a join or `GROUP BY` on disk does not fit in memory
- moving a `TOP` query to disk when its rows do not fit in memory

### Index files

The 214 files in `index/` hold about two million records, so they have their own lane:
`./scripts/test-lane.ps1 -Lane slt-index`. The Nightly Tests workflow runs it in four parts. These files were left out
before #347, because the engine had no indexes on regular tables when they were imported. They found #351.

| Variable | Effect |
| --- | --- |
| `ETL_SQL_SLT_INDEX=1` | Runs the files in `index/` instead of the other files. |
| `ETL_SQL_SLT_PATH=random/10/` | Runs only the files whose path below `slt_data` contains this text. |
| `ETL_SQL_SLT_PART=2/4` | Runs the second of four parts. |
| `ETL_SQL_SLT_ALL_FAILURES=1` | Continues after a failure, and counts every failed record. |
| `ETL_SQL_SLT_CULTURE=de-DE` | Runs with the number and date format of that country. CI runs the lane on a German host. |
| `ETL_SQL_SLT_EVIDENCE_DIR=<folder>` | Writes the files that ran, the failures and the text columns read as integers. |

### Files that we do not have

We have every file of the SQLite corpus (revision `c93ac416`) except these:

- `evidence/slt_lang_createtrigger.test` and `slt_lang_droptrigger.test`: ETL-SQL has no triggers.
- The 391 files in `random/`: they are 681 MB, which is too much for the repository. They ran once by hand on
  2026-12-25, with 4.87 million records. They found #467 to #471. After these fixes no query returns a wrong value.
  About 1,000 queries stop with an error, and each error is correct: SQLite allows a column that is not in `GROUP BY`,
  and it returns `NULL` for a division by zero.

To run them again, put `random/` below a copy of `slt_data` outside the repository, and run the runner from there.

### Other collections

Other databases publish tests in a similar format. We compared the versions of 2026-12-25 with our parser. These counts
say how much of a collection could be used. The section below says what we copied.

| Collection | Revision | License | Records our parser accepts | Files that parse completely without other directives |
| --- | --- | --- | ---: | ---: |
| DuckDB | `0a7e8df5` | MIT | 50,482 of 106,980 (47%) | 410 of 7,078 |
| Apache DataFusion | `8a28db56` | Apache 2.0 | 15,619 of 24,932 (63%) | 43 of 383 |
| RisingWave, batch tests | `1eab1415` | Apache 2.0 | 2,962 of 4,964 (60%) | 47 of 343 |
| CockroachDB | | Not open source, so it can't be copied | | |
| Materialize | | Not open source, so it can't be copied | | |

- **Format:** half of the DuckDB files use directives that our runner does not read, such as `require`, `foreach`, `loop`
  and `load`. DataFusion and RisingWave use `include`. DuckDB uses the result codes `I`, `T` and `R`. DataFusion adds `B`,
  `P`, `D` and `?`.
- **What they add:** many more records for window frames with `GROUPS` and `EXCLUDE`, aggregates with `FILTER`,
  `GROUPING SETS`, and the `SEMI`, `ANTI`, `ASOF` and `FULL` joins. RisingWave adds none of the features that we counted.
- **What we do with it:** #480 imported files for these features only.

### Files from DuckDB and DataFusion

`duckdb/` has 30 files and `datafusion/` has 6. They test window frames, `FILTER`, `GROUPING SETS`, `CUBE`, `ROLLUP` and
the `SEMI`, `ANTI`, `ASOF` and `FULL` joins. In each lane 721 of their queries run, and 45 statements that must give an
error. They run in the `slt` lane and in the Certification and Extended tiers.

- **Queries are unchanged.** Only setup statements were written again for ETL-SQL, such as `CREATE TABLE ... AS`. Loops
  are written out. The first line of a changed file says what changed.
- **Expected errors have our text.** Without it, an error record would also pass when ETL-SQL does not know the syntax.
- **Results have the format of the other project:** one line for each row, `true` and `false`, and `(empty)`.
  `SltImportedFormat` compares them. A whole number must be equal. A fraction must be equal in the digits that the file
  prints, if it prints six or more.
- **Order:** DuckDB and DataFusion put `NULL` at the other end. With `ORDER BY`, only rows with a `NULL` may be in another
  place. Two queries sort by equal keys, so they are marked `rowsort`.
- **What does not run** has `# not run:` and a reason above it. `SltNotRun` counts the records of each reason. A reason that
  is an issue number is a known bug of ETL-SQL.

The work found wrong results that no file of ours had found: #517 to #524. We did not import files of which nearly nothing
would run. That is why `ASOF JOIN` has only 16 of these queries: DataFusion writes it with `MATCH_CONDITION`.

To add a file, copy it from the revision in the manifest, mark what does not run, and add its hashes to `DUCKDB.json` or
`DATAFUSION.json` in `tests/slt_data/upstream`. `scripts/slt-provenance.js` has the number of files.

### Results that SQLite wrote

SQLite wrote the expected results of the imported files. ETL-SQL runs the queries: the runner fails if a table is not in
the engine. SQLite prints a text column under result code `I` as an integer, which is 0 if the text does not start with
a number. For imported files only, the runner does the same. It fails if the number of such queries in a file differs
from [TEXT-AS-INTEGER.json](../../../tests/slt_data/upstream/TEXT-AS-INTEGER.json), so a numeric column that wrongly
becomes text is still found.

## Provenance

Each project has a manifest with its license, revision and files: [SQLite](../../../tests/slt_data/upstream/PROVENANCE.json),
[DuckDB](../../../tests/slt_data/upstream/DUCKDB.json) and [DataFusion](../../../tests/slt_data/upstream/DATAFUSION.json).
The licenses of DuckDB and DataFusion are next to them.

The SQLite manifest lists 229 imports.
Both Git import revisions were compared with recorded hashes for the pinned SQLite mirror.
All imports matched after CRLF normalization. The canonical Fossil revision remains unverified.
225 files still match. Four are adapted, and the manifest says how: a wider VARCHAR, two index
suites without division by zero, and `slt_lang_aggfunc.test`. The local mini_select1 excerpt is counted separately.

CI and pre-release run `node scripts/generate-third-party-inventory.js --check` to
check current paths, normalized import hashes and the table below. They do not refetch
history. Review coordinated file and manifest edits together. Run
`node --test scripts/checks/test-slt-provenance.mjs` for failure controls and
`node scripts/slt-provenance.js --update` to refresh rows after reviewing changes.

## Suite inventory

| File | Statements | Queries | Result codes | Execution | Spill format | Origin |
| --- | ---: | ---: | --- | --- | --- | --- |
<!-- generated suite rows -->
| aggregate_distinct.test | 4 | 7 | IRT | Memory and spill | Arrow and JSON eligible | Local |
| aggregates.test | 10 | 13 | IT | Memory and spill | Arrow and JSON eligible | Local |
| alias_over_source_column.test | 6 | 25 | IT | Memory and spill | Arrow and JSON eligible | Local |
| alter_table.test | 21 | 7 | IT | Memory and spill | Arrow and JSON eligible | Local |
| asof_join.test | 21 | 12 | IRT | Memory and spill | Arrow and JSON eligible | Local |
| at_time_zone.test | 4 | 16 | IT | Memory and spill | Arrow and JSON eligible | Local |
| audit_348_regressions.test | 10 | 20 | IT | Memory and spill | Arrow and JSON eligible | Local |
| basic.test | 3 | 2 | I | Memory and spill | Arrow and JSON eligible | Local |
| binary_column_batch_join_regression.test | 4 | 1 | IT | Memory and spill | Arrow and JSON eligible | Local |
| binary_logical_type.test | 4 | 17 | IT | Memory and spill | Arrow and JSON eligible | Local |
| case.test | 2 | 8 | IT | Memory and spill | Arrow and JSON eligible | Local |
| char_type.test | 13 | 14 | IT | Memory and spill | Arrow and JSON eligible | Local |
| coalesce_stops.test | 3 | 6 | I | Memory and spill | Arrow and JSON eligible | Local |
| comma_join.test | 9 | 8 | I | Memory and spill | Arrow and JSON eligible | Local |
| conditions_over_two_tables.test | 4 | 19 | I | Memory and spill | Arrow and JSON eligible | Local |
| control_statement_coverage.test | 43 | 28 | IRT | Memory and spill | Arrow and JSON eligible | Local |
| convert_function_187.test | 2 | 7 | IRT | Memory and spill | Arrow and JSON eligible | Local |
| corpus/select1.test | 31 | 1000 | I | Memory and spill | Arrow and JSON eligible | Mirror |
| corpus/select2.test | 31 | 1000 | I | Memory and spill | Arrow and JSON eligible | Mirror |
| corpus/select3.test | 31 | 3320 | I | Memory and spill | Arrow and JSON eligible | Mirror |
| corpus/select4.test | 1025 | 2832 | IT | Memory and spill | Arrow and JSON eligible | Mirror |
| corpus/select5.test | 704 | 732 | T | Memory and spill | Arrow and JSON eligible | Mirror |
| cte.test | 4 | 8 | IT | Memory and spill | Arrow and JSON eligible | Local |
| cte_scope.test | 9 | 15 | I | Memory and spill | Arrow and JSON eligible | Local |
| data_statement_coverage.test | 85 | 52 | IT | Memory and spill | Arrow and JSON eligible | Local |
| datafusion/grouping.test | 16 | 40 | IPRT | Memory and spill | Arrow and JSON eligible | Apache DataFusion, adapted |
| datafusion/join.test | 119 | 98 | BIRTeor | Memory and spill | Arrow and JSON eligible | Apache DataFusion, adapted |
| datafusion/join_exact_index.test | 19 | 12 | I | Memory and spill | Arrow and JSON eligible | Apache DataFusion, adapted |
| datafusion/piecewise_merge_join_matrix.test | 74 | 90 | IR | Memory and spill | Arrow and JSON eligible | Apache DataFusion, adapted |
| datafusion/sort_merge_join_matrix.test | 13 | 25 | IT | Memory and spill | Arrow and JSON eligible | Apache DataFusion, adapted |
| datafusion/window_ordering.test | 23 | 72 | ITeor | Memory and spill | Arrow and JSON eligible | Apache DataFusion, adapted |
| date_function_coverage.test | 13 | 76 | IT | Memory and spill | Arrow and JSON eligible | Local |
| date_functions.test | 2 | 9 | IT | Memory and spill | Arrow and JSON eligible | Local |
| distinct.test | 4 | 8 | IT | Memory and spill | Arrow and JSON eligible | Local |
| distinct_from.test | 6 | 12 | IT | Memory and spill | Arrow and JSON eligible | Local |
| division_types.test | 6 | 20 | IRT | Memory and spill | Arrow and JSON eligible | Local |
| dml.test | 19 | 16 | IT | Memory and spill | Arrow and JSON eligible | Local |
| dml_output_cte.test | 10 | 10 | I | Memory and spill | Arrow and JSON eligible | Local |
| duckdb/10406-anti-on-ints-strings.test | 8 | 4 | I | Memory and spill | Arrow and JSON eligible | DuckDB |
| duckdb/antijoin.test | 14 | 17 | I | Memory and spill | Arrow and JSON eligible | DuckDB, adapted |
| duckdb/cube.test | 8 | 8 | I | Memory and spill | Arrow and JSON eligible | DuckDB, adapted |
| duckdb/distinct_aggregate_rewrite.test | 26 | 32 | IT | Memory and spill | Arrow and JSON eligible | DuckDB, adapted |
| duckdb/duplicate_empty_grouping_sets_distinct.test | 2 | 6 | I | Memory and spill | Arrow and JSON eligible | DuckDB, adapted |
| duckdb/full_outer_join_union.test | 7 | 5 | I | Memory and spill | Arrow and JSON eligible | DuckDB, adapted |
| duckdb/group_by_all_window.test | 11 | 17 | I | Memory and spill | Arrow and JSON eligible | DuckDB, adapted |
| duckdb/grouping.test | 11 | 13 | I | Memory and spill | Arrow and JSON eligible | DuckDB, adapted |
| duckdb/grouping_sets.test | 4 | 19 | I | Memory and spill | Arrow and JSON eligible | DuckDB, adapted |
| duckdb/grouping_sets_filter.test | 3 | 4 | I | Memory and spill | Arrow and JSON eligible | DuckDB, adapted |
| duckdb/grouping_sets_repeated_term.test | 7 | 52 | I | Memory and spill | Arrow and JSON eligible | DuckDB, adapted |
| duckdb/multiple_grouping_sets.test | 5 | 18 | I | Memory and spill | Arrow and JSON eligible | DuckDB, adapted |
| duckdb/non_inner_decorrelation_regressions.test | 10 | 34 | IT | Memory and spill | Arrow and JSON eligible | DuckDB, adapted |
| duckdb/pair_dependent_full_outer_join_subquery.test | 79 | 37 | IT | Memory and spill | Arrow and JSON eligible | DuckDB, adapted |
| duckdb/pair_dependent_outer_reference_subquery.test | 14 | 20 | IT | Memory and spill | Arrow and JSON eligible | DuckDB, adapted |
| duckdb/rollup.test | 6 | 8 | I | Memory and spill | Arrow and JSON eligible | DuckDB, adapted |
| duckdb/semijoin.test | 11 | 17 | I | Memory and spill | Arrow and JSON eligible | DuckDB, adapted |
| duckdb/test_asof_join_filter_pushdown.test | 4 | 8 | IT | Memory and spill | Arrow and JSON eligible | DuckDB |
| duckdb/test_asof_join_not_distinct_predicate.test | 5 | 5 | I | Memory and spill | Arrow and JSON eligible | DuckDB, adapted |
| duckdb/test_asof_join_nulls.test | 5 | 5 | I | Memory and spill | Arrow and JSON eligible | DuckDB, adapted |
| duckdb/test_full_outer_join.test | 6 | 4 | IT | Memory and spill | Arrow and JSON eligible | DuckDB, adapted |
| duckdb/test_group_by_index_named_alias.test | 22 | 35 | I | Memory and spill | Arrow and JSON eligible | DuckDB, adapted |
| duckdb/test_join_always_true_conditions.test | 7 | 11 | I | Memory and spill | Arrow and JSON eligible | DuckDB |
| duckdb/test_semianti_join_filter_pushdown.test | 5 | 10 | I | Memory and spill | Arrow and JSON eligible | DuckDB |
| duckdb/test_simple_filter.test | 2 | 7 | I | Memory and spill | Arrow and JSON eligible | DuckDB, adapted |
| duckdb/test_window_exclude.test | 6 | 44 | IT | Memory and spill | Arrow and JSON eligible | DuckDB, adapted |
| duckdb/test_window_filter.test | 13 | 17 | I | Memory and spill | Arrow and JSON eligible | DuckDB, adapted |
| duckdb/test_window_groups.test | 3 | 168 | I | Memory and spill | Arrow and JSON eligible | DuckDB |
| duckdb/test_window_rows.test | 6 | 32 | I | Memory and spill | Arrow and JSON eligible | DuckDB |
| duckdb/test_window_value_edges.test | 4 | 27 | I | Memory and spill | Arrow and JSON eligible | DuckDB, adapted |
| evidence/in1.test | 29 | 187 | I | Memory and spill | Arrow and JSON eligible | Mirror |
| evidence/in2.test | 9 | 45 | I | Memory and spill | Arrow and JSON eligible | Mirror |
| evidence/slt_lang_aggfunc.test | 13 | 67 | IRT | Memory and spill | Arrow and JSON eligible | Adapted |
| evidence/slt_lang_createview.test | 23 | 2 | I | Memory and spill | Arrow and JSON eligible | Mirror |
| evidence/slt_lang_dropindex.test | 8 | 0 | — | Memory and spill | Arrow and JSON eligible | Mirror |
| evidence/slt_lang_droptable.test | 12 | 0 | — | Memory and spill | Arrow and JSON eligible | Mirror |
| evidence/slt_lang_dropview.test | 11 | 2 | I | Memory and spill | Arrow and JSON eligible | Mirror |
| evidence/slt_lang_reindex.test | 7 | 0 | — | Memory and spill | Arrow and JSON eligible | Mirror |
| evidence/slt_lang_replace.test | 8 | 6 | IT | Memory and spill | Arrow and JSON eligible | Adapted |
| evidence/slt_lang_update.test | 18 | 9 | I | Memory and spill | Arrow and JSON eligible | Mirror |
| exact_numeric.test | 2 | 2 | DI | Memory and spill | Arrow and JSON eligible | Local |
| expect_rules.test | 45 | 60 | IT | Memory and spill | Arrow and JSON eligible | Local |
| expect_schema.test | 12 | 0 | — | Memory and spill | Arrow and JSON eligible | Local |
| expressions.test | 2 | 5 | IT | Memory and spill | Arrow and JSON eligible | Local |
| functions.test | 2 | 9 | IRT | Memory and spill | Arrow and JSON eligible | Local |
| fuzzy_logic.test | 2 | 8 | IT | Memory and spill | Arrow and JSON eligible | Local |
| generators.test | 6 | 9 | IT | Memory and spill | Arrow and JSON eligible | Local |
| groupby.test | 2 | 5 | IT | Memory and spill | Arrow and JSON eligible | Local |
| index/between/1/slt_good_0.test | 22 | 10000 | I | Memory (index lane) | — | Mirror |
| index/between/10/slt_good_0.test | 33 | 10000 | I | Memory (index lane) | — | Mirror |
| index/between/10/slt_good_1.test | 29 | 10000 | I | Memory (index lane) | — | Mirror |
| index/between/10/slt_good_2.test | 32 | 10000 | I | Memory (index lane) | — | Mirror |
| index/between/10/slt_good_3.test | 32 | 10000 | I | Memory (index lane) | — | Mirror |
| index/between/10/slt_good_4.test | 32 | 10000 | I | Memory (index lane) | — | Mirror |
| index/between/10/slt_good_5.test | 31 | 10000 | I | Memory (index lane) | — | Mirror |
| index/between/100/slt_good_0.test | 123 | 10000 | I | Memory (index lane) | — | Mirror |
| index/between/100/slt_good_1.test | 125 | 10000 | I | Memory (index lane) | — | Mirror |
| index/between/100/slt_good_2.test | 121 | 10000 | I | Memory (index lane) | — | Mirror |
| index/between/100/slt_good_3.test | 121 | 10000 | I | Memory (index lane) | — | Mirror |
| index/between/100/slt_good_4.test | 125 | 10000 | I | Memory (index lane) | — | Mirror |
| index/between/1000/slt_good_0.test | 1021 | 2771 | I | Memory (index lane) | — | Mirror |
| index/commute/10/slt_good_0.test | 34 | 10000 | I | Memory (index lane) | — | Mirror |
| index/commute/10/slt_good_1.test | 30 | 10000 | I | Memory (index lane) | — | Mirror |
| index/commute/10/slt_good_10.test | 32 | 4229 | I | Memory (index lane) | — | Mirror |
| index/commute/10/slt_good_11.test | 32 | 10000 | I | Memory (index lane) | — | Mirror |
| index/commute/10/slt_good_12.test | 31 | 10000 | I | Memory (index lane) | — | Mirror |
| index/commute/10/slt_good_13.test | 32 | 10000 | I | Memory (index lane) | — | Mirror |
| index/commute/10/slt_good_14.test | 32 | 10000 | I | Memory (index lane) | — | Mirror |
| index/commute/10/slt_good_15.test | 30 | 10000 | I | Memory (index lane) | — | Mirror |
| index/commute/10/slt_good_16.test | 32 | 10000 | I | Memory (index lane) | — | Mirror |
| index/commute/10/slt_good_17.test | 31 | 10000 | I | Memory (index lane) | — | Mirror |
| index/commute/10/slt_good_18.test | 34 | 10000 | I | Memory (index lane) | — | Mirror |
| index/commute/10/slt_good_19.test | 31 | 10000 | I | Memory (index lane) | — | Mirror |
| index/commute/10/slt_good_2.test | 33 | 10004 | I | Memory (index lane) | — | Mirror |
| index/commute/10/slt_good_20.test | 32 | 10000 | I | Memory (index lane) | — | Mirror |
| index/commute/10/slt_good_21.test | 30 | 10000 | I | Memory (index lane) | — | Mirror |
| index/commute/10/slt_good_22.test | 33 | 10000 | I | Memory (index lane) | — | Mirror |
| index/commute/10/slt_good_23.test | 33 | 10000 | I | Memory (index lane) | — | Mirror |
| index/commute/10/slt_good_24.test | 33 | 10000 | I | Memory (index lane) | — | Mirror |
| index/commute/10/slt_good_25.test | 30 | 10000 | I | Memory (index lane) | — | Mirror |
| index/commute/10/slt_good_26.test | 31 | 10000 | I | Memory (index lane) | — | Mirror |
| index/commute/10/slt_good_27.test | 33 | 10000 | I | Memory (index lane) | — | Mirror |
| index/commute/10/slt_good_28.test | 33 | 10000 | I | Memory (index lane) | — | Mirror |
| index/commute/10/slt_good_29.test | 32 | 10000 | I | Memory (index lane) | — | Mirror |
| index/commute/10/slt_good_3.test | 32 | 10000 | I | Memory (index lane) | — | Mirror |
| index/commute/10/slt_good_30.test | 32 | 10000 | I | Memory (index lane) | — | Mirror |
| index/commute/10/slt_good_31.test | 33 | 10000 | I | Memory (index lane) | — | Mirror |
| index/commute/10/slt_good_32.test | 32 | 10000 | I | Memory (index lane) | — | Mirror |
| index/commute/10/slt_good_33.test | 34 | 10000 | I | Memory (index lane) | — | Mirror |
| index/commute/10/slt_good_34.test | 32 | 10000 | I | Memory (index lane) | — | Mirror |
| index/commute/10/slt_good_4.test | 30 | 10000 | I | Memory (index lane) | — | Mirror |
| index/commute/10/slt_good_5.test | 32 | 10000 | I | Memory (index lane) | — | Mirror |
| index/commute/10/slt_good_6.test | 36 | 10000 | I | Memory (index lane) | — | Mirror |
| index/commute/10/slt_good_7.test | 34 | 10000 | I | Memory (index lane) | — | Mirror |
| index/commute/10/slt_good_8.test | 32 | 10000 | I | Memory (index lane) | — | Mirror |
| index/commute/10/slt_good_9.test | 34 | 10000 | I | Memory (index lane) | — | Mirror |
| index/commute/100/slt_good_0.test | 122 | 10000 | I | Memory (index lane) | — | Mirror |
| index/commute/100/slt_good_1.test | 120 | 10000 | I | Memory (index lane) | — | Mirror |
| index/commute/100/slt_good_10.test | 124 | 10000 | I | Memory (index lane) | — | Mirror |
| index/commute/100/slt_good_11.test | 123 | 10000 | I | Memory (index lane) | — | Mirror |
| index/commute/100/slt_good_12.test | 123 | 10000 | I | Memory (index lane) | — | Mirror |
| index/commute/100/slt_good_2.test | 123 | 10000 | I | Memory (index lane) | — | Mirror |
| index/commute/100/slt_good_3.test | 121 | 10000 | I | Memory (index lane) | — | Mirror |
| index/commute/100/slt_good_4.test | 124 | 10000 | I | Memory (index lane) | — | Mirror |
| index/commute/100/slt_good_5.test | 121 | 10000 | I | Memory (index lane) | — | Mirror |
| index/commute/100/slt_good_6.test | 122 | 10000 | I | Memory (index lane) | — | Mirror |
| index/commute/100/slt_good_7.test | 123 | 10000 | I | Memory (index lane) | — | Mirror |
| index/commute/100/slt_good_8.test | 122 | 10000 | I | Memory (index lane) | — | Mirror |
| index/commute/100/slt_good_9.test | 123 | 10000 | I | Memory (index lane) | — | Mirror |
| index/commute/1000/slt_good_0.test | 1021 | 3720 | I | Memory (index lane) | — | Mirror |
| index/commute/1000/slt_good_1.test | 1021 | 9562 | I | Memory (index lane) | — | Mirror |
| index/commute/1000/slt_good_2.test | 1021 | 10000 | I | Memory (index lane) | — | Mirror |
| index/commute/1000/slt_good_3.test | 1025 | 10000 | I | Memory (index lane) | — | Mirror |
| index/delete/1/slt_good_0.test | 7146 | 3761 | I | Memory (index lane) | — | Mirror |
| index/delete/10/slt_good_0.test | 6476 | 4254 | I | Memory (index lane) | — | Mirror |
| index/delete/10/slt_good_1.test | 6515 | 4259 | I | Memory (index lane) | — | Mirror |
| index/delete/10/slt_good_2.test | 5625 | 3765 | I | Memory (index lane) | — | Mirror |
| index/delete/10/slt_good_3.test | 6204 | 3861 | I | Memory (index lane) | — | Mirror |
| index/delete/10/slt_good_4.test | 6584 | 4015 | I | Memory (index lane) | — | Mirror |
| index/delete/10/slt_good_5.test | 6182 | 4171 | I | Memory (index lane) | — | Mirror |
| index/delete/100/slt_good_0.test | 8024 | 3121 | I | Memory (index lane) | — | Mirror |
| index/delete/100/slt_good_1.test | 8280 | 2615 | I | Memory (index lane) | — | Mirror |
| index/delete/100/slt_good_2.test | 8071 | 2962 | I | Memory (index lane) | — | Mirror |
| index/delete/100/slt_good_3.test | 8205 | 2737 | I | Memory (index lane) | — | Mirror |
| index/delete/1000/slt_good_0.test | 11493 | 431 | I | Memory (index lane) | — | Mirror |
| index/delete/1000/slt_good_1.test | 11467 | 371 | I | Memory (index lane) | — | Mirror |
| index/delete/10000/slt_good_0.test | 20145 | 202 | I | Memory (index lane) | — | Mirror |
| index/in/10/slt_good_0.test | 30 | 10005 | I | Memory (index lane) | — | Mirror |
| index/in/10/slt_good_1.test | 31 | 10005 | I | Memory (index lane) | — | Mirror |
| index/in/10/slt_good_2.test | 30 | 10005 | I | Memory (index lane) | — | Mirror |
| index/in/10/slt_good_3.test | 32 | 10005 | I | Memory (index lane) | — | Mirror |
| index/in/10/slt_good_4.test | 33 | 10005 | I | Memory (index lane) | — | Mirror |
| index/in/10/slt_good_5.test | 33 | 10005 | I | Memory (index lane) | — | Mirror |
| index/in/100/slt_good_0.test | 123 | 10005 | I | Memory (index lane) | — | Mirror |
| index/in/100/slt_good_1.test | 122 | 10005 | I | Memory (index lane) | — | Mirror |
| index/in/100/slt_good_2.test | 123 | 10005 | I | Memory (index lane) | — | Mirror |
| index/in/100/slt_good_3.test | 121 | 10005 | I | Memory (index lane) | — | Mirror |
| index/in/100/slt_good_4.test | 122 | 10005 | I | Memory (index lane) | — | Mirror |
| index/in/1000/slt_good_0.test | 1023 | 10005 | I | Memory (index lane) | — | Mirror |
| index/in/1000/slt_good_1.test | 1019 | 10005 | I | Memory (index lane) | — | Mirror |
| index/orderby/10/slt_good_0.test | 33 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby/10/slt_good_1.test | 34 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby/10/slt_good_10.test | 31 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby/10/slt_good_11.test | 33 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby/10/slt_good_12.test | 33 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby/10/slt_good_13.test | 31 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby/10/slt_good_14.test | 33 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby/10/slt_good_15.test | 32 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby/10/slt_good_16.test | 30 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby/10/slt_good_17.test | 34 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby/10/slt_good_18.test | 33 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby/10/slt_good_19.test | 32 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby/10/slt_good_2.test | 31 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby/10/slt_good_20.test | 32 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby/10/slt_good_21.test | 33 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby/10/slt_good_22.test | 32 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby/10/slt_good_23.test | 33 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby/10/slt_good_24.test | 31 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby/10/slt_good_25.test | 33 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby/10/slt_good_3.test | 31 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby/10/slt_good_4.test | 32 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby/10/slt_good_5.test | 31 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby/10/slt_good_6.test | 28 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby/10/slt_good_7.test | 32 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby/10/slt_good_8.test | 31 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby/10/slt_good_9.test | 30 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby/100/slt_good_0.test | 121 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby/100/slt_good_1.test | 120 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby/100/slt_good_2.test | 122 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby/100/slt_good_3.test | 120 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby/1000/slt_good_0.test | 1023 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby_nosort/10/slt_good_0.test | 33 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby_nosort/10/slt_good_1.test | 31 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby_nosort/10/slt_good_10.test | 31 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby_nosort/10/slt_good_11.test | 32 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby_nosort/10/slt_good_12.test | 31 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby_nosort/10/slt_good_13.test | 33 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby_nosort/10/slt_good_14.test | 32 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby_nosort/10/slt_good_15.test | 34 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby_nosort/10/slt_good_16.test | 33 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby_nosort/10/slt_good_17.test | 30 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby_nosort/10/slt_good_18.test | 30 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby_nosort/10/slt_good_19.test | 33 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby_nosort/10/slt_good_2.test | 32 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby_nosort/10/slt_good_20.test | 33 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby_nosort/10/slt_good_21.test | 32 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby_nosort/10/slt_good_22.test | 34 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby_nosort/10/slt_good_23.test | 31 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby_nosort/10/slt_good_24.test | 34 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby_nosort/10/slt_good_25.test | 32 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby_nosort/10/slt_good_26.test | 33 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby_nosort/10/slt_good_27.test | 31 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby_nosort/10/slt_good_28.test | 32 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby_nosort/10/slt_good_29.test | 30 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby_nosort/10/slt_good_3.test | 31 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby_nosort/10/slt_good_30.test | 32 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby_nosort/10/slt_good_31.test | 32 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby_nosort/10/slt_good_32.test | 32 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby_nosort/10/slt_good_33.test | 30 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby_nosort/10/slt_good_34.test | 32 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby_nosort/10/slt_good_35.test | 29 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby_nosort/10/slt_good_36.test | 32 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby_nosort/10/slt_good_37.test | 32 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby_nosort/10/slt_good_38.test | 32 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby_nosort/10/slt_good_39.test | 32 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby_nosort/10/slt_good_4.test | 33 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby_nosort/10/slt_good_5.test | 32 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby_nosort/10/slt_good_6.test | 33 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby_nosort/10/slt_good_7.test | 32 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby_nosort/10/slt_good_8.test | 34 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby_nosort/10/slt_good_9.test | 35 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby_nosort/100/slt_good_0.test | 123 | 10026 | I | Memory (index lane) | — | Mirror |
| index/orderby_nosort/100/slt_good_1.test | 121 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby_nosort/100/slt_good_2.test | 122 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby_nosort/100/slt_good_3.test | 123 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby_nosort/100/slt_good_4.test | 121 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby_nosort/100/slt_good_5.test | 122 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby_nosort/100/slt_good_6.test | 124 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby_nosort/1000/slt_good_0.test | 1020 | 10020 | I | Memory (index lane) | — | Mirror |
| index/orderby_nosort/1000/slt_good_1.test | 1023 | 10020 | I | Memory (index lane) | — | Mirror |
| index/random/10/slt_good_0.test | 32 | 12140 | I | Memory (index lane) | — | Mirror |
| index/random/10/slt_good_1.test | 34 | 12255 | I | Memory (index lane) | — | Mirror |
| index/random/10/slt_good_10.test | 34 | 12195 | I | Memory (index lane) | — | Mirror |
| index/random/10/slt_good_11.test | 31 | 12220 | I | Memory (index lane) | — | Mirror |
| index/random/10/slt_good_12.test | 33 | 12185 | I | Memory (index lane) | — | Mirror |
| index/random/10/slt_good_13.test | 32 | 12220 | I | Memory (index lane) | — | Mirror |
| index/random/10/slt_good_14.test | 31 | 12130 | I | Memory (index lane) | — | Adapted |
| index/random/10/slt_good_2.test | 34 | 12090 | I | Memory (index lane) | — | Mirror |
| index/random/10/slt_good_3.test | 34 | 12120 | I | Memory (index lane) | — | Mirror |
| index/random/10/slt_good_4.test | 33 | 12205 | I | Memory (index lane) | — | Adapted |
| index/random/10/slt_good_5.test | 34 | 11835 | I | Memory (index lane) | — | Mirror |
| index/random/10/slt_good_6.test | 34 | 12010 | I | Memory (index lane) | — | Mirror |
| index/random/10/slt_good_7.test | 31 | 12040 | I | Memory (index lane) | — | Mirror |
| index/random/10/slt_good_8.test | 32 | 12085 | I | Memory (index lane) | — | Mirror |
| index/random/10/slt_good_9.test | 31 | 12060 | I | Memory (index lane) | — | Mirror |
| index/random/100/slt_good_0.test | 123 | 11905 | I | Memory (index lane) | — | Mirror |
| index/random/100/slt_good_1.test | 123 | 12055 | I | Memory (index lane) | — | Mirror |
| index/random/1000/slt_good_0.test | 1022 | 1280 | I | Memory (index lane) | — | Mirror |
| index/random/1000/slt_good_1.test | 1021 | 40 | I | Memory (index lane) | — | Mirror |
| index/random/1000/slt_good_2.test | 1022 | 5 | I | Memory (index lane) | — | Mirror |
| index/random/1000/slt_good_3.test | 1023 | 10 | I | Memory (index lane) | — | Mirror |
| index/random/1000/slt_good_4.test | 1022 | 15 | I | Memory (index lane) | — | Mirror |
| index/random/1000/slt_good_5.test | 1023 | 3980 | I | Memory (index lane) | — | Mirror |
| index/random/1000/slt_good_6.test | 1021 | 11930 | I | Memory (index lane) | — | Mirror |
| index/random/1000/slt_good_7.test | 1022 | 11990 | I | Memory (index lane) | — | Mirror |
| index/random/1000/slt_good_8.test | 1022 | 4609 | I | Memory (index lane) | — | Mirror |
| index/view/10/slt_good_0.test | 0 | 0 | — | Excluded | — | Mirror |
| index/view/10/slt_good_1.test | 4293 | 3907 | I | Memory (index lane) | — | Mirror |
| index/view/10/slt_good_2.test | 4411 | 4017 | I | Memory (index lane) | — | Mirror |
| index/view/10/slt_good_3.test | 4052 | 3687 | I | Memory (index lane) | — | Mirror |
| index/view/10/slt_good_4.test | 4534 | 4127 | I | Memory (index lane) | — | Mirror |
| index/view/10/slt_good_5.test | 4355 | 3962 | I | Memory (index lane) | — | Mirror |
| index/view/10/slt_good_6.test | 3693 | 3357 | I | Memory (index lane) | — | Mirror |
| index/view/10/slt_good_7.test | 4174 | 3797 | I | Memory (index lane) | — | Mirror |
| index/view/100/slt_good_0.test | 4684 | 4182 | I | Memory (index lane) | — | Mirror |
| index/view/100/slt_good_1.test | 4320 | 3852 | I | Memory (index lane) | — | Mirror |
| index/view/100/slt_good_2.test | 4441 | 3962 | I | Memory (index lane) | — | Mirror |
| index/view/100/slt_good_3.test | 3840 | 3412 | I | Memory (index lane) | — | Mirror |
| index/view/100/slt_good_4.test | 4201 | 3742 | I | Memory (index lane) | — | Mirror |
| index/view/100/slt_good_5.test | 4440 | 3962 | I | Memory (index lane) | — | Mirror |
| index/view/1000/slt_good_0.test | 4501 | 3192 | I | Memory (index lane) | — | Mirror |
| index/view/10000/slt_good_0.test | 10380 | 332 | I | Memory (index lane) | — | Mirror |
| insert.test | 19 | 11 | IT | Memory and spill | Arrow and JSON eligible | Local |
| join.test | 18 | 8 | IT | Memory and spill | Arrow and JSON eligible | Local |
| join_ambiguous_name.test | 19 | 8 | I | Memory and spill | Arrow and JSON eligible | Local |
| join_method_and_aggregate_paths.test | 6 | 79 | IRT | Memory and spill | Arrow and JSON eligible | Local |
| join_using.test | 27 | 51 | IT | Memory and spill | Arrow and JSON eligible | Local |
| json_xml.test | 6 | 12 | IT | Memory and spill | Arrow and JSON eligible | Local |
| language_extensions.test | 9 | 31 | IRT | Memory and spill | Arrow and JSON eligible | Local |
| lateral.test | 5 | 12 | IT | Memory and spill | Arrow and JSON eligible | Local |
| match_recognize.test | 8 | 4 | IT | Memory and spill | Arrow and JSON eligible | Local |
| merge.test | 27 | 13 | IT | Memory and spill | Arrow and JSON eligible | Local |
| mini_select1.test | 31 | 2 | I | Memory and spill | Arrow and JSON eligible | Local excerpt |
| multi_pass_sort.test | 0 | 1 | I | Memory and spill | Arrow and JSON eligible | Local |
| named_window.test | 4 | 5 | IT | Memory and spill | Arrow and JSON eligible | Local |
| null_edge_cases.test | 4 | 13 | IT | Memory and spill | Arrow and JSON eligible | Local |
| null_semantics_regressions.test | 12 | 16 | IRT | Memory and spill | Arrow and JSON eligible | Local |
| nulls.test | 2 | 8 | I | Memory and spill | Arrow and JSON eligible | Local |
| obscure_features.test | 13 | 20 | IT | Memory and spill | Arrow and JSON eligible | Local |
| path_list_error_functions.test | 11 | 33 | IT | Memory and spill | Arrow and JSON eligible | Local |
| pivot_unpivot.test | 4 | 2 | IT | Memory and spill | Arrow and JSON eligible | Local |
| qualify.test | 4 | 10 | I | Memory and spill | Arrow and JSON eligible | Local |
| quantified_subquery.test | 7 | 26 | I | Memory and spill | Arrow and JSON eligible | Local |
| query_clause_coverage.test | 16 | 62 | IT | Memory and spill | Arrow and JSON eligible | Local |
| scalar_function_coverage.test | 6 | 52 | IRT | Memory and spill | Arrow and JSON eligible | Local |
| script_statement_coverage.test | 157 | 73 | IT | Memory and spill | Arrow and JSON eligible | Local |
| set_all_and_ties.test | 11 | 31 | I | Memory and spill | Arrow and JSON eligible | Local |
| set_operations.test | 14 | 16 | I | Memory and spill | Arrow and JSON eligible | Local |
| standard_library_boundaries.test | 2 | 21 | IRT | Memory and spill | Arrow and JSON eligible | Local |
| star_join.test | 7 | 6 | I | Memory and spill | Arrow and JSON eligible | Local |
| statistical_functions.test | 2 | 87 | IRT | Memory and spill | Arrow and JSON eligible | Local |
| string_functions.test | 2 | 15 | IT | Memory and spill | Arrow and JSON eligible | Local |
| subquery.test | 7 | 9 | IT | Memory and spill | Arrow and JSON eligible | Local |
| table_rules.test | 135 | 27 | IT | Memory and spill | Arrow and JSON eligible | Local |
| temp_table_window_regression.test | 2 | 2 | I | Memory and spill | Arrow and JSON eligible | Local |
| temporal_same_type.test | 4 | 12 | IT | Memory and spill | Arrow and JSON eligible | Local |
| text_and_document_functions.test | 20 | 81 | IT | Memory and spill | Arrow and JSON eligible | Local |
| text_spaces.test | 19 | 49 | I | Memory and spill | Arrow and JSON eligible | Local |
| transform.test | 96 | 33 | IRT | Memory and spill | Arrow and JSON eligible | Local |
| type_coercion.test | 2 | 21 | IRT | Memory and spill | Arrow and JSON eligible | Local |
| type_limits.test | 61 | 42 | IT | Memory and spill | Arrow and JSON eligible | Local |
| type_names.test | 150 | 84 | T | Memory and spill | Arrow and JSON eligible | Local |
| uuid_logical_type.test | 7 | 15 | IT | Memory and spill | Arrow and JSON eligible | Local |
| wait_and_while.test | 10 | 3 | I | Memory and spill | Arrow and JSON eligible | Local |
| watermark.test | 6 | 6 | I | Memory and spill | Arrow and JSON eligible | Local |
| whole_decimal_arguments.test | 1 | 10 | IRT | Memory and spill | Arrow and JSON eligible | Local |
| window.test | 4 | 10 | IT | Memory and spill | Arrow and JSON eligible | Local |
| window_ignore_nulls.test | 8 | 28 | I | Memory and spill | Arrow and JSON eligible | Local |
| with_in_query_expression.test | 3 | 10 | I | Memory and spill | Arrow and JSON eligible | Local |
| xmltable_columns.test | 3 | 8 | IRT | Memory and spill | Arrow and JSON eligible | Local |
