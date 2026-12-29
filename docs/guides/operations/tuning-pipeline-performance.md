# Tuning Pipeline Performance and Profiling

ETL-SQL is optimized for high-throughput batch processing and in-memory transformations. You can fine-tune streaming buffer sizes, inspect execution phase metrics, and profile individual SQL statement timings to optimize slow scripts.

---

> **Applies to:** every deployment profile (Solo, Team, Enterprise, SaaS).

## 1. Batch Size Tuning (`--batch-size`)

The `--batch-size` flag controls how many rows are buffered in memory per streaming chunk (default: `10,000` rows).

```bash
# Narrow rows with fast disk/network I/O (increase batch size for throughput)
etl-sql run ingest_simple_csv.etlsql --batch-size 50000

# Wide rows with large text/JSON blobs (decrease batch size to conserve RAM)
etl-sql run ingest_wide_payloads.etlsql --batch-size 2000
```

---

## 2. Performance Breakdown (`--perf`)

Pass `--perf` on the command line to display execution phase timings, memory peaks, and throughput statistics upon script completion:

```bash
etl-sql run nightly_load.etlsql --perf
```

### Sample Performance Output

```text
╭──────────────────────┬───────────╮
│ Metric               │ Value     │
├──────────────────────┼───────────┤
│ Total Rows Processed │ 500000    │
│ Throughput (Rows/s)  │ 271444    │
│ Approx. RAM Peak     │ 48.2 MB   │
│ Disk Spilled         │ 0 MB      │
│ Max Recursion Depth  │ 10000     │
╰──────────────────────┴───────────╯
```

A chart of lexer, parser and execution time appears above the table. The values here are illustrative.

---

## 3. Statement-Level Profiling (`eng.profile`)

Statement timings are collected by default. To find slow statements within a script, query the [`eng.profile`](../../reference/eng/profile.md) catalog view.

```sql
CREATE CONNECTION demo AS MOCKDB();

-- Stage 1: Extract
SELECT Region, Total
INTO #staged_orders
FROM demo.Orders;

-- Stage 2: Aggregate
SELECT Region, SUM(Total) AS TotalRevenue
INTO #summary
FROM #staged_orders
GROUP BY Region;

-- Query performance timings for all preceding statements
SELECT 
    statement,
    duration_ms,
    rows_processed,
    spilled_bytes
FROM eng.profile
ORDER BY duration_ms DESC;
```

Use [`SET PROFILING OFF`](../../reference/set-commands/set-profiling.md) to stop collecting timings when you are measuring the engine itself.

---

## Common Pitfalls

- **Unnecessarily large batch sizes**: Setting `--batch-size 500000` on wide rows (e.g. 50+ columns containing large strings) can cause sudden memory spikes and trigger engine disk spilling.

---

## Related Topics

- [Staged vs. Streaming Ingestion](../pipelines/staged-vs-streaming-ingestion.md) — Ingestion architecture.
- [Configuring Script Logging](configuring-script-logging.md) — Output logging options.
- [CLI Reference](../../reference/cli/README.md) — Complete CLI options.
