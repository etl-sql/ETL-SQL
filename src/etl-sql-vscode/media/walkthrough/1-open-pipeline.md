# A pipeline in one file

The sample reads orders from the built-in `MOCKDB()` connector. With the extension installed,
it needs no database or credentials.

1. **Extract** into an engine-managed staging table. The inline `EXPECT` rules stop the run if a region is missing or a total is negative.
2. **Transform** the staged rows in Octocolee into a `#summary` temp table.
3. **Output** revenue by region.
4. **Lineage**: `eng.lineage` lists the source columns behind each `#summary` column.

Staging gives the summary a known set of columns to work with. To use a real source later,
configure its connector and adapt the input schema.
