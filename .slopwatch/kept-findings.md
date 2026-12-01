# Kept Slopwatch findings

Slopwatch 0.5.0 cannot suppress one finding: its config only suppresses whole files by glob, and a
`catch` whose body holds only a comment still counts as empty. So a finding we decide to keep stays
in `baseline.json`, and this ledger records why. Each line names the file, the baselined line (the
baseline tolerates line shifts, so it can drift from the source) and the reason.

Fix a finding when the catch can be narrowed, logged or given an explicit fallback. Keep it only when
swallowing is the intended outcome: cleanup that must not replace the original error, a shutdown
race, a retry loop, or a best-effort hardening step. Lines marked **Review** are kept for now but
hide something a user may need to see; each needs a behavior decision, not just a code change.

Burn-down batches (TODO 3.4, SB01) add a section per project as they are reviewed.

## SW003 — `src/ETL-SQL.Core` (reviewed 2026-11-30)

Fixed in this batch (17 baseline entries removed): completion sources in `LanguageService` log the
failed source at debug level; the hosted error and refusal readers return explicit fallbacks and
narrow to read and JSON errors; `TypeConverter` and `SqlFormatter` return explicit fallbacks for
non-JSON text and unreadable formatter config; SKIP_ERROR row drops in `DataSources` are counted and
reported in one warning per batch.

Fixed after owner review (Review items, 3 more entries removed): an `ENC:` configuration value
that cannot be decrypted stops startup, naming only the key; unreadable or malformed user snippet
files are listed by `HELP SNIPPETS`; the variable scan no longer swallows errors, reading only
properties with a public getter.

Kept:

- `Common/CryptoUtils.cs:378`, `Common/MachineBoundCrypto.cs:272` — temporary-file cleanup on a
  failed encrypt; the original exception must surface.
- `Common/CryptoUtils.cs:877` — retry loop while another process finishes writing the machine key;
  the 20th attempt throws.
- `Common/CryptoUtils.cs:1156` — retry loop on a locked file; the loop reports failure after it.
- `Common/FileConnectorPathHelper.cs:207`, `:211` — stale stage cleanup; a locked stage may belong to
  an active writer.
- `Common/ProtectedInstallFile.cs:52` (two catches) — staging-file cleanup; the write's own outcome
  must surface, and the leftover file carries the destination ACL.
- `Data/DataSources.cs:391`, `:402` — unregistering a spillable during shutdown after the service
  provider is disposed.
- `Data/DataSources.cs:1343`, `:1351` — cleanup in an error path; rethrows the original exception.
- `Execution/DefaultSystemResources.cs:142`, `:193` — OS memory probes; the GC-based estimate is the
  documented fallback.
- `Governance/BootstrapSecurityEventSinks.cs:36` — bootstrap reporting must never replace the
  startup failure it reports.
- `Governance/EnterpriseEnrollment.cs:191` — elevated recovery removes malformed protected state.
- `Governance/SecurityEventRuntime.cs:269` — diagnostics show the configured outbox without leaking
  provider errors.
- `Governance/SecurityEventTransport.cs:169` — awaiting the cancelled send loop on stop.
- `Governance/SecurityEventTransport.cs:186` — a corrupt local outbox must not end the process-level
  sink; the event is still sent to the remote sink.
- `Governance/VerifiedViewerContext.cs:149` — temporary-file cleanup before refusing with
  `GatewayProtocolException`.
- `Hosted/HostedClientSessionService.cs:446` — best-effort token revocation at sign-out; local
  tokens are already cleared.
- `Hosted/HostedClientSessionService.cs:501` — a throwing `StateChanged` subscriber must not break
  sign-in state transitions.
- `Hosted/LoopbackPkceAuthenticator.cs:68`, `:69`, `:116` — stopping and closing the loopback
  listener after sign-in or cancellation.
- `Portability/TenantChunkTransfer.cs:98` — drains pending chunk writes before rethrowing the
  original failure.
- `SecurityService.cs:1431`, `:1463` — symlink resolution for a sandbox zone is best effort; an
  unusable entry still matches as written.
- `Services/MetadataManager.cs:1236` — deleting expired metadata cache files.
- `Spill/SpillRootOwnership.cs:58` — removing the owner marker after the spill root is gone.
- `Storage/FencedArtifactStorage.cs:130` — awaiting the cancelled lease-renewal loop.
- `Storage/FileSystemArtifactStorage.cs:182`, `:190` — temporary-file cleanup, and a `chmod`
  hardening step that must not fail the write.
- `Storage/InMemoryArtifactStorage.cs:140` — cleanup of an aborted in-memory write.
- `Storage/ObjectNativeArtifactStorage.cs:113` — conditional-write retry; the 8th attempt throws.
- `Storage/ObjectNativeArtifactStorage.cs:134` — abandoned staging cleanup; storage GC owns it after
  an outage.
- `Storage/ObjectNativeArtifactStorageAdapter.cs:86`, `:105` — temporary download cleanup on failure
  and on lease disposal.
- `Storage/TenantScopedArtifactStorage.cs:40` — **Review.** A failed storage-metering append is
  dropped. No production host passes a metering ledger to `TenantArtifactStorageFactory` today, so
  storage usage is not metered at all and this catch never runs; wiring storage metering must route
  it through the SA04 delivery outbox instead (ROADMAP SA37).
