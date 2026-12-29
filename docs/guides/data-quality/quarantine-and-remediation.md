# Data Quality Quarantine and Remediation

When data imports encounter invalid rows, stopping the entire batch (`THROW`) is often unacceptable. ETL-SQL's **Quarantine** pattern diverts invalid rows into a durable capture table with complete diagnostic metadata, allowing valid records to load unimpeded.

Data stewards can triage the captured rows, correct root causes, and reprocess them via `REPLAY QUARANTINE`.

---

> **Applies to:** every deployment profile (Solo, Team, Enterprise, SaaS).

## The Quarantine Lifecycle

Scheduled jobs running in a separate worker save quarantine manifests under the assigned job name. In the Portal, **Rules Coverage** reads column rules from the pinned entry file of a published `orch://` job. Publishing a newer version leaves the job on its existing version until you update the job.

```
┌────────────────────────────────────────────────────────┐
│ 1. Ingestion: SELECT ... ON FAILURE QUARANTINE         │
├───────────────────────────┬────────────────────────────┤
│ Valid Rows                │ Invalid Rows               │
│ → Load to clean target    │ → Diverted to quarantine   │
└───────────────────────────┴─────────────┬──────────────┘
                                          │
                                          ▼
                            ┌────────────────────────────┐
                            │ 2. Triage & Edit           │
                            │ Inspect __dq_* metadata;   │
                            │ Fix values & set:          │
                            │ __dq_status = 'released'   │
                            └─────────────┬──────────────┘
                                          │
                                          ▼
                            ┌────────────────────────────┐
                            │ 3. Replay Quarantine       │
                            │ REPLAY QUARANTINE <table>; │
                            │ Validated rows reload into │
                            │ production clean target    │
                            └────────────────────────────┘
```

---

## The Quarantine Capture Schema

Use `TO #quarantine` for an automatically created session table. Create a local table such as `quarantine_customers` before using its bare name. For durable capture, provision the table on the named connection first. Use the same qualified name for capture (`ON FAILURE QUARANTINE TO pg.intake_quarantine`) and replay (`REPLAY QUARANTINE pg.intake_quarantine;`). The engine writes the evidence columns when a rule fails. Do not seed them with manual inserts.

Quarantine tables capture the source row **as it was read** (including unselected source columns) along with engine-generated diagnostic columns:

| Column | Type | Description |
| :--- | :--- | :--- |
| `__dq_column` | `VARCHAR` | The column that failed the rule. |
| `__dq_rule` | `VARCHAR` | The rule predicate (e.g. `'NOT NULL'`, `'MATCHES ^[^@]+@[^@]+$'`). |
| `__dq_reason` | `VARCHAR` | Human-readable explanation of the validation failure. |
| `__dq_value` | `VARCHAR` | Offending value as a string representation. |
| `__dq_status` | `VARCHAR` | Lifecycle state: `'quarantined'`, `'released'`, `'replaying'`, or `'replayed'`. |
| `__dq_ts` | `DATETIME`| Timestamp when the row was quarantined. |
| `__dq_run_id` | `VARCHAR` | Run that captured the row. |
| `__dq_capture_scope` | `VARCHAR` | Capture scope for the failing statement. |
| `__dq_origin_row_id` | `VARCHAR` | Original row identifier when available. |
| `__dq_row_id` | `VARCHAR` | Stable unique identifier for the captured row. |

---

## Example 1: Standard Staged Import with Quarantine

Quarantine requires a section label (`import_customers:`) which acts as the re-entry point during subsequent replay operations.

```sql
CREATE CONNECTION src AS FLATFILE('data/customers.csv');

import_customers:
SELECT
    CustomerId EXPECT NOT NULL ON FAILURE THROW,
    Email      EXPECT MATCHES '^[^@]+@[^@]+$' ON FAILURE QUARANTINE,
    Age        EXPECT >= 0 AND <= 120 ON FAILURE QUARANTINE,
    Region     EXPECT IN ('NA', 'EMEA', 'APAC') ON FAILURE QUARANTINE
INTO clean_customers
FROM src
ON FAILURE QUARANTINE TO quarantine_customers WITH (RETENTION = '30 DAYS')
ON FAILURE THROW;
```

---

## Example 2: Triaging Captured Rows with SQL

Data stewards can query quarantine tables directly to identify common failure trends and inspect source context.

