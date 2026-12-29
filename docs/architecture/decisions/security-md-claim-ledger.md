# SECURITY.md claim ledger (2026-12-03)

Every factual claim in [SECURITY.md](../../../SECURITY.md), checked against the code and shipped
configuration for TODO CR07. Verdicts: **correct**, **corrected** (the text was wrong and now matches
the code), **removed**, or **added** (new text for behavior that wasn't described). Line numbers are
from the tree at this review. The cryptography items come from the
[post-quantum readiness audit](post-quantum-readiness-audit.md) and CR01–CR06.

## Supported releases

| Claim | Source | Verdict |
| :--- | :--- | :--- |
| Latest supported minor line is `0.18.x` | `docs/releases/` ends at `v0.23.1.md`; latest tag `v0.23.1` | Corrected to `0.23.x` |
| Certification ledger is v0.18.0 | `artifacts/release-evidence/0.19.0/deployment-profiles/claims-index.md` is the latest committed | Corrected to v0.19.0 (also in §8.5) |

## §2 Security defaults

| Claim | Source | Verdict |
| :--- | :--- | :--- |
| Path protection `Restricted` | `src/appsettings.json` `Security:PathProtectionMode` | Correct |
| `AllowedHosts` allow all | `appsettings.json` `["*"]` | Correct |
| Egress fence on; denied CIDRs not exemptible | `Security:EgressFenceExemptions`, `Security:DeniedEgressRanges` | Correct |
| Env vars: `TEMP`, `USERDOMAIN`, `PROCESSOR_ARCHITECTURE` | `appsettings.json` `Security:AllowedEnvVars` | Correct |
| File operations 100, SMTP 100, recursion 5, parallel 32, string 100 MiB, regex 1000 ms | `appsettings.json` `Security:*`; `SecurityService.cs:210` | Correct |
| Plaintext connection secrets blocked | `appsettings.json` `Engine:AllowPlaintextSecrets = false` | Correct |
| Spill encryption on | `appsettings.json` `Security:SpillEncryptionEnabled = true` | Correct |
| Script write block list | `SecurityService.cs:228` `BlockedWriteExtensions` | Correct |
| Dangerous type list | `SecurityService.cs:226` `BlockedExtensions` | Correct |
| Snapshot AES-256-GCM | `SnapshotPackageService.cs` | Correct; added scope and key binding (CR06) |
| PGP output AES-256/SHA-512 | `PgpFactory.cs`, `PgpProfile.cs` (CR01) | Added |
| Generated RSA keys 4096, floor 3072, `OVERWRITE` | `KeyStrengthPolicy.cs` (CR03) | Added |
| SMTP/FTP logins need TLS | `SmtpDataSource.TlsMode`, `FtpConnector.EnforceCredentialTransport` (CR02) | Added |
| Unknown `SSL_MODE` fails | `DatabaseConnectionStringBuilder.ParseSslMode` (CR04) | Added |
| Tenant bundle signature required | `TenantPortabilityAdminService.RequireSignature`, `TenantValidator/Program.cs` (CR05) | Added |

## §3 Enforcement points

| Claim | Source | Verdict |
| :--- | :--- | :--- |
| `ValidatePath`, `ValidateFileType`, `ValidateWriteAccess`, `CheckRunawayProtection`, `ValidateHost`, `ValidateEnvVar`, `ValidateStringSize`, `ValidateThresholdOverride` exist and do what is listed | `SecurityService.cs:377,707,730,786,342,330,835,853` | Correct |
| `ResolvePath()` is the boundary | AGENTS.md §8; `IExecutionContext.ResolvePath` | Correct |

## §4 Filesystem sandbox

| Claim | Source | Verdict |
| :--- | :--- | :--- |
| Three path modes | `SecurityService` `PathProtectionMode` | Correct |
| OS core list | `SecurityService.cs:249` also blocks `/proc` | Corrected (added `/proc`) |
| Linux list includes `/media`, `/mnt` | `SecurityService.cs:241-242` does not block them | Corrected (removed; pointed to `AdditionalBlockedPaths`) |
| Credentials, IDE/build, Windows lists | `SecurityService.cs:236-253` | Correct |
| `AdditionalBlockedPaths`, `AdditionalBlockedExtensions` | `SecurityService.cs:183-191`; security-configuration.md | Added |
| Root paths and session metadata blocked | `SecurityService.ValidatePath` | Correct |
| Safe zones, `IsSystemPath` note | `SecurityService.cs:1522` | Correct |
| Blocked types `.dll … .cer` | `SecurityService.cs:226` | Correct |
| Data allowlist | `SecurityService.cs:223` also has `.sig .pub .pem .tar .tgz` | Corrected |
| Write-blocked script types | `SecurityService.cs:228` | Correct |

## §5 Network and environment

| Claim | Source | Verdict |
| :--- | :--- | :--- |
| `AllowedHosts` `*` by default; exact and leading-wildcard matches | `SecurityService.ValidateHost` | Correct |
| Loopback has no exemption once narrowed | `SecurityService.cs:354` | Correct (§12 contradicted it; see below) |
| Egress fence scope | security-configuration.md; egress fence code | Correct |
| `ENV()` allowlist-only; bare service starts empty | `SecurityService.ValidateEnvVar` | Correct |

## §6 Resource governance

| Claim | Source | Verdict |
| :--- | :--- | :--- |
| Session overrides `ALLOW_FILE_OPERATIONS`, `ALLOW_RECURSIVE_LAYERS`, `MAX_PARALLEL_DEGREE`, `MAX_STRING_RESULT_SIZE`, `REGEX_MATCH_TIMEOUT` | `LanguageMetadata.cs` | Correct |
| `ALLOW_LARGE_STRING_RESULTS` safe-zone gated | `AstSerializer.cs`, `SecurityService` | Correct |
| `RequireSpillEncryption` from config or signed policy | `OrganizationPolicyDocument.cs:80,314` | Correct |
| Enterprise policy governs ceilings | `GovernancePolicyRegistry.cs` | Correct |

## §7 Credentials

| Claim | Source | Verdict |
| :--- | :--- | :--- |
| `ENC:` v2 AES-256-GCM, PBKDF2-SHA256 600,000, 16-byte salt, 12-byte nonce | `CryptoUtils.cs` `Encrypt` | Correct |
| Legacy v1 `ENC:` still decrypts | `CryptoUtils.cs:104-105` rejects it | Corrected |
| Unattended plaintext credentials and comments (PV01–PV05) | TODO PV04, PV05 | Added |
| Secret providers, `SECRET:` resolution | `SecretProviders` | Correct |
| `MachineBoundCrypto` keys from `/etc/machine-id` or hostname | `MachineBoundCrypto.cs:10-17`; `CryptoUtils.GetMachineKey` (random owner-only file or `ETLSQL_MACHINE_KEY_FILE`) | Corrected |
| `ProtectMachine` non-Windows is AES-256-GCM | `CryptoUtils.ProtectGeneric` (`:746`) is AES-256-CBC + HMAC-SHA256 | Corrected |
| File encryption list | `CryptoUtils.cs`, `PgpFactory.cs` | Corrected: PGP was TripleDES/SHA-1 before CR01; added algorithms, opt-ins, key floors |
| Connection transport | CR02, CR04 | Added (§7.6) |
| Redaction features | `SecretRedactor` | Correct |

## §8 Reporting and Portal

| Claim | Source | Verdict |
| :--- | :--- | :--- |
| ReportPlayer binds `127.0.0.1`, `ReportPlayer:Port` | `ETL-SQL.ReportPlayer/Program.cs:84,526` | Correct |
| Snapshot AES-256-GCM with key rotation | `SnapshotPackageService.cs` | Correct; added `ETLSNAP2` binding and host-bound handling (CR06) |
| Portal secrets | `PortalSecretStoreService.cs` | Added: `dp2:`/`ps2:` binding (CR06) |
| Forwarded client certificate | `PolicyDistributionController.cs` | Added: `TrustedProxies` (CR05) |
| Identity, Arrow, rendering, tenancy text | unchanged code paths | Correct |

## §9 Audit and SIEM

| Claim | Source | Verdict |
| :--- | :--- | :--- |
| `Portal:Audit:RetentionDays`, `RequireRemoteDelivery` | `PortalConfig.cs:466,509-516` | Correct |
| `SHOW SAFE ZONES`, `SHOW JOB HISTORY` | `SystemParser.cs` | Correct |

## §10 Test mode

| Claim | Source | Verdict |
| :--- | :--- | :--- |
| Detection limited to test hosts | `SecurityService.cs:101-114` | Correct |

## §11 Agent rules

| Claim | Source | Verdict |
| :--- | :--- | :--- |
| Rules match AGENTS.md | AGENTS.md §3 also forbids reading script files, exposing `SECRET:` references, system paths and unauthorized limits, and accepts a transaction guard | Corrected to match, with AGENTS.md named as the authority |

## §12 Residual risks

| Claim | Source | Verdict |
| :--- | :--- | :--- |
| "The connector host allowlist always permits loopback" | `SecurityService.cs:354` denies loopback once narrowed | Corrected |
| Legacy opt-ins still weaken a run | CR01–CR05 | Added |
| Windows private-key permissions | `KeyStrengthPolicy.WritePrivateKeyAsync` | Added |
| RSA/ECC not quantum-safe | PQC audit | Added |
| Other rows | — | Correct |

## §13 Cryptography and quantum readiness

New section (CR07): algorithms by use, link to the audit and ROADMAP CR08–CR15, no FIPS 140-3 or
CNSA 2.0 claim.

## §14 Supply chain (was §13)

| Claim | Source | Verdict |
| :--- | :--- | :--- |
| `Test-VulnerablePackages.ps1`, `lib/DependencyAudit.ps1`, `Test-PreRelease.ps1`, `generate-third-party-inventory.js` | `scripts/` | Correct |
| Dependabot, CodeQL | `.github/dependabot.yml`, `.github/workflows/codeql.yml` | Correct |
| Repository hygiene gate (HY10) | `scripts/check-repo-hygiene.mjs`; `ci.yml:94-102` | Added |

## §15 Contact (was §14)

No change.

## Outside SECURITY.md

| Location | Wrong claim | Action |
| :--- | :--- | :--- |
| `CryptoUtils.cs` `ProtectMachine` summary | machine-id-derived AES-256-GCM | Fixed |
| `EncryptionOptions.cs:22` | "machine-unique key" | Fixed |
| [post-quantum-readiness-audit.md](post-quantum-readiness-audit.md) | describes pre-CR01–CR06 behavior | Left as a dated audit record |
