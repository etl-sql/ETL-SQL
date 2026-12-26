# `eng.lineage_history`

Durable lineage events captured across orchestrated runs. Qualify the schema with an Orchestrator connection to query a remote catalog.

```sql
SELECT * FROM prod_orch.eng.lineage_history WHERE target_table = 'Orders';
```

Columns: `id`, `run_at`, `job_name`, `target_table`, `target_column`, `source_tables`, `operation`, `tags`, `source_file`, `line`.

A table on a connection with a [`LINEAGE_NAME`](../statements/ddl/lineage-name.md) is stored with that name, such as `Sales Warehouse.dbo.Orders`. Other tables keep the alias of the script, such as `dw.dbo.Orders`.

The physical names in [`eng.lineage`](lineage.md) (`target_physical` and `source_physical`) aren't kept in this table or in the Portal catalog.

## References

- [Lineage](../statements/session-control/lineage.md)
- [Engine Catalog](README.md)
