# Configurable order review

Review orders for selected regions, a minimum amount, and a calendar period. The script declares five inputs and uses them to choose a CSV and filter its rows. `PATH` selects the file, `DECIMAL` sets the cutoff, `LIST` sets the regions, and two `RELDATE` values define the period.

Use the folder as a unit. The synthetic CSVs describe each order date using month anchors. The query converts those text values into real dates so the same exercise works in any month. Real source files can supply dates directly. The default interval includes the start of the previous month and excludes the start of the current month. Dates are based on the engine's local calendar.

## Run in VS Code

1. Open this folder with the ETL-SQL extension and engine available. Open [`configurable-review.etlsql`](configurable-review.etlsql).
2. Press F5 with no selection. The Results grid shows orders `2`, `4`, and `5`. Order `2` falls on the first day of the previous month and order `5` on its last day. Order `11` falls on the first day of the current month, outside the default window.
3. Change `@Minimum` from `70.00` to `80.01`, save, and press F5 in the same file. Only order `2` remains. Restore `70.00`, save, and press F5 to recover all three rows.

## Run from the CLI

From this folder, run:

```powershell
etlsql run configurable-review.etlsql
etlsql run configurable-review.etlsql --var '@Minimum=80.01'
etlsql run configurable-review.etlsql
```

Each override applies to that invocation. Run the unmodified script with its defaults to recover the baseline. Use one of the following overrides at a time:

| Input | Override | Expected result |
| --- | --- | --- |
| Amount | `--var '@Minimum=80.01'` | Order `2`, `120.00`. |
| Regions | `--var '@Regions=East'` | Order `8`, `95.25`. |
| File | `--var '@OrdersFile=orders-followup.csv'` | Order `9`, `85.50`. |
| Period end | `--var '@End=M+1'` | Orders `2`, `4`, `5`, `11`. The interval includes the previous and current calendar months. |

The default amounts are `120.00`, `80.00`, and `70.00`. The order IDs and amounts stay stable month to month. Calendar dates change with the execution date.

Use typed `RELDATE` variables directly in the date comparisons. `RELDATE()` is the function used for relative date text, such as the synthetic `month_anchor` column in this sample. A file containing ISO dates could instead cast that date column to `DATE`.

[DECLARE](../../../docs/reference/variables-parameters/declare.md) · [RELDATE](../../../docs/reference/functions/datetime/reldate.md) · [CLI run](../../../docs/reference/cli/run.md) · [FLATFILE](../../../docs/reference/connectors/files/flatfile.md)
