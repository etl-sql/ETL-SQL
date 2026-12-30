# ETL-SQL Security Model

ETL-SQL treats scripts as powerful automation inputs. A script can move data, call connectors, write files, send email, run scheduled jobs, and publish reports. That is useful, but it is also inherently risky.

This document describes the controls ETL-SQL provides, where they are enforced, what defaults are used, and what risks remain. It is intended for security reviewers, administrators, and AI agents generating or modifying ETL-SQL scripts.

ETL-SQL does not claim that a script sandbox eliminates all risk. The goal is narrower and more practical: reduce accidental damage, block common host escape paths, make dangerous actions visible, and give administrators clear places to harden deployments.

---

## Supported Releases

ETL-SQL is pre-1.0 software under active development. Security fixes are made on the latest released
minor line. As of this review, that is `0.24.x`. Older `0.x` lines do not receive routine security
backports unless a published advisory explicitly says otherwise.

| Version | Security updates |
| :--- | :--- |
| `0.24.x` | Supported |
| `< 0.24` | Upgrade to the latest release |
| Unreleased builds | Development only; not a supported production baseline |

The applicable deployment claim also matters. A feature present in source is not automatically
certified for every topology. See [Deployment Profiles](docs/architecture/deployment-profiles.md) and
the [v0.19.0 certification ledger](artifacts/release-evidence/0.19.0/deployment-profiles/claims-index.md), the latest one
committed.

---

## 1. Threat Model

ETL-SQL assumes that script content may be mistaken, over-broad, or hostile. The engine therefore applies guardrails around host filesystem access, network egress, environment variables, credentials, resource use, and script self-modification.

The primary risks addressed are:

- Reading sensitive host files such as SSH keys, cloud credentials, system files, build outputs, or session metadata.
- Writing executable or script files that could alter application behavior.
- Exfiltrating data through unapproved network destinations or environment variables.
- Accidentally running destructive operations without previewing the impact.
- Exhausting host resources through large file operations, recursive directory walks, large string results, regex work, or parallel execution.
- Leaking credentials through diagnostics, connection metadata, or generated output.

The primary risks not fully solved by ETL-SQL are:

- A trusted user intentionally writing a destructive script.
- A script operating inside a broad approved safe zone.
- Secrets intentionally embedded in string literals, email bodies, report text, or `PRINT` output.
- An administrator choosing permissive configuration such as unrestricted paths or wildcard network access.
- Compromise of the host OS, process memory, build environment, or deployment credentials.

---

## 2. Security Defaults

| Area | Default | Notes |
| :--- | :--- | :--- |
| Path protection | `Restricted` | Blocks known system, credential, IDE, build, and session metadata locations. |
| Connector host allowlist | Allow all hosts | Configure `Security:AllowedHosts` to enable strict outbound allowlisting. The infrastructure egress fence still applies. |
| Infrastructure egress fence | Enabled | Blocks cloud metadata, link-local, container-host, and cluster-service destinations unless an exact local exemption applies. Administrator-declared denied CIDRs cannot be exempted. |
| Environment variables | Allow three host facts | The shipped configuration permits `TEMP`, `USERDOMAIN`, and `PROCESSOR_ARCHITECTURE`; all other `ENV()` reads are denied. Use an empty list for deny-all. |
| File operation count | 100 per script | Configurable with `Security:MaxFileOperationsPerScript`. |
| SMTP email sends | 100 per script | Configurable with `Security:MaxSmtpEmailsPerScript`; scripts may lower or raise up to the configured ceiling with `SET MAX_SMTP_EMAILS_PER_SCRIPT = n`. |
| Recursive directory depth | 5 levels | Configurable with `Security:MaxRecursiveNestingDepth`. |
| Parallel degree ceiling | 32 | Configurable with `Security:MaxParallelDegree`; session-level overrides are validated. |
| String result ceiling | 100 MiB | Configurable with `Security:MaxStringResultSize`. |
| Regex timeout | 1000 ms | Configurable with `Security:RegexMatchTimeoutMs`. |
| Plaintext connection secrets | Blocked | `Engine:AllowPlaintextSecrets` defaults to `false`. Prefer `SECRET:name`; use `ENC:` for portable encrypted literals. |
| Disk spill encryption | Enabled | `Security:SpillEncryptionEnabled` defaults to `true`. `Security:RequireSpillEncryption` can require encryption and reject script attempts to turn it off. |
| Script file writes | Blocked | `.etlsql`, `.rptsql`, `.sql`, `.py`, `.js`, `.sh`, `.bat`, `.cmd`, and `.etls` are write-blocked. |
| Dangerous file types | Blocked | Executables, libraries, installers, shell/batch files, system files, and cert/key containers such as `.pfx` / `.cer`. |
| Snapshot encryption at rest | AES-256-GCM | `.etlsnap` report packages are compressed and encrypted at rest with versioned key rotation, bound to their tenant scope and storage key. |
| PGP output | AES-256, SHA-512 | TripleDES and SHA-1 need `PGP_ALLOW_LEGACY = ON` per statement, are logged, and can be forbidden by policy (`Security:ForbidLegacyCrypto`). Old files still decrypt. |
| Generated RSA keys | 4096 bits | `CREATE SSH_KEY_PAIR` and `CREATE PGP_KEY_PAIR` refuse fewer than 3072 bits and won't replace an existing key without `OVERWRITE = ON`. |
| Logins over SMTP and FTP | TLS required | A login is not sent without TLS unless the connection sets `ALLOW_PLAINTEXT_AUTH = ON`, which is logged and linted. |
| Database `SSL_MODE` | Checked | An unknown Postgres or MySQL mode fails the connection; it used to fall back to the driver default. |
| Tenant bundle import | Signature required | `etl-sql admin tenant validate`, `preflight` and `import` need a verified operator signature unless `--allow-unsigned` is given. |

