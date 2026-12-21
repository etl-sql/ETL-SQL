# Governance Core

Governance Core centralizes three production controls:

- **Plaintext secrets policy enforcement** — the central linter detects and blocks plaintext secret persistence when forbidden by policy.
- **Named secret references** — connector passwords and sensitive connection-string fields can use `SECRET:name` instead of raw secret values.
- **Durable audit forwarding** — Portal security and mutation audit rows are staged in a transactional outbox and can be forwarded to an HTTPS collector, with optional fail-closed behavior.

### Named secret providers

Configure the secret provider in `appsettings.json` or with environment variables under `Governance:Secrets:*`.
The older `Secrets:*` prefix remains accepted as a compatibility fallback, but new deployments should use
`Governance:Secrets:*`.

```json
{
  "Governance": {
    "Secrets": {
      "Provider": "Environment",
      "EnvironmentPrefix": "ETLSQL_SECRET_"
    }
  }
}
```

Supported providers:

| Provider | Required settings | Operational notes |
| :--- | :--- | :--- |
| `Environment` | Optional `EnvironmentPrefix` | Secret names are uppercased; `.` and `-` become `_`. With the prefix above, `SECRET:sales_db_password` resolves from `ETLSQL_SECRET_SALES_DB_PASSWORD`. |
| `OsSecretStore` | `OsStoreRoot`; optional `ProtectionScope`, `ServiceIdentity` | Stores protected values under a fully qualified local directory. Defaults to `ProtectionScope=LocalMachine` (DPAPI `LocalMachine` on Windows, machine-id-derived AES-256-GCM elsewhere), so an administrator can write secrets that a differently privileged service account reads back. On Windows, `LocalMachine` stores disable inheritance and grant access only to `Administrators`, `SYSTEM`, and the configured `ServiceIdentity` (read access); on Unix, directories are created `0700` and secret files `0600`. Set `ProtectionScope=CurrentUser` for personal workstation installs (CLI, VS Code, Desktop Studio) to encrypt with `DataProtectionScope.CurrentUser` (`DPAPI:`) and grant directory/file access to the current user, `SYSTEM`, and `Administrators` only. Values written by releases before machine scoping remain readable by the account that wrote them; rotating a secret upgrades it to the configured scope. The store is never read as plaintext — unrecognized file contents fail closed. |
| `HttpsVault` | `VaultEndpoint`; optional `VaultBearerToken` | The endpoint must be HTTPS. The provider requests `<VaultEndpoint>/<secret-name>` and accepts either a raw response body or JSON `{ "value": "secret" }`. |
| `PortalStore` | none (Portal host only) | Stores secrets encrypted in the Portal database using the cluster-wide Data Protection key ring — the supported multi-node path without an external vault. Managed through `api/admin/secrets` (set, list metadata, verify, verify-all, disable, enable, delete; values are never returned after write, and every mutation is audited). The `secret-store-keyring` health check under `GET /health` decrypt-probes every stored secret so an HA node with a wrong `Portal:Storage:KeyRingPath` fails fast; run `POST api/admin/secrets/verify-all` after a backup/restore to prove the restored key ring can decrypt every value without printing them. Not available to standalone CLI/Orchestrator deployments. |

Environment-variable examples:

```text
Governance__Secrets__Provider=HttpsVault
Governance__Secrets__VaultEndpoint=https://vault.example.com/etl-sql/secrets
Governance__Secrets__VaultBearerToken=ENC:ENCRYPTED_TOKEN
```

