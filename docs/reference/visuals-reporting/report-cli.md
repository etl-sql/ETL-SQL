# Report CLI, Hosting, and Preview

Reference for building, serving, and previewing `.rptsql` reports: the `etl-sql-report` CLI, multi-report
hosting, the ReportPlayer web dashboard and its API, VS Code preview, and the report linter rules. For
authoring `.rptsql` scripts, see the [Report-SQL guide](../../guides/feature-guides/report-sql.md).

## `etl-sql-report build`

Evaluates the script, builds a `ReportManifest`, and writes output files:

```sh
etl-sql-report build report.rptsql
etl-sql-report build report.rptsql --output out/dashboard.md
etl-sql-report build report.rptsql --format json
etl-sql-report build report.rptsql --format pdf
```

Output files produced:

| File | Description |
|------|-------------|
| `<script>.report.md` | GitHub Flavored Markdown document. Default when `--format md`. |
| `<script>.report.json` | Raw manifest JSON. Default when `--format json`. |
| `<script>.report.pdf` | Static PDF export via PDFsharp/MigraDoc. Charts render from native SVG/`PlotPlan`; tables are capped for readability. Default when `--format pdf`. |
| `<script>.etlsnap` | Encrypted snapshot package (ZIP structure containing layout JSON and Arrow IPC tables). Always written alongside the report. |

Flags:

| Flag | Default | Description |
|------|---------|-------------|
| `--output`, `-o` | `<script>.report.<ext>` | Override the output file path. |
| `--format`, `-f` | `md` | Output format: `md`, `json`, or `pdf`. |
| `--mock` | `false` | Run evaluation in dry-run mock mode using stubbed connection data. |
| `--strict` | `false` | Exit with code `3` and list each failed visual if any visual fails (the report is still written). |
| `--json` | `false` | Output build results and diagnostics in structured JSON format. |

### PDF export modes

Script-level report export renders PDFs with the built-in static exporter:

```sql
EXPORT REPORT 'reports/sales.rptsql'
FORMAT PDF
TO 'out/sales.pdf';
```

`AUTO`, `HOSTED` and `BROWSER` are deprecated, as are `HOST` and `BROWSER_PATH`. They still run, and log a deprecation warning. `STATIC` renders the same native SVG charts without a browser; the ReportPlayer's PDF export uses it.

| Mode | Behavior |
|---|---|
| `STATIC` | Default. Uses the built-in PDFsharp/MigraDoc exporter; no browser is required. |
| `AUTO` | Deprecated. Uses `STATIC` for paginated layouts. Otherwise attempts browser export when a host is configured and falls back to `STATIC` with a warning when unavailable. |
| `HOSTED` | Deprecated. Uses the same browser-backed exporter as `BROWSER`. Supply an already running report URL and an installed browser. |
| `BROWSER` | Deprecated. Opens a supplied report URL in an installed Chrome, Edge, or Chromium executable and prints it to PDF. |

`HOST` and `BROWSER_PATH` are accepted only with `FORMAT PDF`. `HOST` must be an absolute `http` or
`https` URL on an allowed host. `BROWSER_PATH` selects one of the installed browsers found on `PATH` or
in a standard install location. Explicit browser-backed modes require `HOST` and surface exporter
errors without a static fallback. Start the host and install the browser separately.

## `etl-sql-report refresh`

Re-evaluates the script and updates the snapshot without writing a new report document:

```sh
etl-sql-report refresh report.rptsql
```

The snapshot is stored alongside the script as `<script>.etlsnap`. The ReportPlayer considers the
snapshot stale if the script file has been modified since the snapshot was built, or if the TTL
(default 24 h) has elapsed.

## `etl-sql-report offline`

Turns an existing snapshot package into a single self-contained HTML file that opens with no server
and no network:

```sh
etl-sql-report offline report.rptsql
etl-sql-report offline report.rptsql --output out/sales-2026-08.html
etl-sql-report offline .etlsnap/ab/cd/report.etlsnap
```

Defaults to `<script>.offline.html`. The command **reads the `.etlsnap`** rather than re-evaluating
the script, so the page shows exactly the figures the package captured; run
`etl-sql-report refresh` first if the snapshot is older than you want. Decryption happens here, on
the machine entitled to it — the exported file carries the manifest in the clear, so treat it with
the same care as the report's data.

The runtime, its stylesheet, and the report manifest are inlined into the file. It declares a
`default-src 'none'` Content-Security-Policy, so the viewer cannot quietly depend on being online:

| Works offline | Does not |
|---|---|
| Page navigation, layout, themes, and formatting | Live data refresh |
| Author bookmarks — page, presentation state, and filter selections replay | Personal saved views (Portal-only) |
| Detail popovers and tooltips, resolved from the captured manifest | `LIVE` cascading slicers and re-queried visuals |
| Drill state already captured, CSV and spreadsheet export of captured rows | `RUN_SCRIPT` and refresh actions |

Figures are frozen at capture time. Applying a bookmark says so once, rather than showing
bookmarked filter positions over numbers that cannot move.