These defaults are guardrails, not a replacement for least-privilege deployment. Production services should run under dedicated OS accounts with restricted filesystem, database, network, and SMTP permissions.

---

## 3. Enforcement Points

Most script-level filesystem checks flow through `SecurityService`:

- `ValidatePath()` normalizes paths, resolves symlinks, applies path protection mode, blocks protected directories, blocks drive/root paths, and protects session metadata.
- `ValidateFileType()` blocks dangerous extensions and denies unknown extensions unless a session override permits them.
- `ValidateWriteAccess()` blocks writes to script and source-code file types.
- `CheckRunawayProtection()` enforces operation-count and recursion-depth limits.
- `ValidateHost()` applies network egress allowlist checks.
- `ValidateEnvVar()` applies environment-variable allowlist checks.
- `ValidateStringSize()` applies large string-result controls.
- `ValidateThresholdOverride()` validates session-level threshold increases.

Engine and connector code must call `IExecutionContext.ResolvePath()` before local filesystem access. That is the boundary that routes paths through the security service. Bypassing it in connector or handler code is a security bug.

---

## 4. Filesystem Sandbox

### 4.1 Path Protection Modes

`Security:PathProtectionMode` supports three modes:

| Mode | Behavior |
| :--- | :--- |
| `Restricted` | Default. Blocks known system, credential, build, IDE, and session metadata paths. Allows ordinary data paths outside blocked areas. |
| `Defined` | Denies all filesystem access unless the resolved path is inside an approved safe zone. |
| `Unrestricted` | Disables path and extension validation. Use only in isolated development or disposable environments. |

### 4.2 Restricted Path Blocks

In `Restricted` mode, the engine blocks paths containing protected segments such as:

| Category | Examples |
| :--- | :--- |
| OS core | `Windows`, `System32`, `SysWOW64`, `etc`, `/bin`, `/sbin`, `/root`, `/usr`, `/var`, `/proc` |
| Credentials and identity | `.git`, `.ssh`, `.aws`, `.azure`, `.kube`, `.gnupg`, `.config`, `Users/Public` |
| IDE and build state | `.vscode`, `.idea`, `node_modules`, `bin`, `obj` |
| Windows system locations | `Program Files`, `Program Files (x86)`, `ProgramData`, `AppData`, `Documents and Settings`, `Config.msi`, `System Volume Information` |
| Linux system locations | `/boot`, `/dev`, `/lib`, `/lib32`, `/lib64`, `/libx32`, `/lost+found`, `/run`, `/srv`, `/sys` |

`/media` and `/mnt` are not blocked, since data volumes are often mounted there. Add them, or any
other path, with `Security:AdditionalBlockedPaths`; add extensions with
`Security:AdditionalBlockedExtensions`.