```sql
-- 1. Identify which rules fail most frequently
SELECT __dq_column, __dq_rule, COUNT(*) AS FailureCount
FROM quarantine_customers
WHERE __dq_status = 'quarantined'
GROUP BY __dq_column, __dq_rule
ORDER BY FailureCount DESC;

-- 2. Inspect specific bad records
SELECT CustomerId, Email, Age, __dq_column, __dq_reason
FROM quarantine_customers
WHERE __dq_column = 'Email' AND __dq_status = 'quarantined';
```

---

## Example 3: Replaying Corrected Rows

To remediate quarantined rows:
1. Update the invalid data fields in the quarantine table.
2. Set `__dq_status = 'released'`.
3. Execute `REPLAY QUARANTINE`.

```sql
-- Fix invalid email domain and mark row ready for replay
UPDATE quarantine_customers
SET Email = 'alex@example.com',
    __dq_status = 'released'
WHERE CustomerId = 'CUST-1049' AND __dq_status = 'quarantined';

-- Replay all released rows through the original pipeline section
REPLAY QUARANTINE quarantine_customers;
```

During replay, the engine claims released rows, re-runs them through the section label logic (`import_customers:`), inserts successful rows into `clean_customers`, and marks them `__dq_status = 'replayed'`.

---

## Example 4: In-Script Remediation (`HANDLING = SCRIPT`)

If a pipeline already knows how to fix bad rows programmatically in the same run (without human intervention), use `HANDLING = SCRIPT`.

```sql
SELECT 
    CustomerId EXPECT NOT NULL ON FAILURE QUARANTINE,
    Region
INTO clean_orders
FROM raw_orders
ON FAILURE QUARANTINE TO #needs_default WITH (HANDLING = SCRIPT);

-- Fix bad rows immediately in the same session
INSERT INTO clean_orders (CustomerId, Region)
SELECT 0, Region 
FROM #needs_default 
WHERE __dq_rule = 'NOT NULL';
```

`HANDLING = SCRIPT` disables replay manifests and steward queue entries, eliminating unnecessary administrative backlog.

When no row fails, `#needs_default` still exists, empty, with the same columns, so the fix-up statement simply inserts nothing. That holds for an empty source too, because this statement reads a single table. For a statement that joins, groups or aggregates, an empty input leaves the table uncreated, and a statement that reads it fails with `Unknown source`. See [Data-quality rules](../../reference/statements/dml/data-quality-rules.md) for which statements qualify.

---

## Common Pitfalls

### Portal queue in v0.21.0

The quarantine queue distinguishes unavailable data from confirmed empty results. Use Refresh to
retry a failed queue read. Close and reopen a failed trend panel to retry its recorded outcomes and
rule inventory. Row preview requires both an enabled connection-preview setting and your own grant
on the captured target's governed connection; a view-only target explains why rows cannot be opened.
If a refreshed queue reports that the open target is unavailable or preview permission was revoked,
its preview and unsaved corrections are cleared. After access is restored, use Reload to read rows again.

Save + Release and Discard submit work to the job channel. A submission ID acknowledges queued work;
the Submitted work panel reports its later execution status. A completed disposition leaves your
current edits and audited reason intact. Use Reload in the row panel to inspect the persisted result.
If an acknowledgement is incomplete or status becomes Unknown, inspect job history before refreshing
the queue and retrying. Unknown does not establish that the original work failed.

For an incomplete replay claim, select the `replaying` row filter. Return to released or Mark replayed
after checking the destination and job history. These recovery actions preserve captured source
values and apply only while the row still has the status you reviewed. Ordinary corrections and
discard actions remain available for `quarantined` and `released` rows.

### Capture and editing limits

- **Quarantining into `#temp` tables**: Except when using `HANDLING = SCRIPT`, quarantine targets must be **durable database tables**, not session `#temp` tables. `#temp` tables are destroyed when the session exits, which destroys the quarantine evidence.
- **Modifying diagnostic columns**: When updating rows for replay, edit only the source columns (e.g. `Email`, `Age`). Do not alter `__dq_rule` or `__dq_row_id`.

---

## Related Topics

- [Column Quality Rules](column-quality-rules.md) — Declaring `EXPECT` predicates.
- [Multi-Row and Cross-Table Rules](multi-row-and-cross-table-rules.md) — Checking uniqueness and foreign key existence.
- [Data Stewardship and Impact Analysis](data-stewardship-and-impact.md) — Portal steward workflows.
