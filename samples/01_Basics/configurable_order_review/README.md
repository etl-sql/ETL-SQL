# Configurable order review

Review orders for selected regions, a minimum amount, and a calendar period. `PATH` selects the file, `DECIMAL` sets the cutoff, `LIST` sets the regions, and two typed `RELDATE` inputs define the period.

## Start here

The bundled CSVs are ready to use when the engine's local calendar is in **December 2026**. In another run month, refresh the sample once before running the review. The refresh regenerates exactly [orders.csv](orders.csv) and [orders-followup.csv](orders-followup.csv) in this folder with ISO calendar dates. Use a copy of the folder to keep your own edits to those files.

### VS Code

1. Open this folder with the ETL-SQL extension and engine available.
2. For a different run month, open [refresh-orders.etlsql](refresh-orders.etlsql) and press F5 with no selection.
3. Open [configurable-review.etlsql](configurable-review.etlsql) and press F5 with no selection. The Results grid shows orders **2, 4, and 5** at `120.00`, `80.00`, and `70.00`.

### CLI

Run from this folder. Run the first command if the fixtures need a refresh.

```powershell
etl-sql run refresh-orders.etlsql
etl-sql run configurable-review.etlsql
```

## Try another input

In VS Code, change the region input from `'North,South'` to `'North,South,East'`. Save and press F5. Order `8` joins the original three. Restore `'North,South'`, save, and press F5 to return to orders `2`, `4`, and `5`.

From the CLI, pass one of these overrides to `etl-sql run configurable-review.etlsql`. The saved declarations remain in place. Run the same command without the override to restore the defaults.

| Input | Override | Expected orders |
| --- | --- | --- |
| Amount | `--var '@Minimum=80.01'` | `2` |
| Regions | `--var '@Regions=East'` | `8` |
| File | `--var '@OrdersFile=orders-followup.csv'` | `9` |
| Period end | `--var '@End=M+1'` | `2`, `4`, `5`, `11` |

## Calendar behavior

The review casts each CSV's `order_date` to `DATE`. It uses the typed `@Start` and `@End` inputs directly. The default includes the start of the previous month and excludes the start of the current month. Order `11` falls exactly on the excluded end date.

Run [reldate-function.etlsql](reldate-function.etlsql) with F5 or `etl-sql run reldate-function.etlsql` to evaluate `SELECT RELDATE('M-1');` on its own. The result is midnight at the start of the previous month on the engine's local calendar. It moves with the run date.

For a fixed leap-year check, run `etl-sql run refresh-orders.etlsql --var '@RunMonth=2024-03-01'` and then `etl-sql run configurable-review.etlsql --var '@Start=2024-02-01' --var '@End=2024-03-01'`. Order `5` qualifies on February 29. A default refresh restores the live fixture dates.

[DECLARE](../../../docs/reference/variables-parameters/declare.md) · [RELDATE](../../../docs/reference/functions/datetime/reldate.md) · [CLI run](../../../docs/reference/cli/run.md) · [FLATFILE](../../../docs/reference/connectors/files/flatfile.md)