Access to a drive root or filesystem root, such as `C:\` or `/`, is blocked in `Restricted` mode.

Session metadata is also protected. Scripts cannot directly access `.etlsession` files, `.recovery.json` manifests, or direct `_temp` session storage paths unless the engine is performing an internal operation.

### 4.3 Approved Safe Zones

Administrators can configure `Security:ApprovedSafeZones` to identify directories where certain guarded operations are allowed.

Safe zones matter in two ways:

- In `Defined` mode, filesystem access is allowed only inside safe zones.
- In `Restricted` mode, a safe zone can authorize access that would otherwise hit standard restricted-directory checks.

If a safe-zone path contains sensitive path segments, the engine logs a warning when that access is authorized. Safe zones should therefore be narrow and data-specific. Do not safe-zone broad user profiles, repo roots, system directories, or cloud credential directories.

Important implementation note: `IsSystemPath()` exists and is used by some code paths and display surfaces, but configured safe zones are still an administrative trust boundary. Review safe-zone configuration directly.

### 4.4 File Type Controls

The engine blocks dangerous file types regardless of override flags:

```text
.dll .exe .bat .cmd .sh .msi .sys .com .pfx .cer
```

The data-file allowlist includes:

```text
.csv .json .parquet .avro .db .enc .pgp .asc .gpg .sig .key .pub .pem
.gz .tar .tgz .7z .txt .sql .log .xlsx .xml .yaml .yml .ini .md .zip .dat
.tsv .psv .fixed .etlds .etlenc .etlsnap
```

Unknown extensions are blocked by default. A session can permit an unknown extension with:

```sql
SET ALLOW_FILE_TYPE_ACCESS = '.ext';
```

### 4.5 Script Immutability

Scripts cannot create, overwrite, move, or rename application logic files with these extensions:

```text
.etlsql .rptsql .sql .etls .py .js .sh .bat .cmd
```

This protects the control plane from script-driven self-modification. The engine's file-type allowlist
still permits reading `.sql` for linting and analysis, so write blocking must not be described as a
general read sandbox. Repository authoring policy is stricter: agents must not generate ETL-SQL that
reads `.sql`, `.etlsql`, or `.rptsql` files. `RUN SCRIPT`, report publication, and other host-owned
script-loading paths are separate, purpose-built operations.

---

## 5. Network and Environment Controls

### 5.1 Network Egress

By default, `AllowedHosts` contains `*`, so the configurable connector allowlist permits any host.
This is convenient for local development but permissive for production. It does not disable the
infrastructure egress fence.

To enforce egress allowlisting, configure a non-empty `Security:AllowedHosts` list. Once set, only exact host matches and leading-wildcard domains are allowed:

```json
{
  "Security": {
    "AllowedHosts": [
      "api.github.com",
      "*.microsoft.com",
      "sql-prod.internal.corp"
    ]
  }
}
```

Loopback has no exemption. Once the list is narrowed, `localhost`, `127.0.0.1` and `::1` are denied
unless listed, the same as any other host. Add the exact names your local tooling uses, such as a
Portal or Orchestrator connector pointed at `localhost`.

Independently of `AllowedHosts`, the infrastructure egress fence blocks cloud metadata endpoints,
link-local node services, container-host aliases, and cluster-service discovery names. It is applied
at connection creation, on dynamic HTTP targets and redirects, and at socket connect after DNS
resolution. Exact entries in `Security:EgressFenceExemptions` can exempt built-in destinations.
`Security:DeniedEgressRanges` adds deployment-specific CIDRs with no exemption path. See
[Security Configuration](docs/administration/platform/config/security-configuration.md).

### 5.2 Environment Variables

`ENV('NAME')` is allowlist-only. A bare `SecurityService` starts with an empty list, while the shipped
`src/appsettings.json` permits `TEMP`, `USERDOMAIN`, and `PROCESSOR_ARCHITECTURE`. Configure an
explicit list for the deployed host:

```json
{
  "Security": {
    "AllowedEnvVars": ["APP_ENV", "BUILD_NUMBER", "DEPLOY_TARGET"]
  }
}
```

Use `*` only in trusted single-user environments. In shared environments, broad environment access can expose host secrets.

---

## 6. Resource Governance

The engine enforces configurable ceilings for operations that can destabilize a host:

| Control | Default | Session override |
| :--- | :--- | :--- |
| File operation count | 100 | `SET ALLOW_FILE_OPERATIONS = n` |
| Recursive directory depth | 5 | `SET ALLOW_RECURSIVE_LAYERS = n` |
| Parallel execution degree | 32 | `SET MAX_PARALLEL_DEGREE = n` |
| String result size | 100 MiB | `SET MAX_STRING_RESULT_SIZE = n` |
| Regex timeout | 1000 ms | `SET REGEX_MATCH_TIMEOUT = n` |

Overrides that increase risk are validated against safe-zone context where applicable and produce warning/audit entries. They should be treated as intentional exceptions, not normal script setup. `SET ALLOW_LARGE_STRING_RESULTS ON` is separate from the byte ceiling: it permits guarded oversized string results only when the current script/path is inside an approved safe zone.

Spill encryption and compression are enabled by default. A standalone script can turn encryption
off when encryption is optional. When local deployment configuration or a verified signed
organization policy requires `Security:RequireSpillEncryption = true`, the engine uses encrypted
spill and rejects `SET SPILL_ENCRYPTION OFF`. Compression is configured separately. Keep
OS-level access controls and lifecycle cleanup on the worker scratch volume.

[`SET WHAT_IF ON`](docs/reference/set-commands/set-what-if.md) previews operations with a
dry-run branch in their handler. Ordinary reads can still execute. Check the statements your
script uses and run the first validation in an isolated workspace with limited credentials.

### 6.1 Enterprise Policy Enforcement

Standalone (unenrolled) installations use only local configuration and their built-in guardrails. Under **enterprise enrollment**, an authoritative, signed organization policy can enforce these ceilings — parallelism, file/recursion operations, spill volume, SMTP sends, and maximum materialized string bytes — across the fleet. Verified policy values take final configuration precedence over `appsettings.json`, environment variables, and command-line configuration, and operation-boundary checks prevent scripts from weakening governed ceilings. Enrollment is stored outside ordinary configuration so lower-authority sources cannot disable it, and fail-closed enrollment stops startup or execution when policy is missing, tampered, or expired. See [Authoritative organization policy](docs/administration/platform/organization-policy.md) and [Enterprise machine enrollment](docs/administration/platform/enterprise-enrollment.md).

---

## 7. Credential and Secret Handling

### 7.1 `ENC:` Values

ETL-SQL supports encrypted string values with the `ENC:` prefix. These are decrypted using the active session password set by:

```sql
USE PASSWORD = 'myMasterSecret';
```

New `ENC:` encryption uses the version-2 authenticated envelope:

| Property | Value |
| :--- | :--- |
| Algorithm | AES-256-GCM |
| Key derivation | PBKDF2-SHA256 |
| Iterations | 600,000 |
| Salt | 16 random bytes per operation |
| Nonce | 12 random bytes per operation |
| Authentication tag | 16 bytes |

The same plaintext encrypted twice produces different ciphertext because the salt and nonce are random.

Only the authenticated v2 format decrypts. Legacy version-1 AES-CBC `ENC:` payloads are rejected
with a message to encrypt the value again. Password-based file encryption is a separate
versioned format: current files use AES-256-CBC with independent encryption/HMAC keys and an
authenticate-before-decrypt HMAC-SHA256 tag; legacy unauthenticated files remain readable for
compatibility.

### 7.2 Named Secret References

For shared and production scripts, prefer `SECRET:name` references over embedded values or `ENC:` literals. A named secret is resolved at execution time through the configured secret provider and is masked in diagnostics, logs, metadata displays, support bundles, and audit payloads.

A file-backed script run with no script password stops when it finds a plaintext protected
`DECLARE` or a plaintext connection credential, rather than running and leaving it on disk.
`SECRET:`, `SHARED:` and `ENC:` references, values supplied at run time,
`Engine:AllowPlaintextSecrets`, `NO_SAVE_SENSITIVE`, `NO_SAVE_CONNECTION` and per-connection
`ENCRYPT=OFF` keep working. Comments are never sealed or scrubbed: a commented-out declaration,
connection or `USE PASSWORD` is left as written, by the engine and by VS Code alike.

Supported secret-provider paths include:

- `Environment` — read-only resolution from process environment variables.
- `OsSecretStore` — machine-scoped protected local storage for single-node and SME deployments.
- Portal encrypted store — Portal database-backed secret records protected with the Portal key material and governed by Portal RBAC/audit.
- `HttpsVault` — optional integration for organizations that already operate an external vault.

Canonical script form uses quoted secret references:

```sql
CREATE CONNECTION sales AS MSSQL(
  SERVER = 'sql01',
  DATABASE = 'Sales',
  USER = 'etl_worker',
  PASSWORD = 'SECRET:sales_db_password'
);
```

Secret references resolve only on credential fields by default, such as `PASSWORD`, `TOKEN`, `ACCESS_KEY`, `SECRET_KEY`, and similar connector options. Organization policy or catalog metadata can designate additional sensitive connection fields, such as `HOST`, `SERVER`, `DATABASE`, `BUCKET`, or `PATH`, as maskable and `SECRET:`-resolvable. Designating metadata as sensitive controls resolution and display masking; it does not automatically require every non-credential value to be stored as a secret.

Missing, disabled, or unavailable secret providers fail closed for the operation that requires the secret. Resolved secret values must not be written back into scripts, manifests, exports, diagnostics, or user-visible APIs.

### 7.3 Shared Connections and Sensitive Metadata

The Connection Catalog lets administrators define shared connection metadata once and expose it to scripts through approved aliases. Catalog entries store credential-bearing values as `SECRET:name` references, never resolved secret material. Local catalog entries are machine-scoped; Portal catalog entries are governed by Portal RBAC, audit, environment/tenant scope, and optional sensitive-field classification.

Catalog expansion happens at execution time under the current caller or service identity. After expansion, the connection still passes the normal connector, host allowlist, filesystem, policy, and audit checks. Audit and lineage records should include the alias, connector type, decision, and masked metadata, not resolved credentials.

### 7.4 Machine-Bound Protection

ETL-SQL has machine-bound protection utilities used by session and dataset-related storage paths.

There are three relevant implementations:

- `MachineBoundCrypto`: on Windows, in-memory payloads use DPAPI `LocalMachine`. On Linux/macOS, and for encrypted files everywhere, keys are derived from the engine's machine key: a random key file readable only by its owner, or a server-mounted key named by `ETLSQL_MACHINE_KEY_FILE`.
- `CryptoUtils.Protect()`: on Windows uses DPAPI `CurrentUser`; on non-Windows stores or creates a random key under the user local application data directory (`etl-sql/machine.key`) and can mix optional entropy.
- `CryptoUtils.ProtectMachine()`: on Windows uses DPAPI `LocalMachine`; on non-Windows uses the `MACHINE:` path, AES-256-CBC with an HMAC-SHA256 tag under separate keys derived from the machine key. It is used for administrator-written, service-read machine-scoped secrets and local shared connection catalog entries.

Security implication: machine-bound data is intended to stay local to the deployment context, but the exact portability boundary depends on which utility wrote it, OS behavior, service account, and host configuration.

### 7.5 File Encryption

ETL-SQL supports:

- Standard OpenPGP for every file a user encrypts, with a password (`PASSWORD`) or a public key (`PGP_KEY`), in
  `ENCRYPT FILE`, `ENCRYPT DIRECTORY` and file connections. A password is stretched with salted, iterated
  SHA-256 or SHA-512 at the highest count the format allows. Output uses AES-256 with an integrity check, and SHA-512
  signatures. `PGP_CIPHER`, `PGP_HASH`, `PGP_COMPRESSION` and `PGP_ARMOR` match a partner's spec.
  TripleDES and SHA-1 need `PGP_ALLOW_LEGACY = ON`, are logged with a security event, and are
  refused under the policy `Security:ForbidLegacyCrypto`. A PGP file with no integrity check
  is refused, because a change to it can't be detected. `PGP_REQUIRE_INTEGRITY = OFF` reads it, unless the
  policy `Security:RequirePgpIntegrity` forbids that. Keys from `CREATE PGP_KEY_PAIR` ask partners for AES-256 and
  SHA-512. Before 0.24, PGP output used TripleDES and SHA-1.
- An ETL-SQL format (AES-256-CBC with HMAC-SHA256) for files that stay inside ETL-SQL: `ENCRYPT = MACHINE` and
  `PORTAL` (`.etlenc`), and dataset files.
- Reading files from before 0.24, which `PASSWORD` and `KEYFILE` (an RSA-wrapped AES-256 key) wrote in the
  ETL-SQL format. `KEYFILE` encrypts no new files.

While an encrypted file is read or written, its plain content is in a temporary folder that only the account can
open. The folder is deleted afterwards. If the run crashes, the next start of ETL-SQL, the Portal or the
Orchestrator deletes it.

Generated private keys are created owner-only on Linux and macOS, are never replaced without
`OVERWRITE = ON`, and log a warning when they have no passphrase.

### 7.6 Connection Transport

- SMTP and FTP never send a login without TLS unless the connection sets `ALLOW_PLAINTEXT_AUTH = ON`.
  The opt-out is logged each run and reported by the `ConnectionTransportSecurity` lint rule.
  Anonymous FTP and SMTP relays without a login are unchanged.
- SFTP requires a pinned host key unless `ALLOW_UNPINNED_HOST_KEY` is set. MD5 SFTP pins and SHA-1
  FTPS pins still match but log a warning.
- SFTP offers no SHA-1 or CBC algorithms unless `LEGACY_ALGORITHMS = ON`, which logs a warning.
  `REQUIRE_PQ_KEX = ON` refuses a server without post-quantum key exchange.
- An unknown Postgres or MySQL `SSL_MODE` fails the connection. Modes that don't check the server's
  certificate are reported by the linter.

All key files and data files still need to pass path validation before script-level access.

### 7.7 Masking, Redaction, and Leak Prevention

To protect credentials from accidental exposure in logs, trace files, exception dumps, operator consoles, and audit trails, ETL-SQL applies system-wide sanitization via the `SecretRedactor` utility. 

Key features include:
- **Last-Mile Redaction**: Strips raw secrets, API keys, tokens, Bearer authorization headers, and encrypted values (prefixed with `ENC:`, `DPAPI:`, `MACHINE:`, or `SECRET:`) and replaces them with a uniform mask (`********`).
- **Exception Redaction**: Catches and wraps unhandled exceptions in a `RedactedException`, sanitizing credentials and sensitive values from both exception messages and raw stack traces before logging or displaying them.
- **Diagnostics Masking**: Redacts recognized credential fields in connection string parsing, database options, and metadata diagnostics.
- **Data classification and masking**: [Schema scanning](docs/reference/cli/scan.md) suggests tags for review. Use [explicit column masking](docs/reference/transform/mask_pii.md) when the workflow needs transformed values.
- **Linter Warning Gates**: Checks script composition at compile time, warning on common leak patterns (e.g. referencing sensitive variables directly inside `PRINT` or `SEND EMAIL` bodies).

While ETL-SQL significantly reduces the risk of accidental secret leaks, someone who can edit a script and run it with the secret available can still bypass these checks. For example, a script can compare a protected value piece by piece and rebuild it, or send it as a password to a server its author controls. Treat permission to edit and run such a script as permission to read its secrets. Security-sensitive deployments should combine these engine controls with repository access controls, script review, and least-privilege service account configurations.

---

## 8. Reporting and Portal Security

Report-SQL and the Portal add a web surface around script execution and report viewing.

Controls include:

- `ReportPlayer` binds to `127.0.0.1`; port selection is configurable with `ReportPlayer:Port`.
- `SnapshotStore` uses atomic write behavior and path-based async locks to reduce snapshot corruption during refreshes.
- Portal records report publish/update/delete, folder permission, subscription, saved view, share link, embed token, dataset, and admin actions in portal audit logs.
- Portal publish and update flows validate script paths against configured script roots.
- Production startup validates JWT, dataset-at-rest, OIDC, and HA key-ring configuration and fails closed on invalid required material.
- Security stamps and refresh-token revocation invalidate sessions after account, role, group, ACL, password, or directory-mapping changes.
- Local accounts enforce first-login password change, account lockout, and password hashing through ASP.NET Core Identity.
- Folder, report, dataset, Studio, and administrative permissions are enforced server-side. UI visibility is not an authorization boundary.
- Browser responses carry CSP with per-response script nonces, `nosniff`, referrer and permissions policies, and controlled `frame-ancestors` configuration.
- Authentication, anonymous-token, Designer, and metrics endpoints have configurable fixed-window rate limits.

### 8.1 Snapshot Packaging & At-Rest Encryption
Report snapshots (`.etlsnap`) are packaged as compressed ZIP streams containing the report layout, metadata, and optional binary data tables.
- **AES-256-GCM Encryption**: The compiled package is encrypted at rest using AES-256-GCM. The authenticated data covers the key version, the tenant scope and the storage key (`ETLSNAP2`), so a package copied over another fails to decrypt. Older `ETLSNAP1` packages, which bound only the key version, still read.
- **Host-bound packages**: Without a configured key, packages fall back to host-bound machine encryption. Once a key is configured, a host-bound package is re-encrypted under it the first time it is read, with a warning, or refused when `Portal:Dataset:RefuseMachineBoundSnapshots` is on.
- **Key Derivation & Rotation**: Cryptographic keys are derived from the configured `Portal:Dataset:AtRestKey` and mixed with versioning headers. The `SnapshotPackageService` supports versioned key rotation, resolving legacy keys from a configured dictionary (`Portal:Dataset:PreviousAtRestKeys`) to decrypt older snapshots.

Production portals must configure `Portal:Dataset:AtRestKey` as a base64 value that decodes to at least 32 bytes, along with a non-secret `Portal:Dataset:AtRestKeyVersion`. Startup fails closed when the current key, previous-key map, or legacy-key version is missing, invalid, too short, duplicated, or internally inconsistent. The only supported exception is `Portal:Dataset:AllowMachineFallback=true`, which is for deliberate development or standalone use and creates host-bound caches that cannot be restored on another machine.

Portal secrets are bound to their tenant and name the same way (`dp2:`, `ps2:`); older `dp:` and
`km1:` rows still read.

Machines that fetch signed policy can be held to a registered TLS client certificate. Behind a
TLS-terminating proxy, the forwarded-certificate header is read only from addresses listed in
`Portal:PolicyAuthority:TrustedProxies`; from anywhere else it is ignored and audited.

Backups must preserve the Portal database, Orchestrator database, `Portal:ScriptRootPath`, `Portal:SnapshotDirectory`, `Portal:DatasetRootPath`, Data Protection key ring, JWT secret, dataset at-rest key and versions, and Orchestrator API key as one coordinated set. Restoring dataset files or database rows without the matching key material makes cached datasets and snapshots unreadable.

### 8.2 Identity and Authentication

The Portal supports local accounts and federated OpenID Connect (OIDC). LDAP verification can be
enabled alongside the selected primary provider:

- **Token Validation**: Strictly validates OIDC signatures, issuer authority, and token audience.
- **Group Claim Synchronization**: Maps configured OIDC group claims to portal groups for folder, report, and dataset authorization. Membership is reconciled on login and token/session renewal according to the configured identity-provider and Portal JWT/refresh-token lifetimes; revocation is not an instantaneous push from the identity provider.
- **LDAP Lifecycle Boundary**: LDAP membership synchronization occurs at login. The Portal does not
  continuously poll the directory for disabled or removed accounts; offboarding must also disable
  the Portal account to revoke its sessions promptly.
- **Service Boundary**: The Orchestrator API key authenticates the Portal service. Human or service
  caller identity is carried separately in a short-lived signed assertion, and management routes
  require both where configured.

ETL-SQL delegates MFA, conditional access, device trust, and risk-based authentication to the configured identity provider. The Portal validates the resulting token and bridges it into its own JWT/refresh-token session. Keep Portal token lifetimes aligned with the organization's identity-provider reauthentication policy.

### 8.3 Payload and Memory Boundaries (Apache Arrow)

ETL-SQL uses the Apache Arrow columnar format to keep large payloads out of the initial browser manifest:

- **On-Demand Lazy Loading**: Visuals with 10,000 or more rows are serialized as binary Apache Arrow IPC streams inside the encrypted snapshot. The web dashboard initially loads a lightweight manifest and requests the row payload on demand. This reduces initial server/client memory pressure; it is not an authorization, download-prevention, or exfiltration control.
- **Engine Temp Table Spilling**: To protect the host from memory exhaustion, active `#temp` tables that exceed memory ceilings are automatically spilled to the host filesystem as columnar Apache Arrow IPC packages, subject to path protection rules.

