# SUM

Returns the sum of all non-NULL values in a group or window.

## Syntax

```sql
SUM(expression)
SUM(expression) OVER (...)
```

## Parameters

- **expression** - Numeric column or expression to sum.

## Returns

Returns the total of all non-NULL input values. The total has the type of the input, so the sum of a `FLOAT` column is a `FLOAT`.

## Null Behavior

Ignores `NULL` inputs. Returns `NULL` when all input values are `NULL`.

## TOTAL

`TOTAL(expression)` returns a numeric sum. Empty input produces zero, while `SUM` returns `NULL`.

```sql
SELECT TOTAL(amount) AS amount_total FROM #sales;
```

## Examples

```sql
SELECT SUM(amount) AS total_amount
FROM #orders;
```

```sql
SELECT region, SUM(revenue) AS region_total
FROM #sales
GROUP BY region;
```

```sql
SELECT sales_date, revenue,
    SUM(revenue) OVER (
        ORDER BY sales_date
        ROWS BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW
    ) AS cumulative_revenue
FROM #daily_sales;
```

## References

- [Functions](../README.md)
- [COUNT](count.md)
- [AVG](avg.md)
- [MIN](min.md)
- [MAX](max.md)
