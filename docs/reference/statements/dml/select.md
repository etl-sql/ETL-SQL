# SELECT

Retrieves, transforms, and projects rows from connections, in-memory `#temp` tables, subqueries, files, or scalar expressions. Supports inline output routing via `INTO #temp` or `INTO @variable`, named window definitions, data quality annotations, and pushdown execution.

---

## Syntax

```sql
SELECT [DISTINCT] [TOP n [PERCENT] [WITH TIES]]
  <column_expressions...>
  [INTO #destination_table | @scalar_variable]
  FROM <source_reference>
  [<join_type> JOIN <source_reference> {ON <join_condition> | USING (<column> [, ...])}]
  [WHERE <filter_predicate>]
  [GROUP BY [ALL] <group_by_expressions...>]
  [HAVING <group_filter_predicate>]
  [WINDOW <window_name> AS (<window_specification>) [, ...]]
  [QUALIFY <window_filter_predicate>]
  [ORDER BY ALL [ASC | DESC] | <sort_expression> [ASC | DESC] [NULLS FIRST | NULLS LAST] [, ...]]
  [OFFSET n ROWS]
  [FETCH {FIRST | NEXT} [n] {ROW | ROWS} {ONLY | WITH TIES} | LIMIT n]
  [ON FAILURE <failure_action>];
```

---

## Clauses & Output Routing

| Clause | Description |
| :--- | :--- |
| `INTO #temp` | Materializes the query result into engine memory as a temporary table. |
| `INTO @variable` | Assigns the result to a variable that is declared with a type such as `INT`. The query must have one column and at most one row. Without a row the variable is `NULL`. If the variable is not declared, or is declared as `TABLE`, it holds the rows as a table. With `FOR JSON` or `FOR XML` the variable gets the text. |
| `SELECT @a = expr, @b = expr ...` | Sets declared variables. The query must return at most one row. Without a row the variables do not change. The same `SELECT` can't return other columns or have `INTO`. |
| `WINDOW name AS (...)` | Defines a reusable named window clause for multiple `OVER name` function projections. |
| `QUALIFY <cond>` | Filters calculated window function outputs without wrapping in a subquery or CTE. |
| `ORDER BY ... NULLS FIRST \| NULLS LAST` | Places `NULL` first or last for one sort key, after `ASC` or `DESC`: `ORDER BY amount DESC NULLS LAST`. Without it `NULL` sorts lowest: first for `ASC` and last for `DESC`. Also valid in a window `ORDER BY` and in `WITHIN GROUP (ORDER BY ...)`. |
| `TOP n` / `LIMIT n` / `FETCH` | Caps the number of returned rows. Row order is unspecified without an `ORDER BY` clause and can change as data grows or a `#temp` table spills to disk; always pair with `ORDER BY` when deterministic selection matters. |
| `WITH TIES` | After `TOP n` or `FETCH FIRST n ROWS`: also returns the rows that have the same `ORDER BY` values as the last one, so the result can have more than `n` rows. `FETCH ... WITH TIES` needs `ORDER BY`. |
| `ON FAILURE ...` | Routes records violating inline `EXPECT` data quality rules (e.g. `QUARANTINE` or `WARN`). |

---

## Examples

### 1. Cross-Source Ingestion into In-Memory Staging (`INTO #temp`)

Extract records from a remote SQL Server connection, apply transformations, and stage in engine memory:

```sql
CREATE CONNECTION src AS MSSQL(SERVER='sql01.internal', DATABASE='SalesDB');

DECLARE @start_date DATE = '2026-08-01';

SELECT 
    order_id,
    customer_id,
    amount,
    currency_code,
    order_date
INTO #staged_orders
FROM src.dbo.Orders
WHERE order_date >= @start_date AND status = 'COMPLETED';

PRINT 'Staged ' + CAST(@@ROWCOUNT AS VARCHAR) + ' orders into engine memory.';
```

### 2. Scalar Variable Assignment (`INTO @variable`)

Capture summary statistics, watermarks, or record counts into session variables:

```sql
DECLARE @max_order_id INT;
DECLARE @total_revenue DECIMAL;

SELECT MAX(order_id) INTO @max_order_id FROM #staged_orders;
SELECT SUM(amount)   INTO @total_revenue FROM #staged_orders;

PRINT 'Max Order ID: ' + CAST(@max_order_id AS VARCHAR);
PRINT 'Total Staged Revenue: $' + CAST(@total_revenue AS VARCHAR);
```

