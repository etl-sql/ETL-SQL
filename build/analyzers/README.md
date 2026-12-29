# Dead-code analyzer baselines (HY09)

Inputs and baselines for the dead-code reports in the
[repository hygiene strategy](../../docs/architecture/roadmaps/repository-hygiene-strategy.md#tools-by-layer).
Each baseline lists every current finding by rule, file and name (not line), so unrelated edits do
not churn it. A baseline may only shrink: remove findings, then rerun with `--write`. The HY10
hygiene gate will run each script with `--check`, which fails on a finding the baseline does not
list.

| Report | Command | Baseline | Finds |
| :--- | :--- | :--- | :--- |
| Roslyn | `node scripts/Measure-DeadCode.mjs` | `dead-code-baseline.json` | Unused private members (IDE0051), private members whose value is never read (IDE0052), internal classes never instantiated (CA1812) |
| InspectCode | `node scripts/Measure-InspectCode.mjs` | `inspectcode-baseline.json` | Public members and types nothing in `ETL-SQL.slnx` uses (`UnusedMember.Global`, `UnusedType.Global`) |
| knip | `node scripts/Measure-Knip.mjs` | `knip-baseline.json` | Unused files, exports, types and npm dependencies in the VS Code extension and its results webview |

`dead-code.globalconfig` turns the three Roslyn rules on as warnings. `Directory.Build.props` loads
it only when a build sets `ReportDeadCode=true`, which `Measure-DeadCode.mjs` does with a
`--no-incremental` rebuild, and keeps those three IDs from failing the build; normal builds never
see the rules.

Prerequisites: prepared browser assets (`node scripts/sync-assets.js`) for the Roslyn report and
`npm ci --prefix scripts/knip` for knip. The knip configs are in `scripts/knip/`.

Findings are candidates, not verdicts. Private members reached only by reflection (usually from
tests) are reported as unused, and an IDE0052 field can be a symptom (a setting that is stored and
then ignored), so check what a member was for before deleting it, and run the tests of every
project that could reflect on it.

CA1812 is counted for `src/` only. It cannot see a type created by JSON deserialization or
dependency injection, and test projects create almost all of their private types that way (response
shapes, fixtures, test doubles registered with `AddSingleton`), so in `tests/` it reported 43 types
of which 2 were unused.

InspectCode also reports public members reached only by serialization, dependency injection, Razor
or test frameworks, and code used only from the `ETL-SQL.Infrastructure.*` projects, which are not
in `ETL-SQL.slnx`.

**InspectCode license.** It is proprietary JetBrains software, approved for development use only:
the tool is never committed or pinned in `.config/dotnet-tools.json`. The script installs it into a
per-user cache outside the repository when run, and running it means accepting the JetBrains
license. See the owner decision in the strategy's
[tools by layer](../../docs/architecture/roadmaps/repository-hygiene-strategy.md#tools-by-layer).
