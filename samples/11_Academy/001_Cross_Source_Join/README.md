# Academy 001: Join data from different sources using SQL

Join a built-in synthetic user list to the bundled CSV. You need ETL-SQL
`v0.24.0` and either ETL-SQL Tools in VS Code or the ETL-SQL CLI. The sample
requires no database setup, Docker, or credentials.

## Run in VS Code

1. Follow the [ETL-SQL Tools setup](../../../docs/guides/onboarding/QUICKSTART.md) if needed.
2. Open this sample folder in VS Code. Keep `customer_regions.csv` beside both scripts.
3. Open [direct.etlsql](direct.etlsql). With the editor focused and no text selected, press **F5**.
4. In **ETL-SQL Results**, select **Results** to inspect the three rows. Open [staged.etlsql](staged.etlsql) and press **F5** to run the alternative.

Each script starts with `SET INTERACTIVE_MODE ON;`. This lets `CREATE CONNECTION`
update the named connections when you run the same file again in the editor session.
The staged version refreshes both temporary tables on every run with `SELECT INTO`.

## Run from the command line

From this sample folder, run:

```powershell
ETL-SQL run direct.etlsql --no-record
ETL-SQL run staged.etlsql --no-record
```

Use the full path to the CLI if it is outside your shell's search path.

## Read the results

Both scripts return the three rows in [expected.csv](expected.csv), in ID order. The
CSV uses `NULL` to represent the SQL null for user 103, who has no region mapping.

`demo.Users` supplies users from the built-in `MOCKDB()` source. `regions.FILE`
reads the CSV through the `FLATFILE` connection. Octocolee runs the direct join.
The staged script casts the CSV ID to `INT` and creates `#customers` and `#regions`
before joining them. You can inspect or reuse these named temporary tables in later
statements in the same script. Run the full script when trying an added statement.

## Try it

After running `direct.etlsql` once, add `103,West` on its own line in
`customer_regions.csv` and save. Return to the same `direct.etlsql` and press **F5**.
User 103 now has region `West`. The first two rows stay the same.

Remove the added line, save the CSV, and press **F5** in `direct.etlsql` again.
User 103's region returns to SQL `NULL`.

Next, [catch and correct a bad region in Academy 002](../002_Quarantine_Rows/README.md).
