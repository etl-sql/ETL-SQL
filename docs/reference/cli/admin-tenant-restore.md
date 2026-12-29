# etl-sql admin tenant restore

Restore a Shared tenant backup into that tenant's empty partition, with work disabled

## Synopsis

```text
etl-sql admin tenant restore [options]
```

## Options

| Option | Description |
| :--- | :--- |
| `--dry-run` | Run every restore check, then roll back without changing the target. |
| `--from` | Path to the tenant data archive (etl-sql-tenant-backup-*.zip). |
| `--keys` | Path to the matching tenant keys archive (etl-sql-tenant-keys-*.zip). |
| `--tenant` | The Shared tenant to back up or restore. |

## References

- [CLI Reference](README.md)
- [Syntax Index](../../syntax-index.md)

---

<!-- Generated from src/ETL-SQL.App/App/CliOrchestrator.cs by CliReferenceGenerator.
     Do not edit by hand; regenerate with ETLSQL_REGEN_CLI_DOCS=1 dotnet test --filter CliReferenceTests. -->
