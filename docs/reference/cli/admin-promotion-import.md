# etl-sql admin promotion import

Import an Orchestrator promotion package idempotently

## Synopsis

```text
etl-sql admin promotion import [options]
```

## Options

| Option | Description |
| :--- | :--- |
| `--bind` | Target binding in SOURCE=TARGET form (repeatable). |
| `--dry-run` | Compute and print the import plan without changing the target. |
| `--package, -p` | Path to a versioned Orchestrator promotion package. |
| `--portal-bootstrap` | Portal configuration bootstrap to apply into the --tenant tenant of a Shared target, signed in with ETLSQL_PORTAL_IMPORT_TOKEN. |
| `--portal-url` | Portal base URL. Defaults to the ETLSQL_PORTAL_URL environment variable. |
| `--tenant` | Target tenant for the imported Orchestrator objects. Omit on a single-tenant (Solo, Team or Enterprise) target. |

## References

- [CLI Reference](README.md)
- [Syntax Index](../../syntax-index.md)

---

<!-- Generated from src/ETL-SQL.App/App/CliOrchestrator.cs by CliReferenceGenerator.
     Do not edit by hand; regenerate with ETLSQL_REGEN_CLI_DOCS=1 dotnet test --filter CliReferenceTests. -->
