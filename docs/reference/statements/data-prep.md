# Data Prep Helpers

High-level declarative data preparation statements that generate inspectable in-memory `#temp` tables for common ETL, time-series, reconciliation, and BI reporting workflows.

---

## `GENERATE CALENDAR` {#generate-calendar}

Generates a comprehensive date dimension table populated with fiscal, calendar, weekday, and ISO date attributes:

## Syntax

```sql
GENERATE CALENDAR FROM <start_date> TO <end_date> INTO <destination_table>;
```

### Generated Table Schema

From v0.25.0, calendar columns use lower snake_case. Temporary calendars accept the previous spellings as lookup aliases. A replacement file contains only the new headers. Update downstream queries and map existing stored columns explicitly before loading a fixed schema.

| Column | Type | Example | Description |
| :--- | :--- | :--- | :--- |
| `date_key` | `INT` | `20260816` | Numeric integer surrogate key (`YYYYMMDD`) |
| `date` | `DATE` | `2026-08-16` | Normalized ISO date |
| `full_date_iso` | `VARCHAR` | `'2026-08-16'` | Date as text (`YYYY-MM-DD`) |
| `year` | `INT` | `2026` | Calendar year |
| `quarter` | `INT` | `3` | Calendar quarter (1–4) |
| `year_quarter` | `VARCHAR` | `'2026-Q3'` | Formatted year and quarter |
| `month` | `INT` | `8` | Calendar month (1–12) |
| `month_name` | `VARCHAR` | `'August'` | Full month name |
| `month_short_name` | `VARCHAR` | `'Aug'` | 3-letter month abbreviation |
| `year_month` | `INT` | `202608` | Year and month as a number (`YYYYMM`) |
| `day` | `INT` | `16` | Day of the month (1–31) |
| `day_of_week` | `INT` | `7` | Day of week (1=Monday, 7=Sunday) |
| `day_name` | `VARCHAR` | `'Sunday'` | Full day name |
| `day_short_name` | `VARCHAR` | `'Sun'` | 3-letter day abbreviation |
| `day_of_year` | `INT` | `228` | Day of the year (1–366) |
| `iso_week` | `INT` | `33` | ISO 8601 week number |
| `is_weekend` | `BIT` | `1` | `1` if Saturday or Sunday, else `0` |
| `is_weekday` | `BIT` | `0` | `1` if Monday–Friday, else `0` |
| `is_month_start` | `BIT` | `0` | `1` on the 1st of each month |
| `is_month_end` | `BIT` | `0` | `1` on the last day of each month |
| `is_quarter_start` | `BIT` | `0` | `1` on the first day of each quarter |
| `is_quarter_end` | `BIT` | `0` | `1` on the last day of each quarter |
| `is_year_start` | `BIT` | `0` | `1` on January 1 |
| `is_year_end` | `BIT` | `0` | `1` on December 31 |
| `fiscal_year` | `INT` | `2026` | Fiscal year |
| `fiscal_quarter` | `VARCHAR` | `'FQ3'` | Fiscal quarter, the same as the calendar quarter |
| `relative_days` | `INT` | `0` | Difference in days relative to current execution date |

### Example
```sql
GENERATE CALENDAR FROM '2026-01-01' TO '2026-12-31' INTO #calendar;

-- Align sparse sales with calendar dates to guarantee uninterrupted time-series
SELECT c.date, c.day_name, c.is_weekend, COALESCE(SUM(s.Amount), 0.0) AS DailyRevenue
FROM #calendar AS c
LEFT JOIN #sales AS s ON c.date = s.OrderDate
GROUP BY c.date, c.day_name, c.is_weekend
ORDER BY c.date;
```

---

## `TRANSFORM ... USING FILL_DATES` {#transform}

Fills missing date gaps across partitioned time-series datasets. Generated rows preserve grouping keys and fill metric columns with `GAPS_FILL` (default `0`).

```sql
TRANSFORM <target_table>
FROM <source_table>
USING FILL_DATES (
  DATE_COL = 'column_name',
  GAPS_FILL = 0,
  BY_GROUP = 'partition_column'
);
```

### Example
```sql
-- #daily_sales has gaps where no sales occurred on holidays or weekends
TRANSFORM #daily_sales_filled
FROM #daily_sales
USING FILL_DATES (
  DATE_COL = 'OrderDate',
  GAPS_FILL = 0,
  BY_GROUP = 'Region'
);

SELECT Region, OrderDate, Amount FROM #daily_sales_filled ORDER BY Region, OrderDate;
```

---

## `COMPARE DATASETS` {#compare-datasets}

Compares two datasets by primary key, identifying created, modified, and deleted records:

```sql
COMPARE DATASETS <source_table> WITH <baseline_table>
KEY (KeyColumn1, KeyColumn2)
EXCLUDE (IgnoredColumn1)
INTO <diff_table>;
```

### Generated Diff Schema

- Key columns from source/baseline
- `_change_type` (`'INSERT'`, `'UPDATE'`, `'DELETE'`)
- `_changed_columns` (comma-separated list of altered column names)
- `<column>_old` and `<column>_new` comparison attributes for all non-excluded columns

Text is compared exactly, so a change from `'B'` to `'b'` is an `UPDATE`. `SET CASE_SENSITIVE` does not change that. Each key must be in each dataset only once. Otherwise the statement is an error and the diff table does not change. `NULL` is a key like any other.

### Example: Daily Reconciliation & Audit Capture
```sql
-- Compare current snapshot with previous day snapshot
COMPARE DATASETS #today_customers WITH #yesterday_customers
KEY (CustomerId)
EXCLUDE (LastSeenAt, IngestedAt)
INTO #customer_diff;

-- 1. Route newly created customers
SELECT CustomerId, Email_new AS Email, Status_new AS Status
INTO #new_signups
FROM #customer_diff
WHERE _change_type = 'INSERT';

-- 2. Audit modified accounts
SELECT CustomerId, _changed_columns, Status_old, Status_new
INTO #status_changes
FROM #customer_diff
WHERE _change_type = 'UPDATE' AND _changed_columns LIKE '%Status%';
```

---

## References & Related Recipes

- [Statement Reference](README.md)
- [ASOF JOIN](query-syntax/asof-join.md)
- [PIVOT / UNPIVOT](query-syntax/pivot.md)
- [ETL Cookbook: Cross-Platform Reconciliation](../../cookbooks/etl/cross-platform-reconciliation.md)
- [ETL Cookbook: Time Series Gap Filling](../../cookbooks/etl/time-series-gap-filling.md)
- [Syntax Index](../../syntax-index.md)