## `etl-sql-report serve`

Starts the web dashboard at `http://localhost:5200`:

```sh
# Single report
etl-sql-report serve report.rptsql

# Multi-report catalog (see reports.json below)
etl-sql-report serve --manifest reports.json

# Override the default port
etl-sql-report serve report.rptsql --port 8080

# Port 0 = OS-assigned (actual URL echoed as REPORT_URL=...)
etl-sql-report serve report.rptsql --port 0
```

Internally this launches `ETL-SQL.ReportPlayer` (the Kestrel ASP.NET server) and opens the browser after
2.5 s. Keep the process running; the dashboard is served for as long as the process is alive.

## Multi-report hosting

Multiple reports can be hosted together using a `reports.json` manifest file:

```json
{
  "reports": [
    { "name": "sales",     "path": "reports/sales.rptsql",     "description": "Regional sales dashboard" },
    { "name": "inventory", "path": "reports/inventory.rptsql", "description": "Inventory levels by SKU" }
  ]
}
```

Start the server with `etl-sql-report serve --manifest reports.json`. The catalog page at
`http://localhost:5200` lists all reports; each is accessible at `http://localhost:5200/reports/<name>`.
API routes are prefixed per-report: `/reports/<name>/api/manifest`, `/reports/<name>/api/refresh`, etc.

## ReportPlayer web dashboard

The ReportPlayer is a lightweight ASP.NET Minimal API server that hosts the report as an interactive
dashboard.

**Endpoints (single-report mode):**

| Method | Path | Description |
|--------|------|-------------|
| `GET` | `/` | Serves the full dashboard HTML with pre-embedded manifest. |
| `GET` | `/api/manifest` | Returns the current `ReportManifest` as JSON. |
| `GET` | `/api/refresh` | Triggers a full rebuild and returns `{ rebuilt: true, visuals: N }`. |
| `POST` | `/api/parameter` | Updates one parameter and triggers a selective rebuild. Body: `{ "name": "@region", "value": "West" }`. |
| `POST` | `/api/parameters` | Updates multiple parameters in a single request. Body: `{ "params": [{ "name": "@region", "value": "West" }, ...] }`. |

**Endpoints (multi-report mode):** the same routes prefixed with `/reports/{name}` (`/reports/{name}/api/manifest`, `/api/refresh`, `/api/parameter`, `/api/parameters`), plus `GET /` (catalog) and `GET /reports/{name}` (dashboard).

**Selective refresh** — when a parameter changes, `DashboardService` checks which visuals depend on it
(by scanning the inline SELECT for variable references) and re-queries only those visuals. Unaffected
visuals keep their current data.

**Staleness banner** — if the manifest was built before the script file was last written, or more than
24 hours have passed, a yellow banner suggests `etl-sql-report refresh`. Hitting `/api/refresh` forces a
live rebuild without restarting the server.

**Dashboard rendering** — the VS Code WebviewPanel loads the bundled React app (`ui/dist/index.html`,
manifest injected as `window.__INITIAL_STATE__.messages`); the web ReportPlayer uses the canonical
shared browser runtime. Both import native SVG and bind row-indexed marks to actions, cross-filtering,
drill context, and tooltips from the serialized renderer-neutral plan.

## VS Code preview

With a `.rptsql` file open, run **ETL-SQL: Preview Report** from the command palette or click the
`$(graph)` icon in the editor title bar. A webview panel opens beside the editor and auto-refreshes on
save.

| Setting | Default | Description |
|---------|---------|-------------|
| `etlsql.report.executable.path` | `etl-sql-report` | Full path to `etl-sql-report`. Leave empty to use `dotnet run` from the source tree in development. |
| `etlsql.report.autoOpenPreview` | `false` | Automatically open the Report Preview panel when opening an `.rptsql` file. |

## Linter rules (language server)

The language server checks `.rptsql` files automatically:

| Rule | Severity | Condition |
|------|----------|-----------|
| `VisualSourceExists` | Warning | `SOURCE = &dataset` (or `#table`) references a source not defined earlier in the script. |
| `VisualMappingColumnExists` | Warning | A `MAPPINGS` role references a column not returned by the `SOURCE` inline SELECT. |
| `PageVisualReferenced` | Warning | A `MAP` entry references a visual or container name not defined in the script. |
| `DatasetEncryptWithoutKey` | **Error** | `ENCRYPT = KEYFILE` without a `KEYFILE` clause, or `ENCRYPT = PASSWORD` without a `PASSWORD` clause. |
| `LayerOrder` | Warning | A visual references a dataset defined later in the script, or a page references a later visual. Forward references are not supported. |
| `InsertColumnCountMismatch` | Warning | `INSERT INTO` omits the column list and the SELECT provides fewer columns than the target table. |

## References

- [Report-SQL guide](../../guides/feature-guides/report-sql.md)
- [ReportManifest JSON schema](report-manifest.md)
- [Report runtime contract](report-runtime-contract.md)
- [Report objects](report/README.md) · [Visual types](visuals/README.md)
