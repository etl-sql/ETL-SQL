# Academy 002 — Catch a misspelled region before loading orders

Three orders arrived in [orders.csv](orders.csv). Only North, South and West are valid.
Keep the good orders and identify the row that needs a correction. Octocolee reads the local
CSV and checks the region in engine memory. The script leaves the source file unchanged.

## Try it

Copy this lesson folder to a writable location. Keep both files together.

- **Terminal** — In the copied folder, run `etl-sql run check_orders.etlsql --no-record`.
- **VS Code** — Open [check_orders.etlsql](check_orders.etlsql), clear any selection and press **F5**.

The first result shows order 102 with region `Wset` and the rule it failed. The second result
contains 101 (North) and 103 (South). All three input rows are accounted for. A successful
exit here means the script handled the bad row. Check the rejection result before delivery.

## Correct the input and rerun

In your copy of `orders.csv`, change `Wset` to `West` and save. Start a fresh session by
running the same terminal command again or using **Developer: Reload Window** in VS Code
before F5. An existing quarantine table can retain rows from an earlier run.

The rejection result should now be empty. The accepted list should contain exactly 101 (North),
102 (West) and 103 (South). Both temporary tables last only for the session.

Next, compare [script handling and steward review](../../../docs/reference/statements/dml/data-quality-rules.md).
