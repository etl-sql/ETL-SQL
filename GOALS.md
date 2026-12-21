# ETL-SQL Goals

## Vision

ETL-SQL exists to remove the barriers between what data developers know and the problems they can solve. It gives SQL developers, data engineers, and BI developers a way to use the SQL they already know across more of their work, from reading a source to validating, delivering, and reporting on the result.

ETL-SQL is the script-first, SQL-first language and project for building portable data workflows, paginated reports, and dashboards. The Octocolee orchestration engine coordinates work across data sources and stages data in a governed engine workspace when needed. Native databases retain their own SQL dialects, permissions, and execution contexts. Pipelines, reports, and operational tasks can be automated from reviewable source without requiring a visual designer.

Design ETL-SQL for developers working independently or with AI assistance. The language and tools must support the full development workflow without AI.

## Product Philosophy

This order guides how we introduce ETL-SQL. The [Priority Principles](#priority-principles) govern engineering tradeoffs.

### Immediate reasons to care

- **Use the SQL you already know.** Apply familiar query and transformation skills across more of the data development lifecycle. Avoid translating a solution just to move it between tools.
- **Keep data development in source control.** Use readable, searchable plain-text scripts as the source of truth for pipeline and report logic. Review changes with the same tools used for other code.
- **Move data when the work calls for it.** Let developers query and prepare supported sources without first persisting them in a database or warehouse solely to use SQL.

### Reasons to adopt

- **Capture knowledge while developing.** Put data quality rules, meaning, ownership, classification, and provenance close to the queries where developers understand them best.
- **Make safer development easier.** Build in ways to identify potentially sensitive data, govern capabilities, use secure defaults, and choose safer alternatives for risky operations.
- **Use the same foundations for ETL and reporting.** Share the work of extracting, preparing, transforming, and validating data. Report-SQL adds the requirements of presenting results to the same script-first approach.
- **Discoverability by Design.** Developers should be able to discover, understand, and use ETL-SQL capabilities where they work, supported by authoritative documentation, contextual help, autocomplete, and Money Commands. You already know SQL. Discover the rest as you work.

### Reasons to explore further

- **Bring useful SQL ideas together.** Adopt ideas from different dialects where they fit a cohesive language and can have clear, portable engine semantics.
- **Make it easy for humans and AI to work together.** Familiar SQL syntax, plain-text scripts in source control, explicit language semantics, structured specifications, and automated execution give developers and AI agents a shared way to work. AI can help draft code, automate repetitive implementation, write checks, and troubleshoot failures. Developers bring business and data knowledge, decide what the workflow should do, and remain accountable for the result. Specification-driven development applies this approach to turning reviewed requirements into script scaffolding and validation rules.

## Product Goals

- Provide ETL capabilities comparable to SSIS-style workflows while keeping scripts readable, repeatable, and portable.
- Provide paginated reporting capabilities comparable to SSRS and Crystal Reports through `.rptsql` scripts.
- Provide dashboard and interactive report capabilities comparable to common BI tools while preserving script-first authoring.
- Support common data sources including SQL databases, flat files, structured files, APIs, cloud storage, file transfer endpoints, and reporting portals.
- Make every core action automatable from scripts, CLIs, jobs, or source-controlled artifacts.
- Keep the language approachable for SQL users without binding the project to one vendor dialect.

## Language Goals

- Use SQL-like syntax where it improves familiarity and readability.
- Support full scripting constructs needed for real workflows, including variables, conditionals, loops, transactions, error handling, jobs, reusable scripts, and report definitions.
- Be dialect-aware when interacting with remote systems, and distinguish clearly between engine-context behavior and remote-context behavior.
- Prefer portable engine semantics for transformations that must work across sources.
- Make intentional native execution explicit through `EXECUTE <connection> BEGIN … END`, using the named database's dialect. Allow the optimizer to push eligible query work to a connector when its rules and the operation's semantics support it.
- Keep scripts idempotent by giving users clear patterns for repeatable creates, loads, refreshes, publication, and cleanup.
- Preserve script readability so changes can be reviewed effectively in source control.

## ETL Goals

- Make staged extraction, validation, transformation, and load workflows easy to express.
- Support lineage and metadata tagging as first-class concepts, not afterthoughts.
- Preserve data stewardship context through transformations where practical.
- Provide safe patterns for destructive changes, including validation, transactions, `WHAT_IF`, and rollback workflows.
- Handle small files, operational datasets, and large data workloads through connector pushdown, batching, streaming, pagination, memory thresholds, and spill strategies where appropriate.
- Provide native fuzzy record linkage and deduplication functions to clean low-quality source data prior to ingestion.
- Support clear recovery behavior when a workflow fails partway through.

## Reporting Goals

- Treat reports and dashboards as source-controlled scripts.
- Keep report data prep, visuals, pages, datasets, containers, navigation, filters, and portal operations scriptable.
- Maintain one shared report semantic model across ReportPlayer, Portal, VS Code preview, and generated manifests.
- Support paginated report patterns, dashboard layouts, interactive filtering, saved views, subscriptions, alerts, catalog operations, and portal administration.
- Keep report runtime behavior consistent across hosts, with shared assets maintained from the canonical report runtime source.

## Governance, Quality, and Stewardship Goals

- Make tagging and provenance first-class through language constructs such as `TAG` and `LINEAGE`, and support stewardship through inline metadata annotations such as `@owner`, `@steward`, and `@classification`.
- Enforce column-level data quality rules (`EXPECT` clauses) directly on data streams, supporting native stream routing (like `QUARANTINE` and `WARN`) without pipeline rebuilds.
- Make conformance to declared policies verifiable in each deployment environment. Support rejecting script execution or report publication when a required policy check fails at the applicable enforcement point. Document the scope, host, and configuration each check requires.
- Keep data stewardship information fully portable. Lineage and stewardship must be inspectable and queryable via engine-context virtual tables (`eng.*`), regardless of the underlying database engine dialect.

## Security Goals

- Use a zero-trust architecture as a non-negotiable design constraint.
- Ensure all file system access goes through governed path resolution and script immutability checks.
- Prevent scripts from reading or writing protected locations, script source files, system directories, or drive roots.
- Encrypt all ephemeral data spilled to disk (such as temporary table caches) using session-bound cryptographic keys.
- Keep secrets encrypted or redacted in scripts, logs, manifests, generated files, and source-control workflows.
- Avoid logging connection strings, passwords, API keys, encrypted payloads, or token material.
- Require guardrails for destructive database and file operations.
- Sanitize connector and provider exceptions before they cross runtime boundaries.
- Make secure defaults easier than insecure alternatives.

## Developer Experience Goals

- Provide useful CLI behavior for running scripts, validating syntax, generating reports, and automating jobs.
- Provide editor support through language services, syntax highlighting, diagnostics, completion, and documentation lookup.
- Keep help, examples, grammar references, samples, and cookbook recipes aligned with parser and runtime behavior.
- Give developers and agents access to the same language reference, diagnostics, and ways to run and test scripts. Support work from drafting a single expression or writing a `PIVOT`, JSON, or XML query through scaffolding, testing, and troubleshooting a complete workflow.
- Support agent-assisted specification development and mechanical validation. Developers review extracted fields and assumptions, complete the source logic, and verify behavior against representative data before accepting the generated work.
- Make error messages actionable without exposing sensitive details.
- Support local infrastructure emulation (like disposable container management via `USE DOCKER`) to make pipelines self-contained and testable in isolated CI environments.
- Preserve compatibility for existing scripts where practical, and document migration paths when breaking changes are necessary.

## Engineering Quality Goals

- Keep the codebase maintainable through clear ownership boundaries between Core, Engine, Connectors, Analysis, Reporting, ReportHosting, host shells, and editor integrations.
- Follow C#, JavaScript, and TypeScript best practices appropriate to each project.
- Prefer immutable AST records and clear contracts for language model types.
- Use dependency-injected logging and context services rather than global logging or direct console output.
- Use async I/O with cancellation for connector and handler operations.
- Keep performance visible during design and implementation, especially for query planning, connector pushdown, memory use, report rendering, and large data movement.
- Maintain focused automated tests for parser, engine, connectors, analysis, reporting, security, samples, and regression scenarios.
- Treat documentation and sample scripts as part of the product surface, not secondary artifacts.

## Observability And Governance Goals

- Provide structured, sanitized logs suitable for debugging and operations.
- Support explain plans, diagnostics, linting, and validation tools that help users understand what a script will do.
- Make lineage, tags, metadata, report dependencies, history, and permissions inspectable.
- Support audit-friendly workflows for data movement, report publication, refreshes, and portal operations.
- Make governance metadata exportable to systems that need it.

## Multi-Tenancy And SaaS Goals

- Enforce hard boundary isolation between untrusted tenant organizations across databases, memory spaces, caches, and jobs.
- Prevent cross-tenant metadata leakage, ensuring lineage maps, PII scans, and schema discovery suggestion engines are tenant-scoped.
- Support isolated connection catalogs, credential mapping, and dedicated encryption keys per tenant.
- Provide secure tenant onboarding and data export without compromising shared infrastructure logs or performance bounds.

## Extensibility Goals

- Keep connector contracts clear enough that new data sources can be added without weakening security boundaries.
- Prefer small, testable extensions over broad rewrites.
- Allow new syntax only when parser support, docs, examples, tests, and runtime behavior can stay aligned.
- Keep host-specific behavior out of shared language semantics.

## Non-Goals

- ETL-SQL is not intended to replace every native SQL engine or implement every vendor-specific feature.
- ETL-SQL is not a visual-designer-first BI product; visual tools may exist, but scripts remain the source of truth.
- ETL-SQL should not bypass permissions, governance, or security controls of source systems.
- ETL-SQL should not make secrets convenient to commit, print, export, or embed in generated artifacts.
- ETL-SQL should not depend on proprietary or commercially restricted third-party components without explicit approval.
- ETL-SQL should not solve scale by assuming unlimited memory in the engine.

## Priority Principles

When goals conflict, use these principles to rank tradeoffs:

1. Security and correctness come before convenience.
2. Script compatibility comes before syntax expansion.
3. Shared report and runtime semantics come before host-specific features.
4. Diagnostics, documentation, and tests come before broad feature claims.
5. Performance claims must be backed by measurable behavior.
6. Small, well-owned changes are preferred over broad rewrites.

## Product Communication Principles

- Lead with the developer's problem. Name what ETL-SQL is, then explain why the relevant capability matters before listing features.
- Use examples that show what ETL-SQL contributes to the workflow. Point out the code and result that demonstrate it. Keep generic data engineering setup brief.
- Label implemented behavior, known limits, experimental capabilities, and product goals accurately. Support technical claims with implementation, tests, and execution or release evidence appropriate to the claim.
- Explain how inspectable source code, explicit rules, and runnable checks support collaboration. Back claims about development speed or comparisons with measured evidence.

## Success Criteria

- Users can build complete ETL, reporting, and dashboard workflows from scripts alone.
- Scripts can be reviewed in source control without exposing secrets.
- Common workflows have working examples, reference documentation, and automated test coverage.
- Security guardrails are enforced by default and covered by tests.
- Report behavior is consistent across supported hosts.
- Large workload behavior is intentional, documented, and observable.
- New language features ship with parser support, runtime behavior, docs, samples, and tests.
