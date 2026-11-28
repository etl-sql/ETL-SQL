# Run it

Press **F5** with no selection to run the whole pipeline. The staging, summary, and lineage
queries share one engine session. With lines selected, **F5** runs only the selection.

In **ETL-SQL Results**, inspect revenue and order count by region, then look for the lineage
rows that identify their source columns. If an `EXPECT` rule fails, the run stops with a
diagnostic at that statement.

To stop a long run, use **ETL-SQL: Stop Script** from the Command Palette.
