### Documentation

- SECURITY.md was checked claim by claim against the code. Fixes: the supported line is `0.23.x`;
  legacy v1 `ENC:` values are rejected, not decrypted; machine keys come from a random owner-only key
  file or `ETLSQL_MACHINE_KEY_FILE`, and `MACHINE:` values use AES-256-CBC with HMAC-SHA256; loopback
  is denied once `AllowedHosts` is narrowed; the path and file-type lists match the code. New
  sections cover connection transport and cryptography and quantum readiness. The claim ledger is in
  `docs/architecture/decisions/security-md-claim-ledger.md`.