A script can name a secret directly (`PASSWORD=SECRET:name`) when you run it yourself without an
identity. Under an identity, only an administrator can; everyone else references a `SHARED:` catalog
connection, whose `SECRET:` references the catalog authorizes. An Orchestrator job always counts as
running under an identity: a job without an owner is refused a direct `SECRET:` reference. Give it a
catalog connection admitted for it (see
[Entries without an access list in scheduled jobs](#entries-without-an-access-list-in-scheduled-jobs)),
or assign it an owner and grant that owner a catalog connection.

### Managing OS secret store secrets from the CLI

With `Governance:Secrets:Provider=OsSecretStore` configured, administrators manage named secrets
without touching secret files directly:

```powershell
etl-sql admin machine secret set --name sales_db_password      # prompts (masked) and confirms
etl-sql admin machine secret list                              # names/status only; identifies provider
etl-sql admin machine secret verify --name sales_db_password   # proves resolution; never prints it
etl-sql admin machine secret rotate --name sales_db_password   # replaces an existing value
etl-sql admin machine secret disable --name sales_db_password  # resolution fails until re-enabled
etl-sql admin machine secret enable --name sales_db_password   # restores the retained value
etl-sql admin machine secret delete --name sales_db_password   # permanently removes the secret
```

`machine secret set` and `machine secret rotate` read the value from a masked interactive prompt (with
confirmation), or from stdin when input is piped (`Get-Content value.txt | etl-sql admin
machine secret set --name x`). `--value` is supported for automation but can persist in shell history —
the CLI warns when it is used. Values are encrypted machine-scoped before they reach disk, so run
these commands on the machine that will resolve the secrets. `machine secret set` on a disabled secret
re-enables it. Secret values are never echoed, logged, or included in error messages.

### Shared connections (connection catalog)

An administrator can catalog a connection once — the SSRS shared data source model — so users
reference it without knowing the credentials. Configure the catalog with
`Governance:ConnectionCatalog:Provider=Local` and `Governance:ConnectionCatalog:LocalRoot=<dir>`.
Like the OS secret store, it defaults to `ProtectionScope=LocalMachine` with optional
`ServiceIdentity` (granting Windows NTFS access only to `Administrators`, `SYSTEM`, and `ServiceIdentity`,
with inheritance disabled) and supports `ProtectionScope=CurrentUser` for personal workstation installs.
Then manage entries from the CLI:

On Windows, run LocalMachine store administration from an elevated administrator session.
The directory ACL is applied before the first write; `ServiceIdentity` grants read access only.
Use `CurrentUser` for a personal store managed without elevation.

```powershell
etl-sql admin machine connection set --alias sales_dw --type MSSQL --option SERVER=sql01 --option DATABASE=Sales --option USER=etl_worker --option PASSWORD=SECRET:sales_db_password
etl-sql admin machine connection set --alias archive_s3 --type S3 --option BUCKET=archive-prod --option ACCESS_KEY=SECRET:archive_access_key --option SECRET_KEY=SECRET:archive_secret_key --sensitive BUCKET
etl-sql admin machine connection list                       # aliases/status and provider identity
etl-sql admin machine connection verify --alias sales_dw     # proves entry and SECRET: references
etl-sql admin machine connection disable --alias sales_dw    # SHARED:sales_dw fails until re-enabled
etl-sql admin machine connection enable --alias sales_dw     # restores the retained definition
etl-sql admin machine connection delete --alias sales_dw
```

Catalog entries hold `SECRET:name` references, never credential values — `set-connection` rejects
raw credentials and points at `admin machine secret set`. Scripts use the entry through the declared connector
type, which must match the catalog entry:

```sql
CREATE CONNECTION dw AS MSSQL('SHARED:sales_dw');
```

At execution the alias expands to the cataloged definition, `SECRET:` references resolve through
the configured secret provider, and script-local options may add to but never override cataloged
credential fields or catalog-owned sensitive fields. An unknown alias, a disabled entry, a connector type mismatch, or an
unconfigured catalog fails connection creation with a clear error.

#### Entries without an access list in scheduled jobs

A local catalog entry with no owner, principals, groups or tenant is unrestricted when you run a
script yourself. An Orchestrator job, in a worker process or inside the service, resolves such an
entry only when the Orchestrator admits it for that run, set by `Governance:Connections:LegacyUnrestricted`:

| Value | Scheduled jobs may use entries without an access list |
|---|---|
| `Deny` (default) | Never. The job fails and names the entry. |
| `Listed` | Only entries granted for the job's tenant, as `Governance:Connections:LegacyUnrestrictedGrants:<n>:Alias` and `:Scope` (a tenant id, or `_unscoped` for jobs without a tenant). If any grant is incomplete, invalid or repeated, no entry is admitted. |
| `SingleTenantOnly` | All of them, but only on a host declared as one trusted domain (below). Otherwise none. |

The declaration is `Execution:TrustDomain=SingleTrusted` with
`Execution:TrustDomainDeclaration:Custodian`, `:Scope` (the host's one tenant, or `_unscoped`) and
`:ExpiresUtc` (an ISO-8601 time with `Z` or an offset). It holds only while it has not expired, the
job runs in the declared scope, the host serves that one tenant (`Orchestrator:TenantId`), or no tenant
at all with `Orchestrator:RequireFederatedIdentity=false`, and neither shared tenancy, SaaS
administration, nor hardened sandbox execution is configured. The software checks these conditions;
it cannot check that every script author is trusted, so the declaration is the operator's statement
of that.

The same declaration decides whether jobs may run **inside the service process**
(`Jobs:UseProcessSpawning=false`, the default). A job there shares the service's memory,
configuration and credentials, so it runs only when the declaration holds for its tenant partition
when it starts. Otherwise it fails without starting, naming the reason. A host that serves more than
one tenant can never hold the declaration: set `Jobs:UseProcessSpawning=true` there.

The lasting fix is to give each entry an access list, which every job then follows.

For multi-node deployments, set `Governance:ConnectionCatalog:Provider=Portal` on the Portal so
entries live in the Portal database (endpoints and options are additionally encrypted at rest with
the cluster keys) and are managed through the audited `api/admin/connections` API: list, masked
detail, set (raw credential values rejected), verify (proves the entry and its `SECRET:`
references resolve, and stamps last-verified), disable, delete, and metadata-only export/import
for promoting entries between environments. Entries record owner, environment scope, and
last-used/last-verified timestamps for governance review. Pair it with
`Governance:Secrets:Provider=PortalStore` so both the catalog and the secrets it references are
cluster-wide.

Portal-cataloged entries can additionally carry **use grants** (Admin → Connections → Detail →
Access, or `api/admin/connections/{alias}/acl`). Entries are deny-by-default: an entry with no
grants can be expanded only by administrators and its owner, and an entry with grants also by
members of a granted group. Grant a group `Use` before other authors can run scripts that name the
alias. The executing user's identity is checked at `SHARED:alias` expansion time, denials are
audited (`SHARED_CONNECTION_USE_DENIED`) without resolving any secret, and executions without an
injected identity are denied. Grants are group-based,
matching the folder/dataset permission model.

Cached report viewing, export, and designer snapshot previews also require connection Use
permission. New snapshots record the `SHARED:` connection aliases expanded during execution
(including parameterized targets and nested `RUN SCRIPT` calls) so stale snapshots remain usable
after source edits or removal while still enforcing grant revocations. Legacy snapshots without
recorded dependencies verify the recorded source hash and fail closed if the source is missing,
changed, or contains unresolved dependencies; refresh older snapshots to record their runtime
dependencies.

Before disabling or deleting, check **impact** (the Impact button in either admin tab, or
`GET api/admin/connections/{alias}/impact` / `GET api/admin/secrets/{name}/impact`): it lists
published reports, subscription job scripts, and orchestrator scheduled jobs whose scripts
reference the alias or secret name, catalog entries that reference a secret, and — for shared
connections — the recorded per-consumer usage (which user resolved the entry, when, and how many
times), captured automatically at `SHARED:alias` resolution.
