# ETL-SQL™

<p align="center">
  <img src="docs/assets/logo.png" alt="ETL-SQL Logo" width="160" />
</p>

**You already know SQL. Do more with it.**

ETL-SQL is a script-first, SQL-first language for building data workflows and reports.

Designed for SQL developers, data engineers, and BI developers, ETL-SQL extends what you can accomplish using the SQL you already know.

Connect to different data sources, combine and transform data, define quality rules, capture lineage, and deliver results through readable, version-controlled scripts.

Powered by the **Octocolee™** orchestration engine, ETL-SQL brings these capabilities together across files, databases, and other connected systems.

## Why ETL-SQL?

You know how to write the join. The orders are in a database, and the customer-to-region mapping arrives as a CSV. Before you can use SQL, you may find yourself loading a staging table into a warehouse or recoding the join in another tool. ETL-SQL lets you keep the logic in a plain-text script you can review in Git, and persist data when the workflow calls for it.

### Join a CSV to database rows

This example assumes an existing SQLite `orders.db` with an `orders` table and a `customer_regions.csv` file with `customer_id` and `region` columns.

```sql
CREATE CONNECTION sales AS SQLITE(DATABASE = 'orders.db');
CREATE CONNECTION regions AS FLATFILE(PATH = 'customer_regions.csv', HEADER = ON);

SELECT o.customer_id, r.region, o.total
FROM sales.orders AS o
LEFT JOIN regions.FILE AS r ON o.customer_id = r.customer_id
ORDER BY o.customer_id;
```

