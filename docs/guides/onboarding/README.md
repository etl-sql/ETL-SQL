# Onboarding Guides

[« Back to Guides](../README.md)

Start with the [5-Minute Quickstart](QUICKSTART.md) to see familiar SQL read sample data, check
it in the engine, and produce a report. Then read [Thinking in Pipelines](getting-started.md) to
see where engine and database work execute.

---

## Start with a task you know

| Your background | First exercise | What to check |
| --- | --- | --- |
| SQL Server | [Stage and summarize orders](getting-started.md#first-hour-walkthrough) | Compare regional totals and inspect the engine profile. |
| SSIS | [Join a CSV to another source](../../../samples/11_Academy/001_Cross_Source_Join/README.md) | Compare the direct and staged paths, including the unmatched customer. |
| SSRS | [Preview a dashboard](QUICKSTART.md#step-3-turn-it-into-a-dashboard-2-minutes) | Find one chart and two cards on the page. |
| Excel | [Check incoming CSV rows](../../../samples/11_Academy/002_Quarantine_Rows/README.md) | Find the rejected order and correct it in a copy of the CSV. |
| Power BI | [Trace the summary back to its inputs](QUICKSTART.md#step-2-add-a-data-quality-gate-1-minute) | Run Step 1 first, then inspect the three lineage mappings. |
| Python | [Change a filter from the command line](QUICKSTART.md) | Run the order filter with the 250 override and inspect the smallest returned total. |
| Administration | [Check the installation](../../reference/cli/doctor.md) | Run `etl-sql doctor` and review the status of each check. |
| AI-assisted development | [Generate a vendor feed](../../cookbooks/etl/spec-driven-vendor-feed.md) | Compare the generated checks with the reviewed contract and identify the source query to complete. |

These exercises teach individual tasks. When moving an existing package or report, review
the original business logic, permissions, dependencies and output before replacing it.

## Guides in this Section

| Guide | Description |
| :--- | :--- |
| [Studio Guides](../studio/README.md) | First report, pipeline execution, and draft/recovery guidance for v0.21.0. |
| [5-Minute Quickstart](QUICKSTART.md) | Run a pipeline with built-in `MOCKDB()` after installing the CLI or VS Code extension. |
| [Thinking in Pipelines (User Manual)](getting-started.md) | Transition from single-database SQL to multi-context data orchestration. |
| [Migration Guide](migration-guide.md) | Review current upgrade notes and check existing scripts for breaking changes. |

---

## Next Topics

- [ETL Pipeline Guides](../pipelines/README.md)
- [Data Quality & Validation Guides](../data-quality/README.md)
- [Report-SQL & Dashboard Guides](../reporting/README.md)
