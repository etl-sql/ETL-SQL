# Data Stewardship and Lineage Impact Analysis

Record ownership, classification, and privacy metadata as tags in `.etlsql` and `.rptsql` scripts.
The engine captures lineage for supported operations. Inspect it in the current run, or use a
configured catalog for cross-run metadata, asset review, and impact analysis.

---

> **Applies to:** standalone sessions and managed deployments. Portal impact analysis and shared
> history require their configured services. See [lineage persistence](../../architecture/lineage.md#4-cross-run-history-lineage-catalog).

## Script-First Stewardship Tags

Stewardship tags are declared in block comments at the top of scripts or attached to specific tables and columns:

```sql
/* @owner: FinanceOps
   @steward: Maria Chen
   @contact: finance-data@example.com
   @domain: finance
   @classification: restricted
   @quality: gold
   @pii: false
   @freshness: 1d */

SELECT
  order_id,
  customer_id,
  net_amount
INTO #orders_curated
FROM sales.Orders;
```

### Direct Table and Column Tagging Statements

Attach metadata explicitly using `INSERT TAG`:

```sql
INSERT TAG FOR TABLE #orders_curated (
  owner = 'FinanceOps',
  steward = 'Maria Chen',
  classification = 'restricted',
  quality = 'gold'
);

INSERT TAG FOR TABLE #orders_curated COLUMN customer_id (
  pii = 'true',
  classification = 'restricted'
);
```

---

## Example 1: Finding Metadata Gaps in CI/CD

Query `eng.missing_tags` to inspect missing ownership or classification metadata. If you need a
CI gate, have CI assert against the result. Workspace lint and enrolled Portal publish rules
enforce their own configured scopes.

```sql
SELECT
  target_table,
  target_column,
  missing_tags,
  script_path
FROM eng.missing_tags
LIMIT 100;
```

---

## Example 2: Auditing Protected Data (PII / PHI / PCI)

Query `eng.protected_data` to review the fields identified by recorded protection or
classification tags:

```sql
SELECT
  target_table,
  target_column,
  protection_tags,
  owner,
  steward
FROM eng.protected_data
LIMIT 500;
```

Use [`etl-sql scan --pii`](../../reference/cli/scan.md) for suggestions from supported source
schemas. The scanner does not classify row values or apply tags. Review its findings and add
appropriate tags yourself. Use [`MASK_PII`](../../reference/transform/mask_pii.md) to apply a
selected masking method to specified columns. The tags serve as metadata.

---

## Example 3: Running Upstream and Downstream Impact Analysis

Before modifying a table schema, renaming a column, or dropping a dataset, inspect downstream dependencies using the Portal API:

```text
GET /api/catalog/impact?kind=table&name=sales.Orders&direction=downstream&depth=4
```

The response lists affected assets it can resolve from recorded catalog dependencies.

---

## Portal Workqueue and glossary coverage

A scan reads recent lineage from the tenant catalog. Creating or refreshing a dataset can record
an internal file write alongside the dataset. From v0.25.0, lineage marks these writes
`DATASET_STORAGE_WRITE`. They stay in history and are excluded from asset scores and the workqueue.
Earlier unmarked records remain visible because a generated-looking name alone cannot prove origin.

The Portal looks for `etlsql-policy.json` starting in its content root and walking up the parent directories. Workqueue and governance scans apply its required tags by table or column scope, including exclusions. Without a file, they use the standard tags. A policy file with an empty required-tag list requests no tags.

Enable **Glossary coverage** to deduct the configured points once per unmatched target column. The Portal compares column names with active terms and their comma-separated aliases in the current tenant, ignoring case. Tables and tenants with no active terms receive no glossary deduction. Run a scan after editing terms to update findings.

## Related Topics

- [Column Quality Rules](column-quality-rules.md) — Declaring `EXPECT` rules.
- [Lineage Reference](../../reference/statements/session-control/lineage.md) — Complete `TAG` and `LINEAGE` statement syntax.
- [Governance Core](../../administration/platform/governance.md) — Organization-wide governance policies.