The database and CSV supply rows through separate connectors, and Octocolee runs the join. The CSV stays out of the database, and unmatched orders stay visible with a `NULL` region. For named intermediate results you can inspect or reuse, see the [explicit staging alternative](docs/cookbooks/etl/sqlite-csv-staging.md). Eligible source operations can be pushed to a database connector. An `EXECUTE sales BEGIN … END` block runs native SQL on the named database. See [engine and database execution contexts](docs/guides/onboarding/getting-started.md#dialect-awareness).

### Keep the rules with the data logic

Put expected values and ownership beside the query with [`EXPECT` rules and metadata tags](docs/guides/data-quality/README.md). Inspect the lineage captured during execution. Use [secret references and operation previews](SECURITY.md) where applicable. When the result belongs in a report, [Report-SQL](docs/guides/feature-guides/report-sql.md) lets you use the same preparation and validation approach with report-specific visuals, filters, and pages.

### Human-friendly by design. AI-friendly by design.

**You already know SQL. Discover the rest as you work.** Run [`HELP`](docs/reference/statements/session-control/help.md) from any script or terminal, hover over keywords, functions, or variables in supported editors, and type `$` [Money Commands](docs/reference/snippets/README.md) (such as `$csv` or `$bar`) to scaffold runnable templates from the same embedded reference corpus.

Write, run, and validate ETL-SQL scripts with the CLI or editor. If you use an AI agent, it works with the same version-controlled source and language rules you do. It can draft a [`PIVOT`](docs/reference/statements/query-syntax/pivot.md), help with a [JSON or XML query](docs/reference/functions/json-xml/README.md), or scaffold a workflow from a reviewed specification. It can also help write tests and diagnose failures. You supply the requirements and data context, review the code, and verify the results.

See [GOALS.md](GOALS.md) for the product philosophy and [Core Capabilities](#core-capabilities) for details on the language, tools, and specification workflow.

## Quick Start

**First run in VS Code.** Install [ETL-SQL Tools](https://marketplace.visualstudio.com/items?itemName=Octocolee.etl-sql-vscode) from Octocolee and follow the [5-Minute Quickstart](docs/guides/onboarding/QUICKSTART.md). Press **F5** on its first script to see order counts and totals by region. The built-in `MOCKDB()` source needs no database server or credentials.

**From the terminal.** Install the CLI from [GitHub Releases](https://github.com/etl-sql/ETL-SQL/releases). In a writable location, choose a new folder name and run the following commands.

```sh
etl-sql doctor
etl-sql init first-project
cd first-project
etl-sql run hello.etlsql
```

Expect five sample users. The [5-Minute Quickstart](docs/guides/onboarding/QUICKSTART.md) shows how to validate orders and preview a dashboard. Source-build instructions are below.

**Next, use real connectors.** The [end-to-end lineage recipe](docs/cookbooks/etl/end-to-end-lineage.md) uses a sample CSV and local SQLite. Its two scripts show how a load records provenance and how a separate report traces its data back to the file.

---

## Academy

In [Academy 001](samples/11_Academy/001_Cross_Source_Join/), run a CSV join in VS Code or the CLI using built-in sample data, then try the explicit staging alternative.

## See It In Action

### VS Code Extension: Getting Started

![Getting started in VS Code](docs/assets/vscode-getting-started.gif)

*Open a new ETL-SQL script, write a query and run it*

### VS Code Snippets

![Dollar-sign snippets in VS Code](docs/assets/vscode-money-snippets.gif)

*Type `$` for snippets that scaffold common ETL-SQL patterns*

### Report-SQL Dashboards in VS Code

![Report-SQL dashboards in VS Code](docs/assets/vscode-reporting.gif)

*Interactive charts · drill-down navigation · live parameter slicers · multi-page navigation · PDF export*

### Terminal IDE

![Getting started in the terminal IDE](docs/assets/tui-getting-started.gif)

*Syntax highlighting · autocomplete · live results grid · compare mode · profiling dashboard*

---

## Build From Source

### Prerequisites

- [.NET 10.0 SDK](https://dotnet.microsoft.com/download)
- [Node.js 26](https://nodejs.org/) — compiles and syncs the browser assets the .NET build verifies

### Build the CLI and tools

```bash
git clone https://github.com/etl-sql/ETL-SQL.git
cd ETL-SQL
npm ci --prefix scripts/typecheck
node scripts/sync-assets.js
dotnet build ETL-SQL.slnx
```

Re-run `node scripts/sync-assets.js` after pulling changes to browser sources. The build fails with the preparation command if assets are missing or stale.

### Run a Script

```bash
dotnet run --project src/ETL-SQL.App -- run MyScript.etlsql
```

### Open the Terminal IDE

```bash
dotnet run --project src/ETL-SQL.App -- ui edit MyScript.etlsql
```

### Serve a Report Dashboard

```bash
etl-sql-report serve my_report.rptsql
```

### Build Static Report Outputs

```bash
etl-sql-report build my_report.rptsql --format pdf
etl-sql-report build my_report.rptsql --format md
```

---

## ETL Example

A vendor drops a customer CSV every night. This script tags the columns as it reads them, validates every row, quarantines the bad ones, gates the run on quality metrics, loads SQL Server, exports lineage, and emails a summary.

```sql
CREATE CONNECTION vendor_feed AS FLATFILE(
    PATH = 'C:\Feeds\customers.csv',
    HEADER = ON,
    NULL_AS = 'EMPTY'
);

-- Durable home for rejected rows, kept for steward review
CREATE CONNECTION customer_quarantine AS FLATFILE(
    PATH = 'C:\Feeds\quarantine\customers_rejected.csv',
    HEADER = ON
);

CREATE CONNECTION dw AS MSSQL(
    SERVER = 'dw.internal',
    DATABASE = 'Sales',
    TRUSTED_CONNECTION = TRUE
);

CREATE CONNECTION mailer AS SMTP(
    HOST = 'smtp.company.com',
    PORT = 587,
    USERNAME = 'etl-service',
    PASSWORD = 'SECRET:smtp_password',
    USE_SSL = TRUE
);

SET LINEAGE_NAMESPACE = 'sales-customer-feed';

-- Extract, tag, and validate in one pass. The label is the replay entry point.
load_customers:
SELECT
    TRY_CAST(CustomerId AS INT) AS CustomerId
        EXPECT NOT NULL ON FAILURE THROW
        EXPECT UNIQUE   ON FAILURE QUARANTINE
        /* @d: 'Vendor customer key.'; @owner: 'Sales Data Team'; */
    ,LOWER(TRIM(Email)) AS Email
        EXPECT MATCHES '^[^@]+@[^@]+\.[^@]+$' ON FAILURE QUARANTINE
        /* @pii: true; @classification: 'Confidential'; */
    ,Region
        EXPECT IN ('NA', 'EMEA', 'APAC') ON FAILURE QUARANTINE
        /* @domain: 'Sales'; */
    ,TRY_CAST(UpdatedAt AS DATETIME) AS UpdatedAt
        EXPECT NOT NULL ON FAILURE WARN
INTO #customers
FROM vendor_feed.FILE
    ON FAILURE QUARANTINE TO customer_quarantine
    ON FAILURE WARN
    ON FAILURE THROW
;

-- Run-level gate: stop before touching the warehouse if the feed looks wrong
ASSERT JOB customer_feed (
    ROW_COUNT > 0,
    QUARANTINE_PERCENT < 0.02
)
ON FAILURE THROW;

INSERT INTO dw.dbo.Customers (CustomerId, Email, Region, UpdatedAt)
SELECT CustomerId, Email, Region, UpdatedAt FROM #customers;

-- @pii and @classification followed Email into dw.dbo.Customers
EXPORT LINEAGE FOR dw.dbo.Customers AS OPENLINEAGE TO 'C:\Exports\lineage\customers.openlineage.jsonl';
EXPORT LINEAGE FOR dw.dbo.Customers AS MARKDOWN    TO 'C:\Exports\lineage\customers.md';

SEND EMAIL
    TO      'data-team@company.com'
    FROM    'etl@company.com'
    SUBJECT 'Customer feed loaded'
    BODY    ('Loaded ' + CAST((SELECT COUNT(*) FROM #customers) AS STRING) + ' customers.')
    AT      mailer;
```

Run it with a counts-only quality report:

```bash
etl-sql run customer_feed.etlsql --quality-summary
```

```text
Data Quality Summary
Status: COMPLETED
Rows: processed=1000, validated=1000, warned=4, quarantined=8
Rule failures: 12
- Email | QUARANTINE | MATCHES '^[^@]+@[^@]+\.[^@]+$' | 5
- Region | QUARANTINE | IN ('NA', 'EMEA', 'APAC') | 3
- UpdatedAt | WARN | NOT NULL | 4
```

What each piece does:

- **`/* @tag: value; */`** — governance metadata on the column. Tags like `@pii` inherit through every downstream table, so the warehouse column is flagged without retagging it.
- **`EXPECT … ON FAILURE …`** — row rules are grammar, not comments, so no formatter can strip them. `THROW` stops the run, `QUARANTINE` diverts the row with `__dq_*` diagnostics, `WARN` lets it through and reports it.
- **`ASSERT JOB`** — fails the run on the load's own metrics. Add `ROW_COUNT WITHIN 0.2 OF HISTORICAL` once the job has run history.
- **`EXPORT LINEAGE`** — OpenLineage JSONL for Marquez, DataHub, or OpenMetadata, plus a Markdown/Mermaid diagram for review.

Quarantined rows keep the original source values plus `__dq_rule`, `__dq_reason`, and `__dq_status`, so a steward can see the cause and not just the symptom. For the fix-and-replay loop (`REPLAY QUARANTINE`) and the Portal steward queue, see [Quarantine and Remediation](docs/guides/data-quality/quarantine-and-remediation.md).

### Ask the Engine What It Knows

Tags, rules, and lineage are queryable in the same session:

```sql
-- Where is personal data now?
SELECT target_table, target_column, tag_name, tag_value
FROM eng.tags
WHERE tag_name = 'pii' AND tag_value = 'true';

-- Where did each warehouse column come from?
SELECT target_column, source_tables, source_columns, transformation_kind, functions_applied
FROM eng.lineage
WHERE target_table = 'dw.dbo.Customers';

-- Which rules protect which columns?
SELECT * FROM eng.data_quality_rules;
```

---

## Report-SQL Example

Report-SQL extends ETL-SQL with dashboard primitives. Data prep stays in SQL; visuals, filters, pages, and layouts are declared in the same `.rptsql` file.

```sql
SET REPORT TITLE       = 'Sales Dashboard';
SET REPORT DESCRIPTION = 'Regional revenue by quarter';

CREATE CONNECTION prod AS MSSQL(
    SERVER = 'prod',
    DATABASE = 'Sales',
    TRUSTED_CONNECTION = TRUE
);

SELECT Region, Quarter, SUM(Revenue) AS Revenue
INTO #revenue
FROM prod.dbo.Orders
GROUP BY Region, Quarter;

SELECT DISTINCT Region AS Value
INTO #regions
FROM #revenue
ORDER BY Value;

DECLARE @region VARCHAR INPUT = 'All';

CREATE VISUAL RegionSlicer AS SLICER (
    SOURCE   = #regions,
    MAPPINGS (VALUE = Value),
    DEFAULT  = 'All',
    ACTIONS  (ON_CHANGE = SET_PARAMETER(@region, Value))
);

CREATE VISUAL TotalKpi AS CARD (
    SOURCE   = (
        SELECT SUM(Revenue) AS Value, 'Total Revenue' AS Label
        FROM #revenue
        WHERE (@region = 'All' OR Region = @region)
    ),
    MAPPINGS (VALUE = Value, LABEL = Label),
    OPTIONS  (FORMAT = 'C0')
);

CREATE VISUAL RevChart AS BAR (
    SOURCE   = (
        SELECT Quarter, Region, Revenue
        FROM #revenue
        WHERE (@region = 'All' OR Region = @region)
    ),
    MAPPINGS (X = Quarter, Y = Revenue, SERIES = Region),
    STYLE    (HEIGHT = '380px')
);

CREATE PAGE Sales AS DASHBOARD (
    TITLE     = 'Sales',
    STRUCTURE = 'A B / C C',
    MAP ('A' = RegionSlicer, 'B' = TotalKpi, 'C' = RevChart)
);
```

Serve it live:

```bash
etl-sql-report serve sales_dashboard.rptsql
```

Or build static outputs:

```bash
etl-sql-report build sales_dashboard.rptsql --format md
etl-sql-report build sales_dashboard.rptsql --format pdf
etl-sql-report build sales_dashboard.rptsql --format json
```

The managed Grammar of Graphics engine (`PlotPlan`) renders supported charts directly to native SVG and terminal grids. Report PDF export has separate [rendering modes](docs/reference/visuals-reporting/report-cli.md), including an optional installed browser. For multi-layer marks and custom scales beyond standard chart shapes, see [From Named Visuals to Custom Charts](docs/guides/reporting/custom-chart-learning-path.md).

---

## Core Capabilities

### Data Movement & Transformation

- Connect to relational databases, cloud warehouses, files and object storage, NoSQL systems, message brokers, and services. Read, write, and operation support varies by connector. See the [connector reference](docs/reference/connectors/README.md).
- Stage rows in engine-managed `#temp` tables for cross-source joins, validation, filtering, enrichment, lineage, and reporting.
- Validate data at three levels: structure (`EXPECT SCHEMA`), rows (`EXPECT` column rules with `ON FAILURE QUARANTINE | WARN | THROW`), and the run (`ASSERT JOB` with historical baselines).
- Reprocess eligible quarantined rows with `REPLAY QUARANTINE`. See the [quarantine and remediation guide](docs/guides/data-quality/quarantine-and-remediation.md) for its scope.
- Manage atomic incremental watermarks across scheduled executions (`GET_JOB_STATE` / `SET_JOB_STATE`).
- Use `FUZZY JOIN` and similarity functions for record matching. Use engine-side relative dates such as `D-7` and `M-1` in date parameters.
- Register and run external tools with [`CREATE TOOL`](docs/reference/statements/ddl/create-tool.md) and [`EXECUTE TOOL`](docs/reference/statements/dml/execute-tool.md). Tool type and deployment policy determine the available isolation controls. Use `EXPECT SCHEMA` to validate tabular output where applicable.
- Use procedural control flow: variables, `IF`, `WHILE`, `FOR`, `FOREACH`, `TRY...CATCH`, transactions, and `PARALLEL`.
- Push compatible joins and filters to database connectors while keeping cross-source operations engine-side.

### Performance & Scale

- Stream large datasets through supported execution paths with bounded display results.
- Spill sort, join, aggregate, and window workloads to disk when thresholds are exceeded.
- Cache repeated scalar subqueries within a session.
- Profile statements with `eng.profile`, `EXPLAIN`, `EXPLAIN ANALYZE`, and `--explain`.
- Inspect runtime metrics, spill totals, and memory pressure with system variables and `SHOW PROFILE`.

### Security & Governance

- Resolve file paths through the engine security boundary.
- Block script mutation of `.etlsql`, `.rptsql`, `.sql`, and other protected source files.
- Encrypt credentials with `ENC:` values.
- Use [`SET WHAT_IF ON`](docs/reference/set-commands/set-what-if.md) to preview supported side effects. Ordinary `SELECT` statements still run.
- Tag columns inline (`@pii`, `@phi`, `@classification`, `@owner`, `@freshness`, …). The lineage tracker carries tags through supported transformations.
- Query tags and provenance with `eng.tags`, `eng.lineage`, and `eng.missing_tags`. Use `EXPORT LINEAGE` for OpenLineage JSONL or Markdown with Mermaid.

### Reporting & Portal

- Build live dashboards from `.rptsql` scripts using `CREATE VISUAL`, `CREATE PAGE`, `CREATE CONTAINER`, `CREATE NAVIGATION`, and shared datasets.
- Native Grammar of Graphics engine (`PlotPlan`): composite visual authoring via `CREATE VISUAL ... AS CUSTOM` with mark layers (`RECT`, `LINE`, `POINT`, `AREA`, `BAR`, `RULE`, `TEXT`), named scales, Cartesian/polar/transposed coordinate systems, and facets.
- Render supported charts to native SVG and terminal output through the managed rendering path.
- Render charts, tables, cards, text, filters, inputs, choropleth maps, Sankey, Sunburst, Network, Matrix, Gantt, and other visual types.
- Use slicers, cascading filters, multi-select dropdowns, date pickers, sliders, search boxes, drill-downs, saved views, alerts, subscriptions, and portal administration commands.
- Export report outputs as Markdown, JSON manifests, native SVG vector graphics, PDF documents, and multi-page paginated print reports.

Each image below is a report recipe exactly as written; paste the recipe into a `.rptsql` file to get the same page.

| | |
| :---: | :---: |
| [![Choropleth map of revenue by US state](docs/assets/gallery/choropleth-map.png)](docs/cookbooks/report/choropleth-map-charts.md)<br>[Choropleth map](docs/cookbooks/report/choropleth-map-charts.md) | [![Sankey flow from acquisition channel to plan](docs/assets/gallery/sankey-flow.png)](docs/cookbooks/report/alluvial-flow-composition.md)<br>[Sankey flow](docs/cookbooks/report/alluvial-flow-composition.md) |
| [![Cash-flow waterfall beside a sales funnel and a gauge](docs/assets/gallery/waterfall-funnel-gauge.png)](docs/cookbooks/report/waterfall-funnel-gauge.md)<br>[Waterfall, funnel and gauge](docs/cookbooks/report/waterfall-funnel-gauge.md) | [![Monthly revenue with a forecast band, target and average lines](docs/assets/gallery/sales-forecast.png)](docs/cookbooks/report/sales-trend-with-forecasting.md)<br>[Trend with forecast](docs/cookbooks/report/sales-trend-with-forecasting.md) |

Regenerate the images with `node scripts/update-readme-gallery.mjs <playwright-package>` after a visual or theme change.

### Developer Experience

- Run scripts headlessly from the CLI.
- Use the terminal IDE for syntax highlighting, autocomplete, live result grids, compare mode, and profiling.
- Use the VS Code extension for LSP diagnostics, hover docs, schema autocomplete, REPL execution, report preview, and `.etlnb` notebooks.
- Use `LINT`, `EXPLAIN`, `EXPLAIN ANALYZE`, `SHOW PROFILE`, `SHOW CONNECTIONS`, and `SHOW VERSION` to inspect scripts and sessions.
- Use labels, `--session`, and `--resume` for checkpointed workflows. Use [`USE DOCKER`](docs/reference/statements/use-docker.md) and `CLOSE DOCKER` to manage disposable services in approved development and test environments.
- **Specification-driven development with AI assistance.** *Let AI write the checks. You write the query.* Prepare a [reviewed JSON specification](docs/spec-import/spec-driven-development.md) by hand or with an AI draft, then use `gen-script` to validate it and generate schema checks, casts, tags, and data quality rules. You complete the extraction query and test the workflow. PDF trimming is best-effort, and the optional VS Code action sends supported text specs to the selected chat provider.

---

## Tools

| Tool | Purpose |
| :--- | :--- |
| `ETL-SQL.exe` | Headless script executor for pipelines, CI/CD, cron, and server deployments. |
| `ETL-SQL-TUI.exe` | Interactive terminal IDE with editor, results, messages, autocomplete, and profiling. |
| `ETL-SQL-REPORT.exe` | Report-SQL CLI for `build`, `refresh`, and `serve`. |
| `etl-sql doctor` | Install validation: checks runtime, config, encryption, engine smoke, and asset health. Use `--profile full` for extended checks, `--strict` for CI exit codes, `--json` for machine-readable output. |
| `etl-sql gen-script` | Compiles a reviewed JSON specification contract into an ETL-SQL starter script with schema checks, casts, lineage tags, validation summaries, and optional quarantine handling. |
| `etl-sql extract-spec` | Performs best-effort trimming of a vendor PDF to another PDF. Use it to prepare likely schema and dictionary pages for review. |
| VS Code extension | Language server, REPL panel, notebook support, schema sidebar, and report preview. |
| Portal | Multi-report hosting, publishing, permissions, subscriptions, alerts, saved views, and usage metrics. |
| Orchestrator service | Job scheduling, execution history, and always-on automation. |

---

## Documentation

### Start Here

| Document | Description |
| :--- | :--- |
| [ETL-SQL Goals](GOALS.md) | Core product vision, language goals, and engineering principles. |
| [Documentation Home](docs/README.md) | Main documentation map for guides, reference, cookbooks, architecture, and releases. |
| [5-Minute Quickstart](docs/guides/onboarding/QUICKSTART.md) | First pipeline, quality check, and dashboard with built-in `MOCKDB()` data. |
| [Getting Started](docs/guides/onboarding/getting-started.md) | Pipeline mental model, connections, variables, control flow, and debugging. |
| [Report-SQL & Dashboards](docs/guides/reporting/README.md) | Focused guides: authoring dashboards, parameters, cascading slicers, RLS, and themes. |
| [Data Quality & Governance](docs/guides/data-quality/README.md) | Value rules (`EXPECT`), quarantine remediation, cross-table checks, and impact analysis. |
| [ETL Pipelines & Orchestration](docs/guides/pipelines/README.md) | Staged vs. streaming ingestion, modular scripts, parallel runs, DAGs, and unit testing. |
| [Pattern Cookbook](docs/cookbooks/etl/README.md) | Self-contained ETL recipes for common production workflows. |
| [Sample Guide](docs/guides/patterns/sample-guide.md) | Inventory of 160+ sample scripts in the `samples/` folder. |

### Reference

| Document | Description |
| :--- | :--- |
| [Syntax Index](docs/syntax-index.md) | Searchable map of commands, functions, options, visual types, and syntax forms. |
| [Task Index](docs/task-index.md) | Goal-oriented "How do I..." locator for common pipeline, quality, and reporting tasks. |
| [Statement Reference](docs/reference/statements/README.md) | Focused pages for DDL, DML, query syntax, control flow, and session commands. |
| [Standard Library](docs/reference/functions/README.md) | Built-in functions: string, date, math, regex, window, JSON/XML, and more. |
| [Data Connectors](docs/reference/connectors/README.md) | Connector types, options, authentication patterns, and examples. |
| [File Operations](docs/reference/file-operations/README.md) | File operations, email, transfer, SSH/PGP keys, Docker, and advanced file ops. |
| [Performance](docs/reference/performance/performance.md) | Spill thresholds, memory model, tuning guidance, and scale certification references. |
| [Specification-driven development with AI assistance](docs/spec-import/spec-driven-development.md) | Structured specifications, optional AI drafting, local validation and script generation. |

### Engineering

| Document | Description |
| :--- | :--- |
| [Engine Architecture](docs/architecture/engine.md) | Parser, AST, evaluator internals, dispatch, linting, and execution model. |
| [Reporting Architecture](docs/architecture/reporting.md) | Report runtime, manifest builder, renderer, exports, and parameter binding. |
| [Connector Architecture](docs/architecture/connectors.md) | Connector interfaces, lifecycle, pushdown, and security boundaries. |
| [Lineage Architecture](docs/architecture/lineage.md) | Lineage capture, history queries, export formats, and orchestration integration. |
| [VS Code Extension](docs/architecture/vs-code-extension.md) | LSP, REPL channels, notebook controller, results panel, and report preview. |
| [Contributor Testing Guides](docs/guides/testing/README.md) | Test lanes (`test-lane.ps1`), golden scenarios, and enterprise security certification. |
| [Connector Certification Matrix](docs/architecture/standards/connector-certification-matrix.md) | Connector test classes, certification tiers, and release gate coverage. |
| [Release Workflows](docs/architecture/roadmaps/release-workflows.md) | Local-first release validation and packaging workflow. |
| [Security Policy](SECURITY.md) | Zero-trust sandbox, cryptographic architecture, and audit policy. |
| [AI Agent Manual](AGENTS.md) | Mandatory instruction set for AI-assisted development in this repo. |

---

## Testing & Quality

![Development target v0.24.0](https://img.shields.io/badge/ETL--SQL-v0.24.0-blue?style=for-the-badge&logo=dotnet)
![Language](https://img.shields.io/badge/Language-C%23-green?style=for-the-badge)
![Platform](https://img.shields.io/badge/Platform-Windows%20|%20Linux%20|%20macOS-lightgrey?style=for-the-badge)
[![Build Status](https://github.com/etl-sql/ETL-SQL/actions/workflows/ci.yml/badge.svg)](https://github.com/etl-sql/ETL-SQL/actions/workflows/ci.yml)

ETL-SQL moves and transforms real data, so we have tried to test as much of it as we reasonably can. No software is bug-free — but a great deal of effort goes into validating behavior, and the suite grows with every change:

- **Automated unit and integration tests** (xUnit) spanning the parser, evaluator, expression and type system, connectors, security guardrails, native reporting engine, language server, and Portal.
- **SQL-correctness checks** using SQLite's [`sqllogictest`](https://www.sqlite.org/sqllogictest/) corpus. The excluded index-optimization cases rely on physical-table indexing. ETL-SQL supports indexes on engine-managed `#temp` tables.
- **VS Code extension and UI tests** (Vitest), plus separate Node-based smoke checks for report designer and Portal components.
- **Layered connector integration coverage** using disposable containers where practical (including MSSQL, Postgres, MySQL, Oracle, SFTP, Kafka, MongoDB, Neo4j, S3/MinIO, Azure Blob/Azurite, SMTP/MailPit, Portal, and Orchestrator), provider emulators for BigQuery and Snowflake, and local files or loopback services for connectors such as Parquet, Avro, REST, and SharePoint. See the [Connector Certification Matrix](docs/architecture/standards/connector-certification-matrix.md) for provider-specific coverage and remaining external-provider gaps.
- **Performance and scale tests** exercise large-dataset and spill paths, including Standard-tier scenarios that scale to one million rows, plus a BenchmarkDotNet suite. Scale-certification scripts can compare results with checked-in baselines and fail on configured regressions.
- **A 70% line-coverage threshold in CI** when the generated coverage summary is parsed successfully. The local pre-release workflow runs asset checks, dependency audits, build, smoke, fast, sample, VS Code, and Smoke-tier scale checks by default; SLT, Docker integration, Standard-tier scale, and installer validation are opt-in phases.

We make no claim that it is perfect — if you hit a bug, please [open an issue](https://github.com/etl-sql/ETL-SQL/issues). But the breadth above reflects a genuine, ongoing commitment to making ETL-SQL something you can trust with real data.

---

## Release Build

Maintainers can run the release script to validate, package, and publish the 0.24.0 artifacts:

```powershell
.\scripts\Test-PreRelease.ps1
.\scripts\Master-Release.ps1 -Version "0.24.0"
```

---

## Contributing

See [CONTRIBUTING.md](CONTRIBUTING.md) for development setup, branching, testing, and contribution guidelines.

---

Copyright 2026 Charles Clemens and ETL-SQL contributors.

**Licensing** — ETL-SQL is open-source software licensed under the [Apache License 2.0](LICENSE.md), including commercial use, modification, and redistribution subject to the license terms. Paid support, implementation, training, and development services may be available by contacting [etlsqlsoftware@gmail.com](mailto:etlsqlsoftware@gmail.com).

**Trademarks** — ETL-SQL™ and the ETL-SQL logo are trademarks of Charles Clemens. Use of these trademarks is governed by our [Trademark Policy](TRADEMARK.md).