### 8.4 Native Vector Rendering

Server-side chart generation uses a managed C# Grammar of Graphics pipeline (`PlotPlan` $\to$ SVG
vector output). That renderer runs without an embedded JavaScript engine or a headless browser.
Optional browser-backed PDF export is a separate path that launches an installed browser against a
configured report URL. RCE, SSRF, browser, and connector risks remain elsewhere in the product.

Generated SVG is limited to vector geometry and escaped text. The renderer does not emit inline
`<script>` elements, external resource references, or HTML event handlers. The browser report runtime
still executes the shipped ETL-SQL JavaScript bundle and must remain protected by normal web controls.

Operational cautions:

- Treat `.rptsql` files as executable scripts, not passive dashboard definitions.
- Restrict who can publish, update, or execute report scripts.
- Do not expose ReportPlayer directly to untrusted networks without an authenticated reverse proxy or the Portal.
- Review share-link and embed-token lifetimes and revocation behavior before enabling external access.

### 8.5 Deployment and Tenant-Isolation Boundaries

Security claims are profile- and topology-specific:

- Solo and Team deployments rely on local process, OS account, filesystem, database, and network boundaries.
- Enterprise adds signed organization policy, provider-backed shared state, remote audit delivery, enrollment, and HA certification gates.
- Managed Dedicated SaaS uses disjoint per-tenant deployment boundaries and passed its v0.19.0 profile lane.
- Shared SaaS uses tenant-aware shared control planes with hardened per-run execution. Its hostile-isolation profile lane passed and is marked release-eligible in the v0.19.0 certification ledger.

