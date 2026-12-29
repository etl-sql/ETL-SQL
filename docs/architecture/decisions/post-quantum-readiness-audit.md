# Post-Quantum Cryptography Readiness Audit

[« Back to parent](README.md)

**Status:** Accepted by the owner (2026-12-03). Findings are evidence; the migration design in §5 is the
starting point for the CR08 ADR, not a final specification.
**Applies to:** v0.24.0 (`release/v0.24.0` at `d794bcd5b`).
**Work items:** classical defects CR01–CR07 in [TODO.md](../../../TODO.md); algorithm agility CR08–CR10 in
[Crypto Agility](../../../ROADMAP.md#security--crypto-agility-and-strong-symmetric-defaults); post-quantum
CR11–CR15 in [Post-Quantum](../../../ROADMAP.md#security--post-quantum-key-exchange-and-signatures).

- **Method:** Read-only review of source, with PgpCore 7.2.0 and SSH.NET 2026.0.0 decompiled from the
  local NuGet cache to verify their defaults, and SECURITY.md compared against the code.
- **Toolchain:** .NET SDK 10.0.300 targeting `net10.0`, from `global.json` and `Directory.Build.props:3`.
- **Line numbers:** `path:line` references are relative to `src/` unless they start with another top-level
  folder, and were correct at `d794bcd5b`. Lines cited from decompiled packages are ILSpy output, not
  upstream source.

## Owner decisions (2026-12-03)

1. **Backward compatibility.** New defaults are modern; anything that already exists stays readable;
   producing a weaker format, or talking to a weaker server, takes an explicit opt-in. The opt-in is
   logged, and signed organization policy can forbid it. This revises PR 1 and PR 6 in §7: files without
   integrity protection and old machine-bound snapshots are read with a warning, not refused.
2. **Set the defaults high once.** AES-256 (already the largest AES key) with SHA-512-based HKDF, HMAC and
   PBKDF2 for new data. Generated RSA keys default to 4096 bits, minimum 3072. Post-quantum uses only
   ML-KEM-1024 and ML-DSA-87. Later changes are algorithm swaps through suite ids, not size increases.
   SHA-256 stays where outside systems compare values: SSH fingerprints, certificate thumbprints and
   vendor checksums.
3. **Per-vendor PGP settings.** `PGP_CIPHER` (including `RECIPIENT`), `PGP_HASH`, `PGP_COMPRESSION` and
   `PGP_ARMOR`. TripleDES and SHA-1 need `PGP_ALLOW_LEGACY = ON` (CR01).
4. **Selectable hash.** `ALGORITHM = SHA256 | SHA384 | SHA512` chooses what is written. Formats record
   their suite, so decryption never needs the setting (CR09).
5. **SECURITY.md.** CR07 audits the whole document, not only the cryptography claims.
6. **Still open:** whether CNSA 2.0 / National Security Systems is a target market; a scoped SYSLIB5006
   suppression; dual vs composite policy signatures (dual recommended).

---

## 0. Summary

1. **The at-rest symmetric layer is in good shape for the quantum era.** `ENC:` v2, `km1:` envelopes, `.etlsnap`, spill v3, shared-tenant backups, Portal Data Protection and the HMAC-based tokens all use AES-256 with HMAC-SHA-256, HKDF or PBKDF2. Grover's algorithm does not threaten AES-256. These need **no PQC re-encryption.** One exception for National Security Systems (NSS): CNSA 2.0 names SHA-384/512, so the SHA-256-based KDFs and MACs are not *CNSA-conformant*, even though they are commercially adequate.
2. **The quantum-vulnerable asymmetric surface is small, and four items matter most:**
   - KEYFILE file encryption: RSA-OAEP key wrap.
   - PGP file exchange and tenant-portability bundles: RSA OpenPGP via PgpCore/BouncyCastle.
   - Organization-policy signatures: RSA-PSS.
   - Gateway workload proof: ECDSA P-256.

   The first two are **harvest-now-decrypt-later (HNDL)** exposures for long-lived data that leaves the host. They are the top PQC priority.
3. **Several classical defects can be fixed today, independent of PQC.** The most significant: every PGP operation uses **TripleDES and SHA-1**, because ETL-SQL never overrides PgpCore's defaults (verified in the decompiled package). That includes partner file encryption, `SIGN FILE` and tenant-bundle manifest signatures. Section 2 lists all of them.
4. **No component is CNSA 2.0 conformant today, and nothing in the repo shows FIPS 140-3 validation.** Do not claim either.

---

## 1. Standards baseline and how to read the classifications

| Item | Status used in this report | Confidence |
|---|---|---|
| FIPS 203 (ML-KEM), 204 (ML-DSA), 205 (SLH-DSA) | Final (Aug 2024) | High |
| CNSA 2.0 algorithms | ML-KEM-1024, ML-DSA-87, LMS/XMSS for firmware and software signing, AES-256, SHA-384/512 | High |
| CNSA 2.0 hybrid stance | NSA does not require hybrid key establishment. It accepts "hybrid-like" constructions where a protocol needs them. ML-KEM-768 hybrids (for example `X25519MLKEM768`, `mlkem768x25519-sha256`) are **not** CNSA 2.0 configurations. | Medium-high (NSA FAQ, plus secondary sources) |
| CNSA 2.0 dates | The 2027 acquisition gate for new NSS and the 2030 phase-out of non-supporting equipment are consistent across sources. The final "exclusive use" date conflicts: **2031 vs 2033** depending on source and FAQ version. | **Verify against NSA's current CNSA 2.0 advisory and FAQ before citing dates.** Secondary sources also report an NSA PQC advisory around 2026-12; I could not read the primary text. |
| Commercial guidance | NIST IR 8547 (initial draft, Nov 2024) deprecates 112-bit RSA/ECC after 2030 and disallows quantum-vulnerable algorithms after 2035. | Medium: verify whether it is final |
| OpenPGP PQC | draft-ietf-openpgp-pqc is reported published as **RFC 9980** | Verify on rfc-editor.org |

**CNSA 2.0 vs commercial.** CNSA 2.0 is binding only for NSS owners and operators and their vendors. ETL-SQL is a commercial product. It becomes subject to CNSA 2.0 only if a customer deploys it inside an NSS or sells it into one. This report tags every recommendation:

- **[NSS]** — needed only for a CNSA 2.0 / NSS deployment profile.
- **[COM]** — recommended for all commercial deployments: HNDL protection, NIST IR 8547 alignment, or classical hygiene.

**Classification legend (used in the Class column):**

- **QR-SYM**: quantum-resistant symmetric cryptography.
- **QV-ASYM**: quantum-vulnerable asymmetric cryptography.
- **EXT**: depends on an external provider or protocol.
- **UNK**: unknown; needs runtime or deployment evidence.

**Exposure types:**

- **HNDL**: confidentiality data can be harvested now and decrypted later.
- **FORGE-LATER**: an authenticity check becomes forgeable once a CRQC (cryptographically relevant quantum computer) exists. Only long-lived trust anchors or long-lived signed data are at risk.
- **ONLINE**: real-time authentication only.

---

## 2. Classical defects you can exploit or fix today (separate from quantum risk)

They are listed in priority order. None needs a quantum computer.

| # | Severity | Defect | Evidence | Exploit / impact |
|---|---|---|---|---|
| C1 | **High** | **PGP uses TripleDES for encryption and SHA-1 for signatures.** ETL-SQL never sets `SymmetricKeyAlgorithm` or `HashAlgorithmTag`, so PgpCore's defaults apply. | PgpCore 7.2.0 (decompiled) `PGP.cs:37` `SymmetricKeyAlgorithm = (SymmetricKeyAlgorithmTag)2` (TripleDes); `PGP.cs:45` `HashAlgorithmTag = (HashAlgorithmTag)2` (Sha1); used at `PGP.cs:177,222,247`. Call sites that never override: `ETL-SQL.Core/Common/CryptoUtils.cs:928,935-937,1050-1054`; `ETL-SQL.Core/Portability/TenantBundleCrypto.cs:23-27,63-67` | 3DES has a 64-bit block. Sweet32-style birthday leakage starts around 2^32 blocks (~32 GiB) under one session key, which is plausible for ETL partner files. NIST SP 800-131A Rev 2 disallows 3DES encryption after 2023. SHA-1 signatures are open to chosen-prefix collisions ("SHA-1 is a Shambles", 2020). Tenant-bundle **operator manifest signatures** and `SIGN FILE` / `ENCRYPT ... SIGNING_KEY` output are SHA-1. |
| C2 | **High** | **SMTP sends credentials over opportunistic STARTTLS by default.** | `ETL-SQL.Connectors.Messaging/Email/SmtpDataSource.cs:202` (`USE_SSL` defaults to false), `:227-230` (`StartTlsWhenAvailable`), `:206-212` (`AuthenticateAsync` runs regardless) | An active MITM strips STARTTLS and captures the SMTP username and password. The code comment at `:224-225` already acknowledges the strip risk. Fix: require TLS whenever credentials are supplied. |
| C3 | Medium | **Tenant-bundle import accepts unsigned bundles by default.** | `ETL-SQL.Core/Portability/TenantBundleValidator.cs:46` (`RequireSignature = false`), `:103`; `ETL-SQL.App/App/Portability/TenantBundleImporter.cs:57`; opt-in only through CLI `--require-signature` (`ETL-SQL.App/App/CliOrchestrator.cs:597`) | Payloads are encrypted to the tenant's *public* key, so encryption proves nothing about origin. Anyone who can hand an operator a bundle can get it imported unless the operator remembers the flag. |
| C4 | Medium | **The Policy Distribution forwarded-client-certificate header is trusted from any source and needs no proof of possession.** | `ETL-SQL.Portal/Controllers/PolicyDistributionController.cs:97-116`; the only reference to the header is `:103` (no known-proxy or source check anywhere in `src/`); thumbprint check `:118-124` | A certificate is public. When `Portal:PolicyAuthority:ClientCertificateForwardingHeader` is configured, any client that reaches the Portal directly, or through a proxy that does not strip the header, can impersonate an enrolled machine. It does so by sending that machine's certificate in the header. Impact: disclosure of the signed policy and spoofed `LastSeenAtUtc`. The policy itself remains integrity-protected. Fix: accept the header only from configured proxy addresses, or require mTLS at Kestrel. |
| C5 | Medium | **Fail-open TLS mode on a DB connector typo.** An invalid `SSL_MODE` is silently ignored and the driver default applies. | `ETL-SQL.Connectors.Databases/DatabaseConnectionStringBuilder.cs:214-216` (Npgsql), `:362-366` (MySqlConnector) | `SSL_MODE = 'VerifyFul'` silently becomes the driver default. For Npgsql that is `Prefer` and for MySqlConnector `Preferred` (driver behaviour, not verified at runtime here): opportunistic and unauthenticated. This contradicts the fail-closed pattern used in `EncryptionOptions.cs:40-43`. |
| C6 | Medium | **No key-size floors on generated or accepted asymmetric keys.** | SSH keygen `ETL-SQL.Engine/Handlers/CreateSshKeyPairStatementHandler.cs:48-52,83` (any `BITS`); PGP keygen `ETL-SQL.Engine/Handlers/CreatePgpKeyPairStatementHandler.cs:45-49,71` (any `BITS`; PgpCore's own default is 1024, decompiled `PGP.cs` `GenerateKey(... int strength = 1024 ...)`); KEYFILE encrypt `ETL-SQL.Core/Common/CryptoUtils.cs:445-453` (accepts any RSA public key); `private_key_jwt` `ETL-SQL.Portal/Services/WorkloadIdentityFederationService.cs:192-196` | A script or binding can create or accept RSA-512/1024 keys. Contrast enterprise enrollment, which enforces ≥2048 (`ETL-SQL.Core/Governance/EnterpriseEnrollment.cs:231-234`). |
| C7 | Medium | **Generated private keys are written with default permissions, silently overwrite existing keys, and are unencrypted when no passphrase is given.** | `CreateSshKeyPairStatementHandler.cs:128-129` (`File.WriteAllTextAsync`), `:88-90`; PGP `CreatePgpKeyPairStatementHandler.cs:66-71` | On Unix, umask often yields 0644, so the key is readable by other local accounts. Compare `CryptoUtils.cs:857`, where the machine key file is created 0600. |
| C8 | Low-Med | **PGP decrypt accepts messages with no integrity protection (SED packets).** PgpCore verifies the MDC only *if present*. | Decompiled `PGP.cs:602-609,807-812` (`IsIntegrityProtected() && !Verify()`); ETL-SQL `CryptoUtils.cs:984-996` adds no check | The ciphertext is malleable CFB with no MDC. Add an explicit "require SEIPD" check (v1 MDC or v2 AEAD). |
| C9 | Low | **Snapshot decrypt silently falls back to the machine-bound format even when a portable at-rest key is configured.** | `ETL-SQL.Reporting/SnapshotPackageService.cs:278-291` | On Windows, DPAPI LocalMachine is usable by *any* process on the host (`MachineBoundCrypto.cs:93-97`). A local user who can write the snapshot store can forge a package that is accepted without the at-rest key. This is a format-downgrade path. |
| C10 | Low | **AAD does not bind the object identity** for Portal secrets and snapshots (it binds only the key version). | `ETL-SQL.Portal/Services/PortalSecretStoreService.cs:243-245,274-276`; `SnapshotPackageService.cs:263,315` | An attacker with DB or storage write access can swap ciphertexts between rows or objects, for example pointing secret A's row at secret B's credential. `KeyMaterialEnvelope.cs:57-58` does it correctly: it binds scope, purpose and version. |
| C11 | Low | **MD5/SHA-1 are accepted for *security* integrity checks.** | `CryptoUtils.cs:1190-1199` (`EXPECTED_HASH`), `ETL-SQL.Engine/Handlers/VerifyFileIntegrityStatementHandler.cs:82-89`, SFTP host-key MD5 pin `ETL-SQL.Connectors.Remote/SftpConnector.cs:322-345`, FTPS SHA-1 pin `ETL-SQL.Connectors.Remote/FtpConnector.cs:496-503` | Collision-based substitution is possible where an attacker influences both files. Use as a non-security checksum is fine. Warn, or reject under policy. |
| C12 | Low | **The KEYFILE header length is read from the file and allocated before any authentication.** | `CryptoUtils.cs:254-259`, `:504-509` (`keyLen` up to `int.MaxValue`) | A memory-exhaustion DoS from a crafted file. Cap the length at the largest supported KEM/RSA ciphertext. |
| C13 | Low | **Two incompatible formats share the `km1:` prefix.** | `ETL-SQL.Core/Security/KeyMaterialEnvelope.cs:9,26` (`km1:{Purpose}:{Version}:…`) vs `PortalSecretStoreService.cs:35,246` (`km1:{Version}:…`) | This is a crypto-agility hazard: a parser cannot tell the formats apart by prefix. Fix it before adding PQ suites. |
| C14 | Info / verify | **The Data Protection key ring is persisted without an at-rest key encryptor.** | `ETL-SQL.Portal/Program.cs:618-620` (`PersistKeysToFileSystem` with no `ProtectKeysWith*`) | Per ASP.NET Core's documented behaviour, keys are stored unencrypted when an explicit repository has no encryptor. Confirm by checking the startup log for the "No XML encryptor configured" warning, or by inspecting a key XML file. Protection then rests on filesystem ACLs. |
| C15 | Info | **SSH algorithm lists come from SSH.NET defaults, including legacy algorithms.** | Decompiled SSH.NET 2026.0.0 `ConnectionInfo`: KEX includes `diffie-hellman-group1-sha1` and `-group14-sha1`; ciphers include `3des-cbc` and `aes*-cbc`; MACs include `hmac-sha1`; host keys include `ssh-rsa` (SHA-1). ETL-SQL never trims them (no `KeyExchangeAlgorithms`/`Encryptions` use in `src/`). | Fail-closed host-key pinning (`SftpConnector.cs:248-313`) blocks active downgrade. A legacy server still negotiates weak algorithms. Offer a hardened allowlist. |
| C16 | Info | **Plaintext FTP is the default.** | `FtpConnector.cs:107` help text: `USE_SSL: OFF (default)` | Credentials go in cleartext unless FTPS is chosen. Add a lint warning. |

### Documentation drift (SECURITY.md vs implementation)

| Doc claim | Actual code |
|---|---|
| `SECURITY.md:320`: MachineBoundCrypto "derives an AES-256 key from `/etc/machine-id` or hostname fallback" | A random 32-byte key file (`machine.key`, 0600) or `ETLSQL_MACHINE_KEY_FILE`: `MachineBoundCrypto.cs:24,112-118` → `CryptoUtils.cs:813-873,899-910`. No machine-id or hostname is used. Same stale wording in `CryptoUtils.cs:650` and `EncryptionOptions.cs:22`. |
| `SECURITY.md:322`: `MACHINE:` "uses the AES-256-GCM protection path" | String `MACHINE:` values are **AES-256-CBC with HMAC-SHA256** (`ETLSQLG2`) at `CryptoUtils.cs:730-764`. Only the byte-array `MachineBoundCrypto.Protect` is GCM (`MachineBoundCrypto.cs:98,122-138`). There are two different "machine" formats. |
| `SECURITY.md:276-277`: "retains read compatibility for legacy version-1 AES-CBC `ENC:` payloads" | v1 is **rejected**: `CryptoUtils.cs:104-105`. |
| `CreateSshKeyPairStatementHandler.cs:14`: "Supports RSA, ECDSA, and Ed25519" | Only RSA and ECDSA (`:125`). |

---

## 3. Cryptographic inventory

### 3.1 At-rest and file cryptography (first-party code)

| # | Use (purpose) | Algorithm / size | Library | Source | Data lifetime | Class | Quantum exposure | Migration complexity |
|---|---|---|---|---|---|---|---|---|
| 1 | `ENC:` v2 values (scripts, connection options) | PBKDF2-HMAC-SHA256 (600k iterations, 16-byte salt) → AES-256-GCM; version byte 2 (not in AAD; single version) | .NET BCL | `CryptoUtils.cs:34-58,71-115` | Years (checked into scripts) | QR-SYM | None. Strength is bounded by password entropy. [NSS] PBKDF2-**SHA-256** is not CNSA-named. | Low |
| 2 | ENCRYPT FILE `PASSWORD` (`ETLSQL2`) | PBKDF2-SHA256/512 (600k) → 64 bytes → AES-256-CBC with HMAC-SHA256 (encrypt-then-MAC, verified before decrypt) | .NET BCL | `CryptoUtils.cs:119-241,293-345`; `EncryptionOptions.cs:59-71` | Years (exchanged files) | QR-SYM | None | Low |
| 3 | ENCRYPT FILE `KEYFILE` (`ETLSQLSSH2`) | **RSA-OAEP-SHA256** wraps a 32-byte AES key and a 32-byte HMAC key; AES-256-CBC with HMAC-SHA256; no RSA size floor | .NET BCL | `CryptoUtils.cs:243-283,434-615`; `EncryptionOptions.cs:106-109,160-163` | Years, often outside your control (partners) | **QV-ASYM** | **HNDL, highest.** Shor recovers the RSA key, then the DEK. | Medium: a new envelope is needed; partners need new keys |
| 4 | ENCRYPT FILE `PGP_KEY` / `SIGNING_KEY` / `VERIFY_KEY`; `SIGN FILE`; `VERIFY FILE SIGNATURE` | OpenPGP. Recipient key algorithm is external (generated keys are RSA). Session cipher **3DES**, signature hash **SHA-1** (C1). MDC on by default for encrypt. | PgpCore 7.2.0 → BouncyCastle.Cryptography (2.4.0 resolved in Core; 2.7.0 pulled by SSH.NET) | `CryptoUtils.cs:915-1129` | Years (partners, archives) | **QV-ASYM** + EXT | HNDL (RSA/ECDH wrap); FORGE-LATER (signatures) | High: interop-bound to partner tooling and RFC 9980 adoption |
| 5 | `CREATE PGP_KEY_PAIR` | RSA, default 2048, any `BITS` | PgpCore | `CreatePgpKeyPairStatementHandler.cs:45-71` | Key life: years | QV-ASYM | Feeds #4 | Medium |
| 6 | `CREATE SSH_KEY_PAIR` | RSA (default 2048, any size) or ECDSA P-256/384/521; PKCS#8 + SPKI PEM; optional AES-256-CBC PBES2 (100k) | .NET BCL | `CreateSshKeyPairStatementHandler.cs:48-129` | Key life: years | QV-ASYM | Feeds #3 and SFTP client authentication | Medium |
| 7 | Machine-bound byte payloads (`ETLSQLM3`); also the snapshot fallback | Windows: DPAPI LocalMachine. Elsewhere: HKDF-SHA256(machine key) → AES-256-GCM | .NET BCL / Windows DPAPI | `MachineBoundCrypto.cs:93-165` | Cache lifetime (days to months) | QR-SYM (non-Windows); **EXT** (DPAPI) | None for AES. DPAPI internals are OS-managed. | Low |
| 8 | Machine-bound files (`ETLSQLMF4`), `ENCRYPT = MACHINE` | HKDF → AES-256-CBC with HMAC-SHA256 (separate keys) | .NET BCL | `MachineBoundCrypto.cs:32-84,116-118,170-268` | Cache lifetime | QR-SYM | None | Low |
| 9 | `Protect()` / `ProtectMachine()` strings: `DPAPI:`, `DPAPI-M:`, `MACHINE:` (session state, OS secret store, local connection catalog) | DPAPI CurrentUser/LocalMachine; non-Windows: HKDF → AES-256-CBC with HMAC-SHA256 (`ETLSQLG2`); optional entropy mixed by PBKDF2(1000) | .NET BCL / DPAPI | `CryptoUtils.cs:635-811` | Years (catalog and secrets) | QR-SYM / EXT | None for AES. **EXT note:** domain-joined DPAPI CurrentUser master keys have an **RSA domain backup key** (OS-managed, QV), which is outside ETL-SQL's control. | Low (ETL-SQL); OS-dependent |
| 10 | Machine key | 32 random bytes, file 0600 / owner dir; or mounted file, SHA-256 of ≥32 characters | .NET BCL | `CryptoUtils.cs:813-910`; `SecurityService.cs:30-51` | Install lifetime | QR-SYM | None | Low |
| 11 | `km1:` key-material envelope (provider-backed) | AES-256-GCM, key = SHA-256(lease bytes); AAD = scope, purpose, version; key ID and version carried | .NET BCL | `ETL-SQL.Core/Security/KeyMaterialEnvelope.cs:11-58`; `KeyMaterialContract.cs:32-37` | Years | QR-SYM | None. **Best existing pattern to extend.** | Low |
| 12 | Portal secret store (`dp:` / `km1:`) | ASP.NET Data Protection (AES-256-CBC with HMAC-SHA256 defaults) or AES-256-GCM (AAD = version only, C10) | ASP.NET Core / .NET BCL | `PortalSecretStoreService.cs:34-49,232-298` | Years | QR-SYM | None | Low |
| 13 | Portal PII columns (`dp:`) | ASP.NET Data Protection, purpose `ETL-SQL.Portal.PII`; key ring on disk (C14) | ASP.NET Core | `ETL-SQL.Portal.Data/PortalPiiEncryption.cs:19-45`; `Program.cs:618-624` | Years | QR-SYM | None | Low |
| 14 | Snapshot packages `.etlsnap` (`ETLSNAP1`) | AES-256-GCM, key = SHA-256(base64 at-rest key ≥32 bytes) or provider lease; AAD = key version; previous-key map for rotation | .NET BCL | `ETL-SQL.Reporting/SnapshotPackageService.cs:220-326,367-389` | Retention policy (months to years) | QR-SYM | None | Low |
| 15 | Spill v3 (`ETLSPL03`); v2 is read-only | HKDF-SHA256(session key, 32-byte random salt) → AES-256-GCM per frame; nonce = 4-byte chunk id ‖ 64-bit counter; AAD = header, chunk name and frame header; final-frame flag defeats truncation | .NET BCL | `ETL-SQL.Engine/Spill/AuthenticatedSpillEncryption.cs:11-23,184-188,308-322`; session key `ETL-SQL.Engine/Services/SessionStateManager.cs:61-66` | Minutes to hours | QR-SYM | None. Well constructed. | None |
| 16 | Shared-tenant backups | Random 256-bit master key → HKDF-SHA256 per surface → AES-256-GCM framed with final flag. **The master key is stored in plaintext in a separate keys archive** (split custody). | .NET BCL | `ETL-SQL.App/App/SharedTenantBackupService.cs:157,219-228,465-519` | Years | QR-SYM | None for the data. Custody is operational. **A natural place for ML-KEM-1024 key wrapping later.** | Low-Medium |
| 17 | Tenant portability bundles | Payloads PGP-encrypted to the tenant key; operator **PGP detached signature** on the manifest (SHA-1, C1); SHA-256 manifest and chunk digests | PgpCore / BouncyCastle | `ETL-SQL.Core/Portability/TenantBundleCrypto.cs:19-114`; `TenantBundleWriter.cs:133,153`; `TenantChunkTransfer.cs:54-77` | Years (exit and archival) | **QV-ASYM** | **HNDL** (tenant data in transit and at rest); FORGE-LATER (manifest) | High |
| 18 | File integrity, digests, native-tool approval | SHA-256 (also MD5/SHA-1 user-selectable, C11) | .NET BCL | `NativeToolArtifact.cs:102,120,208,264`; `CryptoUtils.cs:1179-1220`; `FileFunctions.cs:81-88`; `StandardFunctions.System.cs:242-247` | n/a | QR-SYM | None (SHA-256 collision resistance ≈ 2^128 classical; quantum speed-up is limited) | Low |

### 3.2 Authentication, signing and identity

| # | Use | Algorithm / size | Library | Source | Lifetime of trust | Class | Exposure | Complexity |
|---|---|---|---|---|---|---|---|---|
| 19 | **Organization-policy envelope signatures** | **RSA-PSS-SHA256**, ≥2048 enforced; newline-joined signing payload, no domain-separation string, no key ID | .NET BCL | `ETL-SQL.Core/Governance/EnterprisePolicyRuntime.cs:48-109`; `EnterpriseEnrollment.cs:231-238` | Policy is short-lived (expiry), but the **enrollment trust anchor is long-lived** | **QV-ASYM** | FORGE-LATER on the trust anchor. With a CRQC, an attacker who obtains the public key forges any policy, for example relaxing guardrails. | Medium-High |
| 20 | Policy-distribution mTLS client identity | X.509 client certificate, SHA-256 or SHA-1 thumbprint pin; header forwarding (C4) | Kestrel / OS TLS | `EnterprisePolicyRuntime.cs:475-497`; `PolicyDistributionController.cs:64-124` | Certificate life | **EXT** / QV-ASYM | ONLINE | Medium (PKI-driven) |
| 21 | Gateway workload proof | **ECDSA P-256 / SHA-256** over a raw 32-byte challenge; key pinned by SHA-256 SPKI thumbprint; no context or channel binding | .NET BCL | `ETL-SQL.App/App/GatewaySetupService.cs:58`; `ETL-SQL.Gateway/GatewayBroker.cs:76-88,164-194`; `GatewaySessionClient.cs:173-186` | Key life: years | **QV-ASYM** | ONLINE (impersonation once a CRQC exists) | Medium |
| 22 | Gateway enrollment one-time token | SHA-256 of token, constant-time compare | .NET BCL | `ETL-SQL.Core/Governance/GatewayEnrollment.cs:85-93` | Minutes | QR-SYM | None | None |
| 23 | Portal JWTs (session, native, workload approval, support access) | **HS256**; secret ≥32 characters enforced in production; one previous secret for rotation | Microsoft.IdentityModel | `ETL-SQL.Portal/Services/TokenService.cs:57,97,150`; `JwtSigningKeyRing.cs:8-19`; `Program.cs:372-399`; `SupportAccessApprovalService.cs:75,97,112,156-161`; `JwtSecretValidationService.cs:38,49` | Minutes to hours | QR-SYM | None | None |
| 24 | Orchestrator identity assertion; process-caller envelope; verified viewer context | HMAC-SHA256, ≥32-byte secret, constant-time compare | .NET BCL | `OrchestratorIdentityAssertion.cs:89,143-153`; `ProcessCallerIdentityEnvelope.cs:57-67,151`; `VerifiedViewerContext.cs:259-291` | Minutes | QR-SYM | None | None |
| 25 | External OIDC id_token; shared OIDC; workload-identity federation (JWKS) | Issuer-chosen (typically RS256/ES256); no `ValidAlgorithms` pin | Microsoft.IdentityModel | `OidcAuthenticationService.cs:165-175`; `SharedOidcAuthenticationService.cs:152-160`; `WorkloadIdentityFederationService.cs:116-128,201-211` | Minutes | **EXT** (QV-ASYM) | ONLINE; depends on the IdP's PQ roadmap | External |
| 26 | `private_key_jwt` workload binding | RSA public key from config, no size floor (C6) | .NET BCL / IdentityModel | `WorkloadIdentityFederationService.cs:186-197` | Key life | QV-ASYM | ONLINE | Low-Medium |
| 27 | Loopback PKCE (CLI to Portal) | S256 challenge, 32-byte random values, constant-time state check | .NET BCL | `ETL-SQL.Core/Hosted/LoopbackPkceAuthenticator.cs:92-95,145,196-202` | Seconds | QR-SYM | None | None |
| 28 | Native-client token protection | ASP.NET Data Protection | ASP.NET Core | `ETL-SQL.Portal/Services/NativeClientAuthService.cs:98` | Short | QR-SYM | None | None |
| 29 | Service-account secrets | 256-bit random (`sas_…`) | .NET BCL | `ETL-SQL.Portal/Services/ServiceAccountSecurity.cs:104` | Long | QR-SYM | None | None |

### 3.3 Transport (all EXT)

| # | Channel | What ETL-SQL controls | Source | Class / notes |
|---|---|---|---|---|
| 30 | **SFTP/SSH** | Host-key pinning (fail-closed, SHA-256 or MD5). KEX, cipher and MAC lists are SSH.NET defaults. | `SftpConnector.cs:28-29,236-345,785-823` | **EXT.** SSH.NET 2026.0.0 offers `mlkem768x25519-sha256` first, then `sntrup761x25519-sha512` (decompiled `ConnectionInfo`). That gives **commercial HNDL protection when the server also supports it** (e.g. recent OpenSSH). It is **not CNSA 2.0**: there is no ML-KEM-1024 KEX. The ML-KEM implementation is BouncyCastle (SSH.NET depends on BouncyCastle.Cryptography 2.7.0), which is not a validated module. Client authentication keys are RSA/ECDSA (QV). |
| 31 | **FTPS** | System CA chain or SHA-256/SHA-1 pin; explicit opt-out | `FtpConnector.cs:61,79,403-406,419-503` | EXT. Plaintext FTP is the default (C16). |
| 32 | **Portal / Orchestrator HTTPS, Gateway WebSocket, outbound HttpClient, SIEM, audit outbox** | Nothing cryptographic: no `SslProtocols`, cipher, group or certificate-callback configuration anywhere in `src/` (only `UseHttpsRedirection`, `Program.cs:1024`) | n/a | **EXT/UNK.** TLS 1.3 group negotiation comes from the OS (Schannel/OpenSSL) or a terminating proxy. On Linux with OpenSSL ≥3.5, `X25519MLKEM768` may be offered by default (commercial HNDL, not CNSA). The runtime posture is **unknown** without inspecting the deployed images and proxies. |
| 33 | **DB connectors** (SQL Server, Postgres, MySQL, Oracle, Snowflake, BigQuery, Mongo, Neo4j) | Pass-through TLS options; fail-open on an invalid `SSL_MODE` (C5) | `DatabaseConnectionStringBuilder.cs:72-78,214-219,362-369` | EXT |
| 34 | **SMTP** | TLS mode selection (C2) | `SmtpDataSource.cs:196-230` | EXT |
| 35 | **Cloud and messaging SDKs** (AWS S3, Azure Blob, GCP, Kafka, MongoDB) | None | `Directory.Packages.props:18-47` | EXT: vendor TLS roadmaps |
| 36 | **Release supply chain** | SHA-256 checksums; keyless build-provenance attestations | `SECURITY.md:530` | EXT (Sigstore/GitHub, ECDSA). [NSS] CNSA 2.0 wants LMS/XMSS or ML-DSA-87 for software signing. |

### 3.4 Third-party cryptographic dependencies

| Package | Version | Role | PQ capability (verified / unverified) |
|---|---|---|---|
| .NET BCL `System.Security.Cryptography` | net10.0 | AES-GCM, RSA, ECDSA, HKDF, PBKDF2, DPAPI | `MLKem` is GA. `MLDsa`, `SlhDsa` and `CompositeMLDsa` are **[Experimental] SYSLIB5006** in .NET 10. All are gated on `IsSupported`. They need OpenSSL ≥3.5 or Windows CNG with PQC; **no support on macOS**. |
| System.Security.Cryptography.Pkcs | 10.0.13 | (CMS) | Unverified whether CMS KEMRecipientInfo / ML-KEM is exposed |
| PgpCore | 7.2.0 | OpenPGP wrapper | Classical only; defaults 3DES/SHA-1/RSA-1024 keygen (decompiled) |
| BouncyCastle.Cryptography | 2.4.0 (via PgpCore in Core); 2.7.0 (via SSH.NET) | OpenPGP, SSH KEX | BouncyCastle C# 2.5+ has ML-KEM/ML-DSA primitives. **Unverified:** support for OpenPGP PQC (RFC 9980) packets in C#, and its exposure through PgpCore. |
| SSH.NET | 2026.0.0 | SFTP | `mlkem768x25519-sha256` and `sntrup761x25519-sha512` KEX (verified by decompile); no ML-KEM-1024 |
| ASP.NET Core Data Protection | 10.0.x | Key ring and payload protection | Symmetric only, so no PQ change is needed |
| Microsoft.IdentityModel / JwtBearer | 10.0.x | JWT/JWKS | No ML-DSA JOSE algorithms (unverified) |
| FluentFTP, MailKit, Npgsql, MySqlConnector, SqlClient, Oracle MDA, Snowflake.Data, AWS/Azure/GCP SDKs | per `Directory.Packages.props` | TLS clients | EXT: inherit the OS TLS stack or their own |

**FIPS 140-3:** the repository contains no FIPS-mode configuration, CMVP certificate references or validated-module pinning.

- .NET delegates to OS modules. Windows CNG and the OpenSSL FIPS provider *can* be validated, but that depends on the exact OS build and its configuration.
- BouncyCastle C# (non-FIPS edition), PgpCore and SSH.NET's managed paths are **not** validated modules.
- **Do not claim FIPS validation.** Before making any FIPS or CNSA claim, capture CMVP certificate numbers for each deployment target.

---

## 4. Quantum risk ranking

| Rank | Asset | Why |
|---|---|---|
| P1 | **KEYFILE files (#3), PGP file exchange (#4) and tenant bundles (#17)** | HNDL. The data leaves the host, has a long lifetime, and **cannot be re-encrypted once harvested.** The only remedies are to stop producing new RSA-wrapped artifacts and to rotate any secrets those artifacts carry. |
| P2 | **Policy-signing trust anchor (#19)** | FORGE-LATER on a long-lived root that governs security guardrails. CNSA 2.0 puts software and config signing early in its timeline. |
| P3 | **SFTP KEX (#30) and platform TLS (#32)** | HNDL for data in transit. This is mostly a configuration and dependency question, not code. |
| P4 | Gateway proof (#21), `private_key_jwt` (#26), mTLS (#20), external IdPs (#25) | ONLINE only. Migrate before a CRQC exists, not urgently. |
| — | All symmetric stores (#1-2, 7-16, 18, 22-24, 27-29) | No PQ action. [NSS]-profile only: move new envelopes to SHA-384-based HKDF/HMAC. |

---

## 5. Recommended migration architecture (standards-based; no new primitives)

### 5.1 Principles

- **Reuse what is there.** `KeyMaterialDescriptor` (`KeyId`, `Version`, `Purpose`, `Scope`) at `KeyMaterialContract.cs:32-37`, plus `KeyMaterialEnvelope`'s AAD binding, is already the right shape. Generalise it rather than adding a parallel system.
- **Use only standardized constructions:**
  - FIPS 203 ML-KEM-1024 and FIPS 204 ML-DSA-87 through .NET `MLKem` / `MLDsa`.
  - Key derivation per NIST SP 800-56C Rev 2 / SP 800-227 (KEM guidance).
  - AES-256-GCM for the payload.
  - Interop file formats: OpenPGP PQC (RFC 9980, verify) or CMS `KEMRecipientInfo` (RFC 9629) with ML-KEM; or HPKE (RFC 9180) with an IETF-registered ML-KEM KEM.
  - **Do not hand-roll a hybrid combiner.** If a hybrid is needed, use the IETF composite-KEM / composite-signature constructions exactly as specified, or sign twice independently (see 5.4).
- **One configuration switch:**

  ```
  Security:CryptoProfile = Legacy | Commercial | CommercialHybrid | Cnsa2
  ```

  Enrolled organizations can set it through signed policy, and policy can only raise it.
  - `Commercial`: today's symmetric posture, PGP fixed to AES-256/SHA-512, RSA ≥3072.
  - `CommercialHybrid`: PQ plus classical for HNDL protection with interop fallback.
  - `Cnsa2` [NSS]: ML-KEM-1024 and ML-DSA-87 only, SHA-384/512 KDFs, AES-256. It **fails closed** when `MLKem.IsSupported` or `MLDsa.IsSupported` is false (for example on macOS).

### 5.2 Versioned envelope (one format for KEYFILE v3, backup-key wrapping and future provider envelopes)

```
magic "ETLX" | formatVersion u8 (=3) | suiteId u16 | flags u16
| keyIdLen u16 | keyId (provider:keyId@version, UTF-8)
| kemCtLen u32 (capped per suite) | kemCiphertext
| [classicalCtLen u32 | classicalCiphertext]          (hybrid suites only)
| aeadNonce (12) | framed AES-256-GCM payload (spill-v3 style frames + final flag)
AAD for every frame = magic‖formatVersion‖suiteId‖flags‖keyId‖purpose‖scope‖objectId‖frameIndex‖final
```

- **Suite registry.** This is a code table; the values are proposals, so reserve them in a design note:
  - `0x0001`: RSA-OAEP-SHA256 + AES-256-CBC/HMAC (= today's `ETLSQLSSH2`, **decrypt-only**).
  - `0x0101`: ML-KEM-1024 + AES-256-GCM, KDF HKDF-SHA-384 (**CNSA**).
  - `0x0102`: ML-KEM-1024 + RSA-OAEP-3072 or ECDH P-384, combined per a standard composite-KEM spec (`CommercialHybrid`). Add it only once the referenced spec is final.
- **Key IDs.** Every envelope names `provider:keyId@version`. Decryptors resolve exactly that key and never try-all-keys.
- **Downgrade resistance:**
  1. The suite ID and key ID are in the AAD, so they cannot be swapped.
  2. Each store records a **suite high-water mark** in signed policy or local config. Decryptors refuse suites below the configured `CryptoProfile` minimum, except through an explicit, audited `--allow-legacy-read` used during migration.
  3. Snapshot and secret-store readers stop falling back to machine-bound formats when a portable key is configured (fixes C9).
  4. Disambiguate the `km1:` prefix (C13) before adding a `km2:` with suite IDs.
- **Backward compatibility.** Read-old/write-new for at least one minor release. Record new formats in `BREAKING_CHANGES.md` with `COMPAT_BREAK`, since older engines cannot read `ETLX` v3.

### 5.3 File exchange (PGP / KEYFILE)

1. **Now [COM]:** pin PgpCore to `SymmetricKeyAlgorithm = Aes256` and `HashAlgorithmTag = Sha512` (SHA-384 is acceptable for [NSS]). Generate RSA ≥3072 (CNSA 1.0 floor). Require SEIPD on decrypt.
2. **Next:** KEYFILE v3 moves to the `ETLX` envelope with suite `0x0101` where `MLKem.IsSupported`. Prefer a standards-wrapped variant (CMS `KEMRecipientInfo`) if partners need interop outside ETL-SQL.
3. **Then:** OpenPGP PQC (RFC 9980) keys and messages, **after** verifying BouncyCastle C# packet support and PgpCore exposure. If either is missing, use BouncyCastle's OpenPGP API directly behind the existing `CryptoUtils` surface; that is still a standard format, not a new primitive.

### 5.4 Signatures (organization policy, tenant manifests, gateway)

- **Policy envelope v2:** `signatures: [{ alg, kid, sig }]`.
  - The signing input is a **length-prefixed canonical encoding** with a fixed domain-separation context. ML-DSA supports a `ctx` string natively. This replaces the newline-joined payload at `EnterprisePolicyRuntime.cs:50-58`.
  - **Transition:** require **both** RSA-PSS (≥3072) and ML-DSA-87. Independent dual signatures avoid depending on the still-draft composite-signature wire format (.NET 10 implements composite draft-08).
  - **[NSS]:** ML-DSA-87 only.
- **Enrollment trust-anchor rotation:** the enrollment document carries a key **set** and a `minimumSignatureSuite`. Once an ML-DSA-87 key is enrolled, RSA-only envelopes are rejected (downgrade pin). Roll out in this order: dual-key enrollment, then dual-signed envelopes, then the minimum suite flips, then the RSA key is retired.
- **Tenant manifests:** ML-DSA-87 detached signature (OpenPGP PQC or CMS). Make `RequireSignature` the default (C3).
- **Gateway:** ML-DSA-87 workload key. Sign `context‖tenantId‖gatewayId‖brokerChallenge‖TLS-exporter`, not the raw challenge.
- **Software and release signing [NSS]:** LMS/XMSS (SP 800-208) or ML-DSA-87. This depends on the CI signing provider.

### 5.5 Re-encryption plan

| Store | Action | Mechanism |
|---|---|---|
| Symmetric stores (`ENC:`, `km1:`, `.etlsnap`, spill, backups, Data Protection) | None for PQ. [NSS] profile only: re-derive with SHA-384 KDFs on the next rotation. | The existing key-version rotation (`PreviousAtRestKeys`, `KeyMaterialDescriptor.Version`) |
| KEYFILE outputs, PGP outputs, tenant bundles already sent | **Cannot be fixed retroactively.** Stop producing them, re-issue them under v3 if still needed, and **rotate any credentials or PII they contained**. | Operator runbook |
| KEYFILE/PGP files still under your control | Batch re-wrap: decrypt the DEK with the old key and wrap it under ML-KEM-1024. Rewrite the header only; the payload needs no re-encryption once both use the `ETLX` framing. A one-time conversion is needed from `ETLSQLSSH2`, whose payload is CBC. | `etl-sql crypto rewrap --path … --to-suite 0x0101`, checkpointed and idempotent, audit-logged |
| Policy envelopes | Re-sign under v2; signed policy is short-lived anyway. | Policy authority |
| Inventory | Scan stores, report counts by format and suite, and show progress over time. | `etl-sql crypto inventory` (read-only) |

---

## 6. Blockers

1. **`MLDsa` and `CompositeMLDsa` are [Experimental] (SYSLIB5006) in .NET 10.** Using them requires a reviewed, scoped suppression. Check this against the repo's quality gates (slopwatch, warnings policy). The composite wire format is still a draft.
2. **Platform coverage:** there is no PQC on macOS .NET. Linux needs OpenSSL ≥3.5 in every base image. Windows needs a CNG build with PQC. Verify each supported SKU. `Cnsa2` must fail closed where these are missing.
3. **OpenPGP PQC readiness** in BouncyCastle C# and PgpCore is unverified. Partners' tooling must also support RFC 9980.
4. **SSH:** SSH.NET has no ML-KEM-1024 KEX, so a CNSA 2.0 SFTP connection is not possible with the current client. This needs an upstream feature or a different client, and server support too.
5. **TLS is outside ETL-SQL's control** (OS stack or proxy). CNSA-mode TLS needs deployment guidance and verification, not code. .NET has no first-class API for choosing TLS key-exchange groups; confirm this for .NET 10.
6. **FIPS evidence:** CMVP certificates must be collected per target before any FIPS or CNSA claim. The BouncyCastle-based paths (PGP, SSH KEX) need the BC-FIPS edition or replacement for a FIPS profile.
7. **Unconfirmed standards facts:** the CNSA 2.0 final dates (2031 vs 2033), RFC 9980, NIST IR 8547 final status, and the RFC numbers for ML-KEM in CMS and TLS. Confirm them from primary sources before they go into docs.
8. **External dependencies:** IdP JWKS algorithms, cloud SDK TLS and Sigstore release signing follow the vendors' roadmaps.

---

## 7. Proposed incremental PRs (each independently reviewable; classical fixes first)

As proposed at audit time. The tracked work items supersede this table, with the owner decisions above
applied. Mapping: PR 1–7 → CR01–CR07; PR 8 → CR08; SHA-512 defaults and the selectable hash → CR09 (new);
PR 12 → CR10; PR 9 → CR11; PR 10 → CR12; PR 11 → CR13; PR 13 → CR14 (decision first); PR 14 → CR15.

| PR | Scope | Tag | Tests to add |
|---|---|---|---|
| **1** | **Fix C1 and C8:** set PgpCore `SymmetricKeyAlgorithm = Aes256` and `HashAlgorithmTag = Sha512` in every `new PGP(...)` through one factory (`CryptoUtils`, `TenantBundleCrypto`); require integrity-protected PGP data on decrypt | COM | Parse output with BouncyCastle and assert the symmetric algorithm is AES-256 and the signature hash is SHA-512 (encrypt, sign, detached sign, tenant manifest). Decrypting a hand-built SED (no MDC) packet fails closed. Regression: existing AES-256 files still decrypt. |
| **2** | **Fix C2 and C16:** SMTP requires STARTTLS or SSL when `USERNAME`/`PASSWORD` are set, with explicit `ALLOW_PLAINTEXT_AUTH` opt-out; lint warnings for credentialed plaintext FTP and SMTP | COM | `TlsMode` matrix with and without credentials. Lint-rule cases. |
| **3** | **Fix C6 and C7:** key-size floors (RSA ≥3072 to generate, ≥2048 to accept with a warning; KEYFILE encrypt floor; `private_key_jwt` ≥2048); create private keys 0600 with `CreateNew` and no silent overwrite | COM | `BITS 1024` rejected. Unix mode 0600 (Linux lane). An existing key is not overwritten. KEYFILE with an RSA-1024 public key is rejected. |
| **4** | **Fix C5:** unknown `SSL_MODE` throws (fail-closed); lint info for `Prefer`/`Disable` | COM | Invalid enum, valid enum, absent value. |
| **5** | **Fix C3 and C4:** tenant import `RequireSignature` on by default with explicit `--allow-unsigned` (`COMPAT_BREAK`); forwarded-certificate header honoured only from configured `KnownProxies` | COM | An unsigned bundle is rejected by default. Header from a non-proxy IP is ignored; header from the proxy is accepted. |
| **6** | **Fix C9, C10, C12 and C13:** snapshot reader refuses the machine-bound fallback when a portable key is configured; secret and snapshot AAD binds the object id (new version, read-old); cap `keyLen`; split the `km1:` formats | COM | Downgrade attempt rejected. Swapped-ciphertext row rejected. Oversized `keyLen` rejected before allocation. Legacy rows still read. |
| **7** | **Docs:** fix the SECURITY.md drift (§2 table) and record the PgpCore algorithm policy | COM | Docs lint only |
| **8** | **Crypto agility foundation:** suite registry, `Security:CryptoProfile`, read-only `etl-sql crypto inventory`, `IsSupported` capability probe surfaced in diagnostics. No new algorithms yet. | COM/NSS | Registry round-trip. Profile can only be raised by policy. Inventory snapshot test (Verify). |
| **9** | **`ETLX` v3 envelope + KEYFILE v3 (ML-KEM-1024, suite `0x0101`)**, read-compatible with `ETLSQLSSH2`; `crypto rewrap` | COM/NSS | ML-KEM-1024 round-trip (skipped with a stated reason when `!MLKem.IsSupported`; must run in the Linux OpenSSL 3.5 lane). Tamper of each header field (suite, keyId, kemCt, frame, final flag) fails. Suite below the profile minimum is refused. Truncation detected. Cross-version fixtures. |
| **10** | **Policy envelope v2 dual signature (RSA-PSS + ML-DSA-87)**, canonical length-prefixed payload with ctx, enrollment key set + `minimumSignatureSuite` | COM/NSS | Dual-sign verify. Each single-signature removal fails once the minimum is raised. Canonicalization ambiguity cases. Rotation journey test. SYSLIB5006 handling reviewed. |
| **11** | **Gateway ML-DSA-87 workload proof** with context and channel binding | COM/NSS | Relay of a challenge from another session fails. Wrong context fails. |
| **12** | **SFTP algorithm policy:** hardened default allowlist (drop group1/14-sha1, 3des-cbc, hmac-sha1, ssh-rsa); optional `REQUIRE_PQ_KEX` (`mlkem768x25519`/`sntrup761`) for HNDL | COM | Negotiated-algorithm assertions against a Testcontainers OpenSSH server (fixed image digest). |
| **13** | **OpenPGP PQC (RFC 9980)**, after spike-verifying BouncyCastle C# support; PQ tenant-bundle signing and encryption | COM/NSS | Interop fixtures from an external RFC 9980 implementation (e.g. GnuPG/Sequoia vectors), committed as test data. |
| **14** | **[NSS] `Cnsa2` profile completion:** SHA-384 KDF/HMAC for new envelopes, fail-closed capability checks, deployment guide for TLS/SSH/OS FIPS modules | NSS | Profile matrix: every new envelope under `Cnsa2` has suite ∈ {ML-KEM-1024, ML-DSA-87, AES-256, SHA-384/512}. |

Cross-cutting test to add early (PR 1 or 8): a **crypto-policy architecture test** that fails CI when new code uses `RSA.Create`, `ECDsa.Create`, `new PGP(` (outside the factory), `MD5`, `SHA1` or `TripleDES` outside an allowlist. This keeps the inventory honest.

---

## 8. Decisions

Recorded in [Owner decisions](#owner-decisions-2026-12-03) at the top of this page. Approved: the classical
fixes as CR01–CR07 in TODO.md, and the agility and post-quantum work in ROADMAP.md. Still open: the CNSA 2.0 /
NSS scope, the SYSLIB5006 suppression, and dual vs composite policy signatures. These are tracked in the
[Post-Quantum ROADMAP entry](../../../ROADMAP.md#security--post-quantum-key-exchange-and-signatures).

## Sources consulted (external)

- [.NET blog: Post-quantum cryptography in .NET](https://devblogs.microsoft.com/dotnet/post-quantum-cryptography-in-dotnet/)
- [What's new in .NET 10 libraries](https://learn.microsoft.com/dotnet/core/whats-new/dotnet-10/libraries)
- [Composite ML-DSA draft-08 change](https://learn.microsoft.com/en-za/Dotnet/core/compatibility/cryptography/10.0/composite-mldsa-draft-08)
- [Duende: PQC in .NET 10](https://duendesoftware.com/blog/20260514-post-quantum-cryptography-in-dotnet-10)
- [NSA CNSA 2.0 FAQ](https://media.defense.gov/2022/Sep/07/2003071836/-1/-1/0/CSI_CNSA_2.0__FAQ_v2.2.PDF)
- [NSA CNSA 2.0 FAQ (2026 path)](https://www.nsa.gov/Portals/75/documents/CNSA%20Suite%20documents%2009-2026/CSI_CNSA_2.0_FAQ_.pdf)
- [postquantum.com CNSA 2.0 guide](https://postquantum.com/cnsa-2-0/complete-guide/)
- [kavachq CNSA 2.0 timeline](https://kavachq.in/guides/cnsa-2-0)
- [Wikipedia: CNSA](https://en.wikipedia.org/wiki/Commercial_National_Security_Algorithm_Suite)
- [draft-ietf-openpgp-pqc](https://datatracker.ietf.org/doc/draft-ietf-openpgp-pqc/)
- [Bouncy Castle C# 2.7.0](https://www.bouncycastle.org/resources/new-release-bouncy-castle-c-2-7-0/)
- [Bouncy Castle C# 2.5.0 NIST PQC](https://www.bouncycastle.org/resources/nist-pqc-support-and-more-bouncy-castle-c-net-2-5-0/)
- Package internals verified by local decompilation: PgpCore 7.2.0 and SSH.NET 2026.0.0 (ILSpy, from `~/.nuget/packages`).
