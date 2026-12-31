# ETL-SQL: AI Agent Instruction Manual

**ETL-SQL** is the script-first, SQL-first language and project for data orchestration. The Octocolee engine runs its scripts. [GOALS.md](GOALS.md) is the canonical source for the product's purpose, philosophy, and engineering priorities.

**This file is the single standard for every agent working in this repo** — Claude, Codex, and Gemini all follow it. Harness-specific notes live in the sibling file for that tool (e.g. `CLAUDE.md`) and must never restate or contradict anything here.

| Section | Use it for |
| :--- | :--- |
| [1](#1-the-mental-model)–[5](#5-script-composition) | Writing `.etlsql` / `.rptsql` scripts |
| [6](#6-documentation-routing)–[7](#7-documentation-stewardship-rules) | Finding and writing documentation |
| [8](#8-code-principles-by-surface)–[10](#10-engine-architecture-patterns) | Modifying C#, HTML, JavaScript, TypeScript, and VS Code source |
| [11](#11-third-party-dependency-policy)–[19](#19-cross-platform-line-endings--pre-push-validation) | Dependencies, assets, releases, and gates |

## 0. Writing Style

Applies to chat responses, commit messages, docs, and code comments.

- Casual, direct, peer-to-peer tone. Short sentences.
- Focus on utility. Do not over-explain basics or state the obvious.
- No final summary or concluding paragraph unless asked for one.
- No corporate buzzwords: "leverage", "seamless", "robust", "delve", "testament", "beacon", "foster".
- No structural clichés: "harnessing the power of", "in today's digital landscape", "at the intersection of".
- Avoid the "X rather than Y" closing sentence structure.
- User-facing docs refer to **release versions**, never internal phase or slice names (those belong in GitHub issues, `ROADMAP.md`, and design docs).

---

## 1. The Mental Model

Octocolee orchestrates reads and writes across connections. It owns session variables and `#temp`
tables and evaluates ETL-SQL language features. Each connected database has its own execution context.

- **Engine context** — variables, `#temp` tables, control flow, portable transformations, validation,
  lineage, and cross-source work.
- **Remote context** — SQL executed by a named database connection. Use an `EXECUTE ... BEGIN ... END`
  block for explicit native SQL. The optimizer can also push eligible query work to the connector.
- **Data movement** — cross-source data flows through the engine. Stage it before transforming,
  validating, masking, or loading it elsewhere.

Work in the same reviewable scripts as the developer, whether the task is one expression or a
workflow scaffold. Surface assumptions about the data and requirements. Check generated work against
the documented semantics and verify results with representative inputs. The developer owns the
business decisions and acceptance. Apply the existing security and correctness rules to assisted work.

For documentation, samples, tutorials, and product communication, follow the
[product communication principles](GOALS.md#product-communication-principles):

- Start with the developer problem and explain how the relevant ETL-SQL capability helps. Use examples
  that show what ETL-SQL specifically does and what result the developer can inspect.
- Identify which code runs in the engine and which code runs in a connected database. Scope claims to
  the implementation, tests, and appropriate execution or release evidence. Mark limits and experiments.
- Preserve the product and documentation architecture. Extend the relevant guide or reference and link
  to its canonical home using the routing rules in [§6](#6-documentation-routing).

---

## 2. Script Authoring Rule — Read the Focused Reference

Do not treat this file as a syntax manual. Before writing or reviewing `.etlsql` or `.rptsql`, read
[the syntax index](docs/syntax-index.md) and the focused reference page for every nontrivial statement,
function, connector, or visual involved.

The parser, immutable AST, canonical formatter, tests, and focused reference page are authoritative.
If they disagree, inspect the implementation and fix the stale surface. Do not infer current syntax
from old samples, roadmap prose, release notes, or examples in `AGENTS.md`.

Use these starting points:

| Task | Required starting point |
| :--- | :--- |
| Statements and clauses | [Statement Reference](docs/reference/statements/README.md) |
| Connectors and authentication | [Data Connectors](docs/reference/connectors/README.md) |
| Functions and data types | [Standard Library](docs/reference/functions/README.md) |
| File operations and transfer | [File Operations](docs/reference/file-operations/README.md) |
| Report-SQL and visuals | [Report-SQL Guide](docs/guides/feature-guides/report-sql.md) |
| Lineage and data quality | [Lineage](docs/reference/statements/session-control/lineage.md) and [Data Quality Guides](docs/guides/data-quality/README.md) |
| Production and HA | [Administration](docs/administration/platform/README.md) |

---

## 3. Zero-Trust Security Guardrails

Do not generate or approve ETL-SQL that:

- Reads from or writes to `.sql`, `.etlsql`, or `.rptsql` script files.
- Accesses system directories such as `C:\Windows`, `C:\bin`, `/etc`, or `/root`; a drive root;
  `.git`; or local `.ssh` content. SFTP and explicit `KEYFILE` use remain governed by their focused
  references and path policy.
- Exceeds 100 file operations or five recursion levels without explicit
  `SET ALLOW_FILE_OPERATIONS` or `SET ALLOW_RECURSIVE_LAYERS` authorization.
- Logs, prints, concatenates, serializes, or otherwise exposes connection strings, passwords, API
  keys, raw secret values, `SECRET:` references, or `ENC:` values.
- Uses `DELETE`, `MERGE`, `TRUNCATE`, or destructive file operations without either a
  `SET WHAT_IF ON` validation pass or an explicit transaction/rollback guard.

Before authoring destructive work, read the applicable statement reference and
[connector/security standard](docs/architecture/standards/connectors-standards.md). Keep the safety
mechanism visible in the script.

---

## 4. Engine and Remote Dialects

Dialect validity depends on where an expression executes.

- In an `EXECUTE connection BEGIN ... END` block, write the target system's native SQL. ETL-SQL
  passes the block through.
- A query against a remote connection must satisfy that connector's supported dialect and pushdown
  rules. Run lint; do not assume T-SQL keywords are portable.
- Queries over `#temp` tables and file-backed data run in engine context and use ETL-SQL semantics.
- When portability or execution context is uncertain, stage remote data into a `#temp` table and
  perform cross-source transformations in the engine.

Do not maintain keyword compatibility tables here. The connector reference, dialect metadata, linter,
and tests own those details.

---

## 5. Script Composition

Use the smallest pattern that preserves correctness and portability:

- A simple inspection query may read directly from one source.
- Cross-source ETL stages source columns into an engine `#temp` table, transforms and validates
  there, then loads or merges into the destination.
- Keep database-specific work inside an explicit remote execution block.
- Validate destructive operations with `WHAT_IF` or a transaction/rollback guard before execution.
- Use connector-backed file operations, use explicit allowed paths, check existence before destructive
  file work, and encrypt sensitive content before transfer.
- Use `CREATE JOB` for recurring work and `RUN SCRIPT` for composable modules.

For complete runnable patterns, use the [ETL Cookbook](docs/cookbooks/etl/README.md) and
[Script Composition Standards](docs/architecture/standards/script-composition-standards.md).

---

## 6. Documentation Routing

Use the narrowest authoritative document for the task. Do not copy inventories or syntax into other
documents when a canonical reference already owns them.

| Need | Source |
| :--- | :--- |
| Learn the pipeline model | [Getting Started](docs/guides/onboarding/getting-started.md) |
| Find shipped syntax | [Syntax Index](docs/syntax-index.md) |
| Find runnable samples | [Sample Guide](docs/guides/patterns/sample-guide.md) |
| Author reports | [Reporting Guides](docs/guides/reporting/README.md) |
| Operate Portal or Orchestrator | [Administration](docs/administration/platform/README.md) |
| Understand engine internals | [Engine Architecture](docs/architecture/engine.md) |
| Change parser or syntax | [Parser/Lexer Architecture](docs/architecture/parser-lexer.md) and [Language Syntax Standards](docs/architecture/standards/language-syntax-standards.md) |
| Change reporting | [Reporting Architecture](docs/architecture/reporting.md) and [Reporting Semantic Contracts](docs/architecture/reporting-semantic-contracts.md) |
| Change Portal, LSP, or VS Code | [Portal](docs/architecture/portal.md), [Language Server](docs/architecture/language-server.md), and [VS Code Extension](docs/architecture/vs-code-extension.md) |
| Change connectors | [Connector Architecture](docs/architecture/connectors.md) and [Connector Standards](docs/architecture/standards/connectors-standards.md) |
| Change deployment behavior | [Deployment Profiles](docs/architecture/deployment-profiles.md) |
| Cut a release | [Release Checklist](docs/releases/release-checklist.md) |

Architecture documentation must match the live source. Grammar documentation must match parser-tested
syntax. Check the GitHub issues and `ROADMAP.md` before describing unfinished work as shipped.


---

## 7. Documentation Stewardship Rules

### Work management — GitHub Issues and the Project

**GitHub Issues** and the **ETL-SQL Product Development** GitHub Project (Project 1) are the
authoritative record of ordinary work (PO direction, 2026-12-15). Do not keep a parallel backlog anywhere else.

- **Issues** hold defects and regressions, enhancements, technical debt, credible open investigations,
  architecture initiatives and assignments, acceptance criteria, dependencies, implementation and
  verification obligations, deferred work, issue-specific decisions and closure.
- **The Project** holds priority, workstream, product area, release targeting, release-blocking
  disposition, implementation status, verification maturity, backlog and blocked work. Use its
  existing fields and values only (see *GitHub Project maintenance* below).
- **`TODO.md` is retired.** Never add work to it. It keeps only a redirect and a record of the
  one-time reconciliation.
- **`ROADMAP.md` is strategic communication**: product direction, major initiatives, long-term
  capabilities, release themes. Reference the authoritative issue or parent initiative. It is not
  an implementation backlog and never records implementation status.
- **Restricted security work** stays in restricted custody: records, evidence and the
  security work tracking map. GitHub carries only disclosure-safe tracking: the generic
  `[Security] v0.24.0 restricted work item` issues and generic progress notes. Never expose
  restricted detail to satisfy issue tracking.
- **Technical records stay required**: architecture and design documents, implementation and
  evidence records, `changelog.d/<item>.md` fragments (`### Added`, `### Changed`, `### Fixed`,
  `### Security`, `### Deprecated`, or `### Internal`), release documentation. GitHub manages the
  lifecycle; documents describe the product and its evidence. `scripts/Compile-Changelog.ps1` merges
  fragments at pre-release.
- **Verification** follows the risk levels below. Include the changelog fragment in the same pass.

**Selecting work.** At session start, after each assignment, before choosing the next and at session end:
reconcile the relevant issues and Project fields, read dispositions and dependencies, then take the
highest-priority eligible work within the Product Owner's current assignment. When an item blocks,
take the next eligible item. If all are blocked, report the blockers and alternatives.

### Persistent development storage

Treat %TEMP%, %TMP%, agent scratchpads, and ephemeral session directories
as purgeable at any time. Use them only for disposable, reproducible material. Keep worktrees,
standalone candidates, unique source edits, required verification artifacts and durable evidence
on persistent storage from creation. Keep Engineering worktrees and clones under the configured
worktrees directory, ordinary artifacts in the owning workspace, and restricted evidence in the
separate custody repository. Confirm recovery coverage before retirement. Session isolation does
not provide preservation.

### Session Completion Protocol

Continue while eligible work can proceed safely. End with **CAUGHT UP**, **BLOCKED**,
**DECISION REQUIRED** or **RESOURCE LIMIT** and state what prevents further eligible work.
For **RESOURCE LIMIT**, identify the resource and provide evidence, including the applicable
limit and observed consumption where measurable. A commit, test batch, completed assignment,
session length or opportunity to compact context alone never justifies stopping.

**Classifying a discovery.** Track defects individually when they matter independently, fix them
together when it makes engineering sense, and verify them together when the evidence supports it.

| Kind | Handling |
|---|---|
| **A. Part of the original defect**: another symptom, an incomplete correction, an affected path inside the acceptance scope, or a regression from the current change | Fix it under the existing assignment and widen its acceptance and verification. No new issue |
| **B. Separate but related confirmed defect** with its own behaviour or criteria | Its own issue, linked. You may fix it in the current assignment when it is close in code, bounded, inside authorized architecture and scope, keeps security and verification requirements, and does not divert higher-priority work |
| **C. Unrelated confirmed defect** | Record and prioritize it; continue the assignment unless it needs escalation or containment, blocks the assignment, or outranks it |
| **D. Observation, not yet confirmed** | Investigate proportionately. If it resolves, no issue. If a credible concern remains, open an investigation issue with what was observed, the evidence, the expected contract, what is unknown and a recommended next step. Do not speculate |
| **E. Enhancement or technical debt** (acceptable behaviour that could be better) | Record it as such; do not fold it into the current assignment |

Prefer one issue per root cause over one per symptom, statement, connector or test. Never open an
issue per commit, step, negative control or internal correction. A related correction that grows into
an architectural change, a new security contract or a material scope increase is reassessed, and PO
decision requirements still apply. Record ordinary discoveries at a safe checkpoint. Escalate urgent
security or safety concerns at once. Search existing issues
(titles **and** bodies) before creating one.

### Risk-based verification (Product Owner approval, 2026-12-21)

Classify each change by what a failure could affect. Engineering validates every change.
Use the highest applicable risk when a change crosses categories.

| Risk | Examples | Required verification |
| --- | --- | --- |
| Low | Documentation, fixtures, tooling and evidence corrections that leave behavior and acceptance checks intact | Engineering validates the change and records the result. |
| Medium | Ordinary features, engine fixes and connector changes | Engineering validation and one independent reviewer. A qualified specialist can fill that role. |
| High | Security, silent corruption, data loss or material architecture changes | Engineering validation, independent review and verification by the relevant specialist. |

- Route QA by risk, including cross-system behavior or regressions that need independent execution.
  Involve Security and Performance only for their respective risks. Preserve security holds,
  protected assertions, explicit owner decisions and mandatory release criteria.
- Keep at most two active code items. Combine related work on one candidate and reuse builds,
  regression results and evidence. Keep each issue's acceptance criteria and disposition distinct.
- Fix returned defects together. Recheck only the affected behavior and regressions.
  Engineering can repair and validate a malformed fixture, manifest or log directly when the
  original result remains supported. If a repair changes expectations, weakens a check or exposes
  missing evidence, verify the affected criterion at its actual risk level.
- One Engineering coordinator maintains the Project. Use one handoff per batch and link the
  related issues. Avoid duplicate status comments. Reviewers record their own verdicts.
- Run installed-host, hardened-runtime and elevated-capture qualification once on the frozen
  integrated release candidate. Track release-only checks on the release gate. Reopen a product
  issue only if the result affects its acceptance or reveals a regression in its scope.

**Maturity and closure.** Observed → Reproduced → Mechanically Verified → Independently Reviewed →
Owner-Approved. Implementation status and verification status are separate. Never present mechanical
completion as independent acceptance, and never close an issue before its acceptance and verification
obligations are met. Routine closure stays with Engineering. Explicit PO acceptance still applies where
it has been established.

**When the checks run** (Product Owner, 2026-12-28):

| Level | What runs |
|---|---|
| Change | Only the tests the change affects, on the workstation. No full local run |
| Push, at most about one a day | Source checks and the CI lanes that `scripts/ci-impact.json` selects. On a release branch the slow lanes (browser, consumer contracts, samples, Docker, spill, Studio speed) run only if the push changes their area, security, code that could lose data, or the build. No packages |
| Night | The slow lanes a push left out, packages, full certification and a release dry run on the newest release branch commit, once per commit |
| Release | Everything, on the exact commit, including open library advisories |

### GitHub Project maintenance

The **ETL-SQL Product Development** GitHub Project must show where each issue actually stands, so
the owner never has to reconstruct status from agent conversations. The regular Engineering
coordination session owns this as a standing duty. Reviewers and isolated implementation sessions
that may not update GitHub themselves report their checkpoint changes to it instead, so the Project
never receives competing updates.

- **When to update.** At each meaningful checkpoint: an assignment begins; a design waits for owner
  decisions; implementation begins or reaches its review checkpoint; independent review begins,
  requires changes or is accepted; QA verification begins or completes; a dependency blocks the work;
  the owner accepts it; or the work is integrated or completed.
- **What to keep current.** Status, Verification maturity, Priority, Workstream and Product area,
  Release Scope and milestone, parent/sub-issue links, and blockers. Use only the existing fields and
  their existing values. Do not create fields, status values or labels without owner approval.
- **Status and milestone** (owner, 2026-12-20). *Status* says where the work is in its lifecycle.
  *Milestone* says which release it ships in, and only the owner sets or changes it. Never reset
  Status to fit a sprint. Open, unstarted work stays in *Backlog* (*Triage* until assessed;
  *Deferred* for parked features and initiatives) whether or not it has a milestone.
- **Monthly sprints are milestones.** One sprint per calendar month, one release per sprint:
  v0.24.0 is December 2026, v0.25.0 January 2027, v0.26.0 February 2027, and so on, each milestone
  due on the month's last day. Sprint planning is choosing which open issues get next month's
  milestone. Consider release blockers first, then the remaining issues in priority order.
  Engineering proposes the list; the owner decides. Unfinished work moves to the next milestone only
  with the owner's word. The *Release Readiness* view (milestone, not Done) is the sprint board. The
  Project's *Iteration* field is not used.
- **Initiatives, epics and issues** (owner, 2026-12-20). Three levels, kept apart:
  - *Initiative*: a strategic theme from `ROADMAP.md` that spans releases. Label `initiative`, title
    `[Initiative] …`, no issue type, no Status. It authorizes nothing; its work lives in sub-issues.
  - *Epic*: a bounded deliverable whose sub-issues finish it, usually within one or two releases.
    Label `epic`, title `[Epic] …`, no issue type. It carries Status and milestone like any work and
    closes when its sub-issues are done.
  - *Issue*: the actual work, with issue type `Bug`, `Feature` or `Task`, placed under its epic or
    initiative as a sub-issue where one applies.
  The *Product Backlog* view excludes `label:initiative`; the *Initiatives* view lists them with
  sub-issue progress. *Deferred* means only parked work, never a parent.
- **Release blockers carry the milestone.** A release-candidate failure or other issue marked
  *Blocker* for a release must carry that release's milestone, or the *Release Readiness* view
  misses it. Ask the owner to set it when it is missing.
- **Limits.** Routine field updates and short progress comments are authorized. They do not
  authorize pushing source (pushing still needs the owner's word), changing a release gate, raising
  verification maturity without supporting evidence, downgrading a release blocker, or changing a
  milestone without the owner. Public text never carries restricted evidence, local paths,
  security-sensitive detail or private agent records.
- **Reconciliation.** At each GitHub read, compare open repository issues with the Project. Add any
  missing issue with a status and priority based on its evidence and the approved product direction.
  Do not assign a backlog enhancement to a release because it is being added. Keep existing release
  assignments, dependencies and holds. Move closed issues whose status is not Done, and keep
  *Blocked* only for a real, recorded dependency or gate, stated on the issue. This is lightweight: it
  never starts tests or interrupts prioritized implementation.
- **After a verification disposition.** Reconcile the status as soon as a disposition is consumed:
  a pass with all required independent verification done goes to *Engineering Review*, or straight to
  *Done* (issue closed) when every individual acceptance and integration requirement is met; a fail
  returns to the correction state; when further mandatory independent verification is outstanding it
  stays in *Awaiting Independent Verification* with the remaining verification owner named on the issue.
  A completed verification never waits in that lane for Engineering's own review or administrative
  closure. Engineering owns the Project lifecycle; independent assurance workspaces own their verdicts.
  Before closing on a verdict, read the complete disposition (a GitHub comment can be truncated; the
  assurance workspace's sealed record is authoritative) and match each of the issue's acceptance
  criteria to verified evidence. An unmet criterion reopens, splits or goes to the Product Owner.
- **Reporting.** Each Engineering checkpoint report includes a short summary of the Project changes made.

### GitHub as the operational record

GitHub issues are the ordinary channel between Engineering, QA, Security, Performance and the owner.
Engineering implements and validates work in priority order, obtains the reviews required by
the risk levels above, then integrates and closes each eligible issue. Record only the maturity
actually reached. Low-risk work can close at Mechanically Verified.

- **When to read GitHub.** At session start, after each assignment or batch, before choosing the next
  assignment, and before ending the session. Never poll on a timer. Read existing dispositions before
  asking for more verification; do not repeat adequate verification because it predates this model.
- **Consuming a disposition.** *Pass*: reconcile what remains, integrate, close. *Pass with
  limitations*: decide whether a limitation touches a mandatory criterion; never waive one silently.
  *Fail*: the correction goes back on the queue. *Blocked*: resolve the dependency or take other work.
  A pass on one candidate does not carry to a later build that changes the verified code; ask for
  bounded reverification instead. Never edit or reinterpret another workspace's verdict.
- **Closure.** Engineering closes a routine correction once its acceptance criteria and mandatory
  verification are met and it is integrated, without a further owner acknowledgment. The owner's
  approval is still required for security-sensitive acceptance, release blockers that name owner
  approval, material architecture or behaviour contracts, acceptance exceptions, release-scope changes
  and the final release. Closing one issue is not release certification.
- **Separate findings.** A new defect found during verification gets its own issue. It blocks the
  original only if the original defect, its criteria, its completeness or a regression is involved.
  Propose it as a release blocker only with a one-line reason the release would be unacceptable
  without it (security exposure, silent corruption, data loss, material regression, failed mandatory
  function or criterion); everything else is future-sprint work.
- **Priority.** P0 critical blocker or critical-path dependency; P1 mandatory release work; P2
  important non-blocking; P3 minor and hygiene. Priority is execution order and stays separate from
  Release-blocking disposition. Engineering keeps priorities current from the evidence.
- **Verification handoff.** When independent work remains, read the thread and post one
  **Engineering Verification Handoff** of at most ten lines. Include the candidate, change,
  criteria, tests and negative control, evidence identifier, maturity, requested reviewer and
  exact blocker. Reuse an existing handoff if it already covers the work.
- **Specialist activation.** Ask Security early for authentication, credentials, encryption, tenant
  isolation, protected data, destructive-operation safety or dependency advisories; ask Performance
  early for memory, spill, join/sort/aggregation strategy, parallelism, connector throughput or
  execution architecture. Name the candidate, scope, criteria and what it blocks, and list the request
  in the checkpoint report: a comment does not start another workspace.
- **Scope freeze.** Before the freeze, bounded P2/P3 work fills time while higher work waits on
  verification or decisions. After it, only release-blocking corrections continue; unfinished
  non-blocking work is deferred. A slipped release does not reopen scope.


When you create or modify any documentation, follow these standards:

- **Standard Library**: Every function entry must include its full **signature**, **return type**, and a **copy-pasteable example**. Never add a function without all three.
- **Data Connectors**: Always include **both authentication patterns** (e.g., Password vs. Keyfile for SFTP) and call out any **mutually exclusive options** explicitly.
- **Cookbook**: Prefer **self-contained lifecycle scripts** (Extract → Stage → Validate → Merge → Cleanup → Notify) over isolated snippets. Every recipe must be runnable as-is.
- **Architecture docs**: Any interface contract shown must match the actual C# source. Cross-reference before writing.
- **Grammar docs**: Every syntax form must have a minimal working example. Do not document syntax that the parser does not actually accept.

### 7.1 Help Documents Formatting Standards

Help documents located under `docs/reference/` are loaded dynamically by the engine and LSP server to serve hover tooltips and in-editor help. Because editor hover viewports are narrow and automatically collapse single-newline paragraphs, all help documents must adhere to these consistency rules:

- **Title Header**: The file must start with a level-1 header `# TOPIC` matching the exact keyword or visual type (e.g., `# PAGE` or `# TABLE`).
- **Description Paragraph**: A short, single-paragraph description immediately following the title header, explaining what the command or feature does.
- **Syntax Block**: The statement syntax MUST be placed inside a code-fenced block ` ```sql ... ``` ` to prevent line collapsing and preserve structure, indentation, and casing.
- **Lists and Options**: All lists of types, mappings, configuration options, or actions MUST be formatted as Markdown bullet points (`- **OptionName** — Description`).
  - Never use raw leading-space indentation (e.g., `  PAGE_SIZE — rows per page`) as it collapses into a single paragraph in editor hover cards.
  - Bold the option/parameter name (e.g., `- **PAGE_SIZE = n** — ...`).
- **Examples**: Provide one or two clean, copy-pasteable example blocks using ` ```sql ... ``` ` to illustrate common use cases.
- **References**: Always end the document with a `References` section pointing to the official manuals or specifications (e.g., `- [Report SQL Guide](docs/guides/feature-guides/report-sql.md)`).

### 7.2 Snippet Formatting Standards

Snippet files located under `snippets/` are used by the LSP server to generate autocomplete templates. They must adhere to this exact structure:

- **Frontmatter**: Every snippet file must start with a YAML frontmatter delimited by `---` containing exactly:
  - `trigger`: The autocomplete trigger keyword, which MUST start with a `$` (e.g., `trigger: $dataset`).
  - `label`: A short visual title of what the snippet creates (e.g., `label: CREATE DATASET &name`).
  - `description`: A brief description shown in the autocomplete suggestion list.
- **Placeholder Syntax**: Use French quotation marks `«` and `»` around placeholder/tabstop names (e.g., `«VisualName»`, `«1h»`). These allow the editor to cycle through fields using `Tab`.
- **Formatting**: Indent block statements using 2 spaces for SQL clauses, options, or mappings. Keep them clean, valid, and consistent with core syntax.

---

## 8. Code Principles by Surface

### 8.1 C# and Engine Rules

These rules apply when editing C# source. Engine-specific rules are identified explicitly:

- **Path Resolution**: Never use relative paths in engine code. Always call `IExecutionContext.ResolvePath()` before any file I/O — this is the Zero-Trust security boundary.
- **Logging**: `Logger.Instance` is **obsolete**. Always use the `ILogger` provided via dependency injection or pulled from `IExecutionContext`. Do not use `Console.WriteLine`.
- **AST Nodes**: Prefer `record` types for all AST node classes to enforce immutability. Do not use mutable `class` declarations for nodes.
- **Async**: All I/O calls must use the `Async` overloads with a `CancellationToken`. No `.Result`, `.Wait()`, or `GetAwaiter().GetResult()` in connector or handler code.
- **Exceptions**: Connector-level provider exceptions (`SqlException`, `NpgsqlException`, etc.) must be caught and re-thrown as `ExecutionException` with a sanitized message. Never let raw provider exceptions escape the connector boundary. Reserve exceptions for exceptional conditions — do not use them for ordinary control flow. The codebase has no `Result<T>`/`ErrorOr` library and adding one falls under [§11](#11-third-party-dependency-policy).
- **C# style**: Use file-scoped namespaces. Prefer primary constructors when they improve clarity and match the surrounding project. Use constructor injection; do not introduce service-locator lookups. Use 4-space indentation and follow `.editorconfig`; `dotnet format` runs from the pre-commit hook.
- **Web surfaces**: Prefer Minimal API `Map*` methods over controllers for new endpoints.
- **Tests**: Use xUnit assertions and follow the surrounding test project's conventions. Do not introduce a second assertion library without following [§11](#11-third-party-dependency-policy). `INT`/`TINYINT`/`BIGINT` all store as `decimal` at runtime — assert with an `m` suffix or `Convert.ToDecimal`, never `int`/`long`/`byte` literals.

### 8.2 Connector-Specific Rules

These apply when authoring or modifying any `IConnector` / `IDataSource` implementation:

- **Option naming**: All `WITH()`-style option keys must be **UPPERCASE with underscores** (`TIMEOUT_SECONDS`, `MIN_POOL_SIZE`, `CREDENTIAL_FILE`). Never PascalCase, camelCase, or mixed.
- **PASSWORD for ETL-SQL-owned options; vendor-native names are allowed**: Use `PASSWORD` for ETL-SQL-created connector password options and do not add convenience aliases such as `PWD` for those options. Vendor-native pass-through syntax is exempt when intentionally exposed by a connector; for example, ODBC `PWD` is valid because it is part of the ODBC connection-string vocabulary. The `ConnectionStringBuilder` should map ETL-SQL `PASSWORD` → the driver-native keyword when building structured connection strings.
- **Timeout defaults**: OLTP connectors (MSSQL, Postgres, Oracle, MySQL, SQLite, ODBC) default to **30 seconds**. Data warehouse connectors (Snowflake, BigQuery) default to **1800 seconds** (30 min). Both must read `TIMEOUT_SECONDS` from options to allow override.
- **Constructor signature**: `IDataSource` implementations use `(IExecutionContext context, string connectionString, string? tableName, Dictionary<string, string>? options)` — this order exactly.
- **ResolvePath for file path options**: Any connector option accepting a file path (`CREDENTIAL_FILE`, `KEY_FILE`, `CERT_FILE`, `PRIVATE_KEY_FILE`, `PATH`) must call `context.ResolvePath()` before any I/O, even when the connector is not in the engine tier.
- **No aliases / no legacy fallbacks**: If two option names existed, pick one and remove the other. Product has no live users — consistency now costs nothing.
- **CREATE CONNECTION syntax**: Options go directly in parentheses after the type name. `WITH()` is not used on `CREATE CONNECTION`. `WITH()` is valid in CTEs and `ALTER CONNECTION` only.

For the full 10-inviolable-rules + 25-item checklist, see **[Standards/Connectors_Standards.md](./docs/architecture/standards/connectors-standards.md)** and **[Architecture/Connectors.md](docs/architecture/connectors.md)**.

### 8.3 HTML, JavaScript, TypeScript, and VS Code Rules

The repository has three browser/extension surfaces. Follow the conventions and toolchain of the surface you are changing:

| Surface | Source | Stack | Targeted validation |
| :--- | :--- | :--- | :--- |
| VS Code extension | `src/etl-sql-vscode/src/` | Strict TypeScript, CommonJS, ES2020 | From `src/etl-sql-vscode`: `npm run compile`, `npm run lint`, `npm run test:unit` |
| VS Code UI | `src/etl-sql-vscode/ui/src/` | React, TSX, Vite, browser DOM | From `src/etl-sql-vscode/ui`: `npm run lint`, `npm run build`, `npm run test:unit` |
| Portal/report runtime | Portal `BrowserSources/`, ReportRuntime `Resources/TypeScript/`, and remaining authored `wwwroot`/`Shared` assets | Strict TypeScript; remaining JavaScript checked with `tsc --checkJs`; ESLint | `node scripts/typecheck-browser.mjs` and `node scripts/lint-browser.mjs`, plus the UI sandbox and the asset-sync checks in [§12](#12-shared-report-runtime-assets) |

- Keep TypeScript strict. Do not weaken compiler or ESLint rules to make a change pass.
- Preserve the module system and JavaScript target configured by the package you are editing; the extension and UI use different targets.
- Prefer typed messages and shared contracts at extension/webview boundaries. Validate untrusted message and API payloads before use.
- Preserve keyboard navigation, focus behavior, labels, semantic HTML, and existing accessibility tests when changing UI.
- Avoid unsafe HTML injection. Use DOM APIs or framework rendering for untrusted content; if raw HTML is required, use the existing sanitization boundary.
- Add or update focused Vitest tests for TypeScript/React behavior. Add or extend a UI sandbox story for browser-side visual or interaction changes.
- Do not edit generated report-runtime copies. Follow the canonical asset workflow in [§12](#12-shared-report-runtime-assets).
- **Browser sources are type-checked.** Migrated `.ts` modules compile strictly before sync (see §12).
  Remaining JavaScript is served verbatim; `tsconfig.json`
  at the repository root points `tsc --checkJs` at them and `node scripts/typecheck-browser.mjs` is the
  gate (pre-push step 3, and a CI step). `browser-typecheck-baseline.txt` is **empty** — the 822
  findings the sources carried when the gate went in have all been worked off — so any finding at
  all fails the gate. The baseline may shrink and must never grow; do not add a line to it by hand.
- **Browser JavaScript is linted.** `eslint.config.mjs` at the repository root points
  `eslint:recommended` at the same sources, and `node scripts/lint-browser.mjs` is the gate (pre-push
  step 4, and a CI step). It answers what a type checker does not ask — a value assigned and never
  read, a `catch` that swallows, a duplicated key — and `no-undef` plus `no-dupe-keys` alone would
  have caught ten of v0.19.0's twelve live browser defects. `browser-lint-baseline.txt` works exactly
  like the type baseline and is **empty** for the same reason. A parse error is never baselined.
  An `eslint-disable` needs a `--` reason on it, and a disable that stops suppressing anything is
  itself reported.
- **Page behaviour goes in a file, not in the page.** A Portal page loads
  `wwwroot/js/pages/<page>.js`; an inline `<script type="module">` block is invisible to the type gate,
  the linters and the parse check. Imports between browser modules are relative (`./api.js`), because a
  rooted `/js/api.js` is a path no checker can resolve.
- **Shapes that cross the C#/JS boundary come from the C#.** `types/etlsql-contracts.generated.d.ts` is
  generated by reflection over the DTOs and enums; regenerate the complete declaration, route, and
  API-schema contract set with `node scripts/generate-browser-contracts.mjs`, then prepare and check
  assets with `node scripts/sync-assets.js` and its `-Check` mode. Never hand-edit it, and do not add a new
  hand-written regex test that pulls literals out of a `.js` file — declare the type instead.

---

## 9. Build, Test & Run

Prepare browser assets from the repository root before .NET build/test/publish or an IDE build:

```powershell
npm ci --prefix scripts/typecheck
node scripts\sync-assets.js
node scripts\sync-assets.js -Check
```

Use the Node.js major in `.node-version` (26), the only place it is stated; workflows read it with
`node-version-file`, and `node scripts/check-node-version.mjs` fails when an `engines` pin or a
Dockerfile `node:` stage disagrees. To move the toolchain, change `.node-version`, the `engines` pins
in `scripts/typecheck` and `scripts/vsix` with their lock files, and the Dockerfile `node:` tags with
fresh digests. Base images are pinned by digest; Dependabot refreshes the digests in one grouped PR.
Install dependencies again when the lock file changes. `Directory.Build.targets` verifies the prepared source/asset hashes without invoking
Node; missing, changed, or newly added browser sources require preparation before the next build.

Solution file: `ETL-SQL.slnx`. The canonical engine/CLI composition root is `DependencyInjectionSetup.BuildServiceProvider()` in `src/ETL-SQL.App/App/DependencyInjectionSetup.cs`. Host-specific roots, such as the TUI setup, may add presentation services; focused tests may construct isolated service collections. Configuration lives in `src/appsettings.json` (engine tuning, security boundaries, connector defaults, logging).

```bash
# Build
dotnet build ETL-SQL.slnx

# Default lane — excludes Docker integration, long-running perf, the SLT corpus,
# the randomized fuzzer (non-deterministic, own lane), and the Playwright browser lane
dotnet test ETL-SQL.slnx --filter "Category!=Integration&Category!=Performance&Category!=SLT&Category!=Fuzz&Category!=Browser"

# Single class (namespace-qualified, trailing dot) / single method (exact)
dotnet test ETL-SQL.slnx --filter "FullyQualifiedName~ETL_SQL.Tests.Operations.AliasTests."
dotnet test ETL-SQL.slnx --filter "FullyQualifiedName=ETL_SQL.Tests.Operations.AliasTests.TestFileAlias"

# Coverage (requires the dotnet-reportgenerator local tool)
dotnet test ETL-SQL.slnx --collect:"XPlat Code Coverage" --results-directory ./coverage
dotnet reportgenerator -reports:"./coverage/**/coverage.cobertura.xml" -targetdir:"./coverage/report" -reporttypes:"Html;TextSummary"
```

Never run the solution-wide suite while iterating — scope to one test project plus a filter.

**Opt-in lanes** (excluded from the default run):

| Lane | Command | Why it is separate |
| :--- | :--- | :--- |
| Portal | `--filter "Category=Portal"` | `WebApplicationFactory`, no Docker — also included in the default run |
| Browser | `pwsh -File scripts/test-lane.ps1 -Lane browser` | Real Chromium against a Kestrel-hosted Portal; downloads ~113 MB on first run. Set `ETLSQL_PLAYWRIGHT_SKIP_INSTALL=1` when cached |
| Integration | `--filter "Category=Integration"` | Needs Docker |
| Performance | `--filter "Category=Performance"` | Crash risk — `TestLargeDatasetMemory` uses 1M rows |
| SLT corpus | `--filter "Category=SLT"` | OOM risk on large files; run manually to pinpoint failures |
| Fuzz | `--filter "Category=Fuzz"` | Grammar-driven generation + NoREC oracle. Deterministic: `ETLSQL_FUZZ_SEED` reproduces a failure, `ETLSQL_FUZZ_ITERATIONS` scales it (default 500) |

**Sandbox lifecycle evidence** — build the worker image first; the lanes skip with a precise diagnostic when the image or runtime is missing, and never silently downgrade.

```bash
pwsh -File scripts/Test-SandboxWorkerImage.ps1 -Tag etlsql-sandbox-worker-test:local

# Standard tier (ordinary runc) — NOT a hostile-tenant boundary result
dotnet test ETL-SQL.slnx --filter "FullyQualifiedName~DockerStandardSandboxLifecycleTests"

# Metering partitioning and replay through the real scheduler (SA05), same image, Standard tier
dotnet test ETL-SQL.slnx --filter "FullyQualifiedName~DockerSandboxMeteringEvidenceTests"

# Hardened tier (gVisor/Kata, digest-pinned image) — the citable Hardened evidence.
# Linux host only; prepare once, then export the pinned image reference:
#   sudo bash scripts/enable-hardened-sandbox-lane.sh
#   export ETLSQL_SANDBOX_WORKER_DIGEST_IMAGE=$(cat /tmp/etlsql-pinned-worker-image)
dotnet test ETL-SQL.slnx --filter "FullyQualifiedName~DockerHardenedSandboxLifecycleTests"
```

**CI gate:** 70% minimum line coverage (`scripts/Test-CoverageGate.ps1`). Test projects that include `xunit.runner.json` disable assembly and collection parallelism. Do not assume the same setting in projects without that file.

**Slopwatch (shortcut check):** after changing C# or project files, run the pinned local tool
(`dotnet tool restore` once). It reports only issues missing from `.slopwatch/baseline.json`:
disabled tests, warning suppression, empty `catch` blocks, delays in tests and project-level `NoWarn`.

```bash
# Changed files only (fast; exits 2 on a finding)
dotnet slopwatch analyze --hook

# Whole tree. Exclusions are command-line only in 0.5.0; keep this list identical everywhere.
dotnet slopwatch analyze --exclude "scratch/**,release-validation/**,artifacts/**,**/node_modules/**" --fail-on warning
```

Fix a finding instead of baselining it. Update the baseline (`--update-baseline`, same `--exclude`) only
for a justified exception, and say why in the commit message. Slopwatch 0.5.0 cannot suppress a single
finding, so record each kept one with its reason in [`.slopwatch/kept-findings.md`](.slopwatch/kept-findings.md).

### Verification evidence

Test results cited for a change, review or release gate follow these rules. Where independent
acceptance is required, Engineering's own runs cannot supply it.

1. **Select by namespace-qualified class.** Use `FullyQualifiedName~<Namespace>.<Class>.` (trailing
   dot) or an exact `FullyQualifiedName=<Namespace>.<Class>.<Method>`. Never select by file name or a
   bare substring. `dotnet test` exits 0 when a filter matches nothing ("No test matches the given
   testcase filter"), so a wrong name looks like a pass.
2. **State expected discovery first.** Before the run, record each selected class and its expected
   test-case count (theory cases counted individually), taken from source or from a listing of the
   same build.
3. **Zero, short or aborted runs fail.** A selected class that executed zero tests or fewer than
   expected, a run whose summary says "Test Run Aborted", or a run ended by a hang, crash or shell
   timeout is reported as **incomplete**, never as passed. Rerun it in smaller batches.
4. **Keep machine-readable results.** Every batch writes a TRX file
   (`--logger "trx;LogFileName=<batch>.trx"`) and its full console output to a file, run with
   `--blame-hang --blame-hang-timeout 5m --blame-crash`. Record with them the commit, host, SDK, exact
   filter, duration and, for long batches, test-host memory samples. Do not pipe live output through
   `grep`/`head`; read the files afterwards.
5. **Report skipped and incomplete tests by name.** List each skipped test with its skip reason, and
   each incomplete batch with the test running when it stopped. Expected must equal passed + failed +
   skipped for every class.
6. **Security assertion changes need independent review.** Rewriting, weakening or deleting an
   assertion in a security test needs a written rationale, the before and after, a negative control
   showing the new assertion fails against deliberately broken behaviour, and review by an agent or
   person other than the author before the change is accepted.
7. **Report from evidence files.** Results in a report, handoff or commit message cite the TRX and
   log they came from, never a remembered or summarised figure.

### Development continuity

Engineering owns product development and keeps working on authorized design, implementation, testing,
defect and verification assignments while the development environment works. Backup owns backup
operations, recovery, storage protection, migration planning and infrastructure maintenance.

1. **Infrastructure is not a development prerequisite.** Backup currency or coverage, restricted
   backup milestones, pending recovery exercises, storage migration and worktree or cleanup backlogs do
   not suspend ordinary development. Do not start backup or infrastructure readiness reviews as a step
   before development work. Report an actual operational problem to Backup and keep working.
2. **A blocked assignment blocks only itself.** Record its specific blocker, preserve its candidate and
   evidence, name the party or decision it waits for, and move to the next authorized independent
   assignment. Never put the whole workspace on standby for one blocked item. While work waits for
   independent review, prefer productive implementation on other authorized items.
3. **Safeguards stay.** This does not relax security or correctness requirements, independent
   verification and release gates, architecture approval, owner-modified files, candidate and
   evidence identity, the resource admission thresholds of a workload, or the controls on destructive
   maintenance. Cleanup that deletes data still needs its own authorization. If an actual resource
   limit stops a workload, pick another eligible assignment. Honour a source-quiescence window when
   Backup coordinates one.

### Running the application

```bash
dotnet run --project src/ETL-SQL.App -- run MyScript.etlsql        # headless
dotnet run --project src/ETL-SQL.App -- ui edit MyScript.etlsql    # TUI editor
```

### Environment assumptions

.NET 10 with `LangVersion=latest`, ASP.NET Core (Minimal APIs preferred for new services), and EF Core over SQLite and PostgreSQL. Development is on Windows 11 with PowerShell 7+; give local commands in `dotnet` CLI + PowerShell form with backslash paths. Production runs cross-platform, so nothing in the engine may assume Windows. Tests use xUnit and the assertion style already present in the target test project. Secrets go in user-secrets or `.env` — never hardcoded.

---

## 10. Engine Architecture Patterns

### Dependency tiers

Strictly layered — a project may reference only its own tier or lower. This is **enforced**, not aspirational: `ArchitectureBoundaryTests` asserts the live `src/*.csproj` reference graph against the table below. Existing upward edges are pinned in allow-lists tied to open `TODO.md` items; the lists may only shrink, and a new upward edge fails CI immediately. Update that test in the same change if you move a project between tiers.

| Tier | Project(s) | Role |
| :--- | :--- | :--- |
| 0 | `Core` | Parser, AST, interfaces (`IExecutionContext`, etc.), shared language contracts |
| 1 | `Analysis`, `Engine`, `Reporting.Contracts` | Lint/explain/diagnostics; evaluator, statement handlers, expression evaluator, external engines |
| 2 | `Reporting`, `ReportBuilder`, `ReportRuntime`, `Portal.Data`, `Connectors.Common` | Report-SQL compilation, report authoring model, browser runtime assets, portal catalog schema. Engine must not consume these |
| 3 | `Connectors` (+ `.Cloud`, `.Databases`, `.Files`, `.Messaging`, `.Remote`), `Infrastructure.Docker`, `.Logging`, `.Sqlite`, `Orchestrator`, `ReportHosting`, `Portal.Migrations.Postgres`, `Gateway` | Provider I/O, container/logging/local-state infrastructure, job scheduler, execution history, leases/fencing, reusable report session hosting, outbound egress |
| 4 | `LanguageServer`, `Orchestrator.Service`, `ReportPlayer`, `WorkstationEditor` | LSP; Windows Service / systemd daemon wrapping the Orchestrator; standalone report host |
| 5 | `Portal` | Dashboard HTTP server, catalog and admin API |
| 6 | `App`, `TUI` | CLI entry point (System.CommandLine), Spectre.Console terminal IDE |
| 7 | `ReportBuilder.CLI`, `TenantValidator` | Top-level tools |

Each per-domain connector group references only `Core` and `Connectors.Common` — never `Engine`.

### Parser → AST → Evaluator

1. `Lexer` tokenizes the script into `TokenType` tokens.
2. `StatementParser` (recursive descent, split across partial classes by domain) converts tokens to an AST.
3. `Evaluator.Evaluate(Script)` walks the AST, dispatching each `Statement` to a registered `IStatementHandler` via a `Dictionary<Type, IStatementHandler>`.

AST nodes are `record` types inheriting from `AstNode` (which tracks source location). `Script` contains `List<Statement>`.

### Adding a statement

Every handler implements `IStatementHandler` and declares `Type SupportedStatementType`; handlers are registered via DI and auto-discovered into the dispatch table. A new statement needs all five:

1. A `record` AST node in `ETL-SQL.Core/Ast.cs`
2. A `TokenType.cs` entry (if a new keyword is involved)
3. A parser case in the matching `StatementParser.*.cs` partial
4. An `IStatementHandler` implementation in `ETL-SQL.Engine/Handlers/`
5. DI registration in `src/ETL-SQL.App/App/DependencyInjectionSetup.cs`

Naming rules for the record and handler are in [§17](#17-syntax-consistency-rules).

### Evaluator as execution context

`Evaluator` implements ~8 context interfaces at once (`IExecutionContext`, `IVariableContext`, `IQueryContext`, `ILineageContext`, `ISqlCompilerContext`, `ITransactionContext`, `IDockerContext`, `ILoggingContext`). Handlers receive `IExecutionContext` and downcast only to the interface they actually need.

### External engines (disk-spilling)

Four engines take over when row counts exceed the thresholds in `appsettings.json → Engine` (default 100k rows per operation, tunable):

- `ExternalAggregateEngine` — GROUP BY with disk spill
- `ExternalJoinEngine` — hash-based JOIN with disk spill
- `ExternalWindowEngine` — PARTITION BY streaming
- `ExternalSortEngine` — chunked sort

Spill behavior affects determinism — see [§18](#18-triage--defect-principles--a-wrong-answer-outranks-a-crash) before changing it.

---

## 11. Third-Party Dependency Policy

Use only free and open-source software for new third-party libraries, tools, and bundled assets unless the user explicitly approves an exception.

- Prefer OSI-approved licenses such as MIT, Apache-2.0, BSD-2-Clause, BSD-3-Clause, ISC, MPL-2.0, EPL-2.0, LGPL, or GPL-compatible licenses that fit the distribution model.
- Do not add proprietary, source-available-only, noncommercial, trial, paid, freemium-gated, or revenue-threshold licenses without calling out the license and asking first.
- Before adding or upgrading a dependency, check its license metadata and update `THIRD-PARTY-NOTICES.md` and `THIRD-PARTY-INVENTORY.md` when applicable.
- Preserve license and copyright banners in bundled JavaScript, CSS, fonts, images, and generated browser assets.
- Existing non-FOSS or commercially conditioned dependencies are grandfathered only until replaced; do not expand their use without explicit approval.

### 11.1 Before Adding Any NuGet Package

1. **Search first**: Check `Directory.Packages.props` — if a package already handles the need, use it. Do not add a second library for the same domain.
2. **Try BCL/framework first**: If `System.*` or `Microsoft.*` provides the capability, use it. External packages are for capabilities the framework doesn't cover.
3. **One library per domain**: Any second library doing the same job as an existing one requires explicit justification.

**Four-question evaluation checklist:**
1. License: OSI-approved? If not, stop — existing policy.
2. Maintenance: Last commit within 12 months? If abandoned, find an alternative.
3. Transitive deps: Run `dotnet list package --include-transitive` after adding — any conflicts?
4. Necessity: Can the need be met with ~50 lines of BCL code? If yes, write it inline.

**What to update when adding a library:**
- `Directory.Packages.props` — add version under the appropriate property group (`$(MicrosoftExtensionsVersion)`, `$(SerilogVersion)`, etc.)
- `THIRD-PARTY-NOTICES.md` — license attribution
- `THIRD-PARTY-INVENTORY.md` — inventory entry

**Approved library table (one per domain — do not duplicate):**

| Domain | Approved | Do Not Add |
| :--- | :--- | :--- |
| JSON | `System.Text.Json` (BCL) | Newtonsoft.Json |
| Logging | `Serilog` | NLog, log4net, direct console sinks |
| Session store | `Microsoft.Data.Sqlite` | EF Core for engine use |
| PGP crypto | `PgpCore` | Standalone BouncyCastle |

---

## 12. Shared Report Runtime Assets

The report browser runtime has exactly one source of truth:

```
src/ETL-SQL.ReportRuntime/Resources/Shared/
```

Files copied under these host folders are generated sync outputs and must not be edited directly:

- `src/ETL-SQL.ReportPlayer/wwwroot/`
- `src/ETL-SQL.Portal/wwwroot/js/`
- `src/ETL-SQL.Portal/wwwroot/css/`
- `src/etl-sql-vscode/media/`

When changing report runtime JavaScript, CSS, themes, or shared browser dependencies:

Shared report runtime and designer modules live under
`src/ETL-SQL.ReportRuntime/Resources/TypeScript/`. The route-table module is generated from named
host endpoints; see the asset standards for regeneration. Their matching paths under `Shared/` (and the
concatenated offline bundle `report-runtime.bundle.js`) are generated; edit the TypeScript source.
`sync-assets.js` compiles TypeScript modules before bundling and copying.
Install the pinned compiler with `npm ci --prefix scripts/typecheck`. For sandbox development,
run `node scripts/compile-browser.mjs --watch` and reload after successful compilation. Sandbox
startup also prepares assets once. `sync-assets.js -Check` verifies compiled output without repairing it;
the browser type gate checks strict TypeScript plus remaining JavaScript. No Node step is added
to .NET builds; they verify the generated manifest from preparation. Portal-owned TypeScript lives
under `src/ETL-SQL.Portal/BrowserSources/` and emits to the existing `wwwroot/js/` URLs. See the asset
standards for source and output ownership.

**Generated browser files are not in Git.** Every compiler emit, the offline bundle, and every host copy
is ignored by an exact rule in `.gitignore` and rebuilt by preparation. A fresh clone has none of them,
so run the two commands above before the first build, and again after pulling changes to browser
sources. Published products still ship the JavaScript; Node.js is a build prerequisite only. After
adding, renaming, or deleting a TypeScript owner or a shared asset, run
`node scripts/browser-asset-ownership.mjs --write-ignore` and commit `.gitignore` with the change; the
pre-commit hook, pre-push, and CI fail if the ignore rules and the ownership inventory disagree, or if
a generated file is staged.

1. Edit the canonical file in `src/ETL-SQL.ReportRuntime/Resources/Shared/`, or its TypeScript owner
   when the JavaScript banner identifies generated output.
2. Run `node .\scripts\sync-assets.js`.
3. Run `node .\scripts\sync-assets.js -Check`.

Do not edit generated files. They are not tracked, preparation refuses to overwrite a hand-edited one, and the change would be lost on the next clone; make it in the owner and prepare again.

The sync writes `// @ts-nocheck` into each generated `.js` copy's banner. A host copy is byte-identical
to the canonical file, so the browser type gate would otherwise report every finding twice, under a path
nobody would fix it at. The canonical file is the one that is checked.

### Prototyping browser-side UI (no Docker)

Before changing a browser-side report/portal component, prototype and visually verify it in the **UI sandbox** at `tools/ui-sandbox/` (`pwsh -File tools\ui-sandbox\serve.ps1`) — do **not** spin up Docker or the full portal just to eyeball a JS/CSS change. It is a "stories" harness that imports the JavaScript delivery files directly. **↻ Reload** opens a fresh document, clearing the complete module cache while preserving the selected story, fixture, and theme, so JavaScript/CSS edits show immediately with no sync, Portal build, or catalog DB. Migrated TypeScript requires the compiler watcher described above; startup compiles once. It hosts the `designer.js` exports (`renderDag`, `createScriptEditor`, `createDesigner`) and extracted portal UI modules (e.g. `src/ETL-SQL.Portal/wwwroot/js/lineage-ui.js`); each surface is a story under `tools/ui-sandbox/stories/` driven by fixture data, with an injectable mock fetch (`mockApi.js`) for API-backed components. Add or extend a story when you change a surface. The sandbox is dev-only and does **not** replace the sync step above.

---

## 13. Source Boundary Rules for Agents

Before moving source files, projects, report runtime assets, or host-owned behavior, read **[Source_Boundary_Migration_Plan.md](./docs/architecture/roadmaps/source-boundary-migration-plan.md)**.

- Keep Core focused on shared language contracts, Engine focused on execution, Connectors focused on provider I/O, and host shells focused on hosting.
- Move linting, lineage, explain, dialect checks, help verification, and diagnostics toward `ETL-SQL.Analysis` in small, testable steps.
- Keep report semantics in the reporting layer; ReportPlayer, Portal, and VS Code should host reports, not fork manifest, style, visual, page, dataset, or chart behavior.
- Keep reusable report session hosting in `ETL-SQL.ReportHosting`; ReportPlayer and Portal may consume it, but Portal should not depend on Player for execution/session behavior.
- Preserve the VS Code extension's ecosystem-facing `src/etl-sql-vscode` folder/package naming unless there is a deliberate release plan.
- Do not start source cleanup with a broad restructure. Prefer one ownership boundary at a time, update docs/tests with the move, and leave compatibility shims while hosts migrate.

---

## 14. Developer Workflows & Utility Scripts

To assist in local development, compiling, and executing test suites, the repository includes several core scripts under the `scripts/` folder. Both PowerShell (`.ps1` for Windows) and Bash (`.sh` for Linux/macOS) scripts are provided.

For full usage and script details, refer to **[scripts/README.md](./scripts/README.md)**.

### Key Scripts Reference:
- **Build Debug Environment:** Compiles the .NET solution, Vite React UI components, and the VS Code TypeScript extension.
  - Windows: `.\scripts\build-debug.ps1`
  - Linux/macOS: `./scripts/build-debug.sh`
- **Smoke Tests:** Runs targeted categories of fast smoke tests (Core, Security, Reporting, Portal).
  - Windows: `.\scripts\test-smoke.ps1 -Lane all`
  - Linux/macOS: `./scripts/test-smoke.sh --lane all`
- **General Test Lanes:** Gateway script for named suites. Use `scripts/README.md` or the script's help for the current lane inventory.
  - Windows: `.\scripts\test-lane.ps1 -Lane fast`
  - Linux/macOS: `./scripts/test-lane.sh --lane fast`
- **SQLite Logic Tests (SLT) Corpus:** Runs the SLT verification engine against corpus files, writing output to teed timestamped logs in `slt_results/`.
  - Windows: `.\scripts\Test-SltCorpus.ps1 -CorpusOnly`
  - Linux/macOS: `./scripts/Test-SltCorpus.sh --corpus-only`
- **TRX Results Summarizer:** In Windows PowerShell, run `.\scripts\Parse-SltResults.ps1` to print a color-coded test run summary directly to the command prompt.

---

## 16. Breaking Change Protocol

A **breaking change** is any modification that could produce different results for identical script input. This includes:
- **Syntax changes** — keyword renamed, clause made required, operator removed
- **Semantic changes** — same syntax, different output (the silent and most dangerous kind)
- **Type system changes** — implicit coercions, NULL propagation edge cases
- **Runtime behavior** — pushdown decisions that change observable ordering or type coercions

### Protocol — follow all three steps when introducing a breaking change:

1. Add a `// COMPAT_BREAK: x.y` comment at the exact line of change in the source
2. Add an entry to `BREAKING_CHANGES.md` at repo root (format: `version | category | description | migration path`)
3. Write a regression test proving old vs. new behavior — mark the test class with `[Trait("CompatBreak", "x.y")]`

**Removing a deprecated form** (owner decision 2026-12-01) needs only its `BREAKING_CHANGES.md` line
and a changelog fragment: its deprecation warning already told users. Changes in results or behavior
always follow all three steps above.

**Deprecation window** (owner decision 2026-11-29; details in the
[repository hygiene strategy](docs/architecture/roadmaps/repository-hygiene-strategy.md#policy-hy01-owner-decisions)).
It covers what users write or run: syntax, options, CLI commands and flags, configuration keys,
file formats, and extension and Portal behavior.

- **Major break** (it breaks for most users, or changes results with no error): before 1.0, keep the
  old form working with a warning for at least 3 months and at least 3 releases. From 1.0, remove it
  only in the next major version.
- **Minor break** (it affects a small, lesser-used part, such as a new required argument on a rarely
  used function): before 1.0, remove it in the next minor version, still with a warning in between.
- **Every deprecation** emits a lint or runtime warning, names its removal version in the warning and
  in `BREAKING_CHANGES.md`, and gets a `### Deprecated` changelog entry.
- **Internal code, scripts, docs and evidence** have no window. Remove them once nothing needs them.

**Repository contents** (owner decisions 2026-12-01; see the strategy above):

- **Evidence:** commit only what CI reads plus one summary page per evidence family. Raw run output
  goes to Actions artifacts; evidence for a shipped release is attached to its release assets,
  because Actions artifacts expire.
- **Large files:** no Git LFS. Keep README media under about 5 MB per file, put larger media in
  release assets, and generate large test data at test time.
- **History:** never rewrite it (`git filter-repo`, force-push); commit IDs are cited as evidence.
- **Every top-level folder and script** is referenced by CI, a hook, code or a contributor guide, and
  its README or the docs index says what it is for.

### High-risk sites — apply extra scrutiny here:
- `ExpressionEvaluator.cs` — operator precedence, NULL propagation, implicit coercions
- `Evaluator.IsSqlPushdown()` — pushdown decisions change observable ordering/types
- `ExternalAggregateEngine`, `ExternalJoinEngine`, `ExternalWindowEngine`, `ExternalSortEngine` — spill behavior affects determinism
- `StatementParser.cs` — any removal of previously-valid syntax

**Do not add behavioral shims** ("run v1 semantics on a v3 engine"). Shims accumulate indefinitely and make the engine unmaintainable. The migration linter is the compatibility layer — build it when a major version ships with breaking changes, not before.

### 16.1 Versioning Rules

ETL-SQL strictly follows [Semantic Versioning 2.0.0](https://semver.org/). Agents must respect the following rules:

- **Pre-1.0.0 Releases (`0.y.z`):** The engine runtime is in active development. Breaking changes and syntax deprecations are allowed between minor versions (e.g., `v0.13.0` to `v0.14.0`) but MUST be logged in `BREAKING_CHANGES.md` and follow the deprecation process. Patch releases (e.g., `v0.14.1`) are reserved for bug fixes.
- **Post-1.0.0 Releases (`1.y.z` and beyond):** 
  - **Minor versions (`1.x.0`):** New features, connector additions, or enhancements. Must be strictly backwards-compatible; no breaking changes are permitted.
  - **Patch versions (`1.x.y`):** Backward-compatible bug fixes and security hotfixes only.
  - **Major versions (`x.0.0`):** Reserved for breaking changes, syntax removals, and paradigm shifts.

### 16.2 Branching Model

- **No direct commits to `main` or `dev`.**
- Active development happens on the **release branch for the version in flight** (e.g. `release/v0.19.0`). Branch features and fixes off that branch, not off `dev` or `main`, and open pull requests back into it.
- After a stable release is tagged, critical bug fixes and security hotfixes are applied (or cherry-picked) to that version's `release/vX.Y.Z` branch, shipped as a patch, and merged forward.
- Batch work into a single push. Regular push/PR CI uses the shared impact manifest; shared or
  unknown changes select broad coverage, and on a release branch the nightly run adds the slow lanes. Full frozen-candidate certification selects every required
  lane. Preserve immutable candidate runs and recover unchanged inputs with failed-job-only retries.

### 16.3 Release Flow

Full procedure: **[release-checklist.md](./docs/releases/release-checklist.md)**. The mechanical sequence:

1. Finish versioning, changelog, release notes, dates and source preflight before freezing the SHA.
2. Run full hosted CI/CodeQL (including Engine Certification), native packages and MSI/DEB
   installed certification on that exact candidate. Independent hosts may run in parallel.
   Complete the checklist's deployment/operator evidence too.
3. Review retained results and hashes. Use failed-job-only retries for unchanged inputs. Source changes require a new candidate. `Master-Release.ps1` remains a local
   packaging/diagnostic tool; it is not an additional publication build.
4. Tag only through the **Tag Release** workflow (`tag-release.yml`) after all applicable evidence
   is accepted and the owner approves the `release-approval` environment. The tag-triggered
   `.github/workflows/release.yml` verifies and promotes certified packages, generates consolidated
   checksums, SBOM and provenance, and calls `publish-marketplace.yml`. It does not rebuild macOS
   packages.

**Register new dispatch-only workflows on `main` when you create them.** GitHub accepts
`workflow_dispatch` (and lists the workflow) only once the file exists on the default branch; a
workflow that lives only on a release branch returns 404 when dispatched. When a change adds a
workflow with no push or pull_request trigger, land at least a stub of it on `main` in the same
release cycle (v0.22.0's Tag Release and Publish to Marketplace each needed an emergency PR to
`main` at release time).

Regular CI is impact-selected. Explicit full certification includes Docker integration and the
cross-platform enterprise/browser lanes. Since v0.22.0 the EBNF, SLT, spill and scale checks run in
the hosted Engine Certification job, so no workstation run is part of the release. Green regular CI
alone cannot authorize publication. The spill lane (the corpus again with spill thresholds of a
few rows) runs in the hosted Spill Certification jobs every night, and on a push that changes code
that could lose data or the build. The local pre-release gate (`Test-PreRelease`) stays an optional developer tool; release
drivers no longer read its state.

Hosted PR native packages skip ReadyToRun precompilation while retaining self-contained bundles
and the selected installed/CLI/webview checks. Local, nightly and full manual
certification keep ReadyToRun enabled. Publication requires typed optimized-package evidence and
cannot promote the faster PR artifacts. Their complete hosted timing still needs measurement.

---

## 17. Syntax Consistency Rules

These rules apply when **adding new language syntax** (keywords, statements, or connection options) to the engine.

### Keyword tokens
All ETL-SQL keywords must be **UPPERCASE, underscore-separated**: `ENGINE_COMPAT`, `WEEK_START_DAY`, `SCRIPT_HASH_POLICY`, `REQUIRE`. Never CamelCase, never mixed-case tokens.

### When to add a keyword vs. a connection option
- **Add a keyword** when: the concept is part of core control flow — an ON/OFF toggle, a mode selection between fundamentally different behaviors
- **Add a connection option** when: it is a configuration value, connector-specific, or optional-by-default
- Never add a keyword for something that varies per-connector or is optional

### Statement naming convention
- AST record: `{Verb}{Noun}Statement` — `SetEngineCompatStatement`, `RequireVersionStatement`, `CreateConnectionStatement`
- Handler: `{Verb}{Noun}StatementHandler` — must match the record name exactly
- AST record properties: **PascalCase** — `TargetTable`, `ConnectionName`, `CompatVersion`, `IfNotExists`
- No abbreviations except universally understood ones (`Sql`, `Id`)

### Option value conventions
| Value type | Form | Example |
| :--- | :--- | :--- |
| Boolean | `ON`/`OFF` or `TRUE`/`FALSE` — pick one, never accept both silently | `POOLING = TRUE` |
| Numeric | Unquoted | `TIMEOUT_SECONDS = 30` |
| String | Single-quoted | `SERVER = 'localhost'` |
| Enum | UPPERCASE, normalized — never expose raw provider casing | `SSL_MODE = 'REQUIRED'` not `'Required'` |

---

## 18. Triage & Defect Principles — A Wrong Answer Outranks a Crash

All agents, contributors, and maintainers must strictly adhere to this core engineering rule:

- **A defect that returns a wrong answer is more serious than one that fails / crashes**, and must be treated as at least **P0** regardless of how narrow the trigger appears.
  - A crash is self-reporting: execution stops immediately, operators are notified, and nothing downstream consumes corrupt data.
  - A wrong answer / silent data corruption is silently consumed: written to destination databases, incorporated into reports, and acted upon by downstream business logic without warning.
- **Never trade a wrong answer for a crash.** Correct-but-crashing (e.g. silently declining a spill path and causing out-of-memory crashes on large datasets) is not a fix; it is merely substituting one defect for another.
- **Reproduction & Regressions:** When filing or fixing a data correctness bug, always create a deterministic reproducer that asserts directly on *behavior and output correctness*, not internal plan selection or memory thresholds.

### 18.1 Execution Recovery — Manual Recovery First

Automatic recovery is an earned capability, not an assumed one. The same rule as above applies: an uncertain effect reported as "failed, nothing happened" is a wrong answer.

- **Interrupted means uncertain** unless its outcome can be positively established. Stop automatic progression, keep the evidence, report the interruption, and do not repeat uncertain effects automatically.
- **Burden of proof is on recovery.** Retry, resend or resume automatically only when affirmative evidence shows it is safe and authorized, within the configured retry policy and attempt limits. Absence of evidence that an effect happened is not evidence that it did not. A previously completed step does not make re-running the whole job safe.
- **Manual recovery is a normal outcome**, not a defect to engineer away. Give authorized users disclosure-safe facts: attempt identity, the interrupted statement, confirmed, rolled-back and uncertain effects, what was never attempted, correlation identifiers, and why automatic recovery was withheld. Keep facts and unknowns visibly separate. Reuse the effect register and attempt records; do not build a separate recovery framework.
- **Refuse execution only for execution-safety reasons**: authorization, isolation, governance, or effect accounting that cannot be established. "Automatic recovery is not available" is never enough on its own to refuse a statement, connector or route. Do not make automatic recovery a prerequisite for supporting a connector.

---

## 19. Cross-Platform Line Endings & Pre-Push Validation

To prevent cross-platform CI failures and avoid wasting 1-hour GitHub Actions runs:

1. **Enable and Verify Repository Hooks**:
   - Once per clone, run `git config core.hooksPath scripts`. The same command works on every
     platform and requires no symlink or elevation.
   - Before the first commit, verify `git config --get core.hooksPath` returns `scripts`.
   - Do not bypass commit or push hooks unless the reported failure is proven unrelated to the staged
     change and the staged diff has been validated independently. Record the bypass and the unrelated
     failure in the handoff.
   - Hooks must inspect staged content for commit-specific checks. If a hook blocks a commit because
     of unrelated unstaged files, fix the hook's scope instead of formatting, staging, or modifying
     someone else's work.
2. **Shell Scripts (`.sh`) Must Use LF**:
   - Shell scripts (`*.sh`) and systemd units (`*.service`) must strictly use LF line endings (CRLF causes `bad interpreter` / bash syntax errors on Linux runners).
   - Normalize with: `node scripts/check-shell-line-endings.js --fix`
3. **Shared Report Runtime Assets Must Use LF**:
   - Edit shared runtime/designer modules in `src/ETL-SQL.ReportRuntime/Resources/TypeScript/`, Portal modules in `src/ETL-SQL.Portal/BrowserSources/`, and retained styles/vendor assets in `Resources/Shared/`. Run `node .\scripts\sync-assets.js` followed by `node .\scripts\sync-assets.js -Check`; never edit generated JavaScript.
4. **C# Text/Doc Assertions Must Normalize Line Endings**:
   - When writing C# tests that read markdown or text files from disk via `File.ReadAllText()`, never assume `\r\n` or `\n`. Always use `.Replace("\r\n", "\n")` or regex `\r?\n` for cross-platform stability.
5. **Pre-Push Validation**:
   - The pre-push hook runs the fast tier: an environment check (`scripts/Test-Environment.ps1`),
     lane selection (`scripts/select-ci-lanes.mjs` — exiting immediately on docs-only changes),
     source preflight, and formatting for code/config changes. CI runs the full impacted lanes and
     is what certifies a commit.
   - Before a risky or broad batch, run the complete local set: `.\scripts\Test-PrePush.ps1` (or
     push with `ETLSQL_PREPUSH_FULL=1`). It adds the browser type and lint gates, the consumer
     contracts, smoke tests and, when selected, the extension and browser checks; broad runs have
     measured about twelve minutes. These are observations, not timeout guarantees.
   - The `integration`, `perf` and `benchmarks` lanes of `scripts/test-lane.ps1` run
     `scripts/Test-Environment.ps1 -For Integration` or `-For Timing` first and stop in seconds
     when the machine is not ready. A timing lane must not start on a busy machine. CI skips the
     check; `-SkipEnvironmentCheck` skips it locally.

---

*For a complete syntax walkthrough, start at [Getting Started](docs/guides/onboarding/getting-started.md), then use the [Syntax Index](docs/syntax-index.md) to find the focused reference page for each statement, function, or option.*
