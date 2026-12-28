# Changelog

All notable changes to ETL-SQL are documented here. This project follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/) conventions.

## Versioning Policy

Version numbers follow [Semantic Versioning 2.0.0](https://semver.org/).
- **Pre-1.0.0 (`0.y.z`):** The engine runtime is in active development. Minor version increments (e.g., `v0.13.0` to `v0.14.0`) may introduce breaking changes or syntax deprecations, which are formally cataloged in [BREAKING_CHANGES.md](BREAKING_CHANGES.md). Patch version increments (e.g., `v0.14.1`) are strictly reserved for backwards-compatible bug fixes.
- **Production (`1.0.0` and beyond):** Upon reaching `1.0.0`, the public API, syntax grammar, and execution behaviors are considered stable. Breaking changes will only occur on major version increments (e.g., `v2.0.0`).

---

## [Unreleased]

## [0.24.0] — 2026-12-31

### Breaking Changes

- A protected value can no longer be selected into a table or file, bound as a native SQL parameter, or shown by assigning it to an ordinary variable first. Use it to authenticate a connection or as an encryption key. To store or show a value, don't declare it protected.
- `eng.variables` shows `********` (eight characters) for a masked value. It used to show seven.
- A run that ends with `PROTECTION_CONFLICT` used to continue. Declare the caller's variable `SECRET` to run it.
- `--resume` no longer accepts an edited script or a session saved before v0.24.0. Start a new run.
- A child script's protected variable no longer masks a caller's own variable that only shares its name.
- `gen-script` now enforces the published specification shape. It rejects mixed single- and multi-dataset fields, empty `datasets`, a missing column `nullable`, explicit JSON nulls, invalid enums or empty rules, and templates with syntax errors before it writes any file. See `BREAKING_CHANGES.md` (`SDD2` in the specification schema, `PipelineGenerator`, and `spec-driven-development.md`).
- Browser report manifests no longer carry `nativeSvg` for a chart that also has a `renderPlan`. Portal, ReportPlayer, Studio and VS Code paint those charts from the plan; PDF export and designer snapshots still use the server SVG (`BrowserDeliveryProjection.cs`, `studio-data.ts`, `pages/studio.ts`, `ReportTab.tsx`, `ManifestBuilder.cs`, and `BrowserDeliveryCompatBreakTests`).

### Added

- Added per-target write-outcome metrics `ROWS_WRITTEN(<target>)` and `ROWS_QUARANTINED(<target>)` to `ASSERT JOB` with fully qualified target references, pure target identity resolution (`#stg` distinct from `stg`, distinct connections preserved), and fail-closed evaluation (`observed zero`, `unevaluated:unobserved`, `unevaluated:pending`, `unevaluated:unknown`) (#166).
- Added per-source commit/rollback outcome transitions in `TransactionManager`, counting in-engine `MERGE` inserts only, attributing persisted quarantine rows to the intended destination while keeping rejected vs. persisted distinct, excluding replay runs and `WHAT IF` dry runs from `HISTORICAL` baselines, and deferring acknowledgment-only streaming sinks from initial `ROWS_WRITTEN`.
- Added read-only per-target write outcome summaries to CLI `--quality-summary` and `--output-json` (`targetWrites`), plus a lint warning (`AssertJobWriteMetricInTransaction`) when write metrics are placed inside an open `BEGIN TRANSACTION` block.
- **Release archives include an offline quick reference (#195).** `docs/QUICK-REFERENCE.md` in each ZIP holds the quickstart, the command list and how to use the built-in `HELP`, for machines without network access. It is generated from the documentation of the same release.
- Assign a single native result row to declared variables by position. Use `INTO #summary (@wm, @cnt)` to retain the table or `INTO _ (@wm, @cnt)` to keep only the values.
- Capture several rowsets from a native SQL block, remote dynamic query or database procedure into ordered temporary tables. Use `_` to skip a rowset. If a query or staged write fails, existing capture tables keep their contents.
- Oracle connections have the option `DBMS_OUTPUT = TRUE`. It logs what native statements and procedures write with `DBMS_OUTPUT`, also when the statement fails afterwards. (#218)
- MySQL warnings from native statements, procedures and pushed-down queries appear in the output of the run and in the job history, with the values masked. (#218)
- `LINEAGE_NAME` on a connection. Lineage shows this name instead of the server and database, in reports, OpenLineage exports, the history and the Portal. Scripts that use different aliases for one database connect if they use the same name. There is a warning if the name shows the server or looks like a connection string, and an encrypted or protected value is an error. (#266)
- SFTP connections can require post-quantum key exchange with `REQUIRE_PQ_KEX = ON`. (#289)
- The editor, the Portal and the check before a run now warn about what `UPDATE`, `DELETE`, `MERGE`, `SELECT INTO` and `TRANSFORM` will do to their destination. The warning says if the connection cannot do it, if all rows are rewritten, or if a failed run can lose the old rows. (#343)
- Reading a SQLite column that holds a value of another kind than it declares gives the notice `SQLITE_TYPE_MISMATCH`, such as text or a fraction in an `INTEGER` column. It names the columns, the kinds of value and how many there are, but not the values. The values themselves are not changed. (#350)
- `EXCLUDE`, `REPLACE` and `RENAME` also work for the star of one table: `SELECT o.*, c.* EXCLUDE (id) …`. (#353)
- `IDENTITY` generates numbers in temp tables, with an optional start and step: `IDENTITY(100, 5)`. Before, the column stayed `NULL` without an error. The column is now `NOT NULL`. (#357)
- `GROUPING(column)` returns 1 in the rows where `ROLLUP`, `CUBE` or `GROUPING SETS` left the column out, and 0 in the others. (#360)
- The editor points out a `GROUP BY` name that is a column and also the alias of another expression. (#396)
- `CEIL`, `LN`, `POW`, `QUOTIENT`, `TRUNCATE(number, decimals)`, `HOUR`, `MINUTE`, `SECOND`, `DATETRUNC`, `RANDOM`, `RANDOM_INT`, `RANDOM_DECIMAL`, `LISTAGG` and `MEDIAN`. Each had a reference page, but the engine did not have it. The pages of `PARSE` and `TRY_PARSE` are gone, because these functions never existed; use `CAST` and `TRY_CAST`. A database that does not have one of these functions is not sent the query; the engine runs it. (#403)
- `FIRST_VALUE`, `LAST_VALUE`, `NTH_VALUE`, `LAG` and `LEAD` accept `IGNORE NULLS` and `RESPECT NULLS` before `OVER`. `LAST_VALUE(x) IGNORE NULLS` fills a gap with the last known value. (#410)
- `EXCEPT ALL` and `INTERSECT ALL` keep duplicates, and `UNION`, `EXCEPT` and `INTERSECT` accept `DISTINCT`. (#410)
- `FETCH FIRST n ROWS WITH TIES` also returns the rows that are equal to the last one. `FETCH FIRST ROW ONLY` takes one row. (#410)
- Comparisons accept `ANY`, `SOME` and `ALL` with a subquery, as in `price > ALL (SELECT ...)`. (#410)
- Joins accept `USING (column, ...)` and `NATURAL`. The shared column is in the result once. (#410)
- `FROM` accepts a comma after a join, such as `FROM a JOIN b ON a.id = b.id, c`. (#468)
- Select files from nested directories with `SUBFOLDERS = ON` on a named `DIRECTORY` connection. The default is `OFF` (#474).
- Added a first-session usability scorecard and deployment checks for contributors.
- Academy 002 shows how to quarantine an invalid order and verify a corrected import. The onboarding guide links familiar tools to first exercises and expected results (#487, #488).
- File connections encrypt with a PGP key (`PGP_KEY`), sign files (`SIGNING_KEY`) and check who signed them (`VERIFY_KEY`). The PGP options of `ENCRYPT FILE` work there too, and with `PASSWORD`. (#539)
- `etl-sql skill` prints the ETL-SQL skill for coding agents, and `etl-sql skill --install <dir>`
  installs it as `<dir>/etl-sql/SKILL.md`. The skill tells an agent when to reach for ETL-SQL, the
  patterns that run as written (MOCKDB quality gates, CSV to SQLite with lineage, `WHAT_IF` dry
  runs), and the safety rules to follow. An installed copy that differs is replaced only with
  `--force`. The repository root also carries an `llms.txt` index of the docs and cookbooks.
- **Discoverability by Design**: Added as the ninth ETL-SQL product philosophy pillar in `GOALS.md`, aligned `README.md`, and implemented a shared Markdown-first help and declaration resolution layer (`AuthoritativeHelpResolver`, `ScriptDeclarationIndex`) across `HELP`, Language Server hover, TUI contextual help, and Studio Desktop/Portal hover.
- **Prefix discovery in `HELP`**: `HELP <prefix>` and category-scoped `HELP <category> <prefix>` now fall back to case-insensitive prefix matching when no exact match exists — displaying a unique match directly or printing a grouped, sorted, deduplicated candidate list (capped at 30 with total count) with exact `HELP` commands.
- **Embedded `SET` command reference pages**: All `docs/reference/set-commands/set-*.md` pages are now embedded in `ETL-SQL.Core` so `HELP SET <option>` and `HELP <option>` (such as `HELP BATCHSIZE` and `HELP SET DATEFORMAT`) resolve directly from authoritative Markdown.
- **FLATFILE `BOM` option (#165).** `BOM = 'OFF'` writes a `UTF8`, `UTF16` or `UTF32` file without
  a byte order mark. Readers that do not expect one, such as Python's `csv` module opened with
  `encoding='utf-8'`, no longer see the first header as `﻿id`. The default stays `ON`, so existing
  output is unchanged. Appending never adds a second mark, compressed and transactional writes
  follow the option, and reading still recognizes and skips a byte order mark.
- **`TRUE`/`FALSE` in `EXPECT` rules (#167).** `EXPECT = FALSE`, `EXPECT = TRUE` and `TRUE`/`FALSE`
  entries in `EXPECT IN (…)` and `NOT IN (…)` no longer fail at parse time. Before, they needed
  `EXPECT EXPR col = FALSE`. A boolean entry keeps exactly the rows the matching `EXPR` predicate
  keeps: a boolean or text such as `'false'` or `'OFF'` matches, subject to `SET CASE_SENSITIVE`, and
  `0` or `1` does not. `NULL` still skips the rule. Ordering a boolean (`>= TRUE`) and a signed boolean stay
  refused. Stored rule text (`ColumnRuleParser`) accepts the same forms.
- **BAND nudge on a conditioned LINE.** `POSITION = NUDGE (X = ..., Y = ..., UNIT = BAND)` now works
  on a single unstacked Cartesian conditioned LINE with linear axes, `GAP` and `LINEAR`. X and Y are
  fractions of the fitted plot width and height. The path, its symbols and its captions move
  together, and the offset is recomputed when the chart is resized. Raw values, domains and
  source-owned connection styles are unchanged. AREA and ribbon BAND nudges are still rejected
  (ChartSpec v17 and PlotPlan v20 in `ChartContractVersions.cs`, `PlotPlan.cs`,
  `PlotPlanSvgRenderer.cs`, `PlotPlanTerminalRenderer.cs`, `ConnectedDecorationTests`, and
  `ConnectedMarkSvgTests`).
- **Named parameters for native blocks and `EXEC ... AT`.** `EXECUTE conn WITH (name = expr, ...) BEGIN ... END` and `EXEC (@sql) AT conn WITH (name = expr, ...)` now accept named parameter lists and bind `?name` markers case-insensitively across statements. Duplicate names, mixed positional/named lists, and `@name = expr` are parse errors; unknown `?name`, unused `WITH` entries, and positional markers (`?n`, `@pN`) in a named block fail before any SQL is sent. On PostgreSQL, a bare `?` in a named block passes through as the `jsonb`/`hstore` operator; on all other connections it is rejected. `WHAT IF` and execution logs show parameter names only, never values.
- **Named-parameter tooling.** `PushdownValidationRule` now flags unknown `?name` markers and unused `WITH` entries in literal native blocks and `EXEC (...) AT` strings as lint errors. The language server triggers completion on `?` inside named `EXECUTE ... WITH (...) BEGIN ... END` blocks to suggest declared `?name` parameters.
- Per-block `OPTION (TIMEOUT_SECONDS = n)` syntax on `EXECUTE ... BEGIN ... END` and
  `EXEC (...) AT conn` (placed after `INTO` / `WITH` and before `BEGIN`), with canonical formatter
  round-trip support (`Ast.cs`, `ExtensionParser.cs`, `AstSerializer.cs`).
- Per-call `RawSqlExecutionOptions` default interface overload on `IDatabaseSource.ExecuteRawSql`,
  applied to command timeouts on SQLite, SQL Server, PostgreSQL, MySQL, Oracle, ODBC, and Snowflake
  and job result timeouts on BigQuery.
- Governance ceiling `Engine:MaxNativeBlockTimeoutSeconds` (default `3600`), enforced before any
  SQL is sent (`DefaultThresholds.cs`, `NativeBlockOptionResolver.cs`). Documented in
  `docs/reference/statements/execution-blocks.md` and
  `docs/administration/platform/config/engine-configuration.md`.
- Opt-in `OPTION (RETRY = n)` on `EXECUTE ... BEGIN ... END` and `EXEC (...) AT conn` for
  classified transient errors: SQL Server deadlock (`1205`), PostgreSQL serialization failure
  (`SQLSTATE 40001`), and lost connections before the first row arrives (`NativeBlockOptionResolver.cs`,
  `ConnectorExceptionWrapper.cs`, `SqlServerDataSource.cs`, `PostgresDataSource.cs`,
  `MySqlDataSource.cs`).
- Refuses `OPTION (RETRY > 0)` inside `BEGIN TRANSACTION` before any SQL is sent, refuses retry
  once any row has been received, and enforces `Engine:MaxNativeBlockRetries` (default `3`).
  Documented in `docs/reference/statements/execution-blocks.md`.
- **`EXECUTE conn.schema.procedure` calls a database's stored procedure** on SQL Server,
  PostgreSQL, MySQL and Oracle. It failed with "Procedure not found" because only ETL-SQL
  procedures were looked up, although the reference showed the form. Named and positional
  arguments are bound as parameters and matched to the procedure's declared parameters; an
  `OUTPUT` argument's variable receives the final value; `INTO #t` loads the last rowset; and the
  call joins an open ETL-SQL transaction. PostgreSQL runs a procedure with `CALL` and a function
  with `SELECT * FROM`, so a set-returning function's rows can be loaded. Oracle reads no
  `REF CURSOR` rows and commits on its own (`IStoredProcedureSource`, `StoredProcedureCall.cs`,
  `ExecuteStatementHandler.cs`, `RemoteProcedureDispatchTests`, and `RemoteProcedureContractTests`
  on all four databases).
- **Tenant metering survives a ledger outage.** A scheduled attempt's counts-only metering event is
  no longer lost when the ledger refuses it. The Orchestrator keeps it in a SQLite outbox on its own
  node (`metering-outbox.db` beside its database) and replays it in order, first after 5 seconds
  and then backing off to every 5 minutes. A replay is never counted twice.
  - Events older than 7 days, or beyond 100,000 waiting, are dropped and counted.
  - `Orchestrator:MeteringOutbox` changes these limits.
  - New `etlsql.orchestrator.metering.*` metrics report failed appends, outbox traffic, drops and the
    backlog.
  - None of this can fail, retry or change a job.
- `etl-sql admin promotion import` can promote an Enterprise deployment into one tenant of a
  Shared SaaS deployment. Pass `--tenant`, the Portal bootstrap with `--portal-bootstrap`, and a
  tenant administrator's access token in `ETLSQL_PORTAL_IMPORT_TOKEN`; the token's tenant must
  match `--tenant`. Both halves are checked before anything is written, including with the new
  `--dry-run`: a collision with the tenant's own objects, a Portal object the tenant already holds,
  or a binding to a `SHARED:` connection the tenant does not own refuses the import. Imported jobs
  arrive disabled.
- `etl-sql admin tenant backup` and `etl-sql admin tenant restore` back up and restore one tenant
  of a Shared deployment.
  - **Backup** writes a split-custody pair: an encrypted data archive and a separate keys archive.
    It holds only that tenant's rows and files and no host key.
  - **Restore** puts the backup into the same tenant's empty partition on a Shared store where the
    tenant is already provisioned and its users exist. Restored jobs arrive disabled and unleased,
    and queued Portal executions are cancelled. `--dry-run` runs every check and changes nothing.
  - **Restore writes nothing and refuses when:**
    - a half is altered, or the halves come from different backups;
    - the backup is of another tenant, or the partition is not empty;
    - the target is at a different Portal schema;
    - a row's id is already used in the target;
    - a row refers to a missing user or to another tenant's row.
  - The tenant metering ledger stays with the host that ran the work. It is not backed up or
    restored, and deleting a Shared tenant keeps it.
  - This is not whole-platform disaster recovery.
- `etl-sql admin tenant import --tenant <id>` names the tenant the bundle's Orchestrator objects
  land in. Every job, schedule, notification, run and lineage row is placed in that tenant,
  whatever tenant it was exported from. Omit `--tenant` on a single-tenant (Solo, Team or
  Enterprise) target to import into that deployment's own scope.
- **Tenant import verifies and imports large content (SA34).** When a tenant bundle carries chunked
  content, import reads every chunk from the export's companion object store and checks each
  chunk's hashes, order and location, then the whole item's length and hash, before anything is
  written. A tampered, missing, reordered or misplaced chunk refuses the bundle with nothing
  applied. Verified content is written to the target's artifact storage before the Portal and
  Orchestrator halves. `admin tenant import` refuses a bundle with chunked content for now, because
  it has no option to name the companion store.
- `admin tenant import` can sign in to the target Portal with a tenant administrator's access
  token in `ETLSQL_PORTAL_IMPORT_TOKEN`. A Shared Portal refuses password sign-in, so this is how
  the Portal half of an import reaches a Shared tenant. The token's tenant must match `--tenant`;
  import refuses a mismatch before anything is read or written. Supplying both the token and
  `ETLSQL_PORTAL_IMPORT_USERNAME` is refused.
- **Gateway and storage usage are metered (SA37).** The Portal now records one usage event per
  Gateway operation and, once per UTC day, each tenant's total bytes stored across scripts,
  snapshots, datasets and maps. Both go through the same delivery path as scheduled jobs: written
  to the tenant metering ledger directly, or kept in a Portal-local outbox
  (`portal-metering-outbox.db`) during a ledger outage and replayed, so an outage delays usage
  evidence instead of losing it. Storage is billed by how much a tenant keeps, not per read or
  write. A metering pass that fails, for example while the Portal database is unreachable, is
  logged and retried on the next pass and never stops the Portal.
- Native charts are painted in the browser at the exact size of their tile, so resizing no longer letterboxes them or calls `/layout`. The painter covers BAR, HBAR, LINE, AREA, SCATTER, COMBO, PIE, DONUT, TREEMAP, WATERFALL, BOXPLOT, HEATMAP, FUNNEL and GAUGE in Portal, ReportPlayer, Studio Preview and VS Code. Authored `AXIS_FONT_SIZE`, `AXIS_TITLE_FONT_SIZE`, `AXIS_FONT_COLOR` and `DATA_LABELS` `FONT_SIZE` apply in the painter as in server SVG, SCATTER and BUBBLE scale point radii by SIZE and draw a size legend, treemap tiles show their share, and PIE and DONUT honor `LEGEND_POSITION` and `LEGEND = OFF`, otherwise placing the legend right or below from the tile shape. Forms it does not draw (point annotations, reference bands, forecast confidence and anomaly overlays, breadcrumb treemaps, micro-chart gauges, SHAPE or OPACITY encodings, offsets, range channels, JITTER/NUDGE, confidence areas, horizontal WATERFALL/BOXPLOT, violin and notched boxplots, stacked, faceted and geographic charts) keep the server SVG. On the kitchen-sink fixture, unused tile space fell from up to 71.5% to 0.3% and gzipped chart payloads shrank by about 42% (`ChartRenderPlan.cs`, `rt-chart-painter.ts`, `rt-charts.ts`, `ChartRenderPlanBuilderTests`, and `ChartPainterPilotTests`).
- Visual cards have a semantic header and body. `HEADER_POSITION = 'TOP' | 'LEFT' | 'BOTTOM' | 'NONE'`, `HEADER_BACKGROUND` and `HEADER_BORDER` style the header, and scoped `--visual-*` and `--etl-chart-*` CSS variables reach card chrome and chart marks, with static fallbacks for PDF and Markdown (`rt-visual.ts`, `rt-theme.ts`, `rt-chart-painter.ts`, and `report-runtime.css`).
- `COLLAPSE_DIRECTION = 'AUTO' | 'HORIZONTAL' | 'VERTICAL'` folds a side-column card into a vertical spine and gives its width to the neighboring visuals. Left-header cards collapse horizontally by default (`rt-visual.ts`, `rt-layout.ts`, and `report-runtime.css`).
- `CARD` and `KPI` visuals step down through Full, Compact and Micro layouts as their tile shrinks, with fluid type and no clipping (`report-runtime.css` and `FitPageSizingTests`).
- `POSITION = NUDGE (..., UNIT = EM)` works on a single unstacked Cartesian conditioned LINE, zero-baseline AREA, or ribbon AREA with linear axes, `GAP` and `LINEAR`. The path, baseline or both bounds move together with their decorations, while raw values and domains stay unchanged (ChartSpec v14–v16 and PlotPlan v17–v19 in `ChartContractVersions.cs`, `ConnectedMarkResolver.cs`, `PlotPlanSvgRenderer.cs`, `PlotPlanTerminalRenderer.cs`, `ConnectedDecorationTests`, and `ConnectedMarkSvgTests`).
- Portal paginated reports bind parameters through the guided designer: a filter column on `&filtered_<table>` in Step 2 and a data-source selector in Step 3, with no hand-written SQL (`R15` in `DesignerScriptPatcher.cs` and `StudioPaginatedJourneyTests`).
- VS Code, the TUI and desktop Studio sign in to a hosted Portal through the browser and run scripts and jobs there (`ST55`–`ST59` in `hosted-client-sign-in-and-execution.md`, `NativeClientAuthTests`, `HostedClientTests`, `WorkstationHostedTests`, and `St59HostedJobsTreeTests`).
- The Studio catalog pages through large libraries (2,500 documents verified) and refreshes after external create, rename, move and delete, recovering a document that changed while open (`ST45`–`ST46` in `StudioCatalogPagingTests` and `StudioCatalogScaleJourneyTests`).

### Changed

- The v0.24.0 migration guide covers every breaking change in the release, with backup and rollback steps. (#189)
- **`run --json` now writes only JSON to standard output (#194).** Startup lines no longer come first, so a tool can parse every line. Warnings and errors from before the script starts go to standard error.
- **The command line starts quietly (#194).** `--version` prints only the version, and the `[PROC_START]`, `[DI_READY]` and `[SCHEDULER_START]` lines appear only with `--verbose`.
- **`doctor` reports `N/A` for features that are not set up (#194).** A clean workstation no longer gets warnings about the job history database, portal or Node.js, so `doctor --strict` can pass there.
- **Breaking:** Replacing a PARQUET or XML file, for example with `SELECT … INTO`, keeps the old file until the new one is complete. A load that failed or was cancelled part way used to leave it empty or partly written. The new file now has the query's columns; PARQUET used to fit the rows to the old file's columns. A value that a PARQUET column's old type can't hold exactly is never rounded. (#260)
- Replacing a PostgreSQL, SQL Server, MySQL (InnoDB), Oracle or ODBC table, or Neo4j nodes or relationships, keeps the previous rows until the new result is committed. A load that failed or was cancelled part way used to leave the table empty or partly filled. (#260)
- **Breaking:** After an error that makes SQL Server end the transaction, later statements fail until `ROLLBACK`. They used to be saved outside the transaction. The same now applies after a MySQL deadlock. (#260)
- **Breaking:** Replacing a MySQL table no longer restarts `AUTO_INCREMENT`, and it runs the table's delete triggers. Replacing an Oracle table runs them too. (#260)
- **Breaking:** After a replacement fails inside an ODBC or Neo4j transaction, only `ROLLBACK` is possible. ODBC used to save an emptied or half-written table on `COMMIT`. (#260)
- **Breaking:** An ODBC table is replaced only if it is known to support rollback: SQL Server, Oracle, PostgreSQL, and MySQL or MariaDB with InnoDB. Any other is refused before a change. Use `TRUNCATE TABLE` and then `INSERT INTO` there. (#260)
- **Breaking:** Snowflake and BigQuery tables, and MySQL tables without transactions such as MyISAM, are no longer replaced. `SELECT … INTO`, `MERGE` and similar statements emptied the table first, so a failure could lose the old rows. They are refused before a change. Use `TRUNCATE TABLE` and then `INSERT INTO` if that is acceptable. (#260)
- **Breaking:** Neo4j writes are no longer repeated automatically after a temporary error or a lost connection, which could write rows twice. The statement fails instead. (#260)
- **Breaking:** Statements that rewrite a MongoDB collection, such as `MERGE`, keep the previous documents until the new collection is complete. A view is refused; it used to be dropped. A replacement always waits for the server to confirm its writes, even with `w=0` on the connection. (#260)
- **Breaking:** Every file format now builds the new file in the target's own folder, whatever `TRANSACTIONAL` says, so a crash can't leave a partly copied file. The account needs permission to create files there. (#260)
- **Breaking:** `MERGE`, `UPDATE` and `DELETE` that write a whole database table back no longer undo changes that another session made meanwhile. They fail with `DESTINATION_CHANGED` and change nothing. Applies to PostgreSQL, SQL Server, MySQL, Oracle, ODBC, Neo4j and MongoDB. (#260)
- `OUTPUT … INTO` and statements that store a report, such as `EXPLAIN … INTO`, keep the target's previous contents until the new result is complete. (#260)
- **Breaking:** With `SET NO_SAVE_CONNECTION = ON`, lineage shows the alias of a connection instead of its database, such as `dw.dbo.Orders` instead of `Sales.dbo.Orders`. Reports and the history also leave out a BigQuery project in a table name. (#266)
- **Breaking:** SFTP connections no longer offer SHA-1 and CBC algorithms. For a server that supports nothing newer, set `LEGACY_ALGORITHMS = ON`. (#289)
- The VS Code extension download is about 70% smaller: 139 to 164 MB depending on platform, down from 503 to 588 MB in v0.23.1. Its command line, language server, report builder and report player now share one bundled .NET runtime instead of each carrying a copy. No separate .NET installation is needed.
- **Hardened and Dedicated sandbox profiles need `MaxMemoryBytes` of at least 268435456 (256 MB) (#306).** The Orchestrator refuses to start with a smaller value. Raise the value in any smaller profile before upgrading.
- **Breaking:** `DELETE DIRECTORY` on a local path refuses a non-empty directory unless the statement says `WITH (RECURSIVE = ON)`. It used to delete everything and ignore `RECURSIVE = OFF`. (#310)
- **Breaking:** `DELETE DIRECTORY_CONTENTS` refuses a directory that has subdirectories unless the statement says `WITH (RECURSIVE = ON)`. It used to delete them by default, and `RECURSIVE = OFF` could fail partway through. (#312)
- Studio's **Delete folder** and **Empty folder** tasks write the plain forms, so they need an empty folder and a folder without subfolders. (#310, #312)
- Portable and native packages now share one self-contained .NET runtime and engine. Keep the complete program folder together or download `ETL-SQL-CLI-v<version>-<rid>.zip` from the same release for a single-file CLI. Launch paths stay the same. Debian upgrades stop the managed services before unpacking the new runtime. Each generated IIS configuration carries its project name.
- In a Windows x64 ReadyToRun trial, the compressed program folder fell from 1,147 MB to 202 MB and the extracted files from 2,651 MB to 507 MB. These figures cover the eight-program payload only. The standalone Windows x64 CLI trial ZIP was 142 MB. Final download sizes also depend on package format and accompanying files.
- **Breaking:** `UPDATE`, `DELETE` and `MERGE` on Neo4j and MongoDB are refused with `REWRITE_LOSES_DATA` if they would lose other data. They used to remove relationships, labels and fields, and turn nested documents into text, without a message. (#341)
- The lint rule `FullyMaterializingDml` is now `WriteBehavior`. It no longer warns when the database runs the statement itself. (#343)
- **Breaking:** `BIT` values now equal the numbers 1 and 0, so `CAST(1 AS BIT) = 1` is true. This also applies to `IN`, `JOIN`, `GROUP BY` and `ORDER BY`. (#344)
- **Breaking:** `FLOAT` values that `DECIMAL` can't hold, such as `1e-40`, are no longer treated as 0 when they are compared, sorted, grouped or joined. (#344)
- **Breaking:** `CAST(... AS DATETIME2)` and `CAST(... AS SMALLDATETIME)` now convert the value. They used to return it unchanged. (#344)
- A statement now stops with `SPILL_TYPE_NOT_SUPPORTED`, and names the column, if it has to store a value on disk that can't be stored without changing it. (#344)
- **Breaking:** `DATETIMEOFFSET` values are now compared by their moment in time. Before, the offset was ignored: `10:00 -06:00` equaled `10:00 +01:00`, and did not equal `16:00 +00:00`. This applies to every comparison, and to `ORDER BY`, `GROUP BY`, `DISTINCT` and `JOIN`. A value without an offset is compared as if its offset were `+00:00`. (#345)
- **Breaking:** `MIN` and `MAX` order values as `ORDER BY` does. Text used to follow the language of the machine, so `MAX` of `'Zebra'` and `'_x'` was `'Zebra'`, although `ORDER BY` puts `'_x'` last. (#350)
- **Breaking:** if two columns of a query result have the same name, each column after the first gets a number: `SELECT a.status, b.status` returns `status` and `status_1`. (#351)
- **Breaking:** `INTO` now stops with an error if two columns have the same name. Before, it stored the value of one of them. (#351)
- **Breaking:** `INSERT ... SELECT`, `UNION ALL` and recursive CTEs match columns by position, as documented. Before, they matched by name first, so `INSERT INTO t (a, b) SELECT b, a …` stored the values in the wrong columns. If the names are the same but in another order, `INSERT` and `UNION ALL` give a warning. Use `UNION ALL BY NAME` to match by name. (#352)
- **Breaking:** `INSERT ... SELECT`, `UNION` and `UNION ALL` stop with an error if the number of columns differs. Before, missing columns became `NULL` and extra columns were dropped. (#352)
- **Breaking:** `SELECT ... INTO` an existing table stops with an error if the table does not have a column of the query. Before, the column was dropped. (#352)
- **Breaking:** `SELECT *` over a join returns the columns of every table. Before, it returned only the columns of the first table. A name that two tables have is numbered, for example `id` and `id_1`. (#353)
- **Breaking:** In a grouped query, a column that is not in `GROUP BY` and not inside an aggregate function is an error. Before, it was `NULL`. Other errors in a grouped select item, such as a division by zero or an unknown function, are reported too. (#360)
- **Breaking:** An unknown function with `OVER` is an error. Before, it returned `NULL`. (#360)
- **Breaking:** `ORDER BY`, `LIMIT`, `OFFSET` and `FETCH` after a `UNION`, `EXCEPT` or `INTERSECT` apply to the whole result. Before, they applied to the last `SELECT` only. Put that `SELECT` in parentheses to keep the old result. (#364)
- **Breaking:** `HAVING` without `GROUP BY` makes one group of all rows. Before, the condition was ignored. Use `WHERE` to filter rows. (#365)
- **Breaking:** `SUM`, `COUNT`, `MIN`, `MAX` and other aggregate functions with one argument report an error when they have more, also with `DISTINCT`. Before, the others were ignored. (#366)
- **Breaking:** A `RANGE` window frame with an offset, such as `1 PRECEDING`, is an error when the `ORDER BY` key is not one number. Before, the frame was the whole partition. (#367)
- **Breaking:** `UPDATE` with `FROM` or `JOIN` is an error. Before, these clauses were ignored, so the statement changed every row that `WHERE` allowed. Use `MERGE` to update a table from another one. (#368)
- **Breaking:** `UPDATE t SET a = b, b = a` swaps the two values. Before, the second assignment read the new value of `a`. (#370)
- **Breaking:** `MERGE` into a temp table checks its constraints and column types, and `UPDATE` can no longer store a duplicate key. Before, such rows were stored. (#373)
- **Breaking:** With `SKIP_ERROR`, an `UPDATE` or `MERGE` that breaks a constraint is an error. Before, the changed row was deleted. (#373)
- **Breaking:** An invalid regular expression is an error in every `REGEXP_` function. Before, `REGEXP_LIKE` returned false, so `DELETE ... WHERE NOT REGEXP_LIKE(name, '(')` deleted every row. (#374)
- **Breaking:** `MERGE` fails when several source rows would update or delete the same target row, as SQL Server and PostgreSQL do. Before, the last source row won, so the result depended on the order of the rows. Keep one source row for each key, for example with `QUALIFY ROW_NUMBER() OVER (...) = 1`. (#377)
- **Breaking:** `INTERSECT` runs before `UNION` and `EXCEPT`, as in SQL Server, PostgreSQL and Oracle. Before, all set operations ran from left to right, so a query that mixes them without parentheses can return other rows now, without an error. Put the first operations in parentheses to keep the old result. (#378)
- **Breaking:** `CREATE TABLE` on a temp table, table variable or other table of the session that already exists is an error. Before, it replaced the table and its rows were lost. Use `DROP TABLE` first, or `CREATE OR REPLACE TABLE`. This also applies to code that runs more than once, such as a loop or a procedure. (#389)
- In VS Code, a file keeps its tables between runs. A script with a plain `CREATE TABLE #name` now stops on the second run. Use `CREATE OR REPLACE TABLE`. (#389)
- **Breaking:** `GROUP BY` and `HAVING` use a column of the table before a select item with the same alias, as PostgreSQL, SQL Server and DuckDB do. `SELECT a % 2 AS a, COUNT(*) FROM #t GROUP BY a` now has one group for each `a`. Before, it had one for each `a % 2`, and some queries gave another answer with column storage. To group by the select item, repeat its expression, or give it another alias. `ORDER BY` does not change. (#396)
- **Breaking:** `CREATE TABLE` on a connection that is not a database, such as a file, is an error. Before, it did nothing and gave no message. Write rows with `SELECT ... INTO` or `INSERT INTO`. (#398)
- **Breaking:** a CSV, JSON, Parquet or Avro connection gives an error for an SQL statement that it cannot run, such as `DROP TABLE`. Before, it left the statement out without a message. (#398)
- **Breaking:** `CREATE FUNCTION` gives an error for the name of a built-in function. Before, the function was accepted, but the built-in one was called. (#405)
- **Breaking:** The `REGEXP_*` functions match case. Before, they ignored case, but only when no flags were given. Use the flag `i`, or start the pattern with `(?i)`, to ignore case. (#408)
- Spaces at the end of a text do not count when it is compared: `'ab  ' = 'ab'` is true, as in SQL Server and MySQL. Comparisons, joins, groups and unique keys all follow this rule now. They disagreed before, so a join could lose rows. (#463)
- `CHAR(n)` and `NCHAR(n)` add spaces to a shorter value, so it always has `n` characters. (#463)
- `RIGHT JOIN` and `FULL JOIN` are an error after a comma in `FROM`. They returned different rows than SQL Server and PostgreSQL. (#469)
- **Breaking:** `DIRECTORY()`, `FILE_LIST()` and named `DIRECTORY` connections now return the same nine snake_case columns, including `relative_path` and `is_hidden`. This changes wildcard headers and expands function results from five columns and connector results from seven. Select columns explicitly for fixed exports and positional loads. Existing explicit column names remain available as aliases on the listing itself (#473).
- **Breaking:** A column name without a table is an error if two joined tables have the column: `Ambiguous column name 'v'`. It used to mean the left table when the join ran in memory and the right table when it spilled to disk, so a query could change its answer when its tables grew. Name the table, as in `d.v`. (#475)
- Added a terminal starter to the README and Quickstart and linked first-week tasks to worked examples and troubleshooting guides (#483, #486).
- **Breaking:** `WITH` values for a MongoDB command or for a local `EXEC (@sql)` are an error. Before, they were ignored without a message. (#497)
- **Breaking:** a Neo4j parameter marker without a value, such as `?3` with two values, is an error. Before, it was `NULL`. (#497)
- The documentation of `EXECUTE` says what `WITH` values protect against, and what the author of the SQL text must do. (#498)
- **Breaking:** native SQL on a CSV, JSON, Avro, Parquet or XML connection is an error if it has text after `SELECT * FROM FILE` or `SELECT * FROM ROOT`. Before, a `WHERE` was ignored, and every row came back. (#499)
- **Breaking:** Files encrypted with a password are standard OpenPGP, which GnuPG, Kleopatra and other tools open. Before, only ETL-SQL could open them. (#539)
- **Breaking:** A file connection to `sales.csv` writes `sales.zip` with `COMPRESS`, `sales.csv.pgp` with `ENCRYPT` and `sales.zip.pgp` with both. Encrypted files ended in `.enc` or `.zip` before, and compressed ones in `.csv.zip`. Files that only ETL-SQL opens (`ENCRYPT = MACHINE` or `PORTAL`) end in `.etlenc`. Old files are still found and read. (#539)
- **Breaking:** `COMPRESS FILE 'sales.csv'` without a file name in `TO` writes `sales.zip` instead of `sales.csv.zip`. It fails when that ZIP holds another file, such as `sales.json`. (#539)
- **Breaking:** `KEYFILE` encrypts no new files; use `PGP_KEY`. It still reads old ones. (#539)
- **Breaking:** `TRANSFORM ... USING SCD2` keeps the column types of an existing target. It used to take those of the snapshot, so a narrower one shortened every stored value for good. A snapshot value that does not fit is now an error that names the column. (#567)
- **Breaking:** SCD2 refuses an `EFFECTIVE_DATE` before the latest date in the history of a changed key. It used to write versions that end before they start or overlap. A time in `EFFECTIVE_DATE` is kept, or refused for `DATE` columns. It used to be dropped. (#568)
- **Breaking:** SCD2 refuses a target with more than one current row for a key. Each load used to add a version for every one of them. (#569)
- **Breaking:** `TRANSFORM` refuses a result column with the name of a source column. `BIN`, `OUTLIERS`, `NORMALIZE`, `ROLLING_AGGREGATE`, `SHARE_OF_TOTAL` and `PERIOD_COMPARISON` used to replace the source column's values, also with their default names. (#580)
- **Breaking:** `DEDUPLICATE` refuses `REJECT_INTO` with the source table, which it used to replace. A `TRANSFORM` option that is given twice is an error; the last one used to win. (#574)
- **Breaking:** A `TRANSFORM` that reads the database table it writes no longer undoes changes that another session made meanwhile. It fails with `DESTINATION_CHANGED` and changes nothing, as `MERGE` does. (#587)
- **Catalog entries without an access list in scheduled jobs**: an Orchestrator job, in a worker process or inside the service, no longer resolves a local connection catalog entry that has no owner, principals, groups or tenant, unless `Governance:Connections:LegacyUnrestricted` admits it for that run: `Listed` with grants naming the entry and the job's tenant, or `SingleTenantOnly` on a host declared as one trusted domain (`Execution:TrustDomain=SingleTrusted` with a custodian, scope and expiry). The default is `Deny`: such a job fails with a message naming the entry. Give the entry an access list, or list it. Scripts you run yourself are unchanged. See [Governance](docs/administration/platform/governance.md).
- `DATA_LABELS ... WITH (FONT_SIZE = n)` is clamped to `5..72` in server SVG, PDF and Markdown, as in
  the browser, and accepts a `px` suffix. Label backgrounds and label collision boxes now use the
  same size as the text; before, the text took the raw value while its background stopped growing
  at 24 (`PlotPlanSvgRenderer.cs`, `visual.md`, and `bar.md`).
- Replaced dataset files are kept for 60 minutes for running readers and online backups, then removed. `Portal:Dataset:SupersededFileRetentionMinutes` changes the period.
- A dataset's version now changes on every refresh, so saving an edit that was opened before a refresh reports a conflict.
- The designer's bundled CodeMirror editor is rebuilt on `@codemirror/view` 6.43.15,
  `@codemirror/state` 6.7.6, `@codemirror/search` 6.7.2 and `@lezer/highlight` 1.2.5 (bundled with
  esbuild 0.28.2). `THIRD-PARTY-INVENTORY.md` lists the new versions.
- **Authoritative Markdown-first help**: `HELP FUNCTION <name>`, `HELP CONNECTION <name>`, LSP hover, TUI cursor help, and Studio hover now prefer embedded Markdown reference pages (enriched with runtime connector options where applicable) and fall back to runtime registry strings when no Markdown page exists.
- **Studio variable declaration hover**: Desktop and Portal Studio hover endpoints now pass current-document script context to `LanguageHoverService` via `ScriptDeclarationIndex`, resolving `@variable` declarations within the active document without leaking across documents or sessions.
- **Money Command catalog**: Repaired frontmatter and report-layout syntax in `snippets/page_layout.md` (`$page_layout`), `snippets/page_layout_custom.md` (`$page_layout_custom`), and `snippets/print_layout.md` (`$print_layout`), fixed nested placeholder delimiters in `snippets/gauge.md` and `snippets/kpi.md`, and replaced brittle hardcoded snippet-count assertions with structural catalog validation.
- `HELP CONNECTION` and editor completion list the `Allow` SSL mode for PostgreSQL and `Disabled` for MySQL. Both already worked. (#164)
- **Breaking: `EXEC (...) AT conn INTO #t` loads only the last result-producing rowset**, the
  same rule as an `EXECUTE` block. It used to load every rowset under the first rowset's
  columns. Every form of `INTO` from native SQL now warns when earlier rowsets are left out
  (`ResultCapture.cs`, `ExecuteIntoLastRowsetCompatTests`; see `BREAKING_CHANGES.md`).
- **Compatibility (#181):** a script that relied on a missing file reading as empty now fails. Guard
  an optional source with `IF FILE_EXISTS('<path>') BEGIN … END`. A script that names a column an
  empty source does not have now fails instead of getting an invented, empty column. `TRUNCATE TABLE` on
  a corrupt PARQUET file fails instead of deleting it; use `DELETE FILE`. A script, catalog
  entry or `ALTER CONNECTION` that passes an option its file connector ignored must drop it (the
  `realworld_03_schema_quarantine` sample dropped `ERROR_POLICY`).
- **Jobs run inside the service only on a declared trusted host**: with `Jobs:UseProcessSpawning=false` (the default), a job runs inside the Orchestrator, Portal or TUI process only when the host is declared one trusted domain (`Execution:TrustDomain=SingleTrusted` with a custodian, scope and expiry) and the declaration holds for the job's tenant when it starts. Otherwise the job fails without starting, with a message naming the reason. Set `Jobs:UseProcessSpawning=true` to run jobs in worker processes, or declare the host. A host serving more than one tenant needs process spawning. See [Governance](docs/administration/platform/governance.md).
- **OpenLineage job name and script author metadata**: OpenLineage `job.name` now resolves from explicit job or script identity rather than defaulting to the local OS username. It is the run's job name, the script's `@job` or `@name`, the script file name without its folder, or `etl-sql-script`. Script author metadata is emitted only when explicitly declared via `@author`. Add `@author` or `@job` to the script header where you relied on the old defaults. See [Lineage](docs/architecture/lineage.md).
- **Breaking: native SQL joins an open ETL-SQL transaction.** Inside `BEGIN TRANSACTION`, an
  `EXECUTE conn BEGIN ... END` block and `EXEC (...) AT conn` join the transaction on their
  connection, so `COMMIT` keeps and `ROLLBACK` undoes them, as for an ETL-SQL write. They used to
  join only when an earlier ETL-SQL write had enlisted the connection. A native `COMMIT` or
  `ROLLBACK` in such SQL is now an error while the transaction is open (`ROLLBACK TO` a savepoint
  is allowed). Oracle connections do not take part and the script is warned
  (`NativeTransaction.cs`, `IExecutionContext.EnlistInTransaction`,
  `NativeBlockScanner.FindTransactionControl`, `SqliteExecuteTransactionTests`, and
  `NativeTransactionContractTests` on PostgreSQL, SQL Server, MySQL and Oracle; see
  `BREAKING_CHANGES.md`).
- Building ETL-SQL from source now requires Node.js 26 and npm 11, replacing Node.js 22 and npm 10.
  Browser asset preparation, VSIX packaging, release packaging and the environment preflight
  check the new versions, and CI, release workflows and the Portal, Orchestrator and sandbox
  container build stages use Node.js 26. Browser assets prepared with Node.js 26 are
  byte-identical to those from Node.js 22. Release evidence recorded on Node.js 22 still verifies
  (`scripts/lib/node-toolchain.mjs`, `browser-toolchain.cjs`, `vsix-toolchain.cjs`,
  `CONTRIBUTING.md`).
- **Direct `SECRET:` references in jobs without an owner**: an Orchestrator job that has no owner, run in a worker process or inside the service, can no longer name a secret directly in a connection (`PASSWORD=SECRET:name`); it fails with a message saying so. Reference a `SHARED:` catalog connection admitted for the job, or assign the job an owner and grant that owner a catalog connection. Scripts you run yourself are unchanged. See [Governance](docs/administration/platform/governance.md).
- **Breaking: `ENCRYPTED` is the one protected variable type; `SECRET` and `SENSITIVE` are
  aliases.** All three, and the `PASSWORD` modifier, now behave the same. A protected literal is
  encrypted to `ENC:` with the script password when the script is saved or first run, as the
  original `ENCRYPTED` design said; it used to stay plaintext. `DECLARE` and `SET` decrypt an
  `ENC:` value when they assign it, so comparisons and string building see the real value instead
  of ciphertext. Values are masked on display and cleared when the session ends
  (`SecurityService.cs`, `DeclareStatementHandler.cs`, `SetVariableStatementHandler.cs`,
  `ProtectedVariableContractTests`; see `BREAKING_CHANGES.md`).
- **Report parameters in automatic metadata**: a report's parameter list (shown as *Export State / Active Filters* in PDF exports, and stored in built, offline and snapshot reports and the player's manifest) now holds only variables the report itself declares without `SECRET`, `ENCRYPTED`, `SENSITIVE` or `PASSWORD`. Runtime inputs the report does not declare, variables inherited from a calling script, interaction and system variables, and values copied from protected ones are left out. A declared protected input is still listed as a parameter, without its value. Values set while a hosted report is open follow the same rule. Selecting a variable in a query is unchanged.
- Scheduled jobs retry automatically (`MAX_RETRIES`) only when an attempt failed before its script started. An attempt that started its script is no longer retried, because some of its writes or sends may already have happened; the failure is kept for an operator to check and rerun.
- An Orchestrator instance records a scheduled run before the script starts. If the instance stops while the job runs, the run is marked `INTERRUPTED` and another instance does not run that occurrence again. An instance also checks that an occurrence is still due once it holds the job's lease, so one that another instance has already run is not run again.
- Unattended Orchestrator runs (scheduled, triggered, notification, ad-hoc API and subscription runs) no longer retry inside a statement unless the failure proves the attempt took no effect. Native `EXECUTE` blocks ignore `OPTION (RETRY = n)`, webhooks resend only after `408` or `429`, and API writes resend only with `IDEMPOTENCY_KEY_COLUMN` or after `408` or `429`. Runs you start yourself are unchanged.
- The error for an unsupported statement inside a `PORTAL` block no longer refers to a development file.
- **Sandbox CPU and memory are measured by the host.** Tenant metering for a Docker sandbox no
  longer takes CPU time and peak memory from the engine's own report inside the container. The
  Orchestrator reads the running container's cgroup counters about once a second and meters those:
  CPU used by every process in the container, and the container's peak memory including page cache
  and scratch.
  - **Fails closed.** If reads stop before a run ends, the unread time beyond a 5-second grace
    period is charged at the profile's CPU and memory limits. The job's own outcome is unchanged.
  - **Needs cgroup v2.** On a host or runtime without cgroup v2 counters inside the sandbox, every
    run longer than 5 seconds is charged at its limits. Check with
    `docker info --format '{{.CgroupVersion}}'`, which must print `2`.
  - A run shorter than the grace period is charged only what was read, which may be nothing.
  - New metrics: `etlsql.orchestrator.sandbox.counter_samples`, `unread_charged` and `unread_ms`.
  - Job history shows the same host-measured values for sandboxed runs.
- `admin tenant import` checks Orchestrator collisions only inside the target tenant, and refuses
  a bundle carrying objects from more than one source tenant. Both checks now run before anything
  is applied, dry runs included, so an Orchestrator conflict no longer leaves the Portal half
  imported on its own. This replaces the temporary refusal to import into a store that already
  holds another tenant.
- Without `--tenant`, `admin tenant import` refuses a target store that already holds objects for
  named tenants. Access grants carried in the bundle attach only to objects the import creates,
  never to a matching object the target tenant already had.
- **Tenant import keeps its own record of applied bundles (SA33).** The target now records, per
  tenant, every bundle it applied and whether it was the final cutover delta. `admin tenant import`
  checks each bundle against that record before changing anything: a delta must continue from the
  last applied consistency point and come from the same source tenant, a replayed bundle is
  refused, and nothing imports after the final cutover delta. Two imports of the same tenant can no
  longer both run, and a failed import must be re-run before any other bundle. `--base-consistency-point` is now optional; when given, it must match the record.
- **Metering outbox capacity is fair across tenants (SA36).** When the Orchestrator's node-local
  metering outbox reaches `Orchestrator:MeteringOutbox:MaxPendingEvents`, it now drops the oldest
  events of the tenant holding the most, instead of the oldest events of any tenant. A busy tenant
  during a ledger outage can no longer push out a quiet tenant's pending usage evidence.
  `outbox_dropped{reason=capacity}` now carries a `tenant` tag, and the warning names the tenant.
- **Support bundles say which logs are missing.** A log file or directory the support bundle could
  not copy (locked or unreadable) used to be left out silently. It is now listed in
  `logs/SKIPPED.txt` with the error type (`SupportBundleBuilder.cs`).
- **`doctor` explains failed write checks.** The base, temp and log directory checks report the
  error type (for example, `UnauthorizedAccessException` or `IOException`) instead of "Denied" for
  every failure (`EngineRunner.cs`).
- **SKIP_ERROR reports the rows it drops.** A load into a temp table with `SKIP_ERROR` used to drop
  rows that violate a NOT NULL, CHECK, UNIQUE, foreign-key or `INT(N,±)` constraint without a trace.
  Each batch now logs one warning with the number of dropped rows and the first reason
  (`DataSources.cs`). The warning names the rule and column, never the dropped row's values.
- **An encrypted setting that cannot be decrypted stops startup.** A Portal or Orchestrator setting
  stored as `ENC:...` that this machine's key cannot decrypt used to be passed on as the literal
  ciphertext, so it failed later as a wrong password or connection string. Startup now fails with
  the setting's name (never its value); encrypt it again on this machine or replace it
  (`ConfigurationExtensions.cs`).
- **HELP SNIPPETS lists user snippet files it could not load**, with the reason: unreadable, or no
  snippet front matter (`SnippetLibrary.cs` and `HelpStatementHandler.cs`).
- **Fewer silently swallowed errors in the engine core.** Editor completions log a failed
  suggestion source at debug level, hosted sign-in and pipeline errors fall back to the HTTP status
  only for unreadable or non-JSON bodies, and an unreadable formatter config falls back to the
  defaults only for read and JSON errors. Unexpected exceptions in these paths now surface instead
  of being hidden (`LanguageService.cs`, `HostedClientSessionService.cs`, `HostedPipelineClient.cs`,
  `SqlFormatter.cs`, and `TypeConverter.cs`). Kept best-effort catches are listed with their reasons
  in `.slopwatch/kept-findings.md`.
- **The engine leaves a trace for skipped view lineage and failed cleanup.** A view whose definition
  cannot be read or parsed is still left out of lineage expansion, but debug logging now names the
  view and the error type. Failures disposing local sources and cached subquery results on reset
  or teardown are logged at debug level too (`Evaluator.cs`). Kept best-effort catches are listed
  in `.slopwatch/kept-findings.md`.
- **The Portal logs a job whose quality rules it could not read.** The Data Quality "all rules"
  view skips a job whose script cannot be read or analyzed. That job's rules used to disappear
  without a trace; the Portal now logs a warning naming the job (`DataQualityController.cs`). Kept
  best-effort catches are listed in `.slopwatch/kept-findings.md`.
- **Report builds warn when a dataset's row count is unavailable.** If a dataset's rows could not be
  read while building the report manifest, the manifest recorded 0 rows without comment. The run
  output now shows a warning naming the dataset and the error type (`ManifestBuilder.cs`).
- **SQLite runs with a minimal execution profile: ETL-SQL evaluates every query (#188).** ETL-SQL
  compiled queries, `UPDATE` and `DELETE` on a SQLite connection into SQLite SQL whose result differed
  from ETL-SQL's. `SUM(CAST(amount AS DECIMAL(18,4)))` over text-stored decimals returned a rounded
  double, `WHERE amount > 100` on a text column compared text, `COUNT(DISTINCT ...)` counted SQLite's
  distinct values, `BETWEEN @lo AND @hi` failed to bind, `UPDATE t SET [ v] = ...` changed column `v`,
  `local_db.main.t` read a table named `"main.t"`, and `INSERT OR REPLACE` ran as a plain `INSERT`.
  - **What changed:** SQLite stores and returns rows; ETL-SQL evaluates `SELECT`, `SELECT ... INTO`,
    `INSERT ... SELECT` and `FOREACH` itself and writes the result with simple parameterized SQL.
    `UPDATE`, `DELETE`, `INSERT OR REPLACE` and schema- or database-qualified names are refused before
    anything is written, `SET WHAT_IF ON` included, with code `ETLSQL-SQLITE-PROFILE-<rule>` and a
    `Rejected` `SqlPushdown` plan decision that holds no query text or values. A `SELECT ... INTO` a
    SQLite table is refused whatever its query reads (ETL-SQL does not replace a SQLite table's rows),
    a `SELECT ... INTO` any other persistent table or file from a query that reads SQLite is refused
    before the destination is emptied, and so is an `INSERT ... SELECT` from one, except into a SQLite table outside a transaction
    (written all-or-none in the connector's own transaction). A `TRANSFORM` into a SQLite table, or
    into a persistent table or file from a source that reads SQLite, is refused before anything is
    read or written: it emptied the target first (cascading `ON DELETE` actions) and a failure part
    way left it empty or part written. `GENERATE`, `GENERATE CALENDAR` and `COMPARE DATASETS` into a
    SQLite table are refused for the same reason before the table is touched, and `EXEC ... INTO` or
    `EXECUTE ... INTO` a SQLite connection's table is refused before the native statement is sent.
    A `FOREACH` over SQLite whose body may
    change the iterated table is refused before its body runs; otherwise it streams, and cancellation
    stops it at the next row.
  - **Compatibility:** scripts that run `UPDATE` or `DELETE` on SQLite, write a persistent destination
    from a SQLite query inside a transaction, `SELECT ... INTO`, `TRANSFORM`, `GENERATE`,
    `GENERATE CALENDAR`, `COMPARE DATASETS` or `EXEC`/`EXECUTE ... INTO` into a SQLite table, or
    qualify SQLite names now fail. Use `EXECUTE local_db BEGIN ... END` for SQLite's own semantics, or
    compute (or `TRANSFORM`) into a temporary table and `INSERT` it, which appends.
    Data-quality status updates, `REPLAY QUARANTINE` and Portal steward disposition on SQLite-hosted
    quarantine tables are temporarily unavailable; temporary tables and datasets are unaffected.
    `EXECUTE` blocks are unchanged. The connector reference has a before/after table.
  - **Performance:** every SQLite query now transfers the rows it names to ETL-SQL. Not measured.
- Scheduled sandbox metering records spill bytes without the statement cap and reports `Cancelled` or `Ambiguous` instead of `0` counters when a run is cancelled, killed, runs out of memory or times out. A run that fails before its container starts is no longer billed as a sandbox run (`SA02` in `EngineRunner.cs`, `ProcessJobExecutor.cs`, `DockerSandboxExecutionProvider.cs`, `SandboxScheduledJobExecutor.cs`, and `SchedulerService.cs`).
- External aggregation and `CUBE`/`GROUPING SETS` route partitions with a deterministic hash, cutting allocation by 28–29% on the scale fixtures and making spill reads repeatable between runs. External joins pool their build buffers per operator (`ExternalAggregateEngine.cs` and `ExternalJoinEngine.cs`).
- **Orchestrator job workers**: a spawned job now receives its variable values on standard input instead of its command line, does not inherit `ETL_SQL_MASTER_PASSWORD` or other service secrets from the Orchestrator's environment or read the Portal and Orchestrator secret settings from its configuration files, and keeps sessions for a tenant in that tenant's own folder (`Session:TenantRoot`, by default beside `Session:Root`). Warm runner processes are kept per tenant and each runs one job before it is replaced. A job whose script holds values sealed with a script password stops with a message naming the alternatives (publish as a bundle, or use `SECRET:`/`SHARED:` references); a tenant job does not resume a session saved before v0.24.0 in the shared folder. See [BREAKING_CHANGES.md](BREAKING_CHANGES.md).
- **`SET SHOW_SECRETS ON` / `SET SHOW_PASSWORD ON` removed**: protected values can no longer be revealed in script output. `ON` is a syntax error raised before the script runs; protected values are always masked in `PRINT`, `SHOW VARIABLES`, `eng.variables` and the verbose log.
- **Scheduled worker environment**: Orchestrator process workers, cold and warm, no longer inherit the service's configuration settings or connector credentials from its environment. Each worker receives only the engine settings an operator may supply through the environment, plus the session, tool-grant, memory and store settings the scheduler assigns to the run. Jobs that read a connector password or other service setting through `ENV()` must use a granted catalog connection instead. Queue-wait timing now travels with the run's inputs rather than an environment variable.
- Messages about a problem inside a native or administration block are shorter: they give the line and column in the block.
- Path checks treat a folder link and the folder it points to the same way, on Windows, Linux and macOS.

### Deprecated

- `EXPORT REPORT ... WITH (PDF_MODE = AUTO | HOSTED | BROWSER)`, `HOST` and `BROWSER_PATH`. They
  still run and now log a deprecation warning; they will be removed, with the headless-browser
  exporter, in a future release. Use the default `PDF_MODE = STATIC`, which needs no browser.
- **`SET SHOW_SECRETS OFF` / `SET SHOW_PASSWORD OFF`**: accepted as a no-op with a warning in v0.24.x and rejected from v0.25.0. Remove the statement.

### Fixed

- MERGE lineage now resolves aliases to source tables, preserves qualified targets and inherits column tags. SELECT INTO avoids duplicate column records. OpenLineage retains distinct tag values and omits variable declarations from datasets.
- Preserve the connection name when capturing and replaying quarantined rows. Missing local capture tables now explain how to specify a destination.
- `--perf` now excludes session saves from Disk Spilled. `eng.profile` shows the configured SET option name instead of UNKNOWN for spill thresholds, batch size, and other limits (#178).
- **`doctor` now checks the outbound host list that is enforced (#194).** It read `Security:AuthorizedHosts`, which has never restricted anything, instead of `Security:AllowedHosts`. The portal's production checklist named the same wrong setting. If you set `Security:AuthorizedHosts`, move its values to `Security:AllowedHosts`.
- **`doctor --profile full` no longer abandons its asset check in a source checkout (#194).** It gave up after 15 seconds and could leave a lock file that blocked every later build.
- Snowflake batch inserts now bind values in column order using positional markers numbered from one.
- `@@RESULTSETS` returns a numeric rowset count in expressions and supports iteration in `FOREACH`. Empty rowsets count once. SQLite update counts remain available through `INTO` and are excluded from the rowset count.
- Bind SQL Server native query timestamps as `datetime2(7)` so reusing a captured watermark preserves its fractional seconds.
- A WHAT_IF preview can now use directly declared connections for SELECT INTO and other guarded destination checks. Preview connections stay out of the saved session and are discarded when preview ends (#242).
- **`QUARANTINE_PERCENT` and `WARN_PERCENT` compare like with like against history (#250).** The current run was measured against its validated rows but past runs against every row processed, so a job that reads more than it validates could fail with identical data. Each run now records its validated rows and both sides use them. Runs recorded before this version did not store that count and are left out of these two baselines, so the predicates are skipped with a warning until enough new runs complete.
- **`SET WHAT_IF ON` no longer sends `ASSERT JOB` notifications (#251).** A failing assertion with `ON FAILURE NOTIFY` delivered a real alert during a preview, and saved the alert state so the next real run could treat its own alert as a repeat. A preview now reports the notification it did not send and leaves that state alone. The assertion is still evaluated, and `ON FAILURE THROW` still fails the run.
- `TRUNCATE TABLE` works on Snowflake and BigQuery. It always failed with "not supported". (#260)
- With `TRANSACTIONAL=ON`, writing an encrypted file no longer puts its plain content beside the target while it is built. (#260)
- Replacing an AVRO file with a result that has no batches now empties it. It used to keep the old rows. (#260)
- `SELECT … INTO` and the other replacing statements now work on MongoDB, which used to refuse them, and a null `_id` is generated by the server. (#260)
- Replacing an ODBC table inside `BEGIN TRANSACTION` no longer fails while reading its columns. (#260)
- Temporary content of encrypted files is now kept in a private folder while a file is read or written. (#260)
- Neo4j reads inside `BEGIN TRANSACTION` now see the transaction's own changes. (#260)
- MySQL writes work without LOCAL INFILE. The connector checks bulk loading eligibility before clearing a destination.
- Lineage keeps qualified SELECT INTO and BULK INSERT targets, resolves query locations when statements run, and retains captured source and target locations across session restore (#267).
- Lineage no longer shows the address of a web service, such as a webhook URL that contains its key. It names the connection instead. `SET NO_SAVE_CONNECTION = ON` now also removes server names from lineage captured earlier or restored from a saved session (#267).
- Markdown lineage reports and their console audit logs show captured physical names alongside logical targets and sources.
- An OpenLineage export names the server and database of a connection that uses a connection string. It wrote `localhost/master` or `localhost/postgres`. The default ports are in it too. (#269)
- Lineage keeps the file or database that each statement used, also if a script changes a connection later. In a loop over files, each file is a source. Only the first one was. One statement keeps up to 1,000 of them. (#269)
- `SET NO_SAVE_CONNECTION = ON` leaves the server out of an OpenLineage export for all databases with a server name, also if the statement ran before the setting. The same goes for a Snowflake account and a BigQuery project, also in a table name such as `bq.project.dataset.table`. A column formula that contains a subquery or a name with more than two parts is left out. (#269)
- An OpenLineage export shows only the server of a connection whose `HOST` is a web address. The whole address was in it, which can hold a password or a key. (#269)
- **VS Code no longer leaves some saves unencrypted (#290).** A second save within five seconds of an encrypted one, and the first save of a new file, could stay in plaintext. Text typed while encryption was running is no longer lost.
- **A sandboxed job that runs out of memory now fails promptly with its own error (#306).** Near the container's memory ceiling, the job could be killed without a result, or stall until its time limit under gVisor. The Orchestrator now limits the job's managed memory below the ceiling.
- `SET ALLOW_RECURSIVE_LAYERS` now bounds directory traversal independently of recursive SQL queries. Increasing the local limit requires approved safe zones for the script and traversed path.
- The older `SET ALLOW_RECURSIVE_GREATER_THAN_5_LAYERS ON` can no longer authorize deeper traversal of a remote directory.
- Cancelling a run while a native SQL Server or ODBC block is working now reports the run as cancelled. Previously it was reported as a connector error (#314).
- Keep parenthesized dynamic SQL after `EXECUTE connection INTO #temp` distinct from capture variables. Editor completion now follows nested function calls through the closing parenthesis.
- The Portal starts again right after it was killed. If Windows still held the files of its SQLite database for a moment, the Portal stopped and advised restoring a backup, although nothing was damaged. It now waits up to 30 seconds. If the database still can't be read, the message says that nothing was changed and what to check. (#319)
- Reading a spilled temporary table now preserves TINYINT, SMALLINT, INT and BIGINT widths for typed columns, including writes to Parquet. Older spill data without a specific width still reads as decimal (#320).
- **`SELECT ... INTO #temp` refuses a protected value, as documented (#321).** It used to accept one, keep it masked, and then fail with an unclear error when the session was saved. It now fails with `PROTECTED_VALUE_TO_DESTINATION`, and a temp table that already existed keeps its rows.
- **A CTE keeps a protected value instead of replacing it with `********` (#321).** Comparisons inside or after the CTE saw the asterisks, and a write stored them as data. The value now stays protected, so comparisons are right and a write is refused.
- `EXPECT` rules now run for joins, `ORDER BY` and `GROUP BY` on `#temp` tables when session persistence is off. They were skipped without an error, so failing rows could load (#324).
- **`SET WHAT_IF ON` no longer runs more statements for real (#329).** A preview cancelled the run named by `KILL JOB`, replayed quarantined rows, saved subscriptions, wrote or deleted theme, template and lineage export files, and registered, refreshed, exported or published datasets. Each statement now checks permissions and inputs, reports what it would do, and changes nothing outside the session.
- **A run whose host sets no batch size now uses the configured default (#330).** Jobs run inside the Orchestrator service, sandboxed jobs and designer previews used a batch size of 0. With session persistence off, creating a `#temp` table then failed with an unclear `segmentRowCapacity` error.
- **A temporary table dropped after a checkpoint no longer comes back on `--resume` (#332).** The session file also kept its column names. Each checkpoint now holds only the tables that exist.
- The Orchestrator (when jobs run inside the service) and the Portal no longer keep every finished run in memory until they restart. A report preview in the Portal now closes the connections it opened.
- A function called without a required argument, such as `UPPER()` or `SELECT LOWER`, now reports the function by name instead of an internal index error. Aggregates such as `STDEV()`, `STRING_AGG()` and `CORR(n)` say which input they need.
- **Breaking:** Writing text that is too long for its Oracle column now fails. It used to be cut without an error. (#338)
- `UPDATE`, `DELETE` and `MERGE` on a MongoDB collection keep its indexes, validation rules and other options. (#341)
- `UPDATE`, `DELETE` and `MERGE` on Neo4j and MongoDB no longer combine rows that have the same `KEY_COLUMNS` value, or leave out a relationship because of `SKIP_MISSING_ENDPOINTS`. (#341)
- A statement that needs more memory than it may use no longer changes values or their types when it stores data on disk. For example, 2.5 became 2 in a column that started with a whole number, `REAL` and `FLOAT` values became `DECIMAL`, and `DATETIME2` values lost their last digit. (#344)
- `GROUP BY` on a `DATETIMEOFFSET` column now returns values with their offset. (#345)
- `COUNT(DISTINCT …)`, `STRING_AGG` and other aggregates without `GROUP BY` no longer return one row per input row for a temp table that is stored by column. (#346)
- `EXISTS (SELECT …)`, and a query that fails while it reads a temp table, no longer make the temp table unreadable for later statements. (#349)
- `MIN` and `MAX` work on a column with numbers and text, where numbers come first, and on `VARBINARY`. They stopped with `Object must be of type String` or a similar error. (#350)
- Two result columns with the same name no longer both show the value of the first one. `DISTINCT`, `UNION`, `EXCEPT` and `INTERSECT` no longer drop rows because of it. (#351)
- A CTE column list now renames by position. `WITH q(b, a) AS (SELECT a, b …)` had no effect before. (#351)
- `SELECT ... INTO` a Snowflake or BigQuery table checks the column names before it empties the table. A refused statement leaves the rows in place. (#352)
- `c.*` returns the columns of table `c`. Before, it returned the columns and values of the first table in `FROM`. (#353)
- `QUALIFY` with a window function that is not in the `SELECT` list returned no rows. It now filters correctly, also in a grouped query. (#354)
- A query with `GROUP BY` and a window function, but no aggregate in the `SELECT` list, no longer skips the `GROUP BY` when it spills to disk. (#355)
- `INSERT INTO #t (some columns) SELECT …` gives the other columns their `DEFAULT` value, as `VALUES` does. Before, they became `NULL`. A column list in another order than the table also works for temp tables stored by column. (#356)
- `INSERT INTO csv_file (columns) SELECT …` writes each value under its own header. Before, the column list was ignored, so another order put values under the wrong headers. A name that the header does not have is now an error. (#358)
- A query that runs in the source database keeps all its clauses. Before, `QUALIFY` was left out on every database, `TOP` on databases that use `LIMIT`, and `LIMIT` on SQL Server and Oracle, so too many rows came back without an error. `TOP` and `LIMIT` are now sent in the form the database has. The engine runs the query if a clause cannot be sent. (#359)
- `FOREACH` that reads a database in pages keeps the `TOP`, `LIMIT` and `OFFSET` of its query. (#359)
- `EXPECT` rules are checked in `INSERT ... SELECT` and `FOREACH` when the source is a database. Before, the query ran in the database and the rules were skipped. (#359)
- An expression over a `GROUP BY` column, such as `SELECT UPPER(name) … GROUP BY name`, returns its value. Before, it returned `NULL`. (#360)
- `TOTAL` and `LIST_AGG` work with `OVER`. Before, they returned `NULL`. (#360)
- `GROUP BY` with the alias of a select item also works when the data is spilled to disk. (#360)
- `ROLLUP`, `CUBE` and `GROUPING SETS` accept the position or the alias of a select item. Before, a position gave one group, and an alias together with its expression gave `NULL` keys. (#360)
- Queries with thousands of `UNION`, `AND` or `OR` parts work. Before, about 100 `UNION` parts or 1,000 conditions ended the whole process. (#361)
- A script that is nested too deeply stops with an error, and the process goes on. The limits are 100 nested blocks, 100 nested expressions, 500 arithmetic operators in a row and 100 `EXCEPT` or `INTERSECT` parts. (#361)
- A subquery that uses a column of the outer query without a table prefix gives each row its own answer. Before, every row got the answer of the first row, so `DELETE FROM #t WHERE EXISTS (SELECT 1 FROM #u WHERE k = id)` could delete rows that did not match. `SELECT`, `UPDATE` and `MERGE` were affected too. (#362)
- A subquery that reads a CTE defined inside another subquery, or a CTE with the same name in a later query, no longer gets the answer of the first one. (#362)
- A subquery no longer gives the text values `'1'` and `'1.0'` the same answer. (#362)
- `TOP` without `ORDER BY` returns the number of rows it names. Before, it returned every row of a `#temp` table, file or subquery. (#363)
- A recursive CTE with `LIMIT` stops when it has enough rows. (#364)
- A set operation inside a query for a database runs in the engine when the database could read its parts in another order. (#364)
- `RANGE` and `GROUPS` frames without rows are empty. Before, they included the current row or the last group. (#367)
- `RANGE` frames with `CURRENT ROW` follow their bounds for dates, text and several `ORDER BY` columns. Before, the frame was the whole partition. (#367)
- `SELECT *` with `UNPIVOT` returns each kept column once. Before, it returned a second one named after the table. (#369)
- `UPDATE` and `MERGE` read the rows as they were before the statement. Before, a subquery on the changed table could see rows that the statement had already changed, and an `UPDATE` of a table stored by column never ended. (#370)
- Lists such as `(id, a)` and `[1, 2]` compare item by item. Before, any two lists were equal in `=`, `IN`, `CASE` and joins, so a condition on them matched every row, also in `UPDATE` and `DELETE`. `GROUP BY`, `DISTINCT`, `UNION`, `ORDER BY`, `MIN` and `MAX` work on lists too. (#371)
- A list becomes JSON text, such as `[1,"a"]`, in `CAST`, `CONCAT`, results and files. Before, the text was the name of a .NET type, and XML files held the items without a separator. `CAST(... AS LIST)` reads the text back. (#372)
- An `UPDATE`, `DELETE` or `MERGE` that fails leaves the temp table as it was. Before, an `UPDATE` that broke a constraint left the table empty. (#373)
- `SUBSTR` with a negative start counts from the end of the text, as its reference page says. (#374)
- `REPEAT` and `REPLICATE` return `NULL` when the count is `NULL`. Before, they returned an empty text. (#374)
- `REGEXP_REPLACE` puts the matched group in place of `\1` to `\9`. Before, it wrote `\1` itself. (#374)
- `TRANSLATE` uses the first position of a character that is in `find_chars` twice. (#374)
- **Breaking:** `DECIMAL(p,s)` applies its precision and scale in `CAST`, in variables and in temp-table columns. `CAST('123.456' AS DECIMAL(5,2))` returns 123.46, and a number that is too large is an error. Before, the value was stored unchanged. (#375)
- **Breaking:** `CAST`, `TRY_CAST` and `CONVERT` cut text and binary values to the length of the type, and apply the digit limit of `INT(n)`. Before, both were ignored. (#375)
- **Breaking:** a temp table stored by column refuses text that is longer than its `VARCHAR(n)` column, and numbers with more digits than `INT(n)`, as a table stored by row does. (#375)
- **Breaking:** an unknown type name is an error in `CAST`, `TRY_CAST`, `CONVERT`, `DECLARE` and temp tables. Before, the value was used unchanged, so a misspelt type had no effect. (#375)
- **Breaking:** a function called with too many or too few arguments is an error that shows how to call it: `UPPER(str) takes 1 argument, and the call has 2.` Before, extra arguments were ignored, so `LTRIM('hello', 'he')` gave `hello`, and a missing argument often gave `NULL`. The editors show the same message as a warning. (#376)
- The pattern functions such as `REGEXP_LIKE` use their optional arguments, such as the flags, in every host. (#376)
- `MERGE` matches every source row against the target as it was before the statement. Before, an update of a key column could stop a later source row from matching. (#377)
- **Breaking:** a function that returns a table, such as `UNNEST` or `STRING_SPLIT`, is an error where a value belongs. Before, the value was the text `ETL_SQL.Data.DataTable`, which could be stored in a table or a file. Use the function in `FROM` or `CROSS APPLY`. (#379)
- **Breaking:** `INSERT ... VALUES` and `MERGE ... INSERT` into a temp table or file refuse a row with too many or too few values. Before, a surplus value was dropped and a missing one was stored as `NULL`, without an error. (#380)
- `MERGE ... INSERT` and `BULK INSERT` into a temp table use the `DEFAULT` of the columns that they leave out. (#380)
- `CREATE TABLE IF NOT EXISTS` keeps an existing temp table. Before, it emptied the table without an error. (#380)
- `ALTER TABLE ... RENAME COLUMN` on a temp table keeps `NOT NULL` and the other rules of the column, and keys and `CHECK` rules use the new name. Before, no row could be added after the column of a `CHECK` or primary key was renamed. (#380)
- **Breaking:** `ALTER TABLE ... DROP COLUMN` on a temp table refuses a column that another rule of the table uses. (#380)
- A column with `DEFAULT 7 NOT NULL` gets the default 7 and refuses `NULL`. Before, it was read as `DEFAULT (7 IS NOT NULL)`, so the default was 1 and the column accepted `NULL`. (#380)
- **Breaking:** `CREATE TABLE` on a database connection sends keys, `NOT NULL`, `UNIQUE`, `CHECK`, `REFERENCES`, `IDENTITY` and `IF NOT EXISTS`. Before, it dropped them without an error, so the database accepted rows that the script did not allow. A rule that the database does not support is now an error. (#381)
- **Breaking:** a SQL Server write that includes an `IDENTITY` column stores the given numbers. Before, SQL Server replaced them with its own, without an error. Such a write now needs `ALTER` permission on the table; to let SQL Server create the numbers, leave the column out. (#382)
- `INSERT INTO #t` with a query that reads `#t` works. Before, the statement never ended, or inserted rows twice. The query sees the rows from before the statement. (#383)
- A temp table keeps its `PRIMARY KEY`, `UNIQUE`, `CHECK`, `DEFAULT` and foreign keys when a session is resumed. Before, only `NOT NULL` and the types came back, and a table with a `DEFAULT` made it impossible to resume the session. (#384)
- `--resume` says that a saved session could not be read, instead of that there is none. (#384)
- **Breaking:** `TO_DATE(text, format)` reads the text in the given format. Before, the format was ignored, so `TO_DATE('03-04-2024', 'DD-MM-YYYY')` gave 4 March. Text that doesn't have the format gives `NULL`, as the reference says. (#385)
- **Breaking:** `TIMEFROMPARTS` uses its precision: `TIMEFROMPARTS(10, 20, 30, 5, 1)` is 10:20:30.5. Parts that are out of range are an error. (#385)
- `RAND(seed)` gives the same number for the same seed. Before, the seed was ignored. (#385)
- **Breaking:** an aggregate over a column of the outer query, in a subquery without `FROM`, is an error. Before, `SELECT (SELECT SUM(p)) FROM #t` gave one row for each row of `#t` instead of the sum. (#386)
- `IN` with a list literal, such as `WHERE id IN ([1, 3])`, looks at the items of the list, as `IN (@list)` does. Before, it found no rows. (#387)
- **Breaking:** text functions count an emoji as one character and don't cut it in half. `LEN('😀')` is 1, and `REVERSE('a😀')` is `😀a`. This also applies to positions, `VARCHAR(n)`, the `LENGTH` rule, `_` in `LIKE`, `.` and `[...]` in the `REGEXP` functions, `NGRAMS`, and `LEVENSHTEIN` and the other similarity functions. (#388)
- `UNICODE('😀')` gives 128512, and `CHAR(128512)` gives the emoji. `CHAR` with a code that has no character is an error. (#388)
- **Breaking:** `PATINDEX` returns the position of the match. Before, it returned 1 for every match. It also follows `SET CASE_SENSITIVE`. (#390)
- **Breaking:** `%` and `_` in `LIKE` match line breaks, and a line break at the end of the text counts. (#390)
- `LIKE` no longer gives up after one second and reports no match. `ESCAPE` with more than one character is an error. (#390)
- **Breaking:** an unknown function is an error before the statement reads a row. Before, a query on an empty table succeeded, as did a `CASE` branch that no row reached. Statements that use a database connection are not checked in advance. (#391)
- `GROUPING SETS ((a), (t.a))` returned only NULLs when `a` and `t.a` are the same column. (#392)
- `GROUPING SETS`, `ROLLUP` and `CUBE` always give the total row for empty input. It was missing when the query had no aggregate, and when the query used the disk. (#392)
- **Breaking:** `x = ANY([1, 2])` is an error that says to use `IN`. It was always false, because `ANY`, `SOME` and `EVERY` are aggregates that take a condition. (#393)
- **Breaking:** text without a colon is not a `TIME`. `CAST('11' AS TIME)` gave 11 days and is now an error, and `TRY_CAST` gives NULL. (#394)
- `CAST` of a `DATETIME` to `TIME` gives its time of day. (#394)
- **Breaking:** `LIKE`, `CHARINDEX`, `INSTR` and `POSITION` follow `SET CASE_SENSITIVE ON`. Before, they always ignored case. `ILIKE` still always ignores case, and the default does not change. (#395)
- **Breaking:** `INSERT INTO` a temp table that does not exist is an error that names the table. Before, it created the table, so a misspelt name took the rows without a message. Create the table with `CREATE TABLE` or `SELECT ... INTO`. With `WHAT_IF ON` it is a warning. (#397)
- **Breaking:** text with only two numbers, such as `2026-05` or `1-2`, cannot be cast to a date or stored in a date column. `CAST` gives an error and `TRY_CAST` gives NULL. Before, the first was 1 May 2026 and the second a day of the current year. Add the missing part, for example `'2026-05' || '-01'`. (#399)
- `LIKE ... ESCAPE NULL`, and `LPAD` and `RPAD` with a NULL pad text, give NULL. (#399)
- `MERGE` into a temp table that does not exist names the table in the error. (#399)
- Closing or reloading a VS Code window stops only the ETL-SQL processes that this window started. Before, it stopped every ETL-SQL process of the user, also a job in a terminal, an Orchestrator and the processes of other VS Code windows. (#400)
- **Breaking:** `BULK INSERT` into a temp table that does not exist is an error that names the table. Before, it reported the rows as loaded, but every value was lost. Create the table first with `CREATE TABLE`. With `WHAT_IF ON` it is a warning. (#402)
- A query with `GROUP BY` an expression without an alias and with `ORDER BY`, such as `SELECT YEAR(t), COUNT(*) ... GROUP BY YEAR(t) ORDER BY 1`, no longer fails with `Unknown column` when its groups are stored on disk. (#404)
- `DATEPART` returned 0 for the documented date parts `WEEK`, `WEEKDAY`, `DAYOFYEAR` and `MILLISECOND`, and `DATENAME` returned the whole date for most parts. **Breaking:** an unknown date part, such as `DATEADD(DAYS, 1, d)`, is an error. Before, the result was 0 or an unchanged date. (#406)
- `JSON_OBJECT`, `XMLATTRIBUTES` and `XMLFOREST` accept a single name and value, and `XMLELEMENT` accepts attributes. **Breaking:** a name without a value and a `NULL` name are errors. (#407)
- **Breaking:** `REGEXP_INSTR` uses its option and flags arguments. Before, the option was read as the flags. `REGEXP_MATCHES` and `REGEXP_SPLIT_TO_TABLE` return no rows for `NULL` instead of an error. (#408)
- **Breaking:** `JSON_MODIFY` with `NULL` removes the key, as its page says. `STRING_ESCAPE` escapes only quotes, backslashes and control characters, and no longer changes letters such as `é`. (#409)
- `GROUPING(column)` works in `HAVING`, for example to keep only the totals of a `ROLLUP`. It also works in `ORDER BY` when it is not selected. Before, it was an unknown function. (#411)
- `ORDER BY` in a grouped query accepts an aggregate or a group expression that is not selected, such as `SELECT region FROM #s GROUP BY region ORDER BY MAX(amount) DESC`, also with `ROLLUP`, `CUBE` and `GROUPING SETS`, and in `SELECT ... INTO`. Before, it was an unknown column. (#412)
- Recorded the owning orchestrator process ID and start time in `child-pids.json` and serialized store updates across processes so concurrent orchestrators in the same folder do not overwrite each other's entries or kill each other's running jobs (#413).
- Improved `ProcessJobExecutor` failure messages when a job process is terminated externally without returning a result (#413).
- **Breaking:** `MATCH_RECOGNIZE` reads the quantifiers `{n}`, `{n,}`, `{n,m}` and `{,m}`; it read them as variables. A variable gives rows back when the rest of the pattern does not match. `FIRST`, `LAST` and aggregates in `MEASURES` use all rows of the match or of the variable, and `A.column` is the last row of `A`. `NEXT` and `AFTER MATCH SKIP TO NEXT ROW` work. Pattern symbols and skip options that are not supported are errors. (#414)
- **Breaking:** `COMPARE DATASETS` reports a change of only upper or lower case. A key that is in one dataset more than once, and an existing diff table with other columns, are errors; rows or values were lost without notice. (#415)
- **Breaking:** A character that is not part of the language is a syntax error. It was removed, so `SELECT a | b` returned `a` with the name `b`. For bit operations, use `BITOR`, `BITAND`, `BITXOR` and `BITNOT`. (#416)
- **Breaking:** `DayOfWeek` from `GENERATE CALENDAR` is 7 for Sunday, as documented. It was 0. (#417)
- **Breaking:** An `EXECUTE portal BEGIN ... END` block with a syntax error is an error, and none of it runs. The statement with the error was skipped without notice, and the others ran. The checks of a configuration promotion and of a tenant bundle report it too. (#418)
- **Breaking:** `SELECT @a = x FROM t` sets the variable. It compared the values and returned the result, and the variable did not change. More than one row is an error. (#419)
- **Breaking:** `SELECT x INTO @a` sets a variable that is declared with a type such as `INT`. The variable became a table and could not be used as a value. (#420)
- **Breaking:** A call of a procedure or function with too many arguments, a missing argument or an unknown parameter name is an error. Extra arguments were ignored, and missing ones were `NULL`. (#421)
- A query can join a view to another view that reads it. It failed with "Recursive view reference detected". (#422)
- **Breaking:** A subquery that is used as one value is an error if it returns more than one row or column. The first one was used. (#423)
- `ROLLBACK` restores a temporary table that is partly on disk. Rows on disk were lost after `TRUNCATE` or `DELETE`, and new rows on disk stayed after `INSERT`. (#424)
- **Breaking:** `SET` converts the value to the declared type of the variable, as `DECLARE` does. `DECLARE @x INT; SET @x = 2.7` gave 2.7 and now gives 2, and text that is not a number is an error. (#425)
- **Breaking:** The parameters and results of procedures and functions, and variables that get an `OUTPUT` value, are converted to their declared type. `EXEC p 2.7` gave an `INT` parameter the value 2.7, and `EXEC p 'abc'` gave it the text. Now the first gives 2 and the second is an error. (#426)
- `SELECT ... FROM a MINUS SELECT ...` is a set operation when nothing is between the table name and `MINUS`. `MINUS` was taken as an alias, so the script ran two queries. (#427)
- `TOP 0 WITH TIES` returns no rows. It failed with an index error. (#427)
- An output column with the name of another source column, such as `UPPER(name) AS name`, has its own value next to a window function or `QUALIFY`. It had the value of the source column. (#428)
- `ORDER BY` uses the output column when a source column has the same name, also for a sort on disk. (#428)
- `ORDER BY` with a window function works when the select list has none. The rows were not sorted. (#428)
- `CASE <window function> WHEN ...` calculates the window function. (#428)
- `SORT_LIST(list, 'DESC')` sorts from high to low. The direction was ignored. A list with integers and decimals can be sorted. (#429)
- `APPEND_TO_LIST` and `ADD_TO_LIST` with a `NULL` list return a list with one item. They returned `NULL`. (#429)
- The list functions give an error for a value that is not a list. They returned it unchanged. (#429)
- `ERROR_NUMBER`, `ERROR_LINE`, `ERROR_SEVERITY` and `ERROR_STATE` return `NULL` outside a `CATCH` block. They returned 0. (#429)
- `[]` is an empty list in every expression. In a `SELECT` it was read as a column name. (#429)
- An `INSERT` that fails adds no rows. A part of its rows stayed in the temp table, and a later `ROLLBACK` could fail. (#430)
- `FOREIGN KEY` works on temp tables. A correct row was refused when the other table had a `PRIMARY KEY`, and a table that refers to itself made the `INSERT` hang. (#430)
- `CHECK` accepts a row when its condition is unknown because of a `NULL`, as in standard SQL. (#430)
- `CREATE UNIQUE INDEX` on several columns makes the combination unique. It made each column unique. `DROP INDEX` ends the rule. (#430)
- `ALTER TABLE ... ADD` gives the `DEFAULT` to the rows that are already there. They got `NULL`. Types such as `DECIMAL(6, 2)` work there. (#430)
- A second `AT TIME ZONE` converts the result of the first. It was ignored. (#431)
- `AT TIME ZONE` gives an error for a value that is not a date and time. It returned the value unchanged. (#431)
- `EXPECT` rules work with the JSON spill format. In a statement with a `UNIQUE` rule, every row passed. The default format was not affected. (#432)
- `EXPECT EXPR` skips a row when its condition is unknown because of a `NULL`, as the other rules do. (#432)
- An `ON FAILURE` clause that no column uses is an error. It was ignored. (#432)
- `AT TIME ZONE` accepts all Windows time zone names on new Linux versions such as Ubuntu 26.04. `India Standard Time` and six others were unknown there. (#434)
- `GENERATE CALENDAR` always writes English month and day names. They were in the language of the server. (#434)
- `GENERATE` has all its documented generators: `SEQUENCE` without a start, `RANDOM(12)`, `RANDOM_DATE`, `CHOICE` and `VALUE` wrote their own text into every row. An unknown generator or a wrong argument is now an error. (#435)
- `@@ROWCOUNT` after `BULK INSERT` no longer counts the rows that `MAXERRORS` skipped. (#436)
- `XMLTABLE` accepts a `COLUMNS` list, as its reference page says. XML that is not well formed is an error instead of an empty table. (#439)
- **Breaking:** `WAITFOR DELAY` and `WAITFOR TIME` refuse a value that is not `hh:mm:ss`. `'3'` waited 3 days, and NULL did not wait. (#441)
- **Breaking:** `WAIT UNTIL` keeps waiting for a `DECIMAL` or `SMALLINT` 0 and for the text `'false'`. The script went on too early. (#441)
- **Breaking:** `WHILE` runs for a number that is not 0, as `IF` does. The loop never ran. (#441)
- **Breaking:** `EXPECT SCHEMA` checks `NOT NULL`, and `nullable` in a JSON specification. It fails if a row has NULL in that column. Both were ignored. (#442)
- **Breaking:** `EXPECT SCHEMA` no longer accepts a `TIME` column as `UNIQUEIDENTIFIER`, or the other way round. (#442)
- `WATERMARK` no longer skips rows without an error. This happened after a `ROLLBACK`, after an error that `CATCH` handled, with `INITIAL = @variable`, and when another output column had the name of the watermark column. (#443)
- `WATERMARK` no longer loads the last rows again when a time has more than three decimals, or when the column has an alias. (#443)
- **Breaking:** A query with `WATERMARK` that can skip or repeat rows is an error, such as one without the watermark column in the select list. See the rules on the reference page. (#443)
- **Breaking:** `GENERATE_SERIES` no longer returns only a part of a long series. More than 1,000,000 values is an error, and so is a start, stop or step with a fraction, which was rounded before. (#444)
- **Breaking:** `INSERT`, `BULK INSERT` and `MERGE` no longer lose the value of a column that the target does not have. An unknown column, or one that is named twice, is an error before anything is written. (#445)
- **Breaking:** A line break inside a quoted CSV field stays in the field; it used to split the row in two. A quote that never closes is an error, and a quote inside a field, such as `5" pipe`, no longer hides the next delimiters. `ROW_DELIMITER` is also used for writing, and an `INSERT` into a file whose last line has no line break starts a new row. (#446)
- **Breaking:** `BULK INSERT` gives an error for an option or value that it cannot use, such as `LASTROW` or a misspelled `MAPPING`. With `FIRSTROW = 3` or higher it uses the names in line 1, and it no longer loads one column twice when the skipped line has two equal values. (#447)
- **Breaking:** A file connection gives an error for an option value that it does not know, such as a misspelled `DELIMITER`; it used to read or write the file with another setting. `COMPRESS = TRUE` now also works for `JSON`, `XML` and `EXCEL`, and `DELIMITER = '\t'` is a tab. A character that the `ENCODING` does not have, such as `€` in `ANSI`, is an error; it was written as `?`. (#448)
- Rows that branches of `PARALLEL` insert at the same time get their own `IDENTITY` numbers; some rows used to get the same number. (#449)
- **Breaking:** `FOR` and `PARALLEL FOR` give an error for a start, end or step that is NULL or has a fraction, and for a step of 0. A `PARALLEL FOR` without numbers does nothing; it used to stop with an internal error. `CONTINUE` ends one iteration of `PARALLEL FOR`. (#450)
- **Breaking:** A sum over the branches of `PARALLEL`, such as `SET @t = @t + 1`, is an error; it used to lose the values of the other branches. (#451)
- **Breaking:** `ASSERT TABLE` fails for texts such as `'007'` and `'7'`, for different binary values, and for times that differ in the fraction of a second. It used to pass. (#452)
- **Breaking:** `1e3` is the `FLOAT` number 1000. It used to be the number 1 with the column name `e3`. (#453)
- **Breaking:** `SELECT a 1`, `SELECT a @b` and `SELECT 0b101` are errors. They used to return the first value in a column with the name `1`, `@b` or `b101`, so a missing comma or operator was not found. (#454)
- **Breaking:** Text such as `1,5` is not a number any more. It was read as 15. A comma can only separate groups of three digits, as in `1,234`. (#455)
- **Breaking:** `CAST` of a number that is too large for `FLOAT` or `REAL` is an error. It gave infinity. (#456)
- **Breaking:** `CAST('24:00:00' AS TIME)` is an error. It gave 24 days. `TIME(n)` cuts the fraction to `n` digits. (#457)
- **Breaking:** A `VARBINARY(n)` column refuses a value of more than `n` bytes. It stored the longer value. (#458)
- `ROUND`, `ABS`, `FLOOR`, `CEILING`, `MOD`, `TRUNCATE` and `SAFE_DIVIDE` give the right result for a `FLOAT` below 0.0001, and `=` finds it equal to the same number. They gave NULL, 0 or false. Math functions read text the same way on each computer. (#459)
- The Avro connector writes numbers and dates in a text column the same way on each computer. A German format gave `1,5` for 1.5. (#460)
- **Breaking:** `CAST` to `DATEONLY`, `TIMESPAN` or `BYTEA` converts the value, as with `DATE`, `TIME` and `VARBINARY`. It returned the value unchanged. (#461)
- **Breaking:** `MONEY` rounds a value to 4 decimals, as the reference says. It kept all of the decimals. (#462)
- `MERGE` accepts the name of a table that has no alias, as in `MERGE INTO #a USING #b ON #a.id = #b.id`. (#464)
- `MERGE` refuses a target and a source with the same name. Before, two equal aliases made every row match, so it could change or delete the wrong rows. (#464)
- `GROUP BY`, `DISTINCT`, `UNION` and `PARTITION BY` do not merge texts with different spaces at the start or with tabs. (#465)
- `MERGE` matches every target row whose key is equal, such as `'AB'` and `'ab'`. It skipped some of them, and `WHEN NOT MATCHED BY SOURCE THEN DELETE` deleted those rows. (#466)
- A division after a whole `FLOAT`, `MONEY` or `DECIMAL` result keeps the fraction. `SUM(money) / 7` was `2` and not `2.857` when the sum was `20`. (#467)
- `AVG`, `MEDIAN`, `ROUND`, `FLOOR` and `CEILING` of a `DECIMAL`, and `SUM` of numbers stored as text, are `DECIMAL`, so `AVG(i) / 2` keeps the fraction. A whole result has a decimal place: `FLOOR(3.5)` is `3.0`. (#467)
- A count or a position can be a whole `DECIMAL`. `ROUND(x, 2.0)` rounded to 0 places and `LPAD(s, 3.0)` returned `NULL`. (#467)
- A condition that uses two tables runs after both are joined, also when the second table is in an `IN` list, a `LIKE` pattern, `IS DISTINCT FROM`, `AT TIME ZONE` or a subquery below `NOT` or `BETWEEN`. The query stopped with `Unknown column`. (#470)
- `COALESCE`, `ISNULL`, `IFNULL`, `NVL`, `NVL2` and `DECODE` evaluate only the arguments they need, so `COALESCE(63, 1/0)` is 63 and not an error. (#471)
- Error messages show numbers and dates as the script writes them. On a computer with German settings, `CAST(999.995 AS DECIMAL(5,2))` reported the value as `999,995`. (#472)
- SQL that ETL-SQL writes back from a script keeps the decimal point on every computer, in `USING SAMPLE`, `MARGINS`, `CREATE ALERT`, `ASSERT JOB` and the `TOLERANCE` of `ASSERT TABLE`. With German settings it wrote `2,5` for `2.5`, which is not valid. (#472)
- The sample database finds a table when its name has a schema, such as `demo.dbo.Employee`. It used the first table instead. (#472)
- `ALTER TABLE ... RENAME COLUMN` on a temp table keeps the values of rows on disk. The column was `NULL` in those rows, without an error. This also happened to small tables in a script with section labels, because a label saves the tables to disk. (#477)
- The values of a dropped column do not come back when a new column gets the same name. (#477)
- **Breaking:** `ROLLBACK` undoes `ALTER TABLE ... ADD`, `DROP COLUMN` and `RENAME COLUMN` on a temp table. The changed columns stayed. (#477)
- After `--resume`, a table that `ON FAILURE QUARANTINE TO` made has its rows. It was empty, without an error. (#478)
- After `--resume`, a temp table still has its indexes, so a `CREATE UNIQUE INDEX` refuses duplicates as before. (#478)
- After `--resume`, `SELECT COUNT(*)` of a temp table works. It failed with `physical row-count validation failed`. (#478)
- After `--resume`, `TRUNCATE TABLE` starts the `IDENTITY` numbers again. (#478)
- A `SELECT` that fails closes its source. If its first rows were already read, a source file stayed locked until the end of the run. (#479)
- Runtime errors for unknown columns, including CSV projections, now point to the misspelled identifier in the script when its source location is available (#481).
- The onboarding index now describes the current migration guide without pointing readers to an outdated release (#482).
- CLI execution errors now say when the script location is unavailable instead of showing line and column zero (#490).
- A scheduled run that shows as finished has its statements and its other details. For a moment after the end, the log of the run could be empty. (#493)
- An apostrophe or a parameter marker in a comment does not disturb the parameters of a native SQL block on an ODBC connection. The values could go to the wrong markers. (#494)
- ODBC connections read a native SQL block with the quoting rules of the database behind the driver, such as `'it\'s'` for MySQL and `$$ ... $$` for PostgreSQL. (#494)
- A `WITH` value that no marker uses is not sent to an ODBC driver. (#494)
- A semicolon in a comment, in a quoted name or in a string such as `q'[a;b]'` does not split a native SQL block for Oracle. The block failed, or a part of it ran as a statement. (#495)
- A comment before a PL/SQL block, such as `-- load` before `BEGIN`, does not break the block, and a comment after the last statement is not sent as a statement. (#495)
- A native Oracle block can use `WITH` values and a string such as `q'[it's]'` in one statement. The Oracle driver refused it. (#495)
- `:p0` in a comment or a string of a native Oracle block does not count as a parameter. (#495)
- A `?` in a native SQL block for SQL Server is not a parameter if it is in a comment that contains another comment. The same is true for Oracle strings such as `nq'[it's ?]'`. Before, the wrong value could be used, or the block failed. (#496)
- A Cypher relationship without a direction, as in `(a)--(b)`, does not hide the named parameters after it. (#497)
- `session clear` and `CLEAR SESSION` try again when another program has a file of the session open for a moment, such as a virus scanner. If the file stays in use, the error names it. The command used to stop with a stack trace. (#502)
- A native `EXECUTE` block accepts procedural code with `END IF;`, `END LOOP;`, `END WHILE;`, `END REPEAT;` and `END FOR;`. The script did not parse before. (#515)
- Corrected the FLATFILE reference to show the generated column names (`Col1`, `Col2`, …) for headerless delimited files without an explicit schema. (#516)
- A CTE keeps the types of its columns. Every value became text before, so `i / 4` on an `INT` had a fraction and `WHERE b = 1` on a `BIT` lost rows. (#517)
- In a grouped query, a window function inside an expression has its value, such as the change to the month before in `SUM(a) - LAG(SUM(a)) OVER (ORDER BY m)`. It was `NULL` before. Its window can use every `GROUP BY` key, and `QUALIFY` compares the value of the column that it names. (#518)
- `PERCENTILE_CONT` and `PERCENTILE_DISC` without `WITHIN GROUP (ORDER BY ...)` are an error that shows the right form. They returned `NULL` before. (#519)
- `HAVING` can use an expression of `GROUP BY` with an operator, such as `GROUP BY id % 2 HAVING id % 2 = 1`. It was an unknown column before. It also works with `ROLLUP`, `CUBE` and `GROUPING SETS`. (#520)
- **Breaking:** `FILTER` on a function that is not an aggregate, such as `LAG` or `UPPER`, is an error. It was ignored before, so the result looked filtered and was not. (#523)
- `RANK`, `DENSE_RANK`, `PERCENT_RANK` and `CUME_DIST` without `ORDER BY` are an error for every table. Large tables got values without meaning, and empty tables got no error. (#524)
- Lineage includes functions in simple CASE inputs. Markdown exports combine duplicate observations and show transformation details. Inline column tags appear once in `eng.tags`.
- UPDATE linting checks declared temp columns and points to the assignment when a column is missing.
- `eng.lineage` and the Markdown export of lineage show a row for each statement that writes a column in a different way. Before, several statements became one row. (#532)
- **Breaking:** A query that runs in a connected database keeps `DISTINCT`, `FILTER` and `WITHIN GROUP` of its aggregates. `COUNT(DISTINCT customer)` counted every row before, on SQL Server, PostgreSQL, MySQL, Oracle, Snowflake, BigQuery and ODBC. (#533)
- **Breaking:** `OUTPUT` is refused when a connected database makes the `UPDATE`, `DELETE` or `MERGE` itself. Before, the change succeeded and the audit table stayed empty without a message. (#537)
- A `MERGE` between two tables of one SQL Server connection accepts any table names and aliases. Before, only `T` and `S` worked. (#537)
- A run that crashes while it reads or writes an encrypted file no longer leaves the decrypted copy in the temporary folder for good. The next start of ETL-SQL, the Portal or the Orchestrator removes it. (#539)
- `COMPRESS FILE` and `COMPRESS DIRECTORY` keep the existing archive when the source doesn't exist. (#539)
- A program that is killed while it creates the machine key no longer leaves an empty `machine.key` that stops every later start. The error for an incomplete key file now names the file. (#540)
- SCD2 writes to the target's columns by their real names, so a PostgreSQL table that was created with unquoted names works with the default options. (#588)
- A PostgreSQL `time` column keeps its seconds and fractions. Reading it used to drop them, so a `MERGE` or `TRANSFORM` also changed rows that it did not update. (#592)
- `DATEPART`, `DATEDIFF`, `DATEADD`, `DATENAME` and `DATE_TRUNC` on a table of a database that lacks them now run in the engine. They failed because the date part was sent as a column name. On SQL Server, week numbers, weekdays and quarter names now always follow the reference. (#594)
- `MOBILE_LAYOUT` works on screens up to 768px wide. Its order and columns were ignored there, and the page always had one column in the order of the desktop layout. (#596)
- `invoke-release.sh` no longer reports a published package as missing by chance. The check could mistake a stopped pipe for a missing file. (#597)
- **Breaking:** Scheduled jobs save and read `WATERMARK` and `SET_JOB_STATE` values again. Since v0.18.0 these values were lost, so an incremental job loaded all rows in each run. The first run after the upgrade loads all rows once more, and later runs load only new rows. (#605)
- **Breaking:** A script that is called with `RUN SCRIPT` now uses the saved state of the script that was started. Before, it read its own `.etlstate` file but saved to the file of its caller, so it loaded all rows again. (#605)
- The saved state is no longer lost if a script ends with `RETURN` or sets it in a `PARALLEL` block. (#605)
- `EXPORT REPORT` no longer saves the state of the calling script too early. If that script failed later, the next run could skip rows. (#605)
- In an interactive session, a script no longer saves state that an earlier, failed script set. (#605)
- A pipeline that is run from the Portal can use its saved state only if the user has `MANAGE` on the pipeline's Orchestrator job, or if the script is the version that the job stores, such as the scheduled version. Otherwise a script that uses the state fails. (#605)
- **Breaking:** A script that isn't an Orchestrator job fails if its `.etlstate` file can't be read or saved. Before, it only logged a warning, ended as a success and could load the same rows again in each run. (#605)
- **False table-not-found lint warning on filesystem table functions**: `SchemaValidationRule` now recognizes `TableReference.FunctionCall` (such as `DIRECTORY('inbound')`, `FILE_LIST(...)`, and `REMOTE_FILE_LIST(...)`) and inline `VALUES` table references so valid queries, aliases, and joins no longer report `Table 'DIRECTORY' not found in connection 'eng'` while preserving legitimate missing-table diagnostics.
- **Filesystem reference documentation accuracy**: Aligned `docs/reference/functions/file-path/file_list.md` and `directory.md` to the implemented 5-column schema (`NAME`, `PATH`, `EXTENSION`, `SIZE`, `LASTMODIFIED`), distinguishing it from the 7-column `DIRECTORY` connector schema, and clarified `DIRECTORY` connector absolute, script-relative, working-directory-relative, and nested `RUN SCRIPT` path resolution in `docs/reference/connectors/services/directory.md`.
- Preserve all projected columns when a joined subquery returns no rows on the right side of an outer join.
- Keep client timeouts when using the BigQuery emulator, which rejects the SDK's numeric server timeout field.
- **Re-running `CREATE CONNECTION db AS SQLITE(DATABASE = ...)` in an interactive session keeps
  its database.** The second run (a second F5 in VS Code or the TUI) and `CREATE OR ALTER
  CONNECTION` rebuilt the connection from its `Path`, which the database connectors fill with a
  label, so SQLite failed with "Format of the initialization string does not conform to
  specification". They now start from the target the connection was declared with, and a
  structured connection is rebuilt from its merged options, so changing `DATABASE` retargets it.
  An option-only `CREATE OR ALTER` (`SQLITE(BUSY_TIMEOUT_MS = 50)`) keeps the existing target.
  Option values in the re-run also expand `${NAME}` like a first run
  (`ConnectionDeclarations.cs`, `CreateConnectionStatementHandler.cs`,
  `ConnectionUpsertTests`, `ConnectionUpsertDatabaseTests`, and Codex's
  `SqliteConnectionDeclarationTests`).
- **`ALTER CONNECTION` keeps the connection string of BIGQUERY, MYSQL, ODBC, ORACLE, POSTGRES,
  SNOWFLAKE and SQLITE connections.** It used the same label as the new connection string
  (`AlterConnectionStatementHandler.cs`).
- **Dataset refresh during key rotation**: a dataset refreshed while its at-rest key was being rotated could lose the refreshed data or become unreadable. Every dataset write now creates a new file, and one catalog update switches readers to the new file and its key version together. This also holds when a process stops part way, and when several Portal nodes share a catalog.
- **Overlapping dataset writes**: a refresh, `CREATE OR ALTER DATASET` or `PUBLISH DATASET` that started before newer data was stored no longer replaces it, brings back a deleted dataset or undoes an edit. The statement reports that the dataset changed and can be run again. Two runs that define the same dataset identically keep the first result, and neither fails.
- **Secure static `HELP` rendering**: Added `ILogger.WriteStaticDocumentation` and `SecretRedactor.RedactRuntimeSecrets` so static connector option descriptions (`PASSWORD:`, `PRIVATE_KEY_PASSPHRASE:`) are no longer redacted in `HELP` output while runtime secrets and ordinary log redaction remain fully enforced.
- **`HELP BULK INSERT` mapping**: Preserved compound `Keywords` subtopics in `LanguageHelpRegistry` so both `HELP BULK INSERT` and `HELP BULK` resolve cleanly.
- **`HELP DIRECTORY`**: Bare `HELP <name>` opens the exact top-level page again (statement, keyword, operation) before the function page, so `HELP DIRECTORY` is directory management and `HELP FUNCTION DIRECTORY` is the table-valued function. `HELP REPORT` opens the report index.
- **Offered `HELP` commands**: Every candidate command now resolves to its topic. Hyphenated page names such as `SELECT-MODIFIERS` are offered quoted, and a group with no page of its own (`SEND`) offers its sub-topics.
- **Money Command triggers and placeholders**: The loader rejects triggers that are not a single `$` token and placeholders that are empty, whitespace-only, nested or unbalanced, and `HELP SNIPPETS` says why a user file was skipped.
- **Documented example**: `HELP CONNECTION PG` was replaced with `HELP CONNECTION SNOW`.
- Docker workers can start with a read-only capability grant under the current path policy.
- Corrected the documentation for relative file paths, script log locations, `--log`, `ASSERT JOB` row counts and UTF-8 byte order marks. (#164)
- Corrected the documented defaults for profiling, spill encryption, spill compression and hash partitions, and the `eng.profile` column names. (#179)
- The published grammar includes `DELETE DIRECTORY ... WITH (RECURSIVE = ...)` and `DECRYPT FILE ... TO DIRECTORY`, and lists only the options that each archive, encryption and native SQL statement accepts. (#190)
- The `DELETE DIRECTORY`, `DELETE FILE` and `SYNC DIRECTORY` pages explain what is deleted, remote paths, `IF EXISTS` and `SET WHAT_IF`. (#191)
- The bundled VS Code walkthrough pipeline and the Quickstart's scripts now run again when you
  press **F5** a second time in the same file. The editor keeps one session per file, so the
  second run used to stop with `Connection 'demo' already exists`. They now start with
  `SET INTERACTIVE_MODE ON;`, as the Academy samples do.
- **Cancelling a run stops a native `EXECUTE conn BEGIN ... END` block on every connector.** The
  block handler called `ExecuteRawSql` without the run's cancellation token, and loaded `INTO`
  without it, unlike `EXEC (...) AT`. The built-in database connectors already stopped, because
  they fall back to the run's token when none is passed. A connector without that fallback ran
  the block to the end. The handler now passes the token to both calls
  (`ExecutePushdownStatementHandler.cs`, `NativeBlockCancellationTests`).
- **A native block keeps the connection name inside strings and comments.** `EXECUTE ehr BEGIN ... END`
  removes the ETL-SQL qualifier `ehr.` so `FROM ehr.dbo.T` reaches the database as `FROM dbo.T`, but
  it also removed it from text: `'see ehr.notes'` arrived as `'see notes'`. It is now removed only
  in SQL code. Strings, quoted identifiers, comments and the connection's own quoting (`[...]` on
  SQL Server, `$$...$$` on PostgreSQL, backticks and `#` comments on MySQL, `q'[...]'` on Oracle)
  reach the database as written (`ParameterUtility.StripQualifier`, `ParameterUtility.DialectOf`,
  `ExecutePushdownStatementHandler.cs`, `NativeBlockQualifierTests`).
- **Snowflake and BigQuery blocks accept the documented parameter markers.** `EXECUTE conn WITH (...)`
  documents `?`, `?1` and `@p0` for every connection, but these two sent the SQL untranslated.
  Snowflake bound its values as `"0"`, `"1"`, one off from its own one-based positions, and BigQuery
  bound `@p0`, `@p1`, so a block written with `?` failed. Snowflake markers now become positional
  `?` with one binding per marker, numbered from `"1"` (a reused `?1` binds its value again), and
  BigQuery markers `@p0`, `@p1`. A marker inside a string, quoted identifier or comment is text, and
  so is one in Snowflake's `$$` bodies and `//` comments, or in BigQuery's backtick identifiers,
  `#` comments and triple-quoted strings. The reference notes that BigQuery types a `NULL` value
  as `STRING` (`ParameterUtility.ProcessParameters` takes a marker format,
  `SnowflakeDataSource.PrepareRawSql`, `BigQueryDataSource.PrepareRawSql`,
  `WarehouseMarkerContractTests`, `ParameterUtilityTests`).
- **A BigQuery retry no longer runs a query twice.** A transient error (HTTP 408, 429, 500, 503 or a
  timeout) retried the whole query. When BigQuery had already accepted the job and only the
  response was lost, the retry submitted a second job, so a `MERGE`, `UPDATE` or `INSERT` could
  change the rows twice. Each query now gets one job ID before the first attempt. A retry that finds
  the job already exists (409) reads that job instead of starting another one. Waiting for results
  retries on its own, without resubmitting (`BigQueryDataSource.RunQueryAsync`,
  `BigQueryJobRetryTests`).
- **`EXECUTE conn INTO #t BEGIN ... END` captures the last result-producing rowset.** SQLite read
  only the first rowset, so `SELECT 11; SELECT 22;` captured 11. Oracle loaded every statement's
  rows under the first statement's columns. SQL Server and ODBC dropped an empty rowset after the
  first, so `INTO` kept an earlier result instead of the empty one. Now the last statement that
  returns columns wins, empty or not; statements without a rowset (`INSERT`, DDL) never replace
  it; and a block whose statements return no rowset at all keeps its row-count result. A failure
  later in the block still leaves `#t` as it was (`SqliteDataSource.cs`, `OracleDataSource.cs`,
  `SqlServerDataSource.cs`, `OdbcDataSource.cs`, `ExecutePushdownStatementHandler.cs`,
  `SqliteExecuteCaptureTests`, and `ExecuteCaptureContractTests` on PostgreSQL, SQL Server,
  Oracle and MySQL).
- **A SQL Server or ODBC rowset of exactly 10,000 rows no longer absorbs the next rowset.** Its
  index advanced only when a final partial batch was sent, so the following rowset joined it.
- **`EXEC (...) AT conn` counts rowsets, not 10,000-row batches.** `@@RESULTSETS` counted each
  batch of a large rowset as a result set, and `LastResult` held only the final batch
  (`ExecStatementHandler.cs`).
- **`EXECUTE ... WITH` binds `?` and `?1`, `?2` on SQLite.** Only the compiler's `@p0` names
  bound: `SELECT ? + ?` failed with "Must add values for the following parameters: , " and
  `?2 - ?1` with "... ?1, ?2". Sequential, indexed, repeated, out-of-order and multi-digit
  markers now bind natively (`SqliteDataSource.cs` and `SqliteExecuteParameterTests`).
- **Parameter markers are no longer replaced inside native text.** With `WITH` values supplied,
  PostgreSQL returned `SELECT '?'` as `'@p0'`, and every connector rewrote `?` inside string
  literals, quoted identifiers, comments and PostgreSQL dollar-quoted bodies. The translator now
  reads the SQL lexically per dialect and leaves PostgreSQL's `?|`, `?&`, `@?`, `?-` and `?#`
  operators alone. `?0` and a marker past the last `WITH` value fail with an error that names the
  marker (`ParameterUtility.cs`, `ParameterMarkerTranslationTests`, and
  `ExecuteParameterContractTests` on PostgreSQL, SQL Server, Oracle and MySQL).
- **Oracle numbers bare `?` across the statements of a block.** Each statement restarted at
  `:p0`, so the second statement's `?` took the first value; and every value was bound to every
  statement. Markers are translated over the whole block, and each statement binds only the
  values it names (`OracleDataSource.cs`).
- **ODBC binds `?1`, `?2` and repeated markers.** They reached the driver as text; they now bind
  in position like the compiler's `@p0` names (`OdbcDataSource.BindPositionally`).
- **`RUN SCRIPT`, the TUI editor, `REFRESH DATASET` and local `EXEC (...)` send an
  `EXECUTE ... BEGIN ... END` body exactly as written.** They parsed without the script text, so
  the body was rebuilt from ETL-SQL tokens: comments were dropped and `[what?]` lost its
  brackets, so its `?` became a parameter (`RunScriptStatementHandler.cs`, `ConsoleEditor.cs`,
  `RefreshDatasetStatementHandler.cs`, and `ExecStatementHandler.cs`).
- **`EXECUTE 'child.etlsql'` sends a child's native blocks as written**, as `RUN SCRIPT` already
  does: it parsed the child without its source, so a block was rebuilt from ETL-SQL tokens
  (`ExecuteStatementHandler.cs`).
- **`@pN` past the last `WITH` value, and an index too large to read, are errors that name the
  marker,** like `?N`. A `?` after an escaped `]]` inside a bracketed identifier stays text. Found
  by Codex's `ParameterUtilityTests` while merging (`ParameterUtility.cs`).
- **Bare `THROW;` in `CATCH` re-raises the caught error (#163).** It raised `An explicit error was
  thrown.` with number 50000, losing the caught message, number and state. Every statement clears
  the last-error record used for `@@ERROR`, including the `THROW` itself, so the re-throw never saw
  the error. `THROW;` now re-raises the error the enclosing `CATCH` block is handling, the same one
  `ERROR_MESSAGE()` and `ERROR_NUMBER()` return, including from a nested `CATCH`. A `THROW;` outside
  `CATCH` is unchanged. The zero-failure quarantine part of #163 is not included.
- **A `#temp` quarantine target exists even when no row fails (#163).** `ON FAILURE QUARANTINE TO #q`
  created `#q` only when it captured a row, so a later `SELECT … FROM #q`, as in the documented
  `HANDLING = SCRIPT` examples, failed with `Unknown source '#q'` on clean data. The statement now
  creates `#q` empty, with the columns a captured row would have given it. An existing `#temp` target
  is left as it is and is never truncated or replaced. A dry run creates nothing. Durable targets are
  unchanged: they are written only when a row is captured. A statement that reads no input rows
  still creates `#q` when it reads one table or subquery without a join, grouping, aggregate or
  window function, taking the source's columns. Otherwise its columns are unknown without a row,
  and `#q` is not created. The data-quality rules reference lists which statements qualify.
- **Parquet reads normalize connector-native values at the boundary (#176).** Parquet.Net 6
  returned `ReadOnlyMemory<char>` and `ReadOnlyMemory<byte>` values from nullable columns, which
  caused uncast Parquet strings to mis-group in `GROUP BY`, drop rows in `ExternalJoinEngine`,
  serialize as JSON character arrays under `ExternalSortEngine`, and fail Arrow `#temp` spill and
  session persistence. `ParquetDataSource` now disposes `RawColumnData`, normalizes supported
  Parquet scalar types to engine-supported CLR values (`string`, `byte[]`, lossless integer/time
  widening), reads decimals via `UseBigDecimal = true` with exact 96-bit / 28-scale conversion, and
  rejects out-of-range decimals, `INTERVAL` columns, and nested/repeated columns with an explicit
  `ExecutionException` (`ParquetDataSource.cs`, `ParquetBoundaryNormalizationTests`,
  `docs/reference/connectors/files/parquet.md`).
- **The spill settings reference no longer lists settings that do not exist (#177).** `SET SORT_SPILL_THRESHOLD`
  and `SET SPILL_FORMAT` were documented but rejected by the parser, and `Engine.SortSpillThreshold` was
  suggested in appsettings.json although nothing reads it.
  - **What changed:** a sort writes a chunk to disk when the chunk reaches `EXTERNAL_SORT_CHUNK_SIZE` rows
    (`Engine:ExternalSortChunkSize`) or the memory budget, and the pages now point there. The spill format is
    the administrator setting `Security:SpillFormat` (`Arrow`, the default, or `Json`); scripts cannot change
    it, and `AUTO` and `PARQUET` were never accepted values.
  - **Compatibility:** documentation only; spill behaviour and settings are unchanged.
- **`ERROR_LINE()` in `CATCH` reports the failing line (#180).** It returned `0` for an explicit
  `THROW` and for runtime errors. The failing statement recorded its line, but each enclosing block
  the error passed through overwrote that record with its own line, and a block's line is `0`. The
  innermost failing statement's record is now kept, so `ERROR_LINE()` returns the line of the
  statement that failed at any nesting depth, and a bare `THROW;` carries that line to an outer
  `CATCH`. The other two #180 items (linter warnings on `INSERT INTO #t (cols)` and markup in
  external-join logs) are not part of this change.
- **No false column warnings on `INSERT INTO #temp (columns)` (#180).** The linter warned
  `Column 'a' not found in target table '#t'` for every listed column of a temp table, even when
  `CREATE TABLE #t` declared it, in `etl-sql` lint output and the `LINT` statement. Declared columns now
  pass and an undeclared one still warns. A temp table whose columns the script does not declare (for
  example one built by `SELECT … INTO`) is not checked, as columns read from it are not. The editor was
  not affected.
- **Engine spill messages no longer print raw markup (#180).** Messages such as
  `HYPER-SCALE: Right side (N rows) exceeds threshold. Using ExternalJoinEngine.` appeared wrapped in
  literal `[yellow]…[/]` tags in console output and logs. They are now plain text shown in the intended
  color, for joins, window functions, PIVOT and fuzzy joins.
- **A missing or unreadable source file is an error, not an empty table (#181).** FLATFILE, JSON,
  PARQUET, XML and EXCEL read a missing file, or a directory given as the path, as zero rows and
  succeeded. Explicit column lists then invented the schema, so `EXPECT SCHEMA` passed and `TRY/CATCH`
  saw nothing. All six file connectors (AVRO included) now raise an ordinary, catchable error naming
  the file: "File 'x.csv' was not found." or "'x' is a directory, not a file."
- **An empty source keeps its columns, and names are checked as on a populated one (#181).** A file
  with no rows is still a valid table, and where it has a schema the schema is kept, so `SELECT *` sees
  it: a header-only CSV, a CSV with a template or an inline header, a zero-row Parquet file, an Avro
  file with no records and an Excel sheet with only a header row. In a `SELECT` or `SELECT … INTO` that reads only files and
  temporary tables (by connection name or as `<conn>.FILE`), a column name the source does not have
  now fails whether or not the source has rows, and an output alias such as `zz AS zz` does not hide
  it. `INSERT … SELECT`, `UNION`, CTEs and subqueries in `FROM` check names only when a row is read. A source with no schema has no columns, and any
  named column fails: a zero-byte or header-less CSV with no rows, a `[]` JSON file and an XML file
  with no rows.
- **A failed source never empties the destination (#181).** `SELECT … INTO`, `INSERT`, `MERGE`,
  `DELETE` and `UPDATE` that read a missing, directory or locked file fail before the destination is
  touched. `SELECT … INTO` a FLATFILE or JSON destination now replaces the file through its staging
  file without emptying it first, so a source that fails mid-read leaves the existing file as it was.
  The replacement has the query's columns, whatever columns the old file had. A `SELECT … INTO #t`
  that fails no longer leaves an empty `#t` behind for a later `EXPECT SCHEMA` to pass on.
- **`UPDATE`, `DELETE` and `MERGE` against a missing file fail (#181).** They succeeded and left an
  empty file behind (`MERGE` wrote blank lines and lost its rows). `INSERT` and `SELECT … INTO` still
  create a missing destination.
- **`TRUNCATE TABLE` leaves a valid empty file (#181).** On a FLATFILE it keeps the header. On a
  PARQUET connection it leaves a Parquet file with the same schema and no rows, so a later read returns
  the columns and a later `INSERT` appends to them. Both used to delete the file, which would now read
  as missing. A PARQUET file whose schema cannot be read is not truncated: the statement fails and the
  file is kept. `DELETE FILE` still removes the file, and reading it afterwards is an error until the
  connection is pointed at another file.
- **File connectors reject options they do not honor (#181).** A misspelt or invented option such as
  `HEADDER` or `ALLOW_MISSING` was accepted and silently ignored. Every option the connection ends up
  with is checked: options written in `CREATE CONNECTION` (also under WHAT_IF) or `ALTER CONNECTION`,
  options `CREATE OR ALTER CONNECTION` carries over (including from a connection of another type) and
  options a `SHARED:` catalog entry supplies. The error lists the supported options.
- **`gen-script` keeps the spec's duplicate policy, destination file and header setting (#182).**
  - **Duplicate policy:** `duplicate_policy: "first_wins"` or `"last_wins"` now generates `TRANSFORM … USING DEDUPLICATE` on the primary keys (`KEEP = 'FIRST'`/`'LAST'`, arrival order). It no longer generates `EXPECT … UNIQUE`, which wrote every duplicate under `warn` or dropped whole duplicate groups under `quarantine`. `allow` no longer adds `UNIQUE`. `reject` and no policy keep it. A dedup policy without a key column produces a warning comment instead of a silent substitution.
  - **Destination file:** without a `naming_pattern`, a destination `path` is now the output file, with or without an extension, so `out/claims` and `out/data.v2` are both files. Before, every such path became a directory, and the file inside it got the default name `<pipeline_name>_output.<ext>`. With a `naming_pattern`, the path is still the directory, even when its name contains a dot.
  - **Compatibility:** a spec with no `naming_pattern` whose `path` named a directory now writes a file of that name. A `path` that ends in `/` or `\` with no `naming_pattern` is now rejected, because it names a directory and no file. Add a `naming_pattern` to keep writing into a directory. No default file name is invented any more.
  - **Header:** `has_header` now generates `HEADER = ON|OFF`, which `FLATFILE` honours. Before, it generated `HAS_HEADER`, which was ignored.
- **`gen-script` output no longer trips ETL-SQL's own linter, and uses documented `FLATFILE` syntax (#183).**
  - The output step lists the schema columns instead of `SELECT *`.
  - `FORMAT = 'CSV'`/`'TSV'`/`'PIPE'` becomes `FORMAT = 'DELIMITED'` with a named `DELIMITER` (`COMMA`, `TAB`, `PIPE`). TSV output used to be written comma-separated, because `DELIMITER = '\t'` is two characters, not a tab.
  - The commented extract template has no trailing comma, and it reads columns by `column_name` when the spec gives no `source_name`. Before, it read them as `raw_<column>`.
- **The `UnusedConnection` lint rule counts a connection used inside another connection's options, such as `PATH = target_dir + '/file.csv'` (#183).** Before, it reported a false "never used" warning.
- **PDF and Markdown exports show a CARD's mapped column (#184).** The PDF export printed the
  source's first column for every card and ignored `MAPPINGS (VALUE = …)`, so a report with several
  cards on one dataset showed the same number on each. The PDF and Markdown exports now share one
  resolver that follows the browser view: the mapped `VALUE` column, with `LABEL`, `FORMAT`,
  `PREFIX`, `SUFFIX`, `ABBREVIATE`, `DELTA`, `DELTA_LABEL`, `SHOW_GOAL` and `SHOW_PERCENT_OF_GOAL`.
  `LABEL` is a caption column or the caption text itself, such as `LABEL = 'Total Orders'`.
  When `VALUE`, `DELTA` or `GOAL` names a column the source does not have, the card shows
  an error naming the column and listing the source's columns. Before, Markdown showed the first
  column in its place. The other visuals still render and the export still succeeds, as for any
  visual error, and the PDF export logs the error as a warning. The browser view and the terminal
  renderer are unchanged; see the CARD reference.
- **PDF and Markdown TABLE exports keep every decimal place (#185).** Both exports rounded every
  non-integer cell to at most two places and dropped trailing zeros, so `19.9950` became `20` and
  `10.50` became `10.5`. Numeric-looking text columns were rounded too, and a column's `FORMAT`
  (`'N4'`, `'F4'`, `'G'`) was ignored. A column without `FORMAT` now shows the stored value, as the
  CSV export does. A column with `FORMAT` is formatted with it (en-US, as in the browser). Reports
  that relied on the two-place rounding to shorten long computed values can add `FORMAT 'N2'`.
- **`EXPORT REPORT` exports `PAGINATED` pages with their data (#186).** The export built the report
  the way the screen does, where a paginated page waits for the reader to click Run. Its visuals
  were left without data. `FORMAT PDF` then failed on any `BAR`, `LINE` or `PIE` chart with "cannot
  be rendered without a PlotPlan". Tables, cards and the `CSV` and `MARKDOWN` exports of those
  pages came out empty instead of failing. Every page is now fetched before the file is
  written.
- **`init` scaffolds a starter script that runs (#196).** The generated `hello.etlsql` named its
  connection `sample`, a reserved word, so it failed to parse. It now uses `demo`, runs, and returns
  five rows from the built-in `MOCKDB` `Users` table. The next-steps text points at the shipped
  getting-started guide instead of a `Docs/User_Manual.md` that does not exist.
- **Connector reference pages no longer document a `COPY INTO` statement (#197).** Ten database connector
  pages described `COPY INTO ... APPEND=FALSE` as ETL-SQL syntax, but ETL-SQL parses `COPY` only as
  `COPY FILE` and `COPY DIRECTORY`, so following them failed at parse time.
  - **What changed:** the write-path notes now describe the same connector behaviour under the statements
    that exist. To reload a table, run `TRUNCATE TABLE` and then `INSERT INTO`. A database's own
    `COPY INTO` (for example Snowflake's) is still documented where it runs inside `EXECUTE`.
  - **Compatibility:** documentation only; no statement was added or removed.
- **`CAST` and `TRY_CAST` enforce the integer types' ranges (#233).** `CAST(300 AS TINYINT)`,
  `CAST(2147483648 AS INT)` and a `BIGINT` beyond the 64-bit range returned the value unchanged, and
  `TRY_CAST` did not return `NULL` for them, although the data types reference gives each type's range.
  - **What changed:** after the fraction is dropped toward zero (unchanged), a value outside the
    target's range is a conversion failure. `CAST` raises an error naming the range, and `TRY_CAST`
    returns `NULL`. A temporary-table column declared with an integer type converts the same way, so
    inserting a value outside its range fails, and a `CASTABLE AS` data-quality rule agrees with `CAST`.
  - **Compatibility:** scripts that cast or insert out-of-range values now fail (or get `NULL` from
    `TRY_CAST`). In-range values, fractions, text, `NULL` and invalid input behave as before. The result is
    still an exact number without its own integer type (#233 stays open for that).
- **An integer `CAST` or `TRY_CAST` keeps the requested integer type (#233).** `CAST(5 AS INT)` was an
  exact decimal with no integer type, so `SELECT CAST(x AS INT) … INTO` a Parquet file wrote a `Decimal`
  column where the script asked for an integer.
  - **What changed:** `TINYINT`, `SMALLINT`, `INT`/`INTEGER` and `BIGINT` results are 8-bit unsigned,
    16-, 32- and 64-bit integers. This applies to `CAST`, `TRY_CAST` and a temporary-table column
    declared with one of these types. A new Parquet file stores each integer column at that width (`INT`
    as `INT32`, and so on) instead of `INT64` for every integer and `DECIMAL` for a cast result.
    Appending to an existing file accepts 32-, 16- and 8-bit integer columns and range-checks each value.
  - **Unchanged:** arithmetic, comparison, grouping, joins, `DISTINCT`/`UNION` and text output give the
    same results. `CAST(2147483647 AS INT) + 1` is `2147483648`, and `CAST(7 AS INT) / CAST(2 AS INT)`
    is `3`.
  - **Compatibility:** a new Parquet file written from 32-bit integer data (an `INT` cast, or a 32-bit integer
    column read from a source) now has an `INT32` column instead of `INT64`. A reader that requires
    `INT64` must accept `INT32`, or the script can cast to `BIGINT`.
- **`AVG` no longer drops the fraction for integer input (#233).** The AVG reference says it never applies
  integer division, but the row engine truncated the average when every input was a CLR integer, for
  example an integer column read from a database: `AVG` of `1` and `0` was `0` instead of `0.5`.
  `AVG` and `AVG(DISTINCT …)` now return the exact average for every input type. A `DISTINCT` inside
  `COUNT`, `SUM`, `AVG` and the other aggregates now counts an integer and a decimal of the same value
  (`5` and `5.0`) once, as `GROUP BY`, `SELECT DISTINCT` and `UNION` already did.
- **Every statement that overwrites a FLATFILE or JSON file keeps the old file until the new one is
  complete (#234).** `GENERATE`, `GENERATE CALENDAR`, `COMPARE DATASETS … INTO`, `TRANSFORM` and
  `EXEC`/`EXECUTE … INTO` (including remote blocks) now replace these files the way `SELECT INTO`
  already did: the result is written to a staging file and published after the last row.
  A failure or cancellation while the result is being produced or written leaves the previous file as it
  was. These statements used to empty the file first and then write it batch by batch, so a `TRANSFORM`
  cancelled part way, or a `COMPARE DATASETS` whose source failed after some diff rows were written, left
  it empty or partly written. An empty result still replaces the file with one that has the result's
  columns.
- **`COMPARE DATASETS` checks its source and baseline files before touching the target (#234).** A
  missing or unreadable file now fails with the file's own error before the target is emptied, for every
  kind of target, including temp tables. It used to empty the target first and report the missing file as
  a missing key column. (`TRANSFORM` already read its whole source before touching the target.)
- **`SET WHAT_IF ON` no longer changes the destination of `SELECT INTO`, `GENERATE`, `GENERATE CALENDAR`
  or `COMPARE DATASETS … INTO` (#234).** These statements emptied and wrote their destination (files
  and temp tables) during a preview. They now run their checks, report the replacement they would make,
  and leave the destination as it was; a temp table that did not exist is not created. A preview of a
  later statement that reads such a temp table now sees it as it was before the preview.
- **`SELECT … INTO` a database table inside `BEGIN TRANSACTION` commits instead of timing out (#234).**
  On PostgreSQL and SQL Server the connector emptied the table on the transaction's connection, then read
  the table's columns on a second connection. That read waited on the transaction's own lock until the
  command timed out after 30 seconds, so the documented `BEGIN TRY` / `BEGIN TRANSACTION` / `ROLLBACK` in
  `CATCH` pattern never committed, and a failing load reached `CATCH` with the timeout instead of its real
  error. Reads of columns, tables and views now use the transaction's connection on PostgreSQL, SQL Server
  and MySQL. On PostgreSQL a failed read no longer aborts the transaction.
- **A PostgreSQL load that fails part way reports its own error (#234).** When the source failed during a
  `COPY`, cleaning up the `COPY` raised "The COPY operation has already ended", and that replaced the
  original error in `ERROR_MESSAGE()` and in the run's output.
- **A join on `#temp` tables no longer fails when a `TIME` key meets a date or text key (#235).**
  An unordered join such as `SELECT t.id, s.id FROM #t t JOIN #s s ON t.start_time = s.punched_at`,
  where both tables use the default columnar `#temp` storage, stopped with "Native join key
  physical types must match." It now runs as an ordinary join and returns the same rows as it does
  with an `ORDER BY` or on row-stored tables. A `TIME` joined to a `TIME` still uses the faster
  columnar path.
- **A `TIME` join with text or dates gives the same rows in every join strategy (#235).** A `TIME`
  value from zero up to 24 hours compares with time-of-day text such as `'10:30:00'` and with dates as
  that time on a date. A hash join keyed it as a duration instead, so `JOIN … ON t.start_time = s.text`
  found the rows in a small join and none once the join used a hash table or spilled to disk.
  - **What changed:** each statement now reads its date once, when it starts. Filters, nested-loop,
    hash, merge and spilled joins, and parallel workers all use that date, even when midnight passes
    while the statement runs.
  - **Compatibility:** nothing changes for a statement that does not run across midnight. A
    statement that does now compares against its start date throughout. Two `TIME` values still
    compare by duration alone, and negative or 24-hour-plus values still equal no date or text.
    Only text with no date part takes the statement's date: ISO text such as
    `'2026-02-05T12:00:00'` keeps its own date (#243).
- **`TIME` values order by duration (#235).** `ORDER BY` on a `TIME` column put zero and positive
  values under 24 hours before every negative value, and ordered negative or 24-hour-plus values as
  text, so `-01:00:00.5` sorted before `-02:00:00`. In-memory sorts, Arrow and JSON spill gave the same
  wrong order.
  - **What changed:** two `TIME` values compare by their exact signed length, with no rounding or
    clamping, even at the largest durations. `ORDER BY`, window ordering, `MIN`, `MAX`, `<`, `>`,
    `BETWEEN`, `=`, `IN`, `DISTINCT`, `GROUP BY` and joins all use that order, also when a join or
    `DISTINCT` spills to disk, where a `TIME` value used to come back as text.
  - **Against dates and text:** a `TIME` value from zero up to 24 hours still compares with text such
    as `'10:30:00'` and with dates as that time today. A negative `TIME` value comes before every date
    and a 24-hour-plus value after every date, whatever today's date is, and neither is ever equal to
    a date.
  - **Text stays text:** text such as `'-02:00:00'` or `'1.02:00:00'` is not a time of day, so it
    compares as text and is never equal to a `TIME` value. Write `CAST('-02:00:00' AS TIME)` to compare
    it as a duration.
  - **Compatibility:** results change only where `TIME` values are negative or at least 24 hours.
    Time-of-day values sort and compare as before.
- **`SELECT … INTO` an `EXCEL` or `AVRO` file replaces it.** It used to fail with "TRUNCATE is not supported", and so did `GENERATE`, `GENERATE CALENDAR`, `COMPARE DATASETS … INTO`, `TRANSFORM` and `EXEC … INTO` to these destinations. The new file is published only after the last row, so a source that fails part way, or a cancelled run, leaves the previous file unchanged. An `EXCEL` destination replaces only its own worksheet unless `OVERWRITE_WORKBOOK = ON`. (#254)
- **Window functions on temp tables no longer return NULL (#255).** In a run without a persistent
  session, a `SELECT` from a `#temp` table that computed a window function (`ROW_NUMBER`, `RANK`,
  `SUM(...) OVER (...)` and others) returned NULL in that column for every row, with no error, unless the
  statement also had an outer `ORDER BY`, a join, grouping or `DISTINCT`. The same applied to
  `SELECT … INTO` from such a query, after a spill too. These statements now compute the window, as they
  already did for tables in persistent sessions and for regular tables. `EXPLAIN` no longer lists the
  columnar projection path for them.
- **A join on a `VARBINARY` key works between two temporary tables (#256).** With both sides default
  (columnar) temporary tables, `INNER`, `LEFT`, `LEFT SEMI` and `LEFT ANTI` joins whose only key was a
  `VARBINARY` column, and `SELECT … INTO` from them, failed with "Physical join key type 'Byte[]' is not
  supported". They now return the same rows as the row-store path: binary keys match by content, and a
  `NULL` key matches nothing.
- **A cancelled run rolls back its open transaction (#257).** Cancelling a run inside
  `BEGIN TRANSACTION` used to leave the database transaction open: on PostgreSQL the session stayed
  "idle in transaction" holding the destination's lock until the process exited, so in a REPL, Studio,
  `serve` or worker session other readers blocked. The run now rolls back on every connection the
  transaction used, restores temporary tables and variables, and resets `@@TRANCOUNT` to 0. A connection
  that fails to roll back no longer stops the others; the failure is reported with its name.
- **`EXEC` and `RUN SCRIPT` no longer end their caller's transaction (#257).** A script run with
  `EXEC (...)` or `RUN SCRIPT` inside `BEGIN TRANSACTION` rolled back the caller's transaction when it
  returned, so the caller's later `COMMIT` committed nothing. Cancelling the caller now also stops a
  script it is running; before, cancellation did not reach statements inside `EXEC` or `RUN SCRIPT`.
- **Rolling back after a cancelled run works (#257).** The REPL's rollback command and session reset
  failed right away after a cancelled run instead of rolling back.
- **A failed or cancelled `SELECT … INTO` a PostgreSQL table reports its cause (#258).** Outside a
  transaction, when the source failed part way or the run was cancelled, the statement reported
  `ObjectDisposedException` from cleaning up the `COPY`, not the source's error or the cancellation. The
  cleanup failure is now logged and the real cause is reported. The table is still left empty or
  partly written (see #234).
- Snowflake `TIMESTAMP_TZ` values with part-hour offsets such as `+05:30` keep the full offset, and timestamps before 1970 with fractional seconds are read correctly. Both fixes come from the driver.
- Request lines in the Portal and Orchestrator application logs had their fields in the wrong order, and
  structured properties carried the wrong names.
- **Completion offers every registered function.** The editor's completion list came from a fixed
  list of function names, so 32 functions the engine registers, among them `IIF`, `DATEADD`,
  `NOW`, `CONCAT_WS` and `SPLIT_PART`, were never suggested. Completion now also offers the names
  the host's function registry holds, in the VS Code extension, Portal and desktop Studio.
- **Unreadable VS Code formatting settings are reported.** When an `etlsql.format` setting could not
  be converted (for example `indentSize: "abc"`), the language server dropped every client setting
  without a word. It still formats with the fallback options, and now logs a warning that names the
  problem.
- `DROP JOB IF EXISTS` reports a delete that failed. It used to report success, because `IF EXISTS` hid every error and not only a missing job.
- **MATRIX totals keep every digit.** A MATRIX cell, group or grand total of 1,234,567.50 showed as
  `1.23457E+06` in the browser and the static PDF, and an average was rounded to six significant
  digits. Totals are now added up in decimal and printed in full, the way TABLE grand totals are
  (`MatrixPivotBuilder`, `MatrixPivotBuilderTests.Build_LargeTotals_KeepEveryDigit`,
  `PaginatedPdfExportTests.AMatrixTotal_PrintsEveryDigit`).
  A number outside decimal's range is totaled in double instead of being read as 0, and sorting
  columns by total (`AXIS_SORT = DESC`) no longer fails on such values
  (`MatrixPivotBuilderTests.Build_NumbersPastDecimalRange_AreTotaledNotDropped`).
- **MATRIX row totals and subtotals print in the static PDF.** With `ROW_TOTAL = ON` the browser
  adds a Total column, and with `SUBTOTALS = ON` a "<group> Total" row after each row group, but the
  static PDF printed neither: the pivot carried only the two settings, and the browser computed the
  numbers itself. The PDF now computes them the same way, with one Total column per value, and adds
  the row total to the grand-total row (`MatrixPivotBuilder.CombineCells`, `PdfExporter.MatrixAsTable`,
  `MatrixPdfTableTests`, `PaginatedPdfExportTests.AMatrixWithRowTotalsAndSubtotals_PrintsThem`).
- **Native `EXECUTE` blocks accept the database's own quoting.** ETL-SQL lexed the body as
  ETL-SQL before running anything, so PostgreSQL `E'it\'s'`, MySQL `'it\'s'` and a quote inside
  Oracle `q'[it's]'` failed with "Unterminated string". The lexer now finds the block's `END`
  the way the database quotes text (`$$`, `E''`, `q''`, backslash escapes, `#` comments, and
  bracket, backtick and double-quoted identifiers) and passes the body as written
  (`NativeBlockScanner.cs`, `Lexer.cs`, `NativeBlockQuotingTests`, `NativeQuotingContractTests`
  on PostgreSQL, SQL Server, Oracle and MySQL).
- **`BEGIN TRANSACTION` inside a native block no longer leaves the block open.** A `BEGIN` that
  starts a transaction (`BEGIN TRANSACTION`, `BEGIN TRAN`, `BEGIN;`, `BEGIN WORK`,
  `BEGIN IMMEDIATE`) counted as a nested block, so the script failed with "Mismatched BEGIN and
  END blocks in native SQL pushdown" (`Parser.RawBlockDepthDelta`).
- **`@@ROWCOUNT` after native SQL counts what the block did.** After `EXECUTE conn BEGIN ... END`
  without `INTO`, and after any `EXEC (...) AT conn`, `@@ROWCOUNT` read 0 even when the block updated
  rows. It now reads the rows loaded into the `INTO` target when there is one, and otherwise the rows
  the database reports as changed. SQLite's row-count result now carries that count like the other
  connectors (`ResultCapture.AffectedRows`, `ExecutePushdownStatementHandler.cs`,
  `ExecStatementHandler.cs`, `NativeBlockRowCountTests`, `NativeRowCountContractTests`).
- The editor and linter grammar now knows `OPTION (TIMEOUT_SECONDS = n, RETRY = n)` on native
  blocks. `EXEC (...) AT conn OPTION (...)` was flagged as a syntax error, and the keyword was never
  suggested. The EBNF grammar documents the clause too.
- The `RETRY` docs now warn that a retry runs the whole block again, so statements that already
  committed in autocommit mode run twice unless the block is wrapped in a database transaction.
- BigQuery `OPTION (TIMEOUT_SECONDS)` (and connection `TIMEOUT_SECONDS`) now sets BigQuery's
  server-side `jobTimeoutMs` on the submitted query job and cancels the job if waiting for results
  times out or is cancelled, so a timed-out block does not keep running and billing.
- **The ReportPlayer's PDF export no longer returns a blank page.** Its `/api/export/pdf` endpoints
  tried a headless browser on the player's own page first whenever Chrome, Edge or Chromium was
  installed. The browser printed the page before the report runtime drew it, so the PDF held only
  the page footer, and the player returned it without a warning. The player now renders PDFs with
  the static exporter, which draws the same native SVG charts from the manifest. The
  `ReportPlayer:PdfExport:BrowserPath` setting is no longer read.
- **Binary (`byte[]`) keys compare, hash, and order by byte content across engine operators.**
  `CompoundKey`, `JoinKey`, and `AggregateEngine` `DISTINCT` aggregate states previously fell back
  to .NET reference equality and reference hashing for `byte[]`, causing independently allocated
  binary arrays with identical bytes to mis-group in `GROUP BY`, miss matches in in-memory and
  external `JOIN`, fail deduplication in `SELECT DISTINCT` / `COUNT(DISTINCT)` / `UNION` /
  `INTERSECT` / `EXCEPT`, and collapse in `CompoundKey.CompareTo`. `CompoundKey` and `JoinKey` now
  share content-based binary hashing and `SequenceEqual` equality (with lexicographic comparison in
  `CompoundKey`), and `AggregateEngine` `CountState` / `StringCollectionState` use a binary-aware
  equality comparer without altering non-binary semantics (`CompoundKey.cs`, `JoinKey.cs`,
  `AggregateEngine.cs`, `BinaryContentEqualityTests`).
- **UUID/`Guid` logical type survives row-based Arrow spill and `ExternalSortEngine` sorting.**
  `SpillStore`'s row-based Arrow writer previously fell through to `\x1Ejson:"..."` encoding for
  `Guid` (as well as `DateTimeOffset` and `TimeSpan`), causing `ExternalSortEngine` Arrow spill
  reads to fail with `FormatException` in `Guid.Parse`, and `DictionaryArray` read paths did not
  restore `UUID` logical types back to `Guid`. Row-based Arrow string encoding now uses a shared
  `EncodeRowArrowString` helper (`"D"` for `Guid`, `"O"` for `DateTimeOffset`, `"c"` for `TimeSpan`,
  prefixed ISO for `DateOnly`), and `StringArray`, `DictionaryArray`, `ExtractValue`,
  `ExtractSortKey`, `DecodeArrowString`, and `ConvertArray` restore `UUID` columns to `Guid` via
  `ParseGuidString` (`SpillStore.cs`, `ExternalSortArrowLogicalTypeTests`).
- With an Orchestrator store on PostgreSQL, lineage views without a tenant, tenant usage without a start date, column metrics without a table and the import of an unfinished run failed with error 42P08. They now work as on SQLite.
- **A `RUN SCRIPT` child no longer clears the caller's `SECRET` variables.** End-of-run clearing ran
  at the end of every `Evaluate` call, including the one a child script makes, and cleared every
  scope. It also cleared a `SECRET` after each REPL cell. Clearing now happens once, when the
  session is disposed (`Evaluator.cs`, `VariableScopeManager.cs`).
- **`SET NO_SAVE_SENSITIVE ON` scrubs every protected declaration.** `SECRET` was scrubbed only
  because `SECRET = '...'` also looked like a connection option, and a modifier before `=`
  (`SENSITIVE REQUIRED = '...'`) stopped the scrub (`SecurityService.cs`).
- **A protected `OUTPUT` from `RUN SCRIPT` stays protected in the caller**, through an explicit
  `WITH (... OUTPUT)` mapping or an implicit OUTPUT. An existing caller variable is upgraded and keeps
  its type; one the child creates takes the child's type (`RunScriptStatementHandler.cs`,
  `VariableScopeManager.MarkProtected`).
- **Breaking: a first run that cannot seal a protected literal stops** before its first statement
  when no script password is available, instead of running with the plaintext still on disk.
  `Engine:AllowPlaintextSecrets` and `NO_SAVE_SENSITIVE` still opt out (`Evaluator.cs`,
  `SecurityService.ProtectedDeclarationsNeedSealing`).
- **VS Code seals protected declarations on save**: every protected form (`ENCRYPTED`, `SECRET`,
  `SENSITIVE`, `PASSWORD`, modifiers, lower case, double quotes) asks for the script password, and a
  literal `USE PASSWORD` is used without asking. Sealed values, `SECRET:`/`SHARED:` references,
  `${...}` templates, `<secret>` placeholders and comments do not ask. The engine and the extension
  read the same case list (`tests/fixtures/protected-declaration-save-cases.json`, `savePolicy.ts`).
- **Commented-out protected declarations are left alone** on save and first run (`SecurityService.cs`).
- **`enc:` is recognized in any case** when deciding whether a value is sealed (`CryptoUtils.IsEncrypted`).
- **`CredentialLeakRule` keeps warning after a protected variable is reassigned** by `SET`.
- `NO_SAVE_SENSITIVE` no longer scrubs option-shaped text (`API_KEY = '...'`) or `Password=...`
  inside dynamic-SQL string literals or comments, preventing broken SQL quoting on save
  (`SecurityService.cs`).
- Passwordless positional connection strings (such as `SQLITE('Data Source=customers.db;Mode=ReadOnly;')`,
  integrated-security SQL Server strings, and passwordless PostgreSQL/ODBC strings) are no longer
  rejected as plaintext credentials on unattended runs, and `SQLITE` now also supports the structured
  `MODE` option (`ReadWriteCreate`, `ReadWrite`, `ReadOnly`, `Memory`) (#158).
- `ETL-SQL encrypt` now writes the generated `Encrypted: ENC:<ciphertext>` token directly to stdout
  instead of routing it through runtime log redaction (#160).
- The `CredentialLeak` linter rule now matches short abbreviations (`pat`, `pwd`, `conn`, `auth`,
  `cert`) on identifier segment boundaries so non-sensitive variables like `@map_path` or `@author`
  do not trigger false warnings, and `ConnectionEncryption` now recognizes `SECRET:` and `SHARED:`
  vault references alongside `ENC:` (#162).
- Stage sample CSV inputs for validation, reuse the sample PGP key pair on repeat runs, and clear the conversion staging table between entities with different schemas.
- Surface unexpected background retry failures when stopping the Orchestrator policy coordinator or Portal dataset recovery service.
- **A `RELDATE` variable gives its date everywhere it is read.** `DECLARE @start RELDATE = 'M-1'`
  resolved only when a query ran in the engine. A query pushed down to a database connection, or
  compiled for SQL Server, PostgreSQL or Oracle, sent the text `'M-1'` instead: SQLite returned no
  rows and typed databases failed with a date conversion error. `'${@start}'` printed `M-1`, and
  a bare `@start` resolved as an identifier did too. Every value read now goes through one rule,
  so `@start` and `RELDATE('M-1')` give the same date. The stored expression is unchanged for the
  report parameters that save and restore it (`RelDateResolver.ResolveVariable`,
  `Evaluator.Variables.cs`, `ExpressionEvaluator.cs`, `RelDateVariableResolutionTests`). The
  `RELDATE` reference uses the variable directly in its example.
- **An Oracle `EXECUTE` block runs a PL/SQL unit whole.** The block was split at every `;`, so an
  anonymous `BEGIN ... END;` block or a `CREATE PROCEDURE` failed in pieces. A unit now runs up to
  a line holding only `/`, or to the end of the block (`OracleDataSource.SplitOracleStatements`,
  `OracleStatementSplitTests`).
- **Interrupted tenant runs are metered.** A tenant run whose Orchestrator died before the run
  finished was never metered. When its stale `RUNNING` history row is marked `INTERRUPTED`, it is
  now recorded once as `Ambiguous`, under its own identity and with no usage, since nothing about the
  lost run is known.
  - If the run's own metering was recorded before it was lost, that record stands.
  - A lost run is never charged to a later run of the same job.
  - When several Orchestrators reconcile at once, each lost run is recorded by only one of them.
- **Attempts without a history row are metered.** When the scheduler could not write a run's
  history row, the run was not metered, and a sandboxed run used an id no other record shared. The
  scheduler now gives each attempt one id, and the sandbox run and its metering event both use it.
- A Shared tenant's upgrade or deletion fence now stops schedulers that claimed the tenant's jobs
  before the fence from recording their runs. The fence disabled the jobs but left the schedulers'
  lease tokens valid, so a run that finished during the drain, or a scheduler that resumed after
  the upgrade completed, could still move the job's last and next run times. Present since v0.22.0.
- `etl-sql-tenant-validator` and `etl-sql admin tenant import` no longer reject every bundle built
  from a real Portal export as containing secret material. The Portal's list of what it never
  exports mentions private keys, and the validator's check for PEM private keys matched that
  wording. The check now matches only the uppercase PEM header, and the Portal note now says
  "key material", so new bundles also validate with older validators.
- `admin tenant import` no longer refuses every Portal export that carries a user password. The
  export's header describes placeholders as `${...}`, and the unresolved-placeholder check matched
  that prose.
- The Portal dry run (`SET WHAT_IF ON`, and import planning) now accepts references to groups,
  users, folders, reports and alerts that earlier statements in the same script would create.
  Before, planning a bootstrap into an empty Portal failed at the first group membership.
- **ODBC procedure discovery reports a failed connection.** Listing procedures on an ODBC connection
  that could not open (bad DSN, missing driver, malformed string) returned an empty list, as if the
  database had no procedures. It now raises the ODBC connector error, like the Postgres, Oracle and
  SQL Server connectors (`OdbcConnector.cs`).
- **Log retention no longer stops at a locked file.** When one old log could not be deleted (still
  open by another process, or locked), the purge ended there and every later old log was kept, so
  logs piled up past their retention. Each file is now handled on its own (`LoggerService.cs`).
- **Connection catalog export no longer hides connections it cannot read.** The Orchestrator's
  `GET /api/admin/connections` and `/api/admin/connections/export` listed an entry whose stored
  definition could not be read (corrupt, or protected under another node's key) as an active
  connection with no type or options, so an export used as a backup silently lost it. Such entries
  now carry a `readError` field naming the failure, and the Orchestrator logs a warning with the
  alias.
- **PUBLISH BUNDLE names scripts it could not record lineage for.** A bundle script that cannot
  be analyzed (for example, an unterminated string) still publishes, but its lineage used to be
  skipped without a word. PUBLISH BUNDLE now prints a warning listing those files, and the
  publish result carries them as `LineageSkipped`.
- **Blocked script-hash runs leave a trace when bookkeeping fails.** If a job blocked by the `Block`
  hash policy cannot record its BLOCKED run or advance its schedule, the Orchestrator now logs an
  error instead of failing silently.
- **TUI Publish no longer blames permissions for a portal it could not reach.** When the folder list
  could not be fetched (network error, HTTP error or a non-JSON reply), Publish said "No folders
  available. You need Manage permission on at least one folder." It now says the folders could not
  be listed and why (`PortalClient.cs`).
- **Reset Portal Connection says when the stored login is still on disk.** If the portal settings
  file could not be deleted, the TUI still reported the reset as done. Publish also says when it
  could not save the portal URL or token (`PortalConfig.cs`).
- **The TUI explains more silent failures:**
  - Opening an Output file in the file manager.
  - Restoring the previous session.
  - Expanding a sidebar connection, table or folder that cannot be listed.
  - Drawing the lineage graph.

  Live-analysis errors are logged at debug level. Kept best-effort catches are listed in
  `.slopwatch/kept-findings.md`.
- The Docker Orchestrator now starts from the root `docker-compose.yml` (the SQLite setup in the
  installation guide) and from `deploy/docker/docker-compose.environment.yml` (the per-environment
  Postgres template). The image listens on all interfaces, which requires a Portal identity-signing
  secret that neither file set, so the container exited at startup. Both now pass
  `ORCH_IDENTITY_SIGNING_SECRET` from the environment to the Orchestrator and the Portal, and
  compose refuses to start without it; for the root file, put it in a `.env` file beside it. The per-environment template also declares `Standalone`
  Portal topology instead of inferring HA from its Postgres database and then reporting unhealthy,
  and its healthchecks no longer call `wget`, which the images do not contain.
- **Large integers written to SQLite keep their exact value (#188).** An integer that ETL-SQL computed or
  cast, such as `CAST(id AS BIGINT)`, was written to SQLite as text with a decimal point. A column with
  `INTEGER` or `NUMERIC` affinity read that text through a double, so 9007199254740993 was stored as
  9007199254740992 with no error, and the largest `BIGINT` was stored as a `REAL`.
  - **What changed:** the SQLite connector binds each value by the declared type of the column it writes.
    For an `INTEGER` or `NUMERIC` column, a value with an integer value is written as that exact 64-bit
    integer, which is the storage class SQLite already gave it. A value outside the 64-bit range, or an
    integer a `REAL` column cannot hold exactly, is refused, and nothing from that write is kept. Text and
    untyped columns, fractional values, text values and integers read from SQLite are written as before.
  - **Compatibility:** a write that used to store a rounded or `REAL` value in such a column now fails
    with an error naming the column and the value. Every value a double holds exactly is stored as
    before.
  - **Performance:** each write reads the table's declared column types once. Not measured.
- **A SQLite `EXECUTE` block or `EXEC (...) AT` binds a whole number as `INTEGER`.** ETL-SQL
  numbers are decimals, which the provider bound as `TEXT` (`'3.0'`), so `LIMIT ?1` failed and
  `id = ?1` compared an integer column with text. A fraction binds as before, and queries ETL-SQL
  compiles keep their binding (`INativeParameterBinding`, `SqliteDataSource.cs`,
  `SqliteExecuteParameterTests`).
- **SQL Server bulk writes keep typed values for other databases and named temp tables (#176
  follow-up).** The typed bulk write described only tables in the connection's database and bare
  `#name` temp tables. So `OtherDb.dbo.Table`, `tempdb..#t`, `tempdb.dbo.#t` and `"#t"` still staged
  text, and a scaled decimal such as `1.00` failed to load into an `INT` column. Overwriting
  (`TRUNCATE`) `tempdb..#t`, `[#t]` or `"#t"` failed because the name was re-quoted part by part.
  - **What changed:** SQL Server splits the destination name. A `#`/`##` object is described from
    `tempdb`, and a same-instance three-part name from the named database. The `TRUNCATE` and read
    statements keep bracketed, quoted and omitted name parts as written.
  - **Unchanged:** a linked-server (four-part) destination, or one whose columns the login cannot see,
    keeps text staging. The lookup needs no permission beyond the write itself.
- **SQL Server bulk writes keep typed values (#176 follow-up).** `SqlServerDataSource.WriteBatches`
  staged every value as text before `SqlBulkCopy`, so loads depended on how a value printed. After
  the #176 exact Parquet decimal read, a JSON → Parquet → SQL Server load of integer ids failed with
  `'1.000000000000000000' of type String … cannot be converted to type int`. The same happened for
  any scale-preserving decimal source, such as a SQL Server `DECIMAL(38,18)` column.
  - **What changed:** the writer now reads the destination column types once per write and passes a
    value typed when its kind matches the column.
  - **What now loads:** integral decimals of any scale into integer columns, exact decimals into
    `DECIMAL`/`NUMERIC`/`MONEY`, full-precision `datetime2`/`datetimeoffset`/`time` values (including
    `TimeOnly`), `byte[]`/`ReadOnlyMemory<byte>` into binary columns, `Guid` into `uniqueidentifier`,
    and integers into `BIT`.
  - **What is unchanged:** other combinations keep the previous text staging. Fractional values
    bound for integer or `BIT` columns are still rejected rather than rounded, and text columns
    receive the same text as before. Destinations SQL Server cannot describe from the current
    database (another database, a linked server) also keep the previous behavior.

  Changed: `SqlServerDataSource.cs` and `SqlServerBulkValueStaging.cs`; tests in
  `SqlServerBulkWriteTypeFidelityTests`; docs in `docs/reference/connectors/databases/mssql.md`.
- **A visual edit in split view no longer loses your place in the code (ST60).** Renaming a
  visual on the canvas rewrote the whole editor text, which moved the cursor to the end of the
  first changed line, dropped the selection and scrolled the code to the top. The change is now
  applied as an edit, so the selection and scroll position stay where you left them.
- **Renaming a visual no longer moves its closing parenthesis (ST60).** When the changed clause was
  the last in its statement, the line break before `)` was removed with it, so
  `TITLE = 'Price list'` followed by `);` on its own line became
  `TITLE = 'Product prices');`. Only the value changes now.
- **A syntax error in desktop Studio keeps the last valid canvas (ST60).** The parser recovers from
  a broken statement by skipping it, and the desktop host sent that partial design to the canvas
  without the error, so the visual being edited disappeared from it. Desktop now reports the error
  with its line and column, as the Portal does, and the canvas keeps its last valid design until
  the script parses again.
- **Canvas tables show their real column names (ST60).** A table without `MAPPINGS` showed its
  sample rows under the placeholder headings `Region`, `Quarter` and `Revenue`. It now labels them
  with the columns they were sampled with.
- **A page break after the last part of a paginated report no longer adds a blank page (ST61).**
  Studio's "Start a new page after the detail table" sets a break after the detail table, which
  usually ends the report, and the exported PDF then ended on a page holding only the header and
  footer. A break now starts a new page only when something follows it.
- **Portal exports of an untitled report no longer open with a piece of the script (ST61).** A
  report with no title of its own is titled from its source's name. The Portal preview passed the
  script text as that name, so a Portal PDF export opened with whatever followed the script's last
  slash — in a paginated report, usually part of its `PRINT_LAYOUT` clause. It is now titled
  `preview`, as in desktop Studio.
- **A paginated report created from Studio Home in the Portal no longer asks which surface to
  use (ST63).** The Home card already says it is a paginated report, but opening the new catalog
  report dropped that choice, so Studio covered the editor with the "Choose an authoring surface"
  dialog. The new report now opens straight into the paginated workflow, as it does on desktop.
- **Renaming a pipeline task in Studio no longer re-indents its SQL (ST64).** Applying the task
  editor to an `EXECUTE … BEGIN … END` task, even to change only its label, pushed every line of
  the body four spaces further right, because the body the editor sent back already carried its
  own indentation. An unchanged body is now left exactly as written, and an edited one keeps the
  author's indentation.
- **Moving or deleting a pipeline task keeps the lines around it intact (ST64).** In a script with
  no blank line between tasks, Run first, a drag to reorder, or Delete joined the next line onto
  the previous task's `END;`. When the next task waited on another with an `-- @after:` line, that
  line ended up on the wrong line and no longer marked the dependency. A moved task also gained a
  blank line the author never wrote. Tasks now move and delete as whole lines, and a blank line
  goes with them only where the script already separates tasks that way.
- **A MATRIX prints as a table of its groups and totals in static PDF export (ST65).** It was drawn
  as a picture of its raw source rows, so a group summary in an exported paginated report showed
  neither its group totals nor any text a reader could copy or search. It now prints as the same
  pivot the preview shows: one row per group, one column per column group and value, and the totals
  row when the matrix has one. A long matrix flows across pages with its headings repeated, like a
  detail table.
- Static SVG, PDF and PNG exports keep the `OUTSIDE` value label of the tallest bar, which the plot
  clip used to cut off. A visual's heading also moves to the next page with its chart or table
  instead of being left alone at the bottom of a page (`PlotPlanSvgRenderer.cs`, `PdfExporter.cs`,
  `PdfExportTests`, and `PdfLayoutRegressionTests`).
- `ALTER SUBSCRIPTION` keeps the job's owner, tenant and other settings.
- Case-insensitive external joins no longer miss matches after recursive repartitioning (`ExternalJoinEngine.cs` and `ColumnBatchPartitioning.cs`).
- `DISTINCT` and externally aggregated queries no longer return `NULL` columns before `WINDOW` or `ORDER BY` (`SelectExecutionEngine.cs`).
- Spilled `TIME` values no longer come back as today's date or as text (`SpillStore` Arrow reader).
- External window functions no longer merge partitions that differ only by case, decimal scale or binary value, and `AVG` over integer batches no longer truncates (`ExternalWindowEngine.cs`).
- `PARALLEL` and `PARALLEL FOR` branches inherit the parent's evaluator options, master password, dataset context, date order and execution policy, including required spill encryption. Branches release their log subscriptions, buffers and spill stores when they finish (`Evaluator.Fork` and the `PARALLEL` handlers).
- `TRANSFORM` honors `SET CASE_SENSITIVE OFF` in grouping, comparison, `SCD2`, `DEDUPLICATE`, `IMPUTE MODE` and `BY_GROUP`. `SPLIT` handles `null` elements inside JSON object arrays, and non-relational targets are no longer truncated (`TransformStatementHandler.cs`).
- Writing one sheet of a multi-sheet `.xlsx` leaves the other sheets untouched, including their headers, formulas and styles (`ExcelDataSource.cs`).
- `MONGODB` no longer converts `VARCHAR` text that looks like `{...}` or `[...]` into BSON documents or arrays, and it writes `decimal` values exactly (`MongodbDataSource.cs`).
- Under `SET WHAT_IF ON`, `EXEC ... INTO` and remote `EXECUTE ... INTO` no longer load their destination tables (`ExecStatementHandler.cs`, `ExecuteRemoteBlockStatementHandler.cs`, and `StmtWhatIfTests`).
- `SYNC DIRECTORY` compares paths case-sensitively on Linux, S3, Azure and SFTP, and cancels downloads with the run (`SyncDirectoryStatementHandler.cs`).
- Dashboards no longer race on manifest reads, apply a stale `/layout` patch after a re-render, or leak screen-size listeners (`DashboardService.cs`, `rt-charts.ts`, and `rt-layout.ts`).
- The job dependency graph includes jobs past the first 1,000 and loads them without one request per job (`JobDependencyGraphBuilder.cs`).
- Paginated row-only group summaries (`ROW = Category, VALUE = Price`) total into one summary column, and detail rows and totals survive saving and reopening in Portal and desktop Studio (`R16` in `MatrixPivotBuilder.cs` and `StudioPaginatedJourneyTests`).
- A Studio save no longer moves container children onto the page grid, breaks multi-row slots, or shrinks full-width rows to one column (`DesignerScriptGenerationService.cs`).
- Cached dashboard manifests keep their chart plans, map geometry, row-detail keys and case-insensitive options (`DashboardService.CloneManifest`).
- Browser PDF export (`PDF_MODE = BROWSER | HOSTED | AUTO`) fails with a sanitized error when the page does not load, returns HTTP 400 or above, or throws during export, instead of printing the error page. It also removes its temporary browser profile when the browser fails to start or exits early (`BrowserReportPdfExporter.cs` and `BrowserReportPdfExporterTests`).
- Generated starter scripts keep date and fixed-width hints in the source layout comments, and the editor removes the temporary specification JSON after the compiler exits (`SDD1`, `SDD3` in `PipelineGenerator`, `generateScriptFromSpec.ts`, and `PipelineGeneratorTests`).
- **Warm runner failures no longer re-run the script**: when a warm job runner failed after receiving a job's script, the Orchestrator ran the script again in a one-shot process, which could repeat writes and sends the first run had already made. The run now fails with a message saying its effects may be partial, and the scheduler does not retry it. The one-shot fallback still applies when the warm runner fails before it receives the script.

### Security

- **VS Code encrypts credentials before it writes a script (#290).** This applies to manual saves, Auto Save and new files once the master password is known. Before, every save wrote the plaintext first. The file is still written first, then encrypted, on the first save without a password and when encryption takes longer than VS Code allows (about a second), for example while the language server starts or with many new credentials. If a credential stays unencrypted, a message now says so.
- **New VS Code command: `ETL-SQL: Insert Encrypted Value` (#290).** It asks for a credential in a password box and inserts only its encrypted form, which also keeps it out of VS Code's backups of unsaved text.
- **Values deleted from an older session file are now cleared from it (#291).** Session files written before 0.24 could keep deleted variable values readable in their unused space. ETL-SQL now clears that space once, the first time it opens such a file. If the file is in use, the session still opens, a warning is logged, and the next open tries again.
- Hardened the temporary storage of the Portal dataset preview. (#339)
- A user name cannot end in a space, because a row filter such as `owner = @@CURRENT_USER` does not count that space. The Portal removes spaces around a name from single sign-on, and refuses them when an administrator creates a user. Reports with row-level security give no rows to an existing account with such a name, until it is renamed. (#463)
- The engine no longer has a switch that turns off its file and network checks for the whole process. Clearing a session used it for a moment. (#502)
- Extended protection for application files in managed installations.
- `CONNECTION_PROPERTY` masks `PASSPHRASE`, and logs mask `SIGNING_PASSWORD`. (#539)
- `MASK_PII` with `REDACT_EMAIL` keeps only the text after the last `@`. With two of them, part of the name stayed visible. (#586)
- Error messages from a failed PostgreSQL load contain less detail. If the error reports a line and column, use them to find the row. (#593)
- Bind temporary tenant storage for local process jobs to the signed run and staged script. Reject missing or mismatched grants and persistent resume for these jobs.
- PGP output now uses AES-256 and SHA-512. `ENCRYPT FILE ... PGP_KEY`, `SIGN FILE`, and tenant
  bundles used PgpCore's TripleDES and SHA-1 defaults. Keys from `CREATE PGP_KEY_PAIR` now ask
  partners for AES-256 and SHA-512 and protect the private key with AES-256; they used to list only
  TripleDES and SHA-1. Old files and signatures still open.
- Partner specs: `PGP_CIPHER`, `PGP_HASH`, `PGP_COMPRESSION` and `PGP_ARMOR` on `ENCRYPT FILE` and
  `SIGN FILE`. `PGP_CIPHER = 'RECIPIENT'` follows the partner key's own list. TripleDES and SHA-1
  need `PGP_ALLOW_LEGACY = ON`, are logged with a security event, and are refused under the new
  policy `Security:ForbidLegacyCrypto`.
- **Breaking:** `DECRYPT FILE` refuses a PGP file with no integrity packet, because a change to it can't be
  detected. `PGP_REQUIRE_INTEGRITY = OFF` reads it, unless the policy `Security:RequirePgpIntegrity` forbids it.
- SMTP logins are only sent over TLS. A connection with `USERNAME` and `PASSWORD` used to send them in
  clear text when the server offered no STARTTLS; now the send fails first. FTP with a `USER` and
  `PASSWORD` needs `USE_SSL`. For an old server that can't do TLS, `ALLOW_PLAINTEXT_AUTH = ON` keeps
  the old behavior, logs a warning each run, and is flagged by the linter.
- An SFTP MD5 host-key pin or an FTP SHA-1 certificate pin still matches, with a warning to switch to
  SHA-256.
- `CREATE SSH_KEY_PAIR` and `CREATE PGP_KEY_PAIR` make 4096-bit RSA keys by default and refuse fewer
  than 3072 bits. They won't replace an existing key unless `OVERWRITE = ON`, write the private key
  owner-only on Linux and macOS, and warn when it has no passphrase.
- `ENCRYPT FILE ... KEYFILE` refuses RSA keys under 2048 bits and warns under 3072. Old files still
  decrypt, with a warning.
- Enterprise policy-signing keys and Portal `private_key_jwt` workload keys under 2048 bits are
  refused; 2048-bit keys log a warning.
- An unknown Postgres or MySQL `SSL_MODE` now fails the connection and lists the valid modes. A typo
  like `VerifyFul` used to fall back to the driver default, which doesn't check the server. Postgres
  `Allow` and MySQL `Disabled` are now accepted, and `verify-full` style spellings work.
- The new lint rule `ConnectionTransportSecurity` reports an unknown `SSL_MODE` as an error and notes
  modes that don't check the server's certificate.
- Tenant bundle `validate`, `preflight` and `import`, and `etl-sql-tenant-validator`, require a verified
  operator signature by default. `--allow-unsigned` skips the check and logs a warning.
  `--require-signature` still works and changes nothing.
- The Portal reads the forwarded client-certificate header only from addresses listed in
  `Portal:PolicyAuthority:TrustedProxies`. A header from anywhere else is ignored and audited.
- Report snapshots and Portal secrets are now bound to their tenant and name or storage key.
  Before, a ciphertext copied from one row or file into another still decrypted. New snapshots use
  `ETLSNAP2`, and new secrets use `dp2:` and `ps2:`. Old `ETLSNAP1`, `dp:` and `km1:` values still read.
- A snapshot protected with the machine key is re-encrypted under the configured key when it's read,
  with a warning. `Portal:Dataset:RefuseMachineBoundSnapshots` refuses it instead.
- A `KEYFILE`-encrypted file whose header gives a wrapped-key length other than the RSA key size
  fails before memory is allocated.
- **Breaking:** `COMPRESS`, `MOVE`, `RENAME` and `DELETE DIRECTORY`, and `COMPRESS FILE` with a folder, now check the contents of the folder too: protected places, paths that an administrator blocked and, if the statement changes the folder, the rules for writing. If one refuses something in it, they fail and change nothing. The built-in list of refused file types does not apply to the contents. For example, `MOVE`, `RENAME` and `DELETE DIRECTORY` refuse a folder that contains scripts, such as `.etlsql`, `.sql` or `.py` files.
- `COPY DIRECTORY` and `DELETE DIRECTORY_CONTENTS` check the whole folder before the first change. Before, a refused file deep in the folder could leave half a copy, overwritten files or a partly emptied folder.
- File types that an administrator blocked with `Security:AdditionalBlockedExtensions` are now also refused inside such a folder.
- **HELP documentation trust boundary**: `ILogger.WriteStaticDocumentation` now takes a `TrustedDocumentation` value instead of a string. Trusted status is issued only for text that exactly matches an embedded resource (reference pages and built-in snippets), so user snippet metadata, runtime function and connector prose, runtime option listings, and any edit or combination of embedded text get full credential redaction on both `EngineLogger` and `LoggerService`. Ambiguous `HELP` candidate rows, the snippet list and snippet details no longer bypass redaction. Connector pages with runtime options print the embedded page and the options as separate parts. A runtime description that looks like a credential is now masked even when meant as a label.
- Use dedicated data directories for local safe zones. Protected system and credential directories remain blocked within a zone. Enterprise filesystem roots restrict access without granting a local exception.
- Hosted jobs require a restricted or defined path protection mode.
- `Microsoft.AspNetCore.Identity.EntityFrameworkCore` and `Microsoft.Extensions.Identity.Core` move to
  10.0.16 (Portal and Portal.Data), which fixes the ASP.NET Core denial-of-service advisories
  GHSA-47j5-f64q-w7xc (CVE-2026-136581) and GHSA-fq9x-gv3c-8fxr (CVE-2026-133289). The same version
  change covers both, so GHSA-fq9x needs no separate package update. The patched Identity packages
  need EF Core and `Microsoft.Extensions.*` 10.0.16, so those packages move too. EF Core (`Design`,
  `Sqlite`) moves in the Portal. `Microsoft.Extensions.*`, `System.Data.Odbc` and
  `System.Security.Cryptography.ProtectedData` move from 10.0.9 to 10.0.16 in every host that
  references them, including the CLI, TUI, language server, report tools and orchestrator service, not
  only the Portal. `THIRD-PARTY-INVENTORY.md` lists the new versions.
- `Microsoft.AspNetCore.Authentication.JwtBearer` and `Microsoft.AspNetCore.Mvc.Testing` stay on
  10.0.9. Neither package is in these advisories. Their 10.0.16 line pulls `Microsoft.IdentityModel`
  8.19 and `Microsoft.Bcl.Cryptography` 10.0.2, which GHSA-jhxf-6qff-p2jg flags, and restore then
  fails with NU1903. They move later together with a `Microsoft.Bcl.Cryptography` pin of 10.0.16 or
  later.
- `Microsoft.Data.Sqlite.Core` now resolves to two versions. The Portal, Portal.Data, the Postgres
  migrations and the engine, Portal and performance test projects use 10.0.16, because EF Core
  Sqlite 10.0.16 requires it. The standalone CLI, TUI, language server, report tools, orchestrator
  service and the engine libraries stay on 10.0.9. The bundled SQLite native library
  (SQLitePCLRaw 3.0.3) is the same in both. Test results on 10.0.16 are not evidence for the
  standalone CLI on 10.0.9.
- Self-contained publishing stops before building any host if restore selects a .NET, ASP.NET Core
  or Windows Desktop runtime pack older than 10.0.16, or none at all. Runtime packs 10.0.16 fix
  GHSA-47j5-f64q-w7xc and GHSA-fq9x-gv3c-8fxr in ASP.NET Core and the .NET runtime advisory
  GHSA-jhxf-6qff-p2jg (CVE-2026-128145). The check covers five self-contained routes: the native
  package lanes (`publish-release.ps1`, `Publish-WindowsPayload.ps1`), the local MSI build without a
  shared payload (`build-msi.ps1`), `Publish-TenantValidator.ps1`, and the VS Code extension build
  (`package-vsix.mjs` build mode, run by `build-vsix.ps1` and `build-vsix.sh`). A regression test
  classifies every self-contained publish script, so a new one must be gated or explain why it is
  not.
- Building ETL-SQL now needs .NET SDK 10.0.405 or later (`global.json`), which selects runtime packs
  10.0.16. Older SDKs, such as 10.0.303 with runtime 10.0.11, are rejected.
- The container images move to patched base images as well: .NET and ASP.NET Core runtime 10.0.16,
  built with SDK 10.0.405. All four Dockerfiles pin these images by digest.
- Update the Snowflake driver to 6.1.0 to fix GHSA-q57w-g8rw-8595 (CVE-2026-86600), which could send a cloud workload identity token to a host that isn't Snowflake. ETL-SQL's own sign-in options use a password or key pair, not the affected method.
- Move the Portal's token libraries to 8.21 and pin `Microsoft.Bcl.Cryptography` to 10.0.16, because the new driver needs them.
- `EXECUTE TOOL` with a Hardened isolation profile now refuses a configured container runtime that is not gVisor or Kata. `runc` or any other shared-kernel runtime used to pass as long as `Tools:Limits:HardenedContainerRuntime` was set. The sandbox provider and container tools now check one shared allowlist.
- Web hosts no longer write request query values to any log. The Report Player, Portal, Orchestrator and
  workstation editor keep the path and the parameter names and mask every value, at every log level. Report
  parameters sent to the Player stay masked in its log when a later request re-runs the report.
- Hosted tenant runs require matching storage authority. Workers no longer add the script directory to their safe zones.
- Lineage masks recognized secrets in formulas, descriptions and tags in job history, saved sessions, both exports, the `eng` tables, `GET_TAG_VALUE` and the Portal. A tag with a name such as `password` is masked as a whole. Lineage that earlier versions stored is masked when it is read; the old text stays in the database file. A search for a tag compares the masked value and returns as many rows as asked for.
- An empty Security.AllowedHosts list now denies all hosts. Omit the setting to keep the default. Use a named path protection mode and valid network ranges and destinations. Invalid entries stop configuration loading.
- **Build tooling: patched `cross-spawn` and `glob`.** The VS Code extension, its UI and the browser
  lint toolchain move to `cross-spawn` 7.1.2 (GHSA-ghv9-86vm-4v8m, command injection on Windows when
  spawning batch files) and `glob` 14.0.7 (GHSA-qxr8-q827-836c). Lockfiles only; no version ranges
  changed.
- **Build tooling: patched `minimatch`.** The VS Code extension, its UI and the VSIX packager move to
  `minimatch` 11.0.10 (GHSA-cf2h-pxjq-68xw, GHSA-c859-jr93-m5j4, GHSA-hqmv-qgp3-jx75: quadratic
  pattern compile time, inexact `escape()` output and unbounded pattern-cache growth). Lockfiles only;
  no version ranges changed.
- Signed organization policy can now cap native-block `OPTION (TIMEOUT_SECONDS)` and `OPTION (RETRY)`
  via `execution.maxNativeBlockTimeoutSeconds` (`Engine:MaxNativeBlockTimeoutSeconds`) and
  `execution.maxNativeBlockRetries` (`Engine:MaxNativeBlockRetries`). The lower of local
  configuration and signed policy wins, and blocks above the ceiling fail before any SQL is sent.
- Update the `parse5` HTML parser used by the VS Code extension's test tooling and the VSIX packager to 8.1.1, fixing a high-severity denial-of-service advisory (GHSA-wp8c-jm64-5g84). It is a development dependency only and is not shipped in the extension.
- **Deeply nested parentheses no longer crash the host.** A script that opened a few thousand `(`
  around a query (or just a few thousand `(`) recursed until the stack overflowed, which ends the
  process: such a script sent to Portal's script projection could take the whole Portal down. Query
  nesting is now capped at 100 levels, like expression nesting, and deeper input is a syntax error
  ("Query nesting exceeds the maximum supported depth of 100"). Found when the Portal test suite
  crashed on its hostile-input test (`ScriptDagProjectionServiceTests`); affected since v0.22.0,
  when WITH support in every query expression added the path (`Parser.ParseQueryTerm`,
  `IsParenthesizedQueryAt`, `CoreExpressionParserTests`).
- **Protection follows the value.** A value declared `SECRET`, `ENCRYPTED`, `SENSITIVE` or `PASSWORD` stays protected when it is assigned to another variable, used in an expression, interpolated, aggregated, passed to a script or procedure, or returned through `OUTPUT`. `PRINT`, `SELECT`, error messages and `eng.variables` show `********` for all of these.
- **Protected values are refused where they would leave the engine.** Writing one to a file, table (temp tables included) or message fails with `PROTECTED_VALUE_TO_DESTINATION`. Passing one to native SQL, a stored procedure or an external program fails with `PROTECTED_VALUE_TO_NATIVE`. Running text built from one fails with `PROTECTED_VALUE_AS_CODE`. None of these messages contains the value.
- **Child scripts are checked before the run starts.** If a script named with a literal path in `RUN SCRIPT` or `EXECUTE` declares a parameter protected, the input that feeds it is masked in the caller from the first statement. If such a script can't be read, every run input is masked. A script file that changes between that check and its turn to run is refused with `PREFLIGHT_PIN_MISMATCH`.
- **A script chosen at run time can't protect a public value after the fact.** When it declares a parameter protected and the caller passes a value that isn't, the run ends with `PROTECTION_CONFLICT` before the script's first statement, and no `CATCH` runs. Declare the source protected in the caller before passing it to a dynamically selected script.
- **Checkpoints no longer hold protected values in a form the machine account alone can read.** Without a key provider, protected values and inputs no script declares aren't saved, and `--resume` stops with `PROTECTED_VALUE_NOT_SAVED` until they are passed again with `--var`. Undeclared inputs used to be saved in plaintext. A checkpoint also drops the values of variables that no longer exist.
- **Checkpoints no longer hold connection credentials without a key provider.** A resumed run makes such connections again by running their top-level `CREATE CONNECTION` and `ALTER CONNECTION` statements, and stops with `PROTECTED_VALUE_NOT_SAVED` if it can't or if their other settings changed. The last Docker connection string, with its password, used to be saved in plaintext; no Docker connection string is saved now.
- **`--resume` continues only with unchanged scripts.** If the script or a child it names with a literal path has changed since the first attempt, the run stops with `PREFLIGHT_PIN_MISMATCH` before any output.
- **Each script has its own password.** A child script no longer uses or replaces its caller's `USE PASSWORD`. Hand one over with a protected parameter and the new `USE PASSWORD @variable`.
- **Connections open a protected value only for a credential.** Using one as a path, host, database or user name is refused; it used to appear in errors such as "file not found".
- **A protected value can be a Portal user's password** in `CREATE USER` and `ALTER USER`. It is sent only in the password field, and an error from the Portal no longer repeats it.
- **`ALTER USER ... SET PASSWORD` changes the password.** It reported success and changed nothing. It now also refuses an unresolved `SECRET:` reference or `${NAME}` placeholder, as `CREATE USER` does.
- `EXPORT REPORT` and HTML visuals no longer show the value of an input that no script declares.
- Statement text in logs and profiles masks values passed to `RUN SCRIPT`, and `EXEC` text that declares protection.
- **Statement text in diagnostics masks protected values.** `eng.profile`, the CLI `--json` and
  `--perf` output, the REPL and TUI performance views and clipboard, and the verbose log show
  `'********'` for the value of a protected `DECLARE`, a `SET` to a protected variable, and `USE
  PASSWORD`. They used to carry the literal, so a first run without a password leaked it
  (`StatementDiagnosticFormatter.cs`, `ExecutionMetricsReporter.cs`, `Evaluator.cs`).

- **Session checkpoints encrypt protected variable values when no key-material provider is
  configured**, with the machine/user protection the connections table already used. They were
  stored as plain JSON in `metadata.db` (`SqliteSessionMetadataStore.cs`,
  `SqliteSessionMetadataStoreTests.CheckpointWithoutKeyProvider_ProtectsProtectedVariableValues`).
- Unattended file-backed runs now fail closed for plaintext connection credentials under the same
  rule as protected `DECLARE` literals, including Orchestrator temporary job files, read-only
  sandbox files, CLI runs with redirected stdin, and report/dashboard hosts. `SECRET:`/`SHARED:`/
  `ENC:` references, runtime values, `Engine:AllowPlaintextSecrets`, `NO_SAVE_SENSITIVE`,
  `NO_SAVE_CONNECTION`, and per-connection `ENCRYPT=OFF` continue to work, and unsaved inline runs
  never seal or prompt (`Evaluator.cs`, `SecurityService.cs`, `ProcessJobExecutor.cs`).
- Server and report hosts (`Portal`, `ReportPlayer`, `Orchestrator.Service`, `WorkstationEditor`,
  `DashboardService`, `ReportBuilder.CLI`) now register `NonInteractivePasswordPromptProvider` and
  disable interactive console prompt fallback so requests never block waiting on stdin.
- Unified connection credential detection across `SecurityService.NeedsEncryption`,
  `SecurityService.EncryptConnectionCredentials` (all `SecretResolvableFields.CredentialKeys`
  options, multiple credential options per connection, opaque positional tokens, and
  `CREATE OR ALTER CONNECTION`), and VS Code `savePolicy.ts`, backed by the shared fixture
  `tests/fixtures/connection-credential-save-cases.json`.
- Comments (`--` and `/* */`) are never sealed, rewritten (`USE PASSWORD`), or scrubbed
  (`NO_SAVE_SENSITIVE` / `NO_SAVE_CONNECTION`) on save or first run, bringing engine save/first-run
  behavior into parity with VS Code (`SecurityService.cs`, `connection-credential-save-cases.json`).
- Added the `CommentCredential` linter rule (`SEC-COMMENT-CREDENTIAL`) to warn when SQL comments
  contain credential-shaped plaintext (without modifying the comment or echoing the value), while
  allowing safe references (`ENC:`, `SECRET:`, `SHARED:`, `${...}`) and placeholders (`...`,
  `<secret>`, `***`).
- **The root `docker-compose.yml` no longer ships secrets.** It hard-coded the Orchestrator API
  key, the Portal sign-in token secret, the dataset encryption key and the first admin's password,
  so anyone who copied it to a server, as the installation guide describes, ran with keys published
  in this repository; the known token secret let anyone forge a Portal sign-in. Compose now reads
  `ORCH_API_KEY`, `PORTAL_JWT_SECRET`, `PORTAL_DATASET_KEY` and `PORTAL_ADMIN_PASSWORD` from the
  environment or a `.env` file beside it and refuses to start without them, and the first admin
  must change that password at first sign-in. The installation guide gives a `.env` recipe.
  An existing deployment of this file that keeps its uploaded datasets must set
  `PORTAL_DATASET_KEY` to the old key, `c29tZS1zZWN1cmUtYmFzZTY0LWF0LXJlc3Qta2V5LTMyLWJ5dGVzLSE=`,
  and then rotate it; signed-in users will need to sign in again.
- `etl-sql admin tenant import` no longer creates Portal users whose password is the text of a
  `SECRET:name` reference. Import requires each user-password binding to be a `SECRET:` reference,
  but it sent the reference itself as the password, so any reference that met the password policy
  (for example `SECRET:etl-password-1`) became that user's real password. Import now resolves the
  reference through the machine secret provider and refuses when it cannot. The Portal connector
  also refuses an unresolved `SECRET:` reference as a `CREATE USER` password in any script.
  **If you imported a tenant bundle with v0.22.0 through v0.23.1, reset the password of every user
  the import created.**
- **Sandboxed scheduled runs are metered by what actually ran, not by how they failed.** A run
  that failed after its container started was recorded with no concurrency unit when the failure
  surfaced as an exception, which would have let a tenant hold sandboxes that were never charged.
  Only failures before tenant code starts (admission, workspace, prepare, isolation evidence) are
  now free.
- **A sandbox can no longer report its own success.** The run's JSON envelope shares stdout with
  script output, so a script could print an envelope-shaped line and then be killed, leaving that
  line last. An envelope that claims success on a non-zero exit, or names an exit code the process
  did not return, is now ignored: the run is a failure without counters, and an out-of-memory kill
  is reported as one.
- **A Portal admin is a host administrator only on a Dedicated Orchestrator.** A federated
  Orchestrator without `Orchestrator:TenantId` is Shared. There, every Portal assertion is scoped to
  the tenant it carries, an admin's included: stopping the scheduler, managing host-wide secrets and
  connections, and seeing other tenants' fleet node details and sandbox admissions are refused.
  When one Portal owns the Orchestrator, set `Orchestrator:TenantId` to that Portal's tenant
  (`Portal:TenantId`, default `portal-host`). Every Docker compose file now does. The Orchestrator
  startup log names the host's tenancy on every start.
- **Subscriptions have an owner and follow job permissions.** `CREATE SUBSCRIPTION` and `ALTER SUBSCRIPTION` check the author's permission before they change a job or a script file, and work only in the author's tenant. See `BREAKING_CHANGES.md`.
- **Breaking:** `TRANSFORM` errors about a bad row name the table and the column, but no longer the value or the key.
- A checkpoint can be resumed only by its own tenant and job, and a resumed run keeps the caller's identity for governed `EXECUTE TOOL` (`JobApiEndpoints.cs` and `SchedulerService.cs`).
- Job history and data-quality status and failure endpoints return only the caller's tenant, even when job names collide (`JobApiEndpoints.cs`).
- `PUBLISH BUNDLE`, `VALIDATE BUNDLE` and `EXPORT SCRIPT` enforce the file root, file-system policy and operation limits, and `PORTAL_HOST` passes connector policy (`OrchestratorDataSource.cs` and `OrchestratorConnector.cs`).
- `SEND FILE` and `RECEIVE FILE` count against file-system operation limits, and `RECEIVE FILE ... WITH (VERIFY = ON)` downloads to a temporary `.part` file before replacing the target (`FileTransferStatementHandler.cs`).
- TREEMAP, SUNBURST, SANKEY, MAP and MATRIX validate data- and option-driven colors and escape SVG attributes, and `BACKGROUND_IMAGE = 'url(...)'` validates the inner URL (`SpecializedNativeSvgRenderer.cs` and `rt-layout.ts`).
- Updated Vite to 8.3.8 in the VS Code development tools and patched the affected semver versions in the extension, UI and VSIX packaging lockfiles.

### Documentation

- The `MERGE` reference shows how to log each action with the old and new values with `OUTPUT $action`. (#536)
- SECURITY.md was checked claim by claim against the code. Fixes: the supported line is `0.24.x`;
  legacy v1 `ENC:` values are rejected, not decrypted; machine keys come from a random owner-only key
  file or `ETLSQL_MACHINE_KEY_FILE`, and `MACHINE:` values use AES-256-CBC with HMAC-SHA256; loopback
  is denied once `AllowedHosts` is narrowed; the path and file-type lists match the code. New
  sections cover connection transport and cryptography and quantum readiness. The claim ledger is in
  `docs/architecture/decisions/security-md-claim-ledger.md`.
- The session guide now separates editor sessions from command-line checkpoints. `--session`
  saves state at section labels, and only `--resume` loads it, from the same script. The old
  examples showed connections carrying from one script to the next, and passed a `--pass`
  option that `run` does not accept. The guide also covers when to use `SET INTERACTIVE_MODE ON;`,
  `CREATE OR ALTER CONNECTION` or `DROP CONNECTION`, and both stale-session cleanup rules
  (24 hours and 7 days). The `run` CLI reference example is corrected.
- The `EXECUTE` reference states the parameter-marker contract (`?`, `?1`, `?2`, `@p0`, what is
  never a marker, errors, and PostgreSQL's `jsonb ?` operator), the `INTO` rule that the last
  result-producing rowset wins for blocks and `EXEC (...) AT ... INTO` alike
  (`execution-blocks.md`, `execute.md`, and `@@resultsets.md`).
- Corrected the claim that a native `EXECUTE` block's output is not captured, and described how
  blocks take part in an ETL-SQL `BEGIN TRANSACTION`, including MySQL and Oracle DDL that commits
  implicitly (`execution-blocks.md`, `execute.md`, `sqlite.md`, `mysql.md`, and `oracle.md`).
- `execution-blocks.md` documents remote stored-procedure calls: named, positional and `OUTPUT`
  arguments, `INTO`, transactions, and what each connector supports.
- `CREATE` and `ALTER` describe how an interactive re-run, `CREATE OR ALTER CONNECTION` and
  `ALTER CONNECTION` rebuild a connection, and the SQLite page covers `EXECUTE` markers, how
  numbers bind and relative `DATABASE` paths.
- The `EXECUTE` page showed `EXECUTE MyDB 'TRUNCATE TABLE staging';`, which never ran ("Procedure
  not found"); it now shows `EXEC ('...') AT MyDB` and a stored-procedure call, and the error for
  that form names the forms that work (`execute.md`, `ExecuteStatementHandler.cs`).
- **The spec drafting instructions now match the contract schema (#192).** This covers both the docs page and the copy bundled with the VS Code extension.
  - Required fields are marked: `destination.path`, `connector_type` and `format`; column `type_family` and `nullable`; dataset `name`. Each evidence object needs at least one of `text`, `section` or `original_field_name`.
  - `SQLITE` is listed as a connector, and destination `has_header` and `sheet_name` are listed.
  - The `expect_rules` example now quotes the `MATCHES` pattern and uses single quotes in `IN (...)`.
  - The Spec-Driven Development page links the drafting instructions in `docs/`. The old link pointed into `src/`.
- **v0.24.0 reference corrections (#193).** `report-cli` documents `--strict` (exit code 3 when a visual
  fails; the report is still written). The engine configuration table lists `Engine:BatchTargetBytes`
  (default 4 MiB, minimum flush 64 KiB). The `MERGE` PostgreSQL example passes `USER` and a `SECRET:`
  password. `gen-script` links the specification-driven vendor feed cookbook instead of an unnumbered
  "recipe 25".
- **JSON write behavior is documented (#198).** `json.md` states that `INSERT INTO <conn>.FILE`
  appends to an existing file and `SELECT … INTO <conn>.FILE` replaces it, and that `TRANSACTIONAL=ON`
  changes how the result is published, not whether it appends. `flatfile.md` gains the same section, so both file pages state the same rules.
- **Which destinations survive a failed replacement (#234).** The transactional-writes reference now
  states which destinations `SELECT INTO`, `GENERATE`, `GENERATE CALENDAR`, `COMPARE DATASETS … INTO`,
  `TRANSFORM` and `EXEC … INTO` keep until the new result is complete. Database tables are still emptied
  first. It gives what each holds after a missing
  source, a failure part way and a cancellation, how to stage through a temp table instead, and, on a
  transactional database, how an explicit transaction keeps the previous rows when the source fails.
- README, GOALS, onboarding, samples, the editor walkthrough and Marketplace copy lead with familiar SQL, use scoped claims instead of unstable counts, and describe specification-driven development with AI assistance, best-effort PDF trimming and developer review. `TRADEMARK.md` and `NOTICE.md` add descriptive identities.
- Security, spill encryption, `WHAT_IF`, PII identification and masking, and lineage and governance references now state exactly what each control covers.
- Added the Academy cross-source join samples under `samples/11_Academy/`, with a staging cookbook recipe.
- The Portal docs cover the native client endpoints, tenant backup surfaces and the shared hosted client used by VS Code, the TUI and desktop Studio.
- Recorded the sandbox metering semantics and delivery retry policy decisions, the scale allocation-noise investigation, and the v0.23.0 and v0.23.1 release timeline reconciliation.

### Internal

- Retired the completed v0.24.0 security program's temporary work selection rules. Security reviews and release checks remain in effect.
- Retired the v0.19 compatibility markers and test traits. All regression tests and migration notes remain available (#220).
- Verify every group and value after physical spill in the allocation profile and scale certification. The scale checksum now reports the value sum, so the `TempTableSpill` checksum in the Smoke and Standard baselines changes from the row count to that sum. No other baseline value changes. The check also rejects numbers read back as text, and the allocation profile report records its result as an unmeasured replay (#228).
- Compare SQL logic test integers exactly, add decimal formatting and allow explicit runtime column checks.
- Check SQLite logic test imports and the suite inventory during CI and pre-release validation.
- Compare SQL logic test results across memory, Arrow and JSON runs and record operator spill counts and sort passes.
- Check adjacent large integers, decimal precision and selected runtime types in SQL logic tests. Preserve a window regression mutation for independent verification.
- Add a workflow that checks a published release's VSIX files and, once the Product Owner approves, publishes them to Open VSX without a stored token. It then confirms that Open VSX serves the same files.
- Build npm packages in which the CLI and TUI share one copy of the engine, small enough for npm. Test platform selection and global installation without lifecycle scripts or a public registry.
- Add a workflow that tests the npm packages on Windows, Linux and both Mac types, and stages them on npm for a maintainer to approve.
- Report a missing SQL Server ODBC driver as a skipped transaction integration test. Set `ETLSQL_ODBC_SQLSERVER_DRIVER` to run it with another installed driver.
- Separated Windows VSIX upgrade qualification from the consumer check that runs without a package. The check rejects missing arguments, incompatible layouts and unsupported platforms (#298).
- Release builds now make every VSIX with the shared .NET runtime. Packaging rejects conflicting dependencies and packages of 256 MB or more, validates launcher architecture and assembly versions, records file hashes, and precompiles the tools to shorten startup. The `-SharedVsix` switch on `publish-release.ps1` and the `shared_vsix` input of the native package workflow are gone.
- The hardened sandbox checks now test the exact reason for each refusal, and a live test runs `EXECUTE TOOL` with the Hardened profile on gVisor (#307).
- Unified `EXPORT DATASET` and `PUBLISH DATASET` private temporary staging folders onto `FileConnectorPathHelper.CreatePrivateWorkPath` and `TempFileHelper.SafeDelete`, removing the duplicate helper in `DatasetTransport` (#340).
- Add 36 SQL logic test files from DuckDB and Apache DataFusion for window frames, `FILTER`, grouping sets and the `SEMI`, `ANTI`, `ASOF` and `FULL` joins. Each record that does not run has a reason. (#480)
- Add optional phase timings for the Portal and Orchestrator Docker test fixtures (#491).
- The Windows package job reads the job list again when GitHub is still updating it. (#529)
- Built and froze the AB01–AB08 agent benchmark fixtures, tool-neutral task prompts, pinned Docker
  Postgres seed (`postgres:16-alpine`), per-arm starter pipelines (Python, DuckDB, ETL-SQL),
  stdlib-only Python 3 hidden checkers, and `selftest.py` harness under `tools/agent-benchmark/`.
  Verified every checker passes its reference solution (including real Docker Postgres and
  `ETL-SQL.exe` on AB02, AB07, and AB08) and fails a known-wrong solution.
- `prepare_run.py` builds each run's workspace with only that arm's starter pipeline, so the Python
  and DuckDB arms never see ETL-SQL files and no arm sees the checkers. The AB03 checker now fails a
  full reload that ignores the high-water mark (batch 2 revises one already-loaded row without
  advancing it); before, a reload ended with the same rows and passed.
- Hosted workers, which have no bundle store, can read published bundles through their parent. The parent answers only for the run's own tenant. Workers started by the current release still refuse bundles.
- **Test harness fixes for CI on v0.24.0.** The Docker integration lane failed 11 tests with
  "the configured user limit (128) on the number of inotify instances has been reached". Each
  service provider watches `appsettings.json`, and the suite builds hundreds it never disposes.
  The test module now sets `DOTNET_USE_POLLING_FILE_WATCHER=1`, so watchers poll and hold no
  inotify instance (`CoreTestSetup.cs`, `TestIsolationTests.TestProcess_WatchesFilesByPolling`).
  `ParameterUtilityTests.LeavesSqlStringsIdentifiersAndCommentsAlone` failed on the Windows runners,
  whose checkout gives the raw string CRLF endings; the test now normalizes them.
- Reduce allocation during Parquet decimal conversion, scalar comparisons and type lookup.
- Exercise session credential withholding, transaction rollback, integer boundaries and published columnar results in regression tests.
- Remove an unused key provider field and worker test helper found by the C# analyzer.
- Run engine coverage and spill checks in smaller test processes and stop the hosted jobs fixture before clearing its shared outbox.
- Grant the in-process subscription test tenant read access to its fixture scripts.
- Wait for the scheduler to release each job before testing the next tool approval state.
- Bind sandbox storage to the verified script and assignment. Keep input read-only and checkpoints on temporary storage.
- Allow slow PostgreSQL workers to complete the required rotations and budget for eight coverage processes per group.
- Report a missing input expression for SUM, AVG, MIN and MAX instead of failing with an index error.
- Retry failed GitHub metadata requests up to twice when locating the shared Windows payload.
- Launch process tests from the CLI build so worker shutdown cannot truncate the test host coverage files.
- Keep a catalog reader connected during dataset worker tests and stop both hosts before removing the shared outbox.
- Isolate the missing-worker permission check and exclude the temporary report directory from card value assertions.
- A script that belongs to no job can also run in its own worker, once, as its caller. Nothing uses this path yet.
- Bind worker cancellation to the recorded dispatch attempt and an acknowledged cancellation request.
- Reconcile uncertain reservation and result commits without repeating worker execution.
- A job that runs in its own worker can include other scripts with `RUN SCRIPT`. The scripts are read once when the job starts, and the worker runs exactly those texts. It refuses any other script. These workers are not active yet.
- Reconcile dormant cold launches with their reservation and persist correlated worker receipts before returning the outcome.
- Count insufficient lease margins and gate saturation in dormant cold dispatch capacity checks.
- Exercise gate saturation and recovery under SQLite and PostgreSQL transaction contention.
- Check worker timing against configured store timeouts before reservation.
- Test that direct worker exit alone leaves local producer retirement pending.
- Hosted workers look up shared connections and secrets through their parent, and read no connection catalog or secret store of their own. The parent applies each entry's access list for the identity the run was admitted for, and checks again for every secret. Workers started by the current release still use the host's configured providers.
- Added source-to-embedded-to-loaded verification of the built-in snippet catalog, and tests for the HELP trust boundary, HELP resolution compatibility, candidate validity, and table-valued function schema diagnostics.
- Retain worker audit provenance and ingestion gaps across dormant dispatch recovery.
- Require the original attempt directory name for spool recovery, retry and backlog accounting.
- Bind dormant import retries to the recorded quarantine directory and preserve terminal audit gaps.
- Compare approved filesystem roots as paths when checking for tighter worker policies.
- Bind cold worker audit paths to the configured run directory when dispatch creates an attempt.
- Reconcile cold worker audit directories against durable import records before cleanup and retry outstanding imports.
- Remove private spool copies left by an interrupted import when the host starts.
- Keep both folders when an orphaned audit folder has the same name as one already in quarantine.
- An operator can settle a held run as "effects unknown" in the dispatch store. It claims no result and publishes nothing. Nothing uses this yet.
- Reconcile uncertain policy fence writes for inactive worker dispatch.
- Share final admission checks across dormant delivery paths while retaining the cold reservation state check.
- Activating the dispatch store now compares each index's whole definition, and on PostgreSQL requires that the server enforces it. Nothing activates the store yet.
- Close inactive dispatch attempts with too little lease time while preserving competing reservations.
- Discover pending worker audits by node and record import results before allowing run directory cleanup.
- Bind the captured policy generation and hash to an inactive worker reservation.
- Coordinate policy snapshots and pending restrictions for inactive worker dispatch.
- Preserve policy restrictions across pending dispatch transitions in the inactive execution path.
- Bind a single inactive worker launch to a private copy of the admitted assignment.
- The dispatch store can remove old, ordinary runs together with their history. Runs that were held or are still needed stay. Nothing uses this yet.
- Keep cold worker audit recovery on the dispatch node that owns the run directory across restarts.
- The documentation audit checks links and anchors in the repository's root Markdown files. (#222)
- Added `scripts/checks/test-runtime-pack-gate.mjs`: refusal and control cases for the runtime-pack
  check, restore-stage behavior across four platforms, mutation checks, and the publish-route guard.
- `Publish-TenantValidator.ps1` uses forward-slash paths so it also resolves on Linux and macOS.
- Work is tracked in GitHub Issues and the ETL-SQL GitHub Project. `TODO.md` is retired to a redirect with its reconciliation record, `ROADMAP.md` keeps product direction only, and the agent instructions, release checklist and release-gate test follow the new process.
- Qualify the hardened sandbox runtime on a live gVisor host: the workload kernel differs from the host kernel; the worker-protocol v2 gate refuses the current worker image before any container is created; the time ceiling stops a job at its limit and a job over its memory ceiling never completes; a process ceiling below what the sandbox needs keeps the job from starting; the CPU ceiling is applied and metering takes one of its two documented forms; and `runc`, tag-only images and unregistered runtimes are refused. Set `ETLSQL_HARDENED_EVIDENCE_DIR` to record each check.
- A run in a hosted worker needs an identity: the job's owner, or whoever submitted the revision. A job without an owner will be refused there instead of running with the rights of whoever starts it. `Execution:OwnerlessJobIdentity` names a limited service principal for hosts that have no owners. Jobs started by the current release are not affected.
- The parent can now start a job in a hosted worker from its stored script, for one decided identity, and account for the worker afterwards. Nothing uses this path yet.
- An operator with the right permission will be able to list held jobs, record how a held run ended, vouch that its worker is gone, and release the job. Nothing offers this yet.
- **Reclaiming local disk space (HY03).** CONTRIBUTING.md lists the untracked output folders that
  are safe to delete (`release-validation/`, `scratch/`, `logs/`, `release/`), gives a path-limited
  `git clean -ndX` preview and removal, and explains why a bare `git clean -fdX` is unsafe: it
  also deletes local agent files, editor settings, `node_modules/` and the prepared browser-asset
  manifests.
- **Certification results reduced to what is read (HY06).** `certification-results/` now keeps
  only the files that CI, scripts, tests or the product read (scale baselines, spill budgets, the
  Gate F report, scenario manifests, the columnar admission record and its capture, lean-worker
  measurements), plus a README with one summary per evidence family. 178 raw run files are removed
  (scale, spill, join, sort and columnar gate runs, spill allocation profiles, HA soak and fault
  runs, production-canary and deployment-profile runs, and dated diagnostic records). They stay in
  git history, and docs link to them at commit `73d98446c`. `.gitignore` now ignores everything
  under the folder except an allowlist, so local runs cannot add raw output. The production-canary
  journey templates used by `test-certification-source.mjs` moved to
  `scripts/checks/fixtures/production-canary-journey-evidence/`.
- **Scripts review (HY08).** Removed seven scripts nothing ran: `Compare-Benchmarks.ps1` and
  `compare-benchmarks.sh`, the one-time reporting baseline generators
  `Generate-ReportingCascadingSlicerBaselines.ps1` and `Generate-ReportingSemanticReadiness.ps1`,
  `test-packaged-browser-runtime.mjs` (no release step runs it), and `test-sdk-build.ps1`/`.sh`
  (the Native Packages workflow publishes the same single-file binaries for four platforms and
  launches the CLI). `scripts/README.md` now documents every remaining contributor tool, including
  five that had no entry.
- **Dead-code reports and first removal batch (HY09).** Three reports now list unused code, each
  with a baseline in `build/analyzers/` and a `--check` mode for the coming hygiene gate (HY10):
  `scripts/Measure-DeadCode.mjs` (Roslyn IDE0051, IDE0052 and CA1812, loaded only when a build sets
  `ReportDeadCode=true`), `scripts/Measure-InspectCode.mjs` (JetBrains InspectCode, for public
  members and types nothing uses) and `scripts/Measure-Knip.mjs` (knip, pinned in `scripts/knip/`,
  for the VS Code extension and its results webview). InspectCode is proprietary, so it is approved
  for development use only: it is never committed or pinned, and the script installs it into a
  per-user cache outside the repository when run. The first batch removes every unused
  private method, constant and field the Roslyn report found in `src/` (IDE0051) plus the never-read
  fields below (29 files, 621 lines), among them
  `HtmlSanitizer`'s own allowlists and patterns, stale copies since validation moved to
  `ConstrainedHtmlPolicy`; unused terminal and SVG renderer helpers; and stored copies of FTP
  credentials, the SFTP timeout and the orchestrator API key that were never read (each value is
  applied directly where it is received). Two tests that read removed members by reflection now
  check the live code, and a test of session-state compression helpers unused since April is
  removed.
- **Second dead-code removal batch (HY09).** Removes every private field whose value was never read
  in `src/`: unused loggers and injected services in connectors, engine helpers, language-server
  providers, the Portal reports controller and TUI panels, and copies of values already held
  elsewhere. Constructors lose a parameter only where every caller is in this repository. The
  outbox-pending metrics gauge is created in a static constructor instead of an unread field; a new
  test checks it still publishes. Unused helpers, fields and two test doubles are removed from the
  test projects, among them a telemetry helper left from a test deleted in October. The dead-code
  report now counts CA1812 for `src/` only: it cannot see types created by JSON deserialization or
  dependency injection, which is how test projects create almost all of theirs. In the VS Code
  extension, the unused results-webview components `BubbleGraph`, `ExecutionConsole` and
  `VariablesTab` (superseded by the sidebar explorer) and the unused dependencies
  `@vscode/webview-ui-toolkit`, `framer-motion` and `tailwind-merge` are removed, and symbols used
  only in their own file are no longer exported. The knip baseline is now empty.
- Added the repository hygiene gate (`scripts/check-repo-hygiene.mjs`,
  `scripts/repo-hygiene-allowlist.json`, `scripts/checks/test-repo-hygiene.mjs`) to fail on
  unreferenced top-level folders or scripts, committed run output (`TestResults/`, `*.trx`,
  `release-validation/`, `scratch/`, unlisted `certification-results/`), tracked files over 5 MiB
  without an allowlist entry, and dead-code/knip baseline growth.
- Wired the hygiene gate, `Measure-Knip.mjs --check`, and `Measure-DeadCode.mjs --check` into
  `scripts/release-preflight.mjs` and `.github/workflows/ci.yml`.
- Added a Phase 0 release-checklist step in `docs/releases/release-checklist.md` to regenerate
  `docs/architecture/roadmaps/repository-hygiene-ledger.md` (`node scripts/repo-inventory.mjs`) for
  owner review before candidate freeze.
- Removed unused `export` on `hasUnsealedConnectionCredential` in `savePolicy.ts` so
  `Measure-Knip.mjs --check` reports 0 findings.
- **Old compatibility markers retired (HY11).** The `COMPAT_BREAK` markers from v0.10 to v0.17
  are gone. None guarded an old code path; each annotated today's stricter behavior. Their
  regression tests stay as ordinary tests without the `CompatBreak` trait, and
  `BREAKING_CHANGES.md` keeps the history.
- Job statements share one set of rules. Hosted workers, which have no job store, can send them to their parent, which decides for the run's own user and tenant. Workers started by the current release still refuse them.
- Check reservation and renewal budgets against the job lease in the dormant dispatch path. Live execution is unchanged.
- Hosted workers, which have no lineage catalog, save and read lineage through their parent. The parent files it under the run's own tenant, job and script, and answers only for that tenant. Workers started by the current release still refuse lineage reads and do not save lineage.
- Restrict Windows test installations, provide isolated storage for dedicated Orchestrator test hosts, and capture inactive service journals during DEB checks.
- Hosted workers, which have no orchestration store, read job and run records and keep alert memory and quarantine records through their parent. The parent answers only for the run's own tenant, and a run changes only its own job's records. Workers started by the current release still refuse these.
- Removed finished agent plans (`docs/superpowers/`), the October 2026 code-review snapshots
  (`review/`), the TUI theme presets committed in `themes/`, and committed run output: a 16 MB
  `.trx` test result, two stress-test result CSVs (64 MB), `manifest_dump.json` and
  `tui-theme.json`. New ignore rules keep them out. The browser asset standard now carries the
  module export and webview CSP rules from the removed browser-split spec.
- `node scripts/repo-inventory.mjs` generates the repository hygiene ledger
  (`docs/architecture/roadmaps/repository-hygiene-ledger.md`). It lists folders, docs subtrees,
  large tracked files, certification results, sample sets, top-level scripts and `COMPAT_BREAK`
  versions, each with its references, last change and a proposed action, and keeps the owner's
  decisions across reruns. The repository hygiene strategy describes how the ledger is used.
- Record the parent job-state revision with a cold reservation and check it before confirming delivery.
- **Merge Gate is the required check (RG01, RG02).** A GitHub ruleset now requires `Merge Gate`,
  up to date with the base, on `main` and every `release/**` branch, which had no required checks.
  `main` no longer lists the per-job `Build & Test` and `Build VS Code Extension` checks that
  Merge Gate covers. A proof PR with one failing test outside the smoke filters was caught by the
  engine regression lane and blocked by the required Merge Gate.
- **Docker image CI lane (RG05).** Added a `docker-images` lane to `scripts/ci-impact.json`, `.github/workflows/ci.yml`, and the merge gate (`scripts/verify-merge-gate.mjs`) so PRs touching any Dockerfile, `scripts/typecheck`, `scripts/sync-assets.js`, `scripts/lib/`, or `src/` build the `browser-assets` stage for all four Dockerfiles (Portal, Orchestrator, sandbox-worker, lean-worker). Added a `docker-images` job to `.github/workflows/nightly-tests.yml` that builds all four images in full.
- **One stated Node.js version (RG06).** `.node-version` is now the only place the build's Node.js
  major is stated. Every workflow and composite action reads it with `node-version-file`, and
  `node-toolchain.mjs`, the release and environment checks read it directly; the browser and VSIX
  toolchain guards take the major from their `engines` pins. `scripts/check-node-version.mjs`, run
  in pre-push, fails when an `engines` pin, its lock file, a workflow or a Dockerfile `node:` stage
  disagrees with `.node-version`.
- **Base images pinned and kept current (RG07).** The Portal, Orchestrator service, sandbox worker
  and lean-worker Dockerfiles pin every base image by digest. Dependabot refreshes those digests
  weekly in one grouped PR and never bumps the Node.js or .NET major, which move through
  `.node-version` and `global.json`. CI pre-pulls the same pinned references.
- Added `DockerSandboxMeteringEvidenceTests`, a real-Docker (Standard tier) integration lane that
  interleaves two tenant sandbox attempts, simulates lost ledger acknowledgements with outbox replay
  across an Orchestrator restart, reconciles a stale running attempt, and verifies per-tenant
  isolation and payload hygiene across ledger and outbox storage.
- Decided which Shared SaaS lifecycle transitions are supported (SA06). There is one two-tenant
  fixture each for in-place upgrade, promotion into Shared, portable import, tenant backup and
  restore, and customer exit. Every other route stays `NotCertified`. The record adds a
  tenant-scoped Orchestrator import prerequisite (SA32) and splits Shared backup and restore
  into capture and restore tasks.
- SA07 certifies the Shared in-place upgrade (`SharedInPlaceUpgradeTests`): two tenants on a
  v0.23.1 Portal schema and a shared Orchestrator store upgrade through the lifecycle saga with
  per-tenant continuity by stable ID, count and hash; a partial migration is recovered from the
  fenced restore point in a separate store.
- Certified Shared SaaS portable import (SA09). A tenant bundle exported from a Shared store that
  also holds another tenant imports into a new tenant beside a bystander on a second Shared store.
  Every job, schedule and notification arrives disabled, with its owner and access grants. A
  tampered payload, a manifest edited after signing, a replayed delta and an out-of-order delta
  are each refused before anything is written. Three gaps found here are tracked separately:
  recording applied deltas, importing chunked content, and signing in to a Shared Portal for the
  Portal half.
- SA10a adds Shared tenant backup capture (`SharedTenantBackupService`). It captures one tenant's
  rows and artifact files from a Shared Portal store, a Shared Orchestrator store and the shared
  artifact roots. The output is a split-custody pair: an encrypted data archive and a separate keys
  archive. Every backed-up inventory surface is captured, no other tenant's rows or files are
  included, and no host key is captured. A mismatched or altered archive half is refused before
  anything is decrypted. Restore and the `admin` commands follow in SA10b.
- The Shared backup surface inventory now records the correct tenant partition for 13 Portal
  tables that belong to a tenant through a parent row, not a tenant column. `admin_service_runs`
  is recorded as host-global. A test checks every declared table and partition column against the
  Portal model.
- Certified the Shared SaaS customer exit (SA11). A tenant exported from a Shared store that also
  holds another tenant verifies and decrypts with the standalone validator and the customer key
  after the source is gone. Enterprise preflight lists every binding before anything changes, and
  nothing of the other tenant appears in the bundle. Backward promotion to Team or Solo stays
  refused.
- Replaced 12 fixed test delays with explicit waits and readiness signals across scheduler,
  Workstation, Gateway, LDAP, and Studio tests, and documented the remaining 136 kept entries by
  kind in `.slopwatch/kept-findings.md` (Slopwatch baseline 717 → 705).
- Removed empty catches that hid real failures in `StmtConnectionTests` and `SecurityTests`
  (baseline 705 → 701) and documented the remaining 356 kept teardown/probe entries by kind in
  `.slopwatch/kept-findings.md`.
- Recalibrated `certification-results/baseline-smoke.json` and `baseline-standard.json` from
  Performance Calibration run 46550368974 (`fd4742ede`, replica r4) after pinning
  `DOTNET_GCDynamicAdaptationMode=0` and landing the external aggregate and cube allocation
  reductions.
- **The paginated detail-and-totals journeys read group totals from the exported PDF (ST62).** For
  `All` and for one category, in desktop and Portal Studio, each group's total is now asserted in
  the PDF text alongside the page numbering on every page, instead of only in the preview manifest.
- Re-scored the Studio beginner acceptance assessment (ST03) after guided paginated parameters
  (R15) and paginated rows and totals (R16). 50 journey tests passed. The verdict is still not
  yet accepted. The remaining gaps are sized as ST60–ST64: report failure and repair, paginated
  print layout, paginated delivery checks, starting every kind from Home, and the pipeline task
  round trip.
- Test projects build with nullable reference types enabled and no warning suppressions, and Oracle and language-server code no longer use `dynamic`. The Slopwatch baseline fell from 807 to 789 findings.
- The scale certification script disables .NET dynamic GC adaptation so allocation measurements are stable.
- Slopwatch 0.5.0 is pinned, and Build Verification fails on any finding not in the baseline.
- CI uses `github/codeql-action` 4.39.5 and `actions/checkout` v7.0.1; the browser lint toolchain uses ESLint 10.15.0.
- Removed `scripts/generate-readmes.js`, which nothing ran and whose output deleted hand-written index content; `audit-docs --strict` already enforces index membership.
- Check the prepared worker deadlines against lease and commit budgets before reserving a dormant launch.
- Detect loss of enrollment and changes to remote execution authority or secret providers in dormant worker policy comparisons.
- Cover recovery after a lost worker result commit and verify late results preserve the existing hold.
- Carry the canonical result digest from a completed worker launch for receipt reconciliation.
- Preserve reported job-state changes when a worker returns a completed result.

[Full v0.24.0 notes](docs/releases/v0.24.0.md).

## [0.23.1] — 2026-11-26

### Breaking Changes

- Federated jobs that invoke external tools now need a tenant-scoped tool grant. Scheduled runs also need the owner's approval of the current saved inline script and a live owner lookup. Back up the machine tool catalog and upgrade Orchestrator and its CLI workers together. See the [v0.23.1 upgrade notes](docs/guides/onboarding/migration-guide.md#v0231-upgrade-notes).

### Added

- Report authors can fit dashboard pages to the available screen height with `FIT = 'SCREEN'` and adjust the minimum height and row weights. Native charts adapt to their tiles, and long tables scroll within their own cards.
- Administrators can require digest verification for approved native tools on restricted Linux and Windows workers. Retained artifact versions support rotation and rollback.

### Fixed

- Screen-fit reports release resize listeners when refreshed and show table subtitles on mobile.

[Full v0.23.1 notes](docs/releases/v0.23.1.md).

## [0.23.0] — 2026-11-26

### Breaking Changes

- **Behavior change:** `DELETE DIRECTORY ... AT conn` on a non-empty remote folder now fails unless `WITH (RECURSIVE = ON)` is set. Before, connectors differed and some deleted the contents. Add `WITH (RECURSIVE = ON)` to scripts that relied on that.
- Extended `FileMetaData` and `REMOTE_FILE_LIST` / remote connection `SELECT` schemas with `CreationTime`, `Permissions` (POSIX mode string), `Owner`, and `IsSymlink` (`NULL` where the protocol does not report them) across `SFTP`, `FTP`, `S3`, `AZURE_BLOB`, and `SHAREPOINT`, pinned the 9-column schema in `FileMetaData.StandardColumns` and `RemoteMetadataTests`, verified SFTP and FTP against live Testcontainers servers, and documented the per-connector metadata matrix in `docs/reference/functions/file-path/remote_file_list.md` (`RT05`).
- `MSSQL` `TRUSTED_CONNECTION=TRUE` combined with `USER` or `PASSWORD` now fails at `CREATE CONNECTION`; before, the credentials were silently ignored. Remove the unused option.
- `ENCRYPT FILE`, `DECRYPT FILE`, `COMPRESS FILE` and `DECOMPRESS FILE` now refuse a remote connection as source or destination. Before, the local/remote bridge treated them as a plain copy, so `ENCRYPT FILE 'data.csv' TO sftp_conn PASSWORD '…'` uploaded the unencrypted file and logged success. Encrypt or compress locally, then transfer the result as a separate step (`FileOperationStatementHandler`, `OrchRemoteTransferTests`). Writing through a connection in one statement was considered and dropped (owner, 2026-11-23): the two explicit steps stay the supported pattern.
- File connectors, `EXPORT DATASET` and `PUBLISH DATASET` now reject an unrecognized `ENCRYPT` value. Before, anything other than `ON`, `TRUE`, `MACHINE`, `PASSWORD`, `KEYFILE` or `PORTAL` meant "off", so a typo such as `ENCRYPT = 'MACHIN'` wrote plaintext (`EncryptionOptions`, `AsyncEncryptionOptionsTests`).
- Changed `CREATE JOB` without a linked schedule to run only when triggered. It used to fire on the next scheduler tick and then every hour, although `eng.jobs` and the grammar never offered an interval. Link a schedule (`CREATE SCHEDULE`, `ALTER JOB ... ADD SCHEDULE`) to run a job on a timetable; subscription jobs keep their own schedules (`RV02`).
- Changed the Windows MSI to run no script custom actions (`MI01`): the Orchestrator and Portal generate missing secrets, move secrets out of `appsettings.json` and write the one-time sign-in on first start (`InstalledConfigurationBootstrap.cs`). The MSI installs the release defaults as `appsettings.defaults.json`, never replaces the operator's `appsettings.json` (a fresh install starts it as `{}`), records its choices under `HKLM\Software\ETL-SQL\Install`, and removes the previous release after installing the new one. An upgrade from v0.22.0 keeps `appsettings.json` and, once, drops the values equal to the v0.22.0 defaults. `configure-portal-jwt.ps1` and `installer-actions.js` are removed; `scripts/checks/Compare-MsiComponentGuids.ps1` guards the upgrade's component GUIDs.

### Added

- Added `VERIFY = ON | OFF` transfer verification option to `SEND FILE` and `RECEIVE FILE`: compares file size and, where the server provides one (`S3` single-part ETag, `AZURE_BLOB` Content-MD5), MD5 checksum, failing and deleting partial local files on mismatch; recorded resume of large downloads as out of scope in `ROADMAP.md` (`RT09` in `IRemoteFileSystem.cs`, `SftpConnector.cs`, `FtpConnector.cs`, `S3Connector.cs`, `AzureBlobConnector.cs`, `Ast.cs`, `AstSerializer.cs`, `ExtensionParser.cs`, `FileTransferStatementHandler.cs`, `send-file.md`, `receive-file.md`, `ROADMAP.md`, `RemoteTransferVerifyTests.cs`, `SftpIntegrationTests.cs`, and `FtpIntegrationTests.cs`).
- Added remote `SYNC DIRECTORY` supporting both local→remote (`SYNC DIRECTORY '<local>' TO '<remote>' AT <conn>`) and remote→local (`SYNC DIRECTORY '<remote>' AT <conn> TO '<local>'`) synchronization by size and modified time, with `SET WHAT_IF ON` printing the planned copy/delete actions without mutating either side, and `DELETE_EXTRA` defaulting to `OFF` while routing local deletes through `FileSystemPolicyAuthorizer` (`RT08` in `Ast.cs`, `AstSerializer.cs`, `ExtensionParser.cs`, `SyncDirectoryStatementHandler.cs`, `sync-directory.md`, `RemoteSyncDirectoryTests.cs`, `SftpIntegrationTests.cs`, and `FtpIntegrationTests.cs`).
- Added remote `RENAME DIRECTORY`, `MOVE DIRECTORY`, and `COPY DIRECTORY` with `AT <conn>`: rename and move use server-side `IRemoteFileSystem.RenameDirectoryAsync` on `SFTP` and `FTP` (and report a clear `"not supported on <type>"` error on connectors without directory rename), while copy walks the tree with `RemoteDirectoryWalker` and copies each file via `CopyRemoteFileAsync`, reporting already-copied files without deleting them on partial failure (`RT07` in `IRemoteFileSystem.cs`, `SftpConnector.cs`, `FtpConnector.cs`, `DirectoryOperationStatementHandler.cs`, `RemoteDirectoryWalker.cs`, `copy-file.md`, `RemoteDirectoryOpsTests.cs`, `SftpIntegrationTests.cs`, and `FtpIntegrationTests.cs`).
- Added recursive remote listing (`REMOTE_FILE_LIST(conn, path, recursive)`), recursive receive (`RECEIVE FILE FROM ... TO ... AT conn WITH (RECURSIVE = ON)`), and uniform non-empty remote directory delete enforcement (`DELETE DIRECTORY ... AT conn` fails on non-empty folders across all connectors unless `WITH (RECURSIVE = ON)` is specified), bounded by `SET ALLOW_RECURSIVE_LAYERS` (default `5`, failing instead of truncating) with symlink-loop protection and SSH.NET symlink unlinking (`RT06` in `RemoteDirectoryWalker.cs`, `FileFunctions.cs`, `FileTransferStatementHandler.cs`, `DirectoryOperationStatementHandler.cs`, `SftpConnector.cs`, `Ast.cs`, `AstSerializer.cs`, `ExtensionParser.cs`, `DataParser.cs`, `SignatureHelpProvider.cs`, `remote_file_list.md`, `RemoteRecursiveTests.cs`, `SftpIntegrationTests.cs`, and `FtpIntegrationTests.cs`).
- Added remote `COPY FILE ... TO ... AT <conn>` support: uses server-side copy on `S3` (`CopyObjectAsync`), `AZURE_BLOB` (`StartCopyFromUriAsync`), and `SHAREPOINT` (`CopyTo`), and falls back to a temp file under the engine temp root (deleted on both success and failure) on `SFTP`, `FTP`, and cross-connection copies; `OVERWRITE = OFF` checks target existence before moving bytes, and `SET WHAT_IF ON` logs without touching the server (`RT04` in `IRemoteFileSystem.cs`, `S3Connector.cs`, `AzureBlobConnector.cs`, `SharePointConnector.cs`, `FileOperationStatementHandler.cs`, `copy-file.md`, `RemoteCopyFileTests.cs`, `SftpIntegrationTests.cs`, and `FtpIntegrationTests.cs`).
- Added read-only JSON pass-through execution (`EXECUTE mongo [INTO #temp] BEGIN ... END`) to `MONGODB` via `IDatabaseSource` (`SupportsSqlPushdown => false`), supporting `collection` with either `filter` (plus optional `projection`, `sort`, `limit`, `skip`) or `pipeline` (aggregation), refusing `$out`/`$merge` (including nested stages) and write commands, reporting invalid JSON with line/column position without echoing the body, and honoring `SET WHAT_IF ON`, with unit tests, Testcontainers integration tests, and updated `mongodb.md` and capability matrix (`DB15a` in `MongodbDataSource.cs`, `mongodb.md`, `databases/README.md`, `MongodbExecuteTests.cs`, and `MongodbIntegrationTests.cs`).
- Added `KEY_COLUMNS` upsert option to `MONGODB`: when configured, `INSERT`/`COPY INTO` writes use `BulkWriteAsync` with `ReplaceOneModel(IsUpsert = true)` filtered on the configured key columns (failing the batch with the 1-based row ordinal if any key value is `NULL`, and still dropping first on `APPEND=FALSE`), with Testcontainers integration tests, unit tests, and updated `mongodb.md` and capability matrix (`DB15b` in `MongodbConnector.cs`, `MongodbDataSource.cs`, `LanguageMetadata.cs`, `mongodb.md`, `databases/README.md`, `MongodbUpsertTests.cs`, and `MongodbIntegrationTests.cs`).
- Added Microsoft Entra ID authentication to `MSSQL` via `AUTH_MODE` (`SQL`, `WINDOWS`, `ENTRA_DEFAULT`, `ENTRA_MANAGED_IDENTITY` with optional `CLIENT_ID`, and `ENTRA_SERVICE_PRINCIPAL` with `CLIENT_ID` + `PASSWORD`; the tenant comes from the server's sign-in authority) backed by `Microsoft.Data.SqlClient.Extensions.Azure` `7.0.2`, enforcing mode/option mismatch validation at `CREATE CONNECTION`, supporting `ENC:`/`SECRET:`/`${ENV}` on `PASSWORD` and `CLIENT_ID`, and updating `THIRD-PARTY-NOTICES.md`, `THIRD-PARTY-INVENTORY.md`, `mssql.md`, `databases/README.md`, help text, and `LanguageMetadata` (`DB09` in `DatabaseConnectionStringBuilder.cs`, `SqlServerConnector.cs`, `SecretResolvableFields.cs`, `LanguageMetadata.cs`, and `SqlServerEntraAuthTests.cs`).
- Added `JOURNAL_MODE` (`DELETE`, `TRUNCATE`, `PERSIST`, `WAL`, `MEMORY`, `OFF`) and `BUSY_TIMEOUT_MS` (non-negative integer) options to `SQLITE`, validated at `CREATE CONNECTION` time and applied on every connection open (including transactional connections) without adding a generic `PRAGMA` option (`DB15c` in `SqliteDataSource.cs`, `SqliteConnector.cs`, `LanguageMetadata.cs`, `sqlite.md`, and `SqlitePragmaOptionsTests.cs`).
- Added `SEARCH_PATH` option to `POSTGRES` (validated as a comma-separated list of unquoted or double-quoted SQL identifiers at `CREATE CONNECTION` time and applied via `NpgsqlConnectionStringBuilder.SearchPath`) and documented global `Connectors:Retry` configuration (`MaxAttempts`, `BaseDelaySeconds`, and connector coverage) in `docs/reference/connectors/databases/README.md` (`DB12` in `DatabaseConnectionStringBuilder.cs`, `PostgresConnector.cs`, `PostgresDataSource.cs`, `LanguageMetadata.cs`, `postgres.md`, `databases/README.md`, and `PostgresSearchPathTests.cs`).
- Added source-specific full-lifecycle (Extract → Stage → Validate → Merge → Cleanup → Notify) incremental-load watermark recipes for SQL Server (`rowversion`), PostgreSQL (`updated_at` / `xmin`), and Oracle (`ORA_ROWSCN` / SCN) to `docs/cookbooks/etl/incremental-load-with-high-water-mark.md` (`DB14`).
- Added `docs/reference/connectors/type-mapping.md` documenting verified native-to-engine type mappings across all ten database connectors (including integer storage as `decimal`, Oracle `NUMBER`, Postgres `timestamptz`/`jsonb`/arrays, Snowflake `VARIANT`, MSSQL `datetimeoffset`, BigQuery `STRUCT`/`ARRAY`, SQLite storage classes, ODBC, MongoDB BSON, and Neo4j properties), linked from `docs/reference/connectors/README.md` and `docs/reference/connectors/databases/README.md` (`DB13`).
- Added the database connector capability matrix (transactions, SQL pushdown, bulk/write path, schema introspection, `WHAT_IF`, default timeout, and auth modes across all ten database connectors) to `docs/reference/connectors/databases/README.md` (`DB05`).
- Added `TRANSFORM ... USING MASK_PII` (`REDACT_EMAIL`, `MASK_LAST_4`, `HASH_SHA256` with optional decrypted `SALT`, `PERTURB_DATE`, never echoing raw PII values in logs/errors) and `TRANSFORM ... USING SCD2` (`KEY_COLS`, `TRACK_COLS`, `EFFECTIVE_DATE`, managing `EffectiveFrom`, `EffectiveTo`, `IsCurrent`), with schema projection, `SET WHAT_IF ON` safety, reference pages, unit tests, and SLT coverage (`TR09` in `TransformStatementHandler.cs`, `TransformSchemaProjection.cs`, `docs/reference/transform/mask_pii.md`, `scd2.md`, `docs/syntax-index.md`, `TransformTr09Tests.cs`, and `tests/slt_data/transform.test`).
- Added `TRANSFORM ... USING IMPUTE` (`MEAN`, `MEDIAN`, `MODE`, `CONSTANT`, `BY_GROUP`) and `TRANSFORM ... USING SPLIT` (`EXPLODE` synonym; `MODE = 'ROWS' | 'COLUMNS'`, `DELIMITER` or `JSON_PATH`, nested JSON object array flattening, optional 1-based `INDEX_COL`, `KEEP_EMPTY`, `TRIM`), preserving `NULL` semantics, schema projection, and `SET WHAT_IF ON` safety, with reference pages, unit tests, and SLT coverage (`TR08` in `TransformStatementHandler.cs`, `TransformSchemaProjection.cs`, `docs/reference/transform/impute.md`, `split.md`, `docs/syntax-index.md`, `TransformTr08Tests.cs`, and `tests/slt_data/transform.test`).
- Added `TRANSFORM ... USING BIN` (`BUCKETIZE` synonym; `EQUAL_WIDTH`, `QUANTILE`, `THRESHOLDS`, `BY_GROUP`, emitting `Bin_Start`, `Bin_End`, `Bin_Label`) and `TRANSFORM ... USING OUTLIERS` (`IQR`, `Z_SCORE`, `PERCENTILE` with `CLIP`, `FLAG`, `FILTER`, `NULL` actions and `BY_GROUP`), preserving `NULL` semantics, schema projection, and `SET WHAT_IF ON` safety, with reference pages, unit tests, and SLT coverage (`TR07` in `TransformStatementHandler.cs`, `TransformSchemaProjection.cs`, `docs/reference/transform/bin.md`, `outliers.md`, `docs/syntax-index.md`, `TransformTr07Tests.cs`, and `tests/slt_data/transform.test`).
- Added detached OpenPGP file signing and verification (`SIGN FILE '<source>' [TO [DIRECTORY] '<dest>'] PGP_KEY '<private_key>' [PASSWORD '<pass>'] [WITH (OVERWRITE = ON | OFF)]` and `VERIFY FILE SIGNATURE '<source>' [SIGNATURE '<sig>'] PGP_KEY '<public_key>'`) via PgpCore without leaking key material or leaving partial `.sig` files, with grammar, serializer, `LanguageMetadata`, reference page, and tests (`FO12` in `CryptoUtils.cs`, `SecurityService.cs`, `Ast.cs`, `StatementParser.cs`, `ExtensionParser.cs`, `AstSerializer.cs`, `FileOperationStatementHandler.cs`, `LanguageMetadata.cs`, `docs/grammar.ebnf`, `docs/reference/file-operations/sign-file.md`, `docs/syntax-index.md`, and `DetachedSignatureTests.cs`).
- Added `ROLE` (`role=...`) and `PRIVATE_KEY_PASSPHRASE` (`private_key_pwd=...`, requiring `PRIVATE_KEY_FILE`, registered in `SecretResolvableFields` and `SecretRedactor`) to the `SNOWFLAKE` connector and documented both in `docs/reference/connectors/databases/snowflake.md` (`DB10` in `SnowflakeConnector.cs`, `SnowflakeDataSource.cs`, `SecretResolvableFields.cs`, `SecretRedactor.cs`, `ConnectionStringBuilder.cs`, `snowflake.md`, and `SnowflakeConnectorTests.cs`).
- Added Excel workbook sheet discovery via `EXCEL_SHEET_LIST(path_or_connection)` and `SELECT * FROM xl_conn._sheets` returning `SheetIndex` and `SheetName` for dynamic `FOREACH` ingestion, with help text, `LanguageMetadata`, `PushdownEngine`, signature help, reference page, and tests (`XL03` in `ExcelDataSource.cs`, `FileFunctions.cs`, `LanguageMetadata.cs`, `PushdownEngine.cs`, `SignatureHelpProvider.cs`, `docs/reference/functions/file-path/excel_sheet_list.md`, `docs/syntax-index.md`, and `ExcelTests.cs`).
- Implemented `EXCEL` multi-sheet write preservation and `xl_conn.<SheetName>` worksheet routing: `ExcelDataSource.WithTable(tableName)` now binds named worksheets on a single connection (preserving `xl_conn.FILE` for default sheet behavior), and `WriteBatchesCore` preserves other worksheets in existing `.xlsx` workbooks by default with an opt-in `OVERWRITE_WORKBOOK = ON | OFF` option (`XL01` in `ExcelConnector.cs`, `ExcelDataSource.cs`, `docs/reference/connectors/files/excel.md`, and `ExcelTests.cs`).
- Enabled `TO DIRECTORY` for `ENCRYPT FILE`, `DECRYPT FILE`, `COMPRESS FILE`, and `DECOMPRESS FILE` using each operation's default derived filename/extraction rules inside the target directory while keeping `DATE_SUFFIX` restricted to `COPY`, `MOVE`, and `RENAME` with operation-specific errors (`FO08` in `FileOperationStatementHandler.cs`, `docs/reference/file-operations/encrypt-file.md`, `docs/reference/file-operations/compress-file.md`, and `FileOperationToDirectoryTests.cs`).
- Added shared text cleaning and standardization (`CLEAN_TEXT(value [, rules])` and `STANDARDIZE(value, format)` scalar functions usable in `SELECT`, `WHERE`, `JOIN`, and `GROUP BY`, plus `TRANSFORM #target [FROM #source] USING CLEAN (COLS = '*' | 'col1,col2', RULES = '...')` on the same engine with `NULL` preservation, schema preservation, and `SET WHAT_IF ON` safety), registered them in `LanguageMetadata.Functions`, `PushdownEngine.LocalOnlyFunctions`, and runtime help, and added reference pages and SLT coverage (`TR05` in `TextCleaningEngine.cs`, `StandardFunctions.String.cs`, `TransformStatementHandler.cs`, `LanguageMetadata.cs`, `PushdownEngine.cs`, `docs/reference/functions/string/clean_text.md`, `standardize.md`, `docs/reference/transform/clean.md`, `docs/syntax-index.md`, `TextCleaningTests.cs`, and `tests/slt_data/transform.test`).
- Added `TRANSFORM ... USING UNPIVOT` (`MELT`) reshaping wide columns (`ID_COLS`, `VALUE_COLS`, `NAME_COL`, `VALUE_COL`, `INCLUDE_NULLS = OFF | ON`) into normalized key/value rows with preserved schema types, lineage/scope projection, `WHAT_IF` safety, and SLT coverage (`TR06` in `DataParser.cs`, `TransformSchemaProjection.cs`, `LineageAnalyzer.cs`, `TransformStatementHandler.cs`, `docs/reference/transform/unpivot.md`, `TransformCorrectnessTests.cs`, and `tests/slt_data/transform.test`).
- Implemented `START_ROW` (1-based row offset skipping banner rows without requiring `RANGE`) and `SHEET_INDEX` (1-based worksheet selection, mutually exclusive with `SHEET`) on the `EXCEL` connector. Both apply to reads only: a write with either fails before touching the workbook, because the writer names its sheet from `SHEET` and starts at row 1 (`XL02` in `ExcelConnector.cs`, `ExcelDataSource.cs`, `docs/reference/connectors/files/excel.md`, and `ExcelTests.cs`).
- Added `DIRECTORY_SIZE(path [, recursive])` and `DIRECTORY_FILE_COUNT(path [, recursive])` honoring path boundaries, `SET ALLOW_FILE_OPERATIONS`, and `SET ALLOW_RECURSIVE_LAYERS` (`FN06` in `FileFunctions.cs`, `PushdownEngine.cs`, `LanguageMetadata.cs`, `directory_size.md`, `directory_file_count.md`, `FilePathFunctionsTests.cs`, and `standard_library_boundaries.test`).
- Added local file metadata functions `FILE_READONLY(path)` and `FILE_ACCESSED(path)`, confirming `FILE_READONLY` agrees with the `DIRECTORY` connector's `IsReadOnly` column (`FN05` in `FileFunctions.cs`, `PushdownEngine.cs`, `LanguageMetadata.cs`, `file_readonly.md`, `file_accessed.md`, `FilePathFunctionsTests.cs`, and `standard_library_boundaries.test`).
- Added pure string path functions `PATH_ROOT(path)` and `PATH_IS_ABSOLUTE(path)` (`FN04` in `FileFunctions.cs`, `PushdownEngine.cs`, `LanguageMetadata.cs`, `path_root.md`, `path_is_absolute.md`, `FilePathFunctionsTests.cs`, and `standard_library_boundaries.test`). Dropped `PATH_NORMALIZE` because `CAST(... AS PATH)` is a plain `ToString()` pass-through in `TypeConverter`, so matching it would be a misleading no-op while calling `Path.GetFullPath` would violate the pure-string / no-CWD-resolution boundary.
- Added `eng.datasets`, the datasets visible to the caller. `SHOW DATASETS` was retired in favour of `eng.tables`, which never listed datasets; the retirement message now points at `eng.datasets` (`RV02`).
- Added a report gallery to the README, rendered from the runnable recipes by `scripts/update-readme-gallery.mjs` (`DOC06`).
- Added Alaska and Hawaii insets to fitted `US_STATES` maps (no `ZOOM` or `CENTER`): Alaska is drawn at 35% scale and Hawaii below the lower 48, Puerto Rico beside Florida, in both native renderers. Point markers move with their states (`DOC09`).
- Added `ETL-SQL-Report build --strict`: it exits 3 and lists each failed visual when any visual fails; the report is still written. Without `--strict` the exit code stays 0, because the VS Code preview treats any non-zero exit as a failed build (`DOC01`).
- Added a VS Code Get Started walkthrough (`etlsql.getStarted`): open a sample pipeline, run it, preview its dashboard, then browse the cookbooks (`DOC05`).
- Added columnar batch reads and writes for multi-pass sort merge and partitioned window sort input (TODO §3.1 slice 6 in `SortKey.cs`, `ColumnBatchRowBuilder.cs`, `ColumnBatch.cs`, `ExternalSortEngine.cs`, `ExternalWindowEngine.cs`, `SpillStore.cs`, and `SpillProjectionPruningTests.cs`): added unboxed `SortKey.FromBatchColumn` and pooled `ColumnBatchRowBuilder`; switched `ExternalSortEngine.MergeChunksToFileAsync` to zero-boxing columnar batch k-way merge when input chunks share a compatible Arrow schema (falling back to row merge otherwise); added `ExternalSortEngine.SortSpillChunkAsync` reading Arrow spill files via `IColumnarSpillReader.AsColumnBatchesAsync()` and wired it into `ExternalWindowEngine`'s deep-spill, lead, distribution, and ordered-value bucket sorts; refined `ArrowSpillWriter`'s first-batch schema inference when row 0 is `NULL` and all non-null values share one homogeneous type; same-host 500k-row profile dropped sort 1,244 → 1,117 B/row and window 1,254 → 1,131 B/row.
- Added byte-budgeted batch sizing and bounded inter-stage queues (`SP06` in `SpillFanOut.cs`, `ISpillStore.cs`, `IExecutionContext.cs`, `DefaultThresholds.cs`, `EvaluatorOptions.cs`, `Evaluator.cs`, `AuthenticatedSpillEncryption.cs`, `SpillStore.cs`, `AppendOnlyColumnDataSource.cs`, `SchemaManager.cs`, `DataSources.cs`, `FlatFileDataSource.cs`, `ParquetDataSource.cs`, `SqlServerDataSource.cs`, `StreamingQueryEngine.cs`, `SelectExecutionEngine.cs`, `BatchPipelineHelper.cs`, `ExternalAggregateEngine.cs`, `ExternalDistinctEngine.cs`, `ExternalJoinEngine.cs`, `ExternalWindowEngine.cs`, `ColumnQualityValidator.cs`, `SpillFanOutTests.cs`, and `BatchPipelineBufferTests.cs`): introduced configurable `Engine:BatchTargetBytes` (`DefaultTargetBatchBytes = 4 MiB`), `SpillFanOut.FlushBytes` (`MinimumFlushBytes = 64 KiB`), and `ISpillStore.CreateWriterAsync(..., flushBatchRows, flushBatchBytes)` across all 11 partition writer sites; flushed `ArrowSpillWriter` on wide rows by estimated heap bytes, sliced oversized `ColumnBatch` writes across bounded Arrow record batches, and built `StringArray` directly from `Utf8ColumnBuffer` spans without per-cell UTF-8 string decoding; pooled and scrubbed `ArrayPool<byte>.Shared` plaintext/frame/ciphertext buffers in `AuthenticatedSpillEncryption` with writer frame caps scaled to the byte budget; added byte-footprint batch flushing to `InMemoryDataSource`, `AppendOnlyColumnDataSource` (`SegmentByteCapacity`), `FlatFileDataSource`, `ParquetDataSource`, `SqlServerDataSource`, `StreamingQueryEngine`, and `SelectExecutionEngine.ProjectAndBatch`; and updated `BatchPipelineHelper.Buffer` (`Evaluator.Buffer`) to split oversized batches and apply byte-budget backpressure alongside the 4-batch channel bound.
- Added PR regression test routing (`RG02` in `scripts/ci-impact.json`, `scripts/select-ci-lanes.mjs`, `scripts/test-lane.ps1`, `.github/workflows/ci.yml`, and `scripts/checks/test-ci-impact.mjs`) and closed local gate hygiene (`W7`): `selectLanes` computes affected `testProjects` (`engine`, `portal`, `language-server`) and routes test-only `.cs` changes to narrow CI lanes with `nativePackages: false`, `build-verification` and `portal-smoke` execute impacted deterministic `engine`, `language-server`, and `portal` suites on pull requests without adding skipped push jobs or altering push-sharded `engine-coverage`, `-Lane portal` honors `-ResultsDirectory` without `-CollectCoverage`, and `scripts/pre-push` (`Test-Environment.ps1 -For PrePush` and `Test-PrePush.ps1 -Fast`) plus `test-lane.ps1` machine preflights pass `test-environment-preflight.mjs` and `test-ci-impact.mjs`.
- Added recorded real-output replay for `collect-release-evidence.mjs` (`W4` in `scripts/checks/test-real-release-output.mjs` and `scripts/checks/fixtures/real-release/release-evidence-0a1507282*.json`): replayed Release Evidence `43786591392` (`40` jobs across `2` attempts, `39` artifacts, `0` open CodeQL alerts) and Tag Release `43888292114` approval for v0.22.0 candidate `0a1507282` against the retained `43893010630` selection artifact in both `collect-approved` and `rehearse` modes.
- Added configurable and adaptive spill compression levels and concurrent end-to-end encrypted benchmarks (`SP05` in `SpillStore.cs`, `IExecutionContext.cs`, `SystemExecutionContext.cs`, `EvaluatorOptions.cs`, `Evaluator.cs`, `DefaultThresholds.cs`, `appsettings.json`, `security-configuration.md`, `SpillEncryptionTests.cs`, and `SpillCompressionAssessmentTests.cs`): replaced hardcoded `CompressionLevel.Optimal` with `Security:SpillCompressionLevel` (`Adaptive` default, plus `Fastest`, `Optimal`, and `SmallestSize`); under `Adaptive`, `SpillStore` selects `Fastest` when sampled process CPU >= 70% or multiple spill writers are open concurrently and falls back to `Optimal` when disk reserve headroom drops below 4x `Engine:SpillMinimumFreeDiskMB`; fixed a concurrent `SpillStore.EnsureInitialized()` double-checked locking race so `_cachedRootPath` is never visible before directory creation completes; and added `ArrowSpill_ConcurrentEncryptedPipeline_ComparesAdaptiveFastestAndOptimal` plus adaptive level unit tests.
- Added declarative SLT-style negative conformance corpus and runner for reporting and Grammar of Graphics (`GG10` in `ReportingNegativeConformanceTests.cs`, `tests/fixtures/reporting/negative/*.rptsql`, and `PlotPlanResolver.cs`): discovers `.rptsql` negative scripts using `-- statement ok` and `-- statement error [parse|semantic|domain] <substring>` directives, verifies parse (`custom_parse_errors.rptsql`), semantic-validator/lint (`custom_semantic_errors.rptsql`), and runtime/domain (`scale_and_domain_errors.rptsql`, `named_visual_and_overlay_errors.rptsql`) failures with self-tests ensuring unexpected passes and wrong-stage failures fail closed, and enforced explicit numeric `MIN <= MAX` bounds plus non-overwriting explicit `MIN`/`MAX` checks for diverging midpoints in `PlotPlanResolver.ResolveScales`.
- Added golden conformance fixtures and four-artifact goldens (`.plan.json`, `.svg`, `.fallback.json`, `terminal.txt` in `tests/fixtures/reporting/goldens/index.json`) for `LOG`/`IDENTITY` scales, 2D grid facets with `INDEPENDENT` Y resolution, `CUSTOM` `COORDINATE POLAR` `ARC` stacks, and line `NULL_HANDLING` policies (`GG09` in `scale_log_and_identity.rptsql`, `custom_facet_grid_independent_and_polar_arc.rptsql`, `line_null_handling_policies.rptsql`, `PlotPlanResolver.cs`, and `PlotPlanSvgRenderer.cs`): added runtime pass-through support for `ScaleKind.Identity` on `COLOR` (hex values resolved directly into `DiscreteColors`) and `SIZE` (raw point radius clamped directly in `RenderPoints`), and pinned goldens for named `SCALE = LOG`, `SCALE = IDENTITY`, `FACET (ROW = Region, COLUMN = Channel)` + `RESOLVE (Y = INDEPENDENT)`, stacked polar `ARC` rings, and `NULL_HANDLING = ZERO`/`CONNECT`/`GAP`.
- Added golden conformance fixtures and four-artifact goldens (`.plan.json`, `.svg`, `.fallback.json`, `terminal.txt` in `tests/fixtures/reporting/goldens/index.json`) for error bars, confidence bands, connected interpolations, and multi-color conditional line transitions (`GG08` in `custom_error_bars_and_confidence.rptsql`, `custom_connected_interpolations.rptsql`, and `custom_conditional_line_transitions.rptsql`): covering `ERROR_LOW`/`ERROR_HIGH` on `POINT` and `RECT` marks, `CONFIDENCE_LOW`/`CONFIDENCE_HIGH` on `AREA`, `INTERPOLATION = 'SMOOTH'`/`'STEP_BEFORE'`/`'STEP_AFTER'` on Cartesian `LINE` layers, and multi-color `CONDITIONS` transitions along a connected `LINE`.
- Added golden conformance fixtures and four-artifact goldens (`.plan.json`, `.svg`, `.fallback.json`, `terminal.txt` in `tests/fixtures/reporting/goldens/index.json`) for analytical overlays and point annotations (`GG07` in `overlay_regression_and_bands.rptsql`, `overlay_forecast_and_annotations.rptsql`, and `overlay_running_and_percent.rptsql`): covering `LINEAR`, `POLYNOMIAL(2)`, `REFERENCE_LINE`, `REFERENCE_BAND`, `FORECAST` (with `CONFIDENCE_LOW`, `CONFIDENCE_HIGH`, and `ANOMALY`), `RUNNING_TOTAL`, `PERCENT_OF_TOTAL`, and `ANNOTATIONS (POINT ...)` (`MAX`, `MIN`, and `COORD('Mar', 120)`).
- Supported analytical `OVERLAYS`, categorical/temporal/uninterpolated `LINE`/`AREA` `CONDITIONS`, and `LINE_DASH`/`SEGMENT_STYLE` on `CUSTOM ... CHART` visuals (`GG14` in `AdvancedChartAst.cs`, `ReportParser.cs`, `AstSerializer.cs`, `AdvancedChartSemanticValidator.cs`, `ChartSpec.cs`, `ResolvedConnectionDecoration.cs`, `AdvancedChartEnumBridge.cs`, `NamedVisualChartLowerer.cs`, `AdvancedChartLowerer.cs`, `PlotPlanResolver.cs`, `PlotPlanSvgRenderer.cs`, `VisualBuilder.cs`, and `AdvancedChartProductionTests.cs`): allowed top-level `OVERLAYS (...)` on `CUSTOM` visuals backed by shared `BuildOverlayLayers` lowering and `DATUM` series matching in `ResolveOverlay`; relaxed `AdvancedChartSemanticValidator.ValidateConditions` and `ChartSpec.IsConnectedConditionLayer` so Cartesian `LINE`/`AREA` layers on nominal, ordinal, temporal, or uninterpolated X axes can apply `CONDITIONS` without requiring quantitative X or an explicit `INTERPOLATION` token while keeping connected-interpolation contracts intact; added `LINE_DASH` condition channel support, enabled `SEGMENT_STYLE` for `CUSTOM` charts in `VisualBuilder`, and added per-segment color/dash rendering in `PlotPlanSvgRenderer.RenderArea`.
- Supported `COLOR = DATUM('...')` multi-layer legends and non-null category row selection in `CUSTOM ... CHART` (`GG13` in `AdvancedChartLowerer.cs`, `PlotPlanResolver.cs`, and `AdvancedChartProductionTests.cs`): preserved distinct `BindingSourceKind.Datum` `COLOR` bindings in `AdvancedChartLowerer.Lower`, resolved layer-level `DATUM` series keys into distinct palette colors and legend entries across `ResolveSeries` and `ResolveLayers`, and updated `ResolveLayerData` (both unfaceted and faceted paths) to prefer the first row per category where the layer's measure column is non-null so combined detail+summary datasets keep all layers intact.
- Added Studio inspector, cross-filter, hover-popover, and `DRILL_IN` parity for `CUSTOM` visuals (`GG16` in `visual-format-inspector.ts`, `designer-interactions.ts`, `designer-inspector.ts`, `VisualBuilder.cs`, `studio_interactions.test.ts`, `DashboardServiceReviewTests.cs`, and synced ReportRuntime assets): included `'CUSTOM'` in `FORMAT_INSPECTOR_CHARTS` and `FORMAT_INSPECTOR_CARTESIAN`; extracted concrete column encodings (`extractCustomEncodings`, ignoring expressions/constants) in `selectionKey` and `hoverContextColumn`; passed visual `options` to `hoverContextColumn` in `designer-inspector.ts`; and added `RewriteAdvancedChartDrillLevel` in `VisualBuilder.cs` so `DRILL_IN` hierarchy transitions rebind `AdvancedChart` chart/layer encodings (plus jitter key and facet fields matching hierarchy columns) to the active drill level.
- Completed `ORCHESTRATOR` connector (`OrchestratorDataSource`) statement parity (`DROP JOB [IF EXISTS]` with `If-Match` version concurrency, `KILL JOB` by numeric run id or job name, `CREATE`/`ALTER`/`DROP`/`ENABLE`/`DISABLE` for `NOTIFICATION` and `SCHEDULE`, `ALTER JOB ... ADD`/`REMOVE NOTIFICATION`, `SHOW JOB STATE`, and `ASSERT JOB` sharing `AssertJobStatementHandler` evaluation and alert-suppression logic over `/api/scheduled-jobs/{name}/history`, `/state`, and `/api/notifications/{name}/dispatch`) and updated local `TRIGGER JOB <name>` (`TriggerJobStatementHandler`) to enqueue execution through an attached `IJobManager` or fail closed when no scheduler is attached (`OR08` in `OrchestratorDataSource.cs`, `AssertJobStatementHandler.cs`, `EnableDisableTriggerJobHandlers.cs`, `OrchestratorDataSourceConnectionCatalogTests.cs`, `CatalogStatementExecutionTests.cs`).
- Exposed per-run statement execution waterfalls and output (`GET /api/orchestrator/runs/{historyId}`), `Run with Parameters...` (`Variables` overrides), active run `Cancel Run` (`POST /api/orchestrator/runs/{historyId}/cancel`) and `Kill` actions in the Job table and Detail drawer, and a Nodes & Sandboxes fleet health tab (`GET /api/fleet/nodes-sandboxes` -> `GET /api/orchestrator/fleet`) surfacing `NodeHeartbeatService` metrics and `RelationalSandboxAdmissionLedger` pool states (`OR07` in `JobApiEndpoints.PortalBridge.cs`, `OrchestratorProxyService.cs`, `OrchestratorController.cs`, `OrchestratorModels.cs`, `orchestrator.html`, `orchestrator-admin-ui.ts`, `orchestrator-job-table.ts`, `orchestrator-job-detail.ts`, `pages/orchestrator.ts`, `OrchestratorRemoteBridgeTests.cs`, `OrchestratorJobDetailSandboxTests.cs`, `OrchestratorPageSandboxTests.cs`).
- Added Edit Job metadata dialog (`PUT /api/orchestrator/jobs/{name}` with `If-Match` for target, schedule, retries, retry delay, `TimeoutSeconds`, hash policy, and `SandboxProfile`), enforced per-job `TimeoutSeconds` in `SchedulerService` and `JobApiEndpoints`, added Enable/Disable actions for Notification endpoints, and mounted the shared Access (`READ`/`EXECUTE`/`OVERRIDE`/`MANAGE` + owner) panel for Schedules and Notifications as well as Jobs (`OR06` in `orchestrator.html`, `orchestrator-create-job.ts`, `orchestrator-job-table.ts`, `orchestrator-job-detail.ts`, `orchestrator-admin-ui.ts`, `orchestrator-acl-ui.ts`, `orchestrator-catalogs.ts`, `pages/orchestrator.ts`, `SchedulerService.cs`, `JobApiEndpoints.cs`, `OrchestratorCatalogSandboxTests.cs`, `OrchestratorPageSandboxTests.cs`).
- Added the always-running `Merge Gate` (`merge-gate`, `if: always()`) CI aggregator job (`RG01` in `.github/workflows/ci.yml`, `scripts/verify-merge-gate.mjs`, `scripts/checks/test-merge-gate.mjs`, and `scripts/release-preflight.mjs`) that fails unless `source-preflight` and every lane selected by `ci-impact.json` for the event passed (and rejects partial browser shard runs on PR/push), while keeping unselected or PR-excluded certification lanes strictly `skipped`.
- Added `.gz`, `.tar`, and `.tar.gz` (`.tgz`) archive support, `ARCHIVE_LIST`, selective `PATTERN` extraction, and optional `TO` destination defaults (`AR01`–`AR03` in `SafeArchiveService`, `FileOperationStatementHandler`, `DirectoryOperationStatementHandler`, `FileFunctions`, and `ExtensionParser`): `COMPRESS` and `DECOMPRESS` infer format from extension or explicit `FORMAT = 'ZIP' | 'GZIP' | 'TAR' | 'TAR_GZ'` (with `.tar`/`.tgz` added to `SecurityService.AllowedExtensions`), enforce path-traversal, symlink/hardlink, entry-count, and decompression-ratio bounds, support `PATTERN = '<glob>'` and `OVERWRITE = ON | OFF` on `DECOMPRESS`, derive default destinations when `TO` is omitted, and register `ARCHIVE_LIST(path)` (documented in `docs/reference/functions/file-path/archive_list.md` and `docs/reference/file-operations/compress-file.md`).
- Added `LocalVaultProtectionScope` (`LocalMachine` default vs `CurrentUser` for personal workstation installs using `CryptoUtils.Protect` / `DPAPI:`) and optional `ServiceIdentity` to `OsSecretStoreProvider`, `LocalConnectionCatalogProvider`, `SecretProviderOptions`, and `ConnectionCatalogOptions` (`SC04` in `LocalStoreProtection`, `SecretProviders`, `ConnectionCatalog`, `DependencyInjectionExtensions`, `SecretAdminService`, `ConnectionAdminService`, and `PiiSchemaScanner`); hardened `LocalMachine` stores on Windows with explicit `DirectorySecurity`/`FileSecurity` ACLs (`SYSTEM`, `Administrators`, and optional `ServiceIdentity` read access only, inheritance disabled) and `CurrentUser` stores with `SYSTEM`, `Administrators`, and current-user ACLs (`0700`/`0600` on Unix), documented in `docs/administration/platform/governance.md`.
- Restored published bundle targets and added Report job creation in the Portal Orchestrator New Job modal (`OR01` in `orchestrator.html`, `orchestrator-create-job.ts`, `orchestrator-job-detail.ts`, `orchestrator-job-table.ts`, `OrchestratorController`, `OrchestratorProxyService`): added `/api/orchestrator/bundles/{name}/versions/{version}/files` proxy routing, updated `readBundleChoices` with version and entry-script selection emitting canonical `orch://<bundle>@<version>/<entryPath>` URIs matching `BundleUri.TryParse`, added `JobType = REPORT` support in the modal, and fixed `targetKindLabel` so `jobType === 1` displays `'Report'` and `orch://` targets display `'Bundle'`.

### Changed

- Recorded written decision proposals and estimates in `ROADMAP.md` for vault-backed `SECRET:` providers (`DB08`), native Databricks/Redshift vs `ODBC` (`DB11`), and SSH remote command execution (`RT11`).
- Documented verified write paths, `MERGE` pushdown vs. engine emulation, transaction support, `WHAT_IF` behavior, and idempotent-load patterns across all ten database connector reference pages (`DB04` in `docs/reference/connectors/databases/*.md`, including fixing the stale Oracle transaction claim in `oracle.md`).
- Closed `FO05` (`ENCRYPT FILE` / `DECRYPT FILE` `ALGORITHM` decision): left `ALGORITHM` out of the language (the encryption method is already selected by `PASSWORD` / `KEYFILE` / `PGP_KEY` with fixed AES-256 + PBKDF2-SHA256 + HMAC-SHA256 / RSA-OAEP-SHA256 / OpenPGP formats), documented the decision in `docs/reference/file-operations/encrypt-file.md`, and pinned rejection of `WITH (ALGORITHM = ...)` in `FileOperationWithOptionTests.cs`, plus added `TO my_dir` and remote fail-closed regression tests in `FileOperationToDirectoryTests.cs`.
- Made every chart type in `TerminalRenderer` (`PIE`, `DONUT`, `HEATMAP`, `WATERFALL`, `FUNNEL`, `GANTT`, plus the already-guarded bar/line/scatter/box/bubble/candlestick paths) and the pie path in `PlotPlanTerminalRenderer` render `"No data available for this chart."` when rows exist but fail to parse, and removed 2-decimal rounding on rolled-up pie `Other` totals so they match other slices' precision (`RF03` in `TerminalRenderer.cs`, `PlotPlanTerminalRenderer.cs`, `TerminalRendererTests.cs`, and `PieDonutControlsTests.cs`).
- Advertised all supported `ENCRYPT` modes (`ON`, `OFF`, `MACHINE`, `PASSWORD`, `KEYFILE`, `PORTAL`) in `GetSupportedOptions`, `GetOptionValues`, and `GetHelp` across all six file connectors (`AvroConnector`, `ExcelConnector`, `FlatFileConnector`, `JsonConnector`, `ParquetConnector`, `XmlConnector`) and pinned acceptance in `ConnectorMetadataContractTests` (`RF02`).
- Hardened `ExternalToolSecurityTests` temp-root setup on Windows with an explicit protected ACL (current owner, SYSTEM, Administrators, inheritance disabled) so tests pass on hosts whose `%TEMP%` grants write access to extra principals such as AppContainer capability SIDs without loosening `ToolPathGuard` (`RF04` in `tests/ETL-SQL.Tests/Hardening/ExternalToolSecurityTests.cs`).
- Bounded `BufferManager_FifoOrder_Memory` waits with `WaitAsync` and `Task.WhenAny` so a FIFO ordering regression fails immediately with a clear message instead of hanging (`RF05` in `tests/ETL-SQL.Tests/Orchestration/BufferManagerTests.cs`).
- Closed `RV05` Portal and browser test review (findings 1–4): strengthened `ConfigurationExportTests.ExportPortalConfigurationStatement_Parses`, `PortalConsumerUxTests.RequestDataRefresh_StaleReport_ReturnsRequestedOrStarted`, and `PortalIntegrationTests.Login_WithDefaultAdminCredentials_ReturnsJwt`, replaced five fixed `WaitForTimeoutAsync` sleeps in `AdminPanelFailureStateTests` with deterministic Playwright waits, and verified `PortalWebFactory`/`OrchestratorWebFactory` temp-directory isolation across all 336 `Portal.Tests` and `Portal.BrowserTests` files.
- Closed `RV04` orchestration, governance, hardening, security, scale, and integration test review (findings 1–4): converted two Windows-only early-return tests in `ExternalToolSecurityTests` to `[WindowsFact]` + `[Trait("Platform", "Windows")]` with strict `mklink /J` assertions, fixed `OrchestratorStoreFactoryTests.DefaultProvider_IsSqlite` to assert `SQLiteJobHistoryStore` with temp-file cleanup, fixed `BufferManagerTests.BufferManager_FifoOrder_Memory` to actually contend (`6 MB + 6 MB > 10 MB`) and verify FIFO waiting, and strengthened `CliOrchestratorTests` and `BigQueryIntegrationTests`.
- Closed `RV03` reporting, UI, Language Server, and browser-check review (findings 5–6): strengthened 62 `Assert.NotNull` tests in `TerminalRendererTests` to verify rendered text via `RenderToText`, strengthened 7 weak assertions across `BrailleCanvasTests`, `MappingRoleValidationTests`, `VisualMappingTests`, and `LiveDiagnosticsTests`, and verified all 8 golden/fixture test files and 187 `scripts/checks/test-*.mjs` checks.
- Reconciled `RV02` weak-assertion count (finding 29): strengthened the 12 remaining weak-assertion hits across `CoreExpressionParserTests`, `CoreParserTests`, `ColumnRuleParserTests`, `StmtInsertReproTests`, `EvenMoreHandlerTests`, `SystemAndReportHandlerTests`, `FileConnectorTests` (`ConnectionStringBuilder_SqlServerAlias_WorksLikeMssql` now asserts `cs1 == cs2`), and `ExtraCoverageTests` (`LinterFactory_CreateWithAllRules_*` now verifies rules fire), bringing findings 27–29 to 67 strengthened tests and accounting for all remaining waived single-rule lint (121) and invariant/pass-fail (19) scan hits.
- Closed `RV02` weak-assertion audit (finding 28): strengthened 18 remaining single-file assertions across `FileConnectorTests`, `MoreHandlerTests` (fixing `ShowTables_ReturnsTableList`, which previously got 0 rows from `eng.tables` for temp tables and passed on `NotNull`), `UtilityCoverageTests`, `FuncFuzzyJoinTests`, `TestDataFilesTests`, `FlatFileReproTests`, `StmtGoldenTests`, and `OpAliasTests`.
- Strengthened 37 weak/redundant assertions across `SnowflakeConnectorTests`, `BigQueryConnectorTests`, `ConnectorMetadataTests`, `DialectSyntaxTests`, `FileConnectorTests`, `FuncFuzzyTests`, `StmtShowTests`, `RemoteExecuteTests`, and `CoverageBoostTests` (`RV02` finding 27).
- Documented write-time compression and encryption (`COMPRESS`, `COMPRESSION`, `ENCRYPT`, `PASSWORD`, `KEYFILE`, `PASSPHRASE`, `ALGORITHM`), compress-before-encrypt write order, reversed read order, and mutually exclusive key sources across all six file connectors (`FO07` in `docs/reference/connectors/files/flatfile.md`, `excel.md`, `json.md`, `xml.md`, `parquet.md`, and `avro.md`).
- Documented SQL dialect notes (row capping, `DUAL`, identifier quoting, native SQL features, and linter `DialectKeyword` exclusions) for PostgreSQL, Oracle, and SQL Server (`DB06` in `docs/reference/connectors/databases/postgres.md`, `docs/reference/connectors/databases/oracle.md`, and `docs/reference/connectors/databases/mssql.md`).
- Changed `eng.jobs`, `SHOW JOBS` and the Orchestrator job listing to show a job with no schedule as `MANUAL` with no next run, instead of `EVERY 1 HOUR` (`RV02`).
- Split the Portal regression tests across three CI workers (`Portal Regression (1/3)` to `(3/3)`, `test-lane.ps1 -PortalShardGroup`); run in sequence they passed the job's time budget (`RV02`).
- Changed report polish (`DOC08`): the maximize button is an icon, the page header leaves out the owner badge when there is no owner instead of saying "Owner unknown", and a slicer in an offline export shows its values in a disabled list with "Filtering works when this report is opened in ReportPlayer or the Portal."
- Changed the Quickstart to start in VS Code and fixed its steps (`Orders` has `Total`, not `Amount`). Thirteen ETL recipes and every report recipe now run as-is on `MOCKDB`, and CI runs them on every docs change (`RunnableDocSampleTests`, `DOC03`, `DOC04`).
- Reduced spill volume and operator allocation churn via projection pruning, alias-preserving Arrow spill metadata, bounded dictionary encoding, and window streaming hygiene (`SP07` + TODO §3.1 slice 5 in `RequiredColumnAnalyzer.cs`, `QualifiedRowLayout.cs`, `SelectExecutionEngine.cs`, `JoinEngine.cs`, `ExternalJoinEngine.cs`, `ExternalWindowEngine.cs`, `ExternalSortEngine.cs`, `RowPacker.cs`, `SpillStore.cs`, `ColumnBatch.cs`, `DataModel.cs`, `ExpressionEvaluator.cs`, `RowExpressionCompiler.cs`, `SpillProjectionPruningTests.cs`, and `SpillCompressionAssessmentTests.cs`): hardened `RequiredColumnAnalyzer` (`GroupingSet`, `StarExpression`, `SubqueryExpression`/`ExistsExpression`, `APPLY`, `COUNT(*)`, and `includeWhere: false` post-`WHERE` analysis) and pruned unreferenced columns before `ExternalJoinEngine` (both left and right sides), `ExternalSortEngine`, and `ExternalWindowEngine`; replaced duplicated physical `alias.col` spill columns with `TableSchema.AddAlias` + Arrow schema metadata (`etlsql.spill.column.{i}.aliases`) restored across `ArrowSpillReader`, `ColumnBatchSchema`, and alias-aware `ExternalJoinEngine` layouts; added bounded Arrow dictionary encoding (`DictionaryType(Int32, String)` for low-cardinality text columns with `<= 1,024` distinct values, `>= 64` non-null rows, and `<= 25%` distinct ratio, with per-batch decoded string caching, plaintext buffer zeroing on disposal, and automatic `StringArray` fallback for high-cardinality columns; 100k-row evaluation: 0.26x uncompressed / 0.24x encrypted-compressed bytes and ~1.7x faster write/read); bypassed redundant single-partition disk spills for unpartitioned deep-spill windows, eliminated per-row key array allocations and redundant row copies in `ExternalWindowEngine`; same-host 500k-row profile dropped window 2,151 → 1,254 B/row (−41.7%), sort 1,495 → 1,244 B/row (−16.8%), and join 2,061 → 1,741 B/row (−15.5%).
- Cut per-row allocation in the external join, window and sort (TODO §3.1): rows are now built over schema layouts cached per input schema instead of per-row name dictionaries, in the join's combined rows, `RowPacker` build and batch rows, `from.col` qualification (shared `QualifiedRowLayout` for the multi-pass and streaming pipelines), deep-spill window results and spill sort-key stamping; window function keys are computed once per group instead of per row. Local 500k-row profile: join 5,156 → 3,482 bytes per row, window 6,257 → 3,242, sort 2,697 → 2,401.
- Proved the allocation-churn cut at 100M rows (TODO §3.1; `SP07`–`SP09`): hosted Scale Measurement 45226912017 against baseline 43504065542 (ubuntu-latest, 4096/2048 MB, identical checksums) allocated sort 593 → 154 GB, window 621 → 113 GB and join 335 → 107 GB; GC pause fell sort 177 → 112 s, window 170 → 33 s and join 337 → 185 s. Sort (1,249 → 483 s) and window (1,227 → 266 s) also ran faster; the join ran slower (896 → 1,889 s, CPU-bound) and is tracked in TODO §3.1.
- Made `etl-sql admin restore` usable for rollback and replaced the MSI clean-data script action (`MI03`, `MI04`): `admin restore --in-place` restores a backup over an existing installation (databases, content trees, key ring, merged settings) and refuses any target outside the install directory unless the host's own `appsettings.json` names the same path, so archive content cannot choose what gets deleted. `Test-MsiPortalUpgrade.ps1` now backs up with `admin backup` and rolls back with `admin restore --in-place` instead of copying files. The new `etl-sql admin purge-data` (`--confirm`, `--dry-run`, `--install-dir`) deletes installed runtime data, and the JScript `PromptCleanData`/`CleanData` uninstall custom actions are gone: uninstall never deletes data.
- Redesigned performance certification (W6, [design note](docs/releases/v0.23.0-w6-performance-gates-design.md)): `Compare-CertBaseline.ps1` now gates correctness, exact work counters (spill bytes, extents, partition passes, plan counts) and allocated MB (+5%) against hosted `ubuntu-latest` baselines captured by the new *Performance Calibration* workflow, and reports elapsed time, throughput, peak working set and GC pause without failing; a changed scale fixture now warns instead of refusing the comparison, which re-lands the Stress/Huge *Skipped* fix (`8b50435fe`). `Compare-AllocBudget.ps1` gates bytes per row at +5% and reports GC and peak memory. Local runs pass `-DeterministicReportOnly`. Elapsed time is gated once per release by the new *Paired timing* Release Evidence job (`Test-ScalePairedTiming.ps1`, `perf-ab.yml`): the candidate and the previous release tag run in A,B,B,A blocks on one runner and a scenario fails at a 10% median block ratio with 4 of 5 blocks slower. A second job, *Paired timing two releases back*, compares with the release before last at 15%, so slowdowns just under 10% cannot add up across releases. Closes TODO §1.9 (spill GC-pause gap) by policy and §2.8.
- Enforced host-wide capacity admission, child-worker memory isolation, and short-job progress under heavy spilling (`SP11` in `DefaultSystemResources.cs`, `NodeCapacityMonitor.cs`, `TrackedChildProcess.cs`, `ChildProcessTracker.cs`, `ProcessJobExecutor.cs`, `JobThrottle.cs`, `SchedulerService.cs`, `DependencyInjectionExtensions.cs`, `orchestrator-configuration.md`, `resource-governance.md`, `NodeCapacityMonitorTests.cs`, `ChildProcessIdentityTests.cs`, `JobThrottleBackoffTests.cs`, and `HostWideAdmissionWorkloadTests.cs`): preserved process/host CPU checks while adding configured spill-volume free space (`Engine:SpillRoot` / `Session:Root` / sandbox `WorkspaceRoot` against `Engine:SpillMinimumFreeDiskMB`) and aggregate worker memory reservations (`BufferManager` + unaccounted `ChildProcessTracker` worker memory) to `NodeCapacityMonitor` with hysteresis; added `DefaultSystemResources.GetMemoryLoadPercent` so per-process `GCHeapHardLimit` caps no longer inflate whole-host `MemoryLoadBytes` into false `100%` overload; bounded spawned child-worker grants (`Jobs:WorkerMemoryGrantMB` / fair share) and backed them with host `BufferManager.ReserveMemoryAsync` reservations for both one-shot and warm runners; coalesced `ChildProcessTracker.Unregister` spill-root sweeps across rapid exit bursts; added `JobWorkloadClass`, `ReservedShortJobSlots`, `HeavyJobSlotWeight`, additive `throttle_slots` columns, and priority-FIFO waiter wakeups in `JobThrottle`; and verified mixed heavy-spilling and short-job progress across both in-process (`ScriptExecutorAdapter`) and child-worker (`ProcessJobExecutor`) execution.
- Eliminated intermediate sort-merge sentinel key stripping and external hash-join build-table object churn (`SP09` in `ExternalSortEngine.cs`, `RowPacker.cs`, `ExternalJoinEngine.cs`, `OpExternalSortTests.cs`, and `OpExternalJoinTests.cs`): `ExternalSortEngine.MergeChunksToFileAsync` now keeps `_SYS_SK_*` columns intact through intermediate merge passes (`stripKeys: false`) and strips them only on the final pass; added an order-preserving 64-bit `KeyPrefix` (`ComputeKeyPrefix` covering `NULLS FIRST`/`LAST`, `ASC`/`DESC`, numbers including negative/fractional buckets, dates, case-sensitive/case-insensitive text, and `byte[]`) to resolve distinct primary keys without calling `CompareConstants`; and replaced per-row `byte[]` blobs and `List<int>` buckets in `ExternalJoinEngine.PackedBuildTable` with budget-capped `ArrayPool<byte>.Shared` slabs (`RowPacker.PackInto` / slice `Unpack`), a pooled `RowSlot[]` table (`BucketChain` head/tail chaining), and `CryptographicOperations.ZeroMemory` scrubbing before pool return on `Dispose()`.
- Stopped MSI installations and upgrades from force-killing processes (`MI02` in `src/ETL-SQL.Installer/Installer.wxs`, `scripts/build-msi.ps1`, `scripts/Test-InstallerSources.ps1`, `scripts/checks/test-installer-sources.mjs`, and `docs/releases/release-checklist.md`): removed all six `util:CloseApplication` (`TerminateProcess="1"`) entries, the `UtilExtension` XML namespace, and `-ext WixUtilExtension` from `candle.exe` / `light.exe` so Windows Installer stops services cleanly through `ServiceControl` (`Stop="both" Remove="uninstall" Wait="yes"`), and enforced both checks in `Test-InstallerSources.ps1`.
- Hardened nightly release rehearsal against release-branch pushes (`W1` in `scripts/nightly-rehearsal.mjs`, `.github/workflows/nightly-release.yml`, `.github/workflows/release.yml`, `scripts/checks/test-nightly-release.mjs`, and `scripts/checks/test-release-dry-run.mjs`): `nightly-rehearsal.mjs start` now adopts a newer release-branch tip and restarts its workflow dispatches cleanly while propagating `candidate_sha` to `wait`/`collect`/`dry-run`, `dry-run` dispatches and tracks `release.yml` even when the branch moves after `start`, and `release.yml` validates that `candidate_sha` is reachable from `origin/$GITHUB_REF_NAME` during `dry_run`.
- Scoped the v0.23.0 full script and test review (`TODO.md` §1.3 in `docs/releases/v0.23.0-script-and-test-review-plan.md` and `docs/releases/README.md`) and recorded Marketplace verification for all four v0.22.0 `Octocolee.etl-sql-vscode` target platforms plus resolution of the held v0.22.0 tooling review items (`docs/releases/v0.22.0-tooling-review.md`).
- Deleted consumed external hash-join partitions and superseded repartition files eagerly (`SP10` in `ExternalJoinEngine.cs` and `OpExternalJoinTests.cs`): deleted right build partition files as soon as `BuildJoinHashTable` closes its reader (on both primary and `SpillOnly` fallback paths), deleted left probe partition files in `JoinPartition`'s `finally` block as soon as `ProbeJoin` closes its reader, deleted superseded parent left/right partitions immediately after successful recursive repartitioning (`TryRepartitionBothSides`), discarded unused failed-split child partitions before `SpillOnly` replay when skew prevents splitting, preserved remaining `tempFiles` cleanup on cancellation or mid-probe failure, and added eager-deletion tests verifying shrinking live spill files/bytes, superseded parent removal, child orphan cleanup, and zero leftover `.tmp` chunks on cancellation or failure.
- Decided the `ETLSPL03` single-pass framed spill encryption wire format and benchmarked encrypted `CompressionLevel.Fastest` vs `Optimal` defaults (`SP03` in `framed-spill-encryption-etlspl03.md`, `decisions/README.md`, `SpillStore.cs`, and `SpillCompressionAssessmentTests.cs`): specified the 64-byte `ETLSPL03` header (`"ETLSPL03"` magic, codec, compression flag, `128 KiB` default max frame cap, 32-byte HKDF salt, 16-byte random `ChunkId`, reserved flags) and 13-byte frame headers + 16-byte `AES-256-GCM` tags binding `ChunkIdentity`, monotonic `FrameIndex`, `IS_FINAL` completion marker, and `PayloadLength` with fail-closed single-pass verification while keeping `ETLSPL02` read compatibility; added `ArrowSpill_EncryptedCompressionLevelTradeoff_ReportsFastestVsOptimal` measuring encrypted `Fastest` (`0.7247x` write wall time and `0.7334x` write CPU time vs `Optimal` on 100k compressible rows) to back `Fastest` defaults under CPU pressure.
- Replaced string-based `decimal` serialization in Arrow spills with 16-byte binary encoding (`FixedSizeBinaryType(16)` / `FixedSizeBinaryArray`) and added zero-copy `RecordBatch` buffer handoff into `ColumnBatch` (`SP08` in `SpillStore.cs`, `ColumnBatch.cs`, and `SpillDecimalRoundTripTests.cs`): updated `ArrowSpillWriter` to encode `decimal` columns (both `ColumnBatch` and `Row` paths) as contiguous 16-byte binary CLR `decimal` values via `MemoryMarshal.AsBytes` while retaining legacy `StringArray` read fallback; added `ByteCastMemoryManager<T>`, `ColumnBuffer<T>.WrapExternal`, and `Utf8ColumnBuffer.WrapExternal` in `ColumnBatch.cs` and promoted `ColumnBatch.OnFinalRelease` so `ArrowSpillReader.AsColumnBatchesAsync` wraps `Int64Array`, `DoubleArray`, `FixedSizeBinaryArray`, and `StringArray` buffers directly without element-by-element array copying and releases the underlying Arrow `RecordBatch` when the final `ColumnBatch` reference is disposed.
- Closed scale and encoding gaps in `CUSTOM ... CHART` (`GG15` in `AdvancedChartAst.cs`, `ReportParser.cs`, `AstSerializer.cs`, `AdvancedChartSemanticValidator.cs`, `ChartSpec.cs`, `PlotPlan.cs`, `AdvancedChartEnumBridge.cs`, `AdvancedChartLowerer.cs`, `CartesianPlotLayout.cs`, `PlotPlanResolver.cs`, `PlotPlanSvgRenderer.cs`, `AdvancedChartProductionTests.cs`, `AdvancedChartDiagnosticParityTests.cs`, and blessed `custom_conditions_normalized_stack` / `scatter_multi_series_inferred` SVGs): added `ENCODE` as an alias alongside `ENCODINGS`; added discrete domain-to-color mapping (`RANGE = ('Key' = '#RRGGBB', ...)` and positional `RANGE = ('#...', ...)` aligned with `ORDER`) on `NOMINAL`/`ORDINAL`/`BAND`/`POINT` `COLOR` scales; added `RANGE = (min, max)` on `SIZE` and `OPACITY` scales; added data-driven `OPACITY` channel parsing, lowering, domain resolution (`[0, 1]` default when normalized), and SVG rendering (`DatumOpacity`); added axis `TITLE`/`LABEL` inside `SCALES(...)` rendered across Cartesian, Transposed, and BoxPlot axes; explicitly rejected outer `X_AXIS`/`Y_AXIS`/`Y2_AXIS` blocks and named-visual-only `OPTIONS` (`AXIS_X`, `AXIS_Y`, `STACKED`, `LINE_WIDTH`, etc.) on `CUSTOM` visuals; fixed global `SIZE` domain scaling in `RenderPoints` and conditional opacity rendering on stacked `RECT` marks; and aligned `CartesianPlotLayout` right series-label gutter character width (`6.0`) with `PlotPlanSvgRenderer`.
- Resolved and rendered `ScaleKind.Time` (`TYPE = TEMPORAL`) as a true continuous time axis (`GG11` in `PlotPlanResolver.cs`, `CartesianPlotLayout.cs`, `PlotPlanSvgRenderer.cs`, `PlotPlanTerminalRenderer.cs`, `RepresentativeVisualConformanceHarness.cs`, `AdvancedChartProductionTests.cs`, and blessed `line_temporal_decimals` / `gantt_native_plot_plan` goldens): added unified chronological tick resolution (`TemporalTicks`, `PositionNumber`, `ResolveTimeScale`) for shared and independent faceted time scales honoring `MIN`, `MAX`, `MAJOR_TICK_COUNT`, `TICK_INTERVAL`, `TIME_UNIT` (including `QUARTER`), and `TICK_FORMAT` without populating discrete `Categories`; preserved multiple rows sharing a timestamp in `ResolveLayerData`; updated SVG Cartesian/transposed mark, axis tick, minor tick, label, and terminal Braille-canvas renderers to map temporal values proportionally with `PositionNumber` (including `POINT` marks when `TIME_UNIT` or `TICK_FORMAT` is set).
- Retired direct Orchestrator SQLite coupling across Portal Triage, `OrchestratorPollerService`, `SubscriptionsController`, `SubscriptionDeliveryStatusService`, and `SubscriptionDeliveryService`, added Orchestrator Portal-bridge endpoints for run detail, completions, subscription job sync/history, and secret management, and added federation of Portal `SHARED:` connections and `SECRET:` entries to remote Orchestrator workers (`OR04` in `JobApiEndpoints.PortalBridge.cs`, `OrchestratorProxyService.cs`, `OrchestratorGovernanceSyncService.cs`, `ConnectionsAdminController.cs`, `SecretsAdminController.cs`, `OrchestratorRemoteBridgeTests.cs`).
- Unified Studio catalog pipelines (`PIPELINE:{id}`) with Portal Orchestrator jobs (`OR02` in `JobApiEndpoints.RevisionRuns`, `OrchestratorModels`, `OrchestratorProxyService`, `OrchestratorController`, `StudioPipelineRunsController`, `orchestrator.html`, `pages/orchestrator.ts`, `orchestrator-job-table.ts`, `orchestrator-job-detail.ts`, `BrowserContractsGenerator`, `StudioPipelineProvisionTests`, and `OrchestratorJobDetailSandboxTests`): added idempotent `POST /api/scheduled-jobs/{name}/provision` manual run-slot provisioning in Orchestrator Service; added `GET /api/orchestrator/pipelines/catalog` and `POST /api/orchestrator/pipelines/{id}/provision` in Portal (creating manual-only `PIPELINE:{id}` slots without starting execution and granting `EXECUTE` to the pipeline's creator principal); rejected direct `PUT /api/orchestrator/jobs/PIPELINE:{id}` `ScriptText` mutations with `409 catalog_managed_script`; enriched Orchestrator job rows with catalog display names, folder badges, `Pipeline` kind badges, and **Open in Studio ↗** navigation; replaced inline CodeMirror `Jobs.Script` editing on `PIPELINE:{id}` in `orchestrator-job-detail.ts` with a read-only preview + **Open in Studio ↗** workflow; and added a one-click **Provision & Grant EXECUTE** panel for unprovisioned Studio pipelines.
- Connected production allocations to one memory coordinator (`SP16` in `BufferManager`, `IBufferManager`, `MemoryCoordinatorPolicy`, `DefaultSystemResources`, `ISystemResources`, `DefaultThresholds`, `Evaluator`, `ExternalJoinEngine`, `ExternalDistinctEngine`, `SelectExecutionEngine`, `LanguageMetadata`, `appsettings.json`, `DependencyInjectionExtensions`, `TuiDependencyInjectionSetup`, `Program`, `UnifiedMemoryCoordinatorTests`, and `resource-governance.md` / `engine-configuration.md` / `orchestrator-configuration.md`): consolidated `BufferManager` limits, hysteresis, and system-memory floor with `IMemoryGrantArbiter` into a single byte pool with session zombie cleanup; defined configuration precedence (`Engine:TotalMemoryGrantMB >= 0` over `Orchestration:ResourceManagement:MaxGlobalMemoryMB`, with `-1` auto taking `min(auto, MaxGlobalMemoryMB)`); wired `ExternalJoinEngine` build partitions and `ExternalDistinctEngine` into shared leases while releasing transient probe leases on `SelectExecutionEngine` handoffs to avoid double accounting or waiting while holding buffers needed for progress; replaced static capacity reporting in `DefaultSystemResources` with live host/container free headroom (`GlobalMemoryStatusEx`, Linux `/proc/meminfo` + cgroups v1/v2, and `GCHeapHardLimit` process remaining headroom) and updated default `SystemMemoryFloorMB` from `4096` to `512` (documented as a compatibility change); added system-floor recovery wakeup polling in `BufferManager.WaitWithFeedback` and cancellation checks in `ExternalJoinEngine.ProbeJoin`.
- Changed memory-governor refusals caused by low host RAM, including external `GROUP BY`, to name `SystemMemoryFloorMB`, the available RAM and the floor, instead of reading as an operator memory ceiling (`W9`).
- Applied one unified aggregate memory contract across execution paths (`SP15` in `ColumnBatchGrouping`, `ColumnarGroupedAggregatePlan`, `ColumnarCompositeGroupedAggregatePlan`, `AggregateEngine`, `ExternalAggregateEngine`, `SelectExecutionEngine`, `SelectStatementHandler`, `MemoryGovernor`, and `AggregateMemoryContractTests`): enforced both `MemoryGovernor.Ceiling` (respecting operator grants smaller than process budgets) and shared `IMemoryGrantLease` reservations across ordinary aggregation, native single/composite columnar grouping, native-to-row fallback, and grouping sets; accounted for incremental `DISTINCT`/`STRING_AGG`/`PERCENTILE_*`/`APPROX_COUNT_DISTINCT` state growth, grouping-set expansion buffers, and materialized output rows; added mid-stream/finalization native rejection fallback in `SelectStatementHandler` (disposing native plans and leases before entering the spill-capable row pipeline) and recursive repartitioning plus `MemoryGovernorPolicy` enforcement in `ExternalAggregateEngine`'s grouping-set path.
- Prevented cursor hold-and-wait across nested operator pipelines and exposed cancellation through `IBufferManager` (`SP14` in `IBufferManager`, `PipelineCursorScope`, `BufferManager`, `SelectExecutionEngine`, `SelectStatementHandler`, `ExternalSortEngine`, `ExternalWindowEngine`, `ExternalJoinEngine`, `ExternalAggregateEngine`, `ExternalDistinctEngine`, `ForeachStatementHandler`, and `PipelineCursorAdmissionTests`): exposed `CancellationToken` overloads on `IBufferManager.ReserveMemoryAsync` and `AcquireCursorAsync` and propagated caller/`_context` cancellation across every engine consumer; introduced `PipelineCursorScope` (`EnterDeferred` at query pipeline roots and reentrant per-pipeline permit sharing in `AcquireCursorAsync`) so nested sort, window-to-sort, join, aggregate, distinct, and `FOREACH` pipelines share one admitted cursor slot instead of deadlocking on capacity `1` while competing pipelines still contend in queue, cancel cleanly while queued, and restore all permits on failure.
- Bounded window peers and fallback buckets (`SP13` in `ExternalWindowEngine`, `SelectExecutionEngine`, and `WindowPeerAndBucketMemoryTests`): streamed `FIRST_VALUE` in `ProcessBucketOrderedValueReplay` without retaining peer groups; added byte-granularity admission (`MemoryGovernor.Ceiling` and `IMemoryGrantLease`) to `WindowPeerBuffer`, `PartitionStream` (`PartitionInfo.EstimatedBytes`), `SelectExecutionEngine`'s hybrid window prefix probe, and the fallback bucket loader (`LoadBucketWithAdmissionAsync`, failing closed under `MemoryGovernorPolicy.SpillOrFail` instead of unguarded `ToListAsync`); added default-running-frame `LAST_VALUE` support to `ProcessBucketDeepSpill`; and split mixed-family `WindowSignature` groups into compatible streaming passes when needed.
- Bounded Top-N and deep pagination by bytes (`SP12` in `SelectExecutionEngine`, `ExternalSortEngine`, and `TopNPaginationMemoryTests`): `TopNFromStream` accounts for retained rows, extracted sort keys, and heap overhead (`64` B/entry), reserves against both `MemoryGovernor.Ceiling` and a per-operator `IMemoryGrantLease`, transitions seamlessly to `ExternalSortEngine.SortStreamAsync` (preserving the retained heap prefix, triggering row, unread input, and positional/alias sort-key extractors) when `offset + limit` exceeds the byte budget or shared headroom, observes cancellation cleanly, and releases all reservations on spill, completion, cancellation, or error.
- Prepare v0.23.0: version sources set to 0.23.0 on `release/v0.23.0` and draft release notes
  added, so source preflight accepts the branch and installed-upgrade checks test the published
  v0.22.0 predecessor.
- Preserved `TRANSFORM` output schemas, wired `TransformStatement` into lineage and LSP/scope discovery, and extended `TRANSFORM` workflows (`TR03`, `TR04` in `TransformSchemaProjection`, `TransformStatementHandler`, `LineageAnalyzer`, `ScriptScopeService`, `ScriptMetadataDiscovery`, and `TextDocumentHandler`): preserved source `ColumnDefinition` types (`INT`, `DATE`, `VARCHAR`, `DECIMAL`) and typed computed columns on output `#temp` tables; recorded table/column lineage and `@d`/`@pii` metadata inheritance for `TRANSFORM` (and `REJECT_INTO`); populated projected columns/types in `ScriptScopeService`, `ScriptMetadataDiscovery`, and LSP document discovery; added `INTERVAL = 'HOUR' | 'DAY' | 'WEEK' | 'MONTH' | 'QUARTER' | 'YEAR'`, explicit `START_DATE`/`END_DATE`, and `GAPS_FILL = 'FORWARD'` to `FILL_DATES`; added comma-separated `VALUE_COLS` to `INTERPOLATE` and `NORMALIZE`; added `WEEK` and `QUARTER` to `PERIOD_COMPARISON`; and added `REJECT_INTO = #table` and `KEEP = 'UNIQUE_ONLY'` to `DEDUPLICATE` (with docs updated in `docs/reference/transform/`).
- Reconciled all ten database connector reference pages in `docs/reference/connectors/databases/` with their live `GetSupportedOptions()` allowlists, `TIMEOUT_SECONDS` defaults (`30` s OLTP, `1800` s / `Connectors:DataWarehouse:DefaultCommandTimeoutSeconds` for Snowflake and BigQuery), mutually exclusive option call-outs, quoted `'ENC:...'` MongoDB example, and non-inline credential patterns (`DB01`–`DB03`), backed by `DocSanityTests.DatabaseConnectorPages_OptionsTablesMatchConnectorAllowlist`.
- Resolved open items from the v0.22.0 tooling review (§1.3): updated `scripts/Compare-CertBaseline.ps1` to emit a `MISSING_NEW_SCENARIO` warning when a baseline scenario is absent from the current report, and fixed four engine SQL execution paths covered by `ToolingReviewSqlPathTests` — guarding unknown-schema identifier qualification and `LeftSingle` pre-join `WHERE` pushdown across `RIGHT`/`FULL` outer joins (`IdentifierQualifier`, `SelectExecutionEngine`), supporting `LEFT SEMI`/`LEFT ANTI` joins in `JoinEngine.PerformMergeJoin`, making `CompoundKey.CompareValues` a strict total order by type rank for 3,000+ row external merge sorts, and folding `RANGE` window peer groups before emitting running aggregates in `ExternalWindowEngine.ProcessBucketDeepSpill`.
- Reviewed the Smoke spill GC-pause investigation against retained fixed-binary runtime controls. Reopened the gap: .NET 10.0.13 and 10.0.14 both reproduce elevated pauses, so attribution to .NET 10.0.14+ is unsupported; existing baselines and bands remain unchanged.
- Aligned contributor workflows, pre-push hook routing, and dependency maintenance (`RG03` & `RG04` local repo changes): updated `CONTRIBUTING.md` (Node.js 22 prerequisite, `sync-assets.js` clean-clone build sequence, targeted test guidance), `.github/PULL_REQUEST_TEMPLATE.md` (targeted tests and browser gates), `AGENTS.md` §19, and `scripts/Test-PrePush.ps1` (skipping heavy `release-preflight.mjs` when `select-ci-lanes.mjs` returns `source-preflight` only); added Dependabot npm schedules for `/scripts/typecheck`, `/scripts/lint`, `/scripts/codemirror`, and `/scripts/vsix` in `.github/dependabot.yml` and pinned all third-party GitHub Actions in `.github/workflows/*.yml` and `.github/actions/*/action.yml` to commit SHAs.

### Fixed

- Fixed the `POSTGRES` text `COPY` write path: `bytea` values were written as the text `System.Byte[]` and now load as hex; a source or value failure partway through a load now cancels the `COPY`, so no partial rows are committed (before, the rows already sent were kept); and a server-side bad value now reports the `COPY` line and column. `DB07` binary `COPY` was measured slower than text `COPY` (104 ms vs 92 ms on 25,000 rows) and not adopted (`PostgresDataSource.cs`, `postgres.md`, `ROADMAP.md`, and `PostgresCopyRoundTripTests.cs`).
- Fixed `SHAREPOINT` file operations on names containing an apostrophe (for example `O'Brien.csv`): the path was not doubled inside the OData string literal, so download, upload, delete, move, copy and folder calls failed or addressed a different path. `TimeCreated` is now parsed culture-independently as UTC.
- Filtered `.` and `..` pseudo-directory entries from `SFTP` and `FTP` listings (`ListFilesAsync`, `REMOTE_FILE_LIST`, connection `SELECT`, and directory walks) and verified both protocols against live Testcontainers servers (`RT03` in `SftpConnector.cs`, `FtpConnector.cs`, `SftpIntegrationTests.cs`, and `FtpIntegrationTests.cs`).
- Fixed `MONGODB` `EXECUTE` pass-through (DB15a review): a field that first appeared after the first 10,000 documents was dropped from the result; results now come back as one table with every field. `$where`, `$function`, and `$accumulator` (server-side JavaScript) are refused, and SQL statements such as `DROP TABLE` sent to a `MONGODB` connection fail with a clear message instead of a JSON parse position.
- Fixed `POSTGRES` cross-source writes silently changing text: the `COPY` text loader replaced tabs and line breaks with spaces and did not escape backslashes, so `C:\new` arrived as `C:` + newline + `ew` and a literal `\N` became NULL. Values are now escaped per the COPY text format and arrive unchanged.
- `EXCEL_SHEET_LIST` and `xl_conn._sheets` fail on an unreadable workbook instead of returning no rows, so a `FOREACH` over them cannot silently ingest nothing (`XL03` review, `ExcelDataSource.ListSheetNamesAsync`).
- `EXCEL` writes that preserve other worksheets (the default) or append now fail, leaving the file unchanged, when the existing workbook cannot be read; before, the read error was logged at Debug and only the target sheet was written. A write without `SHEET` keeps the first sheet's name instead of renaming it `Sheet1` (which could also overwrite the new rows with an existing `Sheet1`), a different-case `SHEET` updates the existing sheet, and the target sheet is no longer loaded into memory unless appending. `excel.md` states that preserved sheets keep values only (`XL01` review, `ExcelTests`).
- Fixed `PlotPlanTerminalRenderer` displaying the first folded slice's value instead of the rolled-up `Other` total when `MIN_SLICE_PCT` merges small pie slices, and fixed culture-dependent SVG coordinate parsing in `LineGeometryAndPanelStylingTests` and `SankeyControlsTests` (`RV03` findings 1–4 in `PlotPlanTerminalRenderer.cs`, `PieDonutControlsTests.cs`, `LegendControlsTests.cs`, `LineGeometryAndPanelStylingTests.cs`, `SankeyControlsTests.cs`, `KeyDispatchTests.cs`, and `BookmarkLanguageFeatureTests.cs`).
- Fixed the terminal (TUI) preview calling a supported chart "not currently supported" when its query returned no plottable rows: bar, line, box plot, waterfall, scatter, heat map and the other terminal charts now show "No data available for this chart." (`TerminalRenderer`), and a box plot whose rows are all too short no longer draws an empty, untitled frame. Tests in `TerminalRendererTests` that pinned the "Unsupported" panel for empty data now assert the no-data panel.
- Fixed VS Code Connection Wizard spacing and narrow-panel layout: stacked `.etlsql-cw-body` into a single scroll container below 960px, turned `CATEGORY` into a wrapping pill bar and `CONNECTOR` into a visible bounded multi-column grid, gave `.etlsql-cw-sql-box` a non-shrinking `min-height` so SQL preview is never crushed to one line, pinned `.etlsql-cw-footer-actions` (`Cancel` / `Insert Connection`) at the modal bottom, and added scoped form/button utility defaults for VS Code webviews (`TODO 3.2` in `src/ETL-SQL.ReportRuntime/Resources/TypeScript/designer/connection-wizard.ts`, `src/ETL-SQL.ReportRuntime/Resources/Shared/designer/designer.css`, and `scripts/checks/test-connection-wizard.mjs`).
- Fixed `EXECUTE proc @var OUTPUT` on a local procedure ignoring `OUTPUT`: the caller's variable kept its old value. The parameter's final value is now written back, also after `RETURN`, for positional and named arguments; an `OUTPUT` argument that is not a variable is an error (`RV02`).
- Fixed `Connectors:Retry:MaxAttempts` and `Connectors:Retry:BaseDelaySeconds` having no effect. Both were documented and shipped in `appsettings.json`, but the database connectors always used 3 attempts and a 1-second delay. Out-of-range values fall back to those defaults (`RV02`).
- Fixed a job firing every hour after its last schedule was detached with `ALTER JOB … REMOVE SCHEDULE`. A job with no schedule now returns to running only when triggered (`RV02`).
- Fixed `SELECT *` from an empty temp table or CTE returning no columns, so an empty result lost its header and `ALTER TABLE` changes on an empty table could not be seen (`RV02`).
- Fixed `ERROR_MESSAGE()` after `RAISERROR` returning the console prefix (`[ERROR] oops`) instead of the message raised. The console line keeps the prefix (`RV02`).
- Fixed Studio practice runs on a sandboxed Orchestrator running as the pipeline's owner instead of the learner who submitted the text (`SC05` regression). Text submitted for a revision run now carries the submitter's identity, inside the job's tenant; a manual trigger still runs as the owner (`RV02`).
- Fixed report maps without `ZOOM` or `CENTER` drawing at world scale: a `US_STATES` choropleth filled about a third of its card, left of centre. The view now fits the map's geometry (or the points, when there is no geometry); `ZOOM` and `CENTER` keep their whole-world meaning. Fixed Sankey labels in the last column running off the chart; they now sit left of their nodes.
- Fixed every `US_STATES` map failing to render: one Aleutian ring in `us-states.geojson` sat at -187° longitude and the resolver rejected the whole map. A test now checks every bundled map's coordinates.
- Fixed `--var @Name=Value` on the CLI being read as a response file ("Response file not found"). The Orchestrator passes variable overrides in this form, so scheduled jobs with overrides failed too. Response files are now off for every CLI entry point.
- Fixed `DECLARE @x LIST = (SELECT col FROM ...)`: it kept only the first row, with no error, so a `FOREACH` over the list handled one item. The list now holds every row of the query, and a query with more than one column fails with a message pointing to `FOREACH @row IN (SELECT ...)`. Fixed the same pattern in the dynamic SQL and SFTP bursting recipes, which also ran local dynamic SQL as `EXEC @sql` (a procedure call) instead of `EXEC (@sql)`.
- Fixed `Collection was modified` when a `PARALLEL` branch or report visual that had logged a message (for example a spill notice) was merged back: a fork shares its parent's session, so replaying its messages appended to the list being read.
- Fixed six spill bugs that the spill lane never reached: `HAVING COUNT(*)` on an unaliased aggregate, `ORDER BY` on an aggregate or repeated expression after a spilled `GROUP BY`, `DISTINCT` or window, spilled `PIVOT` returning internal `AGG_*` columns, spilled sorts trimming spaces from text keys, `MERGE` duplicating spilled target rows, and `INSERT OR REPLACE` reporting a false unique violation on spilled rows. Spilled `LEFT JOIN` rows without a match now keep the matched-row column layout, and `LATERAL`/`APPLY` keep `alias.col` names. The spill lane now runs the SQL logic test corpus at 1-2 row thresholds (41% of queries spill; the lane fails below 35%).
- Fixed binary values (`HASHBYTES`, `VARBINARY`) in results and `#temp` tables (`DOC07`): they printed as `System.Byte[]` and a session save failed with `CLR type 'Byte[]' does not yet have a native column buffer`. Binary columns now have a native column buffer and spill as Arrow binary; CLI tables, JSON results and text casts show them as `0x…` hex, and casting `0x…` text to `VARBINARY` parses hex (base64 text still parses).
- Fixed the external join slowing down as its input grew (TODO §3.1, regression from the pooled build table in 5279fd30e): rows reach each partition's build table already routed by `ComputeHashCode(depth, key) % PartitionCount`, so with a power-of-two partition count every key in a partition shared the hash's low bits, and the table, which picked buckets by those same bits, used one bucket in `PartitionCount`. Hash chains grew with the partition count (8 at 5M rows, 128 at 100M). `PackedBuildTable` now takes the bucket from the high bits of a Fibonacci-mixed hash (`ExternalJoinEngine.cs`, `OpExternalJoinTests.cs`). Local 50M-row join, 64 partitions, same checksum and allocations: 358 → 136 s (the pre-regression build took 229 s); 20M rows: 84 → 51 s. Longest hash chain for one partition's 20,000 keys at 128 partitions: 60 → at most 16. Hosted Scale Measurement 45257772911 (100M rows, 4096/2048 MB, same settings as 45226912017 and baseline 43504065542): join elapsed 1,889 → 266 s (baseline 896 s), allocations 107 → 106 GB (baseline 335 GB), GC pause 185 → 32 s, same checksum.
- Fixed horizontal grouped bar dodging (`TRANSPOSED_CARTESIAN`) and `X_OFFSET`/`Y_OFFSET` geometry in `CUSTOM ... CHART` (`GG12` in `CartesianPlotLayout.cs`, `PlotPlanResolver.cs`, `PlotPlanSvgRenderer.cs`, `TransposedAspectOffsetTests.cs`, and blessed `custom_jitter_nudge_placement` golden): gated transposed grouped bar dodging on multiple distinct `SeriesKey` layers as well as `LayerStyle(l, "series")` (preserving overlapping ranged bullet bands), shared `CartesianPlotLayout.ResolveCartesianMetrics` between `PlotPlanResolver` and `PlotPlanSvgRenderer` so `X_OFFSET`/`Y_OFFSET` displacements match rendered `CartesianPlotArea` width/height and transposed orientation, preserved rows sharing a category in `ResolveLayerData` when `X_OFFSET`/`Y_OFFSET` is bound while looking up true category slots during SVG bar/text rendering, and disabled layer-index double-dodging when offset dodging is active.
- Fixed cross-job Dependency Chain graph projection for normalized and bundle jobs (`OR05` in `JobDependencyGraphBuilder`, `OrchestratorController`, `OrchestratorProxyService`, and `JobDependencyProjectionTests`): added `GetBundleVersionsAsync`, `GetBundleFilesAsync`, `GetBundleDependenciesAsync`, and cancellation-aware `GetScriptContentAsync` to `OrchestratorProxyService`; resolved normalized `RUN SCRIPT '<targetPath>';` / `TargetPath` scripts and `orch://` bundle entries (including unpinned latest-version lookup, relative bundle `RUN SCRIPT` closure, declared `BundleDependencyInfo` hops, cycle/depth bounds, AST table read/write extraction across CTEs and control flow, `TRIGGER JOB`, `ASSERT JOB`, and `Options` `DependsOn`/`Dependencies`/`UpstreamJobs` edges).
- Fixed analytical overlay semantics, scale domains, and fail-closed golden conformance checks (`GG01`–`GG06` in `PlotPlanResolver`, `ReportParser`, `AstSerializer`, `NamedVisualChartLowerer`, `SvgChartRenderer`, `ReportingGoldenHarness`, `NativeSvgGeometryGoldenTests`, `GrammarOfGraphicsContractTests`, and `docs/grammar.ebnf`): implemented exact least-squares `EXPONENTIAL`, `LOGARITHMIC`, and `POWER` overlays with positive-domain guards and removed the silent all-null fallback; stopped coercing `NULL` Y inputs to `0m` in `AVERAGE`, `MOVING_AVG`, `LINEAR`, and `POLYNOMIAL` (skipping missing pairs and computing deterministic window averages over `MOVING_AVG` gaps); added explicit `SERIES = '<name>'` ownership on statistical overlays and rejected ambiguous multi-series trendlines without a target series; normalized X into `[-1, 1]` inside `PolynomialRegression` with `distinctX >= degree + 1` and singularity guards; preserved unstacked `FieldChannel.Y`/`Y2` and explicit `AnnotationPoint` `COORD` coordinates in `PlotPlanResolver.ResolveScales`; failed closed in `ReportingGoldenHarness.ProduceAsync` when `manifest.Error` or `visual.Error` is non-null; retired legacy `RenderBar`/`RenderLine`/`RenderPie`/`RenderPlaceholder` `PlotPlan is null` fallbacks in `SvgChartRenderer.Render`; and backed `NativeSvgGeometryGoldenTests` and `GrammarOfGraphicsContractTests` with checked-in diffable snapshot artifacts under `tests/fixtures/reporting/goldens/`.
- Fixed `TRANSFORM` correctness and validation across all 9 algorithms (`TR01`, `TR02` in `TransformStatementHandler`):
  preserved `NULL` inputs as `NULL` outputs and excluded `NULL` from group statistics in `NORMALIZE`, `PERIOD_COMPARISON`, `SHARE_OF_TOTAL`, and `TOP_N_OTHERS`; parsed date strings and rejected `NULL` `ORDER_COL` values in `INTERPOLATE` and `ROLLING_AGGREGATE`; guarded `WINDOW_SIZE >= 1`; preserved duplicate-date rows in `FILL_DATES` and `PERIOD_COMPARISON` without unhandled `ArgumentException` and added month-end prior-period alignment; aligned `TOP_N_OTHERS` output to aggregated `(BY_GROUP, CATEGORY_COL)` grain; reconciled `docs/reference/transform/share_of_total.md` (`0.0`–`1.0` scale); enforced `SET WHAT_IF ON` before truncating/writing target tables; validated `BY_GROUP` columns and rejected unknown option keys across all 9 algorithms; enabled in-place `TRANSFORM #t USING ...` (`SourceTable ?? TargetTable`) including schema-changing `#temp` replacements and fixed stale syntax in `docs/guides/patterns/sample-guide.md`; and distinguished `DBNull.Value`/`null` from `""` in `BuildGroupKey` with stable tie ordering in `DEDUPLICATE`.
- Bounded external-window RANGE peer buffering with session spilling and cleanup on early disposal; kept Portal bundle version, entry and URI selections consistent across delayed catalog reads and rejected versions outside the service Int32 range.

### Security

- Fixed remote-file review findings (RT06, RT08, RT09): recursive `RECEIVE FILE` refuses remote names that are not plain relative paths (for example `..\..\x`, a legal Linux name that acts as separators on Windows) and anything resolving outside the target folder; remote-to-local `SYNC DIRECTORY` fails when the remote source does not exist instead of letting `DELETE_EXTRA = ON` empty the local folder; `VERIFY = ON` on S3 checks size only for SSE-KMS or customer-key objects, whose ETag is not an MD5, instead of failing a good transfer and deleting the file.
- `SNOWFLAKE` now quotes `PASSWORD`, `PRIVATE_KEY_PASSPHRASE` and `PRIVATE_KEY_FILE` in the driver connection string, so a value containing `;` or `=` stays one value instead of breaking the login or adding keys; `ROLE` (which the driver re-reads unquoted) refuses `;` and `=` (`DB10` review, `SnowflakeConnector.FormatPair`, `SnowflakeDataSource.ReplaceConnectionStringValue`, `DatabaseConnectorReviewFixTests`).
- Separated native `EXECUTABLE` tool `WORKING_DIR`, approved script assets (`SCRIPT_PATH`), and disposable per-run scratch (`ETLSQL_SCRATCH_DIR` / `TMP` / `TEMP` / `TMPDIR`): validated `WORKING_DIR` and relative `SCRIPT_PATH` containment via `ToolPathGuard`, honored `WORKING_DIR` at process launch while only ever cleaning up the generated scratch directory on success/timeout/cancellation, added single/double-quoted `ARGS` template tokenization preserving paths with spaces, and updated `create-tool.md` examples (`XT09` in `ToolCatalog.cs`, `ExecuteToolStatementHandler.cs`, `docs/reference/statements/ddl/create-tool.md`, and `ExternalToolSecurityTests.cs`).
- Hardened local directory functions (`DIRECTORY_SIZE`, `DIRECTORY_FILE_COUNT`, `FILE_LIST` / `DIRECTORY`) to skip symbolic links and directory junctions during enumeration and recursion so traversal cannot leave the authorized root; unified `FILE_LIST` onto the same runaway/depth ceilings and `TRUE`/`ON`/`1` recursive flag spellings, added Windows junction and Unix symlink tests, and documented link behavior in `docs/reference/functions/file-path/` (`RF01` in `FileFunctions.cs`, `FilePathFunctionsTests.cs`, `directory_size.md`, `directory_file_count.md`, and `file_list.md`).
- Hardened sandbox writable mounts. They are now shared with the orchestrator through its own group (setgid `2770`, `--group-add`, umask `0007`) instead of being world-writable. A Windows host, or an orchestrator running under root's group, keeps the previous `0777` and umask `0000` (`RV02`).
- Implemented single-pass framed `ETLSPL03` spill encryption (`SP04` in `AuthenticatedSpillEncryption.cs`, `SpillStore.cs`, and `SpillAuthenticationTests.cs`): replaced whole-file `AES-CBC + HMAC-SHA256` with `FramedEncryptionWriter` and single-pass `FramedEncryptionReader` using `AesGcm` over bounded `128 KiB` frames (`64`-byte `"ETLSPL03"` header + per-frame 13-byte header, 16-byte tag, `ChunkIdentity` + monotonic `FrameIndex` + `IS_FINAL` AAD binding) with fail-closed validation on non-seekable streams and legacy `ETLSPL02` read dispatch; added tests proving non-seekable single-pass streaming alongside mid-stream frame tampering, reordering/duplication, prefix truncation, aborted writers, trailing garbage, wrong session keys, renamed chunks, cross-chunk splicing, and `ETLSPL02` read compatibility.
- Finished spill and row-packing plaintext buffer hygiene beyond the `ColumnBatch` baseline (`SP02` in `RowPacker.cs`, `ExternalJoinEngine.cs`, `ExternalDistinctEngine.cs`, `SpillStore.cs`, `SpillBufferHygieneTests.cs`, and `security-configuration.md`): made `RowPacker` `IDisposable`, cleared written plaintext scratch via `CryptographicOperations.ZeroMemory` after each `Pack`, capped retained scratch stream capacity at `64 KiB` (`MaxRetainedBufferBytes`), and wiped backing memory on `Dispose()`; made `PackedBuildTable` (`ExternalJoinEngine`) and `PackedRows` (`ExternalDistinctEngine`) `IDisposable` to zero packed `byte[]` blobs on bail-out, completion, or error; switched `SpillStore.Dispose()` session key clearing to `CryptographicOperations.ZeroMemory`, closed partially initialized reader stream stacks on failure, and cleared `ArrowSpillWriter._buffer` in `finally`; added `SpillBufferHygieneTests`; and documented OS swap/pagefile encryption and crash-dump hardening (alongside managed-memory limitations) under Disk Spill Security.
- Security: the fleet view (`GET /api/fleet/nodes-sandboxes`) no longer shows tenant-bound readers each node's machine name, process id or capacity (node ids and lease owners, which embed both, become stable opaque labels), and their sandbox pool queued/active/retained counts cover only their own tenant. Free slots stay pool-wide. Administrators and `FleetReader` still see everything.
- Enforced `CatalogOnly` deployment mode and `StudioCapabilities.ScriptIngress` across Portal Orchestrator and report ingress (`OR03` in `OrchestratorController`, `OrchestratorModels`, `ReportsController`, `orchestrator.html`, `orchestrator-create-job.ts`, `orchestrator-job-detail.ts`, `pages/orchestrator.ts`, `BrowserContractsGenerator`, `StudioCapabilityAssignmentTests`, `OrchestratorCatalogOnlyAuthoringTests`, and `OrchestratorPageOwnerSandboxTests`): added `GET /api/orchestrator/authoring-mode`; blocked `GET /api/orchestrator/scripts`, `GET /api/orchestrator/scripts/content`, unreviewed inline `ScriptText` creation/edits, and raw non-bundle script job creation/updates when `Studio.Mode` is not `SourceControlled` (`404`) or the caller lacks `StudioCapabilities.ScriptIngress` (`403`), while permitting published `orch://` bundles (`BundleUri.TryParse`), `REPORT` jobs, and `PIPELINE:{id}` slots; added a **Studio Catalog Pipeline (`PIPELINE`)** target option to `#createJobModal` that provisions and optionally attaches a shared schedule without copying script text, hid the server-script picker in `CatalogOnly` / no-ingress mode, and made non-pipeline job scripts read-only in `orchestrator-job-detail.ts`; and enforced `StudioCapabilities.ScriptIngress` on `ReportsController.Publish` (`POST /api/reports`) and external `ScriptPath` updates (`PUT /api/reports/{id}`).
- Recorded runtime `SHARED:` connection dependencies with each cached report snapshot (`SC05` follow-up in `IDataContext`, `Evaluator`, `SharedConnectionExpander`, `CreateConnectionStatementHandler`, `DashboardService`, `JobApiEndpoints`, `ReportSnapshot`, `ExecutionJobService`, `PortalConnectionCatalogService`, `DesignerSnapshotService`, `ExecutionController`, `ExportController`, and SQLite/PostgreSQL migrations): `CreateConnectionStatementHandler` captures expanded catalog aliases across parameterized targets and nested `RUN SCRIPT` calls into `SharedConnectionDependencies`; `DashboardService` and Orchestrator `JobStatusResponse` surface those aliases to `ExecutionJobService`, which persists `SharedConnectionDependenciesJson` on `ReportSnapshot`; `EnsureCallerCanReadSnapshotAsync` re-checks caller `Use` permission against the recorded aliases across snapshot, export, and designer snapshot routes (allowing stale snapshots to survive source edits or deletion without bypassing grant revocations, while keeping hash+static-scan fail-closed enforcement for legacy snapshots without recorded dependencies).
- Reviewed the v0.23.0 changes: closed cached-report connection ACL bypasses through exports, changed or missing source files, dynamic connections, and procedure bodies. Snapshot viewing and export now verify the recorded source hash before checking connection access. Protected local vault and process-run directories before writing their contents. Kept transform source memory reserved through output, rejected ambiguous pivot column names before changing the target, streamed bounded date grids, enforced TAR limits on listing and pattern-excluded entries, and preserved close decimal X coordinates during polynomial fitting.
- Scoped the Orchestrator bundle store and all bundle resolution paths by tenant (`TB01`–`TB03` in `IBundleStore.cs`, `RelationalJobHistoryStore.Bundles.cs`, `BundleStoreAccessor`, `RunScriptStatementHandler`, `BundleStatementHandlers`, `ShowBundleStatementHandlers`, `EngineCatalogDataSources`, `JobApiEndpoints`, and LanguageServer/TUI/Orchestrator DI): added `ITenantBundleStore(TenantContext)` and filtered every SQLite/PostgreSQL query, publish insert, lineage write, and 5-version retention GC by `tenant_id`; scoped Engine bundle statements, catalog views (`eng.bundles`, `eng.bundle_files`, `eng.bundle_dependencies`), `RUN SCRIPT 'orch://...'` AST cache keys (failing closed without `ITenantBundleStore`), Orchestrator Service `/api/bundles` endpoints, and scheduled-job version pinning through the caller's verified tenant; and added automatic unique-job-ownership migration of legacy `'default'` bundle rows on initialization alongside explicit `GET /api/bundles/unassigned` and `POST /api/bundles/reassign` endpoints (`ReassignDefaultBundlesAsync`), verified by two-tenant SQLite, PostgreSQL Testcontainers, Engine, and API isolation tests.
- Restricted the legacy bundle list and claim endpoints (`GET /api/bundles/unassigned`, `POST /api/bundles/reassign`) to Orchestrator administrators; any job author in any tenant could list and claim every untenanted bundle. Restored strict snapshot-during-refresh assertions and fixed the job-cancellation tests for the new `TryFinish` signature.
- Enforced `SHARED:` connection ACLs on Orchestrator runs and cached Portal report snapshots (`SC05` in `SharedConnectionReferenceScan`, `LocalConnectionCatalogProvider`, `SchedulerService`, `JobApiEndpoints`, `PortalConnectionCatalogService`, and `ExecutionController`): added owner/principal/group/tenant/ACL enforcement to `LocalConnectionCatalogProvider.ResolveAsync`; bound scheduled, triggered, and resumed Orchestrator jobs in `SchedulerService` (and `/api/scheduled-jobs/{name}/trigger`) to an explicit owning `ExecutionIdentity` propagated to `IScriptExecutor` and `ISandboxScheduledJobExecutor`; added AST `SHARED:<alias>` extraction (fail-closed on parse errors or dynamic targets); and enforced caller `Use` permission checks in `ExecutionController` snapshot and manifest endpoints (`GetSnapshot`, `GetManifest`, `GetManifestAlias`, `GetSnapshotRows`, `GetSnapshotArrowRows`), auditing `SHARED_CONNECTION_SNAPSHOT_DENIED` on denial.
- Carried caller identity across process-spawned Orchestrator runs (`CI01`–`CI03` in `ProcessCallerIdentityEnvelope`, `ProcessCallerIdentityLoader`, `ProcessJobExecutor`, `EngineRunner`, `WarmJobRunner`, and `OrchestratorObjectAuthorizer`): `ProcessJobExecutor` signs an HMAC-SHA256 single-use envelope (identity, tenant, scopes, job id, script hash, nonce, short lifetime) into an ACL-protected per-run temp directory when `Orchestrator:IdentitySigningSecret` is configured (and fails closed when missing); one-shot child processes and `WarmJobRunner` verify HMAC/expiry/script/job/nonce, delete the envelope on first read, bind `ExecutionIdentity` and tenant before script execution, and enforce shared per-object tenant/scope/role/ownership/grant authorization in the child via `IOrchestratorObjectAuthorizer`.
- Security: process-spawned Orchestrator runs no longer hand the child `Orchestrator:IdentitySigningSecret`. `CI01` forwarded it (and children also inherited it when it was set as an environment variable), so a script able to read its environment could forge an identity assertion for any user and tenant. Each identity-bound run now signs its envelope with a key minted for that run only (one-shot children read it from `ETLSQL_CALLER_IDENTITY_KEY` and clear it before the script runs; warm runners get it over the stdin request), and both signing-secret variables are stripped from every child environment. Process spawning therefore carries identity, including scheduled runs of owned jobs, with no signing secret configured; the unused `Jobs:IdentitySigningSecret` option is removed.

## [0.22.0] — 2026-11-04

- Hardened shared connections (`SHARED:`) and secret resolution (`SECRET:`): Portal shared connections are deny-by-default (an entry with no group grants is usable only by an admin or its owner; other authors need a group `Use` grant, so existing ungranted connections stop resolving for them after upgrade), catalog-backed connection destinations/options cannot be overridden by script parameters or mutated via `ALTER CONNECTION` / `CREATE OR ALTER`, and `ConnectionSecretResolver` checks caller identity/ACL authorization against shared connection secrets.
- Hardened external tool catalog and execution (`XT01`–`XT06`): validated aliases and root/reparse containment across all `LocalToolCatalogProvider` operations; enforced OS ownership/ACL boundaries (`MachineAdministrator` vs `PersonalWorkstation`) and elevation checks in `ToolAdminService`; honored `SET WHAT_IF ON` in `ExecuteToolStatementHandler` before external side effects; required explicit policy/host approval on every Docker launch/reuse path (`USE DOCKER`, `DOCKER START`/`RESUME`, `EXECUTE TOOL` containers); enforced parameter role/option/interpreter guards and single-pass placeholder expansion; added container CPU/memory/PID bounds and runtime profile gating; held Windows catalog ancestors only to the rights that could replace the path (delete, re-permission, take ownership), since stock `C:\` and `C:\ProgramData` let users create folders and the full write check refused every catalog; and updated [governed-custom-tool-runner-certification.md](docs/architecture/decisions/governed-custom-tool-runner-certification.md).
- Fixed scale and concurrency defects: canceled abandoned semaphore/memory queue waits and handled grant/timeout races in `BufferManager`; included `HostCpuPercent` in `NodeCapacityMonitor.IsOverloaded`; added periodic disk-reserve checks during spill writes and replaced 10 ms polling in `SpillStore.WaitForWriteSlotAsync` with an event-driven waiter queue; failed closed on empty persistent spill keys in `SpillStore.NormalizeAesKey`; enforced `Security:RequireSpillEncryption` / `Governance:Spill:RequireEncryption` on `SET SPILL_ENCRYPTION OFF` and startup; and cleared pooled `ColumnBatch` arrays (`clearArray: true`) on disposal.
- A scalar aggregate (no `GROUP BY`) whose states are fixed-size — non-`DISTINCT` `COUNT`, `SUM`, `AVG`, `MIN`, `MAX`, variance, covariance, `APPROX_COUNT_DISTINCT` — now streams its whole input in memory instead of hash-partitioning every row to spill once the admission probe passes `JOIN_SPILL_THRESHOLD`; a 1e9-row `COUNT(*)` in the hosted HA soak wrote gigabytes of `agg_` partitions for one running count. The streaming loop checks the run's cancellation token, so a killed run stops within seconds. `DISTINCT`, `STRING_AGG` and percentiles still go external. The HA soak harness now stops any job a failed scenario left running, so one failure no longer cascades into every later scenario.
- Fixed cancellation inside `BEGIN … END`, `IF`, loops and procedure bodies: their statements were dispatched without a token and reset the run's cancellation token to none, so a killed job or a cancelled session kept running whatever was inside the block (`Evaluator.EvaluateStatement`).
- Billion-row memory flatness gates AllocProfile on a fixed 256 MB live-heap ceiling in both runs instead of the 1.25x + 32 MB ratio: its 100M peak is bimodal (82 or 165 MB across hosted runs) without growing with rows, so the ratio failed about two runs in three (`billion-row-evidence.mjs`).
- Narrowed script sealing: `SET ALLOW_PLAINTEXT_SECRETS = ON` now only keeps a literal `USE PASSWORD = '...'` in the file; connection secrets are always sealed as `ENC:...`. `SET NO_SAVE_SENSITIVE ON` writes a `<secret>` placeholder instead of encrypting, and the scrub reaches every credential encryption sealed (URL userinfo, any credential-named connection-string key, opaque connector tokens) while hosts, databases and file paths stay readable; and `SET NO_SAVE_CONNECTION ON` scrubs connection definitions as well (a superset). First-run sealing honours the session's `NO_SAVE_SENSITIVE`, `NO_SAVE_CONNECTION` and `CONNECTION_ENCRYPTION` settings and restores the defaults afterwards (`Evaluator`, `SecurityService`). VS Code save policy seals connection credentials even with `ALLOW_PLAINTEXT_SECRETS ON` (`savePolicy.ts`). Documented in the `SET` reference pages and [use.md](docs/reference/variables-parameters/use.md).
- Documented Docker image approval (`Governance:Docker:AllowedImages`, `Governance:Docker:RequirePinnedDigest`, and the enrolled `Security:AllowedDockerImages` list) in [use-docker.md](docs/reference/statements/use-docker.md#image-approval) and [engine-configuration.md](docs/administration/platform/config/engine-configuration.md); the sample gate (`Test-AllSamples.ps1`) approves exactly the two images its Docker samples start.
- Query-level `WITH` / `WITH RECURSIVE` and parenthesized queries (`query_expression = [ with_clause ] query_body`) are now accepted and executed across every query expression position: CTE bodies, derived tables/`JOIN` subqueries, scalar subqueries, `IN`/`NOT IN`, `EXISTS`/`NOT EXISTS`, and parenthesized set-operation branches (`SetOperationStatement.IsRecursive`, `AstSerializer.FormatWithClause`, `docs/grammar.ebnf`, and `EbnfConformanceTests`).
- Engine execution evaluates query-level CTEs in isolated `CteScope` frames so inner CTEs shadow outer CTEs or `#temp` tables only within their subquery, supports `SetOperationStatement` in scalar/`IN`/`EXISTS` subqueries, and keeps correlated subqueries with nested CTEs free of stale cache hits (`ExpressionEvaluator`, `SubqueryAnalyzer`).
- Linter CTE/column discovery, `QuarantineBoundaryRule`, `UnusedConnectionRule`, `LineageAnalyzer`, `ScriptDataModelService`, and `DefaultGrammar` completion recognize nested CTEs and parenthesized query expressions.

- The Orchestrator has a readiness probe, `GET /health/ready`: 200 when its job store answers a read
  within 3 s, otherwise 503. The HA Compose haproxy checks it instead of the liveness-only
  `/health`, so an Orchestrator that has lost PostgreSQL leaves rotation (HA fault
  PostgresOutageBrief). The HA soak harness now reads job history before deleting a job,
  identifies the sticky Portal node from its affinity cookie, and sizes the temp-root exhaustion
  headroom so the free-space reserve trips.

- Engine `DATE` values now use CLR `System.DateOnly` instead of `DateTime`, so
  `CAST(CAST('2024-01-08' AS DATE) AS STRING)` produces `'2024-01-08'` while `DATETIME` and
  `TIMESTAMP` continue to format as `'yyyy-MM-dd HH:mm:ss'`. Updated comparisons, `CompoundKey`
  join/group normalization and original-value retention, date arithmetic, date/string functions
  (`CURRENT_DATE`, `TO_DATE`, `DATEADD`, `DATE_TRUNC`, `TRUNC`, `EOMONTH`, `START_OF_*`, `END_OF_*`,
  `SAME_PERIOD_LAST_YEAR`, `FORMAT`), columnar buffers/plans (`ColumnBuffer<DateOnly>`), Arrow
  spill storage, `RowPacker`, composite unique keys, watermarks, reporting export, and
  database/file connectors, with unit and integration coverage in `DateOnlyEngineTests`.

- Scripts using `USE PASSWORD = '...'` or plaintext secrets now seal automatically and clear undo
  history unless `SET ALLOW_PLAINTEXT_SECRETS = ON` is active. Running a file-backed script via the
  CLI or engine rewrites literal `USE PASSWORD` to `USE PASSWORD PROMPT;` and encrypts secrets as
  `ENC:...` on disk before execution. VS Code saves apply save-time policy automatically (prompting
  when no literal `USE PASSWORD` exists) and reload via `workbench.action.files.revert` so `Ctrl+Z`
  does not restore plaintext, while `runEtlSql` respects both literal `USE PASSWORD` and
  `USE PASSWORD PROMPT;`. TUI loads keep `ENC:` sealed (no decrypt-on-load) and clear `_undo` on
  save. ETL-SQL Studio (Portal and WorkstationEditor) seals scripts via
  `SecurityService.TrySealScriptForSave`, prompts when a save password is needed, and resets the
  CodeMirror `EditorState` on save to clear undo history. Sealing never rewrites text inside a
  string literal: a `CREATE CONNECTION` or `USE PASSWORD` in dynamic SQL is left alone, where it
  used to be encrypted in place and broke the script's quoting. File-connector paths (`FLATFILE`,
  `DIRECTORY`, `PARQUET` and the other file formats) stay readable unless they carry a credential,
  and a sealed file keeps its UTF-8 byte order mark. Run a sealed script unattended with
  `ETL_SQL_MASTER_PASSWORD`; the sample gate runs every pass that way on a copy of `samples/`.

- `ENCRYPT FILE` and `DECRYPT FILE` derive default destination paths when `TO` is omitted (ROADMAP
  FO04): `ENCRYPT FILE` appends `.pgp` for `PGP_KEY` and `.enc` for `PASSWORD` or SSH `KEYFILE`,
  and `DECRYPT FILE` strips a recognized `.pgp`/`.enc` suffix (or fails on unrecognized suffixes),
  honoring `OVERWRITE` and `WHAT_IF`.

- Added file, path, and remote transfer scalar functions (ROADMAP FN01, FN02, FN03, FN07, FN08,
  FN09): `PATH_FILENAME_NO_EXT`, `PATH_CHANGE_EXTENSION`, `FILE_CREATED`, `FILE_LINE_COUNT`,
  `REMOTE_FILE_SIZE`, `REMOTE_FILE_MODIFIED`, and `REMOTE_DIRECTORY_EXISTS`, with updated
  reference pages and `LanguageMetadata` entries.

- FTP connections now read `TIMEOUT_SECONDS` (default 30s) and enforce strict FTPS TLS certificate
  validation by default, adding `CERT_FINGERPRINT` certificate pinning and explicit opt-out
  `ALLOW_UNTRUSTED_CERT` (ROADMAP RF02).

- `ENCRYPT FILE`, `DECRYPT FILE`, `COMPRESS FILE` and `DECOMPRESS FILE` take
  `WITH (DELETE_SOURCE = ON)` (ROADMAP FO03). The source file is deleted only after the output is
  written; a failed run or `SET WHAT_IF ON` keeps it. A directory source, or a destination that is
  the source itself, is refused before anything runs. The default stays `OFF`.

- PGP files can be signed and their signatures checked (ROADMAP FO11).
  `ENCRYPT FILE ... PGP_KEY 'partner_public.asc' SIGNING_KEY 'our_private.asc' [SIGNING_PASSWORD x]`
  encrypts and signs in one pass. `DECRYPT FILE ... PGP_KEY 'our_private.asc' [PASSWORD x]
  VERIFY_KEY 'partner_public.asc'` fails and writes nothing when the file is unsigned, signed by
  another key, or changed after signing. A PGP file that fails its integrity check, signed or not,
  no longer leaves the decrypted plaintext behind, and a failed signing leaves no partial output.

- Formatting a script no longer breaks file and directory statements. The formatter wrote
  `PASSWORD`, `KEYFILE` and `PGP_KEY` inside `WITH (...)`, which the parser now rejects, dropped
  `AT connection` and `IF EXISTS` (so a remote delete became a local one), wrote `ON`/`OFF` as
  `True`/`False`, and put `CONVERT FILE ENCODING`'s encodings outside `WITH`. The round-trip
  test now covers these statements and checks that the output parses without diagnostics.

- `DECRYPT FILE` failures name the cause (ROADMAP FO06). A wrong SSH key reported
  `Unknown error (0xc100000d)`; it now says the private key does not match. A wrong password says
  the password is wrong or the file was changed, and a file that was never encrypted (or used
  another method) says so instead of `Unsupported encrypted file format`. A failed PGP decrypt no
  longer leaves a partial output file: it decrypts to a temporary file and moves it into place
  only on success. Messages never include passwords or key contents.

- `FILE_EXISTS` and `DIRECTORY_EXISTS` give the same result on every host (ROADMAP FN10). Two
  versions were registered and the last one won: the CLI and language server returned `1`/`0` and
  `NULL` for a `NULL` path, while the Orchestrator and TUI returned `TRUE`/`FALSE` and `FALSE`. All
  hosts now return `1`/`0` and `NULL` for `NULL`, and the reference pages say `NULL` (they said `0`).
  A test fails if any function name is registered twice. **Behaviour change** for Orchestrator jobs
  and the TUI only.

- Renaming or moving a file on an FTP or SFTP connection no longer loses the destination (ROADMAP
  RF10). Both deleted an existing destination before renaming, so a mistyped source path or a
  refused rename destroyed it. The source is now checked first, an existing destination is moved
  aside and put back if the rename fails, and `OVERWRITE = OFF` fails before anything changes
  instead of depending on the server.

- File and directory statements reject an option they would ignore (ROADMAP FO02). Every
  `WITH (...)` on `COPY`, `MOVE`, `RENAME`, `DELETE`, `COMPRESS`, `DECOMPRESS`, `ENCRYPT`, `DECRYPT`
  (file and directory), `CREATE DIRECTORY`, `DELETE DIRECTORY_CONTENTS`, `SEND FILE`, `RECEIVE FILE`,
  `CONVERT FILE ENCODING`, `SPLIT FILE`, `MERGE FILES` and `SYNC DIRECTORY` used to parse any key and
  drop the ones it did not know, so `ENCRYPT FILE ... WITH (DELETE_SOURCE = ON)` left the plaintext
  on disk and `COMPRESS FILE ... WITH (FORMAT = 'GZIP')` still wrote ZIP. An unknown key is now a
  syntax error naming the accepted keys. `DATE_SUFFIX` and `SUFFIX_SEPARATOR` are accepted only on
  `COPY`, `MOVE` and `RENAME`, where they work. `PASSWORD`, `KEYFILE` and `PGP_KEY` are errors on
  anything but `ENCRYPT`/`DECRYPT`; `KEYFILE` with `PGP_KEY`, or `PASSWORD` with a key on
  `ENCRYPT FILE`, is an error instead of silently using one; directories reject `KEYFILE` and
  `PGP_KEY`, which they ignored in favour of a password; and `RECURSIVE` is accepted only on
  `DELETE DIRECTORY_CONTENTS`. **Behaviour change.**
- The ENCRYPT / DECRYPT FILE page is rewritten to the real syntax (ROADMAP FO01): the clause form,
  `KEYFILE` as an SSH RSA key and `PGP_KEY` as the PGP key (the page had them reversed), no
  `ALGORITHM` or `DELETE_SOURCE`, the directory forms, and a vendor-drop example that deletes the
  plaintext with `DELETE FILE`. Every example was run. Related pages: `COMPRESS` writes ZIP only and
  has no `FORMAT` or `RECURSE`; `OVERWRITE` defaults to `ON` for file statements, `SEND FILE` and
  `RECEIVE FILE` (four pages said `OFF`); and `CREATE SSH_KEY_PAIR` and `CREATE PGP_KEY_PAIR` write
  `id_rsa`/`id_rsa.pub` and `public.asc`/`private.asc` into a folder, not `<path>` and `<path>.pub`.
- `ENCRYPT`/`DECRYPT FILE` and `DIRECTORY` no longer fall back to the master password when no
  `PASSWORD` is given (ROADMAP FO09). The master password protects connection strings and secrets in
  a script; a file passphrase has to be shared with whoever decrypts the file, so the statement now
  requires its own `PASSWORD`, `KEYFILE` or `PGP_KEY`. On the CLI the fallback never had a value; in
  the TUI it silently encrypted files with the editor's master password. **Behaviour change.**
- `.pub` and `.pem` key files are on the default file-type list (ROADMAP FO10), so a key pair from
  `CREATE SSH_KEY_PAIR` works with `ENCRYPT FILE ... KEYFILE` without `SET ALLOW_FILE_TYPE_ACCESS`.

- FTP: an unrecognized `USE_SSL` or `PASSIVE` value is an error and the connection does not open
  (ROADMAP RF01). `USE_SSL` read every value but `EXPLICIT`, `ON` and `IMPLICIT` as no encryption,
  and the FTP page told users to set `USE_SSL=TRUE`, so a quoted `'TRUE'` (and `YES` or `1`) sent the
  password in clear text. `TRUE`, `YES` and `1` now mean `EXPLICIT`, as `ON` did. The page documents
  `USE_SSL` and `PASSIVE` as the connector reads them and drops the `FTPS` alias and `USE_PASSIVE`
  option, which never existed. **Behaviour change; security.**

- **Generate Script from Spec** in the VS Code extension now uses only a chat model from an
  installed VS Code chat extension (such as GitHub Copilot), which handles sign-in. The direct
  Gemini, OpenAI, Anthropic, OpenRouter and custom-endpoint providers are removed, with the
  `etlsql.ai.provider`, `etlsql.ai.apiKey` and `etlsql.ai.endpoint` settings. The API key was plain
  text in `settings.json`, which Settings Sync copies to every machine, and a workspace could
  redirect the endpoint and receive the key. If you set `etlsql.ai.apiKey`, delete it from your
  settings and rotate the key. The command takes text specs (`.csv`, `.tsv`, `.json`, `.xml`,
  `.txt`, `.md`); for a PDF, Excel or Word spec use the manual `extract-spec` → AI assistant →
  `gen-script` path. **Breaking change; security.**
- Check the machine before the `integration`, `perf` and `benchmarks` lanes of `test-lane.ps1`
  (release reliability W7). A lane on a machine without Docker, the ODBC driver, Node.js 22,
  enough free memory or (for timing) an idle processor stops in seconds and says why. CI skips
  the check; `-SkipEnvironmentCheck` skips it locally. The Timing check no longer ends without a
  reason when Windows' processor counter fails ("negative denominator", 3 in 8 reads): it retries,
  then reports the load as unknown.
- Run the spill lane in CI (release reliability W7): the **Spill Certification** jobs rerun the
  engine and SLT corpus with spill thresholds of a few rows, in three shard groups, on every push
  that selects the engine lanes (not on pull requests). It ran only on the owner's workstation and
  was advisory; it now gates and is release evidence. `test-lane -Lane spill` takes
  `-EngineShardGroup`/`-EngineShardGroupCount`; the SLT corpus runs in group 1.
- Fail on a misspelt column of an empty outer-join side in the last three cases that read it as
  `NULL`: a `PIVOT` whose values are variables (they are evaluated, as the pivot does), a
  `MATCH_RECOGNIZE` (its columns follow from the clause), and a table function served by a
  database connection (`db.fn(...)`). The side's names also answer to the alias of its `PIVOT` or
  `MATCH_RECOGNIZE` (`AS p`). Database reads with no rows now keep their column names, and a
  table operator over no rows names its columns, so a DuckDB `PIVOT` over an empty table returns
  its grouping columns. **Behaviour change.**
- Fix the SLT runner's memory check for parallel files. Every runner shared one `Process` object,
  and one runner's `Refresh()` cleared it while another read it, so a file run 4-way parallel
  failed with a `NullReferenceException` or "Process has exited". The engine was not involved.
- Scope a CTE to its statement. Its result stayed registered until the script ended, so a later
  statement could read it by name, and a CTE named like an existing `#temp` table replaced and
  disposed that table. The name now means what it meant before once the statement ends, also
  when the statement fails. **Behaviour change.**
- Expand `OUTPUT INSERTED.*` and `OUTPUT DELETED.*` on `INSERT`, `UPDATE`, `DELETE` and `MERGE`
  to every column of that row. Both failed with `Unknown column 'DELETED.*'`. A side the
  statement has no row for (`DELETED` on an insert) reads `NULL` in every column.
- Require a unit in `USING SAMPLE`, and fail on a percentage above 100. `USING SAMPLE 10` read
  as 10 percent, and `USING SAMPLE 150 PERCENT` returned every row with no error.
  **Behaviour change.**
- Fail a `MATCH_RECOGNIZE` whose `DEFINE` names a variable `PATTERN` does not use. The
  definition was ignored, so a misspelt variable left the real one undefined, and it matched
  every row. **Behaviour change.**
- Fail on a misspelt `OUTPUT` column before `INSERT`, `UPDATE`, `DELETE` or `MERGE` changes any
  row. The clause was evaluated after the change, so `DELETE ... OUTPUT DELETED.nmae` failed
  with the rows already deleted.
- Run the CTEs of `WITH ... INSERT`, `UPDATE`, `DELETE` and `MERGE`. They were parsed and never
  registered, so the statement failed with `Unknown source` on its own CTE.
- Reject `COUNT(DISTINCT *)` and `DISTINCT *` in any function. It was accepted and the
  `DISTINCT` ignored. **Behaviour change.**
- Add SLT coverage: `IS [NOT] DISTINCT FROM`, named `WINDOW` clauses, `OUTPUT` on DML, `WITH`
  on `INSERT`/`UPDATE`/`DELETE`/`MERGE`, `statement error` cases for `USING SAMPLE`,
  `GROUP BY ALL` and `MATCH_RECOGNIZE`, and regression queries for this release's `NULL` and
  fail-closed fixes. The standard-SQL queries of `slt_lang_aggfunc.test` (SQLite-only, halts on
  other engines) now run as `aggregate_distinct.test`. `select5.test` has no `halt`; all 732
  queries run. The `index/` corpus was probed: 189 of 213 files pass (see
  `docs/architecture/standards/slt-coverage.md`).

- Keep the tables a script creates on a `MOCKDB` connection. `CREATE TABLE demo.t (...)` was
  ignored and inserts into it were dropped, so `SELECT * FROM demo.t` silently returned the
  seeded `Users` table. A created table now holds its declared columns and inserted rows until it
  is dropped; the seeded tables still ignore writes.
- Make the SQL fuzzer test what it claims. Its table lived on `MOCKDB`, so every query read
  `Users`: about 1,100 of 2,000 iterations failed and the NoREC differential check compared no
  query. The generator now builds `JOIN`s, `IN`/`EXISTS`/scalar/derived subqueries, CTEs,
  `UNION`/`INTERSECT`/`EXCEPT`/`MINUS`, `DISTINCT`, `TOP`, `LIMIT ... OFFSET`,
  `OFFSET ... FETCH`, `QUALIFY`, `GROUPING SETS` and `ROLLUP`, and no longer emits the retired
  `SHOW VARIABLES`/`SHOW CONNECTIONS`. These template queries are valid by construction, so any
  engine rejection of one, or the parser rejecting one, fails the run without
  `ETLSQL_FUZZ_STRICT_EXEC`. A NoREC rewrite that fails when its original query ran now fails the
  run (it was counted and dropped), NoREC covers joins, and a statement the parser accepts but
  the grammar state tree rejects is a failure. Five seeds of 2,000 iterations: no finding, and
  NoREC compared 243 to 279 queries per seed.

- Accept `||`, `??` and `<<`/`>>` in the right operand of `LIKE`, `ESCAPE`, `BETWEEN`, a bare
  `IN` and `IS DISTINCT FROM`, as `=` already did. `name LIKE '%' || @q || '%'` and
  `x BETWEEN @lo ?? 0 AND @hi` failed to parse. `NOT EXISTS (...) = FALSE` now parses as
  `NOT (EXISTS (...) = FALSE)`; it failed to parse.
- Align `docs/grammar.ebnf` with the parser: `ALTER TABLE ... DROP [COLUMN]` and
  `RENAME [COLUMN] ... TO ...` are added; a bare `APPLY`, `JSON_TABLE` as an expression,
  `MATCH_RECOGNIZE MEASURES *` and any option but `ICON`, `LABEL` or `BADGE` on a navigation page
  are removed, because the parser never accepted them. A `GROUP BY` or `ORDER BY` list that
  ends in a comma may now be followed by `USING SAMPLE`, `MINUS` or `ON FAILURE`, as the grammar
  says.
- Return `NULL` from scalar functions given a `NULL` argument: `REPLACE`, `SUBSTRING`, `LEFT`,
  `RIGHT`, `CHARINDEX`, `INSTR`, `STUFF`, `STR`, `QUOTENAME`, `TRANSLATE`, `PATINDEX`,
  `STRING_ESCAPE`, `LOG`, `LOG10`, `ATAN2`, `ROUND`, `DATETIMEFROMPARTS`, `TIMEFROMPARTS`,
  `EOMONTH`, `DATEPART`, `DATEDIFF`, `HASHBYTES`, `SIMILARITY`, `LEVENSHTEIN`, `POSITION` and
  `AT TIME ZONE`. They answered with an empty string, 0, 1, the first argument or an exception:
  `CHARINDEX(NULL, 'abc')` was 1, `REPLACE('abc', 'b', NULL)` was `'ac'` and
  `SIMILARITY(NULL, NULL)` was a 100% match. **Behaviour change.**
- Skip `NULL` in `STRING_AGG` and `LIST_AGG`, and return `NULL` when a group has no value to
  join. A `NULL` joined as an empty string (`'a,,b'`) and an empty group gave `''`.
  **Behaviour change.**
- Read the window frame in `FIRST_VALUE` and `LAST_VALUE`. Both read the whole partition, so
  `LAST_VALUE(x) OVER (ORDER BY d ROWS BETWEEN CURRENT ROW AND 1 FOLLOWING)` gave the partition's
  last row on every row.
- Fail arithmetic on text that is not a number and on a result that does not fit. `'abc' - 5`,
  `'abc' * 5`, a date plus text and a product too large for `decimal` or `double` all gave `NULL`,
  so a bad value read as missing data. This covers `-`, `*`, `/`, `%`, `<<` and `>>`; `+` on text
  still concatenates, and `NaN` or infinity as an operand still carries through.
  **Behaviour change.**
- Fail `EXTRACT` on a field it does not know or a value that is not a date. Both gave `NULL`.
  **Behaviour change.**
- Compare timestamps at full precision in `=`. Equality dropped the fraction of a second while
  `<` and `>` kept it, so two times in one second were both equal and ordered.
  **Behaviour change.**
- Treat a database `NULL` as `NULL` in arithmetic, `CAST` and aggregates. `5 + NULL` gave `'5'`,
  `CAST(NULL AS VARCHAR)` gave `''`, `COUNT(col)` counted the row and `MIN`/`MAX` failed when the
  `NULL` came from a source as `DBNull`. `SUM` and `AVG` over a value that is not a number now fail
  in test mode too, where they counted it as 0.
- Fail on a name nothing defines. A misspelt column read as `NULL` on every row, and a bare name
  with no row in scope read as its own text (`SELECT bogus` gave `'bogus'`), so the script
  succeeded with wrong data. The error names the column and lists the columns in scope. A row
  with no match in an outer join carries the other side's columns as `NULL`, so a real column
  still reads `NULL` there and a misspelt one fails, as it does on a row read back from a spill
  file. An undeclared `@variable` fails too, including one bound into a query pushed down to a
  database, where it was sent as `NULL`. **Behaviour change.**
- Fail on a misspelt column of an outer join side that returned no rows. Such a side had no
  row to take its column names from, so any name read `NULL`. The names now come from the table
  function's result, the `PIVOT` or `UNPIVOT` list, the tables behind `SELECT *` or `t.*`, the
  first query of a `UNION`, or the header or catalog of an empty file or database table on the
  left. **Behaviour change.**
- Report a visual whose source fails on the report as well as on the visual. The visual showed
  its error, but the report build had no error and no message. The report now carries
  `One or more visuals failed to build.` and a message that names the visual. The other
  visuals still render.
- Fail on reading a temp table or dataset that nothing created. `SELECT * FROM #mistyped`
  created an empty table and returned no rows, so a misspelt table name succeeded. A read, a
  join, `TRUNCATE TABLE` and `ALTER TABLE` now fail with `Unknown source`; `SELECT ... INTO`,
  `INSERT INTO` and the other write targets still create the table. **Behaviour change.**
- Load the table named by `EXEC (@sql) INTO #t` when no connection is given. The local form
  ignored `INTO`: it printed the result and left the table missing, which the empty table a read
  used to create had hidden. It now fails when the SQL returns no result set.
- Fail `DROP INDEX` and `REINDEX` on an index that does not exist. An in-memory table kept its
  indexes by column and not by name, so both statements succeeded on any name. The engine now
  records each index name, fails with `Unknown index`, and drops a table's indexes with the
  table. `DROP INDEX IF EXISTS` still succeeds. **Behaviour change.**
- Return each left row at most once from a `SEMI JOIN` or `ANTI JOIN` that spills to disk. The
  spilled join ran a `SEMI JOIN` and an `ANTI JOIN` as an `INNER JOIN`, and the `LEFT` forms as a
  `LEFT JOIN`, so the result held joined rows, one per match. Removed the buffered join path that
  nothing called; the `NULL` key, `ON` clause and `WHERE` pushdown defects recorded against it do
  not occur in the streaming join, and tests now pin that.
- Compare numbers of different types in `GREATEST` and `LEAST`. `GREATEST(CAST(1 AS FLOAT), 2)`
  failed with `Object must be of type Decimal`; both functions now order values the way
  `ORDER BY` does.
- Return `NULL` from `GENERATE_SERIES` when a bound or the step is `NULL`, and fail on a step of
  0. A `NULL` bound read as 0, and a zero step returned 1,000,001 copies of the start value.
  **Behaviour change.**
- Return `NULL` from `CHARACTER_LENGTH`, `OCTET_LENGTH`, `SUBSTRING`, `OVERLAY` and `TRIM` for a
  database `NULL` argument, which read as the text of an empty value. A `NULL` length in
  `OVERLAY ... FOR` and `NULL` trim characters in `TRIM` now give `NULL` too; they were ignored.
  **Behaviour change.**
- Order values by kind before value: numbers, then dates, then other text. A number compared
  with text that is not a number fell back to comparing their text, which gave no consistent
  order: `9 < 10`, `10 < '5x'` and `'5x' < 9` all held. `ORDER BY`, `MIN`, `MAX` and the
  comparison operators now put `'5x'` and `'#1'` after every number. **Behaviour change.**
- Return a grouped text column as text. `GROUP BY` compares `'123'` and `123` as one value, and
  the query returned the compared value: text `'123'` came back as a number, `'2026-01-05'` as a
  date, and `'abc '` without its trailing space. A group now returns the first value it saw.
  **Behaviour change.**
- Let `HAVING` name a `SELECT` alias of a grouping expression, and a grouping expression that is
  a function call. `SELECT UPPER(region) AS r ... GROUP BY UPPER(region) HAVING r = 'EAST'`
  returned no rows, and `HAVING UPPER(region) = 'EAST'` failed on `region`.
- Read a text column of a spilled temp table back as text. Once a temp table passed
  `TempTableSpillThresholdRows`, or memory ran short, the rows read from disk went through a
  number parse and a date parse: `'00123'` came back as the number 123 and `'2026-01-05'` as a
  date. A table under the threshold was not affected, so a script gave different values at
  scale. **Behaviour change.**
- Sort `NULL` last for `ORDER BY ... DESC` on a columnar temp table. The columnar sort put
  `NULL` first for both directions; the row sort puts it first for `ASC` and last for `DESC`.
  The two now agree. **Behaviour change.**
- Keep `PIVOT` rows apart when their grouping values differ. The group key was the values
  joined with `|`, so `('x|y', 'z')` and `('x', 'y|z')` shared one output row, and `NULL` shared
  a row with the text `'NULL'`.
- Count the rows of a `NULL` pivot value in a dynamic `PIVOT ... ON`. The `NULL` column was
  filtered with `= NULL`, which matches nothing, so it was always empty.
- Read `[q1]` or a bare `q1` in the `IN` list of a `PIVOT` that spills. The spilled path read
  the name as a column and failed with `Unknown column 'q1'`.
- Leave `NULL` cells out of `UNPIVOT`, as the reference says. Every cell produced a row.
  **Behaviour change.**
- Make `LAST_VALUE` read the default frame. With `ORDER BY` and no frame clause the frame is
  `RANGE BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW`, so `LAST_VALUE` is the value of the
  current row's last peer. It returned the last value of the whole partition. To get that,
  write `ROWS BETWEEN UNBOUNDED PRECEDING AND UNBOUNDED FOLLOWING`. **Behaviour change.**
- Give a `RANGE` frame with an offset the right rows when the `ORDER BY` key is `NULL`. The
  frame of such a row was the whole partition; it is now the rows that share the `NULL`. An
  `UNBOUNDED PRECEDING` or `UNBOUNDED FOLLOWING` end now includes the `NULL` rows on that side,
  which it left out. **Behaviour change.**
- Add `NULLS FIRST` and `NULLS LAST` to `ORDER BY`, after `ASC` or `DESC`:
  `ORDER BY amount DESC NULLS LAST`. It works in a query, in a window `ORDER BY` and in
  `WITHIN GROUP (ORDER BY ...)`. Without it `NULL` still sorts lowest: first for `ASC` and last
  for `DESC`. PostgreSQL and Oracle are sent the placement; for another source the engine sorts.
- Read a bracketed or bare value in a `PIVOT ... IN` list by its name. `FOR id IN ([1], [2])` read
  each value as `NULL`, so the pivoted columns held nothing.
- Fail an `UPDATE` that sets a column the table does not have. The misspelt column was added to
  the updated rows and the statement succeeded. The error names the column and lists the columns
  that exist. **Behaviour change.**
- Fail `IN (SELECT a, b ...)`. `IN` compares against the first column, so the others were
  ignored without a word. A subquery used with `IN` must return one column.
- Make the SQL logic corpus count its `statement error` records. The runner raised "expected
  failure" inside the block that ignored every error of such a record, so all 29 passed whatever
  the engine did; turning them on found the two defects above. The runner also fails text in a
  numeric result column instead of reading it as 0, and offers every statement handler the engine
  ships instead of a hand-kept 26 of 67.
- Record what each row did in `MERGE ... OUTPUT $action`. The lexer dropped the `$`, so the
  reference read an unknown column named `action` and every audit row recorded `NULL` instead of
  `INSERT`, `UPDATE` or `DELETE`. The self-checking scripts in `tests/Integration`, which would
  have caught it, now run with the engine tests.
- Fail a `SELECT` that names an unknown column when every table it reads is a temp table with
  known columns. A misspelt column used to return `NULL` on every row and the script succeeded.
  The error names the column and lists the columns that exist. Other sources (files, connections,
  subqueries, CTEs) still read an unknown name as `NULL`; v0.23.0 makes that fail too.
- Sort grouped results by a grouping key that the `SELECT` list does not return, as in
  `SELECT COUNT(*) FROM t GROUP BY g ORDER BY g`. The key was missing from the aggregated rows,
  so the groups came back in arrival order.
- Keep number-like codes apart in `GROUP BY`, `DISTINCT`, set operations and join keys. Any
  string that parsed as a number keyed as that number, so `'00123'`, `'0123'` and `'123'` became
  one group returned as `123`, and `'1,000'` matched `1000`. Only plain number text such as
  `'123'` or `'-4.5'` still keys as a number, so text `'1'` still joins to `1`.
- Stop the script when a `GO` batch fails. The error was logged and the next batch ran, so the
  run ended with exit code 0. Use `TRY…CATCH` inside a batch to carry on after an error.
  **Behaviour change.**
- Remove the Packaged Bundle target from the Portal's New Job dialog. It saved the job as
  `bundle://<name>/latest`, which the Orchestrator cannot resolve, so every job created that way
  failed when it ran. Create bundle jobs with an `orch://<bundle>[@<version>]/<entry>.etlsql`
  path from a script, the CLI or the API; the dialog will offer bundles again in v0.23.0.
- Return the same text on every host from string casts, `TO_STR`, `FOR JSON` and `FOR XML`.
  Casting a date to a string followed the server's locale (`1/8/2024 12:00:00 AM` on Windows
  en-US, `01/08/2024 00:00:00` on Linux) and the documents used the platform newline, so the SQL
  logic corpus failed on its first Linux run. Dates now cast to ISO `yyyy-MM-dd HH:mm:ss`, numbers
  to invariant digits, and both documents use LF. See
  [BREAKING_CHANGES.md](BREAKING_CHANGES.md).
- Return the same text on every host from concatenation, string functions, casing, `DATENAME`
  and report cells. `'Run ' || @d` gave the locale's date text, `UPPER('i')` gave `İ` on a Turkish
  server, and chart labels read `1/1/2026 12:00:00 AM`. They now use the `CAST ... AS STRING` text,
  invariant casing and English names, and `INITCAP` capitalizes after an apostrophe (`O'Neil`);
  reports carry ISO dates and drop a midnight time. Text read as a date means the same date on
  every host and every path: ISO first, then slash dates month first as in SQL Server and
  PostgreSQL (`CAST` read them day first). `SET DATEFORMAT DMY` and `Engine:DateFormat` switch to
  day first. `FLATFILE` writes the same text on every host (a German host
  wrote `"1,5"`) unless `CULTURE` or `DATE_FORMAT` is set. See
  [BREAKING_CHANGES.md](BREAKING_CHANGES.md).
- Run the checks that only the owner's workstation ran (EBNF, SQL logic corpus, 10M-row spill and
  Smoke/Standard scale) in a hosted Engine Certification CI job, and drop the workstation run from
  the release. A retried test now logs at the first run's verbosity; the SQL logic retry printed
  428,000 lines until its step deadline killed it.

- Stop the MSI from shutting down other software that has ETL-SQL files open. Windows Restart
  Manager shut down the hosted runner's own `provjobd`, which reads newly installed files for about
  a minute, and the MSI certification lost its runner. The MSI now authors
  `MSIRESTARTMANAGERCONTROL=Disable`: a quick uninstall lost 0 of 6 runners with it and 4 of 6
  without. `DisableShutdown`, tried on 2026-11-01, still shut applications down in silent mode.
  The source preflight rejects missing, weakened or duplicate authoring. Fresh-install MSI
  certification then passed 6 nightly runs in a row (2026-11-09 to 2026-11-14).
- Run the Shared SaaS metering and backup-recovery certification tests in the project that holds
  them. Those phases ran their filters against the Portal tests, so the release receipt check
  failed. A contract test now requires every phase filter to name tests in its own project.
  Production-canary bundles are ignored by Git, so a run no longer trips its own source-drift check.
- Accept real deployment and recovery evidence in the operator submission. The validator required
  scenario files named after their ID, but certification records the names its tests write; it
  also required the CLI version log to be one line, but the CLI prints its security-policy lines
  first. The canary plan is pinned to LF so its recorded hash matches on every checkout.
- Promote certified Windows and macOS packages whose launch log carries the CLI's start-up lines.
- Run the Windows workstation check with its absolute evidence path instead of nesting it under the repository.
- Keep a log for every pre-release phase, including a clean format check that prints nothing.
  Release selection required the log to hold only the version, so it would have refused every
  real native package after tagging. It now requires the exact candidate version as one line.
- Monitor MSI certification from an independent Linux runner. Retain its progress report before
  cancelling a run whose active test stops delivering checkpoints for five minutes. Successful
  jobs and installer artifacts remain available for failed-job-only recovery. Recheck the attempt
  before cancellation; monitoring failures cannot certify packages or trigger a rebuild.

- Skip ReadyToRun precompilation for hosted PR native packages while retaining self-contained
  bundles, installed-package checks, CLI launches and VSIX webview acceptance. Local, nightly
  and full release publishing keep ReadyToRun enabled. Payload manifests bind the selected
  setting, and publication rejects PR, missing or untyped optimization evidence.

- Retry a failed native-package evidence upload on the same runner using its completed files.
  A successful upload is never replaced. The complete artifact retains diagnostics if their
  separate upload fails; exhausted or missing uploads still fail certification. Store the
  already-compressed packages without another compression pass during artifact upload.

- Wait for consumer-check discovery output to finish before exiting. A busy output pipe could
  otherwise truncate the test list and falsely fail source preflight. Regression checks delay
  output for both full and preflight-excluded discovery without changing test membership.

- Restore every native host's dependencies for the selected platform before publishing any
  host. Publishing then uses those restored inputs without another restore. A dependency
  failure in a later host now stops before compiling earlier hosts; verified Windows payload
  consumers continue to package the retained bytes without restoring or publishing again.

- Route MSI XML authoring and its source-validation changes to source preflight and installed
  MSI certification. Unrelated native package builds and engine suites skip in ordinary PR checks.
  Local MSI-only pre-push stops after source checks; full release certification still selects
  every lane and all four native platforms.

- Poll the installer process in bounded intervals during quiet MSI certification, using the
  existing deadline, ordinary logging and installer arguments. Retained quiet-runtime checks
  pass fresh install/uninstall, upgrade, rollback and cleanup. The Restart Manager authoring
  experiment is removed after a control passed without its override.

- Publish Windows host binaries once for hosted MSI and ZIP/VSIX packaging. Consumers verify
  the retained payload inventory and hashes and reuse its original successful build attempt.
  MSI and native packaging keep separate acceptance checks; release publication requires their
  certified packages to identify the same payload. Failed consumers have no rebuild fallback.

- Prepare the VS Code acceptance host before native publishing. Later webview checks verify
  its local receipt and executable hash and use that executable without resolving another
  download. A network failure now stops before the long native build. Webview assertions and
  the combined download/test time budget are preserved.

- Capture effective protected secrets when preparing the previous Portal installation for MSI
  upgrade certification. Consume its existing bootstrap file before checking that the upgrade
  creates none. Legacy shared-settings predecessors remain covered, and inconsistent service
  settings fail before upgrade. This corrects test setup for the 0.21.0 predecessor.
  A guarded diagnostic selection can exercise upgrade/rollback against retained installers
  separately from fresh-install failures; ordinary certification always includes both scenarios.

- Prepare v0.22.0 version sources and draft release notes before testing its installed upgrade
  path. Source preflight checks release-branch version families before expensive builds, including
  the PR's target branch. Final release dates and certification remain separate gates.

- Retain bounded Windows Installer action names, numeric exit codes and independent supervisor
  heartbeats in development-only MSI diagnostics. Flush diagnostic installer logs and preserve
  the existing certification deadlines, result codes and ordinary installer behavior.
  A retained-input Portal diagnostic passes without rebuilding; earlier runner stalls remain
  unexplained. Three independent browser inventories on the same proposal pass without retries.

- Preserve Playwright's browser defaults while applying its upstream Windows TCP port-allocation
  mitigation to test-owned Chromium launches. Keep browser assertions, timeouts and request failures.

- Stage macOS DMG applications under `release/` so packaging preserves the clean candidate.
  Submit bounded MSI phase/resource annotations directly to the job's check run before and
  after resource probes, including separate fresh-uninstall/cleanup markers and Windows Installer
  product versions. Diagnostic delivery cannot change a certification result.
  Investigate the Portal profile against retained installer inputs through a separate development-
  branch dispatch, without rebuilding or generating release certification.

- Bound MSI candidate builds with streamed diagnostics and a 45-minute process deadline;
  retain build diagnostics separately before uploading the installer inputs.
  Require explicit runner-job, shell-command and checkout deadlines across CI/release workflows.

- Require a candidate-bound operator checklist bundle before release promotion and publication.
  Validate retained deployment, canary and recovery reports, explicit conditional reviews, the
  previous-release diff and CodeQL alert inventory without rerunning successful suites.

- Retain sanitized transport and process-resource evidence when the missing-chart browser
  assertion times out. Preserve its existing timeout and original exception without adding retries.

- Promote the certified macOS Intel and Apple Silicon packages from their original native
  certification artifacts. Release verifies candidate identity, webview/CLI/DMG acceptance,
  toolchain and hashes before upload and publication, without rebuilding macOS packages.
  Clarify parallel certification and receipt reuse in the release checklist, including one full
  independent workstation execution and no merge commit after candidate certification.
  Let both release drivers consume the workstation run's original validation state directly,
  with unchanged scope/freshness/candidate checks, and resolve notes from `docs/releases/`.
  Give Windows artifact certification its own preflight entry so the consumer gate excludes it
  after success instead of running it again through discovery.

- Update minimatch and glob to patched releases across lint, extension, UI and VSIX toolchains.
  Read the draft manifest through its validated open handle to prevent path replacement races.

- Verify hosted failed-upload and missing-artifact recovery in 3m58s using the original Windows
  packages. Successful jobs and immutable artifact identity survive one failed-job-only retry;
  downloaded draft bytes match the original manifest. No public release or rebuild was performed.

- Bound release-validation preflight and evidence collectors with the shared process supervisor.
  Retain their diagnostics on failure and reserve time for evidence uploads.
  Track release timing and failed-job recovery in a focused acceptance table.

- Require the mounted macOS DMG CLI to report the exact release version and candidate commit.
  Reject detach failures before recording DMG acceptance, while preserving an earlier launch or
  asset-verification error when cleanup also fails.

- Bound native ZIP/VSIX publishing with the shared process supervisor and retain diagnostics
  before uploading full package artifacts. Preserve the publish log used by certification.
  Also retain compiler-restore output, supervise asset preparation and bound native acceptance steps.
  Bound preparation in reusable macOS release builds and upload their diagnostics before packages.
  Bound DEB preflight and asset preparation, retain their logs on failure, and reserve upload time.

- Preserve the workstation certification plan's original JSON timestamps. PowerShell date
  reserialization could trim fractional zeros and reject otherwise successful fresh or resumed evidence.

- Recheck the complete draft asset inventory immediately before release publication against a
  retained, hash-pinned manifest from platform verification. Changed, missing or extra packages,
  evidence, checksums or SBOM now block publication across every platform.

- Include candidate-cut, tag and publication times and attempt reasons from an external,
  candidate-bound ledger in release timeline reports. Label supplied timestamps explicitly,
  preserve unknown values and report total release elapsed time separately from parallel job time.

- Verify hosted browser asset-generation checks after the compiler optimization: 635.3 seconds
  versus the earlier 996.2-second run, with all 122 consumer checks passing. Retain both archive
  digests and tested source identities; full-release timing remains separate.

- Reject release timeline collection if a selected run changes during collection or its final
  state cannot be read. Concurrent retries can no longer leave an outdated completed-run report.

- Limit MSI certification-script fixes to source checks and MSI build/install certification in
  regular CI. Keep shared helpers, package-build scripts, unknown files and full certification
  on the conservative path; unrelated native package and browser jobs no longer run for these fixes.

- Keep MSI certification backup archives outside uploaded evidence. The backups include generated
  service secrets; retain certification logs and assertions without publishing those archives.

- Measure Studio startup readiness independently of headless animation-frame delivery. Keep the
  same editor-ready condition and performance budgets, and retain navigation/resource timing
  alongside the result to distinguish loading delays from delayed observation.
  Hosted acceptance passes the unchanged Windows startup budget at 1.67 seconds. The scoped
  browser-test PR passes CI in 19 minutes 21 seconds on its first attempt, with native/MSI
  package builds correctly skipped. Full release certification remains separate.

- Keep all 64 CI-impact routing cases in independent native processes and private directories,
  running at most four concurrently. Preserve the existing deadlines and assertions while reducing
  serial startup cost behind repeated hosted source-preflight timeouts.
  Verify invalid supervisor arguments before execution without a process-startup timing assertion,
  and preserve Windows PATH when preparing the workstation driver fixture.

- Resume the independent Windows workstation gate explicitly on unchanged inputs. Verify the
  original evidence, toolchain and cached outputs before reusing passed phases; retain failed
  attempts and original phase timestamps. Changed or missing checkpoints stop before work.

- Reduce repeated TypeScript work during browser asset preparation by sharing compatible module
  graphs. Classic globals and ambient augmentations retain their independent surface scopes;
  strict diagnostics and generated bytes are preserved.

- Run Portal smoke/security and three engine coverage groups independently of solution verification
  in CI. The required `Build & Test` aggregate verifies every original shard and merges only its
  recorded coverage attachments before enforcing the same 70% threshold. Failed-job recovery
  preserves successful groups and rejects incomplete or mismatched latest evidence.
  Source retirement audits prune excluded build/dependency trees before traversal while retaining
  nested and untracked source coverage.
  A hosted diagnostic verifies the complete build/test path in 27.44 minutes, with 77% coverage.
  A separate unchanged-commit rehearsal verifies failed-group-only engine recovery in 14.6 minutes,
  retaining every original successful execution and artifact.

- Verify hosted failed-shard-only recovery with 1,010 passed browser cases. Successful shard,
  source and performance executions retain their original evidence; recovery completes in
  19.7 minutes and the longest recovered shard job takes 19.3 minutes.

- Defer MOCKDB row seeding until data is needed. Schema discovery no longer repeatedly generates
  the million-row fixture; the desktop dataset-picker regression passes with an empty private cache.
  Concurrent reads share initialization, and failed seeding raises a sanitized error instead of
  exposing partial rows.

- Capture browser process resources and sanitized HTTP/transport failures when Studio startup
  waits or module loads fail. Studio persistence checks also require the requested active report
  and matching editor text before reading it. Controlled failures verify diagnostics and readiness.

- Run both selected test suites for combined extension/browser-test edits during local pre-push.
  This path now checks both extension/UI packages and the complete browser inventory with Studio
  performance evidence, avoiding the broad route that previously skipped those suites.

- Verify Linux fresh installation, upgrade from v0.20.1, rollback and purge on a real hosted
  machine. All 45 checks pass, including protected payload ownership, service-written databases
  and logs, runtime data, secret preservation and installed browser assets. Final release
  delivery-path certification remains separate.

- Keep ad-hoc report jobs running until their manifest and snapshot are ready. Publish terminal
  status and payload together; report preparation failures stay failed and cancellation wins
  over late completion.
  Local pre-push now runs Portal smoke cases alongside generated browser contracts so this
  execution path is checked before a hosted CI round.

- Keep Studio interaction checks attached to the current chart during redraws. A deterministic
  browser regression reproduces the earlier failure; all ten interaction journeys pass with the
  bounded data probe. Foreground CSV metadata tests now isolate background refresh and dispose
  their service providers; all 459 language-server tests pass, including background-refresh tests.

- Run the full Windows release check independently on the workstation. Upload its verified
  evidence separately; publication checks the candidate, payload digest and complete local phase
  results without registering the workstation as a GitHub runner.

- Bound the negative Git API fixture to its temporary workspace. Exercise a nested parent
  repository explicitly so test placement under a checkout cannot change the expected result.
- Check installed DEB directory permissions and root ownership of shipped files after fresh install
  and upgrade. Verify service-owned databases, each running service's open application log, and
  service-account data writes. Upgrade diagnostics no longer print secret prefixes.
  Fixture account cleanup handles hosts that automatically remove a user's matching group and
  also runs when an assertion fails, preserving the failed check's status.

- Require DEB installation checks to observe an active service, a valid main PID and the exact
  installed executable. Inactive services and failed or unrelated executable lookups can no longer
  pass certification. Ten deterministic cases pass on Windows/Git Bash and Linux.

- Give the DEB workflow's runner ownership of the recovery diagnostic before evidence upload,
  preserving its owner-only mode and root-only backup archives. A hosted rehearsal passed all
  39 lifecycle checks but failed upload on that root-owned report; Linux permission regressions
  cover report readability, unchanged backup permissions, missing reports and linked paths.

- Keep PowerShell version bumps and consistency checks inside literal checkout and page paths.
  Brackets no longer redirect version writes to a wildcard-matching neighboring checkout or hide
  stale Portal cache versions. Public-command regressions cover both shells and preserve neighbor bytes.

- Retain release-wrapper fixture process output before reading observations. Failures now identify
  the scenario, exit, output and observed state instead of reporting only a missing artifact.

- Verify hosted real-browser timeout recovery on retained, hash-checked inputs. The watchdog stops
  its child while preserving an unrelated process, failure diagnostics upload, and failed-job-only
  recovery reuses the original driver build. The disposable rehearsal recovers in 58.7 seconds.

- Run the PowerShell Portal test lane in fresh sequential testhosts to bound accumulated factory
  state. Keep every class together and verify each discovered method and case count from TRX.
  All 1,631 default and six hosted-service cases pass locally under the original 8 GB ceiling,
  without skips; final-candidate certification remains required.

- Prepare and verify browser assets after every checkout in the scale commit comparison before
  building or measuring that arm. Successful Git warnings stay separate from revision and dirty
  path output; failed commands retain their diagnostics. Preparation failure restores the original
  branch and stops measurement.

- Retain the GC regression investigation with 48 measured cases. Ten-sample normal-project probes
  reproduce both reference failures; the old source control is elevated too. Baselines and bands
  remain unchanged, and the original workstation gate remains failed.

- Pin the unsigned VSIX packager's transitive `qs` dependency to patched version 6.16.1.
  Advisory crash inputs pass, the toolchain audit reports no vulnerabilities, and all four
  target archive regressions pass with the existing unsigned packager.

- Verify hosted MSI failed-job recovery on an unchanged disposable candidate. Portal certification
  resumes against the original hash-verified installer pair while preserving the successful build
  and workstation execution. The installed fresh/upgrade/rollback checks and final receipt pass;
  recovery takes 8.2 minutes from request to green without rebuilding the installers.

- Resolve activated VS Code module identities through canonical filesystem paths during packaged
  webview acceptance. Filesystem aliases retain the loaded panel instance; another extension's
  copy cannot substitute for it. The portable identity regression runs before native builds.

- Upload MSI profile summaries and supervisor diagnostics before the complete evidence bundle.
  Separate upload deadlines and a profile-job deadline bound diagnostics collection after tests
  finish, while preserving the full evidence upload and attempt-specific artifact names.

- Reject conflicting changelog check/skip switches before changing files. Check-only mode no
  longer creates a fragments directory. Executed public-command regressions verify preservation,
  invalid headings and normal compilation; the shared source preflight runs them independently.

- Keep changelog compilation inside the literal checkout path, including bracketed directories
  and fragment names. Coverage now includes untracked and Unicode source paths, rejects invalid
  comparison commits and failed Git queries, and refuses to inspect a parent repository.
  Renames retain the removed source path, whitespace-only fragments cannot supply coverage,
  and ambiguous Unreleased headings stop compilation before any write or fragment deletion.

- Reject invalid stable versions before the PowerShell or Bash version-bump command changes
  files. Leading zeroes, non-ASCII digits, whitespace and prerelease labels cannot become build
  metadata. Executed command regressions also verify valid bumps preserve dependency versions.

- Verify Linux Docker integration on candidate `8941ea449`: all 224 engine and 65 Portal cases
  pass without skips, including the 24 Linux lifecycle cases. The hosted job prepares gVisor and
  the pinned worker digest. Final-candidate integration certification remains required.

- Prepare and verify the browser inventory in each isolated MSI certification job before
  checking installed assets. The build job's generated inventory is absent from fresh workers.

- Update the VS Code acceptance runner to resolve current macOS bundle executables, fixing
  startup failures caused by the retired `Electron` path. Keep the Ctrl+click browser journey on
  Studio's current list-filter authoring flow while checking the selected report rows.

- Update extension/UI test and build dependencies and VSIX authentication tooling to patched
  releases. Clean installs with the pinned npm 10 toolchain report no audit findings; extension
  and UI compile/build, lint and 403 unit tests pass.

- Give installer actions, release-wrapper, portable-publisher and SBOM fixtures independent source
  checks. Their shared installer-source deadline caused hosted CI/MSI timeouts. The shared manifest
  also excludes these suites from the later consumer pass, so each runs once.

- Correct consumer regressions to verify resolved chart interactions and structured data-quality
  rule failures after the documented legacy-format removal.

- Run canary receipts, source provenance and deployment-claim regressions as independent source
  checks. Each retains its own log and bounded process result; their assertions no longer share
  the release-evidence check's deadline. Timeout errors now identify the failed child directly.
  Early no-build fixture failures retain their shell, scenario, exit code and process output.

- Fix Linux release preflight failures from incorrectly cased documentation links and multiple Git
  executables on PATH. Documentation checks now enforce exact path casing on Windows too, with
  permanent file/directory/anchor regressions in the shared source gate.

- Publish MSI/DEB first-sign-in credentials only after configuration is saved. Failed writes stop
  installation; retries recover the saved bootstrap password without replacing service keys.
  Protected sign-in files preserve configured Unicode usernames and passwords.

- Preserve operator-added protected configuration during MSI and DEB upgrades, including settings
  outside the installer's generated-key list. Invalid shared, saved or protected JSON documents
  now stop configuration before installed keys or settings change. Windows and Linux regressions
  verify preservation and rejection; Linux configuration checks also run in DEB candidate CI.

- Keep portable bundles and native MSI/DEB/DMG collection under one transaction in the release
  wrapper. Native failures preserve the accepted release and restore prior native build outputs.
  Failed recovery retains its backup and blocks retries. Final checksums include DEB and DMG files
  and bind the collected bytes before promotion.

- Build portable releases in private attempts under `artifacts/portable-release/`. Failed builds
  preserve accepted ZIPs, SBOM and checksums. Promotion retains the previous release and rolls back
  a failed rename; unresolved recovery blocks another attempt. A lock prevents concurrent producers.
  VSIX and SBOM generation now target staging, and promotion requires matching SBOM versions.

- Validate portable-release platforms and versions before cleaning release output. ZIP creation
  verifies every archived file against the input inventory and SHA-256 before replacing an existing
  destination; failed temporary archives are removed. Packaging supports Unicode and bracketed paths.
  Portable ZIP and native builders share the runtime-state inventory and reject protected files.
  Portable bundles require nonempty, regular host binaries.

- Refuse DEB and DMG builds from publish folders containing protected secrets, installer recovery
  files, database sidecars or runtime directories. Validation runs before staging cleanup and leaves
  prior outputs intact. The shared check never reads runtime file contents.

- Remove non-owner write permissions from DEB program payloads and macOS app bundles. A POSIX
  regression reproduced world-writable packaged executables before the fix. Builders now stop
  when native tools are missing, resolve staging from the repository and reject linked staging
  paths before cleanup. The DEB workflow runs the permanent permissions regression.

- Stop release packaging on failed UI restore/build commands and missing or stale native output.
  `Master-Release.ps1` validates sources first, uses `npm ci`, restores caller location and version
  state, and collects the host's native package in `release/`. Linux and macOS now invoke their
  builders on the host; Windows no longer dispatches WSL implicitly. Completion describes package
  building, with certification and publication still separate.

- Retire simulated workstation installers and obsolete standalone service-install scripts.
  Setup uses the maintained MSI/Linux packages and their configuration/upgrade lifecycle.
  The Windows source helper could remove an existing service after failed publishing and still
  report success. Installer source checks reject restored retired helpers; `Master-Release.ps1`
  now runs that gate in its final validation step.

- Fix MSI configuration deleting installed secrets before a replacement could be written.
  Protected staging preserves keys on denied writes and locked-file failures; checked MSI
  actions stop on settings/configuration errors. Retained protected recovery files block unsafe
  retries. Successful writes retain SYSTEM/Administrators-only permissions. All 14 focused
  configuration/upgrade regressions and 34 source checks pass; installed MSI certification remains
  required.

- Store saved views solely as resolved-state envelopes. APIs reject retired flat maps, while
  `CREATE SAVED VIEW` preserves its string assignments in the envelope. SQLite and PostgreSQL
  migrations retain saved state and backfill old maps before dropping their columns. Unicode
  parameter names use engine comparison rules; malformed old maps stop the upgrade. Stop older
  Portal hosts before migrating. All 1,636 Portal default cases and 140 selected core/bookmark
  cases pass, alongside real PostgreSQL upgrades. Corrected saved-view guides to describe private
  ownership and parser-supported scripting forms.

- Fix JSON spills silently turning text such as `'001'` into decimal `1`. A versioned format with
  explicit scalar tags preserves strings and native scalar values, including decimal scale,
  date/time kinds and offsets, GUIDs and binary data. Recreate saved sessions containing old
  untyped JSON chunks. All 192 spill regressions pass, including encrypted/compressed reads,
  persistent reopen, query output and tamper rejection; all 34 source checks pass.

- Remove obsolete inline alert delivery fields from entities, API contracts and both database
  schemas. Alert delivery uses named Orchestrator notification attachments. Create/update
  requests reject retired or unknown fields; supported alert definitions and attachments survive
  upgrades on SQLite and PostgreSQL.
  Verified all 1,621 Portal default cases without failures or skips, plus real-provider upgrades.
  The pre-deployment policy exception permits only the reviewed column drops; older Portal hosts
  must stop before applying this migration.

- Verify real `USE DOCKER` scripts for two tenants sharing one alias: rows, interleaved connection
  lookups, tagged names and lifecycle actions remain separate. Windows integration checks verify
  200 engine and 64 Portal cases; the 24 Linux sandbox lifecycle cases still require Linux evidence.

- Keep VS Code test caches out of the browser-contract source scan so private IPC endpoints do
  not block regeneration. Regression fixtures retain detection of changes to actual inputs.

- Verified deprecated-syntax removal across all nine default test projects: 15,213 passes,
  zero failures and six explicit platform/controlled-host skips. Fresh sequential test hosts
  preserve complete discovered-method coverage after the original monolithic run exhausted memory.
  Updated the legacy Orchestrator schema fixture to prove refusal preserves original job data.

- Complete retired-syntax cleanup: reject missing commas after TOOLTIP markdown, remove obsolete
  connection-option completion and Docker grammar, and document canonical replacements.
  Grammar test generation now stops recursive expansion at a finite derivation. Documentation
  link checks use authored Git files while retaining the separate artifact-index scope.

- Fixed controlled-host certification rejecting its 400-minute process budget before execution.
  The shared supervisor now accepts up to seven hours and records the effective timeout. Recovery
  fixtures exercise the real supervisor, including long-budget binding and out-of-range rejection.

- Verified all 23 security tests on Windows, including DPAPI hardware-locked encryption. Corrected
  the temp-path fixture to check the existing protection of per-user `AppData` directories.

- Authenticate encrypted JSON and Arrow spill files before decoding rows. The new envelope binds
  the codec, compression, chunk name and ciphertext, rejecting tampering and incomplete files.
  Missing chunks now fail; valid empty partitions keep their files. Recreate saved sessions whose
  encrypted spill files were written by earlier releases.

- Track the pre-commit hook as executable and pin its line endings to LF so fresh Linux clones
  run the staged C# and browser-asset checks.

- Release promotes the Windows ZIP and VSIX already tested by native-package certification.
  It verifies the candidate, original job/artifact, CLI and webview acceptance, toolchain and hashes,
  then rechecks the retained selection and actual draft files before publication. Missing or changed
  certification blocks promotion without rebuilding the Windows packages.

### Breaking Changes

Each entry's migration is in [BREAKING_CHANGES.md](BREAKING_CHANGES.md).

- An unquoted `TRUE` now turns boolean connection options on. `USE_SSL = TRUE` / `ENCRYPT = TRUE`
  had turned encryption off for MSSQL and LDAPS off for Active Directory.
- `LIKE` and `NOT LIKE` with a NULL operand are UNKNOWN; `NOT LIKE` no longer keeps NULL rows.
- Arithmetic on doubles outside decimal's range stays numeric instead of concatenating as text.
- Scripts can no longer read or write the application's own configuration, secrets, databases,
  keys or binaries, even inside an approved safe zone.
- Kafka `SECURITY_PROTOCOL` applies without SASL credentials and an unknown value is an error.
- SMTP `USE_SSL = TRUE` requires TLS: implicit on 465, STARTTLS on any other port.
- `${NAME}` placeholders in `CREATE CONNECTION` / `ALTER CONNECTION` read only variables listed in
  `Security:AllowedEnvVars`, the list `ENV()` uses.
- `EXECUTE TOOL` keeps a parameter value with spaces as one argument.
- `GENERATE JWT_SECRET` no longer writes to `appsettings.json`; install the value with
  `etl-sql config setup-jwt --update`.
- `USE DOCKER` accepts the official database repositories only, gives every container a generated
  password (Oracle included) and publishes its ports on loopback.
- LDAP sign-in refuses a name qualified with a domain other than `Identity:Ldap:Domain`.
- Share links and embed tokens are stored as hashes and shown once, when created. Listings return
  the id instead of the token, and `DELETE .../share-links/by-id/{id}` revokes by id.
- Machine-bound encrypted files use format `ETLSQLMF4` with separate encryption and MAC keys;
  `ETLSQLMF3` files are refused.
- `${@var}` interpolation no longer decrypts a sensitive `ENC:` value outside credential options.
- Number literals and casts ignore the host locale; `0x` alone and oversized hex literals are errors.
- Password and LDAP sign-in answer 401 on a Shared Tenancy Portal; use the tenant's OIDC provider.
- `admin restore` refuses archives holding files the backup manifest does not list.
- OLTP, REST and webhook connections without `TIMEOUT_SECONDS` time out after 30 seconds, not 30
  minutes.
- Kafka `Partition`/`Offset` and S3/Azure Blob `Size` are decimal; SharePoint list fields keep their
  number, boolean and NULL types. A scheme-less S3 `ENDPOINT` is refused.
- Loopback has no exemption from `Security:AllowedHosts`: a narrowed list must name `localhost`,
  `127.0.0.1` or `::1` to reach them.
- A federated Orchestrator answers 403 to `POST /jobs` from a caller with no role, only read-only
  roles, or a service token without the execute scope. Publishing a bundle takes Admin or
  OrchestratorManager, and reading bundles takes a role.
- `Security:MaxRecursiveNestingDepth` (default 5) is enforced again; every engine instance had
  overwritten it with the CTE limit (10000). `EXEC '<sql>'` and `EXECUTE '<file>'` count toward it,
  and `SYNC DIRECTORY` refuses trees deeper than it unless `ALLOW_RECURSIVE_LAYERS` is set in a safe
  zone.
- `CREATE TOOL` and `DROP TOOL` fail with an error naming `etl-sql admin machine tool`; they never
  registered anything.

### Added

- Spill storage keeps a free-space reserve. A spill that would start a new extent on a volume with
  less than `Engine:SpillMinimumFreeDiskMB` free (default 256 MB, `0` turns it off) fails with a
  clear error instead of filling the disk.
- The Orchestrator removes the spill root of a process that died without cleaning up as soon as it
  sweeps, rather than after 24 hours. Each disposable spill root names its owning process in a
  `<root>.owner` marker that the owner holds open; a root whose marker nobody holds and whose owner
  is gone is removed, and a live owner keeps its root. On Linux and macOS, markers in a spill
  directory that other users can write are ignored, so those roots only age out.
- `eng.profile` reports `spill_write_ms_per_mb` and `storage_pressure_events` for each statement.
  Slow spill writes that make adaptive execution scale down are counted as storage pressure.
- Cancelling a run works through a load balancer. A node that does not run the job records the
  request in the shared Orchestrator store, and the node running it stops the run within
  `Scheduler:CancelPollSeconds` (default 5). `POST /api/job-runs/{id}/cancel` and
  `POST /api/scheduled-jobs/{name}/kill` return `202 Accepted` for such a run instead of
  `409 not_running_here` or an error.
- Release evidence runs two more certifications on GitHub-hosted runners for each candidate: service
  capacity (five workloads against the candidate's Portal and Orchestrator) and an HA soak on a
  Compose topology of two Portals and two Orchestrators behind a load balancer on PostgreSQL. The
  soak runs sustained load, real large spilling jobs cancelled through the load balancer at four
  points, and ten injected faults, and is gated by `ha-soak validate --required-gate All`.
- Releases no longer need an operator submission from the owner's workstation. Tag Release and
  Release require a green Release Evidence dispatch on the exact candidate (every certification as
  a hosted job, including a new `Report contracts` job that checks the deployment and canary
  reports), no open CodeQL alerts on the release branch, and approval of the `release-approval`
  environment, whose checklist holds the six release reviews. Release attaches the selected run to
  the draft as `release-evidence-selection.json` and rechecks it before publication. The operator
  bundle tools (`operator-release-evidence.mjs`, `collect-operator-release-evidence.mjs`,
  `Test-OperatorReportInputs.ps1`) and `docs/releases/operator-evidence.md` are removed.

- Controlled-host local certification can resume failed phases or recover failed evidence uploads
  after verifying the same run, runner, workspace, toolchain, cached outputs and original receipts.
  Reused phases retain their original execution times and job identities. Missing checkpoints or
  changed inputs block recovery; the workflow retains every attempt's diagnostics.

### Changed

- `admin ha-soak validate` gates sustained load on errors only: error rate, request count, SQLite
  contention and unexpected 5xx or transport failures. A p95 latency above the workload limit is a
  warning. Large-job and fault reports must contain a passing result for every planned scenario or
  fault.
- Release now requires a verified full local phase bundle from the exact candidate's controlled-host
  workflow. It checks job/artifact origin, freshness, execution windows and file hashes, pins the
  manifest, and verifies the attached ZIP before publication. The new manual Windows workflow retains
  per-attempt evidence and failure diagnostics. Host rollout and full-run acceptance remain pending;
  deployment/operator and complete package requirements remain separate.

- Local UI pre-push validation now runs the selected extension/UI package checks and complete browser
  inventory, including Studio performance evidence. Existing formatting, consumer and smoke checks
  remain; failures stop validation without reporting UI success.

- Enterprise certification preserves supplied build caches and earlier evidence attempts. Fresh builds
  use a unique private directory; cleanup rejects paths outside that attempt and linked build roots.
  Nonempty evidence directories now require a new run/output path before testing starts.

- Closed the one-command release-metadata follow-up after public CLI rehearsal verifies preview,
  exactly three metadata writes, repeat safety, invalid-request rejection and LF/CRLF preservation.
  Private v0.22.0 rehearsal metadata agrees; the real release date and version remain unchanged.

- Canary certification now checks provisioning identities and cost/customer boundaries against the
  plan, and validates credential revocation, replacement identities, reasons, continuity and lifetime
  details. A retained `passed` summary cannot override inconsistent provisioning or credential data.

- Deployment packaging now checks the shared execution plan against ordered phase records,
  structured invocations, canonical logs and per-phase TRX receipts. Receipts require every planned
  test selector, unique passed outcomes and timestamps inside the phase run. Enterprise prerequisites,
  concrete lifecycle files and nested fault-matrix receipts are verified before archiving.
  Deployment `-NoBuild` results remain development evidence until matching build provenance exists.

- Packaging supplied deployment evidence now requires every profile and transition claim, canonical
  topology/scope/gaps and Release reports. Producer and validator share the lane and topology contracts.
  Partial helper archives remain marked `SelectedClaims`; packaging requires `AllProfilesAndTransitions`.
  Missing evidence and the remaining operator/package publication requirements still need the full gate.

- Enterprise certification now defaults to Release, passes the selected configuration to both test
  projects and records it in JSON/Markdown. Debug results remain development evidence. Security
  tests define the unsafe fixture's ACL independently of host inheritance and audit Git's authored
  source inventory, including new files, without traversing ignored VS Code runtime data.

- Deployment-profile, provider-neutral fault, canary and enterprise certification now capture source
  identity before testing and recheck it before completing their reports. Changed commits, tracked,
  staged or untracked source changes and failed Git lookups abort certification. Reports retain the
  source fingerprint; stable dirty runs remain development evidence. Deployment-profile archives
  require a full candidate SHA and matching clean fingerprints in the report and nested certifications.

- Closed the Docker test stability follow-up using three consecutive CI executions, each passing
  all 287 integration cases without skips. Verified the FTP readiness and scheduled-job fixes in
  every checkout and preserved original-attempt evidence. This is historical stability evidence;
  final-candidate release certification remains required.

- Desktop Studio's confirmed forced exit no longer depends on a final heartbeat succeeding.
  Ordinary exit still refreshes the dirty-document guard. Browser regressions cover failed heartbeats,
  stale dirty state, discard/cancel confirmation and host shutdown; future shutdown timeouts retain
  transport/resource diagnostics. The historical CI timeout remains under investigation.

- Canary contract certification now rejects duplicate or missing planned runs, mismatched isolation,
  incorrect fault attribution and alerts sent to an unexpected route. Release policy now states
  that these deterministic contracts require separate operator evidence for live hosted claims.

- Browser shard, test-lane and smoke no-build checks now validate asset stamps for each selected project's evaluated
  dependency graph. Unrelated stale hosts no longer block a targeted run; missing/stale consumed
  assets and unresolved or ambiguous project graphs still fail validation.
  PowerShell validates before sharded-engine discovery, and both shell variants check every selected
  project in aggregate lanes. Bash smoke lane selection no longer requires associative arrays.

- Local release-evidence bundles now reject aliased phase logs/artifacts, orphaned payloads and
  directories, and unsafe or duplicate directory-entry names even when manifest hashes agree.
  Verification walks the complete declared artifact tree using the producer's canonical paths.

- Browser navigation failures now retain bounded, sanitized transport-request history and
  Chromium/test-host process resource snapshots. Windows snapshots count handles and owned
  IPv4/IPv6 TCP/UDP endpoints. Shards retain diagnostics with candidate/run/attempt identity;
  navigation errors still fail with their original exception.

- Recalibrated Smoke and Standard scale baselines from clean candidate/control runs using the
  scaled warm-up protocol. All 1,170 measured correctness/resource checks, 24 full comparisons and
  78 Smoke order comparisons pass unchanged bands. Previous references are archived byte for byte;
  Git attributes preserve raw reference hashes across platforms. The measurement record retains
  working-set/timing warnings and the earlier failed run.

- Scale warm-up now uses the measured workload through Standard scale, capped at 10x for larger
  workloads. Reports record the completed warm-up scale, selected observed GC settings and GC
  memory state after timing. Capture rejects incomplete provenance or changing GC settings;
  baseline comparison rejects different warm-up versions or GC configurations.

- Retained clean Smoke/Standard baseline-calibration evidence: all 1,040 measured correctness and
  memory checks pass, but one control-repeat GC-pause comparison fails. Reference replacement is
  rejected; existing baselines and bands remain unchanged while GC variation is investigated.
  A forty-sample diagnostic probe records GC configuration and memory state under two warm-up
  sizes. Both repeat checks pass; the original failure remains unreproduced in the focused probe.

- Scale reports now record discarded process warm-up. New baseline comparisons reject diagnostic
  skipped-warm-up captures and incomplete warm-up provenance, including matching diagnostic flags.

- Smoke and Standard scale capture now runs every scenario in its own test host, matching isolated
  scenario capture. Reports retain each child invocation and reject incomplete metrics, source
  drift and baseline comparisons across different process-isolation models.

- Verified Smoke order independence with five samples of all thirteen scenarios alone between
  two full-tier captures. All 78 directional comparisons pass existing failure bands after
  process isolation; earlier failed experiments remain documented. Baseline calibration is pending.

- Failed Portal browser shards now print failed-job-only recovery commands with candidate and
  artifact identities, retaining the report in diagnostic artifacts and the job summary.

- Manual CI diagnostics can select one Portal browser shard while preserving the normal test
  partition. Partial runs skip the full-coverage gate and cannot satisfy release certification;
  regular CI and full certification still select every shard.

- Portal browser shards now bound preparation and build steps, retain their logs in shard
  diagnostics, and avoid a duplicate Node setup before UI compilation.

- Studio performance CI now bounds asset preparation, build and measurement on every platform,
  retaining streamed logs and per-attempt diagnostics when a step fails or times out.

- Browser ownership, Studio performance and enterprise certification CI artifacts now include
  run and attempt IDs. Failed-job retries can retain new evidence without colliding with or
  replacing earlier artifacts. Regression checks cover every CI upload and its matrix dimensions.

- Extension CI now bounds its engine build and npm commands, streams npm output into retained logs,
  and saves per-attempt diagnostics on failure. Pipeline logging preserves failing command exits.

- Regular MSI checks now share the package-impact manifest with native package checks, allowing
  browser-test-only fixes to skip installer rebuilds and installation tests. Shipped, shared and
  unknown inputs still require MSI certification; manual and release calls always run it in full.

- VS Code UI source edits now select extension checks, browser/consumer contracts, browser journeys
  and Studio performance in regular CI, retaining native packaging. The consumer job has its own
  lane selector. Dependency, build configuration, shared and unknown changes still select full CI.

- Native package PR checks use shared impact selection to skip platform builds for classified
  documentation and browser-test-only edits. Manual certification and shipped or unknown inputs
  still select all platforms. Source preflight and an aggregate coverage gate guard selection;
  newer PR revisions cancel obsolete package work while manual candidate runs are preserved.

- Release certification can reuse complete nightly CI results for the unchanged candidate after
  a green targeted push. Both release drivers and the publication gate retain exact-SHA,
  seven-day freshness, job coverage and retry checks; failed explicit or regular CI blocks reuse.

- Browser-test-only local pre-push now builds the browser test project once and validates its
  complete test inventory, including Studio performance, without broad engine and consumer checks.
  It retains local browser evidence and rejects missing performance coverage or results.

- Failed Windows and macOS package uploads now print candidate/artifact identities and commands
  to inspect and rerun failed jobs in the same Release run. Upload steps have explicit deadlines;
  local rehearsals verify recovery after partial uploads without changing retained package bytes.

- macOS release builds retain Intel and Apple Silicon packages independently before upload.
  Failed uploads can reuse both builds; a failed architecture can resume while preserving the
  successful one. Package hashes, including a successfully built optional Intel DMG, are checked
  before upload and again before attestation against the original build manifest digests.

- Windows ZIP/VSIX release builds retain their packages before a separate upload job, allowing
  failed uploads to resume without rebuilding. Candidate identity and hashes are verified before
  upload and attestation. A packaging watchdog streams and retains diagnostic logs.

- Cross-platform native package certification now mounts and launches the macOS DMG package,
  verifying its CLI version and packaged browser assets before unmounting. Packaged VSIX webview
  acceptance (scripts/test-vsix-acceptance.mjs) now exercises designer and preview webviews inside
  real VS Code on Windows, Linux (via xvfb), and macOS matrix runners, recording verified webview
  outcomes in package certification manifests.

- Scale certification now warms each scenario's own code path with an untimed run before
  measuring samples, eliminating run-order dependencies. Reports record the warm-up method,
  and baseline comparison requires matching warm-up configurations.

- Linux release publication reuses the candidate ZIP and VSIX alongside the installed-tested DEB,
  removing a duplicate Linux build. All three package hashes are checked before attestation.
  Attestation and publication explicitly handle certification jobs skipped by artifact reuse,
  while still requiring successful promotion and build gates.

- MSI publication can reuse nightly certification for the exact candidate and predecessor.
  Discovery rejects incomplete GitHub inventories and runs retried during selection.

- Release can reuse a retained DEB from exact-candidate nightly or dedicated certification,
  preserving successful build/install evidence across retries and rejecting incomplete selections.

- Release now gates DEB publication on installed-upgrade certification and promotes the tested
  package. Candidate identity, receipt and package hashes are checked again before attestation.

- Release timelines now break down measured step time by inferred setup/build/test/upload
  categories without counting carried retry results again. Incomplete timing stays unknown.

- Local certification evidence can now be retained and verified as a portable bundle with
  candidate identity, original phase times, logs, artifact inventories and file hashes.

- Release drivers no longer accept local-certification or CI-wait bypass flags. Both gates
  are mandatory before a driver can push a release tag.

- Pre-release resume preserves original phase completion times and reuses only results from
  the past seven days. The release gate rejects missing, future or expired phase timestamps.

- Release drivers validate the saved evidence commit, clean-tree fingerprint and result age
  against the candidate, rejecting results older than seven days or dated in the future.

- Pre-release validation rechecks candidate sources before saving success. Source drift or an
  unavailable fingerprint now saves a failed result and rejects certification.

- Docker integration CI now bounds restore/build, image pulls, sandbox setup and tests, retaining
  per-attempt process logs. Package installation steps also have explicit time limits.

- Sample and enterprise CI lanes now supervise long-running commands with deadlines, streamed
  logs and per-attempt diagnostics retained after failure.

- Extension-only local pre-push follows the shared CI selection, checking the extension and UI
  with their engine integration build instead of repeating unrelated engine validation.

- Release drivers no longer offer a force override for stale source fingerprints. Certification
  must match the exact candidate; successful evidence for another source state is rejected.

- Release drivers now stop when Git cannot inspect the working tree; the POSIX driver also
  stops on failed remote refresh instead of proceeding with stale refs.

- CI restore, formatting, compilation and engine coverage now use bounded process supervision,
  streamed logs and retained diagnostics. Consumer-check deadlines allow the measured hosted baseline.

- Browser and consumer contracts now run independently of engine build/coverage in CI. Full
  release evidence requires both jobs, and failed-job recovery can preserve either success.

- macOS ZIP/VSIX release packaging now runs independently on native Intel and Apple Silicon
  runners. Both are required for publication, with per-architecture retries and retained logs.

- Release timing and evidence collection now preserve the original execution attempt when GitHub
  copies successful jobs into a retry with new job IDs, avoiding double-counted retry work.

- Failed Windows process-tree shutdown now rejects promptly and terminates the direct child,
  instead of leaving certification waiting indefinitely for the child's output streams.

- Consumer-contract validation now reports the active check, streams output with heartbeats,
  retains per-check logs, and applies independent deadlines while preserving serial execution.

- CI now runs HA soak harness contracts without repeating their engine tests. DEB certification
  validates a backup produced by the installed candidate and retains its recovery report.

- Added nightly release-branch orchestration for broad CI, Portal browser shards and installed
  MSI/DEB upgrade checks. DEB certification retains the built package pair for installation retries.

- Source preflight validates workflow syntax, expressions and reusable-workflow contracts with pinned MIT-licensed actionlint.

- Regular CI now selects affected jobs from the shared impact map. Explicit full CI certification
  uses the same workflow implementation and preserves successful candidate runs. Release drivers
  reuse complete regular CI coverage when available, or request/resume full certification with
  duplicate-dispatch protection. Classified documentation-only local pushes stop after source checks.
- Release smoke tests now use CI's existing Release build. Tag validation consumes that evidence
  instead of rebuilding the solution for a second smoke pass.
- Release now checks candidate-bound CI and CodeQL job evidence before packaging and again before
  publication. It retains successful jobs across failed-job retries, rejects stale or incomplete
  evidence, and attaches the selected run/job identities and retry history to the release.
- Local release evidence now requires Standard scale and the full mandatory phase inventory.
  Removing a required phase from both the saved plan and results no longer bypasses validation.
- Split browser CI into three independent jobs with deterministic discovery-based partitions,
  exact method filters, per-attempt diagnostics and a gate checking complete, nonoverlapping
  results. Browser execution now uses the bounded streaming supervisor. Hosted timing and
  recovery evidence remain pending.
- Added a shared advisory CI impact manifest and selector. Regular CI and local pre-push record
  proposed affected lanes without changing existing coverage. Unknown paths and missing history
  select all lanes; Git fixtures cover renames, merge bases and local changes.
- Added a read-only release timeline collector for exact-candidate GitHub runs, all retry attempts,
  jobs and steps. Reports distinguish elapsed spans from parallel job totals and preserve missing
  timestamps as unknown, with JSON/Markdown stored outside the candidate commit. Partial parallel
  runs and invalid timestamp ranges leave the elapsed span unknown; regressions run in preflight.
- Added one-command release metadata finalization with preview by default and explicit `--write`.
  It validates the changelog, notes and index together, protects finalized dates and restores
  original contents on write failure when possible.
- New CI revisions cancel obsolete runs for the same event and full branch/PR ref, freeing runner
  capacity. Independent branches, push/PR runs and Release/MSI workflows remain separate.
- Stable release drivers and tag preflight now require finalized, consistent version/date metadata
  across the changelog, release notes and index. Draft branch work remains allowed; all metadata
  findings are reported together before packaging.
- Shared preflight now runs the fourteen release-automation regression fixtures before restore/build,
  with independent deadlines and logs. MSI no longer repeats its two separate policy-test steps.
- Release recovery preserves branches named like a version tag. All tag lookups use explicit tag
  refs, removing the old automatic branch deletion and its unsafe merge-lookup failure fallback.
- Release drivers can resume when existing local/remote tags resolve to the exact candidate,
  including annotated tags, without a Force override. Conflicting tags and failed lookups stop
  the release before pushing; tags are never moved by this recovery path.
- Both release drivers now share workflow-run waiting keyed by workflow, commit and branch/tag.
  API errors fail promptly; failed runs print inspection/retry commands, and pending runs cannot
  fall back to older successes. The CI wait default is now 120 minutes.
- MSI impact selection now requires certification for shipped service/runtime changes and unknown
  paths. Only explicitly listed documentation paths skip it; an unavailable comparison base runs
  certification instead of silently checking only the final commit.
- Release drivers now agree with the validator's content fingerprint for clean candidates,
  avoiding false stale-evidence failures. Actual driver-gate and resume-guard regressions cover
  valid candidates and rejection of incomplete, legacy, forced-resume and stale evidence.
- Local release drivers now require explicit validation scope and successful planned phases;
  quick, omitted-lane, forced-resume and legacy states cannot pass the normal local gate.
- Installer source validation now runs before packaging, checking WiX XML, static source-file
  references and installer script syntax without executing the scripts or publishing applications.
- Source preflight now detects partial version bumps across .NET, the VS Code manifest and lock
  file, and Portal cache URLs before packaging. It reports all version mismatches together.
- Release and CI automation now collect independent source-check failures in one bounded preflight
  before expensive builds, with separate logs and a JSON summary. Local pre-push/pre-release drivers
  use the same check list. Fixed the release-note changelog anchor and performance-report index link
  found by the documentation check.
- MSI certification now streams output and heartbeats under a bounded supervisor. Timeout cleanup
  targets only the tracked child, and Windows handle inheritance is restricted to avoid a descendant
  keeping the runner output pipe open. Local process regressions pass; hosted runner-loss diagnosis
  and timeout recovery remain pending.
- MSI upgrade automation saves one installer pair for independent workstation and Portal checks,
  verifies its source commit and hashes before installation, and retains evidence separately for
  each retry. Added release-branch PR coverage and documented failed-job recovery. Release publication
  now requires both profiles, promotes that MSI without rebuilding, and verifies its draft asset
  hash before attestation. Removed the duplicate standalone MSI tag run. Hosted recovery rehearsal
  remains pending. Exact-commit pre-tag release-branch certification can now supply the MSI using
  a successful gate receipt and retained artifact ID, avoiding another build at tag time. Discovery
  checks freshness and the previous stable release, and stops on unfinished/failed candidate runs
  or invalid receipts. Cross-run reuse still needs hosted rehearsal.
- The release driver requires the MSI input manifest, checksums and SBOM, treats a draft as
  incomplete, and no longer downloads all binaries to overwrite verification assets after publication.

### Security

- Chart and micro-chart SVG keeps only SVG-namespace elements and drops `<style>`, `style`
  attributes and any `url()` that leaves the document. An XHTML `<meta>` refresh inside a chart
  could redirect a report page, and `<img>`, `@import` or `url()` could fetch from outside it, in
  hosts without the Portal's CSP.
- Identity-sensitive reports no longer serve a shared snapshot left from before they read the
  viewer's identity; the snapshot routes refuse them and the report opens live.
- The report runtime's URL check strips tab, newline and control characters first, as the browser
  does, so `java\tscript:` no longer passes as a relative link. HTML-visual inline micro-charts go
  through the SVG sanitizer.
- A Gateway session matches replies to their operation, so rows that arrive after a caller gave up
  are never handed to the next caller.
- Connection tests (`TEST CONNECTION`, the Portal connection test) resolve `KEYFILE` and other
  key or credential file options through the path guard, so a test cannot load the service
  account's own SSH key. `LINT 'path'` reads through the same guard.
- `POST /api/connectors/test` is limited to administrators and accounts with Studio script preview.
- `POST /api/scripts/upload` no longer replaces the script of a report or pipeline the uploader
  cannot author.
- The ReportPlayer serves only loopback host names, refuses cross-origin requests and requires JSON
  on POSTs, so a web page cannot drive it or read it through DNS rebinding.
- An Orchestrator without an API key (loopback-only) also refuses requests whose Host is not a
  loopback name, so a DNS-rebinding page cannot reach its unauthenticated job API.
- The VS Code report preview writes unsaved scripts and the built manifest into a private temporary
  directory instead of predictable names in the shared temp folder.
- Machine-bound encryption on Linux and macOS, and machine-bound encrypted files everywhere, is
  keyed from the engine's machine key (the owner-only `etl-sql/machine.key`, or a mounted
  `ETLSQL_MACHINE_KEY_FILE`). It was keyed from `/etc/machine-id` or the host name, which a cloned
  image shares. Scripts cannot open the machine key file.
- ODBC connection values with `;`, `{`, `}` or `=` are brace-quoted, so a value cannot add keywords;
  an option name with those characters is refused.
- SharePoint list titles and BigQuery identifiers are escaped (a quote, and a trailing backslash).
- `etl-sql purge` refuses the install folder, a folder that contains it, and any folder in a git
  working tree.
- The operation ledger refuses a session id that leaves the session root.
- LDAP refuses an empty password before binding.
- The shipped `appsettings.json` no longer lists a developer's folder as an approved safe zone.
- `USE DOCKER` state is scoped by tenant: an alias, `DOCKER.CONNECTION_STRING` and the container
  itself are no longer shared between tenants on one Orchestrator. Single-tenant hosts keep their
  container names.
- Upgrade code for state written by earlier releases is removed: Orchestrator schema renames and
  add-missing-column steps, plaintext JSON snapshots, plaintext PII and settings upgrades, the
  Gateway `outcomes.json` import, `Portal:Dataset:LegacyAtRestKeyVersion`, JSON temp-table restore
  and browser-stored Studio drafts. Every store is created in its current shape.
- Report formats from earlier releases are no longer read: the pre-v0.19 `interactions` map,
  version-one chart contracts, Studio's pre-v0.20 single-value filter upgrade, and counts-only
  data-quality rows.
- Deprecated syntax is removed: the `FILE` connection type (use `FLATFILE`), `DROP CHART`
  (use `DROP VISUAL`), `DOCKER STOP|CLOSE|...` (use `STOP DOCKER`), `LINEAGE EXPORT AS
  OPENLINEAGE` (use `EXPORT LINEAGE`), the `@sensitivity` tag alias (use `@classification`), the
  missing comma between `TOOLTIP` parts, and the `etl-sql ui old` command.
- Only authenticated encryption formats are read. `ENC:` values, encrypted files, SSH-encrypted
  files and machine-bound payloads in the old unauthenticated AES-CBC formats are refused instead
  of decrypted.
- Streaming decryption of encrypted files (password, SSH key and machine-bound) checks the file's
  authentication tag before returning any data; a tampered file is refused instead of decrypting
  to garbage rows.
- The Gateway broker refuses a result beyond the operation's row or size limit and drops rows for
  an operation nobody is waiting on, so a Gateway cannot make the Portal buffer without bound.
- A Gateway node id held by a live session with a different workload key is refused; the same node
  reconnecting replaces its stale session.
- The Linux package keeps shipped binaries and configuration owned by root. The bin folder stays
  writable for the services' databases and data, with the sticky bit so they cannot replace root's
  files, and the `.deb` is built with root ownership.

### Fixed

- A `SELECT ... INTO #temp` whose source fails part way leaves the table empty and its spill files
  deleted. It used to keep the extents already written until the session ended.

- A script can no longer switch off the `Security:MaxSpillBytesPerScript` ceiling with
  `SET TELEMETRY = OFF`.
- `PARALLEL` branches share the parent's file-operation budget, recursion depth, limits and
  cancellation, and a `SECRET` declared in a branch stays masked.
- `PRINT` masks `SECRET`/`SENSITIVE` variables declared in a procedure or local scope.
- `SYNC DIRECTORY` keeps every write and delete inside the destination when the source holds a
  link that points elsewhere.
- `EXPORT DATASET` / `PUBLISH DATASET` authorize the `KEYFILE` path and stage plaintext in a private
  temporary directory.
- A path holding an unexpanded `${...}` placeholder is still validated.
- `*.example.com` in `Security:AllowedHosts` matches only at a label boundary; `evil-example.com`
  no longer passes. `Users/Public` in the sensitive-directory list now matches, and a safe-zone
  override no longer follows a link out of the zone.
- `RUN SCRIPT` lint preflight reads only `.etlsql`/`.sql` files outside protected locations.
  `CredentialLeakRule` catches `${@var}` interpolation; `FileSystemSecurityRule` matches credential
  directories anywhere in a path and covers the file-transfer and dataset statements.
- `EXPORT REPORT` accepts `BROWSER_PATH` only for a browser the engine discovers itself and `HOST`
  only as an allowed `http(s)` URL; the PDF exporter refuses `file:` and other schemes.
- The constrained HTML sanitizer (server and report runtime) parses `>` inside quoted attributes,
  checks every `srcset` candidate and decodes SVG `data:` URLs before scanning for script.
- Report CSV output neutralizes cells starting with `=`, `+`, `-`, `@`, tab or CR.
- ReportPlayer refuses cross-site API requests, including cross-site GETs that change the session,
  and encodes report titles.
- WorkstationEditor `GET /studio` needs the session token and no longer embeds it for anyone who
  asks; non-loopback `Host` headers are refused, and preview runs under the run guard.
- VS Code: notebook table output is HTML-escaped, pre-quoted terminal arguments cannot inject
  commands, the executable shadow copy lives in private extension storage, report drill targets
  stay inside the workspace, and REPL variables are sanitized before reaching webviews.
- `--json` runs and the REPL mask `SECRET`/`SENSITIVE` variables in variable events; REPL and TUI
  exports go through path policy; support bundles stage in an owner-only folder.
- Shared Tenancy Portal: Policy Authority machine listing, registration and revocation are tenant
  scoped; folder, group and preview-as diagnostics stay in the caller's tenant; anonymous share,
  embed and studio-session endpoints no longer answer 500; audit rows record the tenant for OIDC,
  service-account and workload-identity sign-ins; alert names are unique per tenant.
- The Orchestrator refuses identity-bound runs under `Jobs:UseProcessSpawning` instead of running
  them as the host; federated connection administration needs an object administrator;
  notification dispatch resolves the tenant's own rule and checks attachment paths before
  existence; imported history and lineage stay in their tenant; tenant purge removes lineage,
  bundles and fence records.
- `etl-sql-tenant-validator` refuses unknown, repeated or incomplete arguments, so a mistyped
  `--require-signature` no longer validates an unsigned bundle.
- Kafka `CREATE CONNECTION` with options only reaches its brokers, and every broker is checked
  against the egress fence. SFTP/FTP connections take `HOST` from options. Active Directory escapes
  the table name in its filter and keeps the port, LDAPS and base DN in `WithTable`.
- `EXECUTE ... BEGIN ... END` pushdown blocks no longer end at a `CASE ... END`.
- Columnar predicates fall back to row mode for fractional constants on integer columns, integer
  division and zero divisors, instead of rounding or throwing.
- Report tables keep row styles, row details and micro-charts aligned after sorting and page
  splitting; numbers sort and format the same under any locale; summaries can name a mapped
  display column; a corrupt `.etlsnap` opens as missing.
- `EXPORT REPORT` scopes report state to the export; the ReportBuilder CLI sets the script path and
  escapes errors; dashboard drill state is thread-safe and `@`-prefixed parameters are one
  parameter.
- Report runtime: table context menus pick the right row, responsive chart redraws keep
  crosshairs and hover, bookmark names with quotes no longer abort restore, and modal and
  multiselect listeners are released.
- Portal export honours folder owners and per-report grants; folder owners see their folder in the
  tree and catalog search.
- Gateway: an executor protocol error ends in a recorded outcome, `HelloAck` is sent before routed
  work, an oversized frame ends the session, and `Connected` is reported only after connecting.
- Orchestrator: list endpoints fill each page from rows the caller can see; scheduled-job updates
  validate the schedule; a scheduler node that lost its lease no longer quarantines the job; a warm
  runner that fails its handshake is killed.
- S3 file listings follow continuation tokens past 1,000 objects; SharePoint, SMTP, Azure Blob and
  Active Directory errors are wrapped; cloud listings honour batch size and cancellation.
- Connection strings keep a `'` inside an unquoted password, and doubled quotes and braces.
- Language server: signature help works, out-of-range positions no longer throw, closed documents
  release their state, and the lint pass no longer erases fast-pass diagnostics.
- The REPL answers `ping` and `cancel` while a script runs.
- A writable SQLite database with a script extension is refused; WHAT_IF also skips data-source
  writes and truncates; MongoDB checks every seed host; database diagnostic probes keep the
  authorized host.
- INSERT INTO compressed or encrypted flat files, Parquet, Avro, JSON and XML keeps existing rows;
  Parquet and Avro column types come from all values; JSON honours ENCODING on read and XML on
  write; Excel answers for the sheet asked.
- Snowflake, Oracle, Postgres, SQL Server, BigQuery, Neo4j and ODBC fixes: leaked connections and
  cursors, unwrapped provider errors, Oracle quoted identifiers, Neo4j `?` inside literals, ODBC
  `@pN` markers. Snowflake and BigQuery read `Connectors:DataWarehouse:DefaultCommandTimeoutSeconds`.
- REST responses are disposed across retries, paging and redirects; Portal and Orchestrator
  connector errors are redacted.
- Test lanes: the fuzzer's NoREC oracle runs on generated queries, SLT honours stacked
  `skipif`/`onlyif` and fails with no corpus, unconfigured scale certifications skip, and several
  tests now assert what their names claim. The `ETL-SQL.LintTests` console program is removed; its
  one scenario is an xUnit test.
- The Portal designer and the Orchestrator lint without reading `RUN SCRIPT` dependency files from
  the server's disk.
- `EXEC` and `EXECUTE '<file>'` no longer reset the file-operation budget and results mid-script.
- Portal admin user search matches email, first and last name; it compared against ciphertext.
- A machine polling `/api/policy-authority/envelope` on a Shared Tenancy host gets 403, not 500.
- The unused-connection and forward-reference lint rules look inside `TRY`/`CATCH`, `IF`, loops and
  `EXECUTE ... BEGIN ... END` blocks, CTEs, set operations and subqueries, so a connection used
  only there is no longer reported unused. `DROP CONNECTION IF EXISTS` before `CREATE` is not a
  forward reference.
- Gateway reconnect backoff doubles across failed connections instead of staying at twice the
  initial delay, and waits before reconnecting after a session ends.
- A Gateway result larger than one frame is sent as several row batches; it used to end the
  session after the operation was recorded as committed.
- Markdown link text and URLs in report titles are escaped once; `&` showed as `&amp;` and broke
  query strings.
- The ReportPlayer map route answers 403 for a path outside the report folder instead of failing
  with 500.
- Gateway session registration and removal no longer race, which could show a connected Gateway
  as offline; the Player's paginated-page set is no longer changed while a rebuild reads it.
- Re-attaching to a running `USE DOCKER` container reads the credentials it was created with; it
  used to hand out a new password the container never had.
- Importing a connection string keeps a password that reads `True` or `False` as typed.
- SMTP docs give the default port as 587, which the connector uses.
- Chart contract fingerprint tests normalize line endings, so they pass on Linux and macOS.
- Security tests that used Windows paths now build OS-neutral paths, so the safe-zone, temp-folder,
  runaway-protection and credential-folder rules are checked on Linux and macOS too.
- `admin restore` writes the installer-managed secrets (JWT secret, dataset at-rest keys,
  Orchestrator API keys and identity signing secret, first-run password) to
  `appsettings.secrets.json` again. Restored only into `appsettings.json`, they were shadowed by an
  installed host's existing secrets file, leaving restored dataset caches unreadable.

## [0.21.0] — 2026-10-18

For complete release details, highlights, and migration notes, see [Release Notes v0.21.0](docs/releases/v0.21.0.md).

### Breaking Changes

Each entry's migration is in [BREAKING_CHANGES.md](BREAKING_CHANGES.md).

- Portal and Orchestrator databases use snake_case table and column names after the first v0.21.0
  start. v0.20.x cannot open a renamed database: back up before upgrading, and roll back by
  restoring that backup.
- The default machine key is random per installation; `ENC:` values written under the old
  host-derived key can no longer be read.
- `GENERATE JWT_SECRET` returns the secret as a result row instead of logging it.
- Reports that include `RUN SCRIPT`, or whose dependencies cannot be scanned, run per viewer instead
  of sharing a snapshot.
- BigQuery streaming inserts are not replayed after an ambiguous failure.
- ODBC and Snowflake table views share their owner's transaction; disposing a view no longer rolls
  the owner back.
- Repeated NULL keys no longer collide in the uniqueness fallback scan.
- Arrow spill keeps each decimal's value and scale instead of rounding to nine places.
- Numeric dataset filters exclude null cells, and dataset text serializes as strings.
- Studio pauses automatic editor services above the host's document limit, refuses helper writes
  after an editor load failure, and requires read-only targets for helper previews.
- Scheduled starts use the immutable job ID and recheck the lease after waiting for capacity.

### Added

- Release-versioned [Studio guides](docs/guides/studio/README.md) for the first report, pipeline
  Run/Schedule/Stop, and drafts/publishing/recovery in Portal and desktop.

- Studio Home searches and pages the Portal catalog with bounded server responses. Refresh picks up
  external changes; deleted or moved selections explain why they cannot open, preserving other drafts.
- Studio production asset transfer budgets and uncached Portal/desktop editor regression checks.
- Studio pauses automatic editor services above the host's document character limit while keeping
  every character editable. Portal analysis rate limiting explains stale diagnostics and retries
  the current buffer after the permitted delay.

- Move and resize a report visual in Studio without a pointer. Tab to a visual on the canvas, then
  use the arrow keys to move it one grid cell and Shift with an arrow key to resize it. Each change
  is announced to assistive technology, and a step off the grid is refused and said so.
- Keep unpublished work in Portal Studio as a private draft. **Save** on a new document keeps it
  where only its owner can open it, without publish rights or a writable folder, and **My Private
  Drafts** on Studio Home reopens it. A draft is not in the catalog and nothing runs it. Each save
  is versioned, a save from a stale copy is refused, and a draft holding a plaintext credential is
  not kept. `Portal:Studio:PrivateDrafts`, `PrivateDraftRetentionDays` (90), `PrivateDraftRevisionsKept`
  (10) and `PrivateDraftsPerUser` (25) set the policy. Before this, Save on a new document without
  publish rights answered "Not Saved" and the work lived only in that browser tab.
- Recover unsaved edits to a private draft after a browser crash or a renewed sign-in. Reopening the
  draft offers them back; if the draft was saved again in the meantime Studio says so first, and a
  save from a stale tab is refused instead of overwriting the newer text.
- Publish a private draft to the catalog from Studio's **Publish** button. It goes through the
  existing catalog create checks, and the document is created and the draft removed together or
  not at all. The audit trail records the draft's saved versions with their times and content
  hashes; the catalog document holds the last saved text.
- Run a saved pipeline from Portal Studio through the Orchestrator. **Run** submits the saved
  revision to the pipeline's Orchestrator job under the author's own identity, shows that run's
  status and bounded statement log by its run ID, and **Stop** asks the Orchestrator to cancel it.
  Nothing executes in the Portal, unsaved edits are refused, and a missing Orchestrator, a missing
  job and a missing `EXECUTE` grant each say so. An ordinary Publisher needs Execute on the document
  and `EXECUTE` on the job `PIPELINE:{id}`; an `Admin` or `OrchestratorManager` creates that job on
  first run.
- Schedule a saved pipeline from Portal Studio. The governance rail pins the saved revision in the
  pipeline's Orchestrator job and attaches a cron schedule to it. Scheduling needs `MANAGE` on the
  job. The schedule keeps running the pinned revision until it is set again, and Studio says when
  the saved version has moved on. Desktop Studio still writes the schedule statements into the script.
- Add `PUT`, `GET` and `DELETE /api/scheduled-jobs/{name}/revision-schedule` to the Orchestrator.
  The scheduler now takes its schedule-due time from an injectable `TimeProvider`.
- Export, import and promote catalog pipelines with the Portal configuration. `PUBLISH REPORT` takes
  `WITH (KIND = 'PIPELINE')` for an `.etlsql` document; the export emits it and lists the script file
  to copy. A replay of the same content changes nothing, and a name already taken by different
  content is refused without touching the existing document. Orchestrator jobs, grants, schedules
  and pinned revisions are named in the export as not carried over. Pipelines were previously left
  out of the export without being mentioned.
- Add Orchestrator routes for runs addressed by ID: `POST /api/scheduled-jobs/{name}/runs` runs
  submitted script text once through a job without changing its definition,
  `GET /api/job-runs/{id}` returns status and statements, and `POST /api/job-runs/{id}/cancel` stops
  one run and records it as `CANCELLED`. The existing kill-by-job-name route is unchanged. Only a
  job named `PIPELINE:<id>` accepts submitted text. A sandbox executor that cannot carry the
  submitter's identity refuses it with `sandbox_identity_unsupported`.

- Run a Portal pipeline on a sandboxed Orchestrator as the person who submitted it. The Orchestrator
  builds the identity after verifying the caller and the run-slot grant, and Docker mounts it
  read-only for the worker, which fails closed when it is missing or does not match the run. The
  Portal practice exercise passed on a real Standard (runc) sandbox. That run covered the
  Publisher's identity, the failed check and its repair, refused metadata and external egress,
  and removal of every container and workspace. Hardened (gVisor) isolation is not part of this
  evidence. See the [acceptance evidence](docs/architecture/decisions/studio-sandbox-submitter-identity.md#acceptance-evidence--2026-10-17).

### Changed

- Run CodeQL on pull requests targeting release branches, so feature changes receive security
  analysis before merging into the active release. Remote scan acceptance remains pending.

- Remove 29 completed TODO items after checking implementation and acceptance evidence again.
  Studio verification passed 43 real-browser cases and 116 focused C# checks without skips;
  remaining IDE, upgrade, accessibility, sandbox-identity and final-release checks stay open.
  See the [closed-item audit](docs/releases/v0.21.0-closed-todo-audit.md#2026-10-14-follow-up).

- Remove generated browser JavaScript from source control. The 491 compiler emits, host copies, and
  the offline bundle are now ignored by exact rules and rebuilt by `node scripts/sync-assets.js`. A
  fresh clone needs `npm ci --prefix scripts/typecheck` and that command before its first build;
  published products are unchanged and still need no Node.js.
- Reject binaries built from an older browser asset preparation when a build is skipped. Each
  asset-consuming project records the preparation it built against. `dotnet publish --no-build`,
  `dotnet run --no-build`, and the `-NoBuild` test and smoke lanes now fail with a rebuild instruction
  instead of testing or shipping an embedded runtime bundle from before the last source change.
- Prove source-only browser asset preparation in CI: delete every generated output and both manifests,
  prepare again, and require identical bytes. A failed run restores the files it removed. CI keeps
  the ownership inventory and output hashes as a build artifact.
- Analyse the shared runtime and designer TypeScript in CodeQL. The workflow excluded the whole
  `ETL-SQL.ReportRuntime` project, which hid all 88 owners; it now excludes only generated outputs,
  vendor bundles, and map data. A consumer check fails if an exclusion hides an owner again.
- Add a Git-index ownership check for generated browser assets, run by pre-push, CI, and pre-release.
  It reports the exact removal plan and the ignore rules derived from the ownership inventory. It rejects an
  untracked or ignored owner, a staged edit to a generated file, and a page or project file naming
  an asset nobody owns. Generated outputs stay tracked until the delivery matrix is accepted.
- Prepare and verify browser assets before .NET builds in the Portal, Orchestrator service, and
  sandbox-worker images; preserve prepared bytes during Portal publish. Keep the alert evaluator's
  Orchestrator client inside its per-run scope
  so Portal startup succeeds with dependency scope validation enabled.
- Cancel VSIX packaging commands and their descendants on Ctrl+C or SIGTERM. Wait for shutdown,
  release archive readers, and remove owned staging and locks before returning; preserve accepted packages.
- Route VSIX build/publish and pre-release validation through the locked unsigned coordinator.
  Build fresh UI/extension output, inspect bundled tools and assets, and validate archive hashes and
  executable modes before replacing accepted packages. Preserve developer output and reject changed inputs.
- Add a BCL inspector for bundled tool versions, native architectures, runtime targets, and
  file hashes before VSIX assembly. Verify real SDK fixtures, including compressed metadata.
- Add a locked unsigned VSIX toolchain and archive verification. Preserve dependency licenses and
  reject signing requests, inconsistent installs, stale payloads, and mismatched package targets.
- Compile Orchestrator job table actions and run overrides from strict TypeScript. Job updates and
  deletion send the loaded version; rejected writes do not produce success notices, and pending
  actions and replaced dialogs ignore duplicate or late work.
- Update CodeQL security analysis workflow action dependencies to v4.37.9.
- Compile the admin users panel, API handling, and response validation from strict TypeScript using
  reflected C# user, role-catalog, and bulk-status contracts.
- Compile admin groups and membership from strict TypeScript, with reflected C# snapshot and mutation
  receipts identifying the target group, version, and changed or skipped users.
- Compile admin folders and permissions from strict TypeScript, with reflected C# ACL snapshots,
  permission names/ranks, and grant/revoke receipts identifying their targets and new folder version.
- Compile admin report publication, script selection, API handling, and response validation from strict
  TypeScript, using reflected C# report catalogs, validation results, and publication requests.
- Compile admin audit browsing and CSV export from strict TypeScript with reflected C# paged audit contracts.
- Compile admin subscriptions, parameter editing, API handling, and response validation from strict
  TypeScript using reflected C# subscription, parameter, history, and bulk-status contracts.
- Compile admin settings and page composition from strict TypeScript, with reflected C# settings,
  branding, and connection-status contracts and disposal of every mounted panel.
- Compile Portal shell, login, documentation, secret administration, operational-chart, and UI helper modules from strict
  TypeScript. Browser DTO declarations now include generic paged responses and serialized date types.
- Compile the Portal Designer and Studio pages and catalog persistence callbacks from strict TypeScript,
  validating authoring responses against C#-generated contracts.
- Compile the Operations dashboard, response validators, and user-directory paging from strict
  TypeScript backed by C# browser declarations.
- Compile the Portal API client and authentication transport from strict TypeScript, with mutation
  request contracts generated from C# and validated authentication responses.
- Compile the control-plane dashboard, view rendering, and response validation from strict TypeScript
  using the live C# platform contracts.
- Compile triage rendering, response validation, and polling interactions from strict TypeScript
  backed by C# run, quality-failure, and statement-metric contracts.
- Compile gateway administration, fleet rendering, response validation, and connection-wizard
  integration from strict TypeScript with C# enrollment, session, discovery, and diagnostic contracts.
- Compile policy authority administration, rendering, and response validation from strict TypeScript
  using C# signer, validation, policy-version, machine, and mutation contracts.
- Compile shared connection administration and rendering from strict TypeScript, with C# catalog,
  diagnostic, import, and parsing contracts and the shared authenticated wizard adapter.
- Compile the data-quality queue, rendering, state, and response validation from strict TypeScript
  using C# queue, row, trend, rule, and submission contracts.
- Compile dataset administration, markup, and response validation from strict TypeScript using C#
  catalog, row, statistics, permissions, and mutation declarations.
- Compile the lineage catalog controller, rendering, and response validation from strict TypeScript
  using C# history, stewardship, protected-data, suggestion, impact, and audit declarations.
- Compile the governance controller, markup, and response validation from strict TypeScript,
  with governance DTO and mutation receipt declarations reflected from C#.
- Prepare browser assets before build and packaging entry points. Direct .NET builds verify a hashed
  asset manifest and fail with the preparation command when assets or sources are missing or stale.
- Discover browser consumer checks automatically in CI so new checks enter the gate.
- Add a tenant-scoped scheduled-job activity API with authorized counts, server pagination,
  lease-backed queued/running state, and UTC-day success/failure membership by immutable job ID.
- Enable the Portal Orchestrator's four metric chips with server filters, search and status criteria,
  pagination, and counts limited to readable jobs. Activity loading and polling use strict TypeScript.

### Security

- Update `System.Security.Cryptography.Pkcs` to 10.0.13 for two .NET denial-of-service advisories,
  CVE-2026-84008 (high) and CVE-2026-70162 (moderate). Connectors, the Orchestrator, and reporting
  had pulled in 8.0.1, 9.0.13, and 10.0.0 transitively. Builds were refusing to restore once NuGet
  audit reported the advisories.
- The report runtime removes script-capable content from chart and micro-chart SVG before adding it
  to the page: script, embedded documents, animation, event handlers and external links. It no
  longer writes text that fails to parse as SVG as markup; a "safe" helper had fallen back to
  `innerHTML` for exactly that input. The server already escapes chart text; this protects hosts
  without the Portal's CSP, such as exported HTML and the desktop Player. Found in the first
  CodeQL scan of the browser sources.
- Installed service secrets are no longer readable by every local user. The JWT signing secret,
  dataset at-rest key, Orchestrator API key, identity signing secret and first-run password sat in
  `appsettings.json`. The CLI shares that file, so it is readable by all local users on Linux and by
  `Users` under Program Files on Windows. Anyone who could read it could forge Portal sign-ins. The
  installers now move these values to `appsettings.secrets.json`, which only the service account and
  root (`640 root:etlsql`) or Administrators and SYSTEM can read; upgrades move existing values
  there. The Portal, Orchestrator and CLI read the file after `appsettings.json` and before
  environment variables, and skip it when it is unreadable. `etl-sql admin backup` includes it, and
  `config setup-jwt --update` writes the new secret there.
- The DEB's maintainer scripts no longer follow links in folders the service account owns. They
  had rewritten `appsettings.json` as root in a service-owned folder. They now refuse a
  configuration that is not a regular file, and keep the pre-upgrade copy in a root-only folder.

### Fixed

- `admin backup` on an installed system includes the Orchestrator database. The service keeps it
  under its own account's local application data, but the CLI looked for `etlsql.db` beside the
  binaries and silently left it out. The MSI and DEB now record the service's path in
  `Portal:Orchestrator:DatabasePath`, which `admin backup` and `migrate-database` already read, and
  `admin backup` warns when the file is absent. Both installer certifications back up a fresh
  install and check the archive. `admin backup` and `admin restore` also record their outcome in
  that database, so the Portal's backup report and operations posture see them; they wrote it to
  the operator's own job history, which the services never read.
- Installed Portal and Orchestrator services start without hand-edited configuration. Since
  v0.11.0 a fresh Portal refused to start without a dataset at-rest key and a first-run
  administrator password, and the Orchestrator without an identity signing secret. The installers
  set none of them. The MSI and DEB now generate the keys and a one-time administrator password,
  readable only by Administrators and SYSTEM (`first-run-password.txt` in the install folder) or
  root (`/etc/etl-sql/first-run-password`). The Portal requires a new password at first sign-in.
- Linux services start. The DEB's service account has no home directory, so both single-file hosts
  failed before running any code. The units now give it systemd-managed state and cache
  directories. A DEB upgrade also restarts the services; before, they kept running the replaced
  executables.
- Upgrades keep the installed configuration. Both installers replaced `appsettings.json` with the
  package defaults and generated new secrets, which signed everyone out and dropped operator
  settings. They now carry the installed values forward and add only keys new in the release.
  Operator safe zones are kept rather than replaced. A workstation-only MSI upgrade still replaces
  the file.
- Packages no longer ship seven stray Portal snapshot files that contained a build machine's path.
  The DEB build refuses a publish folder that holds runtime state such as a database or key ring.
- WorkstationEditor serves bundled GeoJSON maps with the correct media type. Published Player,
  editor, and offline-report runtime checks pass without Node on the product path.
- Packaged VS Code extensions retain dependency UMD entry points needed for activation. Archive
  validation rejects missing dependency entry points; real designer, preview, and asset-watch
  checks pass. Supporting package and CI results are recorded in the
  [browser asset acceptance record](docs/releases/v0.21.0-browser-asset-acceptance.md).

- Recover Studio's editor after a failed CodeMirror download without losing either tab's edits,
  including typing during Retry. Explain unavailable helper writes in basic mode. Bound Portal
  session/catalog startup to 15 seconds, verify identity after refresh, and preserve existing kept
  drafts through failed refresh, sign-in and startup retry.
- Keep Studio run IDs and report an unknown outcome when an execution response is lost. Results stay
  with the document that ran, even after switching tabs. Forward Engine-panel prefix consent to the
  desktop guard and display server refusals. Helper previews now validate explicit variable/staging
  context and support bounded native reads through SQLite connections opened read-only. Desktop
  helpers cap result rows at 1 MiB and display truncation without treating omitted rows as an empty query.
- Keep a visual where the Studio inspector's **Col**, **Row**, **W** and **H** fields put it. The
  fields moved the card on screen without writing the layout to the script, so the visual went
  back on the next reload. They now write it, stay inside the twelve-column grid, and respect a
  locked visual.
- Keep keyboard focus when a new Studio document opens. Focus was left on the hidden Home card, so
  the next Tab started from the top of the page; it now lands on the document's tab.
- Give screen readers what Studio was missing: the script editor has a name, the Canvas, Split,
  Code and Model toggles say which is on, and **Create** with an empty name says why it did nothing.
- Show a row-level-secured report in the Portal. A report that filters rows by the viewer keeps no
  shared snapshot, and the viewer, its filters and export all read only snapshots, so a reader who
  ran one was returned to "Ready for first run". These reports now open live, labelled
  **Live · your rows**: each reader's rows are produced under their own identity and nothing is
  stored. Filters, saved views, export and **Subscribe** work from that same result, and Read on
  the folder is enough to open one; a service account needs the `reports.execute` scope, because
  opening or exporting one runs it. Saving the report's script again ends its readers' sessions, so
  a changed filter applies on their next request. A run of such a report no longer leaves its rows
  in snapshot storage, where nothing pruned them.
- Keep ODBC and Snowflake table views on live shared transaction state. Disposing a view no longer
  rolls back its owner's transaction or retries a transaction that already completed.
- Stop replaying ambiguous BigQuery streaming inserts, including SDK transport retries. Fail with
  reconciliation guidance, sanitize transport failures, and serialize engine decimals without precision loss.
- Allow NULL keys through the uniqueness fallback scan as well as the index builder.
- Observe failed LSP debounce actions, cancel both analysis queues when a document closes, and reject
  negative completion line positions without crashing.

- Read a scalar subquery again after the data it reads has changed. A subquery repeated later in
  the same script answered from its first evaluation, so `ASSERT (SELECT COUNT(*) FROM #t) = 3`,
  an `INSERT`, then the same subquery still returned 3, and a count taken after `DROP TABLE`
  still saw the table. The engine now forgets cached subquery answers after any statement other
  than a plain query. Consecutive queries still share one evaluation.
- Name the statement that failed in a job run's statement log. A statement that threw was not
  measured, so the log marked the statement before it as failed. Portal Studio's run panel and
  `eng.job_statement_metrics` showed the wrong line beside the error.
- Let a Portal reader save a report view. **Views → Save current view as…** threw inside the
  report frame, which had never loaded the feedback module; the name prompt, confirmations and
  notices raised from inside a Portal report were all affected.

- Refresh a report once per completed refresh job. The Portal's poller looks back a minute when it
  starts, and a report link did not remember the completion it had already acted on, so a restart
  shortly after a scheduled refresh ran the report again.

- Make Portal and Orchestrator test fixtures disable engine file sinks when application file logging
  is disabled; dedicated file-logging tests still use the real configured sink.
- Preserve untracked authored files during browser-asset branch cleanup. The new cleanup command
  previews inventory-owned leftovers and verifies hashes and Git tracking before removal.

- Fix codebase-audit defects. Keep a `WithTable` clone inside the open transaction on ODBC and
  Snowflake. Carry single and composite in-memory indexes through a column rename, and let a
  single-column unique index hold many NULLs. Give BigQuery streaming rows a stable insert id so a
  retry cannot duplicate them. Stop a failed session-cache eviction pass from ending the Portal
  process. Make ad-hoc Orchestrator job status changes atomic, scope those jobs to their tenant,
  and use full GUID ids. Filter the scheduled-job list by tenant in SQL before paging. Escape
  quotes in Postgres `COPY` column names. Redact the Gateway's local failure log. Clamp the
  completion column and give the LSP debounce one disposer.
- Cut avoidable work in connectors: FTP calls are asynchronous and cancellable, Avro reads and
  writes one background task per batch instead of per row, and JSON, XML, and Excel output stream
  rows to disk instead of building the whole file in memory. The XML writer also stops enumerating
  its source twice.
- Keep a spilled `ORDER BY` as a stream through `OFFSET` / `LIMIT` and projection instead of
  collecting the sorted rows into memory again, including `TOP … PERCENT`. Percentage replay
  and other Arrow spill paths preserve decimal precision and scale instead of rounding values to
  nine decimal places, including native column batches.
- Answer the Orchestrator job, schedule, and notification lists with one grant lookup per page
  instead of one per row.
- Replace the default machine key, a digest of the host and account name, with a random key
  generated per installation. Values encrypted under the old key are no longer readable. See
  [BREAKING_CHANGES.md](BREAKING_CHANGES.md).
- Return the `GENERATE JWT_SECRET` secret as a result row instead of writing it to the log.
- Preserve legacy Orchestrator data when upgrading PostgreSQL schemas to snake_case. Recognize
  PostgreSQL-folded table and column names, including script hashes and lease fields. Rename each
  table transactionally, reject ambiguous table/column collisions, and propagate migration failures
  and cancellation instead of silently continuing with an incomplete schema.
- Stop the capacity driver's process sampling from inflating the latencies it reports on Windows. It
  ran PowerShell synchronously, which froze the event loop that sends and times requests; a request
  to a local stub measured about 300 ms and now measures under 1 ms.
- Install the Desktop Player's report runtime with the Workstation feature. The Windows installer
  shipped `ETL-SQL-Player.exe` there but its scripts and styles only with the Portal features, so a
  workstation-only install opened reports with no runtime. The MSI certification now checks this in
  the package and after the upgrade.
- Start the Linux CLI and hosts for an account that has no `~/.local/share` yet. Start-up failed with
  "Local application data directory could not be resolved" before any command ran, including
  `--version`. A new user or service account is in exactly that state.
- Report unavailable Orchestrator schedule and notification catalogs as unavailable. A failed or
  refused read returned an empty list, so the page showed "No shared schedules defined yet" and a
  count of zero. The Portal now answers 503 or 403, and the page clears stale rows and counts.
- Require an administrator to stop the Orchestrator at the service itself. `/management/stop` checked
  only the API key, so any caller the Portal signed for could stop the scheduler. Where federated
  identity is required the service now refuses a non-administrator; legacy mode is unchanged.
- Let bundle jobs be created from the Orchestrator page. The dialog sent a job type the service does
  not have, so every bundle job was refused. A bundle is now sent as a script target at its URI.
- Wire the Orchestrator page's "Unowned objects" button. It opened nothing. Administrators can now
  list jobs, schedules, and notifications that have no owner and assign one, confirmed by receipt.
- Keep the interval a job is created with. The Orchestrator service stored every job created from
  the Portal as hourly, so a job set to run every two days at 03:30 ran every hour. Interval, unit,
  and time of day are now stored and validated; a job created on a shared schedule sends none.
- Start the New Job dialog from its defaults each time it opens. It kept the previous job's target,
  schedule mode, and interval.
- Style the owner and grant fields on the Orchestrator page; they rendered as bare browser controls.
- Redraw a governance tab opened while a scan's reload is still in flight. It stayed on "Loading
  governance data…" until the page was refreshed.
- Sort the administrator's subscription list by report and name, and find subscriptions by
  recipient. The list sorted and searched the encrypted recipients column, so pages came back in
  an arbitrary order and a search for a recipient's address found nothing.
- Refuse a manual job trigger or checkpoint resume on an overloaded Orchestrator node with `503`
  and `Retry-After`. The node answered "queued", then dropped the run: nothing executed, no history
  row was written, and the audit trail recorded a trigger that never happened.
- Stop a starting Orchestrator node from reporting itself overloaded. Its first CPU sample was
  taken within a millisecond of start-up, where two busy threads read as 100% of every core, so
  the node refused work and published a false overload for its first second.
- Show subfolders in the reader's folder tree. The server returns folders nested under their
  parents, but the catalog page read the list as flat and discarded each folder's children, so a
  subfolder could be reached only through search.
- Stop the catalog page from loading for someone who is not signed in. The page redirected to the
  login page and then kept running and calling the API.
- Keep one view in charge of the catalog page. The library, report viewer, subscriptions, and
  governance views shared the main area with no owner, so a slow read from a view the reader had
  left could replace the one they were looking at. A library view that cannot be read now shows the
  server's reason with a retry, and the folder tree reports a failure and reloads.
- Keep the folder search box in place while typing. Each keystroke redrew the whole list, including
  the box being typed in. A favorite is now set once per click and shown after the service accepts it.
- Stop a finished report run from pulling the reader back to a page they left. The wait kept
  polling for up to three minutes after the reader opened another view, then replaced that view
  with the report. Leaving the viewer now ends the wait; the run still completes on the server.
- Report a run that the Portal loses contact with. Every failed status check was swallowed, so an
  outage showed "Waiting for results" for three minutes and then "Timed out". Five consecutive
  failures now end the wait with the reason.
- Say when a report's downstream list is incomplete. A failed lineage lookup was treated as "no
  downstream reports". Structure, dependency, and history dialogs show the server's reason for a
  failure, and a response that arrives after the dialog was closed or another report was opened is
  discarded. Back from a report opened by link returns to the library instead of doing nothing.
- Require a report's parameters before a reader can subscribe to it. When the parameter definitions
  could not be read, the Subscribe dialog hid the section and created the subscription without
  them, and the parameter editor fell back to free-text fields. Both now say the definitions are
  unavailable and do not save. A dialog opened for one report can no longer show another's parameters.
- Confirm a reader's pause, resume, delete, and parameter changes by receipt against the loaded
  version, one change per subscription at a time, and say when an outcome is unconfirmed. A failed
  subscription list shows the reason and a retry instead of a generic message, and a list read that
  finishes after the reader moved to another view no longer replaces that view.
- Offer only the Link format when no delivery connection can be used. A failed connection read left
  an "Error loading connections" option that could still be submitted.
- Restrict stopping the Orchestrator service from the Portal to administrators, and confirm the
  service's answer. The route accepted any Orchestrator role, including read-only viewers, and
  answered "Stop signal sent" whatever the service replied. The page's Stop button, which had no
  handler, now asks for confirmation; the Restart button, which had no operation behind it, is removed.
- Show today's schedule on the Orchestrator page. The 24-hour timeline was drawn through a chart
  renderer with no time axis, so every bar had zero height and clicking did nothing. It is now a
  keyboard-reachable strip with one row per job due today.
- Stop the Orchestrator page from loading for someone who may not use it. A signed-out or
  unauthorized visitor was redirected while the rest of the page kept running and calling the API.
- Report a job that was created without its shared schedule. The create dialog swallowed a failed
  attach and announced only "created". It also lists each published bundle once with its newest
  version instead of "v1", and says which picker could not be read.
- Make the Orchestrator job Access panel work. It called its renderer with the wrong arguments
  and wired buttons the renderer never emitted, so it showed an exception message and grants and
  ownership could not be administered from the page. Grant, revoke, and owner changes are now
  confirmed by status, and a refused grant list explains the refusal.
- Make "Save script" on the Orchestrator job panel work. The editor was created asynchronously
  and never awaited, so saving threw on click. A save now sends the loaded job version and adopts
  the new one, so a second save in the same session is not rejected as stale.
- Keep one job's detail from being drawn under another job. Schedules, notifications, watermarks,
  history, grants, and tab content belong to the opening that requested them; selecting another
  job, closing the panel, or leaving the page discards responses still in flight.
- Report a job's data quality from its latest run. The panel labelled one arbitrary run's counts
  as totals, showed zeros when a source failed, read fields the service does not send, and showed
  a "Stewardship Coverage" value that was always "Active". Each source now reports its own failure.
- Confirm attach, detach, watermark, and resume requests by status before announcing them, and
  show the service's reason when one is refused. An attach dialog whose catalog cannot be read
  says so instead of offering an empty list.
- Report a failed Orchestrator job detail read as unavailable, refused, or missing. Run history,
  attached schedules and notifications, and watermarks answered an empty list when the service
  did not answer, so a job appeared to have no runs and nothing attached.
- Confirm Orchestrator schedule and notification writes by their documented status before
  announcing them. Keep a row locked while its write is pending, and keep a late response from
  closing a dialog reopened for another definition. Show the service's reason for a refused write.
- Report a test notification as sent only when it was delivered. A skipped dispatch (HTTP 202)
  was announced as sent; skipped and failed dispatches now show the endpoint's reason.
- Stop showing "0 jobs" for every schedule and notification. Attachments were never counted, so
  the column is omitted until they are.
- Let the Portal start on PostgreSQL after the snake_case schema migration. The migration renamed
  two indexes under names no PostgreSQL catalog had: the refresh-token index, whose original
  PostgreSQL migration never ran, and the alert-notification index, which PostgreSQL stored under
  a 63-character name. The migration now renames what exists and creates the missing unique index.
- Keep third-party inventory entries on their declared NuGet versions and honor the configured
  package cache. Reject metadata that describes a different version.
- Generate browser DTO, route, and API contracts as a staged set. Reject stopped generator hosts,
  preserve contracts on failure, and recover interrupted promotion before asset consumers proceed.
- Prepare browser assets before pre-push formatting and on every pre-release resume. Block
  cached consumers after failed prerequisites and fingerprint dirty source contents with UTF-8 paths.
- Prepare browser assets before smoke and test-lane runs. In no-build mode, reject stale
  sources and missing host outputs without repairing prepared assets.
- Prepare browser assets before either debug build script invokes .NET. Preserve checkout
  path arguments and propagate failed preparation and asset checks to the caller.
- Restore the locked browser compiler and prepare assets before CI/release/certification build
  steps. Keep release-tag validation before dependency restore and run all consumer checks in CI.
- Add lease-fenced scheduled-job activity storage contracts and a tenant-scoped, distinct-job
  projection of UTC-day outcomes.
- Detect changed or added browser generator helpers, host asset-selection files, and retained Portal
  markup/styles in read-only asset and MSBuild verification. Preserve prepared files on stale checks.
- Reject unsupported Node.js and missing, mismatched, or broken restored TypeScript compilers before
  preparing browser assets. Enforce the supported Node.js/npm versions during dependency restore.
- Preflight browser compiler, offline bundle, and host-copy outputs before writing assets. Preserve
  local edits and require validated output paths and previous hashes for obsolete-file cleanup.

- Reload the sandbox's complete browser module graph while preserving its selected story, fixture,
  and theme. Dispose the previous story before reload and preserve valid delivery files after a compiler error.
- Preserve saved Orchestrator keys when the key field is blank and retain explicit clears after a
  restart. Persist settings atomically before changing runtime values; failed writes and invalid
  branding URLs leave the previous settings active.
- Verify staged C# whitespace from an isolated index snapshot so partial commits preserve
  unrelated working-tree edits.
- Preserve settings and branding drafts across late reads and saves. Require explicit refresh after
  unconfirmed writes and report failed connection-status reads as unconfirmed. Keep accepted branding
  when an older public branding read completes.
- Capture each proxied Orchestrator request's destination and key together so concurrent settings
  changes cannot mix configurations.
- Keep subscription parameter and history responses bound to their original dialogs. Capture the
  target, version, and parameter values before saving; late writes preserve newer drafts. Reject
  unavailable parameter definitions, clear empty overrides, report partial bulk changes, and require
  explicit refresh after an unconfirmed write. Offer state refresh inside the parameter dialog.
  Return sanitized HTTP 503 responses when scheduler trigger history cannot be read.
- Resolve startup PII maintenance table and column names from the live EF mappings so encryption
  maintenance continues after the snake_case schema migration.
- Locate the checkout from its solution marker so documentation checks support isolated .NET build
  output directories.
- Retain audit entries with no account, removed accounts, or accounts outside the current tenant.
  Order timestamp ties by event ID, clamp page bounds, and expose every audit page. Validate CSV status,
  content type, and body before downloading; refresh expired tokens and discard stale reads/downloads.
  Show the existing 10,000-entry export limit and keep failed reads distinct from confirmed empty results.
- Preserve opened report versions and publication drafts across refreshes and delayed work. Keep
  superseded catalog/validation responses from replacing current results, require confirmed mutation
  receipts, prevent duplicate retry after unconfirmed publication, and hide publication in Disabled mode.
- Display nested folders and offer them as parents. Exclude a folder and its descendants from its
  own parent choices. Wire the folder permission editor and show permission names while preserving
  their stored numeric values. Preserve opened versions and rejected drafts, bind late ACL reads and
  confirmations to their original folder, and guard duplicate writes and disposed controllers.
  Require successful explicit refresh after an unconfirmed change, including cascading deletion.
  Reject undefined permission values before changing folder versions or recording grants.
- Keep late membership responses and confirmations bound to their original group. Preserve group
  editor versions and rejected member-picker selections, block duplicate and unconfirmed writes,
  and reconcile deleted groups through explicit refresh. Group renames refresh the selected member
  panel; partial additions, removals, and blocked group deletions report their actual outcomes.
- Load the initial admin user list after its state is initialized. Offer the server's current roles,
  including stewardship roles, and preserve unassigned or multiple roles during unrelated profile edits.
  Use the version captured when opening an editor and the update receipt's version for a following
  password reset. Announce password-reset success only after HTTP 204. Guard duplicate writes,
  superseded reads, discarded drafts, and unconfirmed mutation outcomes. Retry role-catalog loading
  without resetting the draft, and clear passwords when the users controller is disposed.
- Wait for the destination folder in the browser publish journey, which displays its form before
  the folder catalog response arrives.
- Reject unknown user roles before creating accounts or changing existing users. Commit new accounts,
  role assignments, and audit records together, including rollback when audit persistence fails.
  Preserve tenant-scoped creation and role changes for equal usernames in different tenants. Create-user
  receipts report the actual canonical roles, including an empty list when no role was requested.
- Clear governance quality counts and rows when their source is unavailable, reject malformed
  dashboards, and prevent superseded or disposed reads from replacing the current view. Validate
  job-bound trends and rules, load all job trends with bounded concurrency, and keep unavailable
  trends distinct from recorded zero counts. Closed trend dialogs cannot receive another job's late results.
- Require matching governance mutation receipts and HTTP statuses before announcing success. Block
  duplicate writes and require successful explicit refresh after an unconfirmed outcome, including
  leaving and remounting the view. Preserve glossary stewards, disabled flags, settings edits, and
  dialog drafts. Cancel and Escape restore dialog semantics and keyboard focus. Distinguish running
  scans from completed scans and label estate-wide finding totals and exceptions. Offer governance
  views to the seeded stewardship roles accepted by the server.
- Distinguish failed lineage and protected-data sources from empty results, reject mismatched impact
  responses, and prevent late reads from replacing another mode or a disposed explorer. Derive
  protected counts from the server's actual fields, include alerts in impact, populate ownership
  filters, isolate saved views by identity, and invalidate CSV export when query inputs change.
  Show one mode form, preserve keyboard tab focus, and include fractional seconds at the end of
  a selected UTC date range. Graph names and edge pairs cannot collide with object properties or separators.
- Clear stale dataset counts and incomplete statistics, reject late reads after viewer/panel changes,
  and guard duplicate or unconfirmed writes. Preserve opened edit versions and another dataset's draft
  during a save. Keep filters and sort criteria in CSV/XLSX exports, allow Refresh grants, clear blank
  TTL values, and keep picker keyboard focus inside the viewer. Serialize Parquet text as strings in
  dataset row and distinct-value responses, preserving Unicode, empty strings, and nulls.
- Exclude null cells from inclusive numeric dataset filters and ranges, keeping viewer counts,
  statistics, and exports consistent. Allow concurrent password-encrypted cache readers without
  requesting write access or locking other readers out.
- Distinguish unavailable quality sources from empty results and clear stale queue counts. Reject
  superseded reads, mismatched submission status, and late work after disposal or identity changes.
  Require accepted submission receipts, guard duplicate/unconfirmed writes, revalidate stored job
  metadata per identity, and retain row edits and keyboard focus during polling. Apply disposition
  updates to the reviewed row status, including recovery of replaying claims without source-value edits.
  Clear row previews when refreshed target metadata revokes readability, and cancel pending preview
  reads. Preserve edits for row IDs and column names that match built-in object properties.
- Preserve gateway bindings and discovered connector types when editing shared connections. Reject
  incomplete diagnostics, masked display values, and malformed import/verification responses. Guard
  stale reads and duplicate writes, clear stale verification results, and require refresh after an
  unconfirmed mutation. Option validation reports line numbers without echoing possible credentials.
- Bind policy administration rows and pending actions to their loaded tenant/environment. Reject
  stale validation results and incomplete metadata/receipts, prevent duplicate submissions, and
  require explicit refresh after unconfirmed mutations. Preserve local expiry time across daylight
  saving changes and validate canary selectors, machine IDs, and certificate thumbprints.
- Show missing gateway fleet data as unavailable, count clusters once across enrollment history,
  and clear one-time tokens and setup commands on dismissal or disposal. Guard stale responses and
  duplicate mutations, require matching enrollment/revocation receipts, and quote PowerShell setup
  arguments. Validate binding metadata before opening the wizard and preserve keyboard dialog focus.
- Keep running jobs visible on quiet triage boards and show incomplete run evidence as unavailable.
  Preserve incident selection and keyboard focus across reordered polls. Guard late requests and
  duplicate batch reruns, report per-job outcomes, and require explicit refresh after an unconfirmed response.
- Show unavailable control-plane metadata instead of empty tenant/audit results after failed requests.
  Reject superseded loads and unconfirmed mutation receipts, prevent duplicate submissions, and
  preserve report-session quotas when editing jobs/storage. Add keyboard tabs, dialog focus handling,
  and explicit refresh recovery. Label static fleet configuration separately from live health evidence.
- Preserve native HTTP headers and request bodies in the Portal client, including version headers
  and credentials carried by a `Request`. Attach stored credentials only to same-origin API requests.
- Share concurrent token refreshes, reject malformed credentials, and prevent late responses from
  restoring a signed-out session or replacing a new identity. Clear local credentials before logout
  while preserving server revocation when the access token has expired.
- Retain HTTP status for malformed error payloads and accept only the password-change middleware's
  redirect hint. Remove the obsolete unpaged user-list response schema.
- Clear stale Operations counts and distinguish unavailable sources from empty results. Guard refresh
  ordering and disposal, prevent duplicate submissions, and clear one-time credentials on dismissal.
- Read paginated administration user responses correctly and include every page in service-account
  owner selection. Display administrative-service recipients as the string returned by the server.
- Release dialog focus handlers when their controller is disposed.
- Give Portal browser journeys an isolated authenticated Orchestrator so page console checks
  exercise working activity endpoints. Remove their redundant fixed delay after network-idle readiness.
- Restore the previous connector registry after scoped tests, including constructor failures.
- Scan tracked source files directly for developer-specific paths so ignored VS Code test caches
  and their unreadable runtime endpoints cannot stop documentation validation.
- Allow equal scheduled-job names in separate tenants to start independently. Recheck the fenced
  lease after waiting for concurrency capacity so a reclaimed lease cannot start stale execution.
- Clear stale Orchestrator activity when the connection fails and reload the table and timeline
  catalog after recovery. Preserve keyboard focus during automatic table refresh.
- Read the first-login password-change requirement from the issued JWT claim, handle login lockout
  responses, and reject malformed authentication responses before storing credentials.
- Sign out from the documentation page through the existing authentication API and show the selected
  documentation search section in its heading.
- Reject foreign SSO redirect targets and malformed navigation responses before applying UI changes.
- Select nested operational graph marks correctly and remove chart click listeners on disposal.
- Support folder pickers that provide only a parent selector.
- Generate missing browser host directories and remove obsolete owned outputs after source renames
  or deletions. Reject incorrectly cased browser imports before they reach Linux packaging.
- Run the complete browser asset pipeline in watch mode without blocking startup. Reject source
  changes during preparation before certifying its manifest, and exclude temporary test modules
  from generated assets and packages.
- Reject malformed secret-store responses, ignore superseded refreshes, and remove secret-admin
  listeners on disposal.
- Include the canonical Portal stylesheet in standalone WorkstationEditor build and publish output.
- Preserve the original authored script when opening and saving in Designer, refresh expired access
  tokens through the Portal client, and offer Retry when report/session loading fails.
- Map compiled snapshot columns by visual name so Designer chart previews receive their data mappings.
- Preserve nullable cells in generated browser declarations for nested collections. Resolve shared
  module dependencies against their canonical owners when a Portal module imports them.

## [0.20.1] — 2026-10-06

For complete release details, highlights, and migration notes, see [Release Notes v0.20.1](docs/releases/v0.20.1.md).

### Security

- Sanitize SVG rendering against XML entity expansion (`js/xml-bomb`) and DOM injection across native charts, tables, and card sparklines.
- Remove format string interpolation in parameter control validation warnings (`js/tainted-format-string`).
- Replace innerHTML with textContent and DOM APIs in multiselect filter toggles.
- Update CodeQL security analysis workflow configuration to exclude generated runtime bundles, client-side ReportRuntime assets, and synced host asset directories from duplicate scans.
- Add pre-tagging verification in release checklist asserting zero open CodeQL security and quality issues on main.

### Documentation

- Update migration guide baseline to reflect published v0.20.0 release.

## [0.20.0] — 2026-10-06

For complete release details, highlights, and migration notes, see [Release Notes v0.20.0](docs/releases/v0.20.0.md).

### Added

- Deployment-profile evidence distinguishes Shared SaaS application isolation and sandbox policy
  contracts from live hardened-runtime and hosted-production certification. Release archives reject
  claim text or scope that differs from the executed evidence and preserve uncovered work. Canary
  reports also state their deterministic adapter scope and live regional/notification gaps.

- Transposed fixed-aspect AREA charts support paired confidence bounds with existing placement and
  interpolation modes. Guarded contracts preserve CONFIDENCE_LOW/HIGH intent, crossing bound order,
  gaps and raw interval descriptions. DATA nudges translate each whole band cross-section from its
  authored low-bound anchor.
- Ordinary transposed fixed-aspect AREA and ribbons accept SMOOTH, STEP_BEFORE and STEP_AFTER.
  Both boundaries interpolate after scale mapping and placement, preserve crossing bound order,
  and close with the correct reversed lower boundary. Guarded contracts, SVG/static export and
  raw-interval terminal output preserve gaps, facets and authored values.
- Ordinary transposed fixed-aspect LINE charts accept SMOOTH, STEP_BEFORE and STEP_AFTER with
  GAP handling and existing placement modes. Curves follow mapped, displaced vertices through
  logarithmic/reversed scales and facets. Versioned contracts preserve interpolation intent;
  native SVG, static export, terminal paths and raw-value fallback retain their defined semantics.
- Ordinary transposed AREA aspect charts accept deterministic stable-key jitter. Each cross-section
  moves both bounds together through reversal, logarithmic axes, facets and resize. Raw values, domains,
  gaps and displayed spans remain intact; reordered rows retain offsets by key.

- Ordinary transposed AREA aspect charts accept DATA nudges anchored to the scalar Y vertex or
  authored ribbon start. Both bounds keep their displayed span through original scales, side legends,
  reversal, logarithmic axes, facets and resize. Raw values and domains remain intact; gaps keep zero offset.

- Ordinary transposed AREA aspect charts accept EM/BAND nudges. Both ribbon bounds and zero baselines
  translate together through reversal, logarithmic scales, facets and resize without changing raw values.

- Ordinary transposed LINE aspect charts accept EM/BAND/DATA nudges and deterministic stable-key jitter.
  Paths, symbols and labels share each vertex's physical displacement through reversal, logarithmic
  scales, facets and resize; raw values remain intact.

- Conditioned Cartesian and transposed LINE, zero-baseline AREA and ribbons support SMOOTH,
  STEP_BEFORE and STEP_AFTER with GAP/CONNECT/ZERO, decorations, series, facets and optional aspect.
  Guarded ChartSpec v10 and PlotPlan v13 retain semantic controls and step corners. Native SVG/PDF,
  terminal and accessible output preserve source ownership and raw values.

- Straight Cartesian and transposed Cartesian LINE, zero-baseline AREA and ribbons support row-owned
  SIZE/SHAPE endpoint symbols and TEXT annotations with GAP/CONNECT/ZERO, series, facets and optional
  aspect ratios. Missing endpoints have no symbol; scalar ZERO retains raw nulls. Guarded ChartSpec v9
  and PlotPlan v12 preserve anchors and presentation across native SVG, PDF, terminal and fallback.

- Transposed Cartesian LINE, zero-baseline AREA and ribbons support source-owned COLOR/OPACITY
  conditions with GAP/CONNECT/ZERO, categorical series, facets and optional physical aspect ratios.
  Raw nulls remain distinct from resolved zero geometry across SVG, terminal and accessible output.
  Guarded ChartSpec v8 and PlotPlan v11 preserve semantic axes and connection ownership.

- Single-layer Cartesian AREA ribbons support source-owned COLOR/OPACITY conditions on adjacent
  X/Y_START/Y_END cross-sections. Both bounds define the domain and remain visible in terminal
  and accessible output; missing bounds break the run and crossing bounds retain their authored order.

- Single-layer Cartesian AREA charts support source-owned COLOR/OPACITY strips with an explicit
  zero baseline, quantitative X/Y, linear scales, GAP handling and LINEAR interpolation. The Y
  domain includes zero; SVG, terminal and accessible output preserve the same connection ownership.

- Single-layer Cartesian LINE charts support source-owned COLOR/OPACITY conditions with quantitative
  X/Y, linear scales, GAP handling and LINEAR interpolation. SVG, terminal and accessible output
  share resolved connections; the form uses guarded ChartSpec v3 and PlotPlan v5 envelopes.

- Polar ARC charts support ZERO/NORMALIZE radial stacks with equal category sectors, non-negative
  radius contributions, and shared SVG, terminal, accessibility and PDF semantics. Radial plans
  use a v4 envelope; existing chart plans retain v3.

- Analytics overlays are chosen from controls in Studio's format inspector instead of typed into a
  text box. Goals, averages, reference lines and bands, trend lines, moving averages, forecasts,
  running totals, and percent of total each get a card with their values, line style, colour, and
  label. Only the overlays a chart's build accepts are offered, and a card is written once it is
  complete. An overlay the editor cannot write back exactly keeps its own read-only card.

- Tooltips are authored from Studio's inspector: static text, a formatted field list from the
  hovered row (`TOOLTIP (FIELDS (Region, Revenue FORMAT 'C0'))`), or a popover of other visuals or a
  container. A popover visual receives the hovered value as `@hover_value`, and **Show Detail for the
  hovered Region** writes the filter that reads it into that visual's query. A tooltip the editor
  cannot write back exactly is left as written.

- Cross-filtering, drill-down, and drill-through are authored from Studio's inspector.
  **Cross-filtering** links a visual, and **A selection here reaches** ticks which visuals a
  selection may reach (`EMIT_FILTER`). A selection arrives as a parameter named after the clicked
  column. When a linked visual's query does not read it, the panel says so, and **Filter this visual
  on @Region** writes `WHERE @Region = 'All' OR Region = @Region` and declares the parameter.
  **When a data point is clicked** builds `DRILL_DOWN`, `DRILL_IN`, `NAVIGATE_PAGE`, and
  `SET_PARAMETER` actions from pickers, and offers to make a drill-down's target read the key.
  Tables get a **Row detail** editor for `ROW_DETAIL` (target, matched columns, row limit). A clause
  the editor cannot write back exactly is left as authored.

- Page headers and footers for paginated reports. A `TEXT` or `IMAGE` visual marked
  `PRINT_LAYOUT (BAND = HEADER | FOOTER)` prints at the top or bottom of every physical page
  instead of once in the body. Band text resolves `{{PAGE}}`, `{{PAGES}}`, `{{CURRENT_DATE}}`,
  `{{TITLE}}`, `{{@Parameter}}`, and `{Column FORMAT '…'}` from the band's own data. A declared
  footer replaces the built-in "Generated … Page X of Y" line, and the physical-page preview lists
  each page's bands. Studio's **Header + footer** step now writes bands, offers an image for the
  footer as well as the header, and inserts the title, parameters, and data fields.

- The Studio pipeline map reads as a pipeline. A labelled step's card is titled with its label, with
  the statement underneath (`read_users` over `SELECT INTO #staged_users`). Where a `#temp` table is
  handed from the step that wrote it to a step that reads it, the line carries its name in its own
  colour; when the reader is further down, the line arcs under the row instead of running behind
  the steps in between. New palette steps: **Expect schema** (`EXPECT SCHEMA #t (col TYPE [NOT
  NULL], …) [ON DRIFT WARN]`) under Validate, and **Drop #temp** (`DROP TABLE #t`) under Clean up.

- The Studio pipeline palette has a Transform group. **Filter & pick columns** keeps the columns you
  tick, adds calculated ones (`UPPER(UserName) AS UserNameUpper`), and filters rows; **Join** brings
  chosen columns across from a second `#temp` table, INNER or LEFT, matched on same-named keys; and
  **Summarise** groups rows and applies measures such as `SUM(Total) AS TotalSales`. Each writes
  `SELECT … INTO #next FROM #prev`. The `#temp` tables staged earlier in the script, and their
  columns, are offered by name, and the preview refuses an expression that would not parse.

- The Studio pipeline palette now follows an ETL pipeline: Extract, Validate, Load, files and
  folders, notifications, control flow, and an Advanced group holding native SQL. New steps:
  **Read a table** writes `SELECT … INTO #temp FROM connection.table [WHERE …]`, **Insert rows**
  writes `INSERT INTO connection.table (…) SELECT … FROM #temp`, and **Upsert rows** writes a
  `MERGE` on the key columns you pick. Tables are suggested from the connection, columns are ticked
  rather than typed, and every new task shows the exact statement it will write before it is added.
  Labelled `SELECT … INTO`, `INSERT` and `MERGE` statements already in a script are now canvas tasks.

- The Studio pipeline map draws each branch of a `PARALLEL` as its own lane: one row per branch,
  inside a band labelled "Branch N · runs in parallel", with the step after the block placed after
  all of them. A nested `PARALLEL` gets as many rows as its own branches.

- Editing a pipeline task on the Studio canvas now changes its fields, not just its label: file
  paths, assertion conditions and messages, mail recipients, sender, subject, body and connection,
  IF and WHILE conditions, FOR bounds and step, THROW messages, and WAITFOR delays. Each field is
  rewritten in place in the script, so options added by hand are kept. A field written as an
  expression or variable, such as a path built from `@dir`, is named in the editor and left for
  the script.

- An IF on the Studio pipeline canvas can now be given an ELSE. Select the IF and choose **Add
  ELSE**; the branch appears as its own card, and tasks dropped on it are written inside the
  `ELSE BEGIN … END`. The ELSE is inserted into the script's existing text, so **Remove ELSE** on
  an empty branch restores the file byte for byte. A branch that still holds tasks is not removed.
  `ELSE IF` chains stay script-only.

- The browser sources are linted. `eslint.config.mjs` at the repository root points `eslint:recommended` at the canonical shared assets and the Portal's own modules — the same sources the type gate covers — and `node scripts/lint-browser.mjs` gates them from pre-push and CI against `browser-lint-baseline.txt`, on the same shrink-only ratchet as the type baseline. A file ESLint cannot parse is never baselined.

### Changed

- Recalibrated Smoke and Standard scale references from two clean v0.19.0 control runs using the
  corrected isolated fixture. All 520 measurements and candidate/control/repeat comparisons passed
  with unchanged bands; both controls contribute to each reference and the historical files remain
  archived. Final-candidate release comparisons remain required.

- ReportPlayer and the VS Code extension no longer ship ETL-SQL Studio's browser modules, which
  neither loads. ReportPlayer receives the report runtime only; the extension receives the report
  designer and connection wizard, computed from their imports by `scripts/sync-assets.js`, which
  also removes stale copies and fails its `-Check` if one reappears. Studio ships in the Portal and
  the Workstation editor, the two hosts that mount it.

- Designer, script workbench, Studio, and guided authoring now compose focused TypeScript
  controllers for canvas editing, properties, execution, document navigation, governance, and
  authoring dialogs. Existing host entry points remain stable. Designer HTML escaping now handles
  `>` consistently, and its JSDoc references the complete options contract.

- Studio route tables are generated from registered Portal and WorkstationEditor endpoints.
  Validation checks shared paths and HTTP methods, while strict TypeScript checks route keys and
  complete pipeline palette coverage. Generated contract drift is checked by pre-push and CI.

- Shared toast, confirmation, and prompt dialogs now compile from strict TypeScript
  (`feedback.ts`), preserving classic-script loading and existing behavior.
- Shared report visuals now compile from strict TypeScript (`rt-visual.ts`), including visual
  dispatch, maximization, KPI cards, text, images, and HTML sanitization.
- Report headers, navigation, parameter prompts, dialogs, and pipeline consoles now compile from
  strict TypeScript (`rt-chrome.ts`) with unchanged executable behavior.
- Shared report actions now compile from strict TypeScript (`rt-actions.ts`). Parameter updates,
  navigation, visual refresh, and script execution preserve their existing executable behavior.
- Slicer, slider, search, checkbox, textbox, numberbox, and button controls now compile from strict
  TypeScript (`rt-controls-input.ts`). Parameter updates, validation, and accessible state retain
  their existing behavior.
- Absolute and relative date controls now compile from strict TypeScript (`rt-controls-date.ts`).
  Date restrictions, range validation, quick picks, and parameter updates retain their existing behavior.
- Shared report page and container layouts now compile from strict TypeScript (`rt-layout.ts`).
  Responsive layouts, physical pages, tabs, accordions, and drawers retain their existing behavior.
- Shared report theme resolution and scoped design tokens now compile from strict TypeScript
  (`rt-theme.ts`). CSS safety rules, theme selection, and generated executable behavior are unchanged.
- Shared report runtime data loading and export readiness (`rt-data.ts`) now compiles from strict
  TypeScript. Row loading, binary Apache Arrow IPC stream parsing with automatic JSON fallback,
  deferred row detection, image settle waiting, export readiness lifecycle signalling, and lazy row
  counters retain their existing behavior while maintaining full compatibility with the single-file
  offline bundle concatenator.
- Shared report runtime network transport and parameter updates (`rt-transport.ts`) now compiles
  from strict TypeScript. Network requests (`fetchJson`, `fetchText`), streaming responses (`fetchStream`),
  interactive parameter updates (`updateParameters`), and live data export readiness callbacks (`whenExportReady`)
  retain their existing behavior while maintaining full compatibility with the single-file offline bundle
  concatenator and zero production debug logging.
- Shared report runtime host mode and session state (`rt-state.ts`) now compiles from strict
  TypeScript. Offline host detection, web mode, VS Code webview integration, interactive state,
  frame scheduling, API base path normalization, parameter stores, and manifest lifecycle accessors
  retain their existing behavior while maintaining full compatibility with the single-file offline bundle
  concatenator.
- Studio's guided authoring surfaces and wizard dialogs (`designer/studio-authoring.ts`) now
  compile from strict TypeScript. Guided authoring dialogs, pipeline task editors, run plan confirmation,
  chart builders, step-by-step authoring wizards (choose data, parameters, details, totals, furniture,
  preview, export, visuals, cross-filter), data sampling checks, and visual source bindings retain their
  existing behavior while enforcing host neutrality, canonical `mutate` mechanics, pre-sanitized HTML
  guarantees, and JSDoc typedef blocks.
- Studio's connection authoring wizard (`designer/connection-wizard.ts`) now compiles from strict
  TypeScript. Connector schemas, option descriptors, gateway resource discovery, shared connections,
  reachability diagnostics, connection string parsing, Zero-Trust path security guardrails, and
  client-side AES-GCM (v2) password encryption retain their existing behavior while maintaining
  JSDoc typedef blocks for downstream callers.
- Studio's pipeline execution map and canvas editing service (`designer/studio-pipeline-canvas.ts`)
  now compiles from strict TypeScript. Task palette drawers, chips, loop/container predicates,
  edge conditions, dependency joins, scope inspection, and drag-and-drop editing handles retain
  their existing behavior while preserving JSDoc typedef blocks for remaining callers.
- Studio's script workbench service (`designer/script-workbench.ts`) now compiles from strict
  TypeScript. The workbench container, sidebar sections, schema tree explorer, session variables,
  git actions, execution controls, flow/preview overlays, and formatter settings drawer retain
  their existing behavior while maintaining JSDoc typedef contracts for downstream callers.
- Studio's script editor service (`designer/script-editor.ts`) now compiles from strict TypeScript.
  CodeMirror integration, editor handles, options, diagnostics, spans, completion items, and hover
  information retain their existing behavior while preserving JSDoc typedef comments for downstream
  JavaScript callers.
- Studio's lineage DAG layout and rendering service (`designer/dag.ts`) now compiles from strict
  TypeScript. Layered Sugiyama-inspired graph layout, lineage reach, conditional edge styling,
  swimlane flattening, compact DAG rendering, and connecting lines retain their existing behavior.
- Studio's visual format inspector service (`designer/visual-format-inspector.ts`) now compiles
  from strict TypeScript. Title, subtitle, axis, conditional rule, field format, and visual formatting
  options retain their existing behavior.
- Studio's run results and execution trace service (`designer/run-results.ts`) now compiles
  from strict TypeScript. Secret redaction, trace event normalization, diagnostic guidance,
  result grid pagination, and CSV/XLSX export retain their existing behavior.
- Studio's visual preview and role mapping service (`designer/visual-preview.ts`) now compiles
  from strict TypeScript. Visual roles, palette grouping, aggregate expressions, source generation,
  sample grouping, and sample rendering across chart types retain their existing behavior.
- Studio's document context and workbench state module (`designer/studio-state.ts`) now compiles
  from strict TypeScript. Document contexts, workspace file tracking, catalog reports, capability sets,
  and context store resolution retain their existing behavior.
- Studio's SQL mutation and filter persistence service (`designer/studio-sql-mutations.ts`) now
  compiles from strict TypeScript. Filter contracts, target resolution, query composition, patch queues,
  and canonical report/pipeline mutations retain their existing behavior.
- Studio's data sampling and package hydration helpers (`designer/studio-data.ts`) now compile
  from strict TypeScript. Column resolution, active filtering, manifest canvas hydration, and sample
  loading retain their existing behavior.
- The rptsql CodeMirror language definition (`designer/rptsql-language.ts`) now compiles from
  strict TypeScript. Keyword classification sets, stream tokenizer matching, and theme highlight
  styles retain their existing behavior.
- Studio's embedded query workbench now compiles from strict TypeScript, using generated
  parse/run contracts and typed editor callbacks. Query and preview behavior is preserved.
- Studio's recipe catalogue, route constants, and starter templates now compile from strict
  TypeScript. Exported values and template text are unchanged.
- Studio's shared SQL-preview, inline-note, and sample-grid helpers now compile from strict
  TypeScript with typed presentation inputs. Existing markup and escaping behavior are preserved.
- The designer's HTML-preview sanitizer now compiles from strict TypeScript with typed DOM
  inputs and attribute rules. Existing preview sanitization behavior is preserved.
- Studio's credential-save helper now compiles from strict TypeScript with typed detection
  findings and encryption callbacks. Secret detection and save behavior are unchanged.
- Studio's document lease lifecycle now compiles from strict TypeScript. Renewal, lease-loss
  handling, release flags, and disposal behavior remain unchanged.

- Studio's host adapter now compiles from strict TypeScript with typed host options and capability
  state. Existing fetch overrides, header precedence, and host availability decisions are preserved.

- Studio's side-by-side Git diff helper now compiles from strict TypeScript with typed operations
  and output rows. Alignment and the large-file fallback retain their existing behavior.

- Editor toolbar helpers now compile from strict TypeScript, including their import of the migrated
  designer helpers. Existing button markup, accessibility labels, and JavaScript URLs are preserved.

- The designer's shared escaping helpers now compile from strict TypeScript at the same JavaScript
  URL. Both existing escaping behaviors are preserved.

- The report runtime's utility module is now authored in strict TypeScript. Asset sync compiles it
  to the existing JavaScript URL before generating the offline bundle and host copies. Drift checks
  reject stale output; .NET builds still consume checked-in assets without Node.

- Browser sources are split by concern. The designer has 11 modules, and the report runtime has
  a 356-line entry plus 16 parts. Online hosts load ES modules; offline snapshots embed a
  generated, drift-gated bundle. The VS Code preview CSP permits sibling modules. The runtime
  payload budget counts all parts: separate gzip compression adds 10,787 bytes (11.3%) while raw
  JavaScript shrinks by 27,271 bytes. Stateful designer and Studio closures remain unchanged.

### Fixed

- The browser lint toolchain locks its transitive brace-expansion dependency to patched 5.0.12.
  Release npm audits now cover the extension, UI and all three browser toolchains, and reject missing
  reports or registry errors. CI audits the browser toolchains alongside its existing extension checks.

- Scale runners close redirected stdin so hidden Windows launchers preserve ordinary console-output
  timing. Every formatted result write remains captured; performance references and bands are unchanged.
- Failed out-of-process jobs retain sanitized stderr diagnostics when the CLI's final JSON packet
  contains execution metrics but no error text.
- Release watchdogs preserve spaces in phase names and paths; Docker integration image builds
  stay inside the selected candidate worktree.
- Studio opens CRLF pipeline files with their execution map and task palette. Replies for an
  edited buffer are discarded after all response bodies have been read.
- VS Code test dependencies use patched Vitest releases and updated security overrides. A local
  Vite plugin embeds the webview assets and removes the vulnerable single-file plugin dependency.
- Release gates retain separate Smoke, Standard and spill-allocation reports inside each validation
  run. Scale checks use their own report and preserve a clean source identity between phases.
- Spill-allocation profiling defers unrelated theory enumeration and records its actual GC mode.
  The existing allocation and peak-memory budgets remain unchanged.
- Sample validation uses the gate's built configuration and runs two passes on both platforms.
- VSIX release packaging uses the reviewed npm lockfile and limits cleanup to its workspace
  extension artifacts. It leaves running application processes alone.
- Native package certification builds ZIP/VSIX artifacts on all four supported RIDs and retains
  checksums and extracted CLI launch evidence. Packaged documentation links use the current onboarding path.
- Chart grammar conformance covers the existing coordinate, scale, position, encoding and facet
  options, including supported clause ordering and signed numeric values.
- Scheduler shutdown waits for queued jobs to finish their completion writes. Throttle slot
  disposal also finishes its heartbeat and database release before returning. Concurrent node
  heartbeat shutdown calls await the same deregistration write.
- Portal shutdown cancels running and queued report jobs and waits for accepted submissions,
  terminal status writes and cleanup before releasing their execution resources.

- npm dependency inventory uses locked licenses and stable package links, so a fresh checkout
  produces the same release review record as a prepared development tree.

- Bounded native HA runners reject manual certification plans; both validators reject relabelled
  smoke reports so simulated checks cannot certify a physical topology.

- HA compose and topology generators configure the separate Orchestrator caller signing secret.
  Capacity workloads exchange authenticated Portal sessions for short-lived assertions, constrain
  credentials to the paired origin and refuse redirects; diagnostics redact the new secret.
  Portal uses the shared Orchestrator database, and HAProxy checks Portal readiness and learns its
  node cookie for affinity.

- PNG assets retain their binary bytes across Windows and Linux checkouts, including the VS Code
  icon inside the browser asset folders pinned to LF.
- Hash and external joins honor the active case comparison. Nested transactions retain enlistments
  until the outermost COMMIT, and the first remote mutation participates in rollback. Remote UPDATE
  binds literals and variables without rewriting quoted text.
- REST redirects keep credentials on their configured origin, refuse cross-origin body replay,
  disable implicit cookie persistence and apply the timeout to response-body reads. SharePoint
  continuations and Active Directory paging retain complete, non-duplicated results.
- Excel extraction streams only the selected sheet. LIST retains complete VARCHAR text, page
  selections encode multiple values as JSON arrays, and tool JSON preserves exact numbers.
- External tool cancellation reaches peer streams. Bounded diagnostics, sanitized errors and
  environment-name credential forwarding keep secrets out of argv, logs and UI callbacks.
- Scheduler evidence-store failures preserve the completed workload outcome without retrying its
  mutations. Sandbox recovery retains admission and ownership until runtime detachment and cleanup
  are proven.
- Newly started Windows job children retain executable and creation identity before the loader
  populates its module list, so restart cleanup can track them without unsafe PID-only records.
- Host-side Studio recovery retains supported unsaved work after a crash or expired sign-in.
  Save completion preserves edits made during the save, and each tab retains its own undo state.
- The dependency inventory includes the pinned browser lint toolchain, preserves every declared npm
  version range and classifies review/experiment projects as development dependencies. Its drift
  check accepts Windows line endings while rejecting changed content.
- Scale certification captures complete stdout/stderr through buffered byte streams, avoiding
  write-through output-file latency inside measured result formatting. Its fixture defers unrelated
  theory data, records the test-host runtime, rejects stale/incomplete evidence and cleans only its
  own temporary spill directory. Baseline comparisons refuse incompatible capture/discovery settings.
- Scale scenarios compile in a dedicated test assembly. Reports identify the fixture definition,
  comparisons retain the same fixture across product commits, and Bash delegates to the canonical
  runner so it preserves repeated samples, metadata and failures.
- Scale allocation, GC and CPU measurements cover the timed operations. Memory containment retains
  setup and verification peaks, dataset write/reload sums separate intervals, and failure cleanup
  measures the engine exception path before asserting its type.
- Failure-cleanup certification scales its input with the selected tier and reports only rows
  emitted before the injected failure. Scenario memory measurements start after the preceding
  scenario's forced collections and retain the starting working set in their peak.
- Scale fixtures close their service providers, configuration watchers and registered loggers after
  each scenario. Their Orchestrator state stays in the run-owned temporary directory.
- Release certification ZIPs select the current release's claims and exact clean candidate bundles.
  Packaging rejects stale, dirty, skipped or mixed evidence and verifies the archived file hashes.
- Maintenance releases accept tags on `release/**` branches, choose the newest published stable MSI
  below the candidate version and preserve Latest when a newer stable release already exists.
- Pre-release resume requires matching passed commands and retained evidence. Candidate fingerprints
  include tracked and untracked file contents. Skipped test lanes cannot become passing evidence;
  Enterprise certification reports incomplete scope when Portal tests are omitted.
- HA contract validation propagates child-command failures. Documentation link checks prune excluded
  caches before traversal, and Studio browser waits use the shared observable-condition helper.
- Portal test factories close their own SQLite pools before deleting temporary files on both disposal
  paths. Twenty-four repeated host starts/stops cover ordinary and hosted-service fixtures. Cleanup failures
  now fail the fixture instead of being swallowed.

- Independent numeric facets retain each authored MIN/MAX and derive only unspecified bounds from
  panel data. Chart backend conformance compares ordered fallback content after serialization.

- Dense conditioned LINE/AREA charts retain every connection endpoint when SAMPLING is enabled.
  Ordinary POINT layers in connected compositions paint in authored Z_INDEX order.

- Studio's dataset wizard lists the tables of a connection declared moments earlier. On the desktop
  host it read the schema before the host had analysed the script, reported "No connection named …
  is registered for this document", and stayed on that error until reopened.

- Renaming a Studio tab straight after cancelling a rename no longer throws the new name away. The
  tab bar put focus back on the tab a frame after redrawing, which took it from the new rename box;
  losing focus saves and closes that box.

- Editing a chart in Studio's designer no longer corrupts its annotation points. The designer kept
  its own copy of the overlay formatter, which wrote `ANNOTATIONS (POINT (…))` back as
  `ANNOTATIONPOINT AS DASHED WITH (…)`, a clause that does not parse. It now uses the dialect's
  formatter, which also no longer writes the default `SYMBOL = 'pin'` into an author's annotation.

- A Studio inspector section no longer closes itself when the count in its heading changes (adding
  a palette colour, an overlay, or a mapping).

- A Portal report built in Studio from a shared connection now runs for its readers. Studio's
  wizards wrote `FROM sales_db.Sales` without declaring the connection. Preview declared it quietly,
  so the report previewed and then failed with `Unknown source` when anyone ran it, and on every
  schedule and subscription. Studio now writes `CREATE CONNECTION sales_db AS MSSQL('SHARED:sales_db');`
  the first time a report uses a shared connection. Preview no longer adds it: a script that reads an
  undeclared shared connection is refused, with the line to add. Reports saved earlier need that
  line; preview names it.

- Formatting a report no longer deletes a visual's `INTERACTIONS`, `EMIT_FILTER`, or `ROW_DETAIL`
  clause. The formatter omitted all three, so a format pass silently removed cross-filter wiring and
  drill-through while the report still built.

- An edit in Studio's designer no longer drops actions from a trigger that runs several
  (`ON_CLICK = (SET_PARAMETER(...), NAVIGATE_PAGE(...))`). Only the last one was kept.

- Studio's inspector no longer describes an unlinked visual as highlighting selections made
  elsewhere. It ignores them.

- The Studio pipeline map now shows its connectors. Every DAG edge was being drawn off screen, and
  the map zoomed out until steps became unreadable pills. Connectors now carry arrowheads, and the
  map opens at a readable zoom on the first step.

- A `TEXT` visual's `{Column}` template is filled in when the report is exported to PDF. It was
  only ever resolved in the browser, so printed reports showed the braces as written. The
  `{{PAGE}} of {{PAGES}}` tokens Studio wrote into page furniture had the same problem: nothing
  in the engine resolved them.

- Closing the Studio browser window now stops the host. `etl-sql studio` hosts stop two minutes
  after the last browser disconnects, provided nothing is running or unsaved; reopening within that
  window reconnects to the same host. The host used to keep running until **Exit Studio**, holding
  its port and locking the build output. `--idle-timeout-minutes 0` keeps the previous behaviour.

- A labelled IF on the pipeline map is now a canvas task. Its card was missing its label, so it
  could not be selected or have tasks dropped into it. A `CASE … END` inside a pipeline block no
  longer ends the block early when the canvas inserts a task.

- SMTP explicitly rejects a missing execution context before message or attachment processing.

- Browser action expressions and conditional formatting now parse `<>` as inequality. Equal values
  no longer produce an incorrect result because the operator was split into `<` and `>`.
- Orchestrator ad-hoc jobs dispose cancellation sources and record completion even when scope creation or executor resolution fails. Setup errors are sanitized in status and logs. Completed jobs are evicted after one hour or when retention exceeds 1,000 entries; active jobs are preserved.
- FlatFile and SMTP connectors enforce execution context presence during path resolution, preventing unvalidated path access when context is missing.
- CLI execution-tree cancellation sources are disposed when setup, evaluation, or rendering fails. The execution tree demo also disposes its cancellation source.
- Governance analysis runs its in-memory rules synchronously without blocking on async work. Rule failures return an explicit sanitized error instead of appearing as an empty findings list, including in Release builds.
- Portal storage usage sampler catches and records unexpected sampling failures, preventing unhandled background service faults.
- Admin catalog and dataset management UIs validate and coerce numeric pagination and profiling statistics before inserting into the DOM.
- Removed extraneous debug traces from the production report transport and layout modules.

- Closing a Studio report while its workflow detection is pending no longer lets the late response
  hide Home or repaint the editor for the closed document.

- Browser tests wait for the designer's initial fixture before switching to the custom chart,
  then wait for rendered controls instead of fixed delays. Desktop journey fixture commits
  disable signing only in their temporary repository, avoiding dependency on developer keys.

- Pre-push builds the selected configuration before running fast tests, preventing stale test
  binaries from producing a false pass or failure.

- Orchestrator host and engine logs now share configured application log paths, rolling limits, retention, minimum levels, and text or JSON formatting.
- Operational metrics aggregate audit backlog sizes and execution timings in the database, avoiding payload-sized allocations during collector outages.
- PDF export cleans up partial image files after cancellation or failed writes and reports cleanup failures.
- Gateway outcomes use incremental SQLite receipts with indexed lookup, bounded retention maintenance, and atomic migration from the legacy JSON ledger. Mutating receipts retain replay protection permanently.

- All 115 findings the lint gate first reported are worked off, so its baseline ships empty. Among them: a dataset's permissions table and both Portal settings forms failed silently, leaving stale or blank fields that read as "nothing is configured"; an invalid parameter `PATTERN` dropped that parameter's validation without saying so; a `const` in two unbraced `switch` cases put every sibling case in its temporal dead zone; and over 350 lines of unreachable browser code — including a `showExportModal` stub that did nothing and was called by nothing — are gone.

- The browser test lane no longer runs every test class against a single Portal. Five themed collections each own a Portal, administrator and sign-in gate, so a host that fails to start fails its own group instead of 178 of 231 tests, and the message names the group rather than claiming the assembly. Verified by making one group's host throw and confirming the other four still ran.

## [0.19.0] — 2026-09-06

For complete release details, highlights, and migration notes, see [Release Notes v0.19.0](docs/releases/v0.19.0.md).

**Theme:** every graphical visual is rendered by ETL-SQL's own native engine — no external chart runtime — and ETL-SQL Studio arrives as an Alpha alongside the existing authoring tools.

### Breaking Changes

- Data-quality rules moved out of comment tags into first-class syntax. A column declares `EXPECT <rule> [ON FAILURE THROW | WARN | QUARANTINE]`, replacing `/* @expect: '…'; @fail: '…'; */` and the numbered `@expect_N`/`@fail_N` pairing. Writing a rule as a tag is now a lint error naming the clause to use instead.
- `ASSERT JOB` folds onto the same failure-action vocabulary. Stacked `ON FAILURE WARN | NOTIFY <notification> | THROW` blocks replace `ON CRITICAL_FAILURE THROW` and `WITH (FAIL_ON_WARN = TRUE)`.
- The data-quality rule catalog's `rule_tag` column is renamed `rule_clause`, with values `EXPECT`/`EXPECT #2` instead of `@expect`/`@expect_1`. This affects `eng.data_quality_rules`, `SHOW DATA QUALITY RULES`, and the Portal's data-quality views.
- Browser manifest delivery no longer serializes `chartSpec`, `chartData`, `plotPlan`, `microCharts[].plotPlan`, or the legacy `interactions` map. Read `visual.interaction` and `visual.nativeSvg`; a tested compatibility shim keeps pre-v0.19.0 snapshots rendering.
- An unrecognised `SET REPORT` key is now a syntax error naming the supported keys, instead of parsing through the arbitrary-identifier path and being silently discarded.

### Added

- **ETL-SQL Studio (Alpha)** — a unified dual-projection visual and script workbench across the SaaS Portal and a desktop host (`etlsql studio`), with document tabs, an activity rail, canvas/split/code projections, and CodeMirror 6 sub-line execution. Studio does **not** replace Report Builder or Workstation Editor in this release, and nothing is deprecated.
- **Studio authoring surfaces** — distinct Dashboard and Paginated Report workflows, a document outline, a data-model view, an engine panel carrying scope and `EXPLAIN`, a visual formatting inspector, a filter pane that reaches every value in a column, cross-visual filter and cascade authoring, a Git diff viewer, a workspace Explorer, and PDF export with pagination preview.
- **Studio pipeline canvas** — a real engine-backed DAG with control-flow containers (`PARALLEL`, `FOREACH`, transaction scopes), conditional precedence edges, a positional scope inspector, and Run to Selected Node with a confirmation naming every write that would outlive the run.
- **Native Grammar-of-Graphics completion** — typed field/`DATUM`/`VALUE` bindings, inherited encodings, explicit stack/offset/interval placement, deterministic jitter and nudge, continuous colour ranges, wrapped facets, fixed Cartesian aspect, and category-local `TICK` marks across parser, formatter, lint, LSP, lineage, native SVG, terminal, accessibility, and export paths.
- **Chart property parity** — the last gaps against Power BI, Tableau, and ggplot2: axis titles, bounds, ticks and label rotation; gridline and spine styling; 100% stacking; error bars; forecast and anomaly encodings; reference lines and bands; running-total and percent-of-total overlays; series and data labels with leader lines; marker shape, stroke and size; line width and dash; step interpolation; legend controls; plot-area styling; and axis typography.
- **Chart interaction and delivery** — `ChartSpec.InteractionSpec` as the one interaction contract, `EMIT_FILTER (TARGETS = ...)` for send-side cross-filtering, `TOOLTIP (FIELDS = (...))` field-list tooltips, `OPEN_URL(TEMPLATE = ..., PARAMS = (...))` row-driven URLs, `SHOW_EXPORT`, `SHOW_DATA_VIEW`, `ZOOM_GROUP` linked zoom, and `SAMPLING`/`PROGRESSIVE` for dense series.
- **Constrained `HTML` visuals** — escaped typed bindings, scoped CSS, declarative actions, and bounded `VISUAL(...)` embeds with `SPARKLINE(...)` and `PROGRESS_BAR(...)` helpers, under explicit row, node, byte, query, and render budgets, with a deterministic semantic fallback for PDF, Markdown, terminal, email, and screen readers.
- **Offline report packages** — `etl-sql-report offline <script>` turns an `.etlsnap` package into a single self-contained HTML file that opens with no server and no network, under a `default-src 'none'` Content-Security-Policy.
- **Report properties** — `SET REPORT TIME_ZONE`, `SET REPORT LOCALE`, and `SET REPORT NULL_LABEL` with deterministic server-side precedence, plus `Scheduler:DefaultTimeZone`, `Reporting:DefaultLocale`, and `Reporting:DefaultNullLabel` configuration. Nothing is inferred from the viewer's browser, so browser, PDF, email, and terminal renderings of one report agree.
- **Report design tokens** — `CREATE STYLE PALETTE = (...)` sequences resolving into scoped `--etl-*` variables with deterministic inheritance, safe CSS serialization, stable series-colour assignment, explicit-colour precedence, and contrast validation.
- **Connection Wizard** — code-first connection authoring across Report Builder, Portal Admin, Workstation Editor, VS Code, and LSP, with approved Gateway resource discovery and binding, live zero-trust path feedback, and canonical script generation.
- **Reporting golden lane** — one directory-discovered lane covering both visual catalogs, pinning the serialized `PlotPlan`, the native SVG, the semantic fallback, and the terminal render per fixture, with named-visual-to-`CUSTOM` translation equivalence and enforced cross-platform determinism.
- **Browser payload budget** — raw and gzip ceilings for the shared runtime and end-to-end page weight, gated on every default test run and re-blessed only through `Test-ReportPayloadBudget.ps1 -UpdateBudget`.
- **Browser type gate** — a root `tsconfig.json` with `checkJs`, `.d.ts` contracts generated by reflection over the C# DTOs and enums, and a zero-finding ratchet wired into pre-push and CI.
- **Workload identity federation** — short-lived, audience-bound identity exchange for GitHub, GitLab, Azure DevOps, and `private_key_jwt` schedulers, with durable replay rejection and owner-capped service tokens, making CI and scheduled workloads secretless.
- **Gateway ambiguous-write triage** — durable cases per tenant and operation with acknowledgement, assignment, evidence, notes, four externally verified resolutions, and append-only event history, so a retry cannot duplicate an uncertain write.
- **Release gate hang protection** — a per-phase watchdog kills a stalled pre-release phase on a stall or hard cap and reports why, phase logs stream live rather than buffering until completion, and a preflight clears leftover browsers and test hosts and proves the Docker daemon answers before the Docker lane runs.

### Changed

- Split the canonical Studio browser implementation into responsibility-owned modules for host contracts, document state, data sampling, Report-SQL mutations, save security, and lease lifecycle, and lifted the Portal's inline `<script type="module">` blocks into `wwwroot/js/pages/`.
- Focused layout modules (`TREEMAP`, `SUNBURST`, `SANKEY`, `NETWORK`, `MAP`, `MATRIX`) now consume shared theme tokens, series colours, accessible names, and resolved interaction metadata instead of a private colour array on a hardcoded 600×350 canvas.
- Chart date and time values are rendered by the report formatter rather than reused from the engine's generic row strings, so the same report no longer renders different instants on two hosts.
- Reconciled the reporting capability matrix with the source-backed renderer contract: every graphical catalog visual uses the shared native `PlotPlan` path or an approved focused native SVG module, and none requires ECharts, ClearScript, or another external chart runtime.

### Fixed

- **The Windows installer honours the component properties it is given, and no longer fails when the Portal is slow to start.** `DEPLOY_PROFILE` defaulted to `ENTERPRISE`, so its preset ran on every install — including `/qn`, where there are no checkboxes to preset — and overwrote whatever the caller passed: `msiexec /i ETL-SQL.msi /qn INSTALL_ORCHESTRATOR=0` applied the property and then silently reset it 83 ms later, installing the Orchestrator anyway. It is now undefined by default, as its own documentation always said; the preset set every property to the value it already defaults to, so an ordinary install is unchanged. Separately, the installer waited for the Portal service to report *running* before finishing, but the Portal's first start creates and migrates `portal.db` — on a slow or cold machine that exceeds the Windows service start timeout, and the whole installation failed with error 1920 and rolled back a build whose files were all correct. The install no longer waits on that first start (the service is still `auto`, so Windows starts it); uninstall and upgrade still wait for the stop, where the file lock genuinely must be released.

- `CUSTOM` charts cross-filter on the column they are keyed on, receive the resolved theme and style tokens named visuals receive, honour author-supplied `Y_START`/`Y_END` and `X_START`/`X_END` on non-stacked `RECT` layers, anchor each diagnostic to the node carrying the mistake, and report every duplicate in a single pass.
- `||` string concatenation works across the full expression grammar — explicit aliases, parentheses, larger expressions, SQL-style `NULL` propagation, and dialect compilation.
- Named visuals reject unsupported `MAPPINGS` roles with a valid-role diagnostic instead of silently lowering a wrong chart.
- `PAGE` options and `MOBILE_LAYOUT` reach the rendered page. `BACKGROUND_IMAGE`, `BACKGROUND_SIZE`, `MAX_WIDTH`, `ALIGN_CONTENT`, `OVERFLOW`, and the whole mobile layout block previously parsed into the manifest and were dropped before rendering.
- `docs/grammar.ebnf` recognizes all 1,092 working documentation examples the parser accepts, including this release's own new syntax; the EBNF conformance lane is green.
- Portal test factories added cleanup to both disposal paths after a machine accumulated 74,007
  directories across 11 GB. That change still swallowed deletion failures; SQLite pool retention and
  verified cleanup are addressed in the unreleased fixes above.
- Studio fixes: a saved file keeps the line endings it was written with, the script pane no longer erases what was typed, canvas edits apply as undoable ranged transactions, the first click after editing a guided-dialog field is no longer swallowed, task-card drag works on the pipeline map, and dragging a visual onto the canvas binds a source rather than writing a script that cannot parse.
- A chart visual delivered without a server-rendered SVG degrades to an announced "chart payload missing" state instead of raising a `ReferenceError` that took every other visual on the page with it.
- An `ASSERT JOB` predicate naming a column no sink in the script writes is a lint error at author time, instead of a guard that skipped the unobserved metric and reported green forever.
- The offline snapshot branch no longer treats a viewer served over `http` as web mode, so it stops polling an API that is not there and detail popovers resolve from the manifest already in memory.

### Security

- Studio secret handling uses the same PBKDF2 + AES-GCM `ENC:` envelope as the Connection Wizard and engine; plaintext values never reach modal markup, and Base64 is never presented as encryption.
- `OPEN_URL` templates interpolate only the columns the author declared and URL-encode every value, so a row value cannot introduce a path segment, query parameter, or scheme of its own.
- Offline report packages declare `default-src 'none'`, so a self-contained file cannot quietly depend on being online.
- Verified Viewer Context is certified for SQL Server Gateway resources: signed viewer values installed through parameterized `SESSION_CONTEXT`, no claim-driven role selection, and pooled sessions cleared or evicted after success, provider failure, cancellation, timeout, and broken connections.

## [0.18.0] — 2026-08-20

For complete release details, highlights, and migration notes, see [Release Notes v0.18.0](docs/releases/v0.18.0.md).

### Breaking Changes

- Flat secret and connection commands moved under `admin machine` (`admin machine secret ...` and `admin machine connection ...`).
- Retired `CREATE SMTP CONNECTION`; SMTP connections now use standard connector grammar `CREATE CONNECTION <alias> AS SMTP(...)`.
- `ALTER STYLE`, `ALTER NAVIGATION`, `ALTER THEME`, and report-scoped `ALTER DATASET` are rejected at parse time; use `CREATE OR REPLACE` instead.
- Report-object `DROP` statements now require canonical `DROP <kind> IF EXISTS <name>` syntax.

### Added

- **Secure Outbound Data Gateway**: Added an on-premises data gateway daemon connecting to the Portal over outbound TLS WebSockets (`/api/gateway/ws`) with ECDSA P-256 machine identity, active-active pooling, and write idempotency.
- **SaaS Hardened Tenant Isolation**: Delivered hostile multi-tenant isolation across storage, memory, and runtime namespaces with virtual-time Weighted Fair Queuing (WFQ) and Managed Dedicated fleet management.
- **Non-Bypassable Egress Fence**: Added socket-level egress filtering blocking cloud metadata (`169.254.0.0/16`), container bridges, and operator-configured CIDR ranges (`Security:DeniedEgressRanges`).
- **Studio Collaborative Leases & Row Preview**: 5-minute renewable collaborative edit locking in Studio, plus real-time row previews for sources and `#temp` tables with RLS and PII masking.
- **Transactional File Publication**: Added `TRANSACTIONAL = ON` across `FLATFILE`, `JSON`, `XML`, `EXCEL`, `PARQUET`, and SFTP `ATOMIC_UPLOAD = ON` using atomic staging and replacement renames.
- **Fast Pre-Push Validation**: Added `Test-PrePush.ps1` running formatting, runtime assets, syntax index, shell line endings, and contract smoke tests in under 60 seconds.
- **Identity Access Simulator**: Added `GET /api/admin/access-simulator/user/{id}` to simulate and explain effective permissions across roles, groups, folder ACLs, and RLS.

### Changed

- Split `ETL-SQL.Connectors` into domain-specific assemblies (`.Cloud`, `.Databases`, `.Files`, `.Messaging`, `.Remote`, `.Common`) to minimize runtime dependencies.
- Studio and Portal navigation standardized with accessible dialog focus trapping and unified headers.

### Removed

- Removed legacy `api/admin/smtp` endpoints in favor of unified `api/admin/connections`.

### Fixed

- Fixed Gateway registration race condition between `HelloAck` and routing table enrollment.
- Fixed sandbox checkpoint session encryption key binding to use tenant authority.
- Hardened `DROP THEME` and `DROP TEMPLATE` with file extension validation and operation tracking.
- Resolved load-sensitive timing races in Language Server metadata caching and live-object scale assessment suites.
- Fixed folder permission panel state resets so network errors never display stale ACL rows.

### Security

- Remote Orchestrator management calls now require caller assertion tokens verified with HMAC-SHA256 digests alongside `X-Orchestrator-Key`.
- Automated redaction of raw passwords, connection strings, tokens, and `SECRET:name` references across all diagnostic bundles and logs.

## [0.17.0] — 2026-07-26

### Added

- Added `ASSERT JOB <name> (<predicates>) [ON FAILURE ALERT <connection>] [ON CRITICAL_FAILURE THROW]`,
  asserting on the run's own metrics rather than a query result: `ROW_COUNT`, `NULL_PERCENT(<col>)`,
  qualified `NULL_PERCENT(<target>.<col>)`, `FRESHNESS(<col>)`, `QUARANTINE_PERCENT`, and
  `WARN_PERCENT`, each comparable against a literal/interval or against a historical baseline with
  `WITHIN <fraction> OF HISTORICAL`; supported historical metrics also accept
  `WITHIN <n> SIGMA OF HISTORICAL`. Metrics are collected in-stream during the run (never a post-run
  re-scan), so write-only sinks are supported. Historical baselines use the mean of recent completed
  runs and skip themselves below a configurable minimum (`Engine:DataQuality:MinHistoryRuns`,
  default 3; sigma default 10) so new jobs do not alert-storm. Per-column null metrics are persisted
  to job history for target-aware `NULL_PERCENT ... OF HISTORICAL`. Failures can post a counts-only
  summary through a webhook connection — sample data is never included — and optionally fail the run.
  Orchestrator-hosted alerts are transition-based: pass→fail alerts, repeated fail→fail runs are
  suppressed until `Engine:DataQuality:AlertRealertHours` elapses (default 24), and fail→pass sends
  a recovery notification.

- Added column-level data-quality rules: `@expect` / `@fail` tags declared inline on SELECT columns,
  routed by a trailing `ON FAILURE <ACTION> [TO <table>] [WITH (RETENTION = '…')]` clause. Rules
  cover `NOT NULL`, `UNIQUE` (plus `UNIQUE WITH (cols)` and `UNIQUE_FIRST/LAST BY <expr>`),
  `MATCHES <regex>`, `IN (<list>)`, `EXISTS IN table(col)`, `EXPR <predicate>`, and numeric
  comparisons; actions are `THROW`, `WARN` (aggregated diagnostics, optional row capture), and
  `QUARANTINE` (row diverted to a capture table with the `__dq_*` provenance columns). Failing rows
  are captured pre-projection so stewards see the cause, `@pii` values are masked in diagnostics and
  logs, and per-run quarantined/warned counts are persisted to job history and surfaced on the
  execution result. Rules are validated at lint time (malformed rules, non-sink QUARANTINE,
  orphaned clauses, missing section labels) and appear in editor completions.

- Added the first quarantine-remediation v2 foundation: orchestrator-hosted jobs now persist a
  replay manifest when rows are quarantined, recording the job, script path, section label, source
  table, quarantine target, replayability flag, non-replayable reason, and captured input schema
  fingerprint. Single-table labeled quarantines are marked replayable; join-source quarantines are
  captured normally but marked non-replayable until the v3 provenance design lands.

- Added data-quality quarantine disposition enforcement for `UPDATE`: `__dq_*` evidence columns are
  immutable except `__dq_status`, warn rows cannot be released, and quarantine statuses follow the
  v2 lifecycle (`quarantined` may become `released` or `discarded`; `released` may become
  `replayed` or `discarded`).

- Added `REPLAY QUARANTINE <table>` replay support for v2 single-table quarantines. The statement
  resolves the orchestrator replay manifest, rejects missing or non-replayable quarantine targets
  with clear errors, builds a source stream from rows marked `released` with `__dq_*` evidence
  columns stripped, and resumes the recorded section label with that stream substituted for the
  original source. After a successful replay, consumed rows move from `released` to `replayed`;
  replay is fenced by the orchestrator cluster-lock store so concurrent stewards cannot consume the
  same released row set twice.

- Added the first Portal data-quality quarantine queue surface. `/api/data-quality/quarantine`
  exposes orchestrator replay manifests with replayability filters, and the Governance sidebar now
  includes a Quarantine Queue view with target/search filters and copyable `REPLAY QUARANTINE`
  statements for steward workflows.

- Added Portal quarantine replay submission. The quarantine queue can now submit replayable manifests
  through the configured Orchestrator job channel, rejects blocked or tampered manifest targets, and
  reports the submitted replay job id back to the steward.

- Added Portal quarantine disposition submission. `/api/data-quality/quarantine/disposition`
  accepts explicit row ids plus optional source-column edits, builds a guarded `UPDATE` that leaves
  `__dq_*` evidence immutable, and submits it through the Orchestrator job channel for release or
  discard workflows.

- Added the Portal quarantine row editor. `/api/data-quality/quarantine/rows` previews capped
  quarantine rows for Portal-resolvable targets, the Quarantine Queue can open an inline row grid,
  and stewards can edit source columns then submit release or discard actions without touching
  immutable `__dq_*` evidence. Targets whose producing connection or session-local table is not
  available inside Portal are labeled view-only with the reason and copyable review SQL instead of
  opening a row editor that would fail or misleadingly return an empty temp table.

- Hardened the data-quality `UNIQUE` pre-pass for larger inputs: projected key records now spill
  into hash partitions and reduce partition-by-partition instead of keeping the full key map in
  memory. Duplicate lookup is keyed by rule occurrence, so identical `UNIQUE` rule text on different
  columns no longer collides.

- Added an opt-in data-source capability for connector-side data-quality retention pruning.
  `WITH (RETENTION = '...')` capture targets now use the connector capability when available, with
  SQLite-backed quarantine/warn tables deleting rows older than `__dq_ts` through a bounded
  connector-side `DELETE`.

- Added a write-only `WEBHOOK` connector (aliases `SLACK`, `TEAMS`) that POSTs each inserted row as a
  JSON payload — Slack/Teams message shaping via `FORMAT`, custom bodies via `BODY_TEMPLATE`, and
  opt-in retry policy. The endpoint URL is treated as a credential: `SECRET:` references resolve on
  `URL` for webhook connections, and the URL is masked to scheme + host in `SHOW CONNECTION`, logs,
  and error messages. Every request and redirect hop passes egress-policy validation; only 307/308
  redirects are followed so a delivery is never silently downgraded to a body-less GET.

- Added a design-time script DAG/Flow preview for `.etlsql` and `.rptsql` authoring surfaces, derived
  from parsed script text and wired into existing shared DAG rendering paths.
- Added report-designer ergonomics for keyboard deletion, save shortcuts, escape-to-clear,
  grid nudging, undo/redo, duplication, multi-select movement, container detachment, container
  collapse, tab/accordion child assignment, dynamic column mapping suggestions, and dataset-column
  drag-and-drop mapping.
- Added a business-consumer Portal home experience with favorites, recently viewed reports, featured
  reports, popularity sections, and permission-aware catalog discovery.
- Added fuzzy and synonym-aware Portal catalog search with match reasons across titles,
  descriptions, tags, folders, and report metadata.
- Added self-service report access requests, report-owner/admin approval and denial endpoints, and
  report-level ACLs so approvals can grant one report without broadening folder access.
- Added published-report metadata headers with owner/contact, freshness, last-refresh state, and
  interactive tag badges that navigate or post catalog-search intents.
- Added stale-report refresh requests: users with `Execute` can start a refresh, while read-only
  consumers create an audited owner request without bypassing permissions.
- Added one-click "My Default View" saving for current report parameter/slicer state, updating a
  single per-user default saved view.
- Added `DATE_SUFFIX` and `SUFFIX_SEPARATOR` file-operation options for common dated archive names
  on copy/move flows.
- Extended `SHOW SCHEMA`/`DESCRIBE` lookup so file-based connections can expose schema metadata to
  authors and agents.
- Added `SHOW PROTECTED DATA [AT <portal_or_orchestrator>] [LIMIT n] [INTO #temp]` to inventory protected lineage tagged as PII, PHI, PCI, sensitive, confidential, or restricted from local, Portal, or Orchestrator catalogs.
- Added `SHOW PROTECTED DATA SUGGESTIONS [AT <portal_or_orchestrator>] [LIMIT n] [INTO #temp]` for reviewable classifier findings from column names, source-column names, catalog metadata hints, and supported sampled values without automatically changing tags.
- Added `SHOW PORTAL AUDIT [ACTION '...'] [LIMIT n] [INTO #temp]` for script-first Portal audit review, including steward-impact lineage events.
- Added `samples/08_Reporting/protected_data_audit.rptsql` as a starter protected-data stewardship dashboard.
- Added Portal Lineage Audit mode for a steward-focused workflow that combines protected inventory, classifier suggestions, metadata queues, stale protected assets, inferred impact, steward-impact audit rows, and audit outbox health.
- Added tag-driven governance policy lint and Portal runtime gates for public dataset stewardship metadata, restricted/confidential public datasets, protected dataset exports, and `@quality=gold` promotion metadata.

**Stewardship catalog impact analysis**
- Added `/api/catalog/impact` for upstream, downstream, and bidirectional impact analysis by table,
  column, job, script, dataset, report, subscription, owner, and steward.
- Added Portal Lineage Impact mode and pre-publish report validation impact summaries so publishers
  can review affected reports, datasets, subscriptions, jobs, owners, and stewards before changes.
- Added auditable `STEWARD_LINEAGE_IMPACT` hooks for report execution and persisted ad hoc
  interaction lineage changes that affect steward-owned assets.
- Added [Data Stewardship and Impact Analysis](docs/guides/feature-guides/data-stewardship-impact.md) as the
  operator and publisher usage guide.

**Data prep helpers**
- Added `GENERATE CALENDAR FROM <start> TO <end> INTO #temp`, materializing a full date dimension
  (`DateKey`, ISO week, fiscal year/quarter, month/day names, and boundary flags such as
  `IsMonthEnd` / `IsQuarterStart`).
- Added `FILL_DATES(#source, DATE_COL = …, GAPS_FILL = …, BY_GROUP = …) INTO #temp` to fill missing
  daily rows per group, copying existing rows unchanged.
- Added `COMPARE DATASETS #source WITH #baseline KEY (…) [EXCLUDE (…)] INTO #diff`, writing only
  inserted/updated/deleted rows with `_change_type`, `_changed_columns`, and `<column>_old` /
  `<column>_new` pairs.
- Added 14 productivity functions: `SAME_PERIOD_LAST_YEAR`, `START_OF_MONTH`, `END_OF_MONTH`,
  `START_OF_QUARTER`, `END_OF_QUARTER`, `START_OF_WEEK`, `END_OF_WEEK`, `SAFE_DIVIDE`, `AGE_BUCKET`,
  `VALUE_BUCKET`, `CLEAN_STRING`, `MASK_EMAIL`, `MASK_PHONE`, and `MASK_SSN`. The `MASK_*` functions
  are presentation masking for reports and diagnostics, not a security control.

**Authoring & CLI**
- Added string variable interpolation inside string literals — `${@var}` and `${var}` — resolved
  across statement options, file paths, dynamic connection settings, and expressions. An undeclared
  name is left intact as literal text so shell and regex strings are not corrupted.
- Added `etl-sql edit`, which opens the browser-based script editor, and a unified script editor
  workbench shared by the Workstation and Portal hosts.
- Added `SHOW SCHEMA` as a statement, plus `--mock` mode and `--json` output options for
  scripting and agent use.
- Added `SET DATA_QUALITY_DRY_RUN` so a rule set's impact can be previewed without quarantining,
  warning, or failing a run.

**Workstation editor**
- Added a Git status surface with a header branch badge, a formatter settings panel persisted to
  `.etlsql-formatter.json`, and local run history.
- Added a memory ceiling and a destructive-statement guard for local runs, plus cancellable runs
  with visible elapsed time and a graceful exit path.
- Added column lineage and report preview, and compact colour-coded hover help.

**MOCKDB**
- Added built-in `Numbers`, `Dates`, `Times`, `Geography`, `Currencies`, and `Flags` dimension
  tables, with `Numbers` expanded to 1M rows and `Dates` covering a 200-year range (1900–2100), so
  demos and tests no longer need an external database.

**Portal & designer**
- Promoted Lineage to a top-level Governance workspace with its own sidebar, and added a docs
  endpoint so in-Portal documentation matches the Portal layout.
- Added governed multi-statement runs and workbench sidebar parity.
- Extended the visual designer with report-level theme persistence, custom colour-palette pickers, an
  interactive `@variable` parameter binder, Tidy Layout compacting, governance badges, live
  split-screen mode, snapping grid guides, hover drop-zone highlights, container box styling and
  group dragging, and `LAYOUT(COLSPAN, ROWSPAN, WIDTH, HEIGHT)` emission on `CREATE VISUAL`.
- Expanded ECharts option mapping so every visual type renders in snapshot mode.

**Engine & type safety**
- Added integer digit-precision and sign constraints on temp tables, and `INT(N,+)` / `INT(N,-)`
  sign enforcement for flat-file columns.

**Tooling**
- Added a VS Code Visual Flow (DAG) webview backed by the shared script DAG builder.
- Added Portal subject-module sub-choices to the Windows installer and Linux package configuration.

### Changed

**Connector assemblies**
- Split the monolithic `ETL-SQL.Connectors` assembly into per-domain projects — `.Cloud` (S3, Azure
  Blob, SharePoint), `.Messaging` (Kafka, SMTP), `.Remote` (FTP, SFTP, Directory, Active Directory)
  and `.Databases` (the ten database connectors, plus `DatabaseConnectionStringBuilder` and
  `ConnectorRetryPolicy`) — alongside the existing `.Common` and `.Files`. Hosts now reference only
  the connector groups they register, so a host no longer drags in every provider SDK transitively.
  Provider namespaces are unchanged, so scripts and connection syntax are unaffected.

**Report Designer lays out against the last compiled snapshot**
- The designer canvas now renders visuals using data from the report's most recent `.etlsnap`
  package instead of empty wireframe placeholders, so layout decisions are made against real shapes
  without touching a production database. Rows are capped at 500 per visual and the canvas badges a
  sampled snapshot.
- A report that has never run, or one whose output depends on the viewer's identity, has no shared
  snapshot and continues to show placeholders — identity-sensitive reports deliberately never
  persist one.

**Release gate**
- `Test-PreRelease.ps1` now fails when `THIRD-PARTY-INVENTORY.md` no longer matches the package
  graph, so the licence review and NOTICES cannot silently drift.
- Ten build and publish scripts were renamed from `under_scores` to `hyphens`
  (`publish-release.ps1`, `build-msi.ps1`, `build-linux-packages.sh` and so on). Anything invoking
  them by path needs updating; `scripts/README.md` lists all 90 scripts.

### Fixed

**Real column types for MOCKDB and SQLite**
- The schema and session explorers previously showed `ANY` for every MOCKDB and SQLite column. Both
  now report real declared types, including nullability and primary keys.
- **Note:** the schema cache is consulted before the connector, so an existing workstation keeps
  showing `ANY` until its cached entry ages out (14-day maximum) or `%LOCALAPPDATA%/ETL-SQL/SchemaCache`
  is cleared.

**Editor CLI rejects unknown options**
- `etl-sql-editor` previously ignored an unrecognised flag and then treated its value as the
  workspace path, so `--profile dev` silently opened a folder named `dev`. Unknown options now fail
  with usage. `--profile` was removed from the documented command shape; local connection profiles
  were deliberately not built.

**Result grid no longer renders unbounded result sets**
- The grid built one row of DOM for every row returned. Runs started from the Workstation editor and
  the Portal are capped, but the VS Code REPL streams whatever the CLI evaluated, so a large
  `SELECT` could hang the results panel. The grid now draws at most 5,000 rows and labels a
  truncated view "showing first N of M". Export is unaffected and still writes every row.

**`WAITFOR FILE UNLOCKED` no longer reports a false syntax error**
- The linter grammar modelled only `WAITFOR DELAY | TIME | (condition)`, so a valid
  `WAITFOR FILE UNLOCKED` statement was flagged as a syntax error in the editor and completion
  stopped offering next tokens. The parser always accepted it.

**`SHOW DATASETS` no longer reports a false parse failure**
- Fixed alongside the data-quality work; `QUARANTINE` was also unreserved as a keyword so existing
  scripts using it as an identifier keep parsing.

### Performance

- Removed 432 bytes of per-row validator allocation for passing synchronous data-quality rules by
  keeping their hot path out of async state machines and boxed interface enumeration. A 100,000-row
  allocation budget test allows no more than 4 KB total measurement noise; `EXPR` evaluation and
  real quarantine/warn writes remain asynchronous.
- Reduced Portal catalog-search allocation pressure by replacing the Levenshtein two-dimensional
  allocation with rolling buffers.
- Cached request-scoped Portal group lookups by user to avoid repeated `UserGroups` queries during
  catalog and permission checks.
- Compiled repeated variable-interpolation regular expressions and optimized soft equality byte-array
  comparison with span-based sequence comparison while preserving existing DateTime second-level
  semantics.

### Security

**SFTP host-key verification is now closed by default**
- The SFTP connector previously connected with only a logged warning when `HOST_KEY_FINGERPRINT` was
  unset, trusting whatever server answered. With no trust anchor the client cannot distinguish the
  real server from an interceptor, so an unpinned connection is now **rejected**.
- Added `ALLOW_UNPINNED_HOST_KEY` (default `false`) to opt out explicitly where an unverified
  connection is genuinely intended, making that an intentional choice rather than the default. A
  fingerprint that is set but does not match is still always rejected; the opt-out does not weaken it.
- **Breaking:** scripts using SFTP without `HOST_KEY_FINGERPRINT` now fail until they set either the
  pin (preferred — `ssh-keygen -lf <server_host_key>`) or `ALLOW_UNPINNED_HOST_KEY = 'TRUE'`.
  See [SFTP connector](docs/reference/connectors/services/sftp.md).

**Cached schema reads re-check egress policy**
- The Workstation editor's schema endpoint served table and column names straight from its cache
  without consulting the connector that enforces egress policy, so a host blocked after the cache
  warmed kept being completed in the editor. Policy is now re-checked on every request and a denied
  host returns `403`.
- Report access approval is now report-scoped by default through `ReportAcl` and audited atomically
  with the grant/denial mutation.

**Report authorship does not survive deprovisioning**
- Report authorship upgrades an existing grant to `Manage`; it is not standing permission on its own.
  An author with no remaining folder access and no report ACL loses access to reports they created,
  so removing a user from their groups or from the directory actually revokes that access.
- The same rule governs anonymous share and embed links: a link resolves only while its creator still
  has access, and otherwise reports as `PermissionLost` in the admin anonymous-access inventory
  instead of continuing to serve report data to unauthenticated visitors.

## [0.16.0] — 2026-07-19

### Added

**Central Security Events**
- Added a versioned, vendor-neutral security-event contract with correlated policy denials, lifecycle failures, override attempts, enrollment changes, and resource-limit violations across every host.
- Added a bounded durable local outbox, acknowledgement-based HTTPS delivery using enrolled machine identity, signed-policy severity filtering, bootstrap OS/file sinks, delivery diagnostics, and optional fail-closed health thresholds.
- Added fault-injection coverage for collector and acknowledgement failures, corrupt state, storage pressure, crash recovery, redaction, and enforcement independence from monitoring availability.
- Documented the collector protocol and example Splunk CIM, Elastic ECS, and Microsoft Sentinel ASIM field mappings.
- Added retained-evidence Windows and Linux enterprise certification lanes covering policy lifecycle, enforcement boundaries, standalone behavior, and security-event delivery.
- Certified enterprise policy bootstrap across Portal, Orchestrator, CLI, TUI, Report Player, Report Builder, Language Server, scheduled jobs, spawned runners, and parallel execution; corrected Report Player policy configuration ordering.
- Added retained malicious-input and policy-bypass drills; canonicalized connector aliases before policy enforcement and stripped log-forging characters from security events.
- Certified unenrolled standalone startup with no enterprise HTTP clients or remote event collector, unchanged local configuration, and unrestricted local workflows.

**Schema-resilient flat files**
- Added schema-resilient CSV and Excel ingestion modes: map columns by header, ignore extra source columns, and null missing columns so upstream schema drift no longer fails a load.

**Portal report editor**
- Added an in-designer report preview pane to the standalone script editor so authors can render a report without running a separate serve command.
- Separated **Save** from **Git commit** in the editor, each with its own action, so saving a draft no longer forces a commit.

**Engine**
- Added data-source cancellation hooks so long-running source reads observe cancellation and unwind promptly.

### Changed

- **Connector modularization.** Split the connector implementations into independently deployable projects — `ETL-SQL.Connectors.Common` (shared helpers) and `ETL-SQL.Connectors.Files` — and decoupled `ConnectionStringBuilder` from the database drivers so a host no longer loads every database, cloud, messaging, and native dependency to use one connector.
- **Thinner Portal controllers.** Extracted `ReportScriptInspectionService`, `ReportDependencyService`, and `ReportStructureService` out of `ReportsController`, moving report-parameter parsing, dependency resolution, and structure/AST work into application services.
- Renamed internal `ReportPortal` identities to `Portal` for a consistent namespace.
- **Documentation restructure.** Reorganized the docs tree around single-responsibility sections (`guides/`, `reference/`, `architecture/`, `administration/`, `releases/`) with thin guide hubs and a task index; embedded runtime-help filenames were preserved so in-app help keeps resolving.
- Enforced the documented source-tier layering with architecture boundary tests, so a new upward project reference or banned cross-layer package fails CI.

### Performance

- Bounded Portal storage sampling so usage reporting no longer scans unboundedly on large stores.
- Batched Portal user-role lookups to remove per-user round trips when listing users.

### Security

- Canonicalized connector aliases before policy enforcement and stripped log-forging characters from emitted security events.
- Corrected the Docker security-event outbox startup path so containerized hosts initialize delivery reliably.
- Resolved the security and release findings raised in the v0.16.0 sprint code review.

### Fixed

- Serialized enterprise policy initialization and ignored stale policy notifications so runtime configuration and security-event transport cannot regress during concurrent refreshes; disposed configuration roots now release their policy subscriptions.
- Restored true Release builds for `ETL-SQL.Analysis`, redacted fatal CLI/TUI startup exceptions, and passed report-launch arguments without string concatenation.
- Restored the repository format gate by correcting import ordering in enterprise security and fleet-policy files.
- Propagated cancellation through warehouse and data-source schema resolution so cancelled jobs stop promptly instead of completing schema work.
- Read Portal user lists using the paged API so large directories return complete, correct results.
- Included the split connector projects in the Docker restore so container builds resolve every connector assembly.

## [0.15.0] — 2026-07-12

### Added

**SQL Logic, Parser & Correctness Fuzzing (Phases 1-4 & Hardening)**
- Shipped pure in-memory `MOCKDB()` crash-testing fuzz harness, executing up to 1,000,000 queries in under 5 minutes without memory leaks or unhandled parser faults.
- Added **NoREC (No Relation Query Evaluation)** correctness checks, automatically comparing optimized count queries against unoptimized case-when sum queries on `MOCKDB()` to assert logical execution parity.
- Added **Token Corruption & Mutation Fuzzing** (5% probability) to ensure the parser recovers cleanly with structured `SyntaxException` warnings rather than unhandled index or reference crashes.
- Extended fuzzer query walks to support advanced relational syntax: windowing functions (`ROW_NUMBER()`, inline partition/order frames, and named `WINDOW` declarations), filtering clauses (`QUALIFY` and aggregate `FILTER(WHERE...)` clauses), and advanced grouping set combinations (`ROLLUP`, `CUBE`, `GROUPING SETS`, `ALL`).
- Added diagnostics, concurrency blocks (`PARALLEL BEGIN ... END`), transactional bounds (`COMMIT`/`ROLLBACK`), system options (`SHOW`/`SET`), and global variables (`@@NOW`, `@@TODAY`).
- Integrated recursive AST expression minimizer (`QueryMinimizer.cs`) to isolate and prune crashing queries to minimal reproduction cases.
- Configured fuzzer iterations using the `ETLSQL_FUZZ_ITERATIONS` environment variable, defaulting to 500 for check-ins.

**Column-to-Column Interactive Lineage Engine**
- Built an interactive, high-fidelity Vanilla JS column-to-column lineage graph engine featuring ReactFlow-style visuals, visual mapping ports, midpoint edge badges, and column path isolation.
- Added cursor-pinned zoom math, floating details sidebar, Ctrl-Click lineage filtering, node filters, PII toggles, inline formulas, and recursive BFS column lineage traces.

**Shared Connection Governance & Secret Hardening (Phase 7)**
- Added organization-designated sensitive connection metadata and per-connection use ACLs.
- Added connection catalog with `SHARED:alias` expansion.
- Shipped Portal secret store (admin API, provider, key-ring checks).
- Created native admin services (Slice E) and lifecycle CLIs (Slice A) for secrets.
- Hardened parsing to reject unquoted `SECRET:` or `ENC:` values and lint unresolvable references.

**High Availability (HA) & Soak Certification (Phase 6)**
- Added native HA large-job soak runner, HA fault-injection runner, and CLI commands.
- Integrated HA diagnostics bundle and metrics snapshots.
- Shipped sustained load workload templates, topology harness, and evidence validation gates for pre-release verification.

**Adaptive Execution & Resource Controller (Phase 2)**
- Integrated adaptive worker admission and concurrency caps for parallel loops.
- Wired adaptive batch and memory grant setpoints based on resource sampler.
- Gated spill writes with adaptive concurrency.

**Allocation Budgets & Spill Churn Reduction (Phase 1)**
- Met Gate F round-trip performance benchmarks: +74% throughput, -63% GC allocations at scale (10M / 50M rows and 1B scale certification).

## [0.14.0] — 2026-07-05

### Added

**Enterprise Policy Enforcement & Monitoring (Phase 3)**
- Added an administrator-only policy-authority API (`api/admin/policy-authority`) to validate, version, sign, publish (staged or active), activate a staged version, emergency-rollback, and retrieve organization policies per tenant/environment, backed by a durable append-only published-version history (dual-provider SQLite/PostgreSQL migrations).
- Added machine-authenticated policy distribution (`GET api/policy-authority/envelope`): enrolled machines retrieve their signed policy using enrollment headers plus an optional TLS client certificate; responses are bound to the registered tenant/environment, and unknown, revoked, or reassigned machine identities are refused and audited.
- Added a policy-authority availability health check and signing-key-rotation tracking; publication, activation, rollback, machine revocation, and distribution denials are recorded in the durable audit trail.
- Added staged rollout and emergency rollback with monotonic issuance, so clients that reject older issuance times always converge on the newer signed version.

**Billion-Row Columnar Execution Foundations**
- Designed and implemented a native, high-performance, append-only segmented `#temp` storage engine with `ColumnBatch` buffers to bypass row-at-a-time (`Row`/`DataTable`) overhead.
- Built a process-wide memory-grant arbiter (RAM governor) backing external sort, join, distinct, aggregates, and window query operations, dynamically controlling memory ceilings and triggering partition spilling.
- Optimized spilling to use large sequential spill extents (128 MB target) to reduce file metadata and reader/writer overhead.
- Integrated bounded double-buffered pipelining to overlap extent writing with chunk production.
- Optimized projection, UTF-8 selection slicing, and key-only/numeric aggregations directly on native buffers (columnar islands).
- Added adaptive hash partition sizing, window/join fan-out scaling, and sort run extraction without boxing.
- Integrated scale certification tiers: Smoke (1 GB), Standard (4 GB, 10M rows), Stress (8 GB, 5M rows), and Huge (16 GB, 50M rows).

**Row-Level Security (RLS) & Impersonation (Phase 1 & 2)**
- Added identity system variables (`@@CURRENT_USER`, `@@CURRENT_USER_ID`, `@@REAL_USER`, `@@IS_ADMIN`) and functions/predicates `HAS_GROUP('name')` / `HAS_ROLE('name')` with default-on admin bypass.
- Added table-valued `USER_GROUPS()` and `USER_ROLES()` to query active groups/roles in joins.
- Implemented secure preview-as/impersonation for folder editors and administrators, never-cached sensitive reports, and recipient-level execution identity resolution for subscription emails.

**File Connectors & Excel Write Support**
- Added write and append support for Excel (.xlsx) files via MiniExcel.
- Enforced stream-on-the-fly decryption and decompression for FlatFile, JSON, XML, and Excel connectors.
- Added support for `.etlds` extension for exported dataset files and `.etlsnap` for Apache Arrow snapshots.

**Host Metrics & Operational Alerting**
- Added persistent host metrics tracking disk/memory/CPU capacity, a new `SHOW HOST METRICS` statement, and daily rollups.
- Added automatic reconciliation of stale RUNNING jobs as `INTERRUPTED` on startup.
- Shipped Portal operational metrics digest email.

**SFTP Connector Hardening**
- Host-key verification using `HOST_KEY_FINGERPRINT` for MITM protection.
- Opt-in atomic upload (`ATOMIC_UPLOAD = true`) uploading to temporary files before renaming.

### Changed

- **Octocolee Product Naming:** Introduced Octocolee as the product name (ETL-SQL remains the engine name).
- **Default Columnar Temp Storage:** Configured columnar temp storage by default.
- **Release Infrastructure:** Added lightweight secret scan, SBOM generation, and pre-release gates.

### Fixed

- **Parser and Security Fixes:** Sanitized `QuoteIdentifier` routines to prevent SQL injection.
- **VS Code Extension & TUI Fixes:** Fixed VS Code extension vulnerabilities, terminal command builder escape bugs, and resolved window resize lag/input blocking on Unix in the TUI.

### Security

- **Execution Policy Enforcement Boundary:** Added execution policy snapshot context (`ExecutionPolicySnapshot`) and dynamic policy validation.
- **Shared Enforcement Snapshot:** An immutable policy snapshot is captured when execution begins and propagated unchanged through CLI, TUI, Report Player, Portal, Orchestrator, parallel branches, recursion, and scheduled jobs, making denials deterministic across in-process and spawned execution.
- **Governed Connector Egress:** Enforced enterprise connector-type, destination host, scheme, and port allowlists before DNS resolution and connection creation, including dynamic REST redirect/pagination/template targets. Local egress denials surface as a plain security error; organization-policy denials carry the governed key and correlation identity.
- **DNS-Rebinding & Proxy-Bypass Hardening:** The REST connector re-validates the DNS-resolved address at connect time and pins the socket to the validated set, and disables ambient proxy use — closing rebind-to-internal-IP and proxy-bypass paths. Obfuscated IP literals are normalized and loopback/link-local/private/CGNAT/ULA ranges are denied unless explicitly listed; URL-embedded credentials are rejected regardless of policy.
- **Filesystem Policy Boundary:** Restricted local paths in remote file transfers, directory synchronization, and recursive file/directory operations. `COPY FILE` and recursive directory copy stream through handle-validated opens (OS-resolved final-path re-check after open) to resist link-substitution races; delete/move/copy re-authorize immediately before the OS call.
- **Governed Resource Ceilings:** `MAX_PARALLEL_DEGREE`, `MAX_FILE_OPERATIONS`, `MAX_RECURSIVE_DEPTH`, `MAX_SMTP_EMAILS_PER_SCRIPT`, and `MAX_STRING_RESULT_SIZE` cannot be weakened by `SET`, configuration, environment variables, command-line options, restored sessions, or report parameters; the enterprise ceiling is bound from the immutable execution snapshot at execution start and re-checked at each operation boundary.
- **Allowed Extension Tightening:** Removed generic `.tmp` from whitelisted user file extensions to prevent insecure temp file usage.

## [0.13.0] — 2026-06-28

### Added

**Apache Arrow Snapshot Integration**
- Completed end-to-end Apache Arrow IPC snapshot support: the `SnapshotStore` now saves and loads secure `.etlsnap` zip packages by default in CLI and local execution contexts.
- Local and CLI snapshot packaging runs without explicit key configuration by falling back to host-bound at-rest encryption (see Security for the hardened behavior).
- The report runtime player now lazy-loads and decodes Arrow IPC streams on-demand with automatic fallback to JSON row endpoints for older clients.
- Downloaded and bundled the minified Apache Arrow JS library (`arrow.min.js`); synchronized front-end runtime assets across Portal, Player, and VS Code extension.
- Added test coverage verifying CLI/local `.etlsnap` roundtrip packaging.

**Portal Execution Metrics & Observability**
- Added persistence of per-execution resource metrics (CPU, memory, duration) to the Portal database so historical load can be trended over time (`AddPortalExecutionResourceMetrics` EF migration for both SQLite and PostgreSQL).
- Exposed a historical execution load metrics endpoint on `AdminController` for operators and monitoring systems.
- Added lazy-loading of Arrow snapshot rows in the Portal to avoid pulling large result payloads into memory until requested.

**`SHOW PORTAL USAGE METRICS` and `SHOW PORTAL OPERATIONAL METRICS` Statements**
- Added `SHOW PORTAL USAGE METRICS [INTO #t]` inside an `EXECUTE portal` block to return report view counts, unique viewers, refresh health, and subscription delivery failures for the requested period.
- Added `SHOW PORTAL OPERATIONAL METRICS [INTO #t]` to return live queue depth, execution concurrency caps, recent failure counts, storage size, schema migration status, and last-24-hour execution load/resource buckets — complementing the existing `GET /health` endpoint with a scriptable, queryable form.
- Wired both statements through the parser (`SystemParser`), AST (`ShowPortalUsageMetricsStatement`, `ShowPortalOperationalMetricsStatement`), and `PortalDataSource`; updated `PORTAL_SHOW.md` help file, `Grammar.md`, and `Syntax_Index.md`.

**`SHOW LOCKS` Statement**
- Added `SHOW LOCKS` to display currently held engine-level and orchestrator-level resource locks, aiding live diagnosis of stalled pipelines and contention scenarios.
- Documented `SHOW LOCKS` in `Grammar.md`, `Syntax_Index.md`, `User_Manual.md`, `PORTAL_SHOW.md` help file, and the `SHOW` keyword help document; wired a corresponding test in `SystemAndReportHandlerTests`.

**LSP Cross-File Declaration Resolution**
- Extended the Language Server's `DefinitionProvider` and `HoverProvider` to resolve `GO TO DEFINITION` and hover targets across all currently open files in the workspace, not just the active document.

### Changed

**Performance — Engine & Language Server**
- Indexed lineage in `LineageTracker` and cached parameter scans in `ParameterScanner` to avoid repeated linear walks during analysis and execution.
- Added parse-result caching to `RunScriptStatementHandler` so `RUN SCRIPT` targets that have not changed on disk are not re-parsed on every invocation.
- Cached LSP definition declarations in `DefinitionProvider` and `DocumentStateStore` to avoid redundant re-analysis on every keystroke.
- Hardened Portal metrics and scaled hot paths: added `AssetFingerprinter`, tuned spill-store and external sort/join engines, and improved scheduler throughput under load.

**Machine-Aware Orchestrator Throttling & Startup Sweep**
- `JobThrottle` now reads available logical processors and physical memory at startup to derive a machine-aware default concurrency ceiling, preventing over-subscription on small VMs.
- Added `ChildProcessTracker` to associate child processes spawned by the Orchestrator with their parent job, enabling clean resource reclamation on job cancellation.
- Added a startup temp-table sweep in `EngineRunner` to remove orphaned `#temp` working directories left by crashed sessions, preventing unbounded disk growth.

**Stabilization & Refactoring (Engine, Analysis, Portal, TUI, Tooling)**
- Completed a broad stabilization pass across the engine: audited and hardened all `ETL-SQL.Engine` statement handlers, `RelDateResolver`, `ResultFormatter`, `SessionStateManager`, `VariableScopeManager`, `CteManager`, `PushdownEngine`, `QueryCompiler`, `DataSourceManager`, `LineageManager`, and `SpillStore`.
- Hardened the `AliasScanner`, `SnippetLibrary`, and `SnapshotStore` in `ETL-SQL.Core` and `ETL-SQL.Reporting`; made the `sync-assets.js` asset-sync script idempotent and banner-aware.
- Tightened `AbsolutePathRule`, `CredentialLeakRule`, and `FileSystemSecurityRule` linting rules with additional corpus cases for path boundary and credential-leak scenarios; strengthened `SchemaValidationRule` in Analysis.
- Hardened `CryptoUtils`, `MachineBoundCrypto`, and `LruCache` in `ETL-SQL.Core.Common`; hardened `SqliteSessionMetadataStore` with retry semantics and tighter WAL mode configuration.
- Hardened engine cleanup and path handling across `RunScriptStatementHandler`, `ExecuteStatementHandler`, `BundleStatementHandlers`, `WaitForFileStatementHandler`, `CteManager`, `ProcedureExecutor`, and `SessionStateManager`.
- Hardened async export and backup paths in `BackupRestoreService`, `EngineRunner`, `BrowserReportPdfExporter`, `ExportController`, and the TUI `ConsoleEditor`.
- Added `AssetFingerprinter` to the Portal for cache-busting on static asset updates; added EF migration for PII column encryption on both SQLite and PostgreSQL providers.
- Stabilized `JobApiEndpoints` with improved cancellation propagation and error surfacing; tightened `NodeCapacityMonitor` assertions and added `SchedulerService` queue-wait-time argument fixes.

**TUI Frame Metadata Caching**
- `EditorRenderer` now caches rendered frame metadata between redraws, reducing CPU usage during idle periods and making the status bar and key-binding overlays allocation-free on unchanged frames.

**Documentation & Policy**
- Reconciled identity configuration reference in `Administrators_Guide.md` to match shipped OIDC behavior.
- Tightened contribution rules and compatibility policies in `CONTRIBUTING.md`.
- Documented future performance and scalability enhancements in `TODO.md`.

### Fixed

- **Support bundle redaction**: `SupportBundleBuilder` now redacts connection-string passwords, API keys, and JWT secrets from all diagnostic fields before archiving; added corresponding `OperatorToolingTests` coverage.
- **Portal database migration test failures**: Resolved a portal database upgrade migration ordering issue and fixed a metric timezone normalization bug that caused flaky test failures under certain locale configurations.
- **SFTP connector `ConnectionStringBuilder`**: Corrected option serialization for `SFTP` connector key-file auth paths.
- **TUI frame caching**: Fixed stale frame metadata being rendered after connection or tab changes in `EditorRenderer` and `StatusBar`.
- **Migration lint corpus**: Added a migration lint corpus (`test(compat)`) to catch invalid dialect usage introduced across schema migration scripts.
- **Scheduler test mock**: Fixed `SchedulerService` test mocks that passed an incorrect argument count for the queue-wait-time parameter after an API change.
- **GROUP BY ALL column expansion**: Resolved a bug in `SelectStatementHandler` where `GroupByAll` was expanded before output column expansion, resulting in engine crashes when star-modifiers (`* EXCLUDE (...)`) or qualified stars (`t.*`) were present in the query.
- **Positional reference star projection checks**: Hardened positional reference checks in `Parser.ResolvePositionalReference` to correctly identify and block qualified star and star-modifier projections from bypassing positional sorting/grouping syntax checks.

### Security

- **PII column encryption at rest**: Portal database columns storing user PII (email addresses, display names in audit records) are now encrypted at rest using a key derived from the configured Data Protection key ring, applied via a background maintenance service and corresponding EF Core migration for both SQLite and PostgreSQL.
- **Support bundle hardening**: Connection strings, JWT secrets, and API keys are now actively redacted from the support bundle rather than relying solely on config-key exclusion lists.
- **Crypto hardening**: Strengthened `MachineBoundCrypto` key derivation and `CryptoUtils` authenticated-encryption paths; added additional test coverage for encrypt/decrypt roundtrips and tamper-detection.
- **Service Account token exchange timing mitigation**: Hardened the service-credentials token endpoint against client-ID enumeration timing attacks by always executing password verification against a dummy hash when the Client ID is not found or is inactive.
- **Client certificate store handle leak cleanup**: Resolved an OS handle leak in `EnterprisePolicyRuntime` during OIDC/HTTPS policy certificate store searches by disposing non-matching certificate instances.
- **Egress sanitization & parameter utility ReDoS hardening**: Hardened regular expressions in `ConnectorExceptionWrapper` and `ParameterUtility` to use source-generated regex `[GeneratedRegex]` with a `1000ms` timeout to protect against catastrophic backtracking.
- **Snapshot at-rest encryption fallback hardening**: When `Portal:Dataset:AtRestKey` is unset, report snapshot (`.etlsnap`) packages now fall back to the same host-bound `ENCRYPT=MACHINE` protection used for dataset caches (DPAPI LocalMachine on Windows; authenticated AES-256-GCM keyed from the machine id elsewhere), instead of a source-public default key. Reading a key-managed snapshot now fails closed if the key is absent. `MachineBoundCrypto.Protect/Unprotect` are exposed for reuse, and a one-time warning is logged when the host-bound fallback is in effect.
- **Authenticated machine-bound generic encryption**: `CryptoUtils` machine-key protection on platforms without DPAPI is now encrypt-then-MAC (HKDF-SHA256 encryption/MAC sub-keys + HMAC-SHA256 verified in constant time) instead of unauthenticated AES-CBC; legacy CBC-only payloads remain readable.
- **`machine.key` permissions**: the generated machine key file is now created owner read/write only (`0600`, directory `0700`) on Unix, atomically, so it is never briefly world-readable.

## [0.12.0] — 2026-06-19

### Added

**Practical High Availability — Multi-Node Portal & Orchestrator**
- Made both the Portal (EF Core) and Orchestrator (hand-written) state stores **provider-selectable** between SQLite (default, unchanged) and PostgreSQL via configuration (`Portal:Database` / `Orchestrator:Database` Provider + ConnectionString), removing the previously hardcoded SQLite coupling. PostgreSQL is implemented end to end for both stores and verified against a real Postgres via Testcontainers: the Portal gained a dedicated migrations assembly for Postgres, and the Orchestrator store became a provider-neutral `RelationalJobHistoryStore` behind a dialect (portable SQL, with a Postgres `nocase` ICU collation backing `COLLATE NOCASE`).
- Added `etl-sql admin migrate-database --from sqlite --to postgres [--dry-run]` to copy existing single-node SQLite Portal/Orchestrator state into the configured PostgreSQL deployment: values are coerced to each target column's type, foreign-key ordering is bypassed for the load, identity sequences are resynced, and per-table row counts are verified — any mismatch fails closed (nothing is committed). `--dry-run` verifies counts and target-schema compatibility without writing.
- Added a unified `IArtifactStorage` interface with **Local** and **SMB/UNC** providers so reports, scripts, snapshots, and custom-map assets live on a shared root reachable by all nodes, with `SecurityService` guardrails enforced at the storage boundary.
- Added database-backed cluster coordination: **node heartbeats and a cluster registry** (liveness on the database clock, with expired rows pruned on the heartbeat loop), **monotonic fencing tokens** for state and shared-storage writes, and **database-backed leader election** that serializes migrations and singleton work. Stale writers are fenced and in-flight portal work is cancelled on node lease loss.
- Added per-node capacity gating with **job quarantine**, cross-node capacity claims, and snapshot write-failure recovery.
- Added a scalable **HAProxy** docker-compose with sticky (session-affinity) balancing, a configurable shared Data Protection key ring, and a lightweight `GET /healthz` load-balancer probe (richer diagnostics remain on `GET /health`). HA clusters require a shared artifact root, a shared key ring, identical JWT/orchestrator/dataset keys across nodes, and load-balancer session affinity for node-local interactive sessions.

**Job-Scoped State Persistence & Incremental Watermarking**
- Implemented `GET_JOB_STATE(key)` and `SET_JOB_STATE(key, value)` primitives for scheduled and ad-hoc incremental data loads.
- Buffered state updates during execution, committing them atomically to the orchestrator store (SQLite or PostgreSQL) only upon successful script completion.
- Added a developer CLI fallback that persists state in local `[script_name].etlstate` JSON files.

**JSON/Spec-Backed Schema Contract Checks**
- Extended the `EXPECT SCHEMA` syntax to validate schemas using a reviewed JSON specification contract file: `EXPECT SCHEMA target FROM 'path/to/spec.json' [ON DRIFT WARN];`.
- Added support for verifying column presence, type family matching, nullability constraints, string length limits, and decimal precision/scale settings loaded from the JSON `"schema"` array, respecting `context.ResolvePath()`.

**Certified OpenID Connect (OIDC) Authentication**
- Implemented federated login, logout, and token refresh in the Report Portal with support for external Identity Providers.
- Hardened user account binding by keying local profiles to the immutable OIDC `sub` (subject) claim to prevent takeover risks if usernames/emails are reassigned.
- Added dynamic group mapping to synchronize identity provider role/group claims to local Report Portal user groups at login.
- Added configuration diagnostics and redacted status checks to ensure OIDC provider availability can be monitored without exposing client secrets.
- Certified recovery scenarios (IdP outages, JWKS key rotation, claim modifications, and token revocation) with a robust integration test suite.

**VS Code Extension Enhancements**
- Cleaned up ESLint static analysis and type declarations across TypeScript sources.
- Stabilized the extension integration test suite by tuning Mocha bootstrap timeouts to accommodate headless environment activation delays.

### Changed

**Pushdown Aggregation & Staged Extracts**
- Enabled SQL pushdown for eligible `SELECT ... INTO #temp` queries containing `GROUP BY`, aggregates, `DISTINCT`, and compatible joins. Pushes aggregation down to the source database and streams only grouped/filtered results back.

**Cross-Connection Semi-Join Pushdown**
- Added an optimizer that rewrites joins between small local temp tables (1-1000 rows) and large remote SQL tables to push a parameterized key filter (`IN` clause) directly to the remote query, preventing full-table memory loading.
- Optimized compiling of the query key list using driver-parameterized values (`@p0`, `@p1`, etc.) to leverage caching and prevent injection, with plan visibility under `[SEMI-JOIN PUSHDOWN ON ...]`.

**Evaluator Performance Enhancements**
- Optimized hot-path identifier and column resolution by switching to allocation-free `Row.TryGetValue` instead of copying new row columns dictionaries, saving significant heap allocation during streaming query execution.
- Avoided redundant column lookups during variable and identifier evaluations using a unified `TryResolveIdentifier` check.

### Fixed

**Test Stability**
- Stabilized two timing-sensitive Docker integration-lane tests that failed intermittently only under full pre-release load: relaxed a `Retry-After` delay assertion to tolerate the ~15.6ms Windows timer quantum, and raised the orchestrator scheduled-job history poll timeout above the container's own job timeout so a job nearing its budget under load is not abandoned prematurely.

## [0.11.0] — 2026-06-14

### Added

**Secure Datasets**
- Reworked the DATASET subsystem for multi-user safety: globally unique dataset names with stable-Id storage paths, dataset→folder linkage where `PUBLIC` resolves to folder-read permission, and caller-identity threading that closes an ACL bypass.
- Added portal-managed at-rest encryption for the dataset cache (parquet encrypted at rest), failing closed on a missing or weak at-rest key, with at-rest key rotation and a verification deck.
- Added `EXPORT DATASET` (a portable transport-encrypted copy) and `PUBLISH DATASET` (import a portable file and re-encrypt at rest).
- Added serve-stale-with-warning behavior plus an editor/owner refresh gate, refresh triggers, and authorization/atomicity hardening.

**Script-First Portal Reconstruction**
- Added `EXPORT PORTAL CONFIGURATION` to export users, groups, memberships, folders, ACLs, report publications, dataset metadata/grants, SMTP aliases, subscriptions, and alerts as a versioned, idempotent `.etlsql` bootstrap script that emits logical names (never database IDs).
- Excluded all credentials, keys, and cached values from the export, emitting `${...}` secret placeholders with a generated requirements header.
- Made bootstrap import deterministic and rerun-safe (create-or-skip by logical name) with `SET WHAT_IF ON` dry-run validation that fails closed on missing secrets or references.
- Added a companion content manifest / recovery runbook, and an automated clean-server round-trip reconstruction proof.

**Multi-User Correctness & Recovery**
- Fixed the folder/asset ownership lifecycle (ownership now implies Manage) with explicit ownership transfer/reassignment before user deletion.
- Made audit recording part of the operation contract: security-sensitive mutations and their audit rows now commit atomically, with correlation IDs for background work and opt-in retention.
- Added a durable per-job execution lease (Orchestrator), a recoverable subscription lifecycle, and a durable subscription delivery ledger with at-most-once semantics and idempotency/failure tests.
- Added per-user execution fairness limits, scriptable SMTP connection management, refresh-token reuse detection/purge with cached-token validation, and bounded report-snapshot retention.

**Operator Tooling (CLI)**
- Added an `etl-sql admin` command group with `admin doctor` (a backward-compatible alias of `doctor`) and `admin support-bundle`, which produces a credential-redacted archive (config, health snapshot, recent logs, database metrics).
- Added `etl-sql init` to scaffold a starter configuration (with a generated JWT secret) and a first runnable `.etlsql` script for CLI-first onboarding.
- Added `etl-sql admin backup` (split-custody data + keys archives) and `etl-sql admin restore` with fail-closed `--validate` (matching backup-id pair, key-version coverage, per-file checksums, and version compatibility).
- Surfaced database schema migration status on the operational metrics endpoint, and wired the N→N+1 in-place upgrade-path drill into `Test-PreRelease.ps1` as a release gate.

**Verification & Observability**
- Added a hosted-service integration lane, genuine multi-process coordination tests, fault-injection/recovery tests, an automated backup/restore drill, and an admin operational metrics endpoint (queue depth, active executions, failure rates, dataset/snapshot disk usage).

**Language & Engine**
- Added inline tags in `CREATE TABLE` and `INT(N)` fixed-width digit precision.
- Added a memory-grant arbiter, tag value validation, and lineage cycle warnings.

### Changed

- **Licensing:** Relicensed ETL-SQL from PolyForm Noncommercial 1.0.0 to the Apache License 2.0 and aligned the installer, VS Code extension metadata, bundled browser assets, contribution policy, and public documentation.
- **Documentation validation:** Added connector-aware checks for `CREATE CONNECTION` examples so unsupported option names and published option values fail the documentation test suite instead of passing grammar-only validation. Connector metadata now exposes supported named `PATH`, `HOST`, and flat-file truncation options used by public examples.
- Formalized automatic SQLite schema migrations on Portal startup: the applied migration set is logged and a migration failure now fails fast rather than serving a half-migrated catalog.
- Realigned the `CREATE` `ENCRYPT` clause as transport-only and removed the cleartext-credential dataset-refresh sidecar.
- Adopted an optimistic-concurrency contract for concurrent administration, batched dataset-listing permission checks for performance, and refreshed branding, trademark, logo, and README positioning.

### Fixed

- Resolved FLATFILE connectors with EXCEL/JSON/XML/PARQUET/AVRO formats to their correct dialects in `PipelineGenerator`, and fixed a `FlatFileDataSource` compiler error.
- Fixed `SessionCache` race leaks and stale admin caller context, a refresh debounce race, and disabled accounts surviving LDAP login; removed the hardcoded first-run admin password.
- Corrected dataset at-rest encryption metadata to be truthful, required Manage to change dataset access level, and regenerated the dataset-refresh-permission migration via EF tooling.

### Security

- Backup secret artifacts (keys archive, key ring, re-injected config) are written with owner-only permissions, and backup manifest validation rejects path-traversal entries.
- Hardened portal sessions and anonymous delivery, added authentication rate limiting and a content security policy, and added runtime secret rotation.
- Closed authentication, SSRF, injection, key-handling (.p8), and audit release blockers; added Dependabot for the NuGet and npm ecosystems.

## [0.10.0] — 2026-06-08

### Added

**Experimental: Specification-Driven Development (Beta)**
- Added `gen-script` CLI command to compile standardized JSON specification contracts into ETL-SQL starter scripts. Generated templates include source layout review notes, confidence/source-evidence comments, casting expressions, inline lineage tags, `EXPECT SCHEMA` gates, validation issue summaries, optional quarantine tables, and outbound load scaffolding.
- Added `extract-spec` CLI command utilizing PDFsharp to automatically trim and extract data dictionary pages from large vendor PDF documents using heuristic keyword scoring.
- Added workflow guide `Docs/Reference/Spec_Driven_Development.md`, prompt instruction guide `Docs/data_spec_parser_instructions.md`, machine-readable contract `Docs/Reference/spec_pipeline.schema.json`, and Cookbook recipe 25 with a runnable customer-feed example.
- Added [PipelineGenerator](./src/ETL-SQL.App/App/PipelineGenerator.cs#L14) and [SpecExtractor](./src/ETL-SQL.App/App/SpecExtractor.cs#L12) test suites under `tests/ETL-SQL.Tests/App/` covering contract validation, generated-script parsing, review metadata, validation gates, and PDF trimming scoring.
- *Note on limits*: This is a developer productivity feature, not an automated production-pipeline generator. LLM spec parsing and vendor formats are variable; generated scripts are intended as reviewed starting points. Developers must verify the JSON, complete the extraction query, review evidence/low-confidence fields, and test against real vendor files.

**Terminal IDE (TUI) Modernization**
- Implemented collapsible sidebar file explorer tree and tabbed multi-file support in [ConsoleEditor.cs](./src/ETL-SQL.TUI/UI/ConsoleEditor.cs#L29).
- Added support for multi-cursor editing, F1 help dialog shortcuts, and drag-to-select text in the editor.
- Added in-editor text find/search with result highlighting and `F3`/`Shift+F3` navigation.
- Added live query diagnostics while editing and visual gutter diagnostic markers.
- Added non-blocking, cancellable script execution, allowing queries to run asynchronously in the background.
- Added a Schema Explorer in the sidebar showing database tables and views with lazy loading support.
- Added a Variables explorer tab in the bottom pane matching the VS Code Variable Explorer functionality.
- Added query result-cell navigation and inspection, along with cell-value inspection popups.
- Added automatic workspace persistence and recovery, preserving open files and tabs across TUI restarts.
- Added customizable JSON-based editor themes with a preset theme library and `F3` theme-cycling hotkey.
- Re-implemented robust console keyboard input via Win32 ReadConsoleInput, resolving terminal input lockups.
- Added per-tab caching for query results, execution messages, active execution tree, and performance metrics.
- Added a new `rollback-all-transactions` command to abort all active transactions.
- Added an Output tab to act as a durable, clickable home for served URLs and export paths.
- Added custom terminal rendering features including braille line charts, fractional-block bar charts, buttons, containers, and `RELDATEPICKER` controls.
- Added a TUI Command Palette (`Alt+P`) and support for exporting reports directly to Markdown or PDF.
- Added a `serve` utility (`Ctrl+Shift+R`) to run report previews directly in the browser via dynamic self-invocation, supporting serve-folder multi-report launching.
- Added Publish to Portal support (matching VS Code publish features) and connection reset commands.

**Connectors & Integrations**
- Added a native **Neo4j** graph database connector supporting key merging, validation, and metadata queries (see [Neo4jConnector.cs](./src/ETL-SQL.Connectors.Databases/Neo4j/Neo4jConnector.cs) and [Neo4jDataSource.cs](./src/ETL-SQL.Connectors.Databases/Neo4j/Neo4jDataSource.cs)).
- Added outbound writing support and completed production gaps for the REST API connector.
- Enhanced Azure Blob, SFTP, S3, and local Directory connectors to include fallback decryption and structured path parsing.

**Language, Lineage & Governance**
- Added `CREATE TAG` and `CREATE LINEAGE FROM ...` syntax to support programmatic importing of curated lineage assets and metadata tags.
- Added the `DIFFERENCE(s1, s2)` Soundex similarity scoring string function (see [FuzzyFunctions.cs](./src/ETL-SQL.Engine/Functions/FuzzyFunctions.cs)).
- Added a cross-platform CLI `etl-sql purge` command for cleaning up old data and session histories.
- Expanded SQL Logic Test (SLT) coverage for index creation, table truncation, table alteration, `LEFT SEMI`/`LEFT ANTI` joins, and `QUALIFY` statements.

**Verification & Orchestration Hardening**
- Added job scheduler chaos coverage and concurrency race verification tests (scheduler, subscription, and active-work).
- Added a subscription delivery diagnostics UI and preserved subscription failures in the history store.
- Added verification tests for Report Portal user permission models and user workflows.
- Added a new capacity planning guide (`docs/architecture/roadmaps/Capacity_Planning.md` or similar) and published service capacity baselines.
- Added capacity workload templates and row-volume capacity planning profiles.
- Added scaling tests for portal administration catalogs and enterprise identity lifecycle verification.

### Fixed
- **Query Parser:** Fixed parser bugs for `LEFT SEMI`/`LEFT ANTI` joins and tolerated trailing semicolons (`;`) for statements inside `BEGIN`/`TRY` blocks.
- **Cookbook Recipes:** Audited and fixed all 23 Cookbook recipes to ensure they compile and parse cleanly, fixing issues with `ENCRYPT`, `SEND EMAIL`, `EXEC`, `DECLARE`, and deprecated `WITH PARAMETERS` report options.
- **TUI Editor:** Implemented file overwrite warnings when a file changes on disk, fixed sidebar layout wipeout during redraw by clearing partial line width, and resolved keyboard input lockups on Windows.
- **TUI Autocomplete:** Fixed snippet triggers (`$mssql`) showing inside the autocomplete suggestions and prevented crashes when brackets appeared in prompt titles.
- **TUI Metadata:** Restored temp table querying inside [TuiMetadataManager](./src/ETL-SQL.TUI/UI/SuggestionProviders.cs#L106).
- **Report Preview:** Fixed report preview wrapping bugs, added rounding for Card/Table numbers, and added page navigation arrows via keyboard/mouse.
- **Test Integrity:** Resolved parallel test conflicts in Neo4j tests, and excluded Docker LDAP portal tests from non-Docker lanes.

### Changed
- **Dependencies:** Upgraded `SQLitePCLRaw` package reference to `3.0.3` to resolve pre-release auditing and scoped it exclusively to Core instead of globally.
- **Code Refactoring:** Refactored `ConsoleEditor` dependencies to use dependency injection instead of service-locating patterns.
- **Platform Infrastructure:** Hardened shell scripts and systemd unit files to use Unix LF line endings.
- **Packaging:** Brought the Linux `.deb` installer to parity with the Windows MSI (including uninstall prompts and service configuration) and published VSIX as a standalone asset.
- **Release Tooling:** Made the pre-release NuGet dependency audit reliable on the pinned .NET 10.0.300 SDK with central package management — solution-level `--deprecated`/`--vulnerable` checks fall back to per-project auditing and fail with an actionable message rather than silently skipping when no authoritative audit can run.

### Security
Hardening from the v0.10.0 release-readiness security review:
- **Orchestrator API authentication:** The ad-hoc job API (`POST /jobs`, `DELETE /jobs/{id}`, `GET /jobs/{id}`) now requires the `X-Orchestrator-Key` header like the scheduled-job and management routes; only `/health` and `/metrics` remain open. The service fails fast at startup when no API key is configured while bound to a non-loopback address, and the MSI/Linux installers generate and mirror matching `Orchestrator:ApiKey` / `Portal:Orchestrator:ApiKey` values.
- **Spec module injection:** Restricted spec dataset names to a documented safe-identifier format, normalized each generated module path to stay within the modules directory, and escaped generated ETL-SQL string literals — preventing path traversal and ETL-SQL injection in `gen-script` output.
- **REST egress / SSRF:** Disabled automatic HTTP redirects in the REST connector; redirects are now followed explicitly with a bounded count, every hop's host is re-validated against the egress allowlist, and credential headers are stripped on cross-host or HTTPS→HTTP redirects.
- **Path Validation:** Enforced zero-trust path validation for the Snowflake `PRIVATE_KEY_FILE` option while accepting the documented `.p8` PKCS#8 key extension.
- **Token Permissions:** Restricted portal token file permissions strictly to the owner.

---

## [0.9.0] — 2026-06-01

### Added

**Reporting: Export Fidelity**
- Server-side ECharts SSR export path: report chart visuals can render real ECharts output into SVG for PDF generation.
- PDF export now includes chart-rendering coverage through `EChartsSsrRenderer` and `PdfExporter` tests, including a PDF magic-header assertion and chart visual rendering path.
- Markdown/table export formatting tightened through the shared report cell formatter so exported tables preserve cleaner display values across report outputs.

**Language: Pipeline Checkpoint / State Resume**
- `LabelName:` syntax as `SectionLabelStatement` — top-level labels auto-serialize `#temp` table contents (Apache Arrow spill) and variable scope (JSON) as named checkpoints.
- `GOTO LabelName;` control-flow statement with full scoping guardrails: GOTO may jump OUT of nested loops, conditionals, and `TRY…CATCH` blocks; jumping INTO nested blocks is a compile-time error; cross-script jumps blocked.
- `--session <id>` and `--resume` CLI flags: `--session` names the state store; `--resume` restores the most recent checkpoint and skips already-completed labels. Passing `--resume` without `--session` or without a saved checkpoint is a fail-fast error.
- LSP: section labels exposed in document outline for folding and symbol navigation; `GOTO` autocomplete lists reachable label names.
- Grammar, User Manual, and Specialized_Operations.md updated with label/GOTO syntax, scoping rules, and `--resume` CLI reference.

**Connector: Native MySQL / MariaDB**
- `MySqlConnector` provider built on the `MySqlConnector` NuGet package — eliminates the ODBC bridge dependency, delivers native dialect parsing, and wraps all provider exceptions as sanitised `ExecutionException`s at the connector boundary.
- Procedure/routine metadata discovery via `MySqlCatalogProvider`.
- Dedicated `MySqlFixture` / `[Collection("MySQL")]` so non-MySQL database tests no longer pay MySQL container startup cost.
- Third-party inventory updated with MySqlConnector 2.3.7 and Testcontainers.MySql 4.11.0.

**Diagnostics: EXPLAIN / EXPLAIN ANALYZE**
- `EXPLAIN <statement>` produces a query-plan table (ID, Operation, Details, Cost, Mode, Est. Rows).
- `EXPLAIN ANALYZE <statement>` adds Actual Rows, Actual Time, and Spill (bytes) columns by executing the statement under instrumentation.
- Available as a `--explain` CLI flag for whole-script plan output.

**Observability: Spill & Memory Metrics**
- `--perf` summary table now includes a "Disk Spilled: X MB" row.
- `--verbose` JSON telemetry packet includes `spilledMb`.
- `SHOW PROFILE` tracks `SpilledBytes` per statement alongside elapsed time and row counts.
- `ExecutionTelemetryManager` exposes `TotalSpilledBytes`, `SubquerySpilledBytes`, and `SortSpillCount` for downstream reporting.
- `Docs/Reference/Performance.md` (new): all four external engine thresholds and activation conditions, `SET` threshold overrides, `appsettings.json` defaults, spill storage and encryption, observability reference, memory model, tuning guidance table, and scale certification tier definitions.

**Governance: Execution Audit Log for Ad-Hoc Runs**
- `Engine:AuditAdHocRuns` appsetting (default: `false`) gates audit logging for standalone `--run` executions.
- When enabled, `EngineRunner` calls `IJobHistoryStore.LogJobStartAsync` / `LogJobEndAsync` so script runs appear in the Orchestrator execution history alongside scheduled jobs.

**Release Infrastructure**
- `scripts/Test-PreRelease.ps1`: local pre-release validation runner with resumable phases (source-hash fingerprinting prevents reusing stale results after code changes). Phases: sync-assets drift, restore, build, smoke/fast test lanes, Node.js unit tests, sample smoke, Smoke-tier scale cert. Optional switches: `-IncludeDockerIntegration`, `-IncludeStandardScale`, `-BuildInstallers`, `-SkipNode`, `-SkipScale`, `-Resume`.
- `scripts/Compare-CertBaseline.ps1`: diffs a `cert-report.json` against a stored baseline — exact pass/fail, result-row count, checksum, and elapsed-time regression (±50% threshold). Exits 1 with a regression table on any failure.
- `docs/architecture/roadmaps/Release_Capability_Matrix.md`: release claim matrix tying public product claims to concrete evidence and preventing release notes from overstating tested behavior.
- `scripts/Get-TestLaneInventory.ps1`: static lane inventory report showing discovered xUnit tests by lane, category trait, project, and fast-lane exclusion reason.
- `perf` lane now runs engine hardening performance tests plus the dedicated perf project; `fast`, `portal`, and `full` lanes include the Node lineage UI smoke test.
- Scale certification baselines committed: `certification-results/baseline-smoke.json` (Smoke, 1×) and `certification-results/baseline-standard.json` (Standard, 10×, 13 scenarios, all passing).
- `.github/CODEOWNERS` and Dependabot configuration added.
- Four GitHub workflow templates under `.github/workflow-templates/` (local-validated-release, manual-docker-certification, manual-release-validation, manual-scale-certification) — staged for future activation; not yet wired to automatic triggers.
- `docs/architecture/roadmaps/Release_Workflows.md` documents the local-first release ownership model and workflow template activation guide.
- Windows release packaging scripts hardened for reliable local/CI builds: resolved WiX tool lookup, WiX 3.x Program Files discovery, explicit MSI failure handling, and local validated release workflow WiX installation.

**Documentation**
- `Docs/Architecture/Lineage.md` (new): what is tracked, `LineageEntry` data model, `SHOW LINEAGE` syntax variants, Mermaid and OpenLineage export, `SHOW LINEAGE HISTORY` cross-run catalog, metadata inheritance rules, and Orchestrator (`etlsql.db`) integration.
- `Docs/Reference/Performance.md` (new): see Observability above.
- `docs/architecture/roadmaps/Release_Workflows.md` (new): see Release Infrastructure above.
- Architecture documentation expanded for connector, engine, expression evaluation, language server, lineage, orchestrator, parser/lexer, portal UI, report portal, reporting, TUI editor, variable scoping, and VS Code extension boundaries.
- `docs/guides/testing.md`, `docs/architecture/roadmaps/Test_Strategy.md`, and `scripts/README.md` reorganized around the current lane model, pre-release phases, SLT usage, coverage expectations, and installer prerequisites.
- Connector standards and reference docs corrected for current connector option naming rules, supported connector inventory, and source-boundary guidance.

**Tests**
- `ResumeEdgeCaseTests.cs` — 5 integration tests covering: fail-fast on IsResuming without checkpoint; fresh-variable guarantee on `--session` without `--resume`; GOTO keyword-target parse diagnostic; SaveSession graceful return for non-Evaluator contexts; mid-script resume uses loaded checkpoint state.
- `ParserErrorQualityTests.cs` — 17 parameterized cases across 4 constructs (GOTO, CREATE CONNECTION, SEND EMAIL, RUN SCRIPT) asserting error messages name the construct and expected token.
- `ExampleOutputCorrectnessTests.cs` — 6 assertion-based tests verifying correct output (row counts, column values, specific cell values) for self-contained scripts in `01_Basics/` and `07_Real_World/`: function library, window deduplication, incremental MERGE, data masking, anti-join reconciliation, and PIVOT.
- `CrossHostConsistencyTests.cs` — verifies that the same `.rptsql` fixture produces identical manifest structure (title, visual count, visual names, row counts, column names) when executed via `DashboardService` directly and via the Portal API execute → snapshot path.
- `MySqlTests.cs` — Docker real-integration tests for the new native MySQL connector.
- ETL scenario golden tests expanded to 27 scenarios covering staged ETL, cleansing, JSON extraction, file round trip, lineage tags/source columns, `WHAT_IF`, loops, `TRY...CATCH`, transactions, DML audit, merge, hash-change detection, set ops, recursive CTE, pivot/unpivot, semi/anti joins, and modular scripts.
- SLT release evidence added for custom ETL-SQL semantics plus the explicit `slt` lane; the release branch SLT lane passed on 2026-06-01.
- Docker-backed integration lane audited and stabilized; the release branch integration lane passed on 2026-06-01 with 97 tests covering connector and platform service boundaries.
- Standard scale certification evidence recorded on 2026-06-01: 13 scenarios passed at 10× row scale.
- Windows package evidence recorded on 2026-06-01: `publish_release.ps1 -Platforms win-x64` produced ZIP/VSIX assets and `build_msi.ps1` produced `ETL-SQL-Enterprise-v0.9.0.msi`.
- UI sandbox and Node smoke coverage added for lineage DAG, designer, script editor, VS Code webviews, datasets admin, and lineage catalog browser-side surfaces.

### Fixed

- **Report export rendering**: PDF chart export now uses the ECharts SSR pipeline so chart visuals render as real chart images; table and filter visual formatting paths were tightened for PDF/Markdown output.
- **VS Code Extension cross-platform hardening**: Added automatic execute permissions setup (`chmod +x`) on Linux/macOS for bundled executables, resolved terminal commands using dynamic shell detection (fixing PowerShell-only `&` operator errors on zsh/bash/cmd), fixed notebook engine lookup in packaged environments, resolved broken welcome links using a GitHub repository fallback in production, added auto-cleanup of temporary scripts, and implemented child spawn error listeners to prevent crashes.
- **`--resume` silently ignored**: passing `--resume` without `--session` would run the full script from the beginning with no warning. Now fails fast with a descriptive error.
- **Stale session state on fresh runs**: `LoadSessionState` fired whenever a `--session` ID was supplied, restoring variables from prior runs even without `--resume`. Now only called when `--resume` is explicitly set.
- **GOTO keyword targets**: the GOTO validation guard used `&&` so keyword tokens (e.g. `SELECT`) passed validation and produced a `GotoStatement` with a keyword target — a silent parse error that deferred to a confusing runtime failure. Targets now restricted to `TokenType.IDENTIFIER`.
- **`SaveSession` ArgumentException on mocks**: `SessionStateManager.SaveSession` hard-cast `IExecutionContext` to `Evaluator` and threw `ArgumentException` for any stub, mock, or sub-evaluator. Now returns early gracefully for non-Evaluator contexts.
- **BigQuery null dereference**: `t.Reference.TableId` in `GetTablesAsync`/`GetViewsAsync` had no null guard; `t.Reference?.TableId` added with a skip on null entries.
- **MySQL double-dispose**: `RollbackAsync` disposed `_transactionalConnection` in its `finally` block then nulled the field; if that `DisposeAsync` threw, the null-assignment was skipped and `DisposeAsync` was called a second time. Connection is now captured locally and nulled before the call in both `CommitAsync` and `RollbackAsync`.
- **Parser error messages**: 12 messages across `DataParser.cs` (CREATE CONNECTION), `ExtensionParser.cs` (SEND EMAIL), and `SystemParser.cs` (RUN SCRIPT) updated to name both the construct and the expected token, matching the quality bar of the core engine.
- **Docker platform service tests**: Report Portal and Orchestrator service Docker tests now build images through a direct `docker build` helper and `.dockerignore` excludes local databases/logs/generated output from build context archives.
- **Windows MSI discovery**: `build_msi.ps1` now detects installed WiX 3.x toolsets under Program Files, including v3.14 installations, before compiling the MSI.

### Security

- **JWT secret hardening**: `JwtSecretValidationService` rejects default or weak JWT secrets at portal startup in production mode.
- **CI workflow hardening**: CODEOWNERS enforces review requirements; Dependabot tracks dependency updates; `sync-assets.js -Check` runs in CI to prevent stale shared report runtime assets from shipping.

---

## [0.8.0] — 2026-05-25

### Added

**Connector Testing & Certification**
- **Connector Certification Matrix**: Formal 4-class certification framework (`MetadataOnly`, `MockedIntegration`, `LocalRealIntegration`, `DockerRealIntegration`) across all 21 connectors. `Connector` and `CertificationClass` traits on every test class enable targeted release gate selection.
- **FTP Docker real-integration**: `delfer/alpine-ftp-server` Testcontainers fixture covering connection, upload/download round-trip, root listing, wrong-password provider-failure wrapping, and `PORT` option handling.
- **REST API real-integration**: Loopback HTTP server tests for PUT and DELETE requests with Basic, Bearer, and API key auth; PUT body verification.
- **Azure Blob (Azurite) integration**: Smoke, upload/list round-trip, download, bad account key, expired SAS token, and host-allowlist enforcement.
- **SMTP (Mailpit) integration**: Docker-backed send-and-verify, multi-row batch, connection-refused and host-allowlist failure paths.
- **BigQuery emulator integration**: `ghcr.io/goccy/bigquery-emulator` Testcontainers coverage for T1 smoke plus T2–T4 unit coverage (invalid credentials, credential masking, host allowlist).
- **Snowflake emulator integration**: Emulator-backed tests plus unit coverage for JWT connection properties, host suffix normalisation, and host-allowlist enforcement. Fixed a `StackOverflowException` in `SnowflakeDataSource.CreateCommand`.
- **Parquet/Avro corrupt-file coverage**: Real-file negative-path reads that verify corrupt provider errors are wrapped as sanitised `ExecutionException`s.
- **Exception wrapping (T4)**: Provider-exception wrapping verified for 11 connectors: ORACLE, ODBC, EXCEL, PARQUET, AVRO, FTP, AZURE_BLOB, API, SMTP, REPORTPORTAL, ORCHESTRATOR.

**`etl-sql doctor` Enhancements**
- `--profile quick|full` — quick profile stays fast; full profile runs report-manifest smoke, PDF export smoke, Graphviz/browser capability checks, and service probes (Report Portal `/health`, Orchestrator `/health`, SMTP, SFTP, Azure Blob).
- `--json` output mode for automation.
- `--strict` flag returns non-zero on warnings.
- Full runtime-path write checks, parser/engine/linter/security/encryption/file/report-asset/Node/portal-DB health probes.

**Scale Certification Harness**
- `scripts/Test-ScaleCertification.ps1` runs smoke/standard/stress tiers with `CERT_ROW_SCALE`-driven row counts.
- Certified scenarios: external sort, aggregate, join, temp-table spill, result cap, window spill, CUBE grouping-set spill, scalar subquery cache, and non-persistent spill cleanup after success and forced failure.
- Each scenario asserts correct row count, `TotalSpilledBytes > 0` for spill paths, tier-derived managed-memory bounds, and cleanup completion.
- `FullyMaterializingDml` warnings for uncapped `MERGE`/`UPDATE`/`DELETE` paths documented with explicit limits.
- 50k-row `CREATE DATASET` Parquet snapshot/reload certified with row count and checksum (`Cert_Smoke_ReportDatasetSnapshotReload_50kRows`).

**Persistent Lineage & Stewardship Catalog**
- `ILineageCatalogStore` interface with `SaveLineageAsync`, `GetHistoryForTableAsync`, `GetHistoryForTagAsync`; implemented in `SQLiteJobHistoryStore` (`LineageHistory` table, auto-migrated).
- New statements: `SHOW LINEAGE HISTORY FOR TABLE <name>` and `SHOW LINEAGE HISTORY FOR TAG <key> [= 'value']`, both supporting `LIMIT` and `INTO #t`.
- Portal Lineage catalog view: target/source/source-file/tag/job queries, column and date filters, tags list, jobs list, source-file links, report links, CSV export, and saved query presets.
- Lineage catalog persistence for portal in-process report executions, bundle publish events, and `CREATE DATASET`/`CREATE VISUAL` runtime events.
- Authenticated portal APIs for table, source, source-file, tag, and job lineage history with report context attached.

**Report Portal Hardening**
- Concurrent snapshot/history/report/list reads during refresh and duplicate-refresh debounce verified by integration test.
- `EXPORT_CSV` and `EXPORT_PDF` audit events added to `ExportController`.
- Read-only report access: snapshot/export allowed, execute/refresh denied, private dataset ACL filtering on dependency and dataset-list endpoints.
- Report history modal updated with dedicated table rendering and horizontal scroll fallback for long hashes.

**Snippet Library Phase 4**
- 13 new built-in snippets covering common connector, lineage, reporting, and scheduling patterns.
- User-defined snippets loaded from disk at startup.
- TUI tab-stop navigation inside snippet placeholders.
- F1 reference integration: snippets surface in `HELP SNIPPETS` and the snippet reference panel.

**Documentation**
- Doc sanity tests: SQL blocks in `Grammar.md`, `Syntax_Index.md`, and all bundled help files parse without syntax errors; help link resolution verified; stale roadmap language guardrail for reference docs.
- Connector Standards doc updated to reflect XML streaming refactor (Rule 7 compliance).
- Scale certification claims page added (`docs/architecture/standards/ScaleCertification.md`).
- SLT corpus coverage documented in `docs/architecture/standards/SLT_Coverage.md`.

### Fixed
- **Snowflake StackOverflow**: `SnowflakeDataSource.CreateCommand` was recursively calling itself; fixed to delegate to the underlying connection.
- **VS Code password prompt**: "requires an interactive console" error when an `ENC:`-protected connection was opened in VS Code; password masking now works via the VS Code input mechanism.
- **Test coverage gate**: Coverage had slipped below 70%; restored to 70.8%+ with T4 exception-wrapping test additions.
- **SLT DML gap**: Added `dml.test`, `insert.test`, and `merge.test` to the SLT corpus; `MergeStatementHandler` was missing from `SltRunner` and is now registered. All 40 SLT files pass.
- **Oracle negative-path coverage**: `gvenzl/oracle-free` Testcontainers fixture extended with missing-table and invalid-SQL failure paths.
- **Azure Blob expired SAS**: `AzureBlobIntegrationTests` now generates and tests an expired account SAS token.

### Changed
- **XML streaming refactor**: XML connector refactored from full-DOM accumulation to streaming `XmlReader`, eliminating full materialisation of large XML files (Rule 7).
- **ODBC/Excel async exceptions**: Accepted exceptions documented with inline comments in `OdbcConnector.cs` and `ExcelDataSource.cs`.
- **`SET SHOW_SECRETS`**: `SET SHOW_PASSWORDS` is now an alias for the preferred `SET SHOW_SECRETS` form.
- **`v0.7.0` baseline notes moved**: Migration Guide updated to reflect 0.8.0 as the current baseline.

---

## [0.7.0] — 2026-05-18

### Added

**Reporting & Interactive Dashboards**
- **Advanced Drill-Down**: Implemented `DRILL_IN` and `DRILL_DOWN` for hierarchical, in-place data exploration; added `DRILL_TO` for cross-report navigation with parameter state passing.
- **Paginated Reports**: Support for `PAGINATED = ON` reports featuring automatic header/footer repetition, multi-page data grid spans, and specialized snapshot formats.
- **ETL Notebooks (`.etlnb`)**: Native VS Code notebook support with cell-based execution, stateful REPL persistence, and cross-cell IntelliSense for connections and variables.
- **Cross-Visual Highlighting**: Power BI-style interactive filtering where clicking a chart segment highlights related data across all other visuals.
- **Ghost Rendering**: Enhanced interaction logic with "ghosting" (dimming) support for Line, Scatter, Pie, and Donut charts during highlighting.
- **New Visual Types**:
    - **MAP**: Integrated ECharts-based mapping with custom GeoJSON support (`MAP_FILE`).
    - **Specialized Charts**: Added `GAUGE`, `BOXPLOT`, `WATERFALL`, `BUBBLE`, `RADAR`, and `CANDLESTICK`.
    - **Input Visuals**: Added `TEXTBOX`, `NUMBERBOX`, and `CHECKBOX` for direct scalar parameter input.
    - **Interactive Slicers**: Support for `SLIDER` and `SEARCH` visual types with immediate dashboard re-rendering.
    - **Interactive Multi-Select**: New `MULTISELECT` visual type rendering as a checkbox list with automatic parameter synchronization.
- **Collapsible Containers**: Support for `COLLAPSABLE = ON`, `ICON`, and pinning logic for overlay drawers and sidebar panels.
- **Deferred Execution**: Added `RUN` button support with staged parameter batching (prevents report refresh on every slicer change).
- **Visibility Engine**: Standardized `VISIBLE = ON|OFF` syntax (replacing legacy `HIDDEN`); added support for dynamic visibility via `@variables`.
- **Enhanced Date Picking**: Native `RELDATEPICKER` (hybrid text + calendar) support.
- **Markdown Tables**: Full support for GFM-style tables in `TEXT` visuals via `marked.js` integration.

**Data, Lineage & Orchestration**
- **Shared Datasets**: Implemented a global dataset registry allowing reports to consume cached, shared data with automated background refreshes and access control.
- **OpenLineage Integration**: Support for exporting data lineage in OpenLineage-compliant JSON format.
- **Lineage 2.0 Engine**: 
    - **Standard Tag Library**: Defined 20 core lineage tags (`@pii`, `@sensitive`, etc.) with `@pii: true-wins` inheritance logic.
    - **Transformation Tracking**: Automated recording of transformation types (`Cast`, `Aggregation`, etc.) across the pipeline.
    - **Visualization**: Enhanced Mermaid-based lineage graphs with distinct shapes for Reports and Datasets.
- **Data Lake Connectors**: Native support for **Snowflake** and **BigQuery**.
- **Batch Separator**: Added `GO` keyword support for separating execution batches.
- **Improved Loops**: `FOR` loops now support implicit start values with `FOR @i TO 10`.
- **QUALIFY Clause**: Added T-SQL/Snowflake-style `QUALIFY` clause for filtering results based on window function values.
- **Window FILTER**: Support for the `FILTER (WHERE ...)` clause inside aggregate window functions.
- **@@FETCH_STATUS**: Added support for checking cursor/foreach fetch status.

**Security & Governance**
- **JWT Secret Generation**: New `GENERATE JWT_SECRET` command for securing report portal communications.
- **Proactive Guardrails**: Linter now warns on high-risk operations and blocks sensitive directory access more aggressively.
- **Decompression**: Added `DECOMPRESS FILE` and `DECOMPRESS DIRECTORY` statements to the specialized operations library.
- **PGP Engine Hardening**: Improved `PGP_KEY_PAIR` generation and validation logic.

**IDE, Tooling & UX**
- **Terminal IDE (TUI) 2.0**: Massive overhaul of the TUI with scrolling, smart copy, message panel optimization, and specialized visual rendering.
- **Unified IntelliSense**: 
    - New dot-aware suggestion engine with priority-based ranking and member-access discovery.
    - LSP support for `@`-prefix tag completions and documentation hovers.
    - Finalized purge of unstable semantic features for improved stability.
- **VS Code Preview**: Support for new chart types (Bubble, Radar, Candlestick, Map) and improved sidebar variable discovery.
- **Report SQL Audit**: Comprehensive rewrite of `Report_SQL_Guide.md` and inline help files to match current production state.
- **Deployment Packaging**: Integrated Windows MSI/ZIP, Linux `.deb`/ZIP, macOS DMG/ZIP, and platform-targeted VSIX generation into the release pipeline.

### Fixed
- **Multi-Select Regression**: Fixed a duplication bug where legacy dropdown logic was overwriting the new checkbox-list implementation.
- **Markdown Rendering**: Resolved issues where Markdown tables were displayed as raw text due to library interface mismatches.
- **IntelliSense Regressions**: Fixed missing connector option suggestions and asterisk expansion failures.
- **Portal State Bugs**: Resolved "white screen" and state synchronization issues in the report portal.
- **Slicer Logic**: Fixed null-reference errors in `renderSlicer` when actions were undefined.
- **Cross-Filesystem Paths**: Fixed portal publish flow failures when handling paths across different drives.
- **Gauge Rendering**: Resolved template string errors and implemented auto-formatting for decimal values.
- **Notebook Reliability**: Fixed "REPL process exited unexpectedly" and communication deadlocks by implementing atomic process lifecycle management and heartbeat checks.
- **Protocol Standardization**: Migrated REPL communication to strict PascalCase JSON with mandatory CRLF endings for Windows pipe stability.

### Changed
- **Sample Reorganization**: Expanded the curated `samples/` library and redirected generated sample outputs under `samples/output/` patterns for repository cleanliness.
- **Visibility Syntax**: Standardized report visibility on the unified `VISIBLE` property.
- **Directory Connections**: Statements like `COPY DIRECTORY` and `FILE_LIST` now natively accept `DIRECTORY` connection aliases as path arguments.

## [Unofficial 0.6.0] — 2026-05-11

### Added

- **Hierarchical Drill-Down and Drill-Through:** Implemented `DRILL_IN` and `DRILL_DOWN` (supporting multi-key drill parameters) for interactive, in-place dashboard exploration.
- **Power BI-style Cross-Visual Highlights:** Added cross-visual highlight filtering with dual-direction updates and dimming/ghosting effects for chart visuals (Line, Scatter, Pie, Donut).
- **Shared Dataset Management:** Built dataset explorer features including persistence, cross-report consumption, access control, LS dataset awareness, and portal-triggered refreshes with async execution.
- **Advanced Parameter & Execution Controls:** Added textbox, numberbox, checkbox scalar inputs, and deferred execution support (RUN button) with staged parameter batching.
- **New Visual Enhancements:** Added collapsible containers, standard `VISIBLE = ON|OFF` syntax (replacing legacy `HIDDEN`), and support for custom GeoJSON maps (`MAP_FILE`) with build-time validation.
- **Interactive Tooling:** Added `serve` command and dynamic `ReportPlayer` lifecycle management for live report previews in-browser.
- **OpenLineage Integration:** Added OpenLineage export support and database catalog metadata imports.

### Changed

- **Sample Reorganization:** Cleaned up and renamed all sample scripts, redirecting outputs to standard `samples/output/` patterns.

### Fixed

- **Portal Reactivity:** Stabilized slicer reactivity, multiselect visual components, and cross-filesystem path handling during portal publishing.

## [Unofficial 0.5.0] — 2026-05-04

### Added

- **Report Portal Subsystem (Phases 1–6):** Introduced the `ETL-SQL.Portal` web application. Features include JWT authentication, role-based access control (RBAC), folder structure organization, report publishing, execution/snapshot tracking, and web-based ECharts/Markdown rendering.
- **Automated Report Subscriptions:** Shipped report subscriptions allowing scheduled report exports via `EXPORT REPORT` sent as Link or Markdown emails, complete with SMTP connection management.
- **Portal Observability & Administration:** Added a `/health` endpoint with JSON diagnostics of database and orchestrator status, audit logs CSV exports, and administrative endpoints.
- **Portal Security Hardening:** Implemented JWT secret validation on startup via hosted service, a path traversal guard, and HSTS security configurations.
- **Apache Arrow Spill Format & Decryption:** Integrated Apache Arrow IPC spill format for high-speed serialized temp table caching, and implemented client-side credential auto-decryption.
- **Unified IntelliSense Engine:** Built a priority-based suggestion ranking, dot-notation autocomplete prefix filtering, dynamic option discovery, and member-access resolution.
- **Data Lake Connectors:** Native support for **Snowflake** and **BigQuery** databases.
- **Security & Encryption:** Added `GENERATE JWT_SECRET` for secure Report Portal communications.
- **Language Syntax Additions:** Implemented `QUALIFY` clause filtering, window function `FILTER (WHERE ...)` support, cursor status checks (`@@FETCH_STATUS`), and `FOR` loop syntax support for implicit start values.
- **TUI IDE Completion:** Overhauled TUI console with path completion, Smart Copy, screen stability, Compare Mode, SHOW commands, and a two-line status bar.
- **Installer & Packaging Release Pipelines:** Integrated MSI, Linux `.deb`, and macOS DMG installer packages with install bootstrap configurations.

### Changed

- **Security Auditing:** Standardized security overrides by migrating legacy comments to formal `SET ALLOW_... ON/OFF` statements.

### Fixed

- **TUI & Telemetry bugs:** Resolved rendering artifacts, status bar layout errors, and stabilized TUI telemetry.
- **LSP Cleanup:** Purged experimental unstable features (Quick Fixes, Smart Rename) for stability.

## [Unofficial 0.4.0] — 2026-04-20

### Added

- **Report-SQL Scripting and `CREATE VISUAL` Support (Phases 9A–9D):** Introduced native support for Report-SQL scripts (`.rptsql`) with `CREATE VISUAL`, `CREATE PAGE`, and `CREATE DATASET` statements. Added full grammar for visual types (BAR, LINE, PIE, SCATTER, TABLE, CARD, SLICER), axes, column mappings, and page slot layout definitions.
- **ReportBuilder Library and CLI Tooling:** Created `ETL-SQL.ReportBuilder` for Chart.js rendering, GFM markdown generation, and snapshot serialization. Shipped the report builder command-line utility with build, refresh, and serve commands.
- **VS Code Extension Preview Integration:** Added a WebviewPanel to the VS Code extension for live report previews, displaying rendered Chart.js charts, tables, cards, and interactive slicers.
- **ReportPlayer Web Dashboard:** Shipped a Kestrel-hosted local dashboard server (`ReportPlayer`) supporting live parameter injection, interactive updates, and auto-refresh endpoints.
- **Orchestration & Scale Hardening:** Implemented job retry logic with exponential backoff and session persistence in the Orchestrator, alongside `#temp` table spill-to-disk and result capping logic.
- **Hyper-scale Window Spilling:** Added deep-spilling mechanism for window query execution to partition results under high-volume workloads.
- **ANSI SQL Functions & Statistical Aggregates:** Implemented standard ANSI string functions (`SUBSTRING`, `POSITION`, `OVERLAY`, `TRIM`, `EXTRACT`), date arithmetic enhancements, and statistical aggregate calculations.
- **Script Assertions:** Added the `ASSERT` statement to natively validate data qualities and script outcomes.
- **JSON & XML Security Hardening:** Replaced bare catch blocks with explicit system exception filters and added security sandbox protections for remote file transfers.
- **LSP & UI Enhancements:** Modernized results panel, TUI performance dashboard, and stabilized telemetry pipelines.
- **PIVOT & UNPIVOT Validation:** Added linter validation for PIVOT columns, quarter-based `DATEPART` support, and query metadata derivations.

### Fixed

- **SMTP Attachment Leak:** Fixed a handle leak for SMTP attachments.
- **3VL Null Handling:** Implemented three-valued logic (3VL) null propagation and fixed substring start index boundary behaviors.

## [Unofficial 0.3.0] — 2026-04-06

### Added

- **VS Code Extension v0.1 Alpha:** Integrated LSP parser with formatting, lineage hover, and smart CLI execution.
- **Security & Encryption Utilities:** Added SSH key pairing (`GENERATE SSH_KEY_PAIR`), connection altering (`ALTER CONNECTION`), and file encryption/decryption (`ENCRYPT FILE`, `DECRYPT FILE`).
- **Serilog Logging Infrastructure:** Integrated Serilog for application-wide logging and consolidated logs to the `logs/` directory.
- **Join Optimization:** Implemented `CompoundKey` to optimize hash joins and handle mixed-type comparisons (string/numeric/date) across diverse sources.
- **Bulk Insert Lineage:** Added explicit column mapping support and column-level lineage tracking.
- **SQL Pushdown:** Enabled SQL pushdown execution and support for standalone `EXECUTE INTO #temp`.
- **Syntax Enhancements:** Supported `LIKE ESCAPE` and grouping sets (`ROLLUP` / `CUBE`).

### Changed

- **Syntax Standardization:** Migrated `ON FILE` to `ON FLATFILE` for file connections.

### Fixed

- **Thread Safety:** Eliminated deadlocks and silent exception swallowing under concurrent execution contexts.

## [Unofficial 0.2.0] — 2026-03-23

### Added

- **Core Query Dialect & Standard Library:** Support for `DISTINCT`, `TOP`, `LIMIT`, `MERGE`, `OFFSET`, `NTILE`, `STRING_AGG`, and transactional statements (`COMMIT`, `ROLLBACK`, `THROW`).
- **Database Connectors:** Added initial support for MSSQL, Postgres, and Oracle database engines.
- **File Connectors:** Read/write capabilities for XML and JSON files.
- **Temp Tables & Indexes:** Support for `#temp` tables with query plan indexes (`CREATE INDEX`) and query plan tracing via `EXPLAIN`.
- **Control Flow & Parallel Execution:** Parallel execution pipelines (`PARALLEL`), cross-script execution (`RUN SCRIPT`), and directory synchronization tasks.
- **Notifications & Transfer Connectors:** Added `SEND EMAIL` and file transfer connectors (SFTP/SSH, FTP, Azure Blob).
- **Linter & UI Foundations:** Added a command-line script editor, local test harness (`--test`), and baseline security linter.

## [Unofficial 0.1.0] — 2026-03-13

### Added

- **Proof of Concept Completed:** Successfully loaded flat files (CSV) and joined them into in-memory `#temp` tables.
- **Abstract Syntax Tree (AST) Parser:** Implemented the initial AST parser to parse SQL statements and evaluate expression trees.
- **Core SQL Execution Engine:** Developed the core engine to execute queries, process DML scripts, and return formatted results.
- **Terminal IDE (TUI) Foundations:** Added a basic console editor interface to write scripts and display execution output.
- **Git Repository Initialized:** Initialized the git repository and established the project structure.
- **Development Kickoff:** Work began on March 6, 2026, to design and prototype the initial engine proof of concept.