Certification remains lane-specific. The v0.19.0 Enterprise-to-SaaS, Solo-to-SaaS, SaaS exit, and
upgrade transition lanes name Managed Dedicated explicitly; the passing Shared SaaS profile lane does
not silently broaden those transition claims.

The Portal's environment/tenant identity must come from host routing and signed authority, not a
caller-selectable request value. Operators must isolate every environment's databases, artifact
roots, secrets, key rings, service keys, enrollment state, and security-event outbox. See
[SaaS Tenant Isolation](docs/architecture/saas-tenant-isolation.md) and
[Deployment Profile Certification](docs/administration/platform/deployment-profile-certification.md).

---

## 9. Audit and Observability

ETL-SQL produces security-relevant logs and tables, but these should not be described as immutable audit logs unless your deployment stores them in an append-only or externally protected log system.

Engine-level visibility includes:

- `SecurityException` messages for denied path, file type, write, host, environment-variable, and resource-threshold access.
- Warning logs for authorized sensitive safe-zone access and risky threshold overrides.
- Messages when `SET ALLOW_...` security overrides are used.
- `SHOW SAFE ZONES` for active safe-zone visibility.
- `SHOW JOB HISTORY` for job execution history, including rows processed, status, peak RAM, CPU time, script hash metadata where available, and error messages.

