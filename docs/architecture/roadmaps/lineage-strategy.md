# Lineage & Data Governance Strategy

> [!IMPORTANT]
> **Active but unaudited strategy.** Treat this as a roadmap candidate, not current product reference. Before implementing from this file, audit it against `docs/reference/statements/lineage.md`, `Docs/Architecture/Engine.md`, the current lineage analyzer, and report/portal behavior.

**Status:** Active/partially stale strategy — audit before implementation
**Date:** 2026-05-04  
**Scope:** All enhancements to the ETL-SQL lineage tracking, tag system, and data governance capabilities. This is a priority feature — it is a core selling differentiator of ETL-SQL over generic ETL tools.

---

## Why This Matters

ETL-SQL already tracks column-level lineage and carries metadata tags through transformation chains. That foundation is ahead of most tools in this space. The gap is that the system is currently an island: lineage is human-readable (ASCII tree, Mermaid diagram) but not machine-readable, tags are completely ungoverned (any `@anything` is valid), transformations are invisible (you know *what* columns fed a result but not *what happened* to them), and the system has no awareness of database-side objects or reports as part of the lineage chain.

Closing these gaps turns ETL-SQL lineage from a developer convenience into an enterprise governance capability. The specific business cases this unlocks:

- **GDPR / CCPA compliance** — trace every column containing PII from source to output, including every transformation applied
- **SOX audit trails** — prove that financial data was not altered beyond documented transformations
- **Data catalog integration** — surface ETL-SQL lineage in tools like DataHub, Collibra, Alation, and Apache Atlas where the rest of the organization's metadata lives
- **Impact analysis** — "if I change the source table schema, what downstream outputs are affected?"
- **Data quality stewardship** — owner and quality tags create clear accountability chains

---

## Product Intent — Metadata and Lineage as ETL Deliverables (Product Owner, 2026-12-16)