One query can set more than one variable:

```sql
SELECT @max_order_id = MAX(order_id), @total_revenue = SUM(amount) FROM #staged_orders;
```

A query that returns more than one row is an error. Use an aggregate, or `TOP 1` with `ORDER BY`. This is also the rule for
a subquery that is used as one value, such as `SET @x = (SELECT ...)`. To join text from many rows, use `STRING_AGG`.

### 3. Named Window Specifications & `QUALIFY`

Compute multi-tier analytical ranks across regional partitions using reusable `WINDOW` blocks:

```sql
SELECT 
    region,
    sales_rep,
    quarterly_sales,
    RANK() OVER regional_window AS sales_rank,
    AVG(quarterly_sales) OVER regional_window AS regional_average
INTO #top_performers
FROM #sales_data
WINDOW regional_window AS (PARTITION BY region ORDER BY quarterly_sales DESC)
QUALIFY sales_rank <= 3;
```

### 4. Production Data Quality Gate (`EXPECT` & `ON FAILURE`)

Enforce strict schema validation rules during ingestion; invalid rows are automatically diverted to a quarantine store:

```sql
import_customers:
SELECT 
    customer_id EXPECT NOT NULL ON FAILURE QUARANTINE,
    email       EXPECT MATCHES '^[^@]+@[^@]+$' ON FAILURE QUARANTINE,
    credit_score EXPECT BETWEEN 300 AND 850 ON FAILURE WARN,
    registered_at
INTO #clean_customers
FROM source_feed.raw_customers
ON FAILURE QUARANTINE TO #quarantine_customers;
```

### 5. String Concatenation with an Alias

Use `||` inside any scalar expression. Arithmetic binds more tightly than concatenation, and
concatenation binds more tightly than comparisons. If either operand is `NULL`, the result is `NULL`.

```sql
SELECT 'Dept ' || department_id AS department_label
FROM #departments;
```

---

## Repeated Column Names

`SELECT INTO` rejects an empty or whitespace-only alias before creating the target.

An unnamed expression or a `VALUES` column without an alias gets `column_1`, `column_2`, and so on, using its position starting at one. Supply aliases to give a persisted result stable names.

If two columns of a result have the same name, each column after the first gets a number:

```sql
SELECT o.status, c.status
FROM #orders o JOIN #customers c ON o.customer_id = c.id;
-- Columns: status, status_1
```

- Names are compared without regard to case. A number that would give the name of another column is skipped.
- An outer query, a CTE or a `FOREACH` body uses the new name, for example `status_1`. A CTE column list, such as `q(order_status, customer_status)`, replaces the names by position.
- `INTO` does not add numbers, because a stored table keeps its column names. The statement stops with an error, and its destination stays as it was. Give each column its own name with `AS`, or leave one out with `* EXCLUDE`.

## A Name That Two Tables Have

If two joined tables have a column with the same name, name the table. Without it, the query stops with an error:

```sql
SELECT status FROM #orders o JOIN #customers c ON o.customer_id = c.id;
-- Ambiguous column name 'status': o and c have it. Name the table, as in o.status.
```

The name alone is allowed in these places:

- The column that [`USING` or `NATURAL JOIN`](../query-syntax/join-using.md) shares.
- An `ORDER BY` item that is the name of one output column, as in `SELECT o.id, c.status ... ORDER BY status`. An expression such as `ORDER BY UPPER(status)` needs the table.
- `HAVING` and `ORDER BY` of a grouped query, and the result of a window function in `QUALIFY`, if one output column has the name.

## A Comma in FROM

`FROM a, b` joins like `CROSS JOIN`. A comma can also come after a join: `FROM a JOIN b ON a.id = b.id, c`.

`RIGHT JOIN` and `FULL JOIN` are an error after a comma, because `a, b RIGHT JOIN c` has different rows in different databases.
Write `a CROSS JOIN b RIGHT JOIN c ON ...` to join `a` and `b` first, or put `b RIGHT JOIN c` in a subquery to join these first.

## `*` Over a Join

`*` returns every column of every table in `FROM`, in the order in which the tables are listed. `c.*` returns the columns of one table. Both can have [modifiers](../query-syntax/select-modifiers.md):

