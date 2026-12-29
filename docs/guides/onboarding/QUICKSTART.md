# ETL-SQL 5-Minute Quickstart

Use the SQL you already know to run a pipeline, add a data quality gate, and preview a dashboard.
Once the tools are installed, the built-in `MOCKDB()` example needs no database server, credentials,
or network access.

---

## Before You Start

**VS Code (recommended):** install **ETL-SQL Tools** from the VS Code Marketplace and open any
folder. The extension bundles the engine, language server, and report renderer for your platform —
nothing else to install. If commands do not appear after installing, restart VS Code.

**Command line:** download the ETL-SQL CLI from the
[GitHub releases page](https://github.com/etl-sql/ETL-SQL/releases) and check your environment:

```bash
ETL-SQL doctor
```

For a first result before the full pipeline, choose a new folder under a writable directory.

```sh
etl-sql init first-project
cd first-project
etl-sql run hello.etlsql
```

[`init`](../../reference/cli/init.md) creates `hello.etlsql` and `appsettings.json` in the project folder.
Keep the configuration private. Running the sample displays five users from the built-in database.
Running `init` again without `--force` preserves existing files. Stay in the project folder for Step 1.

---

## Step 1: Run Your First Pipeline (1 minute)

Save this as `hello_pipeline.etlsql`:

```sql
-- hello_pipeline.etlsql
SET INTERACTIVE_MODE ON;
PRINT 'Initializing demo pipeline...';

-- 1. Connect to the built-in in-memory mock database
CREATE CONNECTION demo AS MOCKDB();

-- 2. Extract into the engine's #temp workspace
SELECT Region, Total
INTO #staged_orders
FROM demo.Orders;

-- 3. Validate with an inline assertion
ASSERT (SELECT COUNT(*) FROM #staged_orders) > 0, 'Orders table should contain rows';

-- 4. Transform in engine memory
SELECT
    Region,
    COUNT(*)   AS OrderCount,
    SUM(Total) AS TotalRevenue
INTO #regional_summary
FROM #staged_orders
GROUP BY Region;

-- 5. Output results
SELECT Region, OrderCount, TotalRevenue
FROM #regional_summary
ORDER BY TotalRevenue DESC;
```

Press **F5** with no selection in VS Code, or run `ETL-SQL run hello_pipeline.etlsql` in a terminal.
Inspect the order count and revenue by region in the **ETL-SQL Results** panel or terminal.
Octocolee reads the mock source into its own `#staged_orders` table, checks that rows arrived,
and calculates the summary in engine context. Run the whole script so those stages share a session.
The editor keeps that session between runs of the same file, so `SET INTERACTIVE_MODE ON;` lets
`CREATE CONNECTION` update the `demo` connection when you press **F5** again. Without it, the second
run stops because `demo` already exists. See [editor sessions](../../administration/orchestration/sessions-and-variables.md#editor-sessions-vs-code).

---

## Step 2: Add a Data Quality Gate (1 minute)

`EXPECT` rules check rows as they enter staging, before the summary uses them. Replace the
extraction statement (the block marked `2` in the script) with:

```sql
SELECT
    Region /* @d: Sales territory; @owner: rev_ops */
        EXPECT NOT NULL ON FAILURE THROW,
    Total  /* @d: Order total; @unit: USD */
        EXPECT >= 0     ON FAILURE THROW
INTO #staged_orders
FROM demo.Orders;
```

Change `>= 0` to `>= 100` and rerun the whole script to see the rule fail. Restore `>= 0`,
append the query below, and rerun to inspect the source columns behind the summary. The annotation
tags describe the columns alongside the query. See [column quality rules](../data-quality/column-quality-rules.md)
for warnings and for the additional target required when quarantining rows.

```sql
SELECT target_column, source_tables, source_columns
FROM eng.lineage
WHERE target_table = '#regional_summary';
```

---

## Step 3: Turn It into a Dashboard (2 minutes)

Create `sales.rptsql`, then press **F1** → **ETL-SQL: Preview Report**. The dashboard renders beside
your code and refreshes every time you save.

```sql
SET REPORT TITLE = 'Mock Sales Performance';

CREATE CONNECTION demo AS MOCKDB();

SELECT Region, COUNT(*) AS OrderCount, SUM(Total) AS Revenue
INTO #sales_summary
FROM demo.Orders
GROUP BY Region;

CREATE VISUAL RegionalSalesChart AS BAR (
    SOURCE   = #sales_summary,
    MAPPINGS (X = Region, Y = Revenue),
    STYLE    (HEIGHT = '350px')
);

CREATE VISUAL OrdersKpi AS CARD (
    SOURCE   = (SELECT SUM(OrderCount) AS TotalOrders FROM #sales_summary),
    MAPPINGS (VALUE = TotalOrders, LABEL = 'Total Orders')
);

CREATE VISUAL RevenueKpi AS CARD (
    SOURCE   = (SELECT SUM(Revenue) AS TotalRevenue FROM #sales_summary),
    MAPPINGS (VALUE = TotalRevenue, LABEL = 'Total Revenue'),
    OPTIONS  (FORMAT = 'C0')
);

CREATE PAGE SalesDashboard AS DASHBOARD (
    TITLE     = 'Executive Overview',
    STRUCTURE = 'A A / B C',
    MAP ('A' = RegionalSalesChart, 'B' = OrdersKpi, 'C' = RevenueKpi)
);
```

Report-SQL prepares the data in the engine and uses that summary for a bar chart and two KPI cards.
Inspect the chart and totals in the preview. Each letter in `STRUCTURE` is a layout slot.
A slash starts a new row, and a repeated letter stretches a visual across columns.

---

## Step 4: Pass Parameters (1 minute)

Save this as `order_filter.etlsql`. An `INPUT` variable lets the caller change the threshold
without editing the query:

```sql
SET INTERACTIVE_MODE ON;
DECLARE @minTotal DECIMAL INPUT = 100.00;

CREATE CONNECTION demo AS MOCKDB();

SELECT SaleID, Region, Total
FROM demo.Orders
WHERE Total >= @minTotal
ORDER BY Total DESC;
```

From the command line:

```bash
ETL-SQL run order_filter.etlsql --var @minTotal=250.00
```

In a report, the same `INPUT` variable can be bound to a slicer or date picker so viewers change it
from the dashboard.

---

## What `MOCKDB` Contains

`MOCKDB()` seeds realistic sample tables, including `Orders` (`SaleID`, `OrderDate`, `CustomerID`,
`ProductID`, `Quantity`, `UnitPrice`, `Total`, `Region`), `Products`, `Users`, `Employee`, and
calendar tables such as `DimDate`. Try a real source next and adapt the connection, permissions,
and source schema. The staging and summary can keep the same shape when their input columns and
types match.

---

## Next Steps

- [Academy 001 sample](../../../samples/11_Academy/001_Cross_Source_Join/README.md) — run a cross-source join, compare explicit staging, and rerun after editing the CSV.
- [Sample library](../../../samples/README.md) — choose a runnable example by topic.
- [Report Cookbook](../../cookbooks/report/README.md) — runnable reports with example data.
- [ETL Cookbook](../../cookbooks/etl/README.md) — production patterns: incremental loads, SCD Type 2, dead-letter queues, fuzzy matching.
- [Thinking in Pipelines](getting-started.md) — the multi-context engine model.
- [Data Quality Column Rules](../data-quality/column-quality-rules.md) — every `EXPECT` rule and failure action.
- [Data Connectors Reference](../../reference/connectors/README.md) — connect to PostgreSQL, SQL Server, SFTP, APIs, and more.
