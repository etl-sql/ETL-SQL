# ETL-SQL Product Roadmap

This document describes future product outcomes and their sequencing. Detailed architecture belongs
in the linked decisions and architecture documents, executable work is tracked in GitHub Issues and
the ETL-SQL GitHub Project (see [work management](AGENTS.md#work-management--github-issues-and-the-project)),
and shipped outcomes belong in `CHANGELOG.md` and the release notes under `docs/releases/`.

The stable deployment-profile topology is defined in
[`docs/architecture/DeploymentProfiles.md`](docs/architecture/deployment-profiles.md). The Enterprise
operating model and trust hierarchy are defined in
[`docs/architecture/roadmaps/Enterprise_Platform_Strategy.md`](docs/architecture/roadmaps/enterprise-platform-strategy.md).

## Roadmap Authoring Contract

Before adding or revising an entry:

1. **Verify current reality.** Search source, tests, GitHub issues, `CHANGELOG.md`, release notes, and
   authoritative architecture documents. Do not describe an implemented capability as future work.
2. **Separate outcome from mechanism.** State the user or operator outcome first. Treat libraries,
   providers, protocols, performance figures, and implementation shapes as candidates unless an ADR
   has accepted them.
3. **Declare maturity and horizon.** Every entry must use one status and one horizon from the
   vocabularies below.
4. **Keep one coherent initiative per entry.** Split work when parts have different dependencies,
   security boundaries, delivery horizons, or independent user value.
5. **Name boundaries and dependencies.** State what the initiative intentionally excludes and which
   contracts or earlier initiatives it requires.
6. **Deliver vertical slices.** Stages must produce independently testable product capability, not
   merely layers of internal plumbing or an exhaustive all-at-once migration.
7. **Make claims testable.** Exact latency, size, parity, coverage, or visual-count claims require a
   defined fixture and verification method. Otherwise describe them as targets to measure.
8. **Preserve sources of truth.** Detailed design belongs in an ADR or architecture document;
   executable work, its status and its acceptance belong in a GitHub issue on the Project; shipped
   outcomes belong in `CHANGELOG.md` and release notes. This file describes direction and initiatives,
   not implementation status ([work management](AGENTS.md#work-management--github-issues-and-the-project)).
9. **Move selected work out.** When a task is selected, open its GitHub issue (carrying the dependencies
   and finish line) and delete the task here, or replace it with a link to the issue. If part of an entry remains, rewrite the entry to describe only that remaining increment. An entry
   with no remaining tasks is removed.
10. **Respect product boundaries.** Roadmap work must preserve script-first authoring, transparent
    transformation, portability, lineage, Zero-Trust execution, deployment profiles, and the
    third-party dependency policy.

### Status vocabulary

- **Exploring** — The problem is plausible, but product or architecture decisions remain open.
- **Accepted** — The outcome and governing architecture are accepted, but work is not scheduled.
- **Planned** — Delivery is selected for an upcoming milestone and decomposed into GitHub issues.
- **In Progress** — Implementation is active; the entry states only remaining scope and risks.
- **Incremental** — A useful baseline has shipped; the entry describes the next independently
  valuable expansion.

### Horizon vocabulary

- **Foundation** — Required before dependent product work can safely proceed.
- **Next** — A leading candidate for the next planning horizon.
- **Later** — Valuable but not currently a dependency or launch gate.
- **Launch Gate** — Required before a named deployment profile or hosted service can make its
  production claim.

### Required entry shape

Each entry states its status, horizon, authoritative design, problem and intended outcome, why the
horizon is appropriate, boundaries, dependencies, vertical delivery slices, and acceptance evidence.
Keep entries concise and link to detailed designs rather than copying them here.

### Sprint planning for backlog tables

Select task IDs, not an entire family. Open a GitHub issue for each selected task,
keeping its dependencies and finish line, and delete it from this file in the same change. **S** targets 1–2 focused developer-days;
**M** targets 3–5; **D** is a 1–2 day decision or measurement task whose output is a bounded proposal
and an implementation estimate. These are initial sizing targets, not measured delivery promises.
Re-estimate against the fixture and current source before committing a sprint. Split anything that
still exceeds five engineering days. Environment provisioning, soak duration, external access and
approval waits must be recorded separately from engineering effort. No task closes merely because
its test exists; the stated behavior must pass. Any defect found outside its scope becomes an
explicit task with its own estimate.

Tables below are open backlog tasks. Dependencies name prerequisite IDs; an em dash means only the
entry's existing foundations are required. Completed neighboring capabilities remain in the
implemented baseline and are not work to redo.

A task is ready for a sprint only when its fixture, prerequisite IDs, required environment/access
and revised estimate are recorded. Decision tasks may finish by retaining an unsupported outcome;
that does not schedule their proposed implementation.

---

## Foundation and Next Horizon

v0.23.0 shipped the hosted release workflow improvements, the Windows MSI redesign, remote
file-tree operations and database connector updates. v0.23.1 shipped screen-fit reporting and
external tool governance. [v0.23.0 release notes](docs/releases/v0.23.0.md) ·
[v0.23.1 release notes](docs/releases/v0.23.1.md). v0.24.0 changed how protected values, scheduled jobs and
native SQL behave. [v0.24.0 release notes](docs/releases/v0.24.0.md)

The remaining hosted proofs are in
release reliability issue #219. The installer isolation
contingency remains deferred. [Release reliability plan](docs/architecture/roadmaps/release-reliability-plan.md)

Distribution & Installation Expansion (#245) is tracked on GitHub: Open VSX publishing of the
approved release VSIX (#246) and npm distribution of the existing CLI and TUI (#247). Both are
non-blocking for v0.24.0 and move to v0.25.0 if they cannot be verified in the release window.

### Repository Hygiene — Inventory, Removal and a Ratchet Gate

**Status:** Accepted
**Horizon:** Next
**Authoritative design:** [Repository hygiene strategy](docs/architecture/roadmaps/repository-hygiene-strategy.md)
and its generated [ledger](docs/architecture/roadmaps/repository-hygiene-ledger.md)
(`node scripts/repo-inventory.mjs`, shipped as HY02).

**Problem:** Tests prove that what runs still works, but nothing flags what no longer needs to
exist. The first inventory found 212 MB of demo videos in `docs/assets/`, a committed 16 MB `.trx`
and a 64 MB stress-result CSV, 22 certification-result folders nothing reads, finished agent plans
in `docs/superpowers/`, 29 top-level scripts only docs or a check mention, and 18 `COMPAT_BREAK`
markers from v0.19 and older.

**Outcome:** The repository holds only what the product, CI or a contributor needs. A CI gate and
a per-release ledger review keep clutter from returning in later releases.

**Why Next:** With 9 Marketplace installs and no 1.0 promise, removal is cheapest now, and each
release without cleanup adds dependents to the clutter.

**Boundaries:** Rewriting git history to shrink existing clones is a separate owner decision
(HY07). Product behavior changes only where HY01's policy allows a removal. Samples are kept;
their reorganization into a tutorial sequence is marketing work in the `ETL-SQL-Media` workspace.

| ID | Chunk and finish line | Depends on | Size |
| :--- | :--- | :--- | :--- |
| HY07 | **Large media.** Done with the README demo GIFs issue #221: the new captures replace `docs/assets/*.gif` and `*.mp4` at README size, the old files are removed. History is not rewritten (HY01, 2026-12-01). Finish line: README and docs media render, and tracked `docs/` size falls below 10 MB. | HY01 (done) | S |

**Acceptance evidence:** the ledger summary before and after each slice.

## Later Reporting and Presentation Work

### Reporting & Presentation — Grammar-of-Graphics Semantic Extensions

**Status:** Incremental
**Horizon:** Later
**Scheduling:** Backlog for additional combinations beyond the shipped chart forms.
**Authoritative design:** [Native Grammar-of-Graphics Contract](docs/architecture/decisions/grammar-of-graphics-spec-ir.md),
[Native Advanced Chart Authoring](docs/architecture/decisions/native-advanced-chart-authoring.md),
[Connected mark conditions](docs/architecture/decisions/connected-mark-conditions.md), and
[Reporting semantic contracts](docs/architecture/reporting-semantic-contracts.md).

**Implemented baseline:** The renderer-neutral spine, bounded polar ARC radial stacking,
continuous quantitative transposed POINT/TEXT/LINE/AREA/RULE/RECT aspect forms, their supported
placement/interpolation and intervals, and source-owned Cartesian/transposed LINE/AREA/ribbon
conditions are implemented. Connected forms include GAP/CONNECT/ZERO, row decorations,
interpolation, categorical series and facets. Exact supported combinations remain owned by the
validator, capability matrix and focused references; implementation history remains in
`CHANGELOG.md` and the linked contracts.

**Problem and intended outcome:** Add a specific chart combination when a representative report
needs it. Authors should receive consistent geometry, ownership and accessible meaning across
backends, with explicit diagnostics for combinations outside the chosen scope.

**Why later:** No current catalog visual or renderer retirement depends on these extensions.
The former two-checkbox task had no bounded completion point. Each increment below can close
independently; finishing it creates no obligation to implement adjacent combinations.

**Boundaries:** Preserve raw values, source-owned conditions, domains and existing baseline,
ribbon and confidence semantics. Keep transformations in the script. Do not add renderer-specific
syntax, arbitrary paths, a second chart schema or new map providers/projections. Existing focused
native layouts remain valid. Confidence conditions and arbitrary AREA baselines are not implicitly
added to any task below.

**Dependencies:** Versioned ChartSpec/PlotPlan contracts, shared scale and axis ownership, native
SVG/static export, semantic terminal/accessibility fallback, lossless authoring, capability matrix
and the existing deterministic cross-backend tests.

**How a chunk is selected:** Open a GitHub issue for only one named increment. Name its mark, coordinate
orientation, scale kinds, placement unit, null policy and interpolation; include one representative
report and explicit exclusions. An implementation increment includes resolution, validation and
all applicable backends together. A decision increment finishes with an accepted contract and a
bounded implementation proposal, or an explicit decision to retain rejection. It does not enable syntax.
Facets, extra series, additional policies or orientations are separate follow-ups unless named in
that increment. Do not open a replacement umbrella checkbox for "all remaining combinations".

#### Connected placement — one mark and one unit per increment

**Status:** Accepted
**Horizon:** Later
**Outcome:** Displace a conditioned path and its row decorations together without changing raw
coordinates or source ownership. Start with one unstacked Cartesian layer, quantitative linear
primary X/Y, GAP and LINEAR interpolation. AREA uses either the explicit zero baseline or the
existing ribbon form. Retain the corresponding current decoration semantics.
**Dependencies:** Existing connected geometry and ordinary placement arithmetic; BAND and JITTER
also need fitted plot dimensions, and DATA needs a scale-mapped anchor contract.

The LINE, zero-baseline AREA and ribbon AREA EM nudges and the LINE BAND nudge shipped in v0.24.0.
The remaining increments use BAND, DATA or JITTER placement.

- [ ] **Zero-baseline AREA BAND nudge.** Translate the complete strip using fitted dimensions.
- [ ] **Ribbon AREA BAND nudge.** Keep the displayed interval span intact through resize.
- [ ] **LINE DATA nudge.** Map each vertex's target through its original primary scales.
- [ ] **Zero-baseline AREA DATA nudge.** Define the scalar Y anchor and move its baseline with it.
- [ ] **Ribbon AREA DATA nudge.** Use authored Y_START as the anchor for both bounds.
- [ ] **LINE deterministic JITTER.** Keep stable-key displacement consistent across adjacent connections.
- [ ] **Zero-baseline AREA deterministic JITTER.** Share each cross-section displacement with its baseline.
- [ ] **Ribbon AREA deterministic JITTER.** Share each cross-section displacement between both bounds.

**Completion evidence:** Common implementation evidence below, plus complete-path/strip and decoration
alignment, raw-value/domain invariance, missing-coordinate behavior, resize and invalid targets.
JITTER additionally proves seed/key stability and that presentation changes do not change offsets.
Transposition, CONNECT/ZERO, non-linear interpolation, series and facets are excluded from these first
increments. Add a separately bounded follow-up for one of those combinations only when selected.

#### Stacking — separate connected and physical-aspect increments

**Status:** Accepted
**Horizon:** Later
**Outcome:** Preserve stacked boundaries and source-owned styles without changing stack totals.
**Dependencies:** Existing ordinary stack resolution; agree signed/normalized domain and baseline
rules before enabling a new form. Each first increment uses nonnegative values, linear primary axes,
LINEAR interpolation, GAP, IDENTITY and no facets or secondary axes.

- [ ] **Conditioned Cartesian AREA ZERO stack.** One scalar AREA definition partitioned by categorical
  series; resolve outgoing strips after stacking. No ribbons, placement or transposition.
- [ ] **Conditioned Cartesian AREA NORMALIZE stack.** Extend the previous form with explicit zero-total
  behavior and normalized bounds. No additional geometry forms.
- [ ] **Ordinary transposed fixed-aspect AREA ZERO stack.** One scalar AREA definition with categorical
  series and continuous quantitative X/Y; preserve physical units. No conditions or placement.
- [ ] **Ordinary transposed fixed-aspect AREA NORMALIZE stack.** Extend the preceding form and prove
  normalized scale/aspect behavior. No additional marks.

**Completion evidence:** Common evidence plus exact cumulative boundaries, shared cross-section edges,
series order, zero-total cases and unchanged totals under conditions. NORMALIZE depends on its ZERO
increment. Signed stacks and stacking on other marks require separately accepted tasks.

#### Secondary axes — one geometry form at a time

**Status:** Accepted
**Horizon:** Later
**Outcome:** A connected layer uses its declared axis without borrowing another layer's scale.
**Dependencies:** Explicit resolved axis ownership and current multi-axis scale/layout contracts.
Start with a Cartesian chart containing one primary ordinary layer and one secondary conditioned
layer, linear axes, IDENTITY, GAP and LINEAR interpolation; no facets or stacking.

- [ ] **Secondary-axis conditioned LINE.** Resolve connections, symbols and captions through that layer's Y scale.
- [ ] **Secondary-axis conditioned zero-baseline AREA.** Include zero in its owning Y domain and render its strips.
- [ ] **Secondary-axis conditioned ribbon AREA.** Keep both bounds on one declared secondary scale.
- [ ] **Decide physical aspect with secondary axes.** Define which scale owns the physical unit ratio,
  how the other axis is mapped, and which combinations remain invalid.
- [ ] **Transposed fixed-aspect POINT with a secondary axis.** After that decision, implement only its
  accepted minimal point form. No connected marks, stacking, placement or intervals.

**Completion evidence:** Common evidence plus deliberately different primary/secondary domains,
unused declarations, correct axis labels and resize. The physical-aspect decision is a prerequisite
for its POINT increment; other transposed marks remain separately selectable.

#### Temporal and categorical aspect — semantics before implementations

**Status:** Exploring
**Horizon:** Later
**Outcome:** Authors can predict the physical spacing of discrete or time coordinates.
**Dependencies:** Explicit time units or category spacing, existing time/band scales and fitted layout.

- [ ] **Decide temporal physical units.** Define elapsed-time units, supported date/time kinds and
  timezone behavior using one representative report; retain rejection for unspecified combinations.
- [ ] **Transposed aspect POINT with temporal X and quantitative Y.** After that decision, implement
  one accepted time kind with IDENTITY, primary axes and no conditions, intervals, series or facets.
- [ ] **Decide categorical physical spacing.** Define what an aspect ratio means for one ordered
  category axis, including empty/singleton categories. Declining support is a valid recorded outcome.
- [ ] **Transposed aspect POINT with categorical X and quantitative Y.** Only if the spacing contract
  is accepted; one layer with IDENTITY and no conditions, intervals, series or facets.
- [ ] **Transposed aspect TICK with categorical X and quantitative Y.** Depends on the categorical
  contract; one ordinary layer with IDENTITY. Other mark/encoding forms remain rejected.

**Completion evidence:** Decision tasks record exact units/spacing and exclusions. Implementation
chunks use common evidence plus independent pixel-spacing oracles, reversal, resize, empty inputs
and the chosen temporal or category edge cases. LINE/AREA and mixed-type compositions are separate work.

#### Polar extensions — separate aspect and connected-path decisions

**Status:** Exploring
**Horizon:** Later
**Outcome:** Extend the current ARC-only polar slice only where a report establishes a concrete need.
**Dependencies:** The shipped polar/radial contract; new path marks require accepted angular
connectivity and wrap semantics before any condition support.

- [ ] **Decide polar physical aspect.** Define angular/radial units and plot fitting for an unstacked
  ARC example; decide whether a physical aspect option is useful at all.
- [ ] **One polar ARC physical-aspect form.** After acceptance, implement that exact unstacked ARC
  example with IDENTITY, no conditions, facets or custom radius bounds.
- [ ] **Decide a polar connected LINE form.** Specify base LINE geometry, angular wrap, gaps and
  source ownership. Polar currently accepts ARC only, so this is a new-mark decision first.

**Completion evidence:** Accepted decisions identify one implementable form or retain rejection.
The ARC increment uses common evidence plus independent angular/radial geometry and resize.
Polar connected LINE implementation and AREA forms are not commitments of these decisions; add
one narrowly scoped task only after the underlying geometry is accepted.

#### Geographic extensions — projection meaning before geometry expansion

**Status:** Exploring
**Horizon:** Later
**Outcome:** Make one geographic distance/aspect or route-condition behavior explicit and portable.
**Dependencies:** Existing server-resolved maps/routes and the bounded equirectangular/Mercator
projection contract. No new projection, provider or remote map-loading behavior.

- [ ] **Decide geographic physical aspect.** Distinguish projected-coordinate units from ground
  distance and specify behavior near projection limits using one representative map.
- [ ] **One geographic POINT physical-aspect form.** After acceptance, implement one existing
  projection, one point layer with IDENTITY and no conditions or facets.
- [ ] **Source-owned COLOR/OPACITY on one geographic LINE route.** Accept the route connection
  contract first, including gaps and antimeridian crossings; then implement one existing projection.
  Exclude placement, decorations, interpolation, AREA and multiple routes from the first increment.

**Completion evidence:** Decisions state the projection, units and exclusions. Implementation uses
common evidence plus an independent projection oracle and exact route endpoint/ownership checks.
Geographic AREA remains outside the currently supported mark set and requires its own design decision.

#### Logarithmic connected scales — explicitly decide whether to extend scope

**Status:** Exploring
**Horizon:** Later
**Outcome:** Decide whether a real report needs conditioned connections on logarithmic scales.
**Dependencies:** Positive-domain rules, connected null semantics and interpolation coordinate space.

- [ ] **Decide one logarithmic connected LINE form.** Compare raw versus display-space geometry and
  establish positive-value/null requirements. If accepted, create a separate task for one Cartesian
  LINE with linear X, logarithmic Y, GAP, LINEAR and IDENTITY. Do not inherit scalar AREA ZERO,
  ribbons, transposition or smooth curves as part of that decision.

**Common implementation completion evidence:** Matching Core/ChartSpec validation and explicit
negative cases for every excluded combination; authoring/designer round trips, lineage and LSP rename;
guarded wire compatibility; deterministic plan/SVG fixtures with independent geometry assertions;
browser and static PDF behavior; terminal and accessible fallback preserving semantic values;
resize/reversal and missing-data cases; and unchanged payload, render-time and bundle budgets.
Update the capability matrix and focused reference for only the accepted form. Finish that increment
before selecting the next; preserve all existing fixtures for earlier supported forms.

### Reporting & Presentation — Fixed-Canvas Report Pages

**Status:** Exploring
**Horizon:** Later
**Authoritative design:** [Page options](docs/reference/visuals-reporting/report/page.md#page-options-and-styling)
describe the existing screen-fit behavior.

**Problem and intended outcome:** Authors who need a fixed design aspect ratio could use
`FIT = 'CANVAS'` and `CANVAS_SIZE` to scale a whole grid uniformly to the available window.
The proposed default is 1280×720, with explicit dimensions and 16:9 or 4:3 presets.

**Why later:** Screen-fit page sizing shipped in v0.23.1. Fixed-canvas scaling needs its own design and resize tests.

**Boundaries and dependencies:** Keep the existing screen-fit behavior. Reuse the report grid
and resize lifecycle. A CSS transform is one option to evaluate.

**Delivery and acceptance:** Expose the fixed-size option and verify proportional scaling and
letterboxing at different viewport sizes. Confirm that tooltips, popups, and dragging use the
correct coordinates when the canvas is scaled.

### Reporting & Presentation — Remove the Headless-Browser PDF Exporter

**Status:** Accepted · **Horizon:** Next (the release after v0.24.0)

v0.24.0 deprecates `PDF_MODE = AUTO | HOSTED | BROWSER`, `HOST` and `BROWSER_PATH` and moved the ReportPlayer to `STATIC`: its AUTO path printed a blank page. In the next release remove those options from the parser, grammar and docs, and delete `BrowserReportPdfExporter` with its DevTools client and process handling. Moved back from TODO.md on 2026-12-01: v0.24.0 ships the deprecation, so removal cannot land
in this release. Size: S. Finish line: the deprecated options fail with a clear message naming
`PDF_MODE = STATIC`, and no browser-launch code remains.

### Reporting & Presentation — Client-Side 1:1 Chart Painter Coverage

**Status:** Incremental
**Horizon:** Later
**Authoritative design:** `ChartRenderPlan` / `ChartRenderPlanBuilder` (`src/ETL-SQL.Reporting/ChartRenderPlan.cs`)
and `rt-chart-painter.ts`, on the `ChartSpec` → `PlotPlan` boundary in [Reporting Architecture](docs/architecture/reporting.md).

**Implemented baseline (v0.24.0):** The browser paints BAR, HBAR, LINE, AREA, SCATTER, COMBO, PIE,
DONUT, WATERFALL, BOXPLOT, HEATMAP, FUNNEL and GAUGE 1:1 in CSS pixels in Portal, ReportPlayer,
Studio Preview and VS Code, with no `/layout` requests on resize. `nativeSvg` is no longer sent
when a `renderPlan` is present. The semantic card shell (`HEADER_POSITION`), CSS token cascade,
bookshelf horizontal collapse and `@container` KPI density shipped with it.
`PlotPlanSvgRenderer` remains authoritative for PDF, Markdown, offline export and golden tests.

**Remaining scope:** Forms that still fall back to server `nativeSvg`: SHAPE and OPACITY
encodings, offsets and range channels, JITTER/NUDGE positions, confidence areas, transposed charts
with reference rules or several bar layers, reversed axes, horizontal WATERFALL/BOXPLOT, notched and
violin boxplots, and stacked, faceted and geographic charts. Port one form at a time when a report
needs it. Evaluate an optional `<canvas>` mark layer only if a 50k+ point scatter/line fixture
requires it.

**Boundaries:** All GoG semantics stay in C#; the painter remains a stateless coordinate mapper.
MAP, SANKEY, SUNBURST, NETWORK and GANTT keep server SVG until demand justifies porting them.

**Acceptance evidence:** Per ported form: `ChartRenderPlanBuilderTests`, a Chromium geometry test
showing 1:1 fit and readable computed font sizes, preserved interaction and theme parity, and
unchanged `PlotPlanSvgRenderer` golden output.

### Presentation & Workspaces — Studio Authoring for Mobile Page Layouts

**Status:** Exploring
**Horizon:** Later
**Authoritative design:** [Page reference — `MOBILE_LAYOUT`](docs/reference/visuals-reporting/report/page.md)

The dialect already supports a separate small-screen layout per page:
`MOBILE_LAYOUT (STRUCTURE = ..., MAP (...), BREAKPOINT = <px>)` is parsed, compiled into the
manifest, and applied by the browser runtime below the breakpoint. Studio has no controls for it.
An author has to write the clause by hand and cannot see the result without resizing a browser.

**Why later:** Deferred on 2026-09-29 after the v0.20.0 dashboard audit. Analytics consumers work on
desktops, and deliberate mobile use of dashboards is rare. The script form covers the occasional
need, so a guided editor is not worth building ahead of demand.

**Boundaries:** Authoring only. No change to the `MOBILE_LAYOUT` grammar, the runtime breakpoint
behaviour, or native mobile applications. A hand-written clause must keep surviving designer edits
unchanged, as it does today.

**Dependencies:** The Studio page layout editor and the lossless designer patcher.

**Delivery slices:** (1) A mobile preview of the page at the declared breakpoint. (2) A guided editor
for the mobile grid that writes `STRUCTURE`/`MAP` from the desktop page's visuals. (3) Breakpoint
control and a warning for visuals the mobile layout leaves out.

**Acceptance evidence:** Designer round trips for pages with and without `MOBILE_LAYOUT`, and a
browser journey that authors a mobile layout and checks the rendered page at a narrow viewport.

### Presentation & Workspaces — ETL-SQL Studio (Report Studio, Script Editor, and Pipeline Studio)

**Status:** Incremental
**Horizon:** Next
**Scheduling:** v0.24.0 verified the Portal catalog paging and refresh work (ST45–ST46), hosted
client sign-in and execution (ST55–ST59), guided paginated parameter binding (R15) and paginated
detail rows and totals after reopening (R16). See the [changelog](CHANGELOG.md).
**Authoritative design:** [ETL-SQL Studio](docs/architecture/decisions/etl-sql-studio.md) and
[Portal ETL documents](docs/architecture/decisions/portal-etl-documents.md).

Studio shipped in v0.19.0 as an Alpha. It mounts in Portal and the self-installed WorkstationEditor
host, with the UI sandbox providing development coverage. Canvas ELSE authoring, task-field editing,
PARALLEL swimlanes, guided transforms, dashboard interactions, paginated bands and host-side recovery
drafts are implemented. v0.21.0 shipped Portal pipeline run, schedule, export/import and promotion
(ST04–ST11), private drafts (ST12–ST15), the beginner, reader, RLS and practice journeys (ST16–ST22,
ST21b), and the keyboard and zoom journeys (ST23–ST27). Those rows are retired. The remaining scope
is the backlog below; shipped details remain in `CHANGELOG.md` and the linked implementation contracts.

**Problem and intended outcome:** Studio helps users build ETL pipelines, reports and dashboards
while learning ETL-SQL. Visual helpers lead into confident script editing and remain available when
an author gets stuck. Support both production hosts without requiring VS Code or a TUI fallback,
including ordinary capability-scoped authors and readers. Learning must not require publishing or
administration rights.

**Why next:** ST03 beginner acceptance is the gate for the `/designer` cutover (OR09).
Completeness is measured by successful report and ETL journeys across both hosts, with visual helpers and code
editing working together. Once Studio is feature complete, it replaces the Portal's older designer
(`designer.html`); the owner confirmed this direction on 2026-11-04, and the timing is a separate
future decision. Mobile authoring
retains its separate Later horizon.

**Boundaries:** Preserve standard `.rptsql` and `.etlsql` scripts as the source of truth, surgical
parser/patcher edits, per-document state, caller identity and row-level security, bounded previews,
and policy-governed host drafts. Keep native SQL an explicitly labelled advanced escape hatch.
Do not add a vendor SQL builder, proprietary project format or browser-side secret persistence.

**Dependencies:** Shared typed authoring contracts, designer parser/patcher, CodeMirror workbench,
connection/schema discovery, report runtime, Portal catalog capabilities and leases, recovery drafts,
and Orchestrator execution and scheduling.

**Planning:** Use the [backlog sizing and readiness rules](#sprint-planning-for-backlog-tables).
Select individual IDs when this initiative is scheduled; task sizes exclude external waits.

#### Unified authoring experience and completeness criteria

Studio combines ReportBuilder visual authoring and WorkstationEditor code editing into one complete
authoring experience across desktop and Portal. Users familiar with Power BI, Tableau, SSRS, and SSIS
should be able to build useful reports and pipelines while learning the generated SQL. SQL remains
the authoritative artifact; visual helpers preserve hand edits. Host differences follow local files,
permissions, and execution boundaries. These components are foundations of Studio; retiring their
entry points is a separate future decision, not the measure of success.

**Working inventory:** [Studio authoring completeness](docs/architecture/decisions/studio-authoring-completeness.md).

| ID | Chunk and finish line | Depends on | Size |
| :--- | :--- | :--- | :--- |
| ST03 | **Unified beginner-experience acceptance pending.** Re-scored on 2026-11-29 after R15/R16: dashboards are Met for start and hand-off in both hosts, and the Portal ETL exercise is Met for start and run/repair. Still not accepted until ST60–ST64 close and ST16b observes a learner. [Assessment and host limits](docs/architecture/decisions/studio-beginner-acceptance-assessment.md) | ST16b, ST60–ST64 | S |
| OR09 | **Complete the `/designer` to `/studio/` cutover in Portal.** Once the Studio beginner/authoring completeness gate (`ST03`) passes, redirect `/designer` and `/designer/new` in Portal to `/studio/` so Report and Pipeline authoring share one workbench, draft/approval pipeline, and capability boundary. | ST03 | S |

#### Author, reader and beginner practice journeys

ST16/ST17 automated report sequences passed on 2026-10-11; the learner's own explanation is ST16b.
See [beginner report evidence](docs/architecture/decisions/studio-beginner-report-evidence.md).

ST16b is deferred, not scheduled: it waits on a person, not on engineering. Run it when someone new to
Studio is available — familiarity with SQL or another BI tool is fine. Until then no release claims a
learner-validated experience.

| ID | Chunk and finish line | Depends on | Size |
| :--- | :--- | :--- | :--- |
| ST16b | **Observed learner walkthrough — deferred until a learner is available.** One learner new to Studio does the report sequence and the ETL exercise in each host while an observer records, per step, what they did unaided and how they explained the generated SQL and the repair. Needs a person; automation cannot close it. [Script and record sheet](docs/architecture/decisions/studio-learner-walkthrough.md), not yet run. | ST16, ST17, ST21, ST22 | S |

#### Keyboard and assistive technology

| ID | Chunk and finish line | Depends on | Size |
| :--- | :--- | :--- | :--- |
| ST28 | **Portal screen-reader pass — deferred until needed (owner, 2026-10-17).** Needs a real screen reader; none is installed. [Groundwork and pass sheet](docs/architecture/decisions/studio-keyboard-assistive-evidence.md#screen-reader-pass-sheet-st28-st29). One named screen reader/browser combination completes the keyboard document journey with meaningful labels, errors and announcements; keep the observed transcript. | ST23 | M |
| ST29 | **Desktop screen-reader pass — deferred until needed (owner, 2026-10-17).** Record the same bounded journey in one supported desktop/browser combination. | ST24 | M |

#### Studio work already verified

The v0.21.0 audit closed the bounded execution, preview, recovery, delivery-budget, catalog,
large-document and guide tasks ST30–ST54. v0.24.0 extended the shipped paging and refresh
evidence (ST45–ST46). The remaining beginner acceptance gaps are tracked
above. [Closed TODO audit](docs/releases/v0.21.0-closed-todo-audit.md#2026-10-14-follow-up)

**Separate Later backlog:** [Mobile page-layout authoring](#presentation--workspaces--studio-authoring-for-mobile-page-layouts)
retains its own horizon. Its preview, grid editor and breakpoint/omitted-visual checks are three
separately selectable increments outside the remaining Alpha backlog.

**Shared completion evidence:** Each selected journey uses the named production host and intended
identity, real parser/patcher/execution responses, exact saved/reopened bytes and expected output.
Add focused regression evidence for defects found within that task. Preserve existing typed contracts,
asset sync, lint/type gates, isolation, draft policy and performance ceilings. Sandbox/source-pattern
checks alone do not certify a production-host journey. The ST03 assessment identifies which task IDs
must complete before the unified beginner experience can be accepted.

---

### Language Intelligence — Table-Valued Function Schemas and Join Diagnostics

**Status:** Exploring · **Horizon:** Later · **Design:** none yet (needs an ADR before work starts)

**Problem.** `SchemaValidationRule` treats `DIRECTORY`, `FILE_LIST`, `REMOTE_FILE_LIST` and `VALUES` as opaque scopes. That removed false table-not-found and column-not-found warnings, but it leaves gaps:

- An unqualified column that is missing from every ordinary table is not reported when the query also reads an opaque source, because the name could belong to the function's output.
- An alias qualifier that names no source (`wrong.PatientId`) is not reported, with or without a function.
- `JOIN ... ON` expressions are not checked against the sources in scope.

**Outcome.** A developer sees a warning for each of these when the answer is knowable, and sees no warning when it is not.

**Boundaries.** No schema is guessed. Output schemas come from the function reference or the connector, and `REMOTE_FILE_LIST` follows the named connector's columns, which differ from `DIRECTORY`. Qualified-column and physical-table diagnostics stay as they are.

**Slices.**

- Decision: where function output schemas are declared, and who owns drift between the declaration and the runtime result.
- Unknown alias qualifier and `ON` expression checks for physical tables and `#temp` tables, which need no schema inference.
- Declared schemas for `DIRECTORY` and `FILE_LIST`, then connector-derived schemas for `REMOTE_FILE_LIST`.

**Acceptance evidence.** `TableValuedFunctionSchemaDiagnosticsTests` gains one case per slice. The existing indeterminate case flips only for a function with a declared schema.

## Later Native Execution Work

These extend the v0.24.0 `EXECUTE` contract after the Next entries above. Each needs its decision
task before sizing is firm.

### Native Execution — Warehouse Query Telemetry

**Status:** Incremental
**Horizon:** Later
**Authoritative design:** [Execution Blocks](docs/reference/statements/execution-blocks.md).

**Baseline:** SQL Server `PRINT` (`InfoMessage`) and PostgreSQL `RAISE NOTICE` already reach the run
log, and each rowset carries the database's `RowsAffected`. (`@@ROWCOUNT` after a native block
shipped in NM01.)

**Problem:** Snowflake query IDs and BigQuery job IDs and bytes processed are not recorded, so
warehouse cost can't be traced to a statement.

**Outcome:** Warehouse runs record their query identity and cost in run telemetry.

**Boundaries:** Messages pass through log redaction and never reach Portal telemetry unredacted.

**Dependencies:** EX11.

| ID | Chunk and finish line | Depends on | Size |
| :--- | :--- | :--- | :--- |
| NM03 | **Warehouse query identity and cost.** Log and record the Snowflake query ID, and the BigQuery job ID and bytes processed, in run telemetry. Finish line: a live run on each warehouse shows them. | EX11 | S |

**Acceptance evidence:** the NM03 live runs.

### Native Execution — Local Key Sets in Remote Blocks

**Status:** Exploring
**Horizon:** Later
**Authoritative design:** none yet; NK01 produces it.

**Problem:** To filter a large remote table by a small local `#temp` key set, a script either pulls
the remote table or builds an `IN (...)` list by string concatenation, which invites injection.

**Outcome:** A remote block can filter by a local key set that is sent as a bound value. The first
slice sends one column as a single JSON array value, which each database parses natively
(`OPENJSON`, `json_array_elements_text`, `JSON_TABLE`, `json_each`, `FLATTEN`,
`UNNEST(JSON_EXTRACT_ARRAY(...))`). A later slice stages the rows into a remote temp table.

**Boundaries:** This sends local data to the remote system, so governance treats it as egress to
that connection, checked like a write, with row and byte caps. WHAT IF reports the row count, not
the values. No table-valued parameters: SQL Server needs a table type to exist on the server, and
no other connector has them.

**Dependencies:** NP02 (done; named values keep the block readable); NS02 for the staged slice.

| ID | Chunk and finish line | Depends on | Size |
| :--- | :--- | :--- | :--- |
| NK01 | **Egress policy and syntax (decision).** Which governance check applies, the default caps, and the syntax for binding a column as a JSON value. Finish line: decisions recorded here. | — | D |
| NK02 | **JSON key-set value.** Finish line: a block filtering by 1,000 local keys passes on SQLite and the four container databases; a set over the cap fails before any SQL is sent; a cookbook example. | NK01, NP02 | S |
| NK03 | **Staged remote temp table.** Create and load a temp table on a pinned session, dropped when the scope ends. Finish line: SQL Server and PostgreSQL tests, including cleanup after an error. | NK01, NS02 | M |

**Acceptance evidence:** the NK02 and NK03 tests and the governance check's test.

### Native Execution — Session Pinning Across Blocks

**Status:** Exploring
**Horizon:** Later
**Authoritative design:** none yet; NS01 produces it. Connectors already keep one connection
(`_transactionalConnection`) during an ETL-SQL transaction.

**Problem:** Outside a transaction, each block opens its own pooled connection, so a SQL Server
`#temp` or a PostgreSQL `TEMP` table made in one block is gone in the next. Only
`BEGIN TRANSACTION` keeps a connection, and holding a transaction open just for that is costly.

**Outcome:** A scope keeps one connection per named connection across blocks without a transaction.
Candidate syntax: `BEGIN SESSION src ... END SESSION`, or a connection option.

**Boundaries:**
- Parallel statements on a pinned connection are refused or serialized.
- The scope releases its connection on error, `RETURN` and cancellation.
- Session state (`SET ROLE`, `EXECUTE AS`, `search_path`) lasts across blocks inside the scope.
  Pooled connections reset it today, so this is documented, and governance can forbid pinning per
  connection.

**Dependencies:** none beyond the transaction support that already exists.

| ID | Chunk and finish line | Depends on | Size |
| :--- | :--- | :--- | :--- |
| NS01 | **Scope, coverage and Gateway (decision).** Syntax; behavior on Oracle (which does not join ETL-SQL transactions) and BigQuery (which needs its sessions API); behavior through the Gateway; the parallelism rule. Finish line: decisions recorded here. | — | D |
| NS02 | **Session scope.** Finish line: a SQL Server `#temp` and a PostgreSQL `TEMP` table made in one block are read in the next; a scope ended by an error returns its connection to the pool; parallel use fails with an error that says why. | NS01 | M |

**Acceptance evidence:** the NS02 container tests.

### Native Execution — Stream Large Rowsets into Targets

**Status:** Exploring
**Horizon:** Later
**Authoritative design:** none yet; NI01 produces it. MR02's rule that a failed block leaves every
target unchanged is kept.

**Problem:** Connectors yield rows in batches of 10,000, but the engine holds a block's rowsets in
memory until the block ends, so a large pushed-down extract is limited by engine memory.

**Outcome:** Rows reach the target as they arrive, and a failed block still leaves every target
unchanged.

**Boundaries:** Buffering stays the default. Streaming loads into staging and swaps it in at the end,
because the last-rowset rule only knows which rowset is last when the reader finishes. A database
target needs a staging table, so it gets its own slice.

**Dependencies:** MR02 and EX09.

| ID | Chunk and finish line | Depends on | Size |
| :--- | :--- | :--- | :--- |
| NI01 | **Measure and design (decision).** Measure memory for a one-million-row block, check whether `InMemoryDataSource` spills past `MaxInMemoryBatches`, and propose the staging-and-swap design. Finish line: measurements and a proposal with an estimate. | — | D |
| NI02 | **Stream into a `#temp` target.** Finish line: peak memory for the one-million-row block stays within the target NI01 sets; a failure after the first batch leaves the target unchanged. | NI01, MR02, EX09 | M |
| NI03 | **Stream into a database target.** Finish line: the same tests with a SQL Server and a PostgreSQL target. | NI02 | M |

**Acceptance evidence:** the NI01 measurements and the NI02 and NI03 tests.

---

## Platform, SaaS, and Governance

### Security — Crypto Agility and Strong Symmetric Defaults

**Status:** Accepted
**Horizon:** Next
**Authoritative design:** none yet. Evidence and starting design:
[Post-Quantum Cryptography Readiness Audit](docs/architecture/decisions/post-quantum-readiness-audit.md)
(accepted 2026-12-03). CR08 writes the ADR.

**Problem:**
- The hash in every key derivation and MAC is fixed at SHA-256 with no setting. This covers `ENC:`,
  `ENCRYPT FILE ... PASSWORD`, `MACHINE:`, `km1:`, snapshots, spill and backups.
- The one place that offers SHA-512 is the connection-level `ALGORITHM` with `ENCRYPT = PASSWORD`
  (`EncryptionOptions.cs:59-70`). It changes only PBKDF2, and the file does not record it. A file
  written with `ALGORITHM = SHA512` therefore opens only with the same option, and otherwise fails
  as "wrong password".
- SHA-384 is not offered at all.
- Formats carry no algorithm identifier, so every future change needs a new magic string.

**Outcome:**
- New encrypted data uses the strongest standard settings by default: AES-256 with SHA-512-based
  HKDF, HMAC and PBKDF2 (owner decision, 2026-12-03: set the default high once).
- Every new format records its algorithm suite and key id in authenticated data, so decryption never
  needs a matching setting.
- A user can choose SHA-256, SHA-384 or SHA-512 for what they write. Existing data stays readable.

**Why Next:** It is the foundation the post-quantum entry builds on, and it fixes the hidden-algorithm
trap.

**Boundaries:**
- AES stays at 256 bits, the largest AES key size.
- No change to identifiers that must match outside systems: SSH host-key fingerprints, certificate
  thumbprints, and vendor-published checksums.
- No forced re-encryption of existing data; old formats remain decrypt-only.
- PBKDF2 iteration counts for SHA-512 are set from a measurement, not assumed.

**Dependencies:** CR06 (distinct envelope prefixes).

| ID | Chunk and finish line | Depends on | Size |
| :--- | :--- | :--- | :--- |
| CR08 | **Suite registry, `Security:CryptoProfile`, inventory and ADR.** A code table of algorithm suites with ids. A `Security:CryptoProfile` setting (`Commercial` default; `CommercialHybrid`, `Cnsa2` reserved) that signed organization policy can raise but not lower. A read-only `etl-sql crypto inventory` that counts stored values by format and suite. An `IsSupported` probe for ML-KEM and ML-DSA in diagnostics. An ADR for the envelope layout, suite ids, AAD contents and downgrade rules. Finish line: registry round-trip tests; a policy that tries to lower the profile is refused; an inventory snapshot test over fixtures of every current format. | CR06 | M |
| CR09 | **Self-describing formats with SHA-512 defaults.** New versions of `ENC:`, password-encrypted files, `MACHINE:` strings and provider envelopes record their suite. Defaults: HKDF/HMAC-SHA-512 and PBKDF2-HMAC-SHA-512 (iteration count from a measured benchmark, at least the OWASP figure). `ALGORITHM = SHA256 \| SHA384 \| SHA512` selects what is written; reading takes the suite from the data. All current formats still decrypt. Finish line: every format writes the new version by default and round-trips; the legacy fixtures still decrypt; a file written with `ALGORITHM = SHA512` decrypts without the option; a tampered suite field fails; a benchmark records PBKDF2 cost per value; `BREAKING_CHANGES.md` notes that older engines cannot read the new versions. | CR08 | M |

**Acceptance evidence:** CR08–CR09 finish lines, and the ADR.

### Security — Post-Quantum Key Exchange and Signatures

**Status:** Exploring
**Horizon:** Next
**Authoritative design:** none yet. Evidence and starting design:
[Post-Quantum Cryptography Readiness Audit](docs/architecture/decisions/post-quantum-readiness-audit.md)
§5. CR08's ADR covers the shared envelope.

**Problem:**
- Four uses depend on RSA or ECC, which a large quantum computer breaks:
  - KEYFILE file encryption (RSA-OAEP, `CryptoUtils.cs:434-615`).
  - PGP file exchange and tenant bundles (RSA OpenPGP).
  - Organization-policy signatures (RSA-PSS, `EnterprisePolicyRuntime.cs:48-109`).
  - The Gateway workload proof (ECDSA P-256, `GatewayBroker.cs:164-194`).
- Files encrypted with them today can be recorded now and decrypted later, and cannot be fixed after
  they are sent.

**Outcome:**
- New KEYFILE output and tenant bundles use ML-KEM-1024 (FIPS 203).
- Policy and Gateway signatures use ML-DSA-87 (FIPS 204).
- An operator can choose a profile that meets CNSA 2.0 for National Security System deployments.
- Old files keep decrypting, and old signatures keep verifying until policy says otherwise.

**Why Next:** Recorded-now risk grows with every file sent. Defaults use the highest security
category (ML-KEM-1024, ML-DSA-87) so they do not need raising later.

**Boundaries:**
- Standard constructions only: no home-made primitives or hybrid combiners.
- No FIPS 140-3 or CNSA 2.0 claim without CMVP evidence for each deployment target.
- TLS key exchange stays with the OS and proxies; ETL-SQL documents it and does not configure it.
- External identity providers and cloud SDKs follow their vendors.

**Dependencies:**
- CR08 and CR09.
- .NET 10 `MLKem` (stable) and `MLDsa` (experimental, SYSLIB5006).
- OpenSSL 3.5 or later on Linux images, or a Windows build with PQC. There is no PQC in .NET on
  macOS, so the `Cnsa2` profile fails closed there.

**Open decisions:**
- Whether CNSA 2.0 / National Security Systems is a target market.
- Accepting a scoped SYSLIB5006 suppression.
- Dual independent signatures (recommended) versus composite ML-DSA, which is still a draft.
- Re-confirm the CNSA 2.0 dates (sources give 2031 or 2033), RFC 9980 and the NIST IR 8547 status
  from primary sources.

| ID | Chunk and finish line | Depends on | Size |
| :--- | :--- | :--- | :--- |
| CR11 | **KEYFILE v3 with ML-KEM-1024.** The `ETLX` v3 envelope: suite and key id in AAD, framed AES-256-GCM with a final flag, and a capped KEM-ciphertext length. Encrypt with ML-KEM-1024 where supported; the old `ETLSQLSSH2` stays decrypt-only. Add `etl-sql crypto rewrap`. Finish line: round-trip in the Linux OpenSSL 3.5 lane (skipped with a stated reason elsewhere); each header field tampered fails; a suite below the profile minimum is refused; old fixtures still decrypt; rewrap is idempotent and checkpointed. | CR09 | M |
| CR12 | **Policy signatures v2 (decision, then build).** A length-prefixed signing payload with a context string. Signatures are RSA-PSS (≥3072) plus ML-DSA-87, both required once the enrollment's `minimumSignatureSuite` is raised. The enrollment holds a key set for rotation. Finish line: a decision record on SYSLIB5006 and dual vs composite; then dual-sign verify, removing either signature fails after the minimum is raised, payload-ambiguity cases, and a rotation journey test. | CR08 | D + M |
| CR13 | **Gateway proof with ML-DSA-87.** Sign a context string, tenant and gateway ids, the challenge and a TLS exporter value instead of the raw challenge. Finish line: a challenge relayed from another session fails; wrong context fails; ECDSA gateways keep working until policy requires ML-DSA. | CR12 | S |
| CR14 | **Post-quantum OpenPGP (decision).** Verify RFC 9980 support in BouncyCastle C# and PgpCore, and interoperability with GnuPG or Sequoia. Finish line: a recommendation (PgpCore, BouncyCastle directly, or CMS) with an estimate, and interop vectors committed as test data. | CR01 | D |
| CR15 | **`Cnsa2` profile.** New envelopes use only ML-KEM-1024, ML-DSA-87, AES-256 and SHA-384/512. The profile fails closed where the platform lacks support. A deployment guide covers OS FIPS modules, TLS and SSH settings, and how to collect CMVP evidence. Finish line: a profile matrix test showing every new envelope's suite is CNSA-listed, a fail-closed test, and the guide. | CR11, CR12 | M |

**Acceptance evidence:** CR11–CR15 finish lines, and decision records for CR12 and CR14.

### Remote File Operations — Approved Remote Commands

**Status:** Exploring

**Horizon:** Later

The v0.23.0 RT11 proposal recommends revisiting approved SSH commands when a deployment
requires them. Remote copy, tree sync and transfer verification are already available.
[File operations reference](docs/reference/file-operations/README.md)

**Decision proposal — RT11 (2026-11-23, awaiting owner decision):**
- *Verified current state:* `SftpConnector` already uses `SSH.NET` (`Renci.SshNet`), and `CREATE TOOL ... EXECUTABLE` (`ToolCatalog.cs`, `ExecuteToolStatementHandler.cs`) models allow-listed local execution with timeouts and path guards.
- *Risk & trust rules:* Arbitrary remote shell execution (`EXECUTE ssh BEGIN ... END`) conflicts with ETL-SQL's Zero-Trust model (shell injection, lateral movement, un-auditable side effects). If remote SSH command execution is ever shipped, it must enforce: (1) host-admin-only command templates in `appsettings.json` (template ID, fixed executable, typed argv slots, no `sh -c` shell interpolation); (2) mandatory pinned `HOST_KEY_FINGERPRINT` (no unpinned opt-out) and key-only auth; (3) hard timeout + bounded stdout/stderr capture; (4) `SET WHAT_IF ON` reporting template ID and redacted arguments without connecting; (5) structured audit logging (identity, host, template ID, exit code, duration); and (6) disabled in Shared SaaS / multi-tenant profiles.
- *Recommendation & estimate:* **Reject / defer** unless a concrete enterprise deployment cannot use SFTP + API/Webhook/remote scheduler. If approved later: **`M–L` (~3–4 days)**, zero new NuGet dependencies (reuses `SSH.NET`).

### Database Connectors — Vault Credentials and Warehouse Connectivity

**Status:** Exploring

**Horizon:** Later

The DB08 and DB11 proposals were recorded in v0.23.0. Each needs a deployment use case
and an owner decision before implementation. [Database connector reference](docs/reference/connectors/databases/README.md)

**Decision proposals (2026-11-23):**

- **DB08 — Vault-backed `SECRET:` credential providers (2026-11-23, awaiting owner decision):**
  - *Verified current state:* `ISecretProvider` (`SecretProviders.cs`) already abstracts `SECRET:<name>` resolution across `EnvironmentSecretProvider`, `OsSecretStoreProvider`, and HTTP vault providers; `Directory.Packages.props` already includes `Azure.Core`/`Azure.Identity` (via `Microsoft.Data.SqlClient.Extensions.Azure`) and `AWSSDK.Core` (via `AWSSDK.S3`), but neither `Azure.Security.KeyVault.Secrets` nor `AWSSDK.SecretsManager` is referenced.
  - *Trust rules:* (1) **Host-configured only** via `appsettings.json` (`Governance:Secrets`), never script-selectable or per-connection (prevents SSRF/exfiltration to attacker vaults); (2) **Caching & rotation:** short TTL in-memory cache (default 5 min, zero disk/snapshot persistence) with refresh on auth failure; (3) **Audit & logging:** log secret name, provider, correlation ID, and outcome (`Resolved`/`NotFound`/`Denied`) — never secret values or raw payloads.
  - *Dependency cost (§11):* `Azure.Security.KeyVault.Secrets` (MIT, reuses `Azure.Core`/`Azure.Identity`) and `AWSSDK.SecretsManager` (Apache-2.0, reuses `AWSSDK.Core`).
  - *Recommendation & estimate:* **Approve** host-configured `AzureKeyVaultSecretProvider` (**`M`, ~2 days**) and `AwsSecretsManagerSecretProvider` (**`M`, ~2 days**) as `ISecretProvider` implementations when a target cloud deployment requests them (no script syntax changes).

- **DB11 — Native Databricks / Redshift connectors vs `ODBC` (2026-11-23, awaiting owner decision):**
  - *Evidence:*
    - **Redshift:** Wire-compatible with PostgreSQL in part, but the `POSTGRES` connector is **not verified** against it (review correction, 2026-11-24): it never sets Npgsql's `ServerCompatibilityMode.Redshift`, so Npgsql's type loading can fail on connect, and every cross-source write goes through `COPY ... FROM STDIN`, which Redshift does not support. Reads and `EXECUTE ... BEGIN ... END` might work once the mode is set; writes would need S3 staging plus Redshift `COPY ... FROM 's3://...'` or multi-row `INSERT`. `ODBC` works today with the Amazon driver but loads row by row.
    - **Databricks SQL:** `ODBC` requires installing and configuring the Simba/Databricks ODBC driver on every Windows/Linux host, flattens `STRUCT`/`ARRAY`/`MAP` types to strings, and only writes row-by-row `INSERT`. Databricks exposes the **SQL Statement Execution REST API v2** + Unity Catalog Volumes upload over plain `HttpClient` + `System.Text.Json` (zero new NuGet packages, zero native OS driver install).
  - *Recommendation & estimate:* **Reject a separate native `REDSHIFT` connector for now**; if Redshift is prioritized, add a `POSTGRES` Redshift mode (sets the Npgsql compatibility mode, refuses `COPY FROM STDIN` writes with a message pointing to S3 staging, plus a container-free test against a recorded handshake or a real cluster) — `S–M`, ~1–2 days, not the 0.5-day cookbook-only estimate; **Propose native `DATABRICKS` connector (`L`, ~4–5 days)** over the REST Statement Execution API when a Databricks deployment is prioritized, keeping `ODBC` as the interim bridge.

### Orchestrator — Configurable Automatic Crash Recovery Policy

**Status:** Exploring

**Horizon:** Later (provisional v0.25.0). Tracked in [#288](https://github.com/etl-sql/ETL-SQL/issues/288).

**Problem.** After a crash or lost worker, hosted and scheduled runs default to manual recovery
whenever their outcome cannot be positively established. Data engineers have no explicit way to
authorize automatic recovery where it is safe, or to forbid it where it is not.

**Outcome.** A recovery policy with manual recovery as the default. Automatic recovery needs
explicit authorization and stays subject to proven safety, retry limits and security policy.
Administrator restrictions bound job-level preferences, and a lower level never overrides a
higher-level prohibition. `MANUAL`, `RETRY` and `RESUME` are conceptual options, not approved
syntax.

**Boundaries.** Disabling recovery never disables rollback, cleanup or ordinary error handling.
Diagnostics stay disclosure-safe. The policy does not relax the v0.24.0 manual-recovery-first
behavior. It must reconcile with job `MaxRetries` and section-label checkpoint resume.

### Orchestrator — Business Schedule Visibility

**Status:** Exploring

**Horizon:** Later

**Problem.** Business stakeholders often ask when a job runs or why it hasn't run yet. Example: a
vendor file goes out Tuesdays at 9:00 AM, and someone asks on Monday why it hasn't been sent.
Right now an operator has to answer that by hand. The `OrchestratorViewer` role is read-only, but
it covers every job and shows operator detail (scripts, metrics, logs), so it is the wrong grant for
a business user.

**Outcome.** A business user who has been granted a job, directly or through a group, can open a
read-only Portal page. It lists only the jobs granted to them, with:
- the schedule in plain language and in the viewer's time zone ("Every Tuesday at 9:00 AM CT")
- the next run time, or a clear "paused" / "disabled" state
- recent runs with start time, outcome and duration

They can answer "when does it run, and did it run?" without asking anyone.

**Verified current state (2026-11-30).** Orchestrator objects already support per-object grants
(`OrchestratorObjectGrant` in `IOrchestratorAuthorizationStore.cs`). Grants go to a `User`, `Group`
or `Service` principal, with `Read` as the lowest permission. `IJobCatalogStore` and
`IJobHistoryStore` already hold schedules and run history. The `OrchestratorAccess` policy is
role-based (`Admin`, `OrchestratorManager`, `OrchestratorViewer`), so a user with only an object
grant has no Portal path to the job today.

**Boundaries.** Read only: no run-now, pause, edit or override. The page never shows script text,
connection names, parameters, error detail or logs, only a coarse outcome (Succeeded / Failed /
Running / Skipped). Holding an object `Read` grant does not unlock the operator Orchestrator pages.
Tenant isolation and ACL-by-group rules ([permissions](docs/administration/portal/permissions.md))
apply unchanged.

**Dependencies.** Existing Orchestrator object grants, Portal group membership, job catalog and
history stores.

| ID | Task | Depends | Size |
| :--- | :--- | :--- | :--- |
| BV01 | **Decide the access shape.** Owner leaning (2026-11-30): a new `ScheduleReader` role, assigned to groups, gates the page, and per-job `Read` grants decide which jobs appear. This matches the role-plus-ACL split in [portal.md](docs/architecture/portal.md#role-based-authorization). Confirm that, or record why an object `Read` grant alone is enough. Decide the redacted run-summary contract (which fields, which failure wording) and whether jobs get an optional business-facing display name and description. Output: ADR or recorded decision. | — | D |
| BV02 | **Grant-scoped schedule API.** A Portal endpoint that returns only the caller's granted jobs, with the plain-language schedule, next run and last N redacted runs. Tests prove that ungranted jobs, other tenants and operator-only fields never appear. | BV01 | S |
| BV03 | **"My scheduled jobs" Portal page.** A read-only list and detail view in the viewer's time zone, reachable from navigation for users with any granted job. Includes accessibility and mobile-width checks. | BV02 | S–M |

**Acceptance evidence.** A business user in a group granted `Read` on one job sees that job's next
Tuesday 9:00 AM run and its last runs, sees no other jobs, and cannot reach scripts, logs or any
mutating action. This is covered by API and UI tests.

### Agent Readiness — Make ETL-SQL the Tool Coding Agents Pick for Data Work

**Status:** Exploring

**Horizon:** Later

**Authoritative design:** No architecture accepted. Drafts:
[`etl-sql` agent skill](tools/agent-skills/etl-sql/SKILL.md) and
[agent benchmark task list](docs/benchmarks/agent-benchmark-tasks.md). Product intent is already
in [GOALS.md](GOALS.md) ("give developers and agents access to the same language reference,
diagnostics, and ways to run and test scripts").

**Problem and intended outcome:** Coding agents default to Python or DuckDB for data work because
that syntax is in their training data and nothing in their context suggests otherwise. Agents
don't choose tools; people install them, and agents use what's in context. The outcome: when ETL-SQL
is installed, an agent can find it, write correct scripts without guessing syntax, validate and dry
run them, and hand back a short reviewable script. The pitch to people is safety and
reviewability: quarantine, `WHAT_IF`, lineage, and a 25-line diff. Token savings are not the pitch.
Any adoption gain is a bonus. The usability fixes pay off for human users either way.

**Current baseline:** `--json` on `run`, `test`, `scan`, `doctor` and `etl-sql-report build`;
documented exit codes; `MOCKDB()`; the full reference corpus (also embedded in the language
server). AR01 shipped the [`etl-sql` agent skill](tools/agent-skills/etl-sql/SKILL.md) (`etl-sql skill`
and `etl-sql skill --install <dir>`, with examples run in CI) and a generated root `llms.txt`.
Not present: an MCP server, a public skill listing, `llms-full.txt`, a CLI `lint` command, or a
CLI syntax lookup.

**Why later:** Doesn't block v0.24.0 or any launch gate. AR02 can be picked up anytime. AR04 onward should wait for AR02's results.

**Boundaries:** No hosted LLM, chatbot, or token billing. No second execution engine: npm, MCP and
other wrappers call the existing binary. The MCP server must not bypass the Zero-Trust sandbox,
path policy, secret redaction or `WHAT_IF`, and it starts read-only by default. No published
performance or token claims without AR02-grade evidence.

**Dependencies:** Self-contained per-platform release binaries for AR05 and AR06. Docker for the
benchmark's Postgres fixture.

| ID | Chunk and finish line | Depends on | Size |
| :--- | :--- | :--- | :--- |
| AR02b | **Run the benchmark privately.** Run arms A–D across three agents at five runs each, triage every Arm D failure by cause, and write the go/no-go note. Run time and agent account access are recorded separately from engineering effort. Harness: [`tools/agent-benchmark/`](tools/agent-benchmark/README.md). Before the first run: install the DuckDB CLI and run the arm B starters for AB07 and AB08 once (AR02a could not), and build every run's workspace with `prepare_run.py`. AB04's checker confirms a preview file and a visible guard, not that the preview ran before the delete; confirm that order from each run's transcript. Moved back from TODO.md on 2026-12-01: it needs about 480 agent runs (3 agents × 4 arms × 8 tasks × 5 runs) on the owner's agent accounts, which this sprint cannot fit. | AR02a (done) | S engineering, plus run time |
| AR03 | **Fix CLI friction found in AR02 (the AR02b runs).** Likely candidates: a structured JSON event for errors (today `run --json` prints execution errors as plain text between JSON lines), creating the `QUARANTINE TO` target even when no row fails (today a later read errors with `Unknown source`), an `etl-sql lint <file> --json` command (today `LINT` is only a statement), `etl-sql ref <keyword>` backed by the embedded reference, and error messages that name the fix. Scope each fix as its own task once AR02 names it. | AR02 | M |
| AR04 | **Decide on MCP.** Bounded proposal for a thin stdio MCP server exposing `ref`, `lint`, `what_if`, `scan`, and `run` over the existing binary: tool contracts, read-only default, an approval step before mutating runs, and how sandbox and redaction carry over. Output: an ADR or a recorded decision not to build it. | AR02 | D |
| AR05 | **Build the MCP server** per AR04, with tests proving secrets never appear in tool output and mutating tools refuse to run without approval. | AR04 | M |
| AR06 | **Distribution for agents.** An `npx` launcher that downloads a verified per-platform binary (checksum-pinned to the release) and forwards to `etl-sql mcp` or the CLI. Evaluate `dotnet tool` and winget in the same task; ship only the channels that are worth maintaining. | AR05 | M |
| AR07 | **Listings and launch.** Publish the skill and list the MCP server in the official MCP Registry and the main catalogs. Publish benchmark results with full evidence, losses included, and record demo walkthroughs from AR02 runs. | AR02, AR06 | S |

**Acceptance evidence:** AR02's recorded runs, published per the
[benchmark publication rules](docs/benchmarks/agent-benchmark-tasks.md#publication-rules); a
skill whose examples run in CI; and for AR05, tests covering redaction and approval gating. If
AR02 shows no advantage over DuckDB, retire AR04–AR07 and keep only the AR03 fixes.

### Product Coverage — Measure the Need for External ETL Tools

**Status:** Exploring

**Horizon:** Later

**Authoritative design:** No new architecture accepted; use the current
[syntax index](docs/syntax-index.md), [file operations](docs/reference/file-operations/README.md),
[connectors](docs/reference/connectors/README.md) and [function reference](docs/reference/functions/README.md).

**Problem and intended outcome:** Built-in file handling, transfers, APIs, transformations,
validation and orchestration plausibly cover most traditional SSIS script-task needs. The review's
80% estimate is a hypothesis, not measured parity. Establish which recurring tasks still force users
to request an external tool and choose small built-in additions from demonstrated demand.

**Why later:** Coverage measurement does not block the security fixes and should use real workflow
examples, not a feature-count target. **Boundaries:** No general-purpose scripting runtime, promise
to replace every SDK, or automatic implementation of the remaining 20%.

**Dependencies:** A representative, sanitized set of prior ETL/SSIS script tasks or approved-tool
requests, plus the existing capability references and focused tests.

| ID | Chunk and finish line | Depends on | Size |
| :--- | :--- | :--- | :--- |
| XC01 | **Measure coverage and rank actual gaps.** Classify representative tasks as built-in, composable with built-ins, or external-required; prove representative mappings with runnable fixtures. Record sample size, task frequency and effort weighting separately. Produce a short ranked proposal for recurring gaps; specialized SDKs, formats, OCR/ML and OS administration may remain approved external tools. | Sanitized workflow sample | D |

**Acceptance evidence:** Publish the sample definition and reproducible task mappings, distinguish
functional correctness from operational suitability, and report the observed coverage without
claiming universal SSIS parity. Schedule any resulting feature separately.

### SaaS Operations — Shared Lifecycle, Metering, and Hosted Launch Evidence

**Status:** Incremental
**Horizon:** Launch Gate
**Scheduling:** Sandbox metering (SA03–SA05, SA31) and the Shared transition selection (SA06) are
done (see the changelog). Implementation and certification remain launch-gate backlog for the corresponding
hosted-production claims.
**Authoritative design:** [SaaS Tenant Isolation Architecture](docs/architecture/saas-tenant-isolation.md), [Deployment Profile Certification](docs/administration/platform/deployment-profile-certification.md), and [Provider-Neutral Fault Certification](docs/architecture/decisions/provider-neutral-fault-certification.md)

Managed Dedicated and Shared SaaS profile lanes have passed their topology-specific isolation gates,
and more of the operational closure has landed than this entry previously claimed: the Gateway,
storage and scheduler metering producers all write to the tenant ledger with their connector class,
and queued admission is reconciled after scheduler-process loss by
`SandboxAdmissionReconciliationService`. What remains is sandbox measurement and failure/recovery
evidence, certified Shared lifecycle transitions, and physical runtime and hosting evidence bound to
production claims. Scheduled sandbox attempts already carry
CPU, process peak-memory and spill-I/O counters through the CLI completion envelope into the
Scheduler ledger event. That existing wiring is the baseline for SA01–SA05.

**Why launch gate:** Contract and deterministic-adapter evidence proves product invariants, but it
does not prove an untested hardened runtime, cloud service, HA topology, or production region. Those
claims must be bound to the provider and candidate commit that actually ran them.

**Boundaries:** Do not reopen the passing Shared hostile-isolation profile or infer a Shared
transition from Managed Dedicated evidence. Provider-specific fault activation stays behind the
provider-neutral contract. Metering remains observational and cannot become an execution-policy or
authorization input.

**Dependencies:** The Shared tenant lifecycle saga, ledger-backed sandbox admission, immutable
scheduler workload identity, object-native artifact storage, tenant metering ledger, hardened
sandbox provider, production canaries, HA soak tooling, and release claims index.

**Planning:** Use the [backlog sizing and readiness rules](#sprint-planning-for-backlog-tables).
Select individual IDs when this initiative is scheduled; task sizes exclude external waits.

**Scope for every hosted task:** Instantiate an ID for one named topology, runtime/provider version,
region and candidate configuration. Passing one instance does not certify other providers, regions
or topologies. SA12 records the selected instance and infrastructure prerequisites before physical
work is estimated. Missing prerequisites mean pending work. Soak and certification run durations are
calendar time in addition to the engineering size below. Repeat the relevant tasks as separate
instances when another topology is selected.

#### Shared lifecycle transitions — one journey per task

Routes, fixtures, the unsupported list and the portable/host-owned boundary are fixed by
[SA06](docs/architecture/decisions/sa06-shared-lifecycle-transitions.md). Each fixture is two tenants (A, B) in
SQLite stores; PostgreSQL is a separate later instance. SA07, SA08, SA09, SA10a, SA10b, SA11, SA32 and SA35 are done (see the changelog).

| ID | Chunk and finish line | Depends on | Size |
| :--- | :--- | :--- | :--- |
| SA12 | **Select one hosted evidence target.** Pin topology, provider/runtime versions, region, image digest, database/artifact providers and access prerequisites; declare fault fixtures, soak duration and measurable claim limits. Produce per-task estimates. | — | D |
| SA13 | **Publish Shared transition evidence through the runner.** Register only supported completed transition fixtures; emit topology-specific claim rows and fail missing/skipped/dirty evidence. Uncovered transitions remain NotCertified. | SA07–SA11 (SA10a/SA10b) for selected supported routes | M |

#### Physical hardened runtime

| ID | Chunk and finish line | Depends on | Size |
| :--- | :--- | :--- | :--- |
| SA14 | **Provision one pinned hardened target.** Prepare the selected runtime and worker image, verify required controls and record reproducible setup. Standard container evidence cannot satisfy the hostile-tenant claim. | SA12 | M |
| SA15 | **Certify one physical hardened runtime.** Run the existing lifecycle/isolation fixtures on that target and retain version/digest-bound hostile negative evidence and clean teardown. No inference from deterministic adapters. | SA14 | M |

#### Physical fault activation — one scenario per task

| ID | Chunk and finish line | Depends on | Size |
| :--- | :--- | :--- | :--- |
| SA16 | **Process/worker loss.** Activate one real loss point, run the catalog's required repetitions and retain safe outcome/checkpoint evidence. | SA12, SA15 | M |
| SA17 | **Lease expiry/fencing race.** Activate the selected target's real race and prove stale owners cannot commit alongside a new owner. | SA12, SA15 | M |
| SA18 | **Database disconnect.** Activate one physical provider disconnect and prove explicit failure/recovery with no silent loss. | SA12, SA15 | M |
| SA19 | **Partial artifact operation.** Interrupt one physical write and prove that partial state cannot masquerade as a committed artifact. | SA12, SA15 | M |
| SA20 | **Storage outage.** Make the selected storage provider unavailable and verify visible failure/recovery under the existing operation contract. | SA12, SA15 | M |
| SA21 | **Network partition.** Partition one declared authority path and prove single mutation authority and bounded recovery. | SA12, SA15 | M |
| SA22 | **Duplicate delivery.** Repeat one real workload delivery and prove at most one committed result for its operation identity. | SA12, SA15 | M |
| SA23 | **Clock skew.** Activate one declared physical clock-skew fixture and prove the lease/fencing invariants. Do not perturb unrelated shared hosts. | SA12, SA15 | M |
| SA24 | **Disk exhaustion.** Fill only the isolated test capacity declared in the fixture and prove failure, cleanup and safe retry eligibility. | SA12, SA15 | M |

Each fault task must implement or verify its physical provider action and emit the unchanged
provider-neutral evidence contract. Adapter-only tests do not close it. Use the runner's required
repetitions and checkpoint rules. If SA12 finds a missing provider-control capability, create and
estimate that prerequisite before assigning the affected M-sized task.

#### HA, soak, canary and final claims

| ID | Chunk and finish line | Depends on | Size |
| :--- | :--- | :--- | :--- |
| SA25 | **One topology failover drill.** Lose one active node during the declared workload and prove lease fencing, output continuity or explicit safe failure, and measured recovery within the stated claim. | SA12, SA15; relevant completed fault tasks | M |
| SA26 | **One declared soak run.** Execute the pinned workload/duration, retain raw resource and correctness measurements, and evaluate the predefined pass criteria. Run duration is separate calendar time. | SA25 | M |
| SA27 | **One canary rollout/rollback drill.** Upgrade one permitted canary, verify drain and workload results, then exercise rollback/stop on a failed health check without lowering isolation. | SA12, SA15 | M |
| SA28 | **One clean-candidate evidence closure.** Re-run and validate every required selected-target lane against the exact clean candidate commit; hash/link complete bundles and reject stale, dirty, missing or skipped proof. Engineering estimate excludes execution time. | SA05, SA13 for claimed Shared routes, SA15–SA27 for the target claims | S |
| SA29 | **Reconcile one hosted claim set.** Align the claims index, operator guidance and release wording with that target's actual evidence; list unsupported topologies/transitions/regions explicitly. | SA28 | S |

#### Small pickup options for sprint planning

Select one track or a capacity-sized subset. Physical work is ready only after SA12 records access,
provider controls and revised estimates. These engineering ranges exclude provisioning waits and
run durations; tasks may span calendar sprints even when implementation is small.

| Outcome | Select first | Initial engineering range | Follow-on work |
| :--- | :--- | :--- | :--- |
| Establish one Shared transition | Done: SA07, SA08, SA09, SA10a and SA10b (with SA06, SA11, SA32 and SA35) | — | Register the SA07 through SA11 routes with SA13. |
| Establish one physical hardened target | SA12, SA14, SA15 | 7–12 days | Select individual fault scenarios SA16–SA24 after checking provider prerequisites. |

**Shared completion evidence:** Verified tenant partitioning and idempotent measurements;
positive and hostile-negative transition outcomes with continuity/rollback artifacts; physical
provider actions, exact versions and complete fault observations; validated HA/soak/canary reports;
and a claims index bound to the same clean candidate commit. Shared evidence must name Shared.
Managed Dedicated results cannot close Shared tasks, and a passed profile does not certify an
unexecuted lifecycle transition. Deterministic contract evidence remains useful development proof.