```sql
SELECT o.*, c.* EXCLUDE (id)
INTO #order_details
FROM #orders o JOIN #customers c ON o.customer_id = c.id;
```

- A name that two tables have is numbered as described above.
- If the engine cannot find the columns of a table, the query stops with an error. Name the columns instead.

## `INTO` an Existing Table

`SELECT ... INTO` a table that exists replaces its rows and keeps its columns. It matches by name, unlike `INSERT ... SELECT`, which uses the position. A column of the query that the table does not have is an error.

---

## Grouped Queries

With `GROUP BY` or an aggregate function, each select item needs one value for a group. It can use the `GROUP BY` columns, aggregate functions, variables and constants. Any other column is an error. `HAVING` without `GROUP BY` makes one group of all rows.

```sql
SELECT UPPER(region) AS region, SUM(amount) AS total
FROM #sales
GROUP BY region;
```

`GROUP BY` and `HAVING` can also use the alias of a select item. A column of the table comes before an alias with the same name. The example above has one row for each `region`, so `East` and `EAST` can give two rows with `SET CASE_SENSITIVE ON`. To group by a changed value, repeat the expression, as in `GROUP BY UPPER(region)`. `HAVING` can repeat it too: `GROUP BY id % 2 HAVING id % 2 = 1`. `ORDER BY` uses the alias first.

With `ROLLUP`, `CUBE` and `GROUPING SETS`, a column that a row leaves out is `NULL`. This includes a literal used as a grouping key. Other literals keep their values. `GROUPING(column)` returns 1 for such a row and 0 for the others. You can use it in the select list, `HAVING` and `ORDER BY`: `HAVING GROUPING(region) = 1` keeps only the rows without a region.

A `GROUP BY` position must not refer to an aggregate. A source column used directly in `ORDER BY` must be grouped in a grouped query, even on empty input. Give repeated tables distinct aliases in a self-join.

Window frame offsets cannot be `NULL`. A frame cannot start with `UNBOUNDED FOLLOWING` or end with `UNBOUNDED PRECEDING`. A frame that starts at the current row cannot end with a preceding bound.

`ORDER BY` in a grouped query can use an aggregate or a group expression that is not in the select list, as in `SELECT region FROM #sales GROUP BY region ORDER BY MAX(amount) DESC`. With `DISTINCT`, select it too.

## Size Limits

| Part of a script | Limit |
| :--- | :--- |
| `UNION`, `AND`, `OR` parts | No fixed limit |
| `EXCEPT` or `INTERSECT` parts in one query | 100 |
| Arithmetic or `\|\|` operators in a row | 500 |
| Nested expressions, or nested `BEGIN` and `IF` blocks | 100 |
| Nested subqueries | At least 32 |

A script over a limit stops with an error. Use a `#temp` table to split it.

---

## Pushdown vs. Engine Execution

- **Engine Context**: Queries against `#temp` tables, files, or multi-source cross-joins execute inside the ETL-SQL engine. Features like star modifiers (`* EXCLUDE`), `QUALIFY`, and `EXPECT` rules are evaluated in-engine.
- **Remote Pushdown**: Single-source queries against database connections (`MSSQL`, `POSTGRES`, `ORACLE`, `SNOWFLAKE`) are pushed down to the target database when syntax is compatible. Use `EXECUTE <conn> BEGIN ... END` for vendor-proprietary SQL statements.
- **`NULLS FIRST` / `NULLS LAST`**: PostgreSQL and Oracle connections are sent the placement. For other connections the engine reads the rows and sorts them itself.
- **`TOP` / `LIMIT`**: The database is sent the form that it has. The engine applies the limit on Oracle, and applies `PERCENT` and `WITH TIES` on every database but SQL Server.

---

## References & Related Recipes

- [DML Statements Reference](README.md)
- [Query Syntax Reference](../query-syntax/README.md)
- [Data Quality Rules](data-quality-rules.md)
- [QUALIFY](../query-syntax/qualify.md)
- [SELECT Modifiers](../query-syntax/select-modifiers.md)
- [ETL Cookbook: Staged Ingestion](../../../cookbooks/etl/staged-ingestion.md)
- [ETL Cookbook: Data Quality Gate](../../../cookbooks/etl/data-quality-gate.md)
- [ETL Cookbook: Multi-Context Join](../../../cookbooks/etl/multi-context-join.md)
- [Syntax Index](../../../syntax-index.md)
