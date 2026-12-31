# DECISIONS Reference

[« Back to parent](../README.md)

| Page | Description |
| :--- | :--- |
| [Native execution result sets](native-execution-result-sets.md) | Accepted v0.24.0 capture contract: the last result-producing rowset wins. |
| [Portal RLS report viewing](portal-rls-report-viewing.md) | Reader identity and report row-level security evidence. |
| [Studio execution scope evidence](studio-execution-scope-evidence.md) | Scope selection, cancellation, and bounded helper preview verification. |
| [Studio failed recovery evidence](studio-failed-recovery-evidence.md) | Degraded editor, startup, and expired-session recovery verification. |
| [Studio learner walkthrough](studio-learner-walkthrough.md) | Observed learner walkthrough protocol and recorded participant background. |
| [Studio Portal practice evidence](studio-portal-practice-evidence.md) | Portal authoring practice verification. |
| [Studio reader journey evidence](studio-reader-journey-evidence.md) | Reader and report navigation verification. |
| [Studio sandbox submitter identity](studio-sandbox-submitter-identity.md) | Trusted submitter identity across the sandbox execution boundary. |
| [Adaptive Execution Controller (v0.15.0 Phase 2) — Design](adaptive-execution-controller.md) | **Status:** Slice A implemented — advice is computed and recorded, and **no execution pipeline |
| [Replacing a destination: all or nothing](all-or-none-destination-replacement.md) | Contract and delivery steps for #260; implemented for files and most databases, refused for Snowflake and BigQuery. |
| [How connectors write: one contract](connector-write-contract.md) | Approved: connectors declare how they write, change rows by key, and refuse what they can't store. |
| [Hidden connections for published scripts](published-script-connections.md) | Approved for v0.25.0: a published script holds only references, and its servers and passwords are in a store that only its own bundle can use. |
| [Lineage names for connections](lineage-names.md) | Approved and implemented for v0.24.0: `LINEAGE_NAME` replaces the server and database in lineage, and the alias is the fallback. |
| [One type catalog](type-catalog.md) | Approved direction: the engine defines each type once, the spill loses nothing, and connectors answer how they store it. |
| [Alerting and Service Objectives](alerting-service-objectives.md) | This guide defines baseline service indicators, starter objectives, alert routing, and runbook |
| [Authorship Is Not Permission](authorship-is-not-permission.md) | **Status:** decided and implemented for reports (v0.17.0) and datasets (v0.18.0). |
| [Billion-Row Operator Certification (v0.15.0 Phase 4) — Design](billion-row-operator-certification.md) | **Status:** Candidate implementation complete for the v0.15.0 Phase 4 scope; 1B operator-run |
| [Portal and Orchestrator Capacity Planning](capacity-planning.md) | Use this guide to turn an expected user base and job schedule into a starter server plan for |
| [Portal and Orchestrator Capacity Testing](capacity-testing.md) | Use `scripts/test-service-capacity.mjs` to measure Portal-user and Orchestrator-job capacity against |
| [Concurrent PostgreSQL and Failure Soak Certification (v0.15.0 Phase 6) — Design](concurrent-postgres-failure-soak.md) | **Status:** Implementation in progress; Slice A topology harness is implemented. |
| [Constrained HTML Visuals](constrained-html-visuals.md) | Accepted grammar, security, isolation, interaction, budget, and fallback contract for constrained HTML visuals. |
| [Connected mark condition semantics](connected-mark-conditions.md) | Source-owned LINE/AREA connections, null policies, version guards and backend acceptance evidence. |
| [Column & Job Data-Quality Rules — Design Specification](data-quality-rules.md) | Extend the engine's verification surface from **schema** (`EXPECT SCHEMA … ON DRIFT WARN`) and |
| [Departmental Isolation Topology](departmental-isolation.md) | This document defines how to run **multiple isolated ETL-SQL environments** — for example |
| [Disaster Recovery Objectives](disaster-recovery-objectives.md) | This guide defines supported RPO/RTO targets, recovery-set contents, restore-drill expectations, and |
| [Enterprise Release Evidence Checklist](enterprise-release-evidence-checklist.md) | Status: Prepared checklist, not release evidence. |
| [Enterprise Release Gates](enterprise-release-gates.md) | This document is the release-gate checklist for the enterprise policy, monitoring, HA, recovery, and |
| [Enterprise Security Review Packet](enterprise-security-review-packet.md) | Status: Prepared, not signed off. |
| [Execution Transparency and Fallback Coverage (v0.15.0 Phase 5) — Design](execution-transparency-and-fallbacks.md) | **Status:** Phase 5 implementation complete for the current v0.15 native/pushdown/external surfaces; |
| [External tool use grants and native artifact approval](external-tool-use-and-artifact-approval.md) | Proposed caller grants and native launch verification contract. |
| [Governed Custom Tool Runner - Adversarial Certification Evidence](governed-custom-tool-runner-certification.md) | This document records the adversarial certification evidence for the Governed Custom Tool Runner extension in ETL-SQL. The runner implements OCI-ha... |
| [HA Topology and Failure Certification](ha-topology-failure-certification.md) | This guide defines the supported Portal and Orchestrator deployment topologies, the readiness |
| [Host Utilization Time Series & Capacity Reporting — Implementation Plan](host-utilization-and-capacity-planning.md) | - **`NodeCapacityMonitor.Capture()`** (`ETL-SQL.Orchestrator/Scheduling/NodeCapacityMonitor.cs`) |
| [Native Advanced Chart Authoring](native-advanced-chart-authoring.md) | **Status:** Accepted and implemented for Phase 7 renderer-neutral layers, scales, conditions, coordinates, and facets. |
| [Object-Native Artifact Storage Contract](object-native-artifact-storage.md) | **Status:** Accepted and implemented for Platform Phase 1; defines conditional commits, fencing, reconciliation, and S3/Azure provider certification. |
| [Performance Regression Quality (v0.15.0 Phase 3) — Design](performance-regression-quality.md) | **Status:** Implemented for v0.15.0 Phase 3. |
| [Design Strategy: First-Class Web Script Editing in the Portal](portal-editor-strategy.md) | As ETL-SQL scales into enterprise farms (multiple orchestrators/portals) and SaaS/multi-tenant |
| [Pipelines and Queries as Portal Catalog Documents](portal-etl-documents.md) | A pipeline is a catalog document with a kind, and runs from the Portal through the Orchestrator |
| [Row-Level Security via Injected Identity — Reference Specification](row-level-security.md) | Let report authors write row-filtering predicates keyed on **who is running the report** and **what |
| [SME Secret Management and Administration Hardening (v0.15.0 Phase 7) - Design](sme-secret-management-administration-hardening.md) | **Status:** Draft for implementation planning. |
| [SaaS Observability and Support Access Certification](saas-observability-certification.md) | This document serves as the adversarial certification evidence for **SaaS Domain 8: Audit, Observability, and Support Access**. It formally attests... |
| [Design Spec: Smart Snippets and Schema-Aware Code Generation](smart-snippets-spec.md) | This document outlines the design and workflow for **Smart Snippets** in ETL-SQL. It details how slash commands (like `/merge` and `/upsert`) can i... |
| [Design Spec: Unified Notebook & Script Execution (Virtual Cells and Checkpoints)](unified-notebook-script-execution.md) | This document specifies the design for unifying the `.etlnb` (ETL-SQL Notebook) execution controller with plain-text `.etlsql` and `.rptsql` script... |
| [Design Spec: Job, Schedule, and Alerting Refactor](job-schedule-notification.md) | This document outlines the architectural changes for establishing a unified, many-to-many scheduling |
| [Author Bookmarks](author-bookmarks.md) | **Status:** Accepted. Named parameter/page/UI state captured in the report script and replayed at runtime. |
| [Design Spec: Cascading Slicers and Atomic Parameter State](cascading-slicers-and-atomic-parameters.md) | **Status:** Accepted. Dependent slicer option sets and the atomic policy for invalidated descendant selections. |
| [Architecture Decision & Inventory: ECharts and ClearScript Retirement](e-charts-clear-script-retirement-inventory.md) | Implemented. The pre-retirement inventory and the measured footprint the native renderer replaced. |
| [Architecture Decision Evaluation: GANTT Native PlotPlan Composition](gantt-native-composition-evaluation.md) | Accepted and implemented in Phase 8 (Batch 4: Flow & Timeline). |
| [Architecture Decision Record: Native Grammar-of-Graphics Contract and Pluggable Backends](grammar-of-graphics-spec-ir.md) | **Status:** Accepted. The ChartSpec / typed chart data / PlotPlan contract every reporting backend resolves against. |
| [Architecture Decision Record: Micro-Charts, Sparklines & HTML Template Embedding](micro-charts-and-html-embedding.md) | **Status:** Accepted. Sparkline and progress micro-charts inside CARD and TABLE cells. |
| [Measured lean worker profile decision](measured-lean-worker-profile.md) | Accepted decision not to publish a dedicated worker artifact after measurement and trimming experiments. |
| [Architecture Decision & Migration Ledger: Standard Visual Catalog Migration](standard-visual-migration-ledger.md) | Implemented; Phase 8 complete. Per-visual record of the standard catalog's migration onto PlotPlan. |
| [REVEAL: send a protected value on purpose](reveal-protected-values.md) | Declined 2026-12-22. Why protected values have no explicit way out to a database or file, and what the block does not prevent. |
| [Keeping credentials out of files saved in VS Code](vscode-credentials-in-saved-files.md) | Implemented 2026-12-22. Encrypts before the write when the password is known; what each kind of save puts on disk, and what remains. |
| [Post-Quantum Cryptography Readiness Audit](post-quantum-readiness-audit.md) | Accepted 2026-12-03. Cryptographic inventory, classical defects, CNSA 2.0 gap and the ML-KEM/ML-DSA migration design behind CR01–CR15. |
| [SECURITY.md Claim Ledger](security-md-claim-ledger.md) | 2026-12-03. Each factual claim in SECURITY.md, its source and its verdict (TODO CR07). |
| [Verified Viewer Context for Gateway PostgreSQL Resources](verified-viewer-context.md) | Separates asserted application context from delegated authentication and defines the signed envelope and PostgreSQL installation contract. |
| [Provider-Neutral Fault Certification](provider-neutral-fault-certification.md) | Provider-neutral fault certification scenarios and observations across local, Docker, and cloud adapters. |
| [ETL-SQL Studio (Report Studio, Script Editor, and Pipeline Studio Architecture)](etl-sql-studio.md) | Flagship visual authoring environment combining Report Studio (WYSIWYG dashboard builder), Script Editor, and Pipeline Studio with live data snapshots. |
| [Studio Authoring Completeness](studio-authoring-completeness.md) | Decision that Studio combines the ReportBuilder and WorkstationEditor foundations into one authoring experience, with the status of the completeness inventories. |
| [Studio Report-Authoring Completeness Inventory](studio-report-authoring-inventory.md) | Report workflows mapped to Studio in both hosts, with the acceptance fixture each still needs. |
| [Studio Script and ETL Authoring Completeness Inventory](studio-script-etl-authoring-inventory.md) | Script and ETL workflows mapped to Studio in both hosts, with the acceptance fixture each still needs. |
| [Studio Private Unpublished Drafts](studio-private-drafts.md) | Decision on where a learner's unpublished work is kept, who may read it, how long it lasts and how it is published. |
| [Studio Restricted Practice Execution](studio-practice-execution.md) | Decision on how a learner may run the practice failure and repair exercise, and what acceptance requires. |
| [Studio Beginner Report Journey Evidence](studio-beginner-report-evidence.md) | Recorded run of the beginner report journey in the Portal and desktop hosts. |
| [Studio Desktop Practice Evidence](studio-desktop-practice-evidence.md) | Recorded run of the desktop failure and repair practice exercise. |
| [Studio Keyboard and Assistive Technology Evidence](studio-keyboard-assistive-evidence.md) | Recorded keyboard, zoom and focus journeys in both hosts, the accessibility transcripts, and the screen-reader pass sheet. |
| [Studio Beginner Acceptance Assessment](studio-beginner-acceptance-assessment.md) | Assessment of the combined beginner report and ETL journeys in both hosts, with the remaining gaps and host limits. |
| [New Chart Types Architectural Evaluation](new-chart-types-evaluation.md) | Architectural evaluation of candidate chart types: Polar coordinate bar/line, Calendar heatmap, Streamgraph, and Parallel coordinates. |
| [Geographic Density Map Architectural Evaluation](geographic-density-map-evaluation.md) | Architectural evaluation of geographic density maps (MAP MODE = DENSITY) evaluating hexbin, 2D KDE contour, and raster approaches. |
| [Framed Spill Encryption Format (`ETLSPL03`) and Compression Level Defaults](framed-spill-encryption-etlspl03.md) | Accepted wire specification for single-pass `AES-256-GCM` framed spill encryption (`ETLSPL03`) and `Fastest` vs `Optimal` encrypted compression benchmarks. |
| [Hosted Client Sign-In and Execution Contract](hosted-client-sign-in-and-execution.md) | Proposed ST55 contract for browser-based client sign-in, hosted script execution, trust boundaries, lost-response recovery, and the ST56 VS Code acceptance fixture. |
| [R15 — Guided Parameter Binding for Portal Paginated Reports](r15-guided-paginated-parameter-binding.md) | Sizing decision for eliminating the two editor rewrites in `StudioPaginatedJourneyTests`, with helper scope, estimate, and ordinary-author acceptance test. |
| [SA01: Scheduled Sandbox Metering Semantics](sa01-scheduled-sandbox-metering-semantics.md) | End-to-end trace of scheduled sandbox attempt identity, status mapping, CPU/memory/spill counters, unavailable-counter behavior, and bounded pre-SA02/SA30 gap proposals. |
| [SA06: Supported Shared SaaS Lifecycle Transitions](sa06-shared-lifecycle-transitions.md) | Decision naming one two-tenant SQLite fixture each for Shared upgrade, promotion, portable import, backup/restore and exit; the unsupported routes; the portable/host-owned boundary; the tenant-scoped import prerequisite (SA32); and SA07–SA11 estimates. |
| [SA30: Metering Delivery Failure and Retry Policy](sa30-metering-delivery-failure-and-retry-policy.md) | Decision on observable ledger-outage telemetry, Orchestrator-owned SQLite outbox retry, 7d/100k retention bounds, deterministic `historyId == 0` identity, and SA04 estimate (3.0–3.5 days). Implemented by SA04. |