Portal-level visibility includes:

- Database-backed audit records for admin, report, folder, dataset, subscription, sharing, embedding, saved view, and alert actions.
- CSV export for portal audit review, including per-row correlation ids (HTTP request trace identifier or background operation id).

Portal audit guarantees and boundaries:

- **Transactional Audit Integrity**: Security-sensitive portal mutations (user/role/password/token lifecycle, ownership transfer, group membership, folder and dataset ACLs, SMTP definitions, capability revocations, subscription delivery outcomes) use transactional outbox patterns. The audit row commits in the same database transaction as the mutation—ensuring that a security policy modification cannot succeed without its corresponding audit record being durably written.
- Audit retention is opt-in (`Portal:Audit:RetentionDays`; default keeps rows forever).
- Local/shared audit tables in the application database, whether SQLite or PostgreSQL, are mutable database records and are **not** tamper-proof by themselves. The supported enterprise posture is scheduled export/forwarding to external append-only storage; in-database tamper-evident hash chaining is an explicit non-goal for this release.

**Log hygiene (portal-wide rule):** credential material must never reach log output, persisted failure detail, or audit records — including when a downstream error echoes a secret back (e.g. an SMTP server returning the password in an authentication error). Credential-bearing error paths sanitize the secret out before it is logged, persisted, or audited; the subscription delivery executor is the canonical case and is enforced by an automated test that drives a failure whose error text contains the SMTP password and asserts it appears in neither the captured logs, the returned reason, the delivery ledger detail, nor the audit row. Operational metrics (`GET /api/admin/metrics/operational`) expose active/queued executions, recent execution/delivery failure rates, and dataset/snapshot disk usage without exposing any secret.

Recommended production posture: forward engine and portal logs to an external log sink with retention, access controls, and tamper-resistant storage.

### 9.1 Security-Event Delivery and Remote Audit Outbox

