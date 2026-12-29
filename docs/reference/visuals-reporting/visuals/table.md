# TABLE

A paginated, sortable data table. Columns are driven by the `SOURCE` query. Every column in the `SELECT` becomes a table column by default. Use `MAPPINGS` to rename, reorder, restrict, and format columns.

## Syntax

```sql
CREATE VISUAL RecentOrders AS TABLE (
  SOURCE   = #orders_view,
  MAPPINGS (
    order_id      AS "Order #",
    amount        FORMAT 'C2' ALIGN 'right' DATA_BAR COLOR '#4472C4' AS "Amount"
  ),
  FORMATTING (
    WHEN amount > 10000 THEN '#d4edda' FONT_COLOR '#155724'
  ),
  OPTIONS (
    PAGE_SIZE = 25,
    SEARCH    = ON
  )
);
```

## Mappings

- **`column_name`**: Include column with its original name.
- **`column_name AS 'Display Name'`**: Rename the column header.
- **`column_name FORMAT 'C2' AS 'Amount'`**: Apply .NET number format and optional rename. In `EXPORT REPORT … FORMAT PDF` and `FORMAT MARKDOWN`, a column without `FORMAT` shows each value as stored, with its full `DECIMAL` scale (`19.9950` stays `19.9950`), and text columns are never treated as numbers. Use `FORMAT` (`'N2'`, `'F4'`, …) to round or group digits.
- **`column_name ALIGN 'right'`**: Set column text alignment (`left`|`center`|`right`).
- **`column_name DATA_BAR`**: Show a proportional fill bar behind cell value.
- **`column_name DATA_BAR COLOR '#4472C4'`**: Data bar with custom color.
- **`column_name COLOR_SCALE FROM '#FF0000' TO '#00FF00'`**: Gradient cell background from minimum to maximum.
- **`column_name IMAGE [WIDTH n]`**: Render cell value as an `<img>` tag (URL column).
- **`column_name HYPERLINK [LABEL 'text']`**: Render cell value as a clickable link.
- **`SPARKLINE(col1, col2, ...) [LINE|BAR|AREA] [AS 'alias']`**: Mini trend chart across columns.
- **`column_name PROGRESS_BAR (MIN = n, MAX = n, COLOR = '#RRGGBB') [AS 'alias']`** — Native progress indicator using the declared numeric range.
- **`column_name FREEZE LEFT|RIGHT`** — Pin column to the left or right boundary during horizontal scrolling.
- **`column_name WIDTH n`** — Set explicit column width in pixels.

*Note: Mappings are combinable, e.g.:*  
`column FORMAT 'C2' ALIGN 'right' DATA_BAR COLOR '#4472C4' AS 'Revenue'`

- `MAPPINGS` restricts visible columns to those listed (in that order).
- If `MAPPINGS` is omitted, all `SELECT` columns are shown.

## Options

- **`PAGE_SIZE = n`**: Rows per page (default `50`; `0` = no pagination).
- **`STRIPED = ON|OFF`**: Alternating row background colours (default `ON`).
- **`GRAND_TOTAL = SUM|AVG|COUNT`**: Total row with the chosen aggregate per numeric column.
- **`TOTAL_POSITION = TOP|BOTTOM`**: Position grand totals at the top (under headers) or bottom (default `BOTTOM`).
- **`DEFAULT_SORT = (column [ASC|DESC], ...)`**: Multi-column initial sort order without sorting in SQL.
- **`SUMMARIZE_ROW = ON|OFF`**: Show a totals row at the top instead of the footer.
- **`SEARCH = ON|OFF`**: Client-side search box above the table (default `ON`).
- **`FONT_SIZE = n`**: Table body font size in pixels.

## Sorting

Column headers are clickable. Click to sort ascending, and click again to sort descending.

## Conditional Row Formatting

```sql
FORMATTING (
  WHEN condition THEN 'bg-color' [FONT_COLOR 'text-color'],
  ...
)
```

## Examples

```sql
CREATE VISUAL GoalStatus AS TABLE (
  SOURCE = #goals,
  MAPPINGS (
    team,
    SPARKLINE(jan, feb, mar) AREA AS 'Trend',
    attainment PROGRESS_BAR (MIN = 0, MAX = 1, COLOR = '#16A34A') AS 'Attainment'
  )
);
```

## References
- [Report SQL Guide](../../../guides/feature-guides/report-sql.md)
