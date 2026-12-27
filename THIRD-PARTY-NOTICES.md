# Third-Party Notices

ETL-SQL is built with the help of open-source and third-party software.
We are grateful to these projects and their maintainers. This file records
third-party notices for direct runtime dependencies and bundled browser assets
used by ETL-SQL.

This notice file is informational and should be reviewed before each public
release. Package licenses can change between versions, and some packages may
have commercial, redistribution, export, trademark, or service-specific terms
outside the package license.

## SQL logic test data

[SQLite sqllogictest](https://www.sqlite.org/sqllogictest) by D. Richard Hipp is public domain.
Tests include retained files, local adaptations and a select1 excerpt.
See the [source manifest](tests/slt_data/upstream/PROVENANCE.json) for mirror revision, paths and changes.

The repository also has test files of two other projects. The installed products do not contain them.

- `tests/slt_data/duckdb`: [DuckDB](https://github.com/duckdb/duckdb), Copyright 2018-2026 Stichting DuckDB Foundation,
  [MIT License](tests/slt_data/upstream/DUCKDB-LICENSE.txt). [Files and changes](tests/slt_data/upstream/DUCKDB.json).
- `tests/slt_data/datafusion`: [Apache DataFusion](https://github.com/apache/datafusion), Copyright 2019-2026 The Apache
  Software Foundation, [Apache License 2.0](tests/slt_data/upstream/DATAFUSION-LICENSE.txt) with its
  [notice](tests/slt_data/upstream/DATAFUSION-NOTICE.txt). [Files and changes](tests/slt_data/upstream/DATAFUSION.json).

## Prominent Runtime Credits

These projects are visible parts of the ETL-SQL user experience and are good
candidates for an About screen or small product footer credit:

| Component | Used in | Credit text |
| :--- | :--- | :--- |
| Tabulator | Report table/grid views | Table views powered by Tabulator. |
| Spectre.Console | CLI/TUI terminal rendering | Terminal experience powered by Spectre.Console. |
| PDFsharp + MigraDoc | PDF report export | PDF export powered by PDFsharp and MigraDoc. |
| Svg.Skia | PDF chart rendering | SVG chart rasterization for PDF export. |

Avoid wording that implies these projects endorse ETL-SQL.

## Bundled Browser Assets

These files are redistributed with ETL-SQL report runtime assets. Preserve any
license banners in the bundled files when updating them.

| Component | Files | License | Project |
| :--- | :--- | :--- | :--- |
| Tabulator | `tabulator.min.js`, `tabulator.min.css` | MIT | https://tabulator.info/ |
| CodeMirror 6 packages (`@codemirror/state`, `@codemirror/view`, `@codemirror/commands`, `@codemirror/language`, `@codemirror/search`, `@codemirror/autocomplete`, `@codemirror/lint`) | `designer/codemirror/codemirror-bundle.min.js` | MIT | https://codemirror.net/ |
| Lezer `@lezer/highlight` | `designer/codemirror/codemirror-bundle.min.js` | MIT | https://lezer.codemirror.net/ |

Canonical source path:
`src/ETL-SQL.ReportRuntime/Resources/Shared/`

Generated sync outputs also appear under ReportPlayer, Portal, and the
VS Code extension media folder.

## Direct NuGet Runtime Dependencies

The following direct NuGet package references are used by ETL-SQL runtime
projects. License values are taken from local package metadata when available.

| Package | License | Notes |
| :--- | :--- | :--- |
| Apache.Arrow | Apache-2.0 or package license file | Columnar data support. |
| Apache.Avro | Apache-2.0 or package license file | Avro connector support. |
| AWSSDK.S3 | Apache-2.0 | Amazon S3 connector and object-native artifact storage support. |
| Azure.Storage.Blobs | MIT | Azure Blob Storage connector support. |
| Cronos | MIT | Cron expression parsing for scheduling/orchestration. |
| Docker.DotNet | MIT or package license file | Docker integration. |
| ExcelDataReader | MIT | Excel connector support. |
| ExcelDataReader.DataSet | MIT | Excel connector DataSet integration. |
| FluentFTP | MIT | FTP connector support. |
| Google.Cloud.BigQuery.V2 | Apache-2.0 | BigQuery connector support. |
| MailKit | MIT | SMTP/email support. |
| Microsoft.AspNetCore.Authentication.JwtBearer | MIT | Portal authentication. |
| Microsoft.AspNetCore.Identity.EntityFrameworkCore | MIT | Portal identity storage. |
| Microsoft.Data.SqlClient | MIT | SQL Server connector support. |
| Microsoft.Data.SqlClient.Extensions.Azure | MIT | Microsoft Entra ID authentication providers for Microsoft.Data.SqlClient. |
| Microsoft.Data.Sqlite | MIT | SQLite and local storage support. |
| Microsoft.EntityFrameworkCore.Design | MIT | EF Core migrations/design-time tooling. |
| Microsoft.EntityFrameworkCore.Sqlite | MIT | SQLite EF Core provider. |
| Microsoft.Extensions.* | MIT | Configuration, dependency injection, hosting, logging, and options infrastructure. |
| MiniExcel | Apache-2.0 | Native .xlsx export (report export + dataset viewer). |
| MySqlConnector | MIT | MySQL and MariaDB connector support. |
| Neo4j.Driver | Apache-2.0 | Neo4j connector support. |
| Npgsql | PostgreSQL License | PostgreSQL connector support. |
| Npgsql.EntityFrameworkCore.PostgreSQL | PostgreSQL License | PostgreSQL EF Core provider for portal state (HA deployments). |
| OmniSharp.Extensions.LanguageServer | package license file | Language server protocol support. |
| Oracle.ManagedDataAccess.Core | package license file | Oracle connector support. Review Oracle redistribution terms before release. |
| Parquet.Net | MIT | Parquet connector support. |
| PgpCore | MIT | PGP encryption/decryption support. |
| Polly | BSD-3-Clause | Resilience policies. |
| PDFsharp-MigraDoc | MIT | PDF export. |
| SkiaSharp.NativeAssets.Linux | MIT | Native SkiaSharp library for Linux containers (PDF chart rendering). |
| Svg.Skia | MIT | SVG rasterization for PDF chart rendering. |
| Serilog and Serilog.* | Apache-2.0 | Structured logging. |
| Snappier | BSD-3-Clause | Snappy compression support. |
| Snowflake.Data | Apache-2.0 | Snowflake connector support. |
| [nnnkkk7/snowflake-emulator](https://github.com/nnnkkk7/snowflake-emulator/releases/tag/v0.0.10) | MIT | Optional Docker binding tests only. The local image includes the upstream license. |
| Spectre.Console | MIT | Terminal UI rendering. |
| SSH.NET | MIT | SFTP/SSH connector support. |
| Swashbuckle.AspNetCore | MIT | OpenAPI/Swagger support. |
| System.CommandLine | MIT | CLI parsing. |
| System.Data.Odbc | MIT | ODBC connector support. |
| System.Linq.Async | MIT | Async LINQ helpers. |
| System.Security.Cryptography.ProtectedData | MIT | Protected-data encryption helpers. |
| Testcontainers.* | MIT | Containerized integration test support; not intended for runtime redistribution. |
| TextCopy | MIT | Clipboard integration. |

NuGet package details can be reviewed at:
`https://www.nuget.org/packages/<PackageName>`

## Direct npm Dependencies

The extension and build/test toolchains use minimatch 11 and glob 14 under BlueOak-1.0.0.
Copyright Isaac Z. Schlueter and contributors. Preserve their packaged LICENSE files.
Sources and licenses: https://github.com/isaacs/minimatch and https://github.com/isaacs/node-glob.

The VS Code extension UI uses the following direct npm packages. The generated inventory reads
their licenses from the committed npm lockfiles before publishing the extension.

| Package | License | Notes |
| :--- | :--- | :--- |
| @tanstack/react-table | MIT | Table state/modeling for React UI. |
| @tailwindcss/vite | MIT | Tailwind CSS Vite integration. |
| clsx | MIT | Conditional class name utility. |
| lucide-react | ISC | Icon components. |
| react | MIT | UI framework. |
| react-dom | MIT | React DOM rendering. |
| tailwindcss | MIT | CSS utility framework. |

npm package details can be reviewed at:
`https://www.npmjs.com/package/<PackageName>`

## Development and Test Dependencies

ETL-SQL also uses third-party development and test dependencies, including
BenchmarkDotNet, coverlet.collector, ESLint, jsdom, Microsoft.Playwright, Moq,
ReportGenerator (Apache-2.0), Slopwatch (Apache-2.0), TypeScript, Vite, Vitest, xUnit,
and VS Code test tooling. These should be
included in a generated dependency report for source distributions and CI
artifacts, but they are usually not shown in product UI acknowledgements.
`@vscode/test-electron` 3.1.0 (MIT) resolves current macOS VS Code bundle executables
from their bundle metadata; it requires the existing Node.js 26 build toolchain.

The pinned browser lint toolchain in `scripts/lint/package.json` uses `@eslint/js`,
`eslint`, and `globals`, each under MIT. The dependency inventory records their
exact pins alongside the extension and UI version ranges.
Its transitive `brace-expansion` dependency is locked to 5.0.12 (MIT), which includes
the nested-brace recursion and quadratic rewrite security fixes.

The unsigned VSIX toolchain in `scripts/vsix/package.json` pins `@vscode/vsce` 4.1.1,
`yauzl` 3.4.0, and `xml2js` 0.6.2, each under MIT. The packager's proprietary
`@vscode/vsce-sign` dependency and its platform binaries are excluded. An Apache-2.0
module authored in this repository supplies that import and rejects all signing and
signature-verification requests. It contains no Microsoft signing implementation.
These tools run during builds and archive checks; they do not ship inside the extension.
The toolchain overrides its transitive `@azure/msal-node` to 7.1.1 (MIT) for the
[authorization-code origin validation fix](https://github.com/advisories/GHSA-xcx6-jx8p-x3h5). Its unsigned archive workflow does not use interactive
authentication. MSAL is maintained at https://github.com/AzureAD/microsoft-authentication-library-for-js.
The same build-only toolchain pins transitive `qs` to 6.16.1 (BSD-3-Clause), which fixes
[comma-array serialization crashes](https://github.com/advisories/GHSA-6pq8-jhm2-2vcw).
Copyright (c) 2014, Nathan LaFreniere and other contributors. Its complete BSD license remains
in the installed package. The project is maintained at https://github.com/ljharb/qs.

The extension and UI use Vitest 4.1.12 and Vite 8.3.5 (MIT). The extension's security overrides also use patched
brace-expansion, Undici and js-yaml releases, all under MIT, and serialize-javascript 7.1.4
(BSD-3-Clause). Vite's transitive Lightning CSS is MPL-2.0. The webview's single-file build uses
the existing Vite plugin API in repository code; vite-plugin-singlefile and its micromatch/braces
dependency chain are removed from the UI lockfile. No replacement third-party dependency is added.

Microsoft.Playwright (MIT) additionally downloads browser binaries at test time —
Chromium and its headless shell, which carry their own upstream licenses. Those
browsers are fetched into a per-machine cache by the opt-in browser test lane and
are never redistributed in ETL-SQL archives, installers, containers, or extensions.

## Release Checklist

Before shipping a public release:

1. Regenerate the dependency inventory:
   `node scripts/generate-third-party-inventory.js`
2. Confirm whether each listed dependency is redistributed, dynamically loaded,
   used only at build/test time, or only referenced as an optional connector.
3. Preserve license banners in bundled JavaScript and CSS files.
4. Include this file in binary archives, installers, containers, and extension
   packages.
5. Review packages with non-standard or file-based license metadata, especially
   Oracle.ManagedDataAccess.Core, Apache.Arrow, Apache.Avro,
   Docker.DotNet, and OmniSharp.Extensions.LanguageServer.
6. Add an About or Third-Party Notices link in the Portal, Report Player,
   TUI, CLI, and VS Code extension where practical.

## actionlint (build/test tool)

Version 1.7.12. Copyright (c) 2021 rhysd. MIT license.
Used only for GitHub Actions workflow validation; not redistributed in application packages.
Source and license: https://github.com/rhysd/actionlint/blob/v1.7.12/LICENSE.txt