Beyond local logs, ETL-SQL emits a dedicated, versioned **security-event** stream (policy denials and boundary violations, carrying correlation/job/script/policy/tenant/node identifiers) to a configured SIEM collector over HTTPS, backed by a durable local outbox and deduplicated by event ID. Separately, Portal audit rows are written with a durable outbox row **in the same database transaction** as each protected mutation and can be forwarded to a remote collector under `Portal:Audit:*`. Both paths support **fail-closed** thresholds: when an enrolled organization's signed policy configures security-event thresholds, or when `Portal:Audit:RequireRemoteDelivery` is active (which turns on automatically for an enrolled deployment with a collector configured), security-sensitive mutations are blocked once remote delivery is judged unavailable rather than proceeding un-audited. A denial is always decided and enforced before reporting — an unavailable sink cannot turn a denial into an allow. See [Central security events and SIEM delivery](docs/administration/platform/security-events.md) and [Durable audit outbox and remote collectors](docs/administration/platform/audit-outbox.md).

---

## 10. Test and Development Mode

`SecurityService` has an `IsTestMode` flag used by tests and some development execution contexts. In test mode, paths under the application base directory, current directory, and temp directory are treated as safe-zone-like locations for development and CI practicality.

Automatic detection is limited to .NET test-host processes (`testhost`, `vstest.console`, xUnit, or
Microsoft Test Platform assemblies); ordinary `dotnet run` does not enable it. Tests and isolated
contexts can still set the flag explicitly. Do not use test-host behavior as proof of production
hardening. Validate the deployed host process with explicit production configuration.

Even in test mode, dangerous file extensions and script immutability checks still apply, but path access is more permissive for test directories and temp directories.

No flag turns these checks off for the engine's own work. Code that manages engine files, such as saved sessions, works on them directly and checks that the path stays inside its own folder.

---

## 11. AI Agent Rules

AI agents working in this repository or generating ETL-SQL scripts must follow these rules:

