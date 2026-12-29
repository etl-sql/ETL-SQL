# etl-sql admin tenant import

Preflight and apply a bundle with workloads disabled

## Synopsis

```text
etl-sql admin tenant import [options]
```

## Options

| Option | Description |
| :--- | :--- |
| `--allow-unsigned` | Accept a bundle without a verified operator signature. Logged as a warning; use only for a bundle you moved yourself. |
| `--base-consistency-point` | Optional check: the consistency digest the target last applied. The target's own record of applied bundles decides whether a delta is in order; this only adds an assertion. |
| `--binding` | Target binding as SOURCE=TARGET (repeatable); preflight also accepts a supplied logical id. |
| `--bundle` | Path to the tenant portability bundle directory. |
| `--collision` | Import collision policy: fail (default) or proceed. |
| `--dry-run` | Compute and print the import plan without changing the target. |
| `--operator-key` | Published operator public key used to verify the bundle signature. |
| `--portal-url` | Portal base URL. Defaults to the ETLSQL_PORTAL_URL environment variable. |
| `--recipient-key` | Recipient public key for export or tenant private key for import. |
| `--require-signature` | Fail unless the bundle carries a signature that verifies against --operator-key. This is the default; the flag is kept for existing scripts. |
| `--tenant` | Target tenant for the imported Orchestrator objects. Omit on a single-tenant (Solo, Team or Enterprise) target. |

## References

- [CLI Reference](README.md)
- [Syntax Index](../../syntax-index.md)

---

<!-- Generated from src/ETL-SQL.App/App/CliOrchestrator.cs by CliReferenceGenerator.
     Do not edit by hand; regenerate with ETLSQL_REGEN_CLI_DOCS=1 dotnet test --filter CliReferenceTests. -->