**Status:** Product architectural intent. Not an implementation plan. The detailed architecture and any new public syntax need Product Owner design approval, under the same gate as [Open Question 5](#5-enterprise-data-source-identity-and-disclosure-product-owner-direction-2026-12-16) ([#266](https://github.com/etl-sql/ETL-SQL/issues/266)). No release committed.

Metadata and lineage are first-class ETL deliverables, not just documentation inside one script or diagnostics from one run. ETL-SQL moves, transforms and loads business data, and it must equally carry the knowledge about that data: move it, transform it, preserve it and pass it on to downstream consumers.

**Intended workflow.**
1. An upstream ETL developer publishes a warehouse dataset together with its business metadata, data quality information and lineage.
2. A downstream ETL developer or report writer, who may not have access to the original scripts, retrieves the authorized metadata and lineage for that dataset. They extend it with further transformations and publish it for later consumers.
3. A business report user can see where the displayed data came from, what transformations happened, which business definitions apply and what limitations matter, subject to the disclosure policies that apply.

**Principles.**
- Metadata and lineage stay meaningful after the run that produced them.
- Scripts written independently can add to one connected lineage history.
- Stable enterprise dataset identities connect upstream knowledge to downstream knowledge (see Open Question 5).
- Metadata supports inheritance, transformation, extension and conflict resolution.
- Data, metadata and lineage stay correctly linked to the versions and execution outcomes they apply to.
- Security and disclosure policies apply at every stage: publication, storage, import, composition and presentation.
- Downstream consumers can understand authorized provenance without access to the original scripts or to protected infrastructure details.
- Upstream metadata and lineage are not duplicated unnecessarily.

**Existing mechanisms to assess and reuse first.** Any design must assess these against the workflow before proposing anything new:
- `EXPORT LINEAGE` / `IMPORT LINEAGE` (OpenLineage handoff between scripts; [end-to-end two-script cookbook](../../cookbooks/etl/end-to-end-lineage.md));
- curated tag and lineage import ([cookbook](../../cookbooks/etl/importing-curated-lineage.md));
- tag inheritance, `eng.tags` and the tag functions;
- cross-run `eng.lineage_history` and the Portal lineage catalog;
- data quality rules and the stewardship views.

This list is not a gap assessment, and none has been done.

**Relationship to existing tracking.**
- Correct inheritance and propagation within a run is a prerequisite. #159 (MERGE tag propagation, alias datasets) and #267–#269 (physical identity in runtime, export and restore) stay bounded corrections under their current ownership.
- Durable identity, persistence and disclosure belong to #266 and stay gated.

**Documentation and QA expectation (future).** Tutorials, guides and independent QA for this capability should show complete multi-script workflows from producer to consumer, not only isolated metadata and lineage commands. This adds no scope to v0.24.0 release gates.

---

## Open Metadata and Lineage Ecosystem (Product Owner, 2026-12-16)

**Status:** Product principle and architectural direction. It supplements [Product Intent](#product-intent--metadata-and-lineage-as-etl-deliverables-product-owner-2026-12-16) and [Open Question 5](#5-enterprise-data-source-identity-and-disclosure-product-owner-direction-2026-12-16) and sits under the same Product Owner design gate ([#266](https://github.com/etl-sql/ETL-SQL/issues/266)). It does not authorize a new issue, a release commitment, a design initiative or implementation work. Mandatory security remediation continues without interruption.

**Principle.** ETL-SQL takes part in an open metadata and lineage ecosystem. Organizations do not have to run all their data processing through ETL-SQL, and they do not have to adopt an ETL-SQL-specific metadata repository. They keep ownership of their pipelines, database objects, metadata storage, governance processes and stewardship solutions.

**Interoperability.**
- OpenLineage is the preferred external lineage exchange standard. This is subject to detailed design and a compatibility assessment.
- The architecture should support these concepts:
  - native ETL-SQL metadata and lineage capture;
  - import and export of standardized external lineage records;
  - user-defined translation of metadata and lineage kept in relational tables, files, catalogs or other supported sources;
  - composition of native and externally produced knowledge;
  - downstream consumption by ETL pipelines, reports, dashboards and external systems.
- Prefer standard OpenLineage facets where they fit. Consider documented extensions only where they are needed.
- Organizations are not required to rewrite stored procedures, views or external pipelines in ETL-SQL (compare [Phase 7](#phase-7--view--stored-procedure-transparency): best-effort transparency, never a requirement).
- External metadata producers are not required to use OpenLineage internally. Translation into the exchange form is the integration point.

**Stewardship models.** Portal Stewardship stays the native, integrated stewardship solution for ETL-SQL ([data stewardship strategy](data-stewardship-strategy.md)). The future architecture should also consider authorized imports of external metadata and OpenLineage into Portal, so that organizations can build a broader enterprise stewardship view if they want one. These three deployment models are equally valid:
1. native ETL-SQL stewardship through Portal;
2. extended Portal stewardship that combines native and external knowledge;
3. stewardship solutions owned by the organization or a third party, with no Portal dependency.

Portal stays optional for engine-level metadata and lineage interoperability.

**Stewardship and deployment profile independence.** Metadata, lineage and stewardship are ETL-SQL capabilities. They are not exclusive to Portal.
- Preserve the existing [deployment profile architecture](../deployment-profiles.md) and the functionality available through the CLI. In particular, Solo/Workstation does not need Portal for correct lineage (§7.1), and lineage and governance semantics stay common across profiles (§3.1).
- External metadata and OpenLineage import, identity resolution, composition, storage integration and authorized disclosure are shared capabilities. They are reached through the interfaces and deployment profiles where they belong.
- Portal provides a web experience for these capabilities. It is not a separate metadata and lineage implementation.
- Do not add an unnecessary Portal dependency or an artificial deployment profile restriction. Keep the legitimate security, administration and infrastructure boundaries of each deployment profile, such as server-derived authority and separately authorized control and data planes (§6).

**Existing deployment profile contract (Product Owner clarification, 2026-12-16).** This is an existing architectural constraint, not a new initiative. The #266 architecture must conform to:
- [Deployment profiles](../deployment-profiles.md): §3.1 (common semantics), §6 (invariants), §7.1 (Solo needs no Portal), and §15 (feature-work questions, including that "portable evidence and script semantics must not become Portal-only without an explicit architectural reason");
- [Deployment profile standards](../standards/deployment-profile-standards.md): the [smallest safe capability form](../standards/deployment-profile-standards.md#smallest-safe-capability-form) (the quality/stewardship row) and the [feature-design portability review](../standards/deployment-profile-standards.md#feature-design-portability-review) questions;
- [Deployment profile strategy](deployment-profile-strategy.md): [§4.3 One Semantic Model](deployment-profile-strategy.md#43-one-semantic-model) and [§4.4 Smallest Safe Surface](deployment-profile-strategy.md#44-smallest-safe-surface).

Metadata, lineage, quality, reporting and stewardship semantics are shared ETL-SQL capabilities. Future external metadata and OpenLineage import, composition, identity resolution and authorized export keep the smallest safe deployment profile principle. Portal may add visualization, collaboration and administration on top, without becoming an unnecessary prerequisite for the underlying metadata and lineage operations. No additional assessment or implementation is authorized.

**Architectural boundaries.**
- Prefer one shared internal metadata and lineage representation, with common identity resolution, composition, validation and disclosure enforcement. This is the same centralization that Open Question 5 requires for identity and security.
- Avoid separate, incompatible lineage implementations across the engine, Portal, Studio ([#209](https://github.com/etl-sql/ETL-SQL/issues/209)) and the reporting surfaces.
- Distinguish declared, inferred, observed and unknown provenance. Preserve source attribution, the version associations that apply, and trust boundaries.
- Assess existing capabilities before proposing new commands, interfaces or storage requirements.

**Existing capabilities to verify in the #266 design review.** Verify CLI and Portal coverage before proposing anything new. This list is a starting inventory, not a gap assessment, and no assessment has been done:
- OpenLineage exchange: [`EXPORT LINEAGE ... AS OPENLINEAGE`](../../reference/statements/session-control/export-lineage.md) and [`IMPORT LINEAGE`](../../reference/statements/session-control/import-lineage.md). Import accepts a file or a JSON variable, records seed rows as `IMPORTED`, and matches on the canonical connection URI rather than the script alias.
- User-defined translation: the [curated lineage and tag import pattern](../../cookbooks/etl/importing-curated-lineage.md), which projects relational catalog rows into tags with `INSERT TAG`.
- Catalog enrichment: connector `GetCatalogProvider()` / `ICatalogMetadataProvider` ([connector architecture](../connectors.md); [Phase 6](#phase-6--database-catalog-metadata-import)), coordinated with #207 and #208.
- Cross-run storage and query: `ILineageCatalogStore`, `eng.lineage_history`, and remote catalog queries through an Orchestrator connection ([lineage architecture §4](../lineage.md)).
- CLI stewardship: [`etl-sql scan`](../../reference/cli/scan.md) for stewardship gaps.
- Portal stewardship: `/api/catalog/stewardship`, `/api/catalog/impact` and the Portal stewardship views ([data stewardship strategy](data-stewardship-strategy.md), [Portal architecture](../portal.md)).
- Deployment profile conformance: the three deployment profile documents listed above, including the standards matrix row for quality and stewardship.
- Provenance kinds today: static analysis (inferred), runtime recording (observed) and `IMPORTED` seed rows. How these map to declared, inferred, observed and unknown has not been assessed.

**Relationship to existing tracking.** Bounded corrections are unchanged: #159 (v0.24.0), #267, #268 and #269 (including OpenLineage export identity in #269). [Data stewardship strategy Phase 7](data-stewardship-strategy.md#phase-7---external-catalog-sync) (external catalog sync: stable external IDs, conflict rules, reconciliation) is the stewardship-side counterpart and should be designed together with #266, not separately.

---

## Metadata and Lineage Security Boundaries (Product Owner, 2026-12-16)

**Status:** Product Owner direction. It supplements [Product Intent](#product-intent--metadata-and-lineage-as-etl-deliverables-product-owner-2026-12-16), [Open Metadata and Lineage Ecosystem](#open-metadata-and-lineage-ecosystem-product-owner-2026-12-16) and [Open Question 5](#5-enterprise-data-source-identity-and-disclosure-product-owner-direction-2026-12-16), under the same Product Owner design gate ([#266](https://github.com/etl-sql/ETL-SQL/issues/266)). It does not authorize a new security initiative, implementation work or any expansion of the current release scope. Existing mandatory security corrections and release gates are unchanged.

**Responsibility boundary.**
- ETL-SQL protects metadata and lineage within its own execution, storage, processing, presentation and publication boundaries.
- Organizations are responsible for the classification and appropriateness of metadata their users write, for the security of external repositories, and for storing and distributing authorized exports once they are outside ETL-SQL's control.
- ETL-SQL is not intended to provide comprehensive data loss prevention or automatic discovery of sensitive content.

**Security requirements the future design must account for.**
- Business data, metadata, lineage and technical provenance can be authorized independently where that applies.
- Reports, dashboards and external consumers receive metadata and lineage projections that fit their audience.
- Authorization and sanitization happen before information is delivered. Client-side visibility controls are not a protection.
- Applicable protection requirements are preserved through capture, import, transformation, composition, persistence and export.
- Existing connection, secret, identity and disclosure protection contracts are enforced consistently on every surface.
- External metadata is untrusted. It needs safe rendering, schema validation and bounded resource consumption.
- Dataset identity reconciliation is authorized, and external producer attribution is preserved.
- Information is not disclosed across organizations, tenants or workspaces without authorization, where those boundaries apply.
- Security-relevant metadata management and publication operations are audited appropriately.

**Architectural constraints.**
- Reuse existing authorization, governance, classification and protection mechanisms wherever they fit. Do not introduce a separate metadata security architecture without demonstrated need and Product Owner approval.
- Keep the smallest safe deployment profile principle ([existing deployment profile contract](#open-metadata-and-lineage-ecosystem-product-owner-2026-12-16)). Portal must not become a prerequisite for metadata security or interoperability.
- **Hosted enforcement and portable publication are different.** ETL-SQL enforces access to information it hosts. Once an authorized artifact (for example an OpenLineage export or a published report) has left ETL-SQL's control, ETL-SQL does not claim ongoing access control over it. Protection for a portable artifact is decided at the time it is produced: what it includes, sanitizes or omits.

**Existing protection mechanisms to assess first.** Before any additional permissions, commands or configuration are proposed, the #266 design assesses what already exists. This is a starting inventory, not a gap assessment, and no assessment has been done:
- Connection and secret protection: `SECRET:name` references, masked connection catalog detail and rejection of raw credentials in shared connections ([Portal architecture](../portal.md)); path, egress and execution-limit controls ([security configuration](../../administration/platform/config/security-configuration.md)).
- Identity and disclosure: [Open Question 5](#5-enterprise-data-source-identity-and-disclosure-product-owner-direction-2026-12-16) (alias versus physical versus enterprise identity, authorized disclosure); [verified viewer context](../decisions/verified-viewer-context.md).
- Authorization: Portal folder, report, dataset and shared connection ACLs, and tenant-scoped catalog ACL resolution ([Portal architecture](../portal.md)).
- Tenant and workspace boundaries: server-derived tenant context and tenant storage scope ([SaaS tenant isolation](../saas-tenant-isolation.md) §6.1, §10); deployment profile invariants ([deployment profiles](../deployment-profiles.md) §6).
- Classification: the [Phase 1](#phase-1--standard-tag-library) security and privacy tags, tag inheritance, and [Open Question 2](#2-pii-enforcement--lint-rules).
- Safe rendering of untrusted content: the [constrained HTML visuals](../decisions/constrained-html-visuals.md) threat model and sanitizer.
- Auditing: the Portal `AuditLog` and the fail-closed remote audit outbox ([Portal architecture](../portal.md)).

**Work management.** Security takes part in the eventual #266 architectural design review. These principles are recorded here and in #266. Nothing else is tracked separately.

---

## Current State

### What Exists and Works Well

- **Column-level lineage** via dual static analysis (`LineageAnalyzer` runs before execution) and runtime recording in statement handlers. Captures SELECT, INSERT, UPDATE, MERGE, BULK INSERT, EXECUTE PUSHDOWN.
- **Metadata inheritance** — tags on source columns flow forward to derived columns automatically. If `@pii: true` is on a source column, the inheritance mechanism will carry it forward (once `pii` is defined as a standard tag).
- **`/* @tag: value; */` inline syntax** on both column references and table references in SELECT statements.
- **Script-level metadata** via file header comments; auto-injection of `author` and `engine_version`.
- **`SELECT * FROM LINEAGE`** virtual table — lineage is queryable as data.
- **ASCII tree + Mermaid diagram** output, with Markdown export.
- **SQLite session persistence** — lineage survives session reloads.
- **`eng.tags`**, `GET_TAGS()`, `GET_TAG_VALUE()` for programmatic access.
- **Thread-safe, deduplicated** recording with position-based dedup keys.

### Known Gaps

1. **Tags are ungoverned** — `@pii: true`, `@PII: YES`, and `@is_pii: 1` are treated as three different tags. No standard catalog, no type enforcement, no required fields.
2. **Transformations are invisible** — `LineageEntry.Operation` captures the SQL statement type (SELECT, INSERT) but not what happened inside the expression. CASE expressions, function calls, and arithmetic are unrecorded.
3. **No standard tags defined** — only `@d` (description) is special-cased. `@pii`, `@sensitive`, `@owner`, etc. don't exist as recognized concepts.
4. **Tag query is awkward** — the `Metadata` column in the LINEAGE virtual table is a JSON string. Finding all PII columns requires `WHERE JSON_VALUE(Metadata, '$.pii') = 'true'`.
5. **Report definitions produce no lineage** — `CREATE VISUAL` and `CREATE DATASET` are invisible to the lineage graph.
6. **No OpenLineage export** — the only export is Markdown + Mermaid. No interoperability with DataHub, Airflow, Collibra, Alation, Marquez, or Apache Atlas.
7. **No database catalog import** — column descriptions, PK/FK relationships, and data classification labels sitting in connected databases are never imported as tags.
8. **Cycle detection uses a hardcoded limit of 20** — a silent failure with no user warning. Reachable in complex multi-stage pipelines.
9. **FOREACH/FOR loop lineage is incomplete** — iteration structure is collapsed; multiple source partitions appear as a flat source list.
10. **No view or stored procedure transparency** — lineage stops at the database object name. If a VIEW reads from 3 tables, ETL-SQL only knows about the view, not its upstream tables.

---

## Phase 1 — Standard Tag Library

**Priority: Start immediately**  
**Effort: Small (2–3 days)**  
**Deliverables:** `docs/reference/statements/lineage.md`, updated `Help/Operations/LINEAGE.md`, updated `Grammar.md`

No engine changes. This phase defines the standard vocabulary so everything built in subsequent phases has a consistent foundation to stand on.

### Standard Tag Catalog

See `docs/reference/statements/lineage.md` for the full reference. Summary of the 20 standard tags defined across five domains:

**Security & Privacy (engine will eventually enforce these)**

| Tag | Type | Values |
|-----|------|--------|
| `@pii` | boolean | `true` / `false` |
| `@phi` | boolean | `true` / `false` |
| `@pci` | boolean | `true` / `false` |
| `@sensitive` | boolean | `true` / `false` |
| `@classification` | enum | `public` / `internal` / `confidential` / `restricted` |
| `@encrypted_at_rest` | boolean | `true` / `false` |

**Ownership & Stewardship**

| Tag | Type |
|-----|------|
| `@owner` | string (team or individual) |
| `@domain` | string (Finance, HR, Sales, etc.) |
| `@steward` | string (accountable person) |
| `@contact` | string (email or Slack) |

**Quality & Freshness**

| Tag | Type | Values |
|-----|------|--------|
| `@freshness` | duration | `1h`, `24h`, `7d`, etc. |
| `@sla` | string | free-form SLA description |
| `@quality` | enum | `gold` / `silver` / `bronze` |
| `@nullable` | boolean | `true` / `false` |

**Documentation**

| Tag | Type | Notes |
|-----|------|-------|
| `@d` | string | Already special-cased; description with inheritance |
| `@example` | string | Canonical example value |
| `@unit` | string | USD, kg, percent, ISO-3166, etc. |
| `@format` | string | YYYY-MM-DD, E.164, etc. |

**Source Traceability**

| Tag | Type | Values |
|-----|------|--------|
| `@source_system` | string | Salesforce, SAP, Snowflake, etc. |
| `@source_table` | string | Original table in the source system |
| `@load_pattern` | enum | `full` / `incremental` / `cdc` |

### What "Recognized" Means at This Stage

In Phase 1, "recognized" means:
- Documented in `docs/reference/statements/lineage.md` and the help system
- Listed in the intellisense provider so TUI and VS Code autocomplete suggest them
- Displayed with distinct visual treatment in LINEAGE output (e.g., security tags highlighted in red)

Enforcement (type-checking, required-field validation) comes in Phase 3.

---

## Phase 2 — Transformation Recording

**Priority: High — start after Phase 1**  
**Effort: Medium (1–2 weeks)**  
**Files:** `ETL-SQL.Core/LineageTracker.cs` (LineageEntry and runtime state), `ETL-SQL.Analysis/Lineage/LineageAnalyzer.cs`, `ETL-SQL.Analysis/Lineage/LineageGraphRenderer.cs`, `ETL-SQL.Engine/Storage/LineageDataSource.cs`

### New Fields on LineageEntry

```csharp
public TransformationKind TransformationKind { get; init; } = TransformationKind.Unknown;
public string? TransformationExpression { get; init; }          // raw SQL text of expression
public IReadOnlyList<string>? FunctionsApplied { get; init; }  // e.g. ["UPPER", "TRIM", "CONCAT"]
```

```csharp
public enum TransformationKind
{
    Unknown,          // default — expression too complex to classify or analysis not run
    PassThrough,      // SELECT col  — no transformation, direct reference
    Rename,           // SELECT col AS other_name — identity with alias only
    Cast,             // CAST(col AS type) or implicit coercion
    FunctionCall,     // UPPER(col), TRIM(col), DATEADD(...)
    CaseExpression,   // CASE WHEN ... THEN ... END
    Arithmetic,       // col * 1.1, price - discount
    StringOperation,  // CONCAT, +, ||
    Aggregation,      // SUM, COUNT, AVG, MIN, MAX
    WindowFunction,   // ROW_NUMBER(), LAG(), LEAD(), RANK()
    Conditional,      // IIF, COALESCE, NULLIF, ISNULL
    Literal,          // 'hardcoded value' with no source column reference
    Subquery          // (SELECT ...) inline subquery
}
```

### LineageAnalyzer Changes

The analyzer already walks `SelectColumn.expression`. It needs to:

1. **Classify the expression** — inspect the root expression node type and the subtree:
   - `ColumnReferenceExpression` with no wrapping → `PassThrough` (or `Rename` if alias differs)
   - `FunctionCallExpression` at the root → `FunctionCall`; collect all function names in the subtree
   - `CaseExpression` anywhere in the subtree → `CaseExpression`
   - `BinaryExpression` with arithmetic operators → `Arithmetic`
   - `FunctionCallExpression` whose name is in the aggregation set → `Aggregation`
   - `FunctionCallExpression` whose name is in the window function set → `WindowFunction`
   - `LiteralExpression` with no column references → `Literal`

2. **Capture the expression text** — use the `StartOffset` / `EndOffset` from the AST node to slice the raw script text. Store as `TransformationExpression`.

3. **Collect function names** — recursive walk of the expression AST, collect every `FunctionCallExpression.FunctionName`.

### Output Changes

**ASCII tree** (`LineageGraphRenderer`):
```
LINEAGE #order_summary
  ├── total_revenue
  │   ├── SOURCE: orders.amount
  │   │   TRANSFORM: Aggregation — SUM(amount)
  │   └── @unit: USD; @pii: false
  ├── customer_tier
  │   ├── SOURCE: customers.lifetime_value
  │   │   TRANSFORM: CaseExpression
  │   │   EXPR: CASE WHEN lifetime_value > 10000 THEN 'Gold' ...
  │   └── @d: Derived from lifetime spend thresholds
  └── normalized_name
      ├── SOURCE: customers.first_name
      │   TRANSFORM: StringOperation — UPPER, TRIM, CONCAT
      ├── SOURCE: customers.last_name
      │   TRANSFORM: StringOperation — CONCAT
      └── @pii: true (inherited)
```

**LINEAGE virtual table** — add new columns: `TransformationKind`, `TransformationExpression`, `FunctionsApplied` (pipe-delimited string or JSON array).

**Mermaid export** — add transformation type as edge label: `source_col -->|"SUM (Aggregation)"| target_col`

### OpenLineage Alignment

`TransformationKind` maps directly onto the OpenLineage `columnLineage` facet transformation subtypes:
- `PassThrough` / `Rename` → `DIRECT` / `IDENTITY`
- `FunctionCall`, `CaseExpression`, `Arithmetic`, etc. → `INDIRECT` with subtype and description

This makes Phase 2 a prerequisite for a complete Phase 5 export.

---

## Phase 3 — Tag Governance & Query Ergonomics

**Priority: Medium-high**  
**Effort: Medium (1–1.5 weeks)**  
**Files:** `LineageTracker.cs`, `LineageDataSource.cs`, new `LineageTagsDataSource.cs`, `IExecutionContext.cs`, `LineageStatementHandler.cs`, lint rules

### `eng.tags` Virtual Table

A flat key-value projection of all tag data, making tag queries first-class:

```sql
-- Current (awkward):
SELECT * FROM LINEAGE WHERE JSON_VALUE(Metadata, '$.pii') = 'true';

-- Canonical:
SELECT * FROM eng.tags WHERE tag_name = 'pii' AND tag_value = 'true';

-- Find all PII columns and their owners:
SELECT lt.target_table, lt.target_column, lt.tag_value AS pii,
       lo.tag_value AS owner
FROM eng.tags lt
LEFT JOIN eng.tags lo
    ON lo.target_table = lt.target_table
    AND lo.target_column = lt.target_column
    AND lo.tag_name = 'owner'
WHERE lt.tag_name = 'pii' AND lt.tag_value = 'true';
```

Schema: `(target_table, target_column, tag_name, tag_value, scope)`  
`scope` is `column`, `table`, or `script`.

### HAS_TAG() Function

```sql
-- In WHERE clauses on the LINEAGE virtual table
SELECT * FROM LINEAGE WHERE HAS_TAG('pii', 'true');
SELECT * FROM LINEAGE WHERE HAS_TAG('classification');    -- any value
```

### Cycle Detection Fix

Replace the hardcoded `maxDepth = 20` in `GetAncestors()` with proper visited-set cycle detection. When a cycle is detected, surface a warning in the lineage output rather than silently truncating:

```
WARNING: Lineage cycle detected at #staging_table → #raw_data → #staging_table
         Ancestry walk terminated at cycle boundary.
```

### FOREACH / FOR Loop Lineage

Add iteration context to lineage recording inside loop statement handlers. The `LineageEntry` already has `Metadata` — record `@loop_iteration: N` and `@loop_variable: @var` when lineage is recorded inside a loop body. This preserves the structure rather than collapsing it.

### Standard Tag Intellisense

In `LanguageMetadata` or the suggestion providers, add the standard tag names as autocomplete candidates when the cursor is inside a `/* @` comment context. TUI and VS Code LSP both benefit.

### Optional: TAG SCHEMA Validation (Stretch Goal for Phase 3)

```text
-- Define validation rules for the session
SET TAG VALIDATION ON;   -- enable; off by default for backward compatibility

-- Define acceptable values for classification (lint warning if violated)
TAG SCHEMA (
    pii            BOOLEAN,
    classification ENUM('public', 'internal', 'confidential', 'restricted'),
    owner          REQUIRED,
    quality        ENUM('gold', 'silver', 'bronze')
);
```

Violations emit lint warnings (not errors) so existing scripts are not broken. Mark this as a stretch goal — the rest of Phase 3 delivers without it.

---

## Phase 4 — Report Lineage

**Priority: Medium**  
**Effort: Small (3–4 days)**  
**Files:** `ReportParser.cs` / `ReportBuilder`, `LineageStatementHandler.cs`

### What to Record

When `CREATE VISUAL` and `CREATE DATASET` are parsed, emit lineage entries connecting the visual/dataset to its source:

```
CREATE VISUAL SalesChart AS BAR (
    SOURCE = (SELECT month, revenue FROM #monthly_summary),
    ...
)
```

Should produce:
- `TargetTable = "report:SalesChart"`, `Operation = "CREATE_VISUAL"`, `SourceTables = ["#monthly_summary"]`

And for datasets:
- `TargetTable = "dataset:MonthlyRevenue"`, `Operation = "CREATE_DATASET"`, `SourceTables = [...]`

### What This Unlocks

The lineage chain becomes complete end-to-end:

```
SourceDB.dbo.Orders → #raw_orders → #monthly_summary → report:SalesChart
```

A GDPR officer can now ask: "which reports display this customer's data?" and get an answer.

### LINEAGE Statement Update

The `LINEAGE` statement renderer should recognize `report:` and `dataset:` prefixed nodes and render them with a distinct visual style (e.g., `[SalesChart]` in Mermaid vs. a circle node for tables).

---

## Phase 5 — OpenLineage Export

**Priority: High (major differentiator)**  
**Effort: Medium (1–2 weeks)**  
**Files:** New `OpenLineageExporter.cs` in `ETL-SQL.Engine`, `LineageStatementHandler.cs`, `appsettings.json`

OpenLineage is the Linux Foundation standard for lineage interoperability. It is natively consumed by Apache Airflow, Apache Spark, dbt, Great Expectations, Marquez (open-source lineage catalog), DataHub, and most commercial data catalog vendors.

### Event Structure

An OpenLineage `RunEvent` is emitted at script completion (and optionally at each statement):

```json
{
  "eventType": "COMPLETE",
  "eventTime": "2026-05-04T12:00:00Z",
  "run": {
    "runId": "uuid-per-script-execution",
    "facets": {
      "nominalTime": { "nominalStartTime": "...", "nominalEndTime": "..." }
    }
  },
  "job": {
    "namespace": "etl-sql",
    "name": "script_name_from_author_tag"
  },
  "inputs": [
    {
      "namespace": "sqlserver://server/database",
      "name": "dbo.Customers",
      "facets": {
        "schema": {
          "fields": [
            { "name": "customer_id", "type": "INT" },
            { "name": "email", "type": "VARCHAR" }
          ]
        },
        "dataQualityMetrics": { ... }
      }
    }
  ],
  "outputs": [
    {
      "namespace": "etl-sql://session",
      "name": "#enriched_customers",
      "facets": {
        "columnLineage": {
          "fields": {
            "normalized_email": {
              "inputFields": [
                {
                  "namespace": "sqlserver://server/database",
                  "name": "dbo.Customers",
                  "field": "email",
                  "transformations": [
                    {
                      "type": "INDIRECT",
                      "subtype": "FUNCTION",
                      "description": "LOWER(TRIM(email))",
                      "masking": false
                    }
                  ]
                }
              ]
            }
          }
        },
        "ownership": {
          "owners": [{ "name": "data_team", "type": "TEAM" }]
        },
        "tags": {
          "fields": {
            "email": ["pii", "classification:confidential"]
          }
        }
      }
    }
  ]
}
```

### Export Modes

**Mode 1 — File export (`.jsonl`)**  
Each script run appends one event to a `.jsonl` file (one JSON object per line). Configured via `appsettings.json → Lineage:OpenLineageFile`. This is the zero-dependency option — the file can be imported into any catalog tool manually or by a downstream job.

**Mode 2 — HTTP endpoint**  
POST each event to an OpenLineage-compatible API endpoint (Marquez, DataHub's OpenLineage receiver, Airflow's `lineage` API). Configured via `appsettings.json → Lineage:OpenLineageEndpoint`. Fire-and-forget with retry — a failed POST should warn but never block script execution.

**Mode 3 — EXPORT LINEAGE AS OPENLINEAGE**  
A file-writing export statement:
```sql
EXPORT LINEAGE FOR #target_table AS OPENLINEAGE TO 'output.jsonl';
EXPORT LINEAGE AS OPENLINEAGE TO 'full_run.jsonl';   -- entire session
```

### Namespace Convention

| Object type | Namespace |
|-------------|-----------|
| Temp table (`#name`) | `etl-sql://session/{sessionId}` |
| External DB table | `{dialect}://{server}/{database}` |
| Report visual | `etl-sql://report/{reportName}` |
| File source | `file://{absolutePath}` |
| Variable | `etl-sql://variable/{scriptName}` |

### OpenLineage Dependency

The `OpenLineage.Client` NuGet package exists and handles serialization. If it is too heavy or opinionated, the serialization can be implemented manually — the format is simple JSON and the spec is public. Recommendation: start with manual serialization to avoid a dependency; revisit if the spec evolves.

---

## Phase 6 — Database Catalog Metadata Import

**Priority: Medium**  
**Effort: Medium (1–2 weeks per connector family)**  
**Files:** Connector base classes, new `ICatalogMetadataProvider` interface, `LineageTracker.cs`

### The Problem

When ETL-SQL reads `SELECT * FROM Northwind.dbo.Customers`, it records that table as a lineage source. But the connected database likely has metadata sitting in its catalog that ETL-SQL is ignoring: column descriptions from extended properties, data classification labels, primary key/foreign key relationships, nullable flags, and data types.

### Interface

```csharp
public interface ICatalogMetadataProvider
{
    Task<IReadOnlyList<CatalogColumn>> GetColumnMetadataAsync(
        string schema, string tableName, CancellationToken ct);
    Task<IReadOnlyList<CatalogRelationship>> GetRelationshipsAsync(
        string schema, string tableName, CancellationToken ct);
}

public record CatalogColumn(
    string ColumnName,
    string DataType,
    bool IsNullable,
    bool IsPrimaryKey,
    string? Description,        // from extended properties / column comments
    IReadOnlyDictionary<string, string> ExtraProperties);  // vendor-specific

public record CatalogRelationship(
    string ForeignKey, string ReferencedTable, string ReferencedColumn);
```

### Per-Connector Implementation

| Connector | Catalog source |
|-----------|---------------|
| SQL Server | `sys.extended_properties` + `sys.columns` + `INFORMATION_SCHEMA.TABLE_CONSTRAINTS` |
| PostgreSQL | `pg_catalog.obj_description()` + `information_schema.columns` + `pg_constraint` |
| MySQL / MariaDB | `INFORMATION_SCHEMA.COLUMNS.COLUMN_COMMENT` |
| BigQuery | Dataset/table description from the BigQuery API metadata |
| SQLite | `PRAGMA table_info()` (limited — no descriptions) |
| Snowflake | `INFORMATION_SCHEMA.COLUMNS` + `COMMENT` |

### Loading Strategy

**Lazy, on first table reference.** When the `LineageAnalyzer` records a source table from an external database, it triggers a catalog lookup for that table if one has not been done this session. The results are stored in `LineageTracker._latestTableMetadata` and `_latestColumnMetadata` using the same keys as user-defined tags — so catalog-imported tags appear alongside script-defined tags uniformly.

Catalog-imported tags are prefixed with `@db_` to distinguish them from user-defined tags:  
`@db_description`, `@db_type`, `@db_nullable`, `@db_is_pk`, `@db_referenced_by`

**Configuration:** `appsettings.json → Lineage:ImportCatalogMetadata: true/false` (default false — opt-in to avoid latency surprises).

---

## Phase 7 — View & Stored Procedure Transparency

**Priority: Low (hardest, most fragile)**  
**Effort: Large (3–4 weeks, heavily dialect-dependent)**  
**Defer until Phase 6 ships and is validated.**

### The Problem

When `SELECT * FROM dbo.vw_CustomerSummary` is the source, the lineage stops at the view name. The view likely reads from `dbo.Customers`, `dbo.Orders`, and `dbo.Products` — but ETL-SQL has no visibility into that.

### Approach

1. When a view is encountered as a source (detected via `INFORMATION_SCHEMA.VIEWS.TABLE_TYPE = 'VIEW'`), fetch `VIEW_DEFINITION` from the catalog.
2. Attempt to parse the view definition using ETL-SQL's own parser. For views written in standard SQL this will work. For views using vendor extensions it will fail.
3. On successful parse, recursively analyze the view's AST and add the resulting lineage entries with the view as an intermediate node.
4. On parse failure, record the view as an opaque node with a `@db_view_definition_unparseable: true` tag and move on. Never fail the main script for a catalog parsing error.

**Stored procedures:** Follow the same pattern using `sys.sql_modules` (SQL Server) or `pg_proc` (Postgres). Even more likely to contain vendor-specific syntax. Mark as best-effort.

**The risk:** Partial view lineage (you see two levels deep but not three) can be more confusing than no view lineage. Add a `LINEAGE DEPTH <n>` option to control how many levels of view expansion to perform. Default: 1 (expand one level of views; don't recurse into views of views).

---

## Open Questions

These need answers before or during implementation:

### 1. Cross-Session Lineage Registry

Currently lineage lives in SQLite per-session. There is no cross-session registry. A question like "what scripts write to table `dbo.FactSales`?" has no answer today. Should the Orchestrator accumulate lineage events across job runs into a persistent lineage store? This would be a significant but high-value addition — essentially a lightweight in-house data catalog. The OpenLineage file export (Phase 5, Mode 1) provides an interim answer via a `.jsonl` log, but a proper queryable registry is a longer-term question.

### 2. @pii Enforcement — Lint Rules

Once `@pii: true` is a recognized standard tag, the engine can do things with it. The most useful behavior: a lint rule that fires when a `@pii: true` column flows into a write operation that goes outside the ETL-SQL session boundary — an INSERT into an external database, a BULK INSERT to a file, or a report visual. The rule would warn: "PII column `email` is written to external destination `output.csv`." Is this in scope for Phase 3, or a separate lint rule phase?

### 3. Portal Data Access Lineage

When a user views a report in the Portal, that is a data access event — potentially relevant for GDPR access logging and SOX audit trails. Should the portal log "user X viewed report Y at time T, which read from tables A, B, C"? This is different from data flow lineage (it's access lineage) but the OpenLineage format supports it via `DatasetAccessEvent`. Should this be connected to the lineage system or kept separate in the portal's own audit log?

### 4. Lineage in the Portal UI

The Portal currently has no lineage UI. A "Data Lineage" tab on the report detail page — showing a visual lineage graph from database sources through to the report's visuals — would be a compelling selling feature. The data is all there after Phase 4; it's a front-end rendering question. Worth planning alongside Phase 4.

### 5. Enterprise Data Source Identity and Disclosure (Product Owner direction, 2026-12-16)

**Status:** Architectural direction only. Gated by Product Owner design approval. No release version committed. Tracked in [#266](https://github.com/etl-sql/ETL-SQL/issues/266).

A script-local connection alias is not an authoritative enterprise lineage identity, and exposing physical connection details automatically may violate an organization's security requirements. The future lineage design must keep these apart:

- script-local connection alias;
- canonical physical connection identity;
- stable enterprise or logical connection identity;
- optional human-readable description;
- qualified dataset or object identity;
- authorized disclosure of identity information.

Direction for the design:

- Structured physical identity descriptors should come from the common connector architecture (`IDataSource.GetLineageLocation()` and its successors, coordinated with #207/#208). Lineage identity resolution and security enforcement should be centralized and should not be repeated in each export surface.
- Optional `CONNECTION` properties such as `LINEAGE_NAME` and `LINEAGE_DESCRIPTION` and a lineage disclosure policy are candidates. **They are preliminary and are not approved grammar.** Update of 26 December 2026: `LINEAGE_NAME` is approved and implemented for v0.24.0, see [Lineage names for connections](../decisions/lineage-names.md). The others stay behind the gate.
- Automatic lineage generation stays the default. Ordinary usage must not require enterprise identity configuration.
- Existing security and protection requirements (credential masking, redaction, Zero-Trust controls) take precedence over any lineage configuration.

**Design gate.** No broader lineage identity, configuration or disclosure semantics are implemented before the Product Owner approves the design. The design will be reviewed after security stabilization. These may continue independently of the gate: mandatory security remediation, and bounded correctness corrections against established contracts (#159, #267, #268, #269). A correction that needs a new disclosure decision or a new identity model stops at the gate and does not decide it.

---

## Testing Strategy

Lineage is particularly vulnerable to silent regression — a change to the AST walker or expression evaluator can silently drop lineage for certain patterns without any test failing. Recommended test structure:

- **Lineage completeness tests:** For each statement type (SELECT, INSERT, UPDATE, MERGE, CREATE VISUAL), assert that a lineage entry with the expected source/target/column is present. These should be the most numerous lineage tests.
- **Transformation classification tests:** For each `TransformationKind`, assert that a known expression produces the correct classification and `FunctionsApplied` list.
- **Metadata inheritance tests:** Assert that tags on a source column appear on a derived column after a multi-step pipeline.
- **Cycle detection test:** A script where table A derives from B which derives from A — assert a warning is emitted and the ancestry walk completes without infinite recursion.
- **OpenLineage schema validation:** Assert that the exported JSON validates against the published OpenLineage JSON Schema.
- **Performance test (`Category=Performance`):** Full lineage analysis on a 500-statement script completes within a reasonable bound.

---

## Documentation Plan

| Document | Phase | Notes |
|----------|-------|-------|
| `docs/reference/statements/lineage.md` | Phase 1 | Standard tag catalog, usage guide, examples |
| `Help/Operations/LINEAGE.md` | Phase 1 | Update with standard tags, transformation output |
| `docs/guides/getting-started.md` | Phase 1, 3, 5 | Tag syntax, LINEAGE_TAGS, EXPORT LINEAGE syntax |
| `Docs/Architecture/Engine.md` | Phase 2 | Document TransformationKind, LineageAnalyzer changes |
| `docs/cookbooks/report/` | Phase 2, 4 | Lineage cookbook recipes |
| OpenLineage integration guide | Phase 5 | How to connect ETL-SQL to Marquez/DataHub/Airflow |
| Database catalog import guide | Phase 6 | Per-connector setup, appsettings config |