These rules follow [AGENTS.md section 3](AGENTS.md#3-zero-trust-security-guardrails), which is the authority.

- Never generate scripts that print, email, concatenate, serialize, or log passwords, API keys, tokens, connection strings, raw secret values, `SECRET:` references, or `ENC:` values.
- Never write scripts that read from or write to `.etlsql`, `.rptsql`, or `.sql` files, or that mutate `.py`, `.js`, shell, batch, or executable files.
- Never access system directories, a drive root, `.git`, or local `.ssh` content. SFTP and explicit `KEYFILE` use follow their own references and path policy.
- Stay within 100 file operations and five recursion levels unless the script authorizes more with `SET ALLOW_FILE_OPERATIONS` or `SET ALLOW_RECURSIVE_LAYERS`.
- Use absolute, intentional data paths and expect them to pass `ResolvePath()`.
- Guard destructive DML or file operations with a `SET WHAT_IF ON` pass or an explicit transaction/rollback.
- Prefer staging cross-source data in `#temp` tables so filtering, lineage, masking, and validation happen in engine context.
- Do not rely on `Unrestricted` path mode, wildcard `AllowedHosts`, or wildcard `AllowedEnvVars` for production examples.
- When editing connector or handler code, route every local filesystem path through `IExecutionContext.ResolvePath()`.

---

## 12. Known Limitations and Residual Risks

| Risk | Severity | Current mitigation |
| :--- | :--- | :--- |
| Safe zones are administrative trust boundaries. A broad safe zone can authorize risky access. | High | Keep safe zones narrow and data-specific; inspect with `SHOW SAFE ZONES`. |
| Network egress is allow-all by default. | Medium | Configure `Security:AllowedHosts` in production. |
| With the default `AllowedHosts` of `*`, scripts can reach loopback services. | Medium | Narrow `AllowedHosts`; loopback is then denied unless listed. Isolate local control-plane services from script processes. |
| SaaS evidence is topology- and lane-specific. A passing profile lane does not certify unnamed transition, upgrade, or HA paths. | Medium | Check the release claims ledger and linked evidence bundle for the exact topology and operation being claimed. |
| Audit logs are not inherently immutable. | Medium | Forward logs to protected external storage. |
| `SET ALLOW_...` overrides are script-controlled once safe-zone conditions are met. | Medium | Limit safe zones and review scripts before scheduling. |
| Scripts can disable optional spill encryption. Compression has a separate setting. | Medium | Require spill encryption through deployment configuration or enrolled policy, and protect worker scratch storage at the OS/container layer. |
| SMTP abuse can still occur within the configured send limit. | Medium | Keep `Security:MaxSmtpEmailsPerScript` conservative, restrict SMTP credentials, monitor send volume, and use provider-side throttles. |
| Secrets can still be intentionally written into output by a script author. | High | Use linting, review, least-privilege accounts, and restricted output sinks. |
| The engine permits `.sql` reads for lint/analysis even though writes are blocked. | Medium | Follow the stricter repository authoring rule; expose script content only through purpose-built, authorized host operations. |
| The standalone security-event outbox path is machine-wide by default. | High in co-located environments | Set `ETLSQL_SECURITY_EVENT_OUTBOX_PATH` to a distinct persistent path per deployment or environment. |
| Development/test mode can be more permissive than production. | Medium | Verify production behavior in the real host process and configuration. |
| Host compromise defeats process-level controls. | High | Use OS hardening, service accounts, patching, endpoint controls, and secret rotation. |
| Explicit legacy opt-ins (`PGP_ALLOW_LEGACY`, `ALLOW_PLAINTEXT_AUTH`, `--allow-unsigned`, unverified `SSL_MODE`s) still weaken a run. | Medium | Each is logged; forbid legacy PGP with `Security:ForbidLegacyCrypto`, and review the lint rule `ConnectionTransportSecurity`. |
| On Windows, generated private keys get the folder's permissions. | Medium | Keep keys in a folder only the service account can read. |
| RSA, ECDSA and ECDH are not quantum-safe; recorded traffic and files could be decrypted later. | Medium (long-lived data) | See section 13. AES-256 at rest is not affected. |

---

## 13. Cryptography and Quantum Readiness

| Use | Algorithms |
| :--- | :--- |
| Data at rest (`ENC:`, Portal secrets, snapshots, spill, key-material envelopes) | AES-256-GCM, or AES-256-CBC with HMAC-SHA256; PBKDF2-SHA256 for passwords |
| `KEYFILE` file encryption | AES-256 key wrapped with RSA-OAEP-SHA256 |
| PGP | AES-256, SHA-512 by default; RSA keys of 3072 bits or more |
| Policy and bundle signatures | RSA |
| Transport | TLS, as provided by the OS and drivers |

AES-256 is not materially weakened by known quantum attacks. RSA and elliptic-curve keys are, so
data that must stay secret for many years should not rely on them alone. The
[post-quantum readiness audit](docs/architecture/decisions/post-quantum-readiness-audit.md) lists
every algorithm and where it is used, and the ROADMAP entries CR08–CR15 track the migration.
ETL-SQL makes no FIPS 140-3 or CNSA 2.0 claim.

---

## 14. Supply-Chain and Dependency Security

Known advisories in third-party packages are checked every day and at every release. They do not stop
builds or tests, because a new advisory is published without any change in our code.

- **Every build:** NuGet advisories (NU1901 to NU1904) are shown as warnings.
- **Every day:** the `Library Advisories` workflow checks `main` and each unreleased release branch, and opens one issue per advisory. It covers all NuGet packages, direct and transitive, and every npm lock file in the repository.
- **Every release:** `Tag Release` stops on any known advisory that is not accepted in `scripts/accepted-advisories.json`. An acceptance needs a reason, the person who accepted it, and an end date. After that date the release stops again. A check that could not run also stops the release.
- The pre-release gate (`scripts/Test-PreRelease.ps1`) additionally blocks on non-Legacy deprecated packages and reports outdated ones.
- Dependabot monitors NuGet, npm, and GitHub Actions dependencies. CodeQL analyzes C# and JavaScript/TypeScript on `main` pushes and on its scheduled workflow.
- A repository hygiene ratchet (`scripts/check-repo-hygiene.mjs`) runs in CI. It fails on committed run output, unreferenced top-level folders or scripts, untracked large files, and any rise in dead-code counts.
- The pre-release flow scans for committed secrets, generates a CycloneDX SBOM, checks third-party inventory drift, and publishes SHA-256 checksums. Release automation also creates keyless build-provenance attestations for published artifacts.

Reproduce locally with `dotnet restore ETL-SQL.slnx`, then `node scripts/library-advisories.mjs audit . artifacts/library-advisories.json`.

### 14.1 Response Procedure for a Library Advisory

1. Read the advisory linked in the issue. Identify the affected package, the fixed version, and whether we reference it directly (`Directory.Packages.props`, `package.json`) or only through another package. If it is serious and reachable in ETL-SQL, plan a patch release.
2. **Direct NuGet package:** update its version in `Directory.Packages.props` (central package management) to a fixed release.
3. **Transitive NuGet package:** prefer updating the direct parent to a release that no longer pulls the vulnerable version; otherwise pin the transitive package centrally with a `PackageVersion` entry in `Directory.Packages.props` at a fixed version.
4. **npm package:** run `npm audit fix` in the affected root, or update the offending dependency in `package.json`; commit the updated `package-lock.json`.
5. After any dependency change, regenerate the inventory (`node scripts/generate-third-party-inventory.js`) and review `THIRD-PARTY-NOTICES.md` so license compliance moves with the version change.
6. Run the check again and commit the dependency, lockfile, and inventory updates together.
7. **No fixed release exists, or the affected code is not reachable:** replace or remove the dependency, or have the Product Owner accept the advisory. Add it to `scripts/accepted-advisories.json` with `id`, `packages`, `reason`, `acceptedBy`, `accepted` and `until`. Keep details of an exploitable problem out of that file and out of the issue.

---

## 15. Security Contact

To report a security vulnerability in ETL-SQL, please use one of these **private** channels — do **not** open a public issue or include vulnerability details in public discussions:

- **GitHub private vulnerability reporting:** open a private report from the repository's **Security → Report a vulnerability** tab (GitHub Security Advisories).
- **Email:** [etlsqlsoftware@gmail.com](mailto:etlsqlsoftware@gmail.com).

Include, where possible:

- The affected release, component, deployment profile, and operating system.
- A minimal reproduction or proof of concept with sensitive values removed.
- The expected and observed behavior, prerequisites, and impact.
- Whether the issue is already public or has a disclosure deadline.
- A safe way to contact you for follow-up.

Do not include production credentials, customer data, private keys, or access tokens. Do not test
against systems or data you do not own or have explicit permission to assess. The maintainers will
acknowledge receipt, validate scope and severity, coordinate a fix and release when needed, and agree
on disclosure timing before publishing an advisory. Exact response and remediation times depend on
severity, reproducibility, and release impact; this policy does not promise a fixed SLA.

Security questions without a suspected vulnerability can use GitHub Discussions or the contact
email. Public issues are appropriate after coordinated disclosure or when they contain no sensitive
security detail.

---

**Policy Version**: 0.24.0
**Last Review Date**: 2026-12-03 (claim ledger: [security-md-claim-ledger](docs/architecture/decisions/security-md-claim-ledger.md))
**Reference Standards**: NIST SP 800-132 for PBKDF2 parameter guidance, OWASP secure logging principles, and least-privilege service deployment practices.
