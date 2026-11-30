# etl-sql admin tenant backup

Back up one Shared tenant into split-custody data and keys archives

## Synopsis

```text
etl-sql admin tenant backup [options]
```

## Options

| Option | Description |
| :--- | :--- |
| `--output-dir, -o` | Directory to write the tenant's data and keys archives into (default: current directory). |
| `--tenant` | The Shared tenant to back up or restore. |

## References

- [CLI Reference](README.md)
- [Syntax Index](../../syntax-index.md)

---

<!-- Generated from src/ETL-SQL.App/App/CliOrchestrator.cs by CliReferenceGenerator.
     Do not edit by hand; regenerate with ETLSQL_REGEN_CLI_DOCS=1 dotnet test --filter CliReferenceTests. -->
